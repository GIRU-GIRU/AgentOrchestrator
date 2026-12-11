using System.Text;
using System.Text.RegularExpressions;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator.Core;

/// <summary>
/// orch.py's command classification, regex for regex. Segments are split without regard to quoting
/// and a reader as the first word skips its segment; both quirks are kept from orch.py on purpose (orchestrator-port.md, *Known fixes still to make*).
/// </summary>
public static partial class Classifier
{
    public const string READ_ONLY_MARKER = "ORCH: read-only";
    public const int READ_ONLY_HEADER_BYTES = 2000;

    private const RegexOptions I = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public static readonly HashSet<string> READERS =
    [
        "grep", "rg", "egrep", "fgrep", "cat", "head", "tail", "less", "more", "ls", "dir", "echo", "printf", "find",
        "findstr", "sed", "awk", "wc", "sort", "uniq", "cut", "tr", "diff", "file", "stat", "select-string", "sls",
        "get-content", "gc", "type", "get-childitem", "gci", "test-path", "get-item", "resolve-path", "write-output",
        "write-host", "git", "jq", "xxd", "strings", "basename", "dirname", "realpath", "readlink", "which", "where",
        "get-command", "tasklist", "get-process", "get-ciminstance", "gwmi", "get-wmiobject", "wmic", "measure-object",
        "select-object", "format-table", "ft", "out-string", "convertto-json", "convertfrom-json", "tee", "column", "nl",
        "split-path", "join-path", "md5sum", "sha256sum", "certutil", "get-filehash", "where-object", "?",
    ];

    public static readonly HashSet<string> DATA_WRITERS = ["cat", "tee"];

    public static readonly HashSet<string> LEADING_NOISE =
        ["then", "do", "else", "elif", "time", "exec", "env", "sudo", "if", "while", "until", "!", "try", "foreach", "&", ".", "call", "start"];

    public static readonly HashSet<string> P4_OPTS_WITH_ARG = ["-c", "-u", "-p", "-P", "-H", "-d", "-C", "-Q", "-L", "-x", "-z", "-r", "-v", "-I"];

    public static readonly HashSet<string> P4_CONTENT =
        ["sync", "revert", "unshelve", "resolve", "integrate", "integ", "merge", "copy", "move", "rename", "delete", "undo", "clean", "unzip"];

    public static readonly HashSet<string> P4_META =
        ["submit", "reconcile", "shelve", "reopen", "change", "changelist", "edit", "add", "lock", "unlock", "fix", "flush", "label", "tag"];

    private static readonly Dictionary<string, int> RANK = new()
    {
        [""] = 0, ["inspect"] = 1, ["free"] = 2, ["p4"] = 3, ["test"] = 4, ["deploy"] = 5, ["editor"] = 6, ["sync"] = 6, ["build"] = 7,
    };

    [GeneratedRegex(@"\bBuild\.(bat|sh)\b|RunUAT|RunUBT|UnrealBuildTool|UnrealHeaderTool", I)]
    private static partial Regex RxBuild();

    [GeneratedRegex(@"(?<!No)LiveCoding(?!Console)|SendKeys", I)]
    private static partial Regex RxLiveCode();

    [GeneratedRegex(@"UnrealEditor(-Cmd)?\.exe|UnrealEditor-Cmd\b", I)]
    private static partial Regex RxEditorExe();

    [GeneratedRegex(@"ue_python\.py|(localhost|127\.0\.0\.1):8000/mcp|remote_execution", I)]
    private static partial Regex RxEditorRpc();

    [GeneratedRegex(@"ue_python\.py[""']?\s+((?:--\S+\s+)*)[""']?([^\s""']+\.py)\b", I)]
    private static partial Regex RxUePythonScript();

    [GeneratedRegex(@"StartPIE|StartPlaySession|RequestPlaySession|editor_play_simulate|editor_request_begin_play|play_in_editor", I)]
    public static partial Regex RxPieStart();

    [GeneratedRegex(@"StopPIE|StopPlaySession|RequestEndPlayMap|editor_end_play|editor_request_end_play", I)]
    public static partial Regex RxPieStop();

    [GeneratedRegex(@"\b(Stop-Process|taskkill|kill|spps)\b", I)]
    private static partial Regex RxKill();

    [GeneratedRegex(@"<<-?\s*(['""]?)([A-Za-z_][A-Za-z0-9_]*)\1")]
    private static partial Regex RxHeredoc();

    [GeneratedRegex(@"\n|;|&&|\|\||\||\{|\}")]
    private static partial Regex RxSegmentSplit();

    [GeneratedRegex(@"[^\s(){}]+")]
    private static partial Regex RxWord();

    [GeneratedRegex(@"^\$?[a-z_][a-z0-9_]*=")]
    private static partial Regex RxAssignment();

    [GeneratedRegex(@"[\\/]")]
    private static partial Regex RxSlash();

    [GeneratedRegex(@"""[^""]*""|'[^']*'|\S+")]
    private static partial Regex RxP4Token();

    [GeneratedRegex(@"-singlefile", I)]
    private static partial Regex RxSingleFile();

    [GeneratedRegex(@"(^|[\s'""])-(game|server)\b", I)]
    private static partial Regex RxGameFlag();

    [GeneratedRegex(@"(localhost|127\.0\.0\.1):8000/mcp|remote_execution", I)]
    private static partial Regex RxRpcTransport();

    [GeneratedRegex(@"^/([a-zA-Z])/(.*)$", RegexOptions.Singleline)]
    private static partial Regex RxMsysDrive();

    [GeneratedRegex(@"(?:-Id|/PID|-p|\bkill(?:\s+-\d+)?)\s+(\d+)", I)]
    private static partial Regex RxKillPid();

    public static string[] SplitSegments(string text)
    {
        return RxSegmentSplit().Split(text);
    }

    public static string FirstWord(string segment)
    {
        foreach (Match m in RxWord().Matches(segment))
        {
            var lw = PyStr.StripChars(m.Value, "&\"'").ToLowerInvariant();
            if (lw.Length == 0 || LEADING_NOISE.Contains(lw) || RxAssignment().IsMatch(lw))
            {
                continue;
            }
            var parts = RxSlash().Split(lw);
            var b = parts[^1];
            if (b.EndsWith(".exe", StringComparison.Ordinal))
            {
                b = b[..^4];
            }
            return b;
        }
        return "";
    }

    /// <summary>Heredoc bodies fed to cat/tee are file contents, not commands.</summary>
    public static string StripDataHeredocs(string cmd)
    {
        var lines = cmd.Split('\n');
        var output = new List<string>();
        var i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            output.Add(line);
            var m = RxHeredoc().Match(line);
            if (m.Success)
            {
                var delim = m.Groups[2].Value;
                var segment = RxSegmentSplit().Split(line[..m.Index])[^1];
                var isData = DATA_WRITERS.Contains(FirstWord(segment));
                var j = i + 1;
                while (j < lines.Length && PyStr.Strip(lines[j]) != delim)
                {
                    if (!isData)
                    {
                        output.Add(lines[j]);
                    }
                    j++;
                }
                i = j + 1;
                continue;
            }
            i++;
        }
        return string.Join('\n', output);
    }

    /// <summary>A ue_python script whose header declares READ_ONLY_MARKER only reads editor state; it must be named by a literal path.</summary>
    public static bool ReadOnlyRpc(string segment, string project)
    {
        if (RxRpcTransport().IsMatch(segment))
        {
            return false;
        }
        var m = RxUePythonScript().Match(segment);
        if (!m.Success || PyStr.Strip(m.Groups[1].Value).Length > 0)
        {
            return false;
        }
        var path = m.Groups[2].Value;
        if (path.Contains('$') || path.Contains('%'))
        {
            return false;
        }
        var drive = RxMsysDrive().Match(path);
        if (drive.Success)
        {
            path = drive.Groups[1].Value + ":/" + drive.Groups[2].Value;
        }
        if (!PyPath.IsAbs(path))
        {
            path = PyPath.Join(project, path);
        }
        try
        {
            return ReadTextHead(path, READ_ONLY_HEADER_BYTES).Contains(READ_ONLY_MARKER, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>open(path, encoding='utf-8', errors='replace').read(chars): universal newlines, counted in code points.</summary>
    public static string ReadTextHead(string path, int chars)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[Math.Max(16384, chars * 8)];
        var read = 0;
        int n;
        while (read < buffer.Length && (n = stream.Read(buffer, read, buffer.Length - read)) > 0)
        {
            read += n;
        }
        var text = PyStr.TranslateNewlines(Encoding.UTF8.GetString(buffer, 0, read));
        return PyStr.Head(text, chars);
    }

    public static (string? Verb, List<string> Args) P4Verb(string segment)
    {
        var tokens = RxP4Token().Matches(segment).Select(m => m.Value).ToList();
        int? idx = null;
        for (var k = 0; k < tokens.Count; k++)
        {
            var b = RxSlash().Split(PyStr.StripChars(tokens[k], "\"'&").ToLowerInvariant())[^1];
            if (b is "p4" or "p4.exe")
            {
                idx = k;
                break;
            }
        }
        if (idx is null)
        {
            return (null, []);
        }
        var i = idx.Value + 1;
        while (i < tokens.Count && tokens[i].StartsWith('-'))
        {
            i += P4_OPTS_WITH_ARG.Contains(tokens[i]) ? 2 : 1;
        }
        if (i >= tokens.Count)
        {
            return (null, []);
        }
        return (tokens[i].ToLowerInvariant(), tokens.Skip(i + 1).ToList());
    }

    public static bool P4IsHarmless(string verb, List<string> args)
    {
        return args.Any(a => a is "-k" or "-n") || (verb == "revert" && args.Contains("-a"));
    }

    private static int Rank(string? category)
    {
        return RANK[category ?? ""];
    }

    public static Classification ClassifyCommand(string? cmd, Snapshot? snap, OrchProject project)
    {
        var best = Classification.None();
        foreach (var segment in RxSegmentSplit().Split(StripDataHeredocs(cmd ?? "")))
        {
            if (PyStr.Strip(segment).Length == 0)
            {
                continue;
            }
            var first = FirstWord(segment);
            var result = Classification.None();
            if (first == "p4")
            {
                var (verb, args) = P4Verb(segment);
                if (verb is not null && P4_CONTENT.Contains(verb))
                {
                    if (P4IsHarmless(verb, args))
                    {
                        result = new Classification("p4", "P4", new PyDict { ["p4verb"] = verb });
                    }
                    else
                    {
                        result = new Classification("sync", "Sync", new PyDict { ["p4verb"] = verb, ["p4args"] = args.Cast<object?>().ToList() });
                    }
                }
                else if (verb is not null && P4_META.Contains(verb))
                {
                    result = new Classification("p4", "P4", new PyDict { ["p4verb"] = verb });
                }
            }
            else if (READERS.Contains(first))
            {
                continue;
            }
            else
            {
                if (RxBuild().IsMatch(segment))
                {
                    result = RxSingleFile().IsMatch(segment) ? new Classification("free", null, new PyDict()) : new Classification("build", "Build", new PyDict());
                }
                else if (RxLiveCode().IsMatch(segment))
                {
                    result = new Classification("build", "Build", new PyDict { ["livecoding"] = true });
                }
                else if (RxKill().IsMatch(segment) && (project.RxUeWord.IsMatch(segment) || KillsUePid(segment, snap, project)))
                {
                    result = new Classification("editor", "Editor", new PyDict { ["kill"] = true });
                }
                else if (RxEditorExe().IsMatch(segment))
                {
                    result = RxGameFlag().IsMatch(segment) ? new Classification("test", "Test", new PyDict()) : new Classification("editor", "Editor", new PyDict());
                }
                else if (project.RxGameExe.IsMatch(segment))
                {
                    result = new Classification("test", "Test", new PyDict());
                }
                else if (project.RxDeploy.IsMatch(segment))
                {
                    result = new Classification("deploy", "Deploy", new PyDict());
                }
                else if (RxEditorRpc().IsMatch(segment) || RxPieStart().IsMatch(segment) || RxPieStop().IsMatch(segment))
                {
                    if (!RxPieStart().IsMatch(segment) && !RxPieStop().IsMatch(segment) && ReadOnlyRpc(segment, project.Root))
                    {
                        result = new Classification("inspect", null, new PyDict { ["read_only"] = true });
                    }
                    else
                    {
                        result = new Classification("editor", "Editor", new PyDict());
                    }
                }
                if (result.Category is "editor" or "build")
                {
                    if (RxPieStart().IsMatch(segment))
                    {
                        result.Flags["pie_start"] = true;
                    }
                    if (RxPieStop().IsMatch(segment))
                    {
                        result.Flags["pie_stop"] = true;
                    }
                }
            }
            if (Rank(result.Category) > Rank(best.Category))
            {
                best = result;
            }
            else if (result.Category is not null && result.Category == best.Category)
            {
                best.Flags.Update(result.Flags);
            }
        }
        return best;
    }

    private static bool KillsUePid(string segment, Snapshot? snap, OrchProject project)
    {
        if (snap is null)
        {
            return false;
        }
        foreach (Match m in RxKillPid().Matches(segment))
        {
            if (!PyInt.TryParseBig(m.Groups[1].Value, out var big) || big < int.MinValue || big > int.MaxValue)
            {
                continue;
            }
            var p = snap.Get((int)big);
            if (p is not null && UnrealProcesses.IsCandidate(p, project) && UnrealProcesses.Kind(p.Name, snap.Cmd(p.Pid), project) is not null)
            {
                return true;
            }
        }
        return false;
    }

    public static Classification ClassifyTool(string tool, object? toolInput, Snapshot? snap, OrchProject project)
    {
        if (tool.StartsWith("mcp__unreal", StringComparison.Ordinal))
        {
            var blob = PyJson.Dumps(PyValue.Or(toolInput, new PyDict()));
            if (blob.Contains("IsPIERunning", StringComparison.Ordinal) || !tool.EndsWith("call_tool", StringComparison.Ordinal))
            {
                return new Classification("inspect", null, new PyDict());
            }
            var flags = new PyDict();
            if (RxPieStart().IsMatch(blob))
            {
                flags["pie_start"] = true;
            }
            if (RxPieStop().IsMatch(blob))
            {
                flags["pie_stop"] = true;
            }
            return new Classification("editor", "Editor", flags);
        }
        if (tool is "Bash" or "PowerShell")
        {
            var input = PyValue.AsDict(PyValue.Or(toolInput, new PyDict()));
            var command = PyValue.Or(input.Get("command"), "");
            return ClassifyCommand(PyValue.AsStr(command), snap, project);
        }
        return Classification.None();
    }
}
