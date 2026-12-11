using System.Text.Json;
using System.Text.RegularExpressions;
using AgentManager.Core.Chat;
using AgentManager.Core.Diagnostics;
using AgentManager.Core.Model;
using AgentManager.Core.State;
using AgentManager.Core.Transcripts;
using AgentManager.Core.Windows;

namespace AgentManager.Core.Antigravity;

/// <summary>
/// Google's Antigravity CLI (<c>agy</c>, the Gemini Neon models) on this machine, from its app data folder
/// (<c>~/.gemini/antigravity-cli</c>): each conversation's <c>brain/&lt;id&gt;/.system_generated/logs/transcript.jsonl</c>
/// (<see cref="AntigravityLines"/>), the folder each was started in from <c>history.jsonl</c>, a name given with <c>/rename</c> from
/// <c>annotations/&lt;id&gt;.pbtxt</c>, and which window shows it (<see cref="AntigravityWindows"/>). It reads only the CLI's folder,
/// never the editor's (<c>~/.gemini/antigravity</c>).
/// </summary>
public sealed partial class AntigravitySource
{
    public const string KEY_PREFIX = "agy:";

    public const string KIND_NAME = "Neon";

    private const string TRANSCRIPT = "transcript.jsonl";

    private const int USAGE_POINTS = 90;

    private const int PRESENCE_MAX_BYTES = 4096;

    private static readonly TimeSpan DISCOVERY_PERIOD = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan HOLDER_PERIOD = TimeSpan.FromSeconds(4);

    public static readonly TimeSpan HOLDER_RECHECK = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan STALE_SUBAGENT = TimeSpan.FromMinutes(30);

    private static readonly Lazy<string> COMMAND = new(() => Launcher.AgentCommand(AgentKind.Antigravity));

    private readonly string? root;

    private readonly Dictionary<string, AntigravityConversation> conversations = [];

    private readonly Dictionary<string, string> workspaces = [];

    private readonly JsonlTail? history;

    private DateTimeOffset nextDiscovery;

    private DateTimeOffset nextHolderScan;

    private string? loggedWindows;

    private string? loggedFailure;

    /// <param name="appDataDir">The CLI's app data folder, or null for none (the tests, a machine without it).</param>
    public AntigravitySource(string? appDataDir)
    {
        root = appDataDir;
        history = appDataDir is null ? null : new JsonlTail(Path.Combine(appDataDir, "history.jsonl"));
    }

    /// <summary>Where the CLI keeps its data: its own override variables (named in the binary), else <c>~/.gemini/antigravity-cli</c>.</summary>
    public static string DefaultDirectory()
    {
        var overridden = Environment.GetEnvironmentVariable("ANTIGRAVITY_APP_DATA_DIR") ?? Environment.GetEnvironmentVariable("JETSKI_APP_DATA_DIR");
        return string.IsNullOrWhiteSpace(overridden)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli")
            : overridden;
    }

    [GeneratedRegex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    private static partial Regex ConversationFolder();

    [GeneratedRegex(@"(?m)^\s*(?:\w*title|name|display_name|custom_name)\s*:\s*""((?:[^""\\]|\\.)*)""")]
    private static partial Regex AnnotationName();

    /// <summary>Never throws: a folder agy deletes or locks mid-read must not stop the Claude and Codex cards, which the same tick builds.</summary>
    public void Poll(ProcessTable processes, ChatLog chat, ManagerStore store, Func<string, string> nameOf, DateTimeOffset now)
    {
        if (root is null || !Directory.Exists(root))
        {
            return;
        }

        try
        {
            PollFolder(processes, chat, store, nameOf, now);
            loggedFailure = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (exception.Message != loggedFailure)
            {
                loggedFailure = exception.Message;
                AppLog.Warn("agent", $"antigravity: reading {root} failed, its cards keep what they had: {exception.Message}");
            }
        }
    }

    private void PollFolder(ProcessTable processes, ChatLog chat, ManagerStore store, Func<string, string> nameOf, DateTimeOffset now)
    {

        if (now >= nextDiscovery)
        {
            nextDiscovery = now + DISCOVERY_PERIOD;
            Discover(store, now);
            ReadHistory();
            foreach (var conversation in conversations.Values)
            {
                ReadAnnotation(conversation);
            }
        }

        foreach (var gone in conversations.Values.Where(c => !File.Exists(c.Reader.Path)).ToList())
        {
            conversations.Remove(gone.Id);
            AppLog.Info("agent", $"antigravity {NameOf(gone)} ({gone.Id}): its transcript was deleted, so its card goes");
        }

        foreach (var conversation in conversations.Values)
        {
            if (!conversation.Reader.HasNewData())
            {
                continue;
            }

            var written = LastWrite(conversation.Reader.Path);
            conversation.LastWrite = written;
            foreach (var line in conversation.Reader.ReadNewLines())
            {
                AntigravityLines.Apply(line, conversation, chat, nameOf, written);
            }

            ReportReading(conversation);
        }

        if (now >= nextHolderScan)
        {
            nextHolderScan = now + HOLDER_PERIOD;
            UpdateLiveness(processes, now);
        }
    }

    public IEnumerable<AgentSnapshot> Snapshots(DateTimeOffset now)
    {
        var children = conversations.Values.Where(c => c.IsSubagent && c.ParentId is not null).ToLookup(c => c.ParentId!);
        foreach (var conversation in conversations.Values)
        {
            var hasActivity = conversation.Tracker.LastPromptAt is not null || conversation.Tracker.TotalTokens > 0;
            if (conversation.IsSubagent || !hasActivity)
            {
                continue;
            }

            yield return Snapshot(conversation, NameOf(conversation), children[conversation.Id], now);
        }
    }

    /// <summary>One conversation as a card, from what its transcript said (the tests replay fixture lines through it).</summary>
    internal static AgentSnapshot Snapshot(AntigravityConversation conversation, string name, IEnumerable<AntigravityConversation> children, DateTimeOffset now)
    {
        var tracker = conversation.Tracker;
        var isWorking = conversation.IsAlive && tracker.TurnOpen;
        return new AgentSnapshot
        {
            Key = KEY_PREFIX + conversation.Id,
            Kind = AgentKind.Antigravity,
            SessionId = conversation.Id,
            Name = name,
            Title = tracker.LastPromptText ?? tracker.FirstPrompt,
            Cwd = tracker.Cwd,
            Model = AntigravityLines.PrettyModel(tracker.Model),
            Effort = tracker.Effort,
            Surface = Delivery.CONSOLE_SURFACE,
            Pid = conversation.IsAlive ? conversation.Pid : null,
            Shell = conversation.Shell,
            IsAlive = conversation.IsAlive,
            IsWorking = isWorking,
            IsProcessBusy = isWorking,
            HasPrompt = tracker.LastPromptAt is not null,
            WaitingFor = conversation.IsAlive && tracker.PendingQuestion ? "question" : null,
            NeedsInputSince = tracker.PendingQuestion ? tracker.QuestionAt : tracker.TurnEndedAt,
            StartedAt = tracker.FirstEventAt ?? now,
            FirstEventAt = tracker.FirstEventAt,
            LastEventAt = tracker.LastEventAt ?? now,
            LastPromptAt = tracker.LastPromptAt,
            TurnStartedAt = tracker.TurnStartedAt,
            Prompts = tracker.RecentPrompts,
            ListeningOn = conversation.IsAlive ? tracker.ListeningOn : null,
            IsWaitingOnBridge = isWorking && tracker.IsWaitingOnBridge,
            BridgeChannels = tracker.BridgeChannels,
            Tokens = tracker.Tokens,
            SubagentTokens = children.Sum(c => c.Tracker.TotalTokens),
            Split = tracker.Split,
            Spark = tracker.Spark(now),
            UsageProfile = tracker.UsageProfile(conversation.IsAlive ? now : tracker.LastEventAt ?? now, USAGE_POINTS),
            CurrentTool = isWorking ? tracker.CurrentTool : null,
            RecentTools = tracker.RecentTools,
            LastText = tracker.LastText,
            LastTextAt = tracker.LastTextAt,
            AsksQuestion = tracker.QuestionAt is not null && tracker.QuestionAt >= tracker.LastPromptAt,
            QuestionText = tracker.QuestionText,
            QuestionAt = tracker.QuestionAt,
            PendingQuestion = conversation.IsAlive && tracker.PendingQuestion,
            AnsweredAt = tracker.AnsweredAt,
            Subagents = children
                .Select(c => new SubagentInfo(c.Id, "agent", c.Tracker.FirstPrompt ?? "subagent",
                    conversation.IsAlive && c.Tracker.TurnOpen && c.Tracker.LastEventAt > now - STALE_SUBAGENT,
                    c.Tracker.LastEventAt, c.Tracker.TotalTokens, c.Tracker.FirstEventAt, c.Tracker.LastText,
                    c.Tracker.CurrentTool is { } tool ? tool.Name + " " + tool.Detail : null))
                .OrderByDescending(s => s.LastActivity)
                .ToArray(),
            TranscriptPath = conversation.Reader.Path,
            ResumeCommand = ResumeCommandFor(conversation.Id),
        };
    }

    public static string ResumeCommandFor(string conversationId)
    {
        return COMMAND.Value + " --conversation=" + conversationId;
    }

    public void CollectNames(IDictionary<string, string> names)
    {
        foreach (var conversation in conversations.Values)
        {
            names[KEY_PREFIX + conversation.Id] = NameOf(conversation);
        }
    }

    private string NameOf(AntigravityConversation conversation)
    {
        var name = conversation.Name ?? Json.OneLine(conversation.Tracker.FirstPrompt, 60);
        return string.IsNullOrWhiteSpace(name) ? "neon-" + conversation.Id[..4] : name;
    }

    private void Discover(ManagerStore store, DateTimeOffset now)
    {
        var brain = Path.Combine(root!, "brain");
        if (!Directory.Exists(brain))
        {
            return;
        }

        var trackSince = now - TimeSpan.FromHours(store.Settings.HistoryHours);
        foreach (var folder in Directory.EnumerateDirectories(brain))
        {
            var id = Path.GetFileName(folder).ToLowerInvariant();
            if (!ConversationFolder().IsMatch(id) || conversations.ContainsKey(id))
            {
                continue;
            }

            var transcript = Path.Combine(folder, ".system_generated", "logs", TRANSCRIPT);
            if (!File.Exists(transcript))
            {
                continue;
            }

            var written = LastWrite(transcript);
            var key = KEY_PREFIX + id;
            if (store.IsDismissed(key, written) || (written < trackSince && !store.IsKnown(key)))
            {
                continue;
            }

            conversations[id] = new AntigravityConversation(id, transcript) { LastWrite = written };
        }
    }

    /// <summary><c>history.jsonl</c>: <c>{display, timestamp, workspace, conversationId}</c> a line, appended per prompt; print-mode runs write none.</summary>
    private void ReadHistory()
    {
        if (history is null)
        {
            return;
        }

        foreach (var line in history.ReadNewLines())
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var entry = document.RootElement;
                var id = entry.Str("conversationId") ?? entry.Str("conversation_id");
                var workspace = entry.Str("workspace") ?? entry.Str("cwd");
                if (id is not null && !string.IsNullOrWhiteSpace(workspace))
                {
                    workspaces[id.ToLowerInvariant()] = FromUri(workspace);
                }
            }
            catch (JsonException)
            {
            }
        }

        foreach (var conversation in conversations.Values)
        {
            conversation.Tracker.Cwd ??= workspaces.GetValueOrDefault(conversation.Id);
        }
    }

    private static string FromUri(string workspace)
    {
        return Uri.TryCreate(workspace, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : workspace;
    }

    private void ReadAnnotation(AntigravityConversation conversation)
    {
        var path = Path.Combine(root!, "annotations", conversation.Id + ".pbtxt");
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LastWriteTimeUtc == conversation.AnnotationWrite)
            {
                return;
            }

            conversation.AnnotationWrite = info.LastWriteTimeUtc;
            using var stream = JsonlTail.OpenShared(path);
            using var reader = new StreamReader(stream);
            var buffer = new char[PRESENCE_MAX_BYTES];
            var count = reader.ReadBlock(buffer, 0, buffer.Length);
            conversation.Name = ReadAnnotationName(new string(buffer, 0, count)) ?? conversation.Name;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The name in an annotation's protobuf text (<c>title: "..."</c>); the field's name is not documented, so any title or name field counts.</summary>
    internal static string? ReadAnnotationName(string text)
    {
        var match = AnnotationName().Match(text);
        return match.Success && match.Groups[1].Value.Trim() is { Length: > 0 } name ? Regex.Unescape(name) : null;
    }

    private void UpdateLiveness(ProcessTable processes, DateTimeOffset now)
    {
        var windows = AntigravityWindows.Windows(processes);
        var description = string.Join(", ", windows.Select(w => w.Pid + (w.NamedConversation is null ? "" : " -c " + w.NamedConversation[..8])));
        if (description != loggedWindows)
        {
            loggedWindows = description;
            AppLog.Info("agent", $"antigravity: agy windows {(windows.Count == 0 ? "none" : description)}");
        }

        var candidates = conversations.Values
            .Where(c => !c.IsSubagent && (c.Tracker.TurnOpen || now - c.LastWrite < TimeSpan.FromHours(24)))
            .Select(c => new AgyCandidate(c.Id, c.LastWrite, c.Tracker.TurnOpen))
            .ToList();
        var holders = new Dictionary<string, IReadOnlyList<int>>();
        var presence = new Dictionary<string, IReadOnlyList<int>>();
        if (windows.Count > 0)
        {
            var recent = candidates.Where(c => now - c.LastWrite < (c.IsTurnOpen ? AntigravityWindows.STALE_TURN : AntigravityWindows.RECENT_WRITE)).Select(c => c.Id).ToHashSet();
            var under = string.Join(',', windows.Select(w => w.Pid).Order());
            foreach (var id in recent)
            {
                var conversation = conversations[id];
                if (conversation.Holders is not { } known || known.Under != under || known.Write != conversation.LastWrite || now - known.At > HOLDER_RECHECK)
                {
                    known = (under, conversation.LastWrite, now, FilesOf(id).SelectMany(file => FileHolders.Pids(file) ?? []).Distinct().ToList());
                    conversation.Holders = known;
                }

                if (known.Pids.Count > 0)
                {
                    holders[id] = known.Pids;
                }
            }

            foreach (var (id, pid) in ReadPresence())
            {
                presence[id] = presence.TryGetValue(id, out var known) ? [.. known, pid] : [pid];
            }
        }

        var placements = AntigravityWindows.Place(candidates, windows, holders, presence, now);
        foreach (var conversation in conversations.Values)
        {
            var placement = placements.GetValueOrDefault(conversation.Id) ?? new AgyPlacement(false, null, "not written for a day");
            conversation.IsAlive = placement.IsAlive;
            conversation.Pid = placement.Pid;
            if (placement.Pid is { } pid)
            {
                conversation.Shell = new[] { pid }.Concat(processes.Ancestors(pid).Select(p => p.Pid)).Select(p => Launcher.ShellOf(p, processes)).FirstOrDefault(s => s is not null) ?? conversation.Shell;
            }

            var said = (placement.IsAlive ? "alive: " : "closed: ") + placement.Why;
            if (said != conversation.Placement && (placement.IsAlive || conversation.Placement is not null))
            {
                conversation.Placement = said;
                AppLog.Info("agent", $"antigravity {NameOf(conversation)} ({conversation.Id}): {said}");
            }
        }
    }

    /// <summary>
    /// What a conversation's transcript was read as, logged once and again when a new step type or status shows: the format was
    /// learned without a real session, so the first real one is checked here (a status the binary did not name is flagged).
    /// </summary>
    private void ReportReading(AntigravityConversation conversation)
    {
        var types = string.Join(",", conversation.SeenTypes.Order());
        var statuses = string.Join(",", conversation.SeenStatuses.Order());
        var said = types + "|" + statuses;
        if (said == conversation.Reported)
        {
            return;
        }

        conversation.Reported = said;
        var unknown = conversation.SeenStatuses.Where(status => !AntigravityLines.KNOWN_STATUSES.Contains(status)).ToList();
        var line = $"antigravity {conversation.Id}: {conversation.LinesUsed} of {conversation.LinesRead} lines were steps; types {types}; statuses {statuses}"
            + (unknown.Count > 0 ? $"; statuses the parser does not know: {string.Join(",", unknown)}" : "")
            + (conversation.Tracker.LastPromptAt is null && conversation.Tracker.TotalTokens == 0 ? "; no prompt or tokens yet, so no card" : "");
        if (unknown.Count > 0 || conversation.LinesUsed < conversation.LinesRead)
        {
            AppLog.Warn("agent", line);
        }
        else
        {
            AppLog.Info("agent", line);
        }
    }

    /// <summary>The files a window showing the conversation may hold open: its transcript, its conversation database, and presence files naming it.</summary>
    private IEnumerable<string> FilesOf(string id)
    {
        if (conversations.GetValueOrDefault(id) is { } conversation)
        {
            yield return conversation.Reader.Path;
        }

        var database = Path.Combine(root!, "conversations", id + ".db");
        if (File.Exists(database))
        {
            yield return database;
        }

        var presence = Path.Combine(root!, "presence");
        if (Directory.Exists(presence))
        {
            foreach (var file in Directory.EnumerateFiles(presence, "*" + id + "*"))
            {
                yield return file;
            }
        }
    }

    private IEnumerable<(string Id, int Pid)> ReadPresence()
    {
        var folder = Path.Combine(root!, "presence");
        if (!Directory.Exists(folder))
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(folder))
        {
            string content;
            try
            {
                if (new FileInfo(file).Length > PRESENCE_MAX_BYTES)
                {
                    continue;
                }

                using var stream = JsonlTail.OpenShared(file);
                using var reader = new StreamReader(stream);
                content = reader.ReadToEnd();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (AntigravityWindows.ReadPresence(Path.GetFileName(file), content) is { Conversation: { } id, Pid: { } pid })
            {
                yield return (id, pid);
            }
        }
    }

    private static DateTimeOffset LastWrite(string path)
    {
        try
        {
            return File.GetLastWriteTime(path);
        }
        catch (IOException)
        {
            return DateTimeOffset.MinValue;
        }
    }
}
