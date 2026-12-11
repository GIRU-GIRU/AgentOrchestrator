namespace AgentManager.Core.Model;

public sealed record TimeSplit(double Think, double Code, double Test, double Build, double Tools, double Lane)
{
    public static readonly TimeSplit Empty = new(0, 0, 0, 0, 0, 0);

    public double Total => Think + Code + Test + Build + Tools + Lane;

    public double this[Activity activity] => activity switch
    {
        Activity.Think => Think,
        Activity.Code => Code,
        Activity.Test => Test,
        Activity.Build => Build,
        Activity.Tools => Tools,
        _ => Lane,
    };

    public static TimeSplit From(IReadOnlyList<double> seconds)
    {
        return new TimeSplit(seconds[0], seconds[1], seconds[2], seconds[3], seconds[4], seconds[5]);
    }
}

public sealed record TokenTally(long Input, long Output, long CacheRead, long CacheWrite, long Context, long ContextWindow)
{
    public static readonly TokenTally Empty = new(0, 0, 0, 0, 0, 0);

    public long Total => Input + Output + CacheRead + CacheWrite;
}

public sealed record ToolCall(string Id, string Name, string Detail, Activity Activity, DateTimeOffset Start, DateTimeOffset? End, bool IsError, bool UsesEditor = false)
{
    public bool IsRunning => End is null;
}

/// <summary><paramref name="Number"/> counts the session's prompts from 1: messages queued during a turn share one timestamp, so it is what a card keys a prompt on.</summary>
public sealed record PromptLine(DateTimeOffset At, string Text, int Number);

/// <summary>
/// <paramref name="IsWorking"/>: its turn or a subagent runs, so the job handed to it is in its hands; a peer that only listens on the
/// channel, in the background or in a foreground <c>inbox --wait</c> that is all its turn is doing, is waiting, not working.
/// <paramref name="UnreadAt"/>: the newest post of this card's on the channel the peer has not read (<c>inbox.delivered</c> is not 1),
/// so the job is in its hands even with its turn over. <paramref name="State"/> is the peer's own card
/// state from the first classification pass (<see cref="StateClassifier.ClassifyAll"/>), null until then.
/// </summary>
public sealed record BridgePeer(string Name, bool IsAlive, string? Key = null, bool IsWorking = false, string? Owner = null, DateTimeOffset? UnreadAt = null, AgentState? State = null);

/// <summary>
/// An AI-bridge channel (orchestrator <c>msg --to &lt;work&gt;</c> / <c>inbox &lt;work&gt;</c>) an agent is on. <paramref name="UnreadForMeAt"/>
/// and <paramref name="UnreadForMeFrom"/>: the newest post on the channel to this card that it has not read, and who sent it.
/// <paramref name="WorksForPartner"/>: this card is the Astra the channel's job was handed to (<c>agent:astra-&lt;channel&gt;</c>), so its
/// partner briefed it and speaks for the user. <paramref name="PartnerPostAt"/> and <paramref name="PartnerPostFrom"/>: the newest post on
/// the channel from another member, read or not, which answers a wait this card filed on someone else before it.
/// </summary>
public sealed record BridgeInfo(
    string Channel,
    IReadOnlyList<BridgePeer> Peers,
    int Messages,
    DateTimeOffset? LastAt,
    string? LastFrom,
    bool IsListening,
    string? LastFromKey = null,
    DateTimeOffset? UnreadForMeAt = null,
    string? UnreadForMeFrom = null,
    bool WorksForPartner = false,
    DateTimeOffset? PartnerPostAt = null,
    string? PartnerPostFrom = null);

/// <summary>A trace on the grid between two cards on one bridge channel. <see cref="From"/> is the end that spoke last, so the pulse runs the way the words went.</summary>
public sealed record BridgeLink(string Channel, string From, string To, bool IsActive);

/// <summary>One subagent of a card. <see cref="Doing"/> is the tool call it has open, <see cref="LastText"/> what it last said.</summary>
public sealed record SubagentInfo(
    string Id,
    string Type,
    string Description,
    bool IsRunning,
    DateTimeOffset? LastActivity,
    long Tokens,
    DateTimeOffset? StartedAt = null,
    string? LastText = null,
    string? Doing = null);

public sealed record LaneInfo(
    string Owner,
    bool HoldsLane,
    string? HeldKind,
    string? HeldPurpose,
    DateTimeOffset? HeldSince,
    string? QueuedKind,
    int QueuePosition,
    DateTimeOffset? QueuedSince,
    bool Paused,
    double HeldSecondsToday,
    double WaitedSecondsToday,
    int GrantsToday,
    string? TaskTitle,
    string? TaskNext,
    bool TaskBlockedOnUser = false,
    string? QueuedBehindOwner = null,
    string? QueuedBehind = null,
    string? TaskBlockedOn = null,
    string? TaskWhy = null,
    DateTimeOffset? TaskUpdatedAt = null)
{
    /// <summary>What <c>orch.cmd task test</c> writes as a task's <c>blocked_on</c>: the agent's work waits on the user trying it.</summary>
    public const string USER_TEST = "user-test";

    public bool IsStuck => QueuedKind is not null || Paused;

    public bool TaskWaitsOnUserTest => TaskBlockedOn == USER_TEST;
}

public sealed record ChatMessage(
    string Id,
    DateTimeOffset At,
    ChatChannel Channel,
    string From,
    string To,
    string? FromKey,
    string? ToKey,
    string? Topic,
    string? Summary,
    string Text,
    int Recipients = 1);

/// <param name="Activity">What the holder is doing in the feed's words (<c>grant_activity</c> in the orchestrator: "building", "syncing from p4", ...).</param>
public sealed record LaneEntry(string Owner, string Name, string Kind, string Purpose, DateTimeOffset Since, int Position, string Activity = "");

public sealed record OrchestratorView(
    string StateDir,
    DateTimeOffset FeedAt,
    bool DaemonAlive,
    bool HoldOn,
    string HoldBy,
    string HoldReason,
    DateTimeOffset? HoldSince,
    LaneEntry? Lane,
    IReadOnlyList<LaneEntry> Queue,
    double BusySecondsToday,
    double ElapsedSecondsToday,
    int GrantsToday,
    int BuildsToday,
    IReadOnlyList<int> EditorPids)
{
    /// <summary>The daemon rewrites the feed every 10 seconds, so a dead one leaves a feed that goes on saying it is alive.</summary>
    private static readonly TimeSpan DAEMON_SILENT_AFTER = TimeSpan.FromSeconds(60);

    public bool IsDaemonUp(DateTimeOffset now)
    {
        return DaemonAlive && now - FeedAt < DAEMON_SILENT_AFTER;
    }
}

public sealed record HubSnapshot(
    DateTimeOffset At,
    bool IsLoading,
    IReadOnlyList<AgentSnapshot> Agents,
    IReadOnlyList<ChatMessage> Chat,
    IReadOnlyList<OrchestratorView> Orchestrators,
    string? Error,
    StatsPeriod? Stats = null,
    Accounts.AccountsStatus? Accounts = null,
    IReadOnlyList<Orchestration.LaneProgress>? Progress = null,
    Orchestration.SyncReminder? SyncReminder = null)
{
    public static readonly HubSnapshot Loading = new(DateTimeOffset.Now, true, [], [], [], null);
}
