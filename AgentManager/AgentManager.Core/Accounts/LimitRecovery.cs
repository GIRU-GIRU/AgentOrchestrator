using System.Text.RegularExpressions;
using AgentManager.Core.Model;
using AgentManager.Core.Transcripts;
using AgentManager.Core.Windows;

namespace AgentManager.Core.Accounts;

/// <summary>
/// Who still needs something after the login has moved. Measured on a scratch daemon: a Codex window survives
/// <c>app-server daemon restart</c> and reconnects, a running turn is aborted and starts again by itself on the new login, and a turn
/// already failed on the limit stays stopped until it gets a prompt. So a window that is there is typed into, and a new window is only
/// for one that has gone: opening one beside a survivor would put two Astras on one channel.
/// </summary>
public static partial class LimitRecovery
{
    private const string CODEX_EXE = "codex.exe";

    private const string DAEMON_MARK = "app-server";

    private const string ASTRA_TITLE_PREFIX = "Astra: ";

    public const string CARRY_ON = "The account has changed, so the usage limit no longer applies: carry on where you stopped.";

    /// <summary>A turn stopped longer ago than this was left there by someone, so it keeps its note and gets no prompt.</summary>
    public static readonly TimeSpan NUDGE_WITHIN = TimeSpan.FromHours(24);

    /// <summary>However a refusal and a clear reading alternate, one agent is prompted at most this often.</summary>
    public static readonly TimeSpan NUDGE_AGAIN_AFTER = TimeSpan.FromMinutes(30);

    /// <summary>A channel ends up on a command line, so a title holding anything else leaves its card alone (astra.py's own rule).</summary>
    public static string? ChannelOf(AgentSnapshot agent)
    {
        if (agent.Kind != AgentKind.Codex || !agent.Name.StartsWith(ASTRA_TITLE_PREFIX, StringComparison.Ordinal))
        {
            return null;
        }

        var channel = agent.Name[ASTRA_TITLE_PREFIX.Length..];
        return ChannelPattern().IsMatch(channel) ? channel : null;
    }

    public static bool IsThreadId(string? thread)
    {
        return thread is not null && ThreadPattern().IsMatch(thread);
    }

    /// <summary>The same words <c>join_prompt</c> in astra.py gives a new window, so a typed prompt and a resumed window read alike.</summary>
    public static string AstraPrompt(string channel)
    {
        var name = "astra-" + channel;
        return $"Run .claude/scripts/orch.cmd --as {name} inbox {channel} and do what it says. Put --as {name} before the command word on every orch.cmd call in this job. {CARRY_ON}";
    }

    /// <summary>The Astras a daemon restart could cost: running, or stopped on the limit. One per channel, whatever number of cards a channel has had.</summary>
    public static IReadOnlyList<AstraToBringBack> ToBringBack(IEnumerable<AgentSnapshot> agents, DateTimeOffset now)
    {
        return agents
            .Where(agent => agent.IsAlive && (agent.IsWorking || agent.LimitStopAt is not null) && ChannelOf(agent) is not null)
            .GroupBy(agent => ChannelOf(agent)!)
            .Select(group => group.OrderByDescending(agent => agent.LastEventAt).First())
            .Select(agent => new AstraToBringBack { Channel = ChannelOf(agent)!, Thread = agent.SessionId, AddedAt = now })
            .ToList();
    }

    /// <summary>
    /// The windows running this Astra, off their command lines: a card's pid cannot say, since Codex records no link from a thread to its
    /// window. A process whose command line cannot be read counts as one, because a second window is the thing that must never happen.
    /// </summary>
    public static IReadOnlyList<int> AstraWindows(string channel, string? thread, IEnumerable<(int Pid, string? CommandLine)> processes)
    {
        var named = new Regex("--as astra-" + Regex.Escape(channel) + @"(?=[\s""]|$)");
        var resuming = thread is null ? null : new Regex(@"\bresume\s+" + Regex.Escape(thread) + @"(?=[\s""]|$)");
        return processes
            .Where(process => process.CommandLine is null
                || (!process.CommandLine.Contains(DAEMON_MARK, StringComparison.Ordinal) && (named.IsMatch(process.CommandLine) || resuming?.IsMatch(process.CommandLine) == true)))
            .Select(process => process.Pid)
            .ToList();
    }

    public static IEnumerable<(int Pid, string? CommandLine)> CodexProcesses(ProcessTable table)
    {
        return table.Named(CODEX_EXE).Select(process => (process.Pid, table.CommandLine(process.Pid)));
    }

    /// <summary>Agents of this kind at their prompt after a turn the limit refused, that have not been prompted for that stop.</summary>
    public static IReadOnlyList<AgentSnapshot> Stopped(IEnumerable<AgentSnapshot> agents, AgentKind kind, ProviderBook book, DateTimeOffset now)
    {
        return agents.Where(agent => agent.Kind == kind && IsStillStopped(agent, now) && !WasPrompted(agent, book, now)).ToList();
    }

    public static bool IsStillStopped(AgentSnapshot agent, DateTimeOffset now)
    {
        var isRecent = agent.LimitStopAt is { } stopped && now - stopped < NUDGE_WITHIN;
        return agent.IsAlive && isRecent && !agent.IsWorking && !agent.IsProcessBusy;
    }

    private static bool WasPrompted(AgentSnapshot agent, ProviderBook book, DateTimeOffset now)
    {
        return book.Nudged.TryGetValue(agent.Key, out var record) && (agent.LimitStopAt <= record.StopAt || now - record.At < NUDGE_AGAIN_AFTER);
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9_.-]*$")]
    private static partial Regex ChannelPattern();

    [GeneratedRegex(@"^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$")]
    private static partial Regex ThreadPattern();
}
