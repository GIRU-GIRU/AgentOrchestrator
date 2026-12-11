using System.Text;
using System.Text.RegularExpressions;
using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator;

public sealed partial class Orchestrator
{
    /// <summary>A session's names as its transcript records them, and how far it has been read.</summary>
    public sealed class TranscriptTitles
    {
        public long Offset { get; set; }

        public string Name { get; set; } = "";

        public string Ai { get; set; } = "";

        public string Prompt { get; set; } = "";
    }

    [GeneratedRegex("[^A-Za-z0-9]")]
    private static partial Regex RxNotAlphanumeric();

    /// <summary>The prompt a transcript's user line holds, "" for anything a person did not type: Agent Manager's IsHumanPrompt, so both call a session the same.</summary>
    private static string human_prompt(PyDict entry)
    {
        var kind = entry.Get("origin") is PyDict origin ? origin.Get("kind") : null;
        var isFromElsewhere = kind is not null && !Same(kind, "user") && !Same(kind, "human");
        if (!Same(entry.Get("type"), "user") || PyValue.Truthy(entry.Get("isSidechain")) || PyValue.Truthy(entry.Get("isMeta")) || entry.ContainsKey("toolUseResult") || isFromElsewhere)
        {
            return "";
        }
        var content = entry.Get("message") is PyDict message ? message.Get("content") : null;
        if (content is List<object?> items)
        {
            var blocks = items.OfType<PyDict>().ToList();
            if (blocks.Any(b => Same(b.Get("type"), "tool_result")))
            {
                return "";
            }
            var text = blocks.FirstOrDefault(b => Same(b.Get("type"), "text"));
            content = text is not null ? text.Get("text") : "";
        }
        if (content is not string prompt)
        {
            return "";
        }
        var stripped = PyStr.Strip(prompt);
        if (WRAPPED_PROMPT_PREFIXES.Any(p => stripped.StartsWith(p, StringComparison.Ordinal)))
        {
            return "";
        }
        return PyStr.Head(string.Join(' ', PyStr.SplitWhitespace(prompt)), TITLE_PROMPT_MAX);
    }

    private static void read_title_line(ReadOnlySpan<byte> line, TranscriptTitles titles)
    {
        var isTitle = line.IndexOf("\"custom-title\""u8) >= 0 || line.IndexOf("\"agent-name\""u8) >= 0 || line.IndexOf("\"ai-title\""u8) >= 0;
        if (!isTitle && (titles.Prompt.Length > 0 || line.IndexOf("\"user\""u8) < 0))
        {
            return;
        }
        object? loaded;
        try
        {
            loaded = PyJson.Loads(Encoding.UTF8.GetString(line));
        }
        catch (PyException)
        {
            return;
        }
        if (loaded is not PyDict entry)
        {
            return;
        }
        var kind = entry.Get("type") as string;
        var field = kind switch
        {
            "custom-title" => "customTitle",
            "agent-name" => "agentName",
            "ai-title" => "aiTitle",
            _ => null,
        };
        if (field is not null)
        {
            if (entry.Get(field) is string value && PyStr.Strip(value).Length > 0)
            {
                if (kind == "ai-title")
                {
                    titles.Ai = PyStr.Strip(value);
                }
                else
                {
                    titles.Name = PyStr.Strip(value);
                }
            }
        }
        else if (titles.Prompt.Length == 0)
        {
            titles.Prompt = human_prompt(entry);
        }
    }

    /// <summary>
    /// A session's names as its transcript records them, reading only what was added since <paramref name="seen"/>. A resumed session keeps its transcript, so its first
    /// prompt is here too, where a prompt from the hook would call it 'continue'.
    /// </summary>
    public static TranscriptTitles transcript_titles(object? path, TranscriptTitles? seen = null)
    {
        var titles = seen ?? new TranscriptTitles();
        if (path is not string file || file.Length == 0)
        {
            return titles;
        }
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var size = stream.Length;
            if (size < titles.Offset)
            {
                titles = new TranscriptTitles();
            }
            if (size == titles.Offset)
            {
                return titles;
            }
            stream.Seek(titles.Offset, SeekOrigin.Begin);
            var buffer = new byte[size - titles.Offset];
            var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var rest = buffer.AsSpan(0, read);
            while (true)
            {
                var end = rest.IndexOf((byte)'\n');
                if (end < 0)
                {
                    break;
                }
                titles.Offset += end + 1;
                read_title_line(rest[..(end + 1)], titles);
                rest = rest[(end + 1)..];
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
        return titles;
    }

    private PyDict registry_entry(long pid)
    {
        object? loaded;
        try
        {
            loaded = PyJson.Loads(ReadSharedText(PyPath.Join(_paths.ClaudeSessionsDir, D(pid) + ".json")));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PyException or DecoderFallbackException)
        {
            return new PyDict();
        }
        return loaded is PyDict entry && Same(entry.Get("pid"), pid) ? entry : new PyDict();
    }

    /// <summary>Claude derives a name (mygame-8b) for every session; only one the user gave means anything.</summary>
    private static string registry_user_name(PyDict entry)
    {
        return Same(entry.Get("nameSource"), "user") && entry.Get("name") is string name ? PyStr.Strip(name) : "";
    }

    /// <summary>A Claude with no hooks never says where its transcript is; the registry holds what its path is made from.</summary>
    private string registry_transcript(PyDict entry)
    {
        if (entry.Get("cwd") is not string cwd || entry.Get("sessionId") is not string session || cwd.Length == 0 || session.Length == 0)
        {
            return "";
        }
        return PyPath.Join(PyPath.DirName(_paths.ClaudeSessionsDir), "projects", RxNotAlphanumeric().Replace(cwd, "-"), session + ".jsonl");
    }

    /// <summary>
    /// Keeps owners.title on one rule, Agent Manager's (ClaudeSource.SessionName): the user's own rename, then the generated ai-title, then the first prompt.
    /// A title an agent gave itself (`orch.cmd name`, a hook's session_title) yields only to the user's rename. Runs in the daemon, so a hook never reads a transcript for it.
    /// </summary>
    public void refresh_titles(OrchDb db, Snapshot snap, Dictionary<string, TranscriptTitles> seen)
    {
        foreach (var o in db.Query("SELECT * FROM owners WHERE dead_at=0 AND kind='claude' AND pid>0"))
        {
            if (!snap.Alive(o.Int("pid"), o.Int("ticks")))
            {
                continue;
            }
            var entry = registry_entry(o.Int("pid"));
            var path = o.Str("transcript").Length > 0 ? o.Str("transcript") : registry_transcript(entry);
            var titles = transcript_titles(path, seen.GetValueOrDefault(path));
            seen[path] = titles;
            var named = registry_user_name(entry);
            if (named.Length == 0)
            {
                named = titles.Name;
            }
            var generated = o.Truthy("title_fixed") ? "" : titles.Ai.Length > 0 ? titles.Ai : titles.Prompt;
            var title = PyStr.Head(named.Length > 0 ? named : generated.Length > 0 ? generated : o.Str("title"), TITLE_MAX);
            var cwd = o.Str("cwd").Length > 0 ? o.Str("cwd") : entry.Get("cwd") as string ?? "";
            if (title != o.Str("title") || path != o.Str("transcript") || cwd != o.Str("cwd"))
            {
                db.Tx(() => db.Execute("UPDATE owners SET title=?, transcript=?, cwd=? WHERE owner=?", title, path, cwd, o.Str("owner")));
            }
        }
    }

    /// <summary>
    /// A long load also stops answering for a while, so the feed calls an editor frozen only past FROZEN_EDITOR_SECONDS. Only the daemon runs this, so
    /// it costs a hook nothing, and a -nullrhi editor has no window to report.
    /// </summary>
    public void refresh_editor_watch(OrchDb db, Snapshot snap, double t)
    {
        var pids = UnrealProcesses.EditorPids(snap, PROJECT_INFO);
        var hung = pids.Count > 0 ? _env.HungWindowPids() : [];
        var before = MetaDict(db, EDITOR_HUNG_KEY);
        var after = new PyDict();
        foreach (var pid in pids)
        {
            if (hung.Contains(pid))
            {
                after[D(pid)] = before.Get(D(pid), t);
            }
        }
        if (PyJson.Dumps(after) != PyJson.Dumps(before))
        {
            db.Tx(() => db.MetaSet(EDITOR_HUNG_KEY, PyJson.Dumps(after)));
        }
    }
}
