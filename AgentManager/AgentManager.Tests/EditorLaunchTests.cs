using AgentManager.Core.Windows;
using AgentManager.Core.Model;
using AgentManager.Core.Orchestration;

namespace AgentManager.Tests;

public sealed class EditorLaunchTests
{
    private const string STATE_DIR = @"C:\Work\Game\Saved\Orchestration";

    private const int MANAGER_PID = 4242;

    private const long MANAGER_START = 12345;

    private static OrchestratorView View(int[]? editors = null, LaneEntry? lane = null, LaneEntry[]? queue = null)
    {
        return new OrchestratorView(STATE_DIR, DateTimeOffset.Now, true, false, "", "", null, lane, queue ?? [], 0, 0, 0, 0, editors ?? []);
    }

    private static LaneEntry Entry(string name, string kind)
    {
        return new LaneEntry("claude:1:2", name, kind, "why", DateTimeOffset.Now, 1);
    }

    private sealed class FakeRunner
    {
        public List<(string Command, string[] Arguments)> Calls { get; } = [];

        public required int AcquireExit { get; init; }

        public int RelaunchExit { get; init; }

        public string RelaunchOutput { get; init; } = "";

        public CommandResult Run(string command, IReadOnlyList<string> arguments, string? cwd, TimeSpan timeout)
        {
            Calls.Add((command, arguments.ToArray()));
            if (arguments.Contains("acquire"))
            {
                return new CommandResult(AcquireExit, AcquireExit == 0 ? "GRANTED abc | Editor" : "WAITING #2 abc | Editor");
            }

            return arguments.Contains("--relaunch-only") ? new CommandResult(RelaunchExit, RelaunchOutput) : new CommandResult(0, "FINISHED abc");
        }
    }

    [Fact]
    public void TheButtonOpensTheEditorOnlyWhenNoneRunsAndTheLaneIsFree()
    {
        Assert.True(EditorLaunch.Plan(View(), false).CanLaunch);

        var running = EditorLaunch.Plan(View(editors: [4020]), false);
        Assert.Equal(EditorButton.Open, running.Look);
        Assert.Contains("4020", running.Why);

        var held = EditorLaunch.Plan(View(lane: Entry("Parser pass 4", "Build")), false);
        Assert.Equal(EditorButton.Busy, held.Look);
        Assert.Contains("Parser pass 4", held.Why);
        Assert.Contains("Build", held.Why);

        var queued = EditorLaunch.Plan(View(queue: [Entry("Parser pass 4 retry", "Build")]), false);
        Assert.False(queued.CanLaunch);
        Assert.Contains("Parser pass 4 retry", queued.Why);
        Assert.True(EditorLaunch.Plan(View(queue: [Entry("push", "P4"), Entry("deploy", "Deploy")]), false).CanLaunch);

        Assert.Equal(EditorButton.Opening, EditorLaunch.Plan(View(), true).Look);
    }

    [Fact]
    public void AGrantedLaunchRunsTheRelaunchInTheUsersNameAndFinishes()
    {
        var runner = new FakeRunner { AcquireExit = 0, RelaunchExit = 0, RelaunchOutput = "editor up in 93 s\n" };

        var result = EditorLaunch.Run(STATE_DIR, MANAGER_PID, MANAGER_START, runner.Run);

        Assert.True(result.IsUp);
        Assert.Equal(3, runner.Calls.Count);
        var acquire = runner.Calls[0];
        Assert.Equal(@"C:\Work\Game\Tools\Orchestrator\orch.cmd", acquire.Command);
        Assert.Equal(["--as", "user-editor-4242-12345", "--owner-pid", "4242", "acquire", "--kind", "Editor"], acquire.Arguments[..7]);
        Assert.Equal("0", acquire.Arguments[Array.IndexOf(acquire.Arguments, "--wait") + 1]);
        Assert.Equal("python", runner.Calls[1].Command);
        Assert.Equal([@"C:\Work\Game\Tools\Orchestrator\tools\editor_rebuild.py", "--relaunch-only"], runner.Calls[1].Arguments);
        Assert.Equal(["--as", "user-editor-4242-12345", "--owner-pid", "4242", "finish"], runner.Calls[2].Arguments[..5]);
    }

    [Fact]
    public void RestartWithAReusedPidGetsANewGrantOwner()
    {
        var runner = new FakeRunner { AcquireExit = 0 };
        EditorLaunch.Run(STATE_DIR, MANAGER_PID, MANAGER_START, runner.Run);
        EditorLaunch.Run(STATE_DIR, MANAGER_PID, MANAGER_START + 1, runner.Run);

        var owners = runner.Calls.Where(call => call.Arguments.Contains("acquire")).Select(call => call.Arguments[1]).ToArray();
        Assert.NotEqual(owners[0], owners[1]);
        Assert.Equal(owners, runner.Calls.Where(call => call.Arguments.Contains("finish")).Select(call => call.Arguments[1]).ToArray());
    }

    [Fact]
    public void AQueuedRequestOpensNothingAndIsCancelled()
    {
        var runner = new FakeRunner { AcquireExit = 3 };

        var result = EditorLaunch.Run(STATE_DIR, MANAGER_PID, MANAGER_START, runner.Run);

        Assert.False(result.IsUp);
        Assert.Contains("queue", result.How);
        Assert.DoesNotContain(runner.Calls, call => call.Command == "python");
        Assert.Contains("finish", runner.Calls[^1].Arguments);
    }

    [Fact]
    public void ARefusedRelaunchSaysWhyAndStillReleasesTheGrant()
    {
        var runner = new FakeRunner
        {
            AcquireExit = 0,
            RelaunchExit = 4,
            RelaunchOutput = "NOT RELAUNCHED: the project modules are not built for the engine as it is now\n",
        };

        var result = EditorLaunch.Run(STATE_DIR, MANAGER_PID, MANAGER_START, runner.Run);

        Assert.False(result.IsUp);
        Assert.Contains("NOT RELAUNCHED", result.How);
        Assert.Contains("finish", runner.Calls[^1].Arguments);
    }

    [Fact]
    public void ARefusedRequestOpensNothing()
    {
        var runner = new FakeRunner { AcquireExit = 2 };

        var result = EditorLaunch.Run(STATE_DIR, MANAGER_PID, MANAGER_START, runner.Run);

        Assert.False(result.IsUp);
        Assert.DoesNotContain(runner.Calls, call => call.Command == "python");
    }
}
