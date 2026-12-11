using System.Text.Json;
using System.Text.RegularExpressions;
using AgentManager.Core.Transcripts;
using AgentManager.Core.Windows;

namespace AgentManager.Core.Antigravity;

/// <summary>An <c>agy.exe</c> not started by another one: a window, or a server nobody can tell apart from one.</summary>
public sealed record AgyWindow(int Pid, string? NamedConversation);

/// <summary>A conversation the liveness scan considers: one with a running turn or a recent write.</summary>
public sealed record AgyCandidate(string Id, DateTimeOffset LastWrite, bool IsTurnOpen);

public sealed record AgyPlacement(bool IsAlive, int? Pid, string Why);

/// <summary>
/// Which window shows a conversation. The CLI keeps no registry the manager can read for sure, and it can run a shared server
/// (<c>--server</c>, <c>AGY_ENABLE_SHARED_SERVER</c>) that serves several windows, so a guess could put a card on that server, whose
/// Close would end every conversation in it. A card is therefore given a window only on evidence that names that one conversation:
/// a process that alone holds the conversation's files (Restart Manager), a presence file naming both, or a command line that resumes
/// it. Anything else is alive with no window (Raise and Close say so) while some <c>agy.exe</c> runs and the conversation is mid-turn
/// (and written within <see cref="STALE_TURN"/>) or was written in the last <see cref="RECENT_WRITE"/>.
/// </summary>
public static partial class AntigravityWindows
{
    public const string EXE = "agy.exe";

    public static readonly TimeSpan RECENT_WRITE = TimeSpan.FromMinutes(15);

    /// <summary>A turn left open this long with no write is a window that died mid-turn, not a long command: without it such a card stayed green while any other agy ran.</summary>
    public static readonly TimeSpan STALE_TURN = TimeSpan.FromHours(3);

    [GeneratedRegex(@"(?:--conversation|(?<=\s|^)-c)(?:=|\s+)""?([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})")]
    private static partial Regex ConversationArgument();

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex ConversationId();

    /// <summary>The conversation a command line resumes: <c>agy --conversation=&lt;id&gt;</c>, <c>--conversation &lt;id&gt;</c> or <c>-c &lt;id&gt;</c>.</summary>
    public static string? ConversationOf(string? commandLine)
    {
        var match = commandLine is null ? null : ConversationArgument().Match(commandLine);
        return match is { Success: true } ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    /// <summary>A shared server or daemon (<c>--server</c>, the binary's <c>cli-daemon</c>): it serves several windows, so it is never one.</summary>
    public static bool IsServer(string? commandLine)
    {
        return commandLine is not null && (ServerArgument().IsMatch(commandLine) || commandLine.Contains("daemon", StringComparison.OrdinalIgnoreCase));
    }

    [GeneratedRegex(@"(?:^|\s)--?server(?:[=\s]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ServerArgument();

    public static List<AgyWindow> Windows(ProcessTable processes)
    {
        return processes.Named(EXE)
            .Where(process => processes.Get(process.ParentPid) is not { } parent || !parent.Exe.Equals(EXE, StringComparison.OrdinalIgnoreCase))
            .Select(process => (process.Pid, CommandLine: processes.CommandLine(process.Pid)))
            .Where(process => !IsServer(process.CommandLine))
            .Select(process => new AgyWindow(process.Pid, ConversationOf(process.CommandLine)))
            .ToList();
    }

    /// <summary>
    /// A presence file names a conversation (its file name or a field) and the process showing it (a <c>pid</c> field, or the whole
    /// file a number). The format is not documented, so anything else is ignored.
    /// </summary>
    public static (string? Conversation, int? Pid) ReadPresence(string fileName, string content)
    {
        var conversation = ConversationId().Match(fileName) is { Success: true } named ? named.Value.ToLowerInvariant() : null;
        var text = content.Trim();
        if (int.TryParse(text, out var bare))
        {
            return (conversation, bare);
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            var pid = (int)new[] { root.Num("pid"), root.Num("PID"), root.Num("processId") }.FirstOrDefault(number => number is > 0 and <= int.MaxValue);
            var inside = root.Str("conversationId") ?? root.Str("conversation_id") ?? root.Str("ConversationID") ?? root.Str("conversation");
            var id = inside is not null && ConversationId().Match(inside) is { Success: true } found ? found.Value.ToLowerInvariant() : conversation;
            return (id, pid > 0 ? pid : null);
        }
        catch (JsonException)
        {
            return (conversation, null);
        }
    }

    /// <param name="holders">The window pids holding each conversation's files.</param>
    /// <param name="presence">The window pids a presence file gives for each conversation.</param>
    public static Dictionary<string, AgyPlacement> Place(IReadOnlyList<AgyCandidate> candidates, IReadOnlyList<AgyWindow> windows,
        IReadOnlyDictionary<string, IReadOnlyList<int>> holders, IReadOnlyDictionary<string, IReadOnlyList<int>> presence, DateTimeOffset now)
    {
        var windowPids = windows.Select(window => window.Pid).ToHashSet();
        var conversationsHeld = holders
            .SelectMany(pair => pair.Value.Where(windowPids.Contains).Distinct().Select(pid => (Pid: pid, Conversation: pair.Key)))
            .GroupBy(pair => pair.Pid)
            .ToDictionary(group => group.Key, group => group.Select(pair => pair.Conversation).Distinct().Count());
        var placements = new Dictionary<string, AgyPlacement>();
        foreach (var candidate in candidates)
        {
            var held = holders.GetValueOrDefault(candidate.Id)?.Where(windowPids.Contains).Distinct().ToList() ?? [];
            var onlyHolder = held.Count == 1 && conversationsHeld.GetValueOrDefault(held[0]) == 1 ? held[0] : (int?)null;
            if (onlyHolder is { } holder)
            {
                placements[candidate.Id] = new(true, holder, $"window {holder} alone holds its files");
                continue;
            }

            if (held.Count > 0)
            {
                placements[candidate.Id] = new(true, null, $"held by {string.Join(", ", held)}, which also hold other conversations (a shared server?), so no window is known");
                continue;
            }

            var present = presence.GetValueOrDefault(candidate.Id)?.Where(windowPids.Contains).Distinct().ToList() ?? [];
            if (present.Count == 1)
            {
                placements[candidate.Id] = new(true, present[0], $"its presence file names window {present[0]}");
                continue;
            }

            var resuming = windows.Where(window => window.NamedConversation == candidate.Id && !conversationsHeld.ContainsKey(window.Pid)).ToList();
            if (resuming.Count == 1)
            {
                placements[candidate.Id] = new(true, resuming[0].Pid, $"window {resuming[0].Pid}'s command line resumes it");
                continue;
            }

            var quiet = now - candidate.LastWrite;
            var isRecent = quiet < RECENT_WRITE || (candidate.IsTurnOpen && quiet < STALE_TURN);
            placements[candidate.Id] = windows.Count > 0 && isRecent
                ? new(true, null, candidate.IsTurnOpen ? "mid-turn while an agy window runs; no window names it" : "written in the last 15 minutes while an agy window runs; no window names it")
                : new(false, null, windows.Count == 0 ? "no agy window runs" : "no window names it and it has not been written for 15 minutes");
        }

        return placements;
    }
}
