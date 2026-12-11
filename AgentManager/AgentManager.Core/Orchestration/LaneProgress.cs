using AgentManager.Core.Model;

namespace AgentManager.Core.Orchestration;

public enum ProgressKind
{
    Build,
    Sync,
}

public enum ProgressOutcome
{
    Running,
    Succeeded,
    Failed,
}

/// <summary>
/// One build or p4 sync for the progress display under the header. <paramref name="Total"/> is 0 when the tool gave no count
/// (a plain <c>p4 sync</c>, a build whose log the manager cannot find): the display then shows that it runs, not how far.
/// </summary>
public sealed record LaneProgress(
    ProgressKind Kind,
    string What,
    string? By,
    int Done,
    int Total,
    string? Current,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    ProgressOutcome Outcome,
    string? Detail,
    string Key)
{
    /// <summary>Below this many steps the rate says too little to give a time left.</summary>
    private const int MIN_DONE_FOR_ESTIMATE = 3;

    public bool HasCount => Total > 0;

    public double Fraction => Total > 0 ? Math.Clamp((double)Done / Total, 0, 1) : 0;

    public TimeSpan Elapsed(DateTimeOffset now)
    {
        var elapsed = (EndedAt ?? now) - StartedAt;
        return elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
    }

    /// <summary>The time left at the rate so far, or null while there is too little to go on.</summary>
    public TimeSpan? Left(DateTimeOffset now)
    {
        if (Outcome != ProgressOutcome.Running || Total <= 0 || Done < MIN_DONE_FOR_ESTIMATE || Done >= Total)
        {
            return null;
        }

        return TimeSpan.FromSeconds(Elapsed(now).TotalSeconds * (Total - Done) / Done);
    }
}

/// <summary>Which runs the display shows: every running one, a finished one for a while after it ends, a failure until the user closes it.</summary>
public static class LaneProgressRules
{
    public static readonly TimeSpan SUCCESS_SHOWN_FOR = TimeSpan.FromSeconds(45);

    public static readonly TimeSpan FAILURE_SHOWN_FOR = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long after a sync the manager does not ask about syncing: someone who has just asked an agent to sync is not asked again.
    /// </summary>
    public static readonly TimeSpan SYNC_QUIET_FOR = TimeSpan.FromMinutes(15);

    /// <summary>A sync is held or queued for the lane, running, or ended within <see cref="SYNC_QUIET_FOR"/>: whoever started it, nobody is asked to sync.</summary>
    public static bool IsSyncGoingOn(LaneEntry? lane, IReadOnlyList<LaneEntry> queue, LaneProgress? sync, DateTimeOffset now)
    {
        return lane is { Kind: "Sync" } || lane?.Activity.Contains("syncing", StringComparison.OrdinalIgnoreCase) == true
            || queue.Any(entry => entry.Kind == "Sync")
            || sync is { Outcome: ProgressOutcome.Running }
            || (sync?.EndedAt is { } ended && now - ended < SYNC_QUIET_FOR);
    }

    public static bool IsShown(LaneProgress progress, DateTimeOffset now, IReadOnlySet<string> dismissed)
    {
        if (dismissed.Contains(progress.Key))
        {
            return false;
        }

        return progress.Outcome switch
        {
            ProgressOutcome.Running => true,
            ProgressOutcome.Succeeded => now - (progress.EndedAt ?? now) < SUCCESS_SHOWN_FOR,
            _ => now - (progress.EndedAt ?? now) < FAILURE_SHOWN_FOR,
        };
    }

    /// <summary>
    /// The feed's word for what the lane holder is doing (<c>grant_activity</c> in the orchestrator) names who runs a build or a sync, which
    /// neither UBT's log nor a plain p4 knows; with no numbers from them it still says that one runs.
    /// </summary>
    public static IReadOnlyList<LaneProgress> Combine(UbtRun? build, LaneProgress? sync, LaneEntry? lane, DateTimeOffset now)
    {
        var shown = new List<LaneProgress>();
        var isLaneBuilding = lane is not null && lane.Activity == "building";
        var isLaneSyncing = lane is not null && lane.Activity == "syncing from p4";
        // A run that ended before the holder's grant began is the last one, not the one the feed says is going on now; a log with no result
        // that stopped being written is a UBT that died, which says nothing about how far it got.
        if (build is not null && ((build.Result is not null && isLaneBuilding && build.EndedAt < lane!.Since) || (build.Result is null && !build.IsRunningAt(now))))
        {
            build = null;
        }

        if (sync is not null && sync.Outcome != ProgressOutcome.Running && isLaneSyncing && sync.EndedAt < lane!.Since)
        {
            sync = null;
        }

        if (build is not null && build.IsFull)
        {
            var by = isLaneBuilding || lane?.Kind == "Build" ? lane!.Name : null;
            shown.Add(build.ToProgress(by));
        }
        else if (isLaneBuilding)
        {
            shown.Add(new LaneProgress(ProgressKind.Build, "a build", lane!.Name, 0, 0, null, lane.Since, null, ProgressOutcome.Running,
                "UBT's log is not readable here, so there is no count", "lane-build:" + lane.Owner + ":" + lane.Since.ToUnixTimeSeconds()));
        }

        if (sync is not null)
        {
            shown.Add(sync.By is null or "" or "an agent" && isLaneSyncing ? sync with { By = lane!.Name } : sync);
        }
        else if (isLaneSyncing)
        {
            shown.Add(new LaneProgress(ProgressKind.Sync, "p4 sync", lane!.Name, 0, 0, null, lane.Since, null, ProgressOutcome.Running,
                "a plain p4 sync gives no count (Tools/Orchestrator/tools/sync.py does)", "lane-sync:" + lane.Owner + ":" + lane.Since.ToUnixTimeSeconds()));
        }

        return shown;
    }
}
