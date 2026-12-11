using System.Globalization;
using AgentManager.Core.Model;
using AgentManager.Core.Transcripts;

namespace AgentManager.Core;

public sealed record StateVerdict(AgentState State, bool IsRead, string Reason);

/// <summary>
/// Decides a card from ranked evidence. Each rule answers one question about who has the agent's next move, the first rule that
/// answers decides, and nothing is added up across rules. The ranks, top first:
/// <list type="number">
/// <item>the process (gone: closed);</item>
/// <item>a prompt or question dialog it is blocked on (the user);</item>
/// <item>its turn in flight (itself; the editor lane, a queue, a foreground wait on a bridge partner, a question it asked meanwhile);</item>
/// <item>once its turn has ended: the usage limit that refused the turn; a queue entry or the user's hold (the orchestrator);</item>
/// <item>its own declaration on the task ledger (<c>task block --on user|user-test|agent:&lt;x&gt;|&lt;channel&gt;|background</c>, <c>task test</c>),
/// until something answers it: the user for a wait on the user, an unread post from the partner that briefed it for a wait on the user,
/// any post from a bridge partner after it, read or not, for a wait on someone else;</item>
/// <item>a post from its bridge partner it has not read, newer than its last words, which it answers;</item>
/// <item>a question at the end of its last message (the user);</item>
/// <item>a bridge partner holding its job: working on it, or not having read its post yet;</item>
/// <item>its last message leaving the next step to the user (<see cref="Questions.FindRequest"/>), a server left up for the user;</item>
/// <item>the editor lane it holds, then its own background work (subagents, background shells);</item>
/// <item>what it waits on in the background: a listener on a bridge or its inbox, a monitor;</item>
/// <item>unread mail from a partner, an open task from an earlier turn (a wait on someone else that a partner has since answered
/// reads as the agent's own move, never as finished);</item>
/// <item>nothing: finished.</item>
/// </list>
/// A fact that names who the agent waits on outranks its words, and its words outrank the facts that only say something is
/// running: a request with only background work running (a shell, the Master Agent's
/// watcher, a monitor, subagents) is a real wait on the user, while false reds come from turns whose job sits with
/// a bridge partner or that the agent declared as waiting on someone else. A rule that waits on the user returns a verdict
/// <c>m</c> can clear: marking the card read skips those rules until the agent next asks.
/// </summary>
public static class StateClassifier
{
    /// <summary>
    /// An open task counts as this agent's unfinished work only if it was touched in its last turns. The orchestrator never closes a
    /// task by itself, and without this any card that once forgot <c>task done</c> would read paused for the rest of its life.
    /// </summary>
    private const int OPEN_TASK_TURNS = 2;

    /// <summary>What <c>task block --on background</c> writes: the agent waits on its own subagents or background commands.</summary>
    public const string ON_BACKGROUND = "background";

    private const string ON_USER = "user";

    private const string NAMED_OWNER = "agent:";

    private const string CLOCK = "HH:mm";

    public static StateVerdict Classify(AgentSnapshot agent, DateTimeOffset? readAt)
    {
        if (!agent.IsAlive)
        {
            return new StateVerdict(AgentState.Closed, false, "process gone");
        }

        var since = agent.NeedsInputSince ?? agent.LastEventAt;
        var isRead = readAt is { } read && read >= since;
        if (agent.PendingQuestion || agent.WaitingFor is not null)
        {
            var why = "waiting for " + (agent.WaitingFor ?? "an answer: " + agent.QuestionText);
            return !isRead ? new StateVerdict(AgentState.NeedsInput, false, why) : EditorHold(agent) ?? new StateVerdict(AgentState.Idle, true, why + ", marked read");
        }

        if (agent.IsWorking)
        {
            return InFlight(agent, readAt);
        }

        if (!agent.HasPrompt)
        {
            return EditorHold(agent) ?? Queued(agent) ?? OwnWork(agent) ?? new StateVerdict(AgentState.Idle, false, "never prompted");
        }

        string? readWait = null;
        foreach (var rule in TURN_ENDED)
        {
            var verdict = rule(agent);
            if (verdict is null)
            {
                continue;
            }

            if (!IsUserWait(verdict))
            {
                return verdict;
            }

            if (!isRead)
            {
                return verdict;
            }

            readWait ??= verdict.Reason;
        }

        return readWait is not null
            ? new StateVerdict(AgentState.Idle, true, readWait + ", marked read")
            : new StateVerdict(AgentState.Finished, false, "turn ended, nothing asked");
    }

    /// <summary>
    /// Classifies every card twice: the second pass gives each bridge partner the state its own card got in the first, so a card waiting
    /// on a partner can say what that partner is doing (waiting on you, not having read the post). Returns the cards with their partners'
    /// states filled in.
    /// </summary>
    public static IReadOnlyList<(AgentSnapshot Agent, StateVerdict Verdict)> ClassifyAll(IReadOnlyList<AgentSnapshot> agents, Func<AgentSnapshot, DateTimeOffset?> readAt)
    {
        var first = new Dictionary<string, StateVerdict>();
        foreach (var agent in agents)
        {
            first.TryAdd(agent.Key, Classify(agent, readAt(agent)));
        }

        var result = new List<(AgentSnapshot, StateVerdict)>(agents.Count);
        foreach (var agent in agents)
        {
            var hasPeerStates = agent.Bridges.Any(b => b.Peers.Any(p => p.Key is not null && first.ContainsKey(p.Key)));
            if (!hasPeerStates)
            {
                result.Add((agent, first[agent.Key]));
                continue;
            }

            var withPeers = agent with
            {
                Bridges = agent.Bridges.Select(b => b with { Peers = b.Peers.Select(p => p.Key is not null && first.TryGetValue(p.Key, out var peer) ? p with { State = peer.State } : p).ToList() }).ToList(),
            };
            result.Add((withPeers, Classify(withPeers, readAt(agent))));
        }

        return result;
    }

    private static readonly Func<AgentSnapshot, StateVerdict?>[] TURN_ENDED =
    [
        LimitRefused,
        Queued,
        Declared,
        PartnerAnswered,
        EndedOnAQuestion,
        PartnerHoldsTheJob,
        LeftTheNextStepToTheUser,
        LeftAServerUp,
        EditorHold,
        OwnWork,
        WaitsInTheBackground,
        UnreadMail,
        EarlierTask,
    ];

    private static bool IsUserWait(StateVerdict verdict)
    {
        return verdict.State is AgentState.NeedsInput or AgentState.AwaitingTest;
    }

    private static StateVerdict InFlight(AgentSnapshot agent, DateTimeOffset? readAt)
    {
        if (EditorHold(agent) is { } holding)
        {
            return holding;
        }

        if (Queued(agent) is { } queued)
        {
            return queued;
        }

        if (agent.CurrentTool is { UsesEditor: true } editorCall)
        {
            return new StateVerdict(AgentState.UsingEditor, false, "calling the editor: " + editorCall.Detail);
        }

        var hasUnreadQuestion = agent.AsksQuestion && !(readAt is { } seen && agent.QuestionAt is { } asked && seen >= asked);
        if (hasUnreadQuestion)
        {
            return new StateVerdict(AgentState.Asked, false, "asked: " + agent.QuestionText);
        }

        if (agent.IsWaitingOnBridge && agent.RunningSubagents == 0 && Listened(agent) is { } bridge)
        {
            return new StateVerdict(AgentState.Paused, false, PeerWait(bridge, PeerOf(bridge)));
        }

        return new StateVerdict(AgentState.Working, false, "turn running");
    }

    private static StateVerdict? EditorHold(AgentSnapshot agent)
    {
        if (agent.Lane is not { HoldsLane: true, Paused: false } lane)
        {
            return null;
        }

        var purpose = string.IsNullOrEmpty(lane.HeldPurpose) ? "" : ": " + lane.HeldPurpose;
        return new StateVerdict(AgentState.UsingEditor, false, $"holds the editor lane ({lane.HeldKind}){purpose}");
    }

    /// <summary>
    /// A queued agent waits on the lane, not on the user: it has a
    /// waiter in the background that takes the grant the moment it comes.
    /// </summary>
    private static StateVerdict? Queued(AgentSnapshot agent)
    {
        if (agent.Lane is not { IsStuck: true } lane)
        {
            return null;
        }

        return new StateVerdict(AgentState.LaneBlocked, false, lane.Paused ? "paused by the editor hold" : $"queued #{lane.QueuePosition} for {lane.QueuedKind}");
    }

    private static StateVerdict? LimitRefused(AgentSnapshot agent)
    {
        var isQuiet = agent.RunningSubagents == 0 && agent.RunningCommands == 0;
        return isQuiet && agent.LimitNote is { } note ? EditorHold(agent) ?? new StateVerdict(AgentState.Paused, false, note) : null;
    }

    /// <summary>
    /// What the agent itself filed as what it waits on. A wait on the user lasts until the user answers (a typed prompt, or an answer to
    /// a question it blocked on) and a wait on the user's test until the agent changes it (the user may prompt about something else
    /// meanwhile); a wait on anyone else counts here only in the turn it was filed, since a wake (its partner's reply, its subagents
    /// finishing) or a prompt after it may have answered it and the agent then speaks for itself. A post after it from its bridge partner ends it: any
    /// partner's for a wait on someone else, read or not (an Astra whose Claude's new brief came seconds after
    /// its block read it and ended its turn, and its card went on saying it waited on the Claude), and for a wait on the user only an
    /// unread post from the partner that briefed it, which relays the user (an Astra's Claude; a Claude's own Astra posting its result does
    /// not answer the user's test).
    /// </summary>
    private static StateVerdict? Declared(AgentSnapshot agent)
    {
        var on = agent.Lane is { TaskBlockedOnUser: true } ? ON_USER : agent.Lane?.TaskBlockedOn;
        var isOnTheUser = on == ON_USER || on == LaneInfo.USER_TEST;
        if (agent.Lane is not { } lane || string.IsNullOrEmpty(on) || IsAnsweredByThePartner(agent, on, lane.TaskUpdatedAt, isOnTheUser))
        {
            return null;
        }

        var title = lane.TaskTitle ?? "its task";

        if (lane.TaskWaitsOnUserTest)
        {
            return new StateVerdict(AgentState.AwaitingTest, false, "waiting on you to test: " + (lane.TaskWhy ?? title));
        }

        if (on == ON_USER)
        {
            return IsAnsweredByTheUser(agent, lane.TaskUpdatedAt) ? null : new StateVerdict(AgentState.NeedsInput, false, "its task is blocked on you: " + title);
        }

        var isThisTurn = lane.TaskUpdatedAt is not { } updated || (agent.TurnStartedAt ?? agent.LastPromptAt) is not { } began || updated >= began;
        return isThisTurn ? Doing(agent) ?? new StateVerdict(AgentState.Paused, false, DeclaredWait(agent, on, lane.TaskWhy ?? title)) : null;
    }

    /// <summary>
    /// The partner that briefed it posted after its last words and it has not read the post (an Astra's Claude relaying the user): its
    /// words were answered, and the next move is reading it. Its own worker's post does not answer what it asked the user.
    /// </summary>
    private static StateVerdict? PartnerAnswered(AgentSnapshot agent)
    {
        var post = UnreadPost(agent, onlyByWhoBriefedIt: true);
        var isNewer = post is { } unread && (agent.LastTextAt is not { } said || unread.Since > said);
        return isNewer ? Doing(agent) ?? new StateVerdict(AgentState.Paused, false, MailWait(post!.Value)) : null;
    }

    /// <summary>
    /// A question earlier in the turn that the agent then worked past does not count; only one in (or after) its last message does, as
    /// that is what the user reads when the turn ends. It stays red whatever runs in the background or whoever works on a bridge (a
    /// question beats any background command).
    /// </summary>
    private static StateVerdict? EndedOnAQuestion(AgentSnapshot agent)
    {
        var endsOnAQuestion = agent.AsksQuestion && agent.QuestionAt is { } asked && (agent.LastTextAt is not { } said || asked >= said);
        return endsOnAQuestion ? new StateVerdict(AgentState.NeedsInput, false, "turn ended on a question: " + agent.QuestionText) : null;
    }

    /// <summary>
    /// The job is in a bridge partner's hands while the partner works on it or has not yet read the agent's post, so what the agent's
    /// last words leave to the user (a pick among the versions the partner will build) comes after the partner, whose own card goes red
    /// when it asks. A partner that has read the post and stopped holds nothing.
    /// </summary>
    private static StateVerdict? PartnerHoldsTheJob(AgentSnapshot agent)
    {
        foreach (var bridge in agent.Bridges)
        {
            var peer = bridge.Peers.FirstOrDefault(p => p.IsAlive && (p.IsWorking || p.UnreadAt is not null));
            if (peer is not null)
            {
                return Doing(agent) ?? new StateVerdict(AgentState.Paused, false, PeerWait(bridge, peer));
            }
        }

        return null;
    }

    /// <summary>Text from before the user's last prompt has been answered, whatever it asked.</summary>
    private static StateVerdict? LeftTheNextStepToTheUser(AgentSnapshot agent)
    {
        var isFromThisTurn = agent.LastTextAt is { } said && (agent.LastPromptAt is not { } prompted || said >= prompted);
        return isFromThisTurn && Questions.FindRequest(agent.LastText) is { } request ? new StateVerdict(AgentState.NeedsInput, false, "waiting on you: " + request) : null;
    }

    /// <summary>A background server is not work: one left up with nothing else running is a page left for the user.</summary>
    private static StateVerdict? LeftAServerUp(AgentSnapshot agent)
    {
        var isQuiet = agent.RunningSubagents == 0 && agent.RunningCommands == 0;
        return isQuiet && agent.RunningServers > 0 ? new StateVerdict(AgentState.NeedsInput, false, "it left a local server up for you to look at") : null;
    }

    private static StateVerdict? OwnWork(AgentSnapshot agent)
    {
        if (agent.RunningSubagents > 0)
        {
            return new StateVerdict(AgentState.Working, false, $"{agent.RunningSubagents} subagents running");
        }

        var commands = OwnCommands(agent);
        return commands > 0 ? new StateVerdict(AgentState.Working, false, $"{commands} background commands running") : null;
    }

    /// <summary>What the agent is doing itself, which a card waiting on someone else still shows: the editor lane it holds, its own background work.</summary>
    private static StateVerdict? Doing(AgentSnapshot agent)
    {
        return EditorHold(agent) ?? OwnWork(agent);
    }

    /// <summary>
    /// Its only background work waits: a listener on a bridge or on its own inbox, or a monitor. It is never Finished, and it is not working either (otherwise
    /// the card would show green while only its bridge partner works).
    /// </summary>
    private static StateVerdict? WaitsInTheBackground(AgentSnapshot agent)
    {
        if (agent.ListeningOn is { } listening)
        {
            var bridge = Listened(agent);
            var why = bridge is not null ? PeerWait(bridge, PeerOf(bridge)) : listening == BridgeRules.ANY_CHANNEL ? "waiting on its inbox" : $"waiting on mail on {listening}";
            return new StateVerdict(AgentState.Paused, false, why);
        }

        return agent.RunningMonitors > 0 ? new StateVerdict(AgentState.Paused, false, "waiting on its monitor: " + (agent.MonitorDetail ?? "a watch")) : null;
    }

    /// <summary>A bridge partner's post it has not had (a Codex never wakes for mail, a Claude reads it at its next tool call): someone waits on it, so it is not finished.</summary>
    private static StateVerdict? UnreadMail(AgentSnapshot agent)
    {
        return UnreadPost(agent) is { } post ? new StateVerdict(AgentState.Paused, false, MailWait(post)) : null;
    }

    private static StateVerdict? EarlierTask(AgentSnapshot agent)
    {
        if (agent.Lane is not { TaskTitle: { } title } lane)
        {
            return null;
        }

        var about = string.IsNullOrEmpty(lane.TaskWhy) ? title : lane.TaskWhy;
        if (lane.TaskBlockedOnUser)
        {
            return IsAnsweredByTheUser(agent, lane.TaskUpdatedAt) ? new StateVerdict(AgentState.Paused, false, "its task still says it waits on you, but you answered since: " + about) : null;
        }

        var prompts = agent.Prompts;
        var isStale = lane.TaskUpdatedAt is { } updated && prompts.Count >= OPEN_TASK_TURNS && updated < prompts[^OPEN_TASK_TURNS].At;
        if (isStale || lane.TaskWaitsOnUserTest)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(lane.TaskBlockedOn))
        {
            return lane.TaskUpdatedAt is { } filed && PartnerReply(agent, lane.TaskBlockedOn, filed) is { } reply
                ? new StateVerdict(AgentState.Paused, false, $"its move: {reply.From} answered on {reply.Channel} at {reply.Since.ToString(CLOCK, CultureInfo.InvariantCulture)}, after its task was blocked: {about}")
                : new StateVerdict(AgentState.Paused, false, DeclaredWait(agent, lane.TaskBlockedOn, about));
        }

        var next = string.IsNullOrEmpty(lane.TaskNext) ? title : lane.TaskNext;
        return new StateVerdict(AgentState.Paused, false, $"task still open, next: {next}");
    }

    /// <summary>
    /// The user has answered since the agent filed its wait on them: a prompt typed after it, or an answer to a question it then blocked
    /// on (a card stayed red after its AskUserQuestion was
    /// answered). A wait with no time still waits.
    /// </summary>
    private static bool IsAnsweredByTheUser(AgentSnapshot agent, DateTimeOffset? filed)
    {
        if (filed is not { } at)
        {
            return false;
        }

        var typedSince = agent.Prompts.Count > 0 && agent.Prompts[^1].At > at;
        return typedSince || agent.AnsweredAt > at;
    }

    private static bool IsAnsweredByThePartner(AgentSnapshot agent, string on, DateTimeOffset? filed, bool onlyByWhoBriefedIt)
    {
        if (filed is not { } at)
        {
            return false;
        }

        return onlyByWhoBriefedIt ? UnreadPost(agent, onlyByWhoBriefedIt: true) is { } post && post.Since > at : PartnerReply(agent, on, at) is not null;
    }

    /// <summary>
    /// The newest post after <paramref name="filed"/> on the bridge the wait names, read or not, so a Claude blocked on one Astra is not
    /// answered by another. A wait that names no bridge (<c>background</c>, free text) is answered only by a post it has not read yet.
    /// </summary>
    private static (string Channel, string From, DateTimeOffset Since)? PartnerReply(AgentSnapshot agent, string on, DateTimeOffset filed)
    {
        if (NamedBridge(agent, on) is not { } named)
        {
            return UnreadPost(agent) is { } unread && unread.Since > filed ? unread : null;
        }

        var posts = new[] { (named.Channel, From: named.PartnerPostFrom, At: named.PartnerPostAt), (named.Channel, From: named.UnreadForMeFrom, At: named.UnreadForMeAt) };
        var replies = posts.Where(p => p.At > filed).ToList();
        if (replies.Count == 0)
        {
            return null;
        }

        var reply = replies.MaxBy(p => p.At);
        return (reply.Channel, reply.From ?? "its partner", reply.At!.Value);
    }

    private static (string Channel, string From, DateTimeOffset Since)? UnreadPost(AgentSnapshot agent, bool onlyByWhoBriefedIt = false)
    {
        var bridge = agent.Bridges.Where(b => b.UnreadForMeAt is not null && (!onlyByWhoBriefedIt || b.WorksForPartner)).MaxBy(b => b.UnreadForMeAt);
        return bridge?.UnreadForMeAt is { } at ? (bridge.Channel, bridge.UnreadForMeFrom ?? "its partner", at) : null;
    }

    private static string MailWait((string Channel, string From, DateTimeOffset Since) post)
    {
        return $"unread mail from {post.From} on {post.Channel}, posted {post.Since.ToString(CLOCK, CultureInfo.InvariantCulture)}";
    }

    private static int OwnCommands(AgentSnapshot agent)
    {
        return Math.Max(0, agent.RunningCommands - (agent.ListeningOn is null ? 0 : 1));
    }

    private static BridgeInfo? Listened(AgentSnapshot agent)
    {
        return agent.Bridges.Where(b => b.IsListening).OrderByDescending(b => b.Peers.Any(p => p.IsWorking || p.UnreadAt is not null)).FirstOrDefault();
    }

    private static BridgePeer? PeerOf(BridgeInfo bridge)
    {
        return bridge.Peers.FirstOrDefault(p => p.IsWorking) ?? bridge.Peers.FirstOrDefault(p => p.UnreadAt is not null) ?? bridge.Peers.FirstOrDefault();
    }

    /// <summary>Who it waits on, and what that partner is doing when it is not simply working on the job.</summary>
    private static string PeerWait(BridgeInfo bridge, BridgePeer? peer)
    {
        if (peer is null)
        {
            return $"waiting on {bridge.Channel}";
        }

        var doing = peer switch
        {
            { IsWorking: true } => "",
            { UnreadAt: { } posted } => ", which has not read your post from " + posted.ToString(CLOCK, CultureInfo.InvariantCulture),
            { State: AgentState.NeedsInput or AgentState.AwaitingTest } => ", which waits on you",
            _ => "",
        };
        return $"waiting on {peer.Name} ({bridge.Channel}){doing}";
    }

    /// <summary>A declared wait names a partner by its owner (<c>agent:astra-&lt;work&gt;</c>), its name, or the channel; anything else is shown as written.</summary>
    private static string DeclaredWait(AgentSnapshot agent, string on, string about)
    {
        if (NamedBridge(agent, on) is { } bridge)
        {
            return PeerWait(bridge, bridge.Peers.FirstOrDefault(p => IsNamed(p, on)) ?? PeerOf(bridge)) + ": " + about;
        }

        return on == ON_BACKGROUND ? "waiting on its background work: " + about : $"waiting on {on}: {about}";
    }

    /// <summary>The bridge a declared wait names, by a peer's owner, that owner without its <c>agent:</c> prefix, a peer's name, or the channel.</summary>
    private static BridgeInfo? NamedBridge(AgentSnapshot agent, string on)
    {
        return agent.Bridges.FirstOrDefault(b => b.Channel == on || b.Peers.Any(p => IsNamed(p, on)));
    }

    private static bool IsNamed(BridgePeer peer, string on)
    {
        return peer.Owner == on || peer.Owner == NAMED_OWNER + on || string.Equals(peer.Name, on, StringComparison.OrdinalIgnoreCase);
    }
}
