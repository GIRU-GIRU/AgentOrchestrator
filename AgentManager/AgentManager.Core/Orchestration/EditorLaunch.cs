using AgentManager.Core.Model;
using AgentManager.Core.Transcripts;
using AgentManager.Core.Windows;

namespace AgentManager.Core.Orchestration;

public enum EditorButton
{
    Launch,
    Opening,
    Open,
    Busy,
}

public sealed record EditorLaunchPlan(EditorButton Look, string Why)
{
    public bool CanLaunch => Look == EditorButton.Launch;
}

public sealed record EditorLaunchResult(bool IsUp, string How);

/// <summary>
/// The header's editor button: the user's own launch of the shared editor, done the way an agent does it so nobody is handed the
/// lane while the editor comes up. An Editor grant in the user's name (tied to this manager process so a
/// manager that dies does not leave it held), then <c>editor_rebuild.py --relaunch-only</c>, which refuses an editor already running and
/// one whose modules were built for another engine (it would open on the "rebuild these modules?" dialog), then <c>finish</c>.
/// </summary>
public static class EditorLaunch
{
    private const string PURPOSE = "the user: launch the editor from Agent Manager";

    private const int GRANT_MINUTES = 10;

    /// <summary>The kinds that wait for the editor lane; a P4 or Deploy entry does not, so it does not stop the button.</summary>
    private static readonly string[] LANE_KINDS = ["PIE", "Build", "Editor", "Sync"];

    private const int EXIT_GRANTED = 0;

    private const int EXIT_QUEUED = 3;

    private const int EXIT_UP = 0;

    /// <summary>An acquire that is free settles the lane and may probe for a PIE first, which takes a few seconds.</summary>
    private static readonly TimeSpan ORCH_TIMEOUT = TimeSpan.FromSeconds(60);

    /// <summary>Past <c>LAUNCH_TIMEOUT_SECONDS</c> in editor_rebuild.py, so its own STUCK line is what comes back.</summary>
    private static readonly TimeSpan RELAUNCH_TIMEOUT = TimeSpan.FromMinutes(9);

    public delegate CommandResult Runner(string command, IReadOnlyList<string> arguments, string? cwd, TimeSpan timeout);

    public static EditorLaunchPlan Plan(OrchestratorView view, bool isLaunching)
    {
        if (isLaunching)
        {
            return new EditorLaunchPlan(EditorButton.Opening, "the editor is starting");
        }

        if (view.EditorPids.Count > 0)
        {
            return new EditorLaunchPlan(EditorButton.Open, $"the editor is running (pid {string.Join(", ", view.EditorPids)})");
        }

        if (view.Lane is { } lane)
        {
            return new EditorLaunchPlan(EditorButton.Busy, $"{lane.Name} holds the lane ({lane.Kind}): opening the editor now would get in its way");
        }

        if (view.Queue.FirstOrDefault(entry => LANE_KINDS.Contains(entry.Kind, StringComparer.OrdinalIgnoreCase)) is { } next)
        {
            return new EditorLaunchPlan(EditorButton.Busy, $"{next.Name} is queued for the lane ({next.Kind}) and goes first");
        }

        return new EditorLaunchPlan(EditorButton.Launch, "Open the editor. It takes an Editor grant in your name while it starts, so no agent is handed the lane meanwhile");
    }

    /// <summary>Takes minutes: call it off the UI thread.</summary>
    public static EditorLaunchResult Run(string stateDir, int managerPid, long managerStartTicks, Runner run)
    {
        var root = Path.GetFullPath(Path.Combine(stateDir, "..", ".."));
        var orchCmd = Path.Combine(root, "Tools", "Orchestrator", "orch.cmd");
        var rebuild = Path.Combine(root, "Tools", "Orchestrator", "tools", "editor_rebuild.py");
        // The orchestrator keeps the original PID and creation time for a named owner, even after it exits.
        string[] owner = ["--as", $"user-editor-{managerPid}-{managerStartTicks}", "--owner-pid", managerPid.ToString()];
        string[] grant = ["--kind", "Editor", "--purpose", PURPOSE, "--minutes", GRANT_MINUTES.ToString()];
        var acquired = run(orchCmd, [.. owner, "acquire", .. grant, "--wait", "0"], root, ORCH_TIMEOUT);
        var result = new EditorLaunchResult(false, "not opened: the orchestrator said " + LastLine(acquired.Output));
        try
        {
            if (acquired.ExitCode == EXIT_QUEUED)
            {
                result = new EditorLaunchResult(false, "not opened: an agent is ahead of you in the queue for the lane");
            }
            else if (acquired.ExitCode == EXIT_GRANTED)
            {
                var relaunch = run("python", [rebuild, "--relaunch-only"], root, RELAUNCH_TIMEOUT);
                result = relaunch.ExitCode == EXIT_UP
                    ? new EditorLaunchResult(true, "the editor is up")
                    : new EditorLaunchResult(false, "not opened: " + LastLine(relaunch.Output));
            }
        }
        finally
        {
            // finish ends the user's grant, or cancels it while it is still queued; it finds the owner's own, so no id is read from the output.
            run(orchCmd, [.. owner, "finish", "--evidence", result.How], root, ORCH_TIMEOUT);
        }

        return result;
    }

    private static string LastLine(string output)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return line is null ? "nothing" : Json.OneLine(line, 200);
    }
}
