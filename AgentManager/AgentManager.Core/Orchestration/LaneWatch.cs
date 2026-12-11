using System.Diagnostics;
using AgentManager.Core.Diagnostics;
using AgentManager.Core.Model;

namespace AgentManager.Core.Orchestration;

/// <summary>An editor opened (by an agent, most often) while the workspace is behind the depot: the manager asks the user, who may sync.</summary>
public sealed record SyncReminder(string StateDir, string LaunchedBy, BehindReport Report, DateTimeOffset At);

/// <summary>
/// What the progress display and the sync reminder show, read once a tick: UBT's log and the sync progress file only when they changed, and p4
/// only when an editor appears (a sync preview off the tick), never on the poll.
/// </summary>
public sealed class LaneWatch(Func<string, BehindReport> checkDepot, bool mayCheckDepot)
{
    /// <summary>After its own launch the manager has already asked, so an editor that comes up within this is its own.</summary>
    private static readonly TimeSpan OWN_LAUNCH_GRACE = TimeSpan.FromMinutes(2);

    private readonly Dictionary<string, UbtLog.Reader> builds = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, (DateTime WrittenAt, string Json)> syncFiles = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, bool> hadEditor = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every editor pid seen, per orchestrator: one poll whose feed lists no editor must not make the editor already open look new.</summary>
    private readonly Dictionary<string, HashSet<int>> seenEditors = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How often, while a failed sync's red bar shows, p4 is asked whether anything is still behind: someone may finish the sync another way,
    /// and the bar goes once nothing is.
    /// </summary>
    public static readonly TimeSpan FAILED_SYNC_RECHECK = TimeSpan.FromMinutes(1);

    private readonly HashSet<string> dismissed = [];

    private readonly Dictionary<string, DateTimeOffset> syncSeenAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The failed sync bar each orchestrator shows now, by its key.</summary>
    private readonly Dictionary<string, string> failedSyncs = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, DateTimeOffset> failedSyncCheckedAt = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> failedSyncChecking = new(StringComparer.OrdinalIgnoreCase);

    private readonly object gate = new();

    private SyncReminder? reminder;

    private DateTimeOffset ownLaunchUntil = DateTimeOffset.MinValue;

    public SyncReminder? Reminder
    {
        get
        {
            lock (gate)
            {
                return reminder;
            }
        }
    }

    public void Dismiss(string progressKey)
    {
        lock (gate)
        {
            dismissed.Add(progressKey);
        }
    }

    public void DismissReminder()
    {
        lock (gate)
        {
            reminder = null;
        }
    }

    /// <summary>The key of the failed sync bar shown for that orchestrator, taken before a p4 check so the check clears only that one.</summary>
    public string? FailedSyncKey(string stateDir)
    {
        lock (gate)
        {
            return failedSyncs.GetValueOrDefault(stateDir);
        }
    }

    /// <summary>A p4 check came back: with nothing behind and nothing to resolve, the failed sync bar it was asked about goes.</summary>
    public void NoteCheck(string? failedKey, BehindReport report)
    {
        if (failedKey is null || !report.IsClear)
        {
            return;
        }

        lock (gate)
        {
            if (dismissed.Add(failedKey))
            {
                AppLog.Info("orch", "nothing is behind p4 any more: the failed sync bar goes");
            }
        }
    }

    /// <summary>A sync is going on there, or was seen within <see cref="LaneProgressRules.SYNC_QUIET_FOR"/>: the manager asks nothing about syncing.</summary>
    public bool IsSyncRecent(string stateDir, DateTimeOffset now)
    {
        lock (gate)
        {
            return syncSeenAt.TryGetValue(stateDir, out var seen) && now - seen < LaneProgressRules.SYNC_QUIET_FOR;
        }
    }

    /// <summary>Called while the header button launches the editor and when it returns, so the editor it opens is not taken for an agent's.</summary>
    public void MarkOwnLaunch(DateTimeOffset now)
    {
        lock (gate)
        {
            ownLaunchUntil = now + OWN_LAUNCH_GRACE;
        }
    }

    /// <summary>
    /// A Sync button handed the sync to MASTER AGENT: the reminder goes, and nothing asks about syncing for <see cref="LaneProgressRules.SYNC_QUIET_FOR"/>,
    /// so the editor he relaunches after it, or a second click before his sync shows, does not prompt him twice.
    /// </summary>
    public void NoteSyncHandedOff(string stateDir, DateTimeOffset now)
    {
        lock (gate)
        {
            syncSeenAt[stateDir] = now;
            if (reminder?.StateDir == stateDir)
            {
                reminder = null;
            }
        }
    }

    public IReadOnlyList<LaneProgress> Observe(IReadOnlyList<OrchestratorView> views, DateTimeOffset now, bool isManagerLaunching)
    {
        var shown = new List<LaneProgress>();
        foreach (var view in views)
        {
            var root = DepotSync.ProjectRoot(view.StateDir);
            if (!builds.TryGetValue(root, out var reader))
            {
                reader = new UbtLog.Reader(UbtLog.LogPaths(root));
                builds[root] = reader;
            }

            var build = reader.Poll(now);
            var sync = ReadSync(view.StateDir, now);
            lock (gate)
            {
                var items = LaneProgressRules.Combine(build, sync, view.Lane, now).Where(p => LaneProgressRules.IsShown(p, now, dismissed)).ToList();
                shown.AddRange(items);
                WatchFailedSync(view.StateDir, items.FirstOrDefault(p => p is { Kind: ProgressKind.Sync, Outcome: ProgressOutcome.Failed }), now);
                if (LaneProgressRules.IsSyncGoingOn(view.Lane, view.Queue, sync, now))
                {
                    syncSeenAt[view.StateDir] = now;
                    if (reminder?.StateDir == view.StateDir)
                    {
                        reminder = null;
                    }
                }
            }

            WatchEditor(view, now, isManagerLaunching);
        }

        return shown;
    }

    /// <summary>Under the gate. One check at a time per orchestrator, off the tick, and only in the copy that may run p4.</summary>
    private void WatchFailedSync(string stateDir, LaneProgress? failed, DateTimeOffset now)
    {
        if (failed is null)
        {
            failedSyncs.Remove(stateDir);
            return;
        }

        failedSyncs[stateDir] = failed.Key;
        if (!mayCheckDepot || failedSyncChecking.Contains(stateDir)
            || (failedSyncCheckedAt.TryGetValue(stateDir, out var checkedAt) && now - checkedAt < FAILED_SYNC_RECHECK))
        {
            return;
        }

        failedSyncChecking.Add(stateDir);
        failedSyncCheckedAt[stateDir] = now;
        var key = failed.Key;
        _ = Task.Run(() =>
        {
            try
            {
                NoteCheck(key, checkDepot(stateDir));
            }
            finally
            {
                lock (gate)
                {
                    failedSyncChecking.Remove(stateDir);
                }
            }
        });
    }

    private LaneProgress? ReadSync(string stateDir, DateTimeOffset now)
    {
        var path = Path.Combine(stateDir, DepotSync.PROGRESS_FILE);
        var file = new FileInfo(path);
        if (!file.Exists)
        {
            return null;
        }

        if (!syncFiles.TryGetValue(path, out var cached) || cached.WrittenAt != file.LastWriteTimeUtc)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var text = new StreamReader(stream);
                cached = (file.LastWriteTimeUtc, text.ReadToEnd());
                syncFiles[path] = cached;
            }
            catch (IOException)
            {
                return null;
            }
        }

        return DepotSync.ReadProgress(cached.Json, IsAlive, now);
    }

    private static bool IsAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private void WatchEditor(OrchestratorView view, DateTimeOffset now, bool isManagerLaunching)
    {
        var hasEditor = view.EditorPids.Count > 0;
        var isFirstLook = !hadEditor.TryGetValue(view.StateDir, out var had);
        hadEditor[view.StateDir] = hasEditor;
        if (!seenEditors.TryGetValue(view.StateDir, out var seen))
        {
            seen = [];
            seenEditors[view.StateDir] = seen;
        }

        var isNewPid = view.EditorPids.Any(pid => !seen.Contains(pid));
        seen.UnionWith(view.EditorPids);
        lock (gate)
        {
            if (isManagerLaunching)
            {
                ownLaunchUntil = now + OWN_LAUNCH_GRACE;
            }

            if (!hasEditor && reminder?.StateDir == view.StateDir)
            {
                reminder = null;
            }

            if (isFirstLook || had || !hasEditor || !isNewPid || now < ownLaunchUntil || !mayCheckDepot
                || (syncSeenAt.TryGetValue(view.StateDir, out var syncedAt) && now - syncedAt < LaneProgressRules.SYNC_QUIET_FOR))
            {
                return;
            }
        }

        var launchedBy = view.Lane is { Kind: "Editor" or "Build" or "PIE" } lane ? lane.Name : "someone";
        var stateDir = view.StateDir;
        AppLog.Info("orch", $"editor appeared ({launchedBy}): checking how far the workspace is behind p4");
        _ = Task.Run(() =>
        {
            var report = checkDepot(stateDir);
            AppLog.Info("orch", report.Error is { } error ? "p4 check failed: " + error : $"p4 check: {report.Files} files behind ({report.Changes} changes, {report.Content} content)");
            if (!report.IsBehind)
            {
                return;
            }

            lock (gate)
            {
                if (!(syncSeenAt.TryGetValue(stateDir, out var syncedAt) && DateTimeOffset.Now - syncedAt < LaneProgressRules.SYNC_QUIET_FOR))
                {
                    reminder ??= new SyncReminder(stateDir, launchedBy, report, DateTimeOffset.Now);
                }
            }
        });
    }
}
