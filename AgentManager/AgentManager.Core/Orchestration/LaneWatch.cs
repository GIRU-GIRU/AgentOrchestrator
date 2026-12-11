using AgentManager.Core.Model;

namespace AgentManager.Core.Orchestration;

/// <summary>What the progress display shows, read once a tick: UBT's log only when it changed, never on every poll.</summary>
public sealed class LaneWatch
{
    private readonly Dictionary<string, UbtLog.Reader> builds = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> dismissed = [];

    private readonly object gate = new();

    /// <summary>The project folder an orchestrator's state directory (<c>&lt;project&gt;/Saved/Orchestration</c>) belongs to.</summary>
    public static string ProjectRoot(string stateDir) => Path.GetFullPath(Path.Combine(stateDir, "..", ".."));

    public void Dismiss(string progressKey)
    {
        lock (gate)
        {
            dismissed.Add(progressKey);
        }
    }

    public IReadOnlyList<LaneProgress> Observe(IReadOnlyList<OrchestratorView> views, DateTimeOffset now)
    {
        var shown = new List<LaneProgress>();
        foreach (var view in views)
        {
            var root = ProjectRoot(view.StateDir);
            if (!builds.TryGetValue(root, out var reader))
            {
                reader = new UbtLog.Reader(UbtLog.LogPaths(root));
                builds[root] = reader;
            }

            var build = reader.Poll(now);
            lock (gate)
            {
                shown.AddRange(LaneProgressRules.Combine(build, null, view.Lane, now).Where(p => LaneProgressRules.IsShown(p, now, dismissed)));
            }
        }

        return shown;
    }
}
