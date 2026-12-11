using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using AgentManager.Core;
using AgentManager.Core.Accounts;
using AgentManager.Core.Model;
using AgentManager.Core.State;
using AgentManager.Core.Windows;

namespace AgentManager.Tests;

/// <summary>
/// The account watch, end to end on the real account classes: fake tokens in a scratch folder, a scratch CODEX_HOME, an injected clock,
/// and a fake for every command and console, so no real login, daemon or window is ever touched. Every job runs inline.
/// </summary>
public sealed class AccountGuardTests : IDisposable
{
    private const string THREAD = "00000000-0000-7000-8000-0000000000a1";

    private const string OTHER_THREAD = "00000000-0000-7000-8000-0000000000a2";

    private readonly string root = Path.Combine(Path.GetTempPath(), "am-guard-" + Guid.NewGuid().ToString("N"));

    private readonly string claudeDir;

    private readonly string claudeConfig;

    private readonly string codexDir;

    private readonly ClaudeAccounts claude;

    private readonly CodexAccounts codex;

    private readonly ManagerStore store = ManagerStore.InMemory();

    private readonly FakeSystem system = new();

    private readonly List<(string Text, string Kind)> notices = [];

    private readonly Process fakeDaemon;

    private readonly Process restartedDaemon;

    private DateTimeOffset now = DateTimeOffset.Now.AddMinutes(1);

    private AccountGuard guard;

    public AccountGuardTests()
    {
        claudeDir = Path.Combine(root, ".claude");
        claudeConfig = Path.Combine(root, ".claude.json");
        codexDir = Path.Combine(root, ".codex");
        Directory.CreateDirectory(claudeDir);
        Directory.CreateDirectory(codexDir);
        claude = new ClaudeAccounts(claudeDir, claudeConfig, Path.Combine(root, "accounts"));
        codex = new CodexAccounts(codexDir, Path.Combine(root, "accounts", "codex"));
        WriteClaudeLogin("a");
        WriteCodexLogin("a");
        fakeDaemon = StartIdleProcess();
        restartedDaemon = StartIdleProcess();
        guard = NewGuard();
    }

    public void Dispose()
    {
        fakeDaemon.Kill(entireProcessTree: true);
        fakeDaemon.Dispose();
        restartedDaemon.Kill(entireProcessTree: true);
        restartedDaemon.Dispose();
        Directory.Delete(root, recursive: true);
    }

    private AccountGuard NewGuard(bool mayAct = true)
    {
        var made = new AccountGuard(store, claude, codex, system, mayAct, "codex", () => now, job => job());
        made.Notice += (text, kind) => notices.Add((text, kind));
        return made;
    }

    private void WriteClaudeLogin(string who)
    {
        var tokens = new JsonObject { ["claudeAiOauth"] = new JsonObject { ["accessToken"] = "fake-access-" + who, ["refreshToken"] = "fake-refresh-" + who } };
        File.WriteAllText(Path.Combine(claudeDir, ".credentials.json"), tokens.ToJsonString());
        var config = new JsonObject { ["oauthAccount"] = new JsonObject { ["accountUuid"] = "uuid-" + who, ["emailAddress"] = who + "@example.com" } };
        File.WriteAllText(claudeConfig, config.ToJsonString());
    }

    private static string Segment(JsonObject value)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string CodexAuth(string who)
    {
        var claims = new JsonObject { ["email"] = who + "@example.com", ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_user_id"] = "user-" + who, ["chatgpt_account_id"] = "workspace" } };
        var token = Segment(new JsonObject { ["alg"] = "none" }) + "." + Segment(claims) + ".fake-signature";
        return new JsonObject { ["tokens"] = new JsonObject { ["id_token"] = token, ["access_token"] = token, ["refresh_token"] = "fake-refresh-" + who } }.ToJsonString();
    }

    private void WriteCodexLogin(string who)
    {
        File.WriteAllText(Path.Combine(codexDir, "auth.json"), CodexAuth(who));
    }

    private static Process StartIdleProcess()
    {
        return Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 120 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
    }

    private void WriteDaemonPid(Process daemon)
    {
        var folder = Path.Combine(codexDir, "app-server-daemon");
        Directory.CreateDirectory(folder);
        var pid = new JsonObject { ["pid"] = daemon.Id, ["processStartTime"] = daemon.StartTime.ToFileTimeUtc().ToString() };
        File.WriteAllText(Path.Combine(folder, "daemon.pid"), pid.ToJsonString());
    }

    /// <summary>A restart that works puts another process in the pid file, which is how the login the daemon holds is known to have moved.</summary>
    private void StartFakeDaemon()
    {
        WriteDaemonPid(fakeDaemon);
        system.Ran += run =>
        {
            if (run.Arguments.Contains("restart") && system.ExitCode == 0)
            {
                WriteDaemonPid(restartedDaemon);
            }
        };
    }

    /// <summary>A sign-in saves an account without moving the live login, the way Add account does.</summary>
    private void AddClaudeAccount(string who)
    {
        var folder = claude.NewLoginFolder();
        File.WriteAllText(Path.Combine(folder, ".credentials.json"), new JsonObject { ["claudeAiOauth"] = new JsonObject { ["accessToken"] = "fake-access-" + who, ["refreshToken"] = "fake-refresh-" + who } }.ToJsonString());
        File.WriteAllText(Path.Combine(folder, ".claude.json"), new JsonObject { ["oauthAccount"] = new JsonObject { ["accountUuid"] = "uuid-" + who, ["emailAddress"] = who + "@example.com" } }.ToJsonString());
        Assert.Equal(SignInEnd.Added, Assert.Single(claude.TakeFinishedLogins(now)).End);
    }

    private void AddCodexAccount(string who)
    {
        var folder = codex.NewLoginFolder();
        File.WriteAllText(Path.Combine(folder, "auth.json"), CodexAuth(who));
        Assert.Equal(SignInEnd.Added, Assert.Single(codex.TakeFinishedLogins(now)).End);
    }

    private string ClaudeCurrent()
    {
        return claude.CurrentEmail() ?? "";
    }

    private string CodexCurrent()
    {
        return codex.List().Single(account => account.IsCurrent).Email;
    }

    private void Advance(TimeSpan time)
    {
        now += time;
    }

    /// <summary>The guard polls the accounts on its own period, so a test moves past it.</summary>
    private void TickAfterPoll(IReadOnlyList<AgentSnapshot>? agents = null, UsageFeed claudeFeed = default, UsageFeed codexFeed = default)
    {
        Advance(TimeSpan.FromSeconds(21));
        guard.Tick(agents ?? [], claudeFeed, codexFeed, root);
    }

    private UsageFeed Refused(DateTimeOffset? resets = null)
    {
        return new UsageFeed(null, new UsageReading(now, null, resets, IsRefused: true));
    }

    private UsageFeed Used(double percent, DateTimeOffset? resets = null, bool hasCredits = false)
    {
        return new UsageFeed(new UsageReading(now, percent, resets, HasCredits: hasCredits), null);
    }

    private AgentSnapshot Agent(string key, AgentKind kind, string name, bool working = false, bool alive = true, int? pid = null, DateTimeOffset? stoppedAt = null, string? thread = null)
    {
        return new AgentSnapshot
        {
            Key = key,
            Kind = kind,
            SessionId = thread ?? key,
            Name = name,
            Surface = "CLI",
            Pid = pid,
            IsAlive = alive,
            IsWorking = working,
            HasPrompt = true,
            LastEventAt = now,
            LimitStopAt = stoppedAt,
            TranscriptPath = "a.jsonl",
            ResumeCommand = "codex resume " + (thread ?? key),
        };
    }

    private int Restarts => system.Runs.Count(run => run.Arguments.SequenceEqual(["app-server", "daemon", "restart"]));

    private List<FakeSystem.Run> AstraOpens => system.Runs.Where(run => run.Command == "python").ToList();

    [Fact]
    public void AnExhaustedAccountSwitchesOnceToTheOtherOne()
    {
        AddClaudeAccount("b");
        guard.Tick([], default, default, root);

        var feed = Refused(now.AddDays(2));
        guard.Tick([], feed, default, root);

        Assert.Equal("b@example.com", ClaudeCurrent());
        var said = Assert.Single(notices);
        Assert.Contains("a@example.com", said.Text);
        Assert.Contains("b@example.com", said.Text);
        Assert.Equal("ok", said.Kind);

        for (var i = 0; i < 5; i++)
        {
            TickAfterPoll(claudeFeed: feed);
        }

        Assert.Equal("b@example.com", ClaudeCurrent());
        Assert.Single(notices);
    }

    [Fact]
    public void WithNoSecondAccountNothingSwitchesAndNothingRuns()
    {
        guard.Tick([], default, default, root);

        guard.Tick([], default, Used(100, now.AddDays(3)), root);
        guard.Tick([], Refused(), default, root);
        TickAfterPoll([Agent("claude:s", AgentKind.Claude, "stopped", pid: 7, stoppedAt: now)]);

        Assert.Equal("a@example.com", ClaudeCurrent());
        Assert.Equal("a@example.com", CodexCurrent());
        Assert.Empty(system.Runs);
        Assert.Empty(system.Typed);
        Assert.Contains("nothing has room", guard.Status.Alert);
    }

    [Fact]
    public void WithEveryAccountOutItSaysSoOnceAndDoesNotLoop()
    {
        AddClaudeAccount("b");
        guard.Tick([], default, default, root);
        var resetsA = now.AddHours(3);
        guard.Tick([], Refused(resetsA), default, root);
        Assert.Equal("b@example.com", ClaudeCurrent());
        notices.Clear();

        Advance(AccountRules.IN_FLIGHT_SETTLE + TimeSpan.FromSeconds(1));
        guard.Tick([], Refused(now.AddHours(5)), default, root);
        for (var i = 0; i < 10; i++)
        {
            TickAfterPoll();
        }

        Assert.Equal("b@example.com", ClaudeCurrent());
        var said = Assert.Single(notices);
        Assert.Equal("warn", said.Kind);
        Assert.Contains("nothing has room", said.Text);
        Assert.Contains(AccountRules.TimeText(resetsA), said.Text);
        Assert.True(guard.Status.IsBad);
        Assert.Contains("nothing has room", guard.Status.Alert);
        Assert.Contains(AccountRules.TimeText(resetsA), guard.Status.Alert);
    }

    [Fact]
    public void AResetTimePassingClearsTheAccountAndTheSwitchGoesBack()
    {
        AddClaudeAccount("b");
        guard.Tick([], default, default, root);
        var resetsA = now.AddHours(3);
        guard.Tick([], Refused(resetsA), default, root);
        Advance(AccountRules.IN_FLIGHT_SETTLE + TimeSpan.FromSeconds(1));
        guard.Tick([], Refused(now.AddHours(5)), default, root);
        Assert.Equal("b@example.com", ClaudeCurrent());

        now = resetsA.AddMinutes(1);
        TickAfterPoll();

        Assert.Equal("a@example.com", ClaudeCurrent());
        Assert.Equal(1, notices.Count(notice => notice.Text.Contains("nothing has room", StringComparison.Ordinal)));
        Assert.DoesNotContain("nothing has room", guard.Status.Alert ?? "");
    }

    [Fact]
    public void AnAccountStillInUseIsNotLeftJustBecauseAnotherHasReset()
    {
        AddClaudeAccount("b");
        guard.Tick([], default, default, root);
        var resetsA = now.AddHours(3);
        guard.Tick([], Refused(resetsA), default, root);
        now = resetsA.AddMinutes(1);

        TickAfterPoll();

        Assert.Equal("b@example.com", ClaudeCurrent());
    }

    [Fact]
    public void GettingCloseToTheLimitSwitchesAtTheThresholdAndNotBefore()
    {
        AddCodexAccount("b");
        guard.Tick([], default, default, root);

        guard.Tick([], default, Used(AccountRules.ABOUT_TO_RUN_OUT_PERCENT - 1, now.AddDays(3)), root);
        Assert.Equal("a@example.com", CodexCurrent());

        Advance(TimeSpan.FromSeconds(1));
        guard.Tick([], default, Used(AccountRules.ABOUT_TO_RUN_OUT_PERCENT, now.AddDays(3)), root);
        Assert.Equal("b@example.com", CodexCurrent());
    }

    [Fact]
    public void ANearlyFullAccountIsNotWhereItMoves()
    {
        AddCodexAccount("b");
        var idB = codex.List().Single(account => account.Email == "b@example.com").Id;
        store.Change(data => data.Accounts.Codex.UsageOf(idB).UsedPercent = AccountRules.ABOUT_TO_RUN_OUT_PERCENT + 1);
        store.Change(data => data.Accounts.Codex.UsageOf(idB).ResetsAt = now.AddDays(1));
        guard.Tick([], default, default, root);

        guard.Tick([], default, Used(99, now.AddDays(3)), root);

        Assert.Equal("a@example.com", CodexCurrent());
    }

    [Fact]
    public void TheEmptiestAccountIsChosen()
    {
        AddCodexAccount("b");
        AddCodexAccount("c");
        var accounts = codex.List();
        store.Change(data =>
        {
            data.Accounts.Codex.UsageOf(accounts.Single(a => a.Email == "b@example.com").Id).UsedPercent = 70;
            data.Accounts.Codex.UsageOf(accounts.Single(a => a.Email == "c@example.com").Id).UsedPercent = 20;
        });
        guard.Tick([], default, default, root);

        guard.Tick([], default, Used(100, now.AddDays(3)), root);

        Assert.Equal("c@example.com", CodexCurrent());
    }

    [Fact]
    public void TurningItOffStopsTheSwitchButNotTheLimitShowing()
    {
        AddClaudeAccount("b");
        store.Change(data => data.Settings.AutoSwitchAccounts = false);
        guard.Tick([], default, default, root);

        guard.Tick([], Refused(now.AddDays(1)), default, root);

        Assert.Equal("a@example.com", ClaudeCurrent());
        Assert.Contains("switching automatically is off", guard.Status.Alert);
    }

    [Fact]
    public void AScreenshotRunReadsAndShowsAndNeverMovesALogin()
    {
        guard = NewGuard(mayAct: false);
        AddClaudeAccount("b");
        guard.Tick([], default, default, root);

        guard.Tick([], Refused(now.AddDays(1)), default, root);

        Assert.Equal("a@example.com", ClaudeCurrent());
        Assert.Empty(notices);
    }

    [Fact]
    public void TheGapStopsTwoAccountsTradingPlaces()
    {
        AddClaudeAccount("b");
        guard.Tick([], default, default, root);
        guard.Tick([], Refused(now.AddMinutes(1)), default, root);
        Assert.Equal("b@example.com", ClaudeCurrent());

        Advance(AccountRules.IN_FLIGHT_SETTLE + TimeSpan.FromSeconds(1));
        guard.Tick([], Refused(now.AddHours(5)), default, root);
        Advance(TimeSpan.FromMinutes(2));
        guard.Tick([], default, default, root);

        Assert.Equal("b@example.com", ClaudeCurrent());

        Advance(AccountRules.MIN_SWITCH_GAP);
        guard.Tick([], default, default, root);

        Assert.Equal("a@example.com", ClaudeCurrent());
    }

    [Fact]
    public void ARefusalStillInFlightAfterTheMoveIsNotHeldAgainstTheNewAccount()
    {
        AddClaudeAccount("b");
        guard.Tick([], default, default, root);
        guard.Tick([], Refused(now.AddHours(3)), default, root);
        Assert.Equal("b@example.com", ClaudeCurrent());

        Advance(TimeSpan.FromSeconds(3));
        guard.Tick([], Refused(now.AddHours(3)), default, root);

        var idB = claude.List(now).Single(account => account.IsCurrent).Id;
        Assert.False(store.Read(data => AccountRules.IsOut(data.Accounts.Claude.Usage.GetValueOrDefault(idB), now)));
    }

    [Fact]
    public void FiguresFromBeforeTheDaemonStartedSayNothingAboutItsLogin()
    {
        StartFakeDaemon();
        AddCodexAccount("b");
        guard.Tick([], default, default, root);

        guard.Tick([], default, new UsageFeed(new UsageReading(fakeDaemon.StartTime.AddHours(-1), 100, now.AddDays(3)), null), root);

        Assert.Equal("a@example.com", CodexCurrent());
        Assert.Equal(0, Restarts);
    }

    [Fact]
    public void AUserSwitchKeepsTheChosenAccountEvenIfItWasMarkedOut()
    {
        AddClaudeAccount("b");
        guard.Tick([], default, default, root);
        guard.Tick([], Refused(now.AddDays(2)), default, root);
        Assert.Equal("b@example.com", ClaudeCurrent());
        notices.Clear();

        var idA = claude.List(now).Single(account => account.Email == "a@example.com").Id;
        Assert.True(claude.Switch(idA, now).IsDone);
        TickAfterPoll();

        Assert.Equal("a@example.com", ClaudeCurrent());
        Assert.Empty(notices);
    }

    [Fact]
    public void ACodexSwitchRestartsTheDaemonOnceAndAfterTheLoginMoved()
    {
        StartFakeDaemon();
        AddCodexAccount("b");
        guard.Tick([], default, default, root);
        string? loginAtRestart = null;
        system.Ran += run =>
        {
            if (run.Arguments.Contains("restart"))
            {
                loginAtRestart = File.ReadAllText(Path.Combine(codexDir, "auth.json"));
            }
        };

        var feed = Used(100, now.AddDays(3));
        guard.Tick([], default, feed, root);
        for (var i = 0; i < 5; i++)
        {
            TickAfterPoll(codexFeed: feed);
        }

        Assert.Equal(1, Restarts);
        Assert.Contains("fake-refresh-b", loginAtRestart);
        Assert.Equal(codexDir, system.Runs.Single().Environment!["CODEX_HOME"]);
    }

    [Fact]
    public void ASwitchFromTheMenuRestartsTheDaemonOnTheChosenLogin()
    {
        StartFakeDaemon();
        AddCodexAccount("b");
        guard.Tick([], default, default, root);
        string? loginAtRestart = null;
        system.Ran += run =>
        {
            if (run.Arguments.Contains("restart"))
            {
                loginAtRestart = File.ReadAllText(Path.Combine(codexDir, "auth.json"));
            }
        };

        var id = codex.List().Single(account => account.Email == "b@example.com").Id;
        var result = guard.SwitchCodexByHand(id);

        Assert.True(result.IsDone);
        Assert.Equal("b@example.com", CodexCurrent());
        Assert.Equal(1, Restarts);
        Assert.Contains("fake-refresh-b", loginAtRestart);
        Assert.Null(codex.DaemonStillOn());
        for (var i = 0; i < 5; i++)
        {
            TickAfterPoll();
        }

        Assert.Equal(1, Restarts);
    }

    [Fact]
    public void ADaemonThatWillNotRestartIsNotAskedAgainAndTheBarSaysSo()
    {
        StartFakeDaemon();
        AddCodexAccount("b");
        guard.Tick([], default, default, root);
        system.ExitCode = 1;

        guard.Tick([], default, Used(100, now.AddDays(3)), root);
        for (var i = 0; i < 40; i++)
        {
            TickAfterPoll();
        }

        Assert.Equal(1, Restarts);
        Assert.Contains("would not restart", guard.Status.Alert);
        Assert.True(guard.Status.IsBad);
    }

    [Fact]
    public void AnAstraThatLostItsWindowGetsANewOneOncePerChannel()
    {
        StartFakeDaemon();
        AddCodexAccount("b");
        var astra = Agent("codex:" + THREAD, AgentKind.Codex, "Astra: parser", working: true, thread: THREAD);
        var duplicate = Agent("codex:" + OTHER_THREAD, AgentKind.Codex, "Astra: parser", working: true, thread: OTHER_THREAD) with { LastEventAt = now.AddMinutes(-5) };
        var agents = new[] { astra, duplicate };
        guard.Tick(agents, default, default, root);

        guard.Tick(agents, default, Used(100, now.AddDays(3)), root);
        Assert.Empty(AstraOpens);
        for (var i = 0; i < 5; i++)
        {
            TickAfterPoll(agents);
        }

        var open = Assert.Single(AstraOpens);
        Assert.Equal(["--resume", "parser", THREAD], open.Arguments.Skip(1));
        Assert.EndsWith("astra.py", open.Arguments[0]);
        Assert.Equal(root, open.Cwd);
    }

    [Fact]
    public void AWindowThatSurvivedTheRestartNeverGetsASecondOne()
    {
        StartFakeDaemon();
        AddCodexAccount("b");
        system.Processes.Add((501, "codex.exe \"Run .claude/scripts/orch.cmd --as astra-parser inbox parser and do what it says.\""));
        var astra = Agent("codex:" + THREAD, AgentKind.Codex, "Astra: parser", working: true, thread: THREAD);
        guard.Tick([astra], default, default, root);

        guard.Tick([astra], default, Used(100, now.AddDays(3)), root);
        for (var i = 0; i < 20; i++)
        {
            TickAfterPoll([astra]);
        }

        Assert.Empty(AstraOpens);
        Assert.Empty(system.Typed);
    }

    [Fact]
    public void AnAstraStoppedOnTheLimitIsTypedIntoItsOwnWindowEvenWhenItsCardNamesAnother()
    {
        StartFakeDaemon();
        AddCodexAccount("b");
        system.Processes.Add((500, "codex.exe \"Run .claude/scripts/orch.cmd --as astra-other inbox other and do what it says.\""));
        system.Processes.Add((501, $"codex.exe resume {THREAD} \"Run .claude/scripts/orch.cmd --as astra-parser inbox parser\""));
        system.Screens[501] = FakeSystem.EmptyCodexBox();
        var stopped = Agent("codex:" + THREAD, AgentKind.Codex, "Astra: parser", pid: 500, stoppedAt: now, thread: THREAD);
        guard.Tick([], default, default, root);

        guard.Tick([stopped], default, new UsageFeed(null, new UsageReading(now, null, now.AddDays(3), IsRefused: true)), root);
        for (var i = 0; i < 4; i++)
        {
            TickAfterPoll([stopped]);
        }

        var typed = Assert.Single(system.Typed);
        Assert.Equal(501, typed.Pid);
        Assert.Contains("--as astra-parser inbox parser", typed.Text);
        Assert.Contains(LimitRecovery.CARRY_ON, typed.Text);
        Assert.Equal([501], system.Entered);
        Assert.Empty(AstraOpens);
    }

    [Fact]
    public void AnAstraWhoseRestartedTurnWasAbortedAtOnceIsTypedIntoAgain()
    {
        StartFakeDaemon();
        AddCodexAccount("b");
        system.Processes.Add((501, "codex.exe \"Run .claude/scripts/orch.cmd --as astra-parser inbox parser and do what it says.\""));
        system.Screens[501] = FakeSystem.EmptyCodexBox();
        var astra = Agent("codex:" + THREAD, AgentKind.Codex, "Astra: parser", working: true, thread: THREAD) with { LastTextAt = now.AddMinutes(-2) };
        guard.Tick([astra], default, default, root);
        guard.Tick([astra], default, Used(100, now.AddDays(3)), root);

        var aborted = astra with { IsWorking = false, LastPromptAt = now.AddSeconds(30) };
        Advance(TimeSpan.FromMinutes(4));
        TickAfterPoll([aborted]);

        var typed = Assert.Single(system.Typed);
        Assert.Equal(501, typed.Pid);
        Assert.Contains("--as astra-parser inbox parser", typed.Text);
        Assert.Empty(AstraOpens);
    }

    [Fact]
    public void AnAstraThatDoesNotComeBackIsNotLeftSilently()
    {
        StartFakeDaemon();
        AddCodexAccount("b");
        var astra = Agent("codex:" + THREAD, AgentKind.Codex, "Astra: parser", working: true, thread: THREAD);
        guard.Tick([astra], default, default, root);
        guard.Tick([astra], default, Used(100, now.AddDays(3)), root);
        system.Processes.Add((501, "codex.exe --as astra-parser"));
        system.Processes.Add((502, "codex.exe --as astra-parser"));

        Advance(TimeSpan.FromMinutes(4));
        TickAfterPoll([astra with { IsWorking = false }]);

        Assert.Contains(notices, notice => notice.Kind == "warn" && notice.Text.Contains("did not come back", StringComparison.Ordinal));
    }

    [Fact]
    public void AStoppedClaudeWithAnEmptyBoxIsPromptedOnce()
    {
        AddClaudeAccount("b");
        system.Screens[42] = FakeSystem.EmptyClaudeBox();
        var stopped = Agent("claude:s", AgentKind.Claude, "stopped", pid: 42, stoppedAt: now);
        guard.Tick([], default, default, root);
        guard.Tick([stopped], Refused(now.AddDays(1)), default, root);
        Assert.Equal("b@example.com", ClaudeCurrent());
        Assert.Empty(system.Typed);

        for (var i = 0; i < 6; i++)
        {
            TickAfterPoll([stopped]);
        }

        var typed = Assert.Single(system.Typed);
        Assert.Equal(42, typed.Pid);
        Assert.Equal(LimitRecovery.CARRY_ON, typed.Text);
        Assert.Equal([42], system.Entered);
    }

    [Fact]
    public void AStoppedCardDoesNotReadAsDoneWhileItWaitsForItsPrompt()
    {
        AddClaudeAccount("b");
        var stopped = Agent("claude:s", AgentKind.Claude, "stopped", pid: 42, stoppedAt: now);
        guard.Tick([], default, default, root);
        guard.Tick([], Refused(now.AddDays(1)), default, root);
        Assert.Equal("b@example.com", ClaudeCurrent());

        Assert.Contains("gets a prompt", guard.NoteFor(stopped));
    }

    [Fact]
    public void WithOneAccountAStoppedCardReadsAsBeforeOnceItsLimitHasPassed()
    {
        var stopped = Agent("claude:s", AgentKind.Claude, "stopped", pid: 42, stoppedAt: now);
        guard.Tick([], default, default, root);
        var resets = now.AddHours(1);
        guard.Tick([], Refused(resets), default, root);
        Assert.Contains("usage limit", guard.NoteFor(stopped));

        now = resets.AddMinutes(1);
        guard.Tick([], default, default, root);

        Assert.Null(guard.NoteFor(stopped));
    }

    [Fact]
    public void AStoppedClaudeWithTextInItsBoxIsLeftAloneAndNamedOnce()
    {
        AddClaudeAccount("b");
        system.Screens[42] = new ConsoleScreen(["──────────────────", "> half a thought", "──────────────────", "  footer"], 16, 1);
        var stopped = Agent("claude:s", AgentKind.Claude, "halfway", pid: 42, stoppedAt: now);
        guard.Tick([], default, default, root);
        guard.Tick([stopped], Refused(now.AddDays(1)), default, root);

        for (var i = 0; i < 6; i++)
        {
            TickAfterPoll([stopped]);
        }

        Assert.Empty(system.Typed);
        Assert.Single(notices, notice => notice.Text.Contains("halfway", StringComparison.Ordinal) && notice.Kind == "warn");
        Assert.Contains("halfway", guard.Status.Alert);
        Assert.Contains("needs a message", guard.NoteFor(stopped));
    }

    [Fact]
    public void AStoppedClaudeWithADialogOpenIsNotTypedInto()
    {
        AddClaudeAccount("b");
        system.Screens[42] = FakeSystem.EmptyClaudeBox();
        var stopped = Agent("claude:s", AgentKind.Claude, "asking", pid: 42, stoppedAt: now) with { WaitingFor = "permission" };
        guard.Tick([], default, default, root);
        guard.Tick([stopped], Refused(now.AddDays(1)), default, root);

        for (var i = 0; i < 4; i++)
        {
            TickAfterPoll([stopped]);
        }

        Assert.Empty(system.Typed);
        Assert.Empty(system.Entered);
    }

    [Fact]
    public void AClaudeWithNoConsoleIsNamedForTheUser()
    {
        AddClaudeAccount("b");
        var stopped = Agent("claude:s", AgentKind.Claude, "desktop one", pid: 42, stoppedAt: now) with { Surface = "DESKTOP" };
        guard.Tick([], default, default, root);
        guard.Tick([stopped], Refused(now.AddDays(1)), default, root);

        for (var i = 0; i < 4; i++)
        {
            TickAfterPoll([stopped]);
        }

        Assert.Empty(system.Typed);
        Assert.Contains(notices, notice => notice.Text.Contains("desktop one", StringComparison.Ordinal));
    }

    [Fact]
    public void ATurnStoppedLongAgoGetsNoPrompt()
    {
        AddClaudeAccount("b");
        system.Screens[42] = FakeSystem.EmptyClaudeBox();
        var stale = Agent("claude:s", AgentKind.Claude, "stale", pid: 42, stoppedAt: now - LimitRecovery.NUDGE_WITHIN - TimeSpan.FromHours(1));
        guard.Tick([stale], default, default, root);

        for (var i = 0; i < 4; i++)
        {
            TickAfterPoll([stale]);
        }

        Assert.Empty(system.Typed);
    }

    [Fact]
    public void ABoxThatDoesNotReadBackAsThePromptIsErasedAndNotSent()
    {
        var console = new FakeConsole(FakeSystem.EmptyClaudeBox()) { EchoesTyping = false };

        var (isSent, _) = PromptTyping.TypeIfEmpty(AgentKind.Claude, "carry on", console, _ => { });

        Assert.False(isSent);
        Assert.False(console.EnterPressed);
        Assert.Equal("carry on".Length, console.Erased);
    }

    [Fact]
    public void KeysTypedBeforeEnterLeaveThePromptUnsent()
    {
        var console = new FakeConsole(FakeSystem.EmptyClaudeBox());

        var (isSent, _) = PromptTyping.TypeIfEmpty(AgentKind.Claude, "/color yellow", console, _ => console.Type("/color yellowd"));

        Assert.False(isSent);
        Assert.False(console.EnterPressed);
    }

    [Fact]
    public void TheCardSaysWhyItStoppedAndWhenWhileTheAccountIsOut()
    {
        guard.Tick([], default, default, root);
        var resets = now.AddDays(1);
        guard.Tick([], Refused(resets), default, root);

        var note = guard.NoteFor(Agent("claude:s", AgentKind.Claude, "stopped", pid: 42, stoppedAt: now));

        Assert.Contains("usage limit", note);
        Assert.Contains(AccountRules.TimeText(resets), note);
        Assert.Null(guard.NoteFor(Agent("claude:t", AgentKind.Claude, "fine", pid: 43)));
    }

    [Fact]
    public void TheMenuHintShowsPercentAndReset()
    {
        var resets = now.AddDays(1);
        var id = claude.List(now).Single().Id;
        guard.Tick([], default, default, root);
        store.Change(data =>
        {
            data.Accounts.Claude.UsageOf(id).UsedPercent = 62;
            data.Accounts.Claude.UsageOf(id).ResetsAt = resets;
        });

        Assert.Equal($"Ultra · 62% · resets {AccountRules.TimeText(resets)}", guard.Hint(UsageProvider.Claude, id, "Ultra"));
    }

    [Fact]
    public void ClaudesOwnCacheIsReadForTheAccountItNames()
    {
        var config = JsonNode.Parse(File.ReadAllText(claudeConfig))!;
        config["cachedUsageUtilization"] = JsonNode.Parse($$$"""{"fetchedAtMs":{{{now.ToUnixTimeMilliseconds()}}},"accountUuid":"uuid-a","utilization":{"limits":[{"percent":62,"resets_at":"{{{now.AddDays(1):O}}}","scope":null,"is_active":true}]}}""");
        File.WriteAllText(claudeConfig, config.ToJsonString());

        guard.Tick([], default, default, root);

        var view = guard.Status.Accounts.Single(account => account.Provider == UsageProvider.Claude);
        Assert.Equal(62, view.UsedPercent);
        Assert.False(view.IsOut);
    }

    [Fact]
    public void NoTokenEverReachesTheStatusOrTheHints()
    {
        guard.Tick([], default, default, root);

        var shown = System.Text.Json.JsonSerializer.Serialize(guard.Status) + guard.Hint(UsageProvider.Claude, "x", "");

        Assert.DoesNotContain("fake-", shown);
    }

    private sealed class FakeConsole(ConsoleScreen start) : IAgentConsole
    {
        private ConsoleScreen screen = start;

        public string? TypedText { get; private set; }

        public bool EnterPressed { get; private set; }

        public int Erased { get; private set; }

        public bool EchoesTyping { get; init; } = true;

        public ConsoleScreen? ReadScreen()
        {
            return screen;
        }

        public bool Type(string text)
        {
            TypedText = text;
            if (EchoesTyping)
            {
                var promptRow = screen.CursorRow;
                var rows = screen.Rows.ToList();
                rows[promptRow] = rows[promptRow][..1] + " " + text;
                screen = screen with { Rows = rows, CursorColumn = 2 + text.Length };
            }

            return true;
        }

        public bool PressEnter()
        {
            EnterPressed = true;
            return true;
        }

        public bool PressStash()
        {
            return true;
        }

        public bool Erase(int characters)
        {
            Erased = characters;
            return true;
        }
    }

    private sealed class FakeSystem : IAccountSystem
    {
        public sealed record Run(string Command, IReadOnlyList<string> Arguments, string? Cwd, IReadOnlyDictionary<string, string>? Environment);

        public List<Run> Runs { get; } = [];

        public event Action<Run>? Ran;

        public int ExitCode { get; set; }

        public List<(int Pid, string? CommandLine)> Processes { get; } = [];

        public Dictionary<int, ConsoleScreen> Screens { get; } = [];

        public List<(int Pid, string Text)> Typed { get; } = [];

        public List<int> Entered { get; } = [];

        public static ConsoleScreen EmptyClaudeBox()
        {
            return new ConsoleScreen(["──────────────────", ">", "──────────────────", "  footer"], 2, 1);
        }

        public static ConsoleScreen EmptyCodexBox()
        {
            return new ConsoleScreen(["› Ask Codex to do anything", "", "  footer"], 2, 0);
        }

        CommandResult IAccountSystem.Run(string command, IReadOnlyList<string> arguments, string? cwd, TimeSpan timeout, IReadOnlyDictionary<string, string>? environment)
        {
            var run = new Run(command, arguments, cwd, environment);
            Runs.Add(run);
            Ran?.Invoke(run);
            return new CommandResult(ExitCode, "");
        }

        public IReadOnlyList<(int Pid, string? CommandLine)> CodexProcesses()
        {
            return Processes;
        }

        public T WithConsole<T>(int pid, Func<IAgentConsole, T> work, Func<string, T> failed)
        {
            if (!Screens.TryGetValue(pid, out var screen))
            {
                return failed($"no console for pid {pid}");
            }

            var console = new FakeConsole(screen);
            var result = work(console);
            if (console.TypedText is { } text)
            {
                Typed.Add((pid, text));
            }

            if (console.EnterPressed)
            {
                Entered.Add(pid);
            }

            return result;
        }

        public void Wait(TimeSpan time)
        {
        }
    }

    private sealed class FakeFetcher : IUsageFetcher
    {
        public List<string> Renewed { get; } = [];

        public List<string> ClaudeTokens { get; } = [];

        public FetchAnswer Claude { get; set; } = new("""{"limits":[{"kind":"session","group":"session","percent":10,"resets_at":"2099-01-01T00:00:00+00:00","scope":null,"is_active":false},{"kind":"weekly_all","group":"weekly","percent":31,"resets_at":"2099-01-05T00:00:00+00:00","scope":null,"is_active":true}]}""", null);

        public FetchAnswer Codex { get; set; } = new("""{"rate_limit":{"allowed":false,"limit_reached":true,"primary_window":{"used_percent":100,"limit_window_seconds":604800,"reset_at":4070908800}},"credits":{"has_credits":false},"rate_limit_reached_type":{"type":"workspace_owner_credits_depleted"}}""", null);

        public FetchAnswer FetchClaude(string accessToken)
        {
            ClaudeTokens.Add(accessToken);
            return Claude;
        }

        public FetchAnswer FetchCodex(string accessToken, string? accountId)
        {
            return Codex;
        }

        public TokenGrant RenewClaude(string refreshToken, string scopes)
        {
            Renewed.Add(refreshToken);
            return new TokenGrant("renewed-access", "renewed-refresh", 3600, null, null, null);
        }
    }

    private AccountGuard GuardFetchingWith(FakeFetcher fetcher, bool mayAct = true)
    {
        return new AccountGuard(store, claude, codex, system, mayAct, "codex", () => now, job => job(), fetcher);
    }

    /// <summary>Saves a second Claude login whose access token has run out, and puts "a" back live.</summary>
    private void SaveExpiredClaudeLogin(string who)
    {
        var tokens = new JsonObject { ["claudeAiOauth"] = new JsonObject { ["accessToken"] = "fake-access-" + who, ["refreshToken"] = "fake-refresh-" + who, ["expiresAt"] = now.AddHours(-1).ToUnixTimeMilliseconds() } };
        File.WriteAllText(Path.Combine(claudeDir, ".credentials.json"), tokens.ToJsonString());
        var config = new JsonObject { ["oauthAccount"] = new JsonObject { ["accountUuid"] = "uuid-" + who, ["emailAddress"] = who + "@example.com" } };
        File.WriteAllText(claudeConfig, config.ToJsonString());
        claude.List(now);
        WriteClaudeLogin("a");
    }

    [Fact]
    public void EveryAccountsFiguresAreFetchedSoNoneShowsNoData()
    {
        guard = GuardFetchingWith(new FakeFetcher());

        TickAfterPoll();

        var cards = guard.Status.Usage!;
        var claudeCard = cards.Single(card => card.Provider == UsageProvider.Claude);
        var codexCard = cards.Single(card => card.Provider == UsageProvider.Codex);
        Assert.Equal(["5-hour", "Week"], claudeCard.Meters.Select(meter => meter.Label));
        Assert.Equal(UsageStatus.Ready, claudeCard.Status);
        Assert.Equal(UsageStatus.AtLimit, codexCard.Status);
        Assert.Equal("the workspace's credits are used up", codexCard.OutReason);
    }

    [Fact]
    public void AFailedFetchShowsWhyOnTheCard()
    {
        guard = GuardFetchingWith(new FakeFetcher { Claude = new FetchAnswer(null, "Anthropic rejected its login (401)") });

        TickAfterPoll();

        var card = guard.Status.Usage!.Single(card => card.Provider == UsageProvider.Claude);
        Assert.Equal(UsageStatus.FetchFailed, card.Status);
        Assert.Equal("couldn't fetch: Anthropic rejected its login (401)", card.Note);
    }

    [Fact]
    public void OnlyTheManagerThatMayMoveLoginsRenewsASavedOne()
    {
        SaveExpiredClaudeLogin("b");
        var watching = new FakeFetcher();
        guard = GuardFetchingWith(watching, mayAct: false);

        TickAfterPoll();

        Assert.Empty(watching.Renewed);
        Assert.Contains("expired", guard.Status.Usage!.Single(card => card.Email == "b@example.com").Note);

        var acting = new FakeFetcher();
        guard = GuardFetchingWith(acting);
        TickAfterPoll();

        Assert.Equal(["fake-refresh-b"], acting.Renewed);
        Assert.Contains("renewed-access", acting.ClaudeTokens);
    }

    [Fact]
    public void OpeningThePanelFetchesAgainOnlyOnceTheLastFetchIsAMinuteOld()
    {
        var fetcher = new FakeFetcher();
        guard = GuardFetchingWith(fetcher);
        TickAfterPoll();

        guard.FetchUsageSoon();
        TickAfterPoll();
        Assert.Single(fetcher.ClaudeTokens);

        Advance(TimeSpan.FromMinutes(1));
        guard.FetchUsageSoon();
        TickAfterPoll();
        Assert.Equal(2, fetcher.ClaudeTokens.Count);
    }
}
