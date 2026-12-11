using AgentManager.Core.Model;

namespace AgentManager.Core.Orchestration;

public sealed record SyncHandOffPlan(DeliveryRoute Route, string Text, string? Note, string Why);

/// <summary>
/// Every Sync button hands the sync to MASTER AGENT: a real sync needs an
/// agent's judgement (the open editor's assets, writable files, conflicting resolves, the merge notices, the queue), and he runs
/// <c>Tools/Orchestrator/tools/sync.py</c>, whose progress file the bar reads. The manager never runs <c>sync.py</c> itself; with no MASTER AGENT to take it, nothing syncs.
/// </summary>
public static class SyncHandOff
{
    public const string SYNC_TEXT = "[Agent Manager, the user pressed SYNC] sync with p4";

    public const string SYNC_AND_LAUNCH_TEXT = "[Agent Manager, the user pressed SYNC + LAUNCH] sync with p4, then launch the editor";

    public const string NO_MASTER_NOTE = "NO MASTER AGENT TO SYNC";

    public const string NOT_TAKEN_NOTE = "MASTER AGENT CAN'T TAKE IT NOW";

    public static string TextFor(bool thenLaunch) => thenLaunch ? SYNC_AND_LAUNCH_TEXT : SYNC_TEXT;

    /// <param name="master">MASTER AGENT's card, or null when there is none.</param>
    public static SyncHandOffPlan Plan(AgentSnapshot? master, bool hasInboxOwner, bool thenLaunch)
    {
        var text = TextFor(thenLaunch);
        if (master is null || !master.IsAlive)
        {
            return new SyncHandOffPlan(DeliveryRoute.Skip, text, NO_MASTER_NOTE, "no MASTER AGENT is running");
        }

        var delivery = Delivery.Plan(master, hasInboxOwner);
        return new SyncHandOffPlan(delivery.Route, text, delivery.Route == DeliveryRoute.Skip ? NOT_TAKEN_NOTE : null, delivery.Why);
    }
}
