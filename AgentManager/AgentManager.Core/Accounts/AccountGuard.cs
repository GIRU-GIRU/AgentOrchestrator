using System.Collections.Concurrent;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentManager.Core.Diagnostics;
using AgentManager.Core.Model;
using AgentManager.Core.State;
using AgentManager.Core.Transcripts;
using AgentManager.Core.Windows;

namespace AgentManager.Core.Accounts;

/// <summary>
/// Moves the login when an account runs out of usage, and brings back what that stopped. Runs from the hub's tick, which only merges
/// readings; anything slow (the accounts' files, the daemon's restart, a console) runs off it, one job per provider at a time.
/// The rules are in <see cref="AccountRules"/> and <see cref="LimitRecovery"/>; this holds the order they run in.
/// </summary>
public sealed class AccountGuard
{
    private const string LOG_AREA = "accounts";

    private const string OK = "ok";

    private const string WARN = "warn";

    private const string ASTRA_SCRIPT = "Tools/Orchestrator/master-agent/astra.py";

    private const string PYTHON = "python";

    /// <summary>
    /// Named on the restart, so it can only reach the daemon whose login was just moved: a run on a scratch home has this variable taken
    /// out with the other agent session variables, and would otherwise restart the real daemon.
    /// </summary>
    private const string CODEX_HOME = "CODEX_HOME";

    private static readonly TimeSpan POLL = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan RECOVERY_PERIOD = TimeSpan.FromSeconds(5);

    /// <summary>A window that lost its daemon reconnects in a moment; only one still missing after this has really gone.</summary>
    private static readonly TimeSpan WINDOW_SETTLE = TimeSpan.FromSeconds(10);

    /// <summary>By now a brought-back Astra has started a turn, or it needs someone to look at it.</summary>
    private static readonly TimeSpan VERIFY_AFTER = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan NUDGE_RETRY = TimeSpan.FromMinutes(1);

    /// <summary>The daemon waits a minute for running turns before forcing them (measured), so this has to outlast that.</summary>
    private static readonly TimeSpan RESTART_TIMEOUT = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan OPEN_TIMEOUT = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan SWITCH_NOTE_SHOWS = TimeSpan.FromMinutes(15);

    /// <summary>How often every saved account's usage is fetched while the manager runs.</summary>
    private static readonly TimeSpan FETCH_EVERY = TimeSpan.FromMinutes(5);

    /// <summary>Opening the usage panel fetches again only when the last fetch is older than this.</summary>
    private static readonly TimeSpan FETCH_ON_OPEN_GAP = TimeSpan.FromMinutes(1);

    /// <summary>A server that asked to slow down is left alone this long.</summary>
    private static readonly TimeSpan FETCH_BACKOFF = TimeSpan.FromMinutes(15);

    private readonly ManagerStore store;

    private readonly ClaudeAccounts claude;

    private readonly CodexAccounts codex;

    private readonly IAccountSystem system;

    private readonly bool mayAct;

    private readonly Func<DateTimeOffset> clock;

    private readonly Action<Action> dispatch;

    private readonly string codexCommand;

    private readonly int[] jobs = new int[2];

    private readonly NudgeState[] nudges = [new(), new()];

    private readonly DateTimeOffset[] nextRecovery = new DateTimeOffset[2];

    private int pollJob;

    private DateTimeOffset nextPoll;

    private volatile Known? known;

    private volatile IReadOnlyList<AgentSnapshot> agents = [];

    private volatile string? project;

    private readonly IUsageFetcher? fetcher;

    /// <summary>Why an account's last fetch failed, by provider and id; gone once one works.</summary>
    private readonly ConcurrentDictionary<(UsageProvider Provider, string Id), string> fetchProblems = new();

    private int fetchJob;

    private DateTimeOffset nextFetch;

    /// <summary>UTC ticks, written by the tick and read by the panel's thread.</summary>
    private long lastFetchTicks;

    private volatile bool isFetchWanted;

    private volatile bool wasToldToSlowDown;

    private sealed record Known(
        IReadOnlyList<AccountChoice> Claude,
        string? ClaudeRunning,
        IReadOnlyList<AccountChoice> Codex,
        CodexRunning CodexRunning,
        UsageReading? ClaudeCache);

    private sealed class NudgeState
    {
        public Dictionary<string, DateTimeOffset> NextTry { get; } = [];

        public HashSet<string> Said { get; } = [];

        public volatile IReadOnlySet<string> Waiting = new HashSet<string>();
    }

    /// <param name="mayAct">False for a <c>--screenshot</c> run, a scratch data folder, or a second manager: those read and show, and never move a login.</param>
    /// <param name="dispatch">How a slow job runs; a test runs it inline.</param>
    /// <param name="fetcher">Fetches every account's usage; none in a test that makes no network call. Saved Claude logins are renewed only when <paramref name="mayAct"/>.</param>
    public AccountGuard(ManagerStore store, ClaudeAccounts claude, CodexAccounts codex, IAccountSystem system, bool mayAct, string codexCommand = "codex", Func<DateTimeOffset>? clock = null, Action<Action>? dispatch = null, IUsageFetcher? fetcher = null)
    {
        this.fetcher = fetcher;
        this.store = store;
        this.claude = claude;
        this.codex = codex;
        this.system = system;
        this.mayAct = mayAct;
        this.codexCommand = codexCommand;
        this.clock = clock ?? (() => DateTimeOffset.Now);
        this.dispatch = dispatch ?? (job => Task.Run(job));
    }

    /// <summary>A toast for the user: its text and its kind.</summary>
    public event Action<string, string>? Notice;

    public AccountsStatus Status { get; private set; } = AccountsStatus.Empty;

    /// <summary>The usage panel opened: fetch now, unless the last fetch is fresh.</summary>
    public void FetchUsageSoon()
    {
        if (clock().UtcTicks - Interlocked.Read(ref lastFetchTicks) >= FETCH_ON_OPEN_GAP.Ticks)
        {
            isFetchWanted = true;
        }
    }

    public string Hint(UsageProvider provider, string id, string plan)
    {
        var now = clock();
        return store.Read(data => AccountRules.Hint(data.Accounts.For(provider).Usage.GetValueOrDefault(id), plan, now));
    }

    public void Tick(IReadOnlyList<AgentSnapshot> raw, UsageFeed claudeFeed, UsageFeed codexFeed, string? projectFolder)
    {
        var now = clock();
        agents = raw;
        project = projectFolder;
        if (now >= nextPoll)
        {
            nextPoll = now + POLL;
            Poll();
        }

        if (known is not { } facts)
        {
            return;
        }

        Merge(UsageProvider.Claude, facts.ClaudeRunning, null, AccountRules.IN_FLIGHT_SETTLE, claudeFeed, facts.ClaudeCache, facts.Claude, now);
        var daemonSince = facts.CodexRunning.Since;
        Merge(UsageProvider.Codex, facts.CodexRunning.Id, daemonSince, daemonSince is null ? AccountRules.IN_FLIGHT_SETTLE : TimeSpan.Zero, codexFeed, null, facts.Codex, now);
        ClearFixedDaemon(facts);
        if (fetcher is not null && (now >= nextFetch || isFetchWanted))
        {
            StartFetch(facts, now);
        }

        if (mayAct)
        {
            Drive(UsageProvider.Claude, facts.ClaudeRunning, facts.Claude, now);
            Drive(UsageProvider.Codex, facts.CodexRunning.Id, facts.Codex, now);
        }

        Status = BuildStatus(facts, now);
    }

    /// <summary>What a stopped card says instead of Finished, which would be a lie: while its account is out, and while it still needs a prompt nobody could type for it.</summary>
    public string? NoteFor(AgentSnapshot agent)
    {
        if (agent.LimitStopAt is null || known is not { } facts)
        {
            return null;
        }

        var now = clock();
        var provider = agent.Kind == AgentKind.Claude ? UsageProvider.Claude : UsageProvider.Codex;
        var running = provider == UsageProvider.Claude ? facts.ClaudeRunning : facts.CodexRunning.Id;
        var saved = provider == UsageProvider.Claude ? facts.Claude : facts.Codex;
        var (isOut, resets, isDuePrompt) = store.Read(data =>
        {
            var book = data.Accounts.For(provider);
            var usage = running is null ? null : book.Usage.GetValueOrDefault(running);
            var willPrompt = data.Settings.AutoSwitchAccounts && saved.Count >= 2 && LimitRecovery.Stopped([agent], agent.Kind, book, now).Count == 1;
            return (AccountRules.IsOut(usage, now), usage?.OutUntil ?? usage?.ResetsAt, willPrompt);
        });
        if (isOut)
        {
            return resets is { } at ? $"stopped on the usage limit, which resets {AccountRules.TimeText(at)}" : "stopped on the usage limit";
        }

        if (nudges[(int)provider].Waiting.Contains(agent.Key))
        {
            return "stopped on the usage limit: there is room now, and it needs a message";
        }

        return isDuePrompt ? "stopped on the usage limit: there is room now, and it gets a prompt in a moment" : null;
    }

    private void Poll()
    {
        if (Interlocked.Exchange(ref pollJob, 1) == 1)
        {
            return;
        }

        dispatch(() =>
        {
            try
            {
                Refresh();
            }
            catch (Exception exception) when (IsExpected(exception))
            {
                AppLog.Error(LOG_AREA, "could not read the accounts", exception);
            }
            finally
            {
                Volatile.Write(ref pollJob, 0);
            }
        });
    }

    private void Refresh()
    {
        var claudeAccounts = claude.List(clock());
        var codexAccounts = codex.List();
        known = new Known(
            [.. claudeAccounts.Select(account => new AccountChoice(account.Id, account.Email, account.NeedsLogin, account.Plan))],
            claudeAccounts.FirstOrDefault(account => account.IsCurrent)?.Id,
            [.. codexAccounts.Select(account => new AccountChoice(account.Id, account.Email, Plan: account.Plan))],
            codex.WhoIsRunning(),
            claude.CachedUsage());
    }

    private void StartFetch(Known facts, DateTimeOffset now)
    {
        if (Interlocked.Exchange(ref fetchJob, 1) == 1)
        {
            return;
        }

        isFetchWanted = false;
        if (wasToldToSlowDown)
        {
            wasToldToSlowDown = false;
            nextFetch = now + FETCH_BACKOFF;
            Volatile.Write(ref fetchJob, 0);
            return;
        }

        Interlocked.Exchange(ref lastFetchTicks, now.UtcTicks);
        nextFetch = now + FETCH_EVERY;
        dispatch(() =>
        {
            try
            {
                FetchAll(facts);
            }
            catch (Exception exception) when (IsExpected(exception) || exception is JsonException)
            {
                AppLog.Error(LOG_AREA, "could not fetch the accounts' usage", exception);
            }
            finally
            {
                Volatile.Write(ref fetchJob, 0);
            }
        });
    }

    /// <summary>
    /// Every saved account's figures, with its own token, the way each CLI's usage screen gets them. A fetch is a read; renewing a saved
    /// Claude login is the one write, and only the manager that may move logins does it (<see cref="ClaudeAccounts.UsageTokenFor"/>).
    /// </summary>
    private void FetchAll(Known facts)
    {
        var said = new List<string>();
        var isSlowedDown = false;
        foreach (var account in facts.Claude.Where(account => !account.NeedsLogin))
        {
            var token = claude.UsageTokenFor(account.Id, clock(), mayAct ? fetcher!.RenewClaude : null);
            var answer = token.AccessToken is null ? new FetchAnswer(null, token.Problem) : fetcher!.FetchClaude(token.AccessToken);
            var reading = answer.Body is null ? null : UsageLines.ClaudeUsage(JsonNode.Parse(answer.Body), clock());
            isSlowedDown |= Keep(UsageProvider.Claude, account, new UsageFeed(reading, null), answer, said);
        }

        foreach (var account in facts.Codex)
        {
            var token = codex.UsageTokenFor(account.Id, clock());
            var answer = token.AccessToken is null ? new FetchAnswer(null, token.Problem) : fetcher!.FetchCodex(token.AccessToken, token.AccountId);
            UsageFeed feed = default;
            if (answer.Body is not null)
            {
                using var document = JsonDocument.Parse(answer.Body);
                feed = UsageLines.CodexUsage(document.RootElement, clock());
            }

            isSlowedDown |= Keep(UsageProvider.Codex, account, feed, answer, said);
        }

        wasToldToSlowDown = isSlowedDown;

        AppLog.Info(LOG_AREA, "usage fetched: " + string.Join(" · ", said));
    }

    /// <summary>Stores what one account's fetch read, or keeps why it read nothing; true when the server asked to slow down.</summary>
    private bool Keep(UsageProvider provider, AccountChoice account, UsageFeed feed, FetchAnswer answer, List<string> said)
    {
        var key = (provider, account.Id);
        if (feed.Numbers is null && feed.Refusal is null)
        {
            var problem = answer.Problem ?? "its answer held no figures";
            fetchProblems[key] = problem;
            said.Add($"{account.Email} failed: {problem}");
            return answer.Problem?.Contains(HttpUsageFetcher.SLOW_DOWN, StringComparison.Ordinal) == true;
        }

        fetchProblems.TryRemove(key, out _);
        store.ChangeIf(data =>
        {
            var usage = data.Accounts.For(provider).UsageOf(account.Id);
            var changed = false;
            foreach (var reading in new[] { feed.Numbers, feed.Refusal }.OfType<UsageReading>())
            {
                changed |= AccountRules.Observe(usage, reading);
            }

            return changed;
        });
        var windows = feed.Numbers?.Windows ?? [];
        said.Add($"{account.Email} {string.Join(", ", windows.Select(window => $"{window.Name} {window.UsedPercent:0}%"))}{(feed.Refusal is null ? "" : " (limit reached)")}");
        return false;
    }

    private static bool IsExpected(Exception exception)
    {
        return exception is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or CryptographicException;
    }

    private bool IsBusy(UsageProvider provider)
    {
        return Volatile.Read(ref jobs[(int)provider]) == 1;
    }

    /// <summary>A transcript never names the account, so a line counts for whoever ran when it was written: not before the daemon holding the login started, and not within the settle after a move.</summary>
    private void Merge(UsageProvider provider, string? runningId, DateTimeOffset? daemonSince, TimeSpan settle, UsageFeed feed, UsageReading? named, IReadOnlyList<AccountChoice> saved, DateTimeOffset now)
    {
        if (IsBusy(provider))
        {
            return;
        }

        string? ranOut = null;
        store.ChangeIf(data =>
        {
            var book = data.Accounts.For(provider);
            var changed = FollowRunning(provider, book, runningId, saved, now);
            if (runningId is not null)
            {
                var usage = book.UsageOf(runningId);
                var wasOut = AccountRules.IsOut(usage, now);
                foreach (var reading in new[] { feed.Numbers, feed.Refusal }.OfType<UsageReading>().OrderBy(reading => reading.At))
                {
                    var isItsOwn = (daemonSince is null || reading.At >= daemonSince) && (book.RunningSince is not { } since || reading.At >= since + settle);
                    changed |= isItsOwn && AccountRules.Observe(usage, reading);
                }

                if (!wasOut && AccountRules.IsOut(usage, now))
                {
                    ranOut = $"{AccountRules.NameOf(provider)} {EmailOf(saved, runningId)} is out of usage, until {((usage.OutUntil ?? usage.ResetsAt) is { } until ? AccountRules.TimeText(until) : "an unknown time")}";
                }
            }

            if (named?.AccountUuid is { } uuid && saved.FirstOrDefault(account => account.Id.StartsWith(uuid, StringComparison.OrdinalIgnoreCase)) is { } namedAccount)
            {
                changed |= AccountRules.Observe(book.UsageOf(namedAccount.Id), named);
            }

            foreach (var usage in book.Usage.Values)
            {
                changed |= AccountRules.Expire(usage, now);
            }

            return changed;
        });
        if (ranOut is not null)
        {
            AppLog.Info(LOG_AREA, ranOut);
        }
    }

    /// <summary>
    /// A change this code did not make is the user's (the menu, or <c>/login</c>): they chose that account, so what was known against it
    /// is dropped, and the gap stops it being moved straight off again. The first sight of a login is no change, so on the first run every
    /// transcript line counts for it.
    /// </summary>
    private static bool FollowRunning(UsageProvider provider, ProviderBook book, string? runningId, IReadOnlyList<AccountChoice> saved, DateTimeOffset now)
    {
        if (runningId is null || book.RunningId == runningId)
        {
            return false;
        }

        if (book.RunningId is not null)
        {
            book.RunningSince = now;
            book.LastSwitchAt = now;
            book.Usage.Remove(runningId);
            AppLog.Info(LOG_AREA, $"{AccountRules.NameOf(provider)} is now on {EmailOf(saved, runningId)}: not this code's doing, so it counts as the user's choice");
        }

        book.RunningId = runningId;
        return true;
    }

    private static string EmailOf(IReadOnlyList<AccountChoice> saved, string id)
    {
        return saved.FirstOrDefault(account => account.Id == id)?.Email ?? "an account not saved here";
    }

    private void ClearFixedDaemon(Known facts)
    {
        var isBusy = IsBusy(UsageProvider.Codex);
        store.ChangeIf(data =>
        {
            var book = data.Accounts.Codex;
            var isFixed = !isBusy && book.RestartFailedFor is not null && book.RestartFailedFor != facts.CodexRunning.DaemonStart;
            if (isFixed)
            {
                book.RestartFailedFor = null;
            }

            return isFixed;
        });
    }

    private void Drive(UsageProvider provider, string? runningId, IReadOnlyList<AccountChoice> saved, DateTimeOffset now)
    {
        if (IsBusy(provider))
        {
            return;
        }

        var (decision, isOn) = store.Read(data =>
        {
            var book = data.Accounts.For(provider);
            var isAllowed = data.Settings.AutoSwitchAccounts && book.RestartFailedFor is null;
            return (AccountRules.Decide(runningId, saved, book, isAllowed, now), isAllowed);
        });
        switch (decision.Move)
        {
            case AccountMove.SwitchTo:
                StartSwitch(provider, runningId, decision.Target!, saved, now);
                return;
            case AccountMove.NoRoom:
                SayNoRoomOnce(provider, decision, saved);
                return;
        }

        var hasRoom = false;
        var isSettled = false;
        store.ChangeIf(data =>
        {
            var book = data.Accounts.For(provider);
            hasRoom = runningId is not null && !AccountRules.IsOut(book.Usage.GetValueOrDefault(runningId), now);
            isSettled = book.RunningSince is not { } since || now - since >= AccountRules.IN_FLIGHT_SETTLE;
            var isSaidClear = hasRoom && book.IsNoRoomSaid;
            book.IsNoRoomSaid &= !isSaidClear;
            return isSaidClear;
        });
        var isDue = now >= nextRecovery[(int)provider];
        if (hasRoom && isOn && saved.Count >= 2 && isSettled && isDue)
        {
            nextRecovery[(int)provider] = now + RECOVERY_PERIOD;
            StartJob(provider, () => Recover(provider));
        }
    }

    private void SayNoRoomOnce(UsageProvider provider, AccountDecision decision, IReadOnlyList<AccountChoice> saved)
    {
        var isNew = false;
        store.ChangeIf(data =>
        {
            var book = data.Accounts.For(provider);
            isNew = !book.IsNoRoomSaid;
            book.IsNoRoomSaid = true;
            return isNew;
        });
        if (!isNew)
        {
            return;
        }

        var when = decision.OpensAt is { } opens ? "it resets " + AccountRules.TimeText(opens) : "its reset time is unknown";
        Say(saved.Count <= 1
            ? $"{AccountRules.NameOf(provider)} is out of usage and has no other account: {when}"
            : $"{AccountRules.NameOf(provider)}: nothing has room, every account is out: {when}", WARN);
    }

    private void StartJob(UsageProvider provider, Action job)
    {
        if (Interlocked.Exchange(ref jobs[(int)provider], 1) == 1)
        {
            return;
        }

        dispatch(() =>
        {
            try
            {
                job();
            }
            catch (Exception exception) when (IsExpected(exception))
            {
                AppLog.Error(LOG_AREA, $"{AccountRules.NameOf(provider)}: a job failed", exception);
            }
            finally
            {
                Volatile.Write(ref jobs[(int)provider], 0);
            }
        });
    }

    private void StartSwitch(UsageProvider provider, string? fromId, AccountChoice target, IReadOnlyList<AccountChoice> saved, DateTimeOffset now)
    {
        store.Change(data => data.Accounts.For(provider).LastTryAt = now);
        var from = fromId is null ? "the account in use" : EmailOf(saved, fromId);
        if (provider == UsageProvider.Claude)
        {
            StartJob(provider, () => SwitchClaude(from, target));
        }
        else
        {
            StartJob(provider, () => SwitchCodex(from, target));
        }
    }

    private void SwitchClaude(string from, AccountChoice target)
    {
        var result = claude.Switch(target.Id, clock());
        if (!result.IsDone)
        {
            Say($"Claude: could not move to {target.Email}: {result.How}", WARN);
            return;
        }

        Moved(UsageProvider.Claude, target, []);
        Say($"Claude ran out on {from}: now on {target.Email}, and every agent moves to it", OK);
    }

    /// <summary>
    /// The user's own pick from the account menu makes the same move as a switch on a limit, daemon restart included: every Codex window
    /// talks to the one daemon, so without it new windows kept the old login.
    /// </summary>
    public AccountResult SwitchCodexByHand(string id)
    {
        var target = codex.List().FirstOrDefault(account => account.Id == id);
        if (target is null)
        {
            return new AccountResult(false, "that account is not saved here");
        }

        if (Interlocked.Exchange(ref jobs[(int)UsageProvider.Codex], 1) == 1)
        {
            return new AccountResult(false, "an OpenAI switch is already under way; try again in a moment");
        }

        try
        {
            var from = codex.List().FirstOrDefault(account => account.IsCurrent)?.Email ?? "the account in use";
            return SwitchCodex(from, new AccountChoice(target.Id, target.Email, Plan: target.Plan), isByHand: true);
        }
        finally
        {
            Volatile.Write(ref jobs[(int)UsageProvider.Codex], 0);
        }
    }

    /// <summary>The login first, then the daemon, because the daemon loads the login when it starts. Once only: a restart that fails is not retried.</summary>
    private AccountResult SwitchCodex(string from, AccountChoice target, bool isByHand = false)
    {
        var bringBack = LimitRecovery.ToBringBack(agents, clock());
        var result = codex.Switch(target.Id);
        if (!result.IsDone)
        {
            Say($"OpenAI: could not move to {target.Email}: {result.How}", WARN);
            return result;
        }

        if (codex.DaemonStillOn() is not null)
        {
            Say(isByHand ? $"OpenAI: moving to {target.Email}, restarting Codex's daemon" : $"OpenAI ran out on {from}: moving to {target.Email}, restarting Codex's daemon", OK);
            var restart = system.Run(codexCommand, ["app-server", "daemon", "restart"], null, RESTART_TIMEOUT, new Dictionary<string, string> { [CODEX_HOME] = codex.Home });
            AppLog.Info(LOG_AREA, $"codex app-server daemon restart: exit {restart.ExitCode} · {Json.OneLine(restart.Output, 200)}");
            if (!restart.IsDone)
            {
                var daemon = codex.WhoIsRunning().DaemonStart;
                store.Change(data => data.Accounts.Codex.RestartFailedFor = daemon ?? "unknown");
                var failed = $"the login moved to {target.Email}, but Codex's daemon would not restart ({Json.OneLine(restart.Output, 120)}), so running Codex stays on {from}";
                Say($"OpenAI: {failed}", WARN);
                return new AccountResult(false, failed);
            }
        }

        Moved(UsageProvider.Codex, target, bringBack);
        var done = $"OpenAI is now on {target.Email}: {(bringBack.Count == 0 ? "no Astra was running" : $"looking after {bringBack.Count} Astra{(bringBack.Count == 1 ? "" : "s")}")}";
        Say(done, OK);
        return new AccountResult(true, done);
    }

    private void Moved(UsageProvider provider, AccountChoice target, IReadOnlyList<AstraToBringBack> bringBack)
    {
        var now = clock();
        store.Change(data =>
        {
            var book = data.Accounts.For(provider);
            book.RunningId = target.Id;
            book.RunningSince = now;
            book.LastSwitchAt = now;
            book.IsNoRoomSaid = false;
            book.LastSwitchNote = $"{AccountRules.NameOf(provider)} moved to {target.Email} {AccountRules.TimeText(now)}";
            foreach (var astra in bringBack)
            {
                astra.AddedAt = now;
                book.BringBack.RemoveAll(other => other.Channel == astra.Channel);
                book.BringBack.Add(astra);
            }
        });
        Refresh();
    }

    private void Say(string text, string kind)
    {
        if (kind == WARN)
        {
            AppLog.Warn(LOG_AREA, text);
        }
        else
        {
            AppLog.Info(LOG_AREA, text);
        }

        Notice?.Invoke(text, kind);
    }

    private void Recover(UsageProvider provider)
    {
        var now = clock();
        var kind = provider == UsageProvider.Claude ? AgentKind.Claude : AgentKind.Codex;
        var current = agents;
        var processes = kind == AgentKind.Codex ? system.CodexProcesses() : [];
        if (kind == AgentKind.Codex)
        {
            BringBackAstras(current, processes, now);
        }

        NudgeStopped(provider, kind, current, processes, now);
    }

    /// <summary>A window that is there is left alone, because a turn the restart aborted starts again by itself; only one that has gone gets a new one, and only once.</summary>
    private void BringBackAstras(IReadOnlyList<AgentSnapshot> current, IReadOnlyList<(int Pid, string? CommandLine)> processes, DateTimeOffset now)
    {
        foreach (var astra in store.Read(data => data.Accounts.Codex.BringBack.ToList()))
        {
            var windows = LimitRecovery.AstraWindows(astra.Channel, astra.Thread, processes);
            if (windows.Count == 0 && astra.OpenedAt is null && now - astra.AddedAt >= WINDOW_SETTLE)
            {
                OpenAstra(astra, now);
                continue;
            }

            if (now - astra.AddedAt >= VERIFY_AFTER)
            {
                VerifyAstra(astra, windows, current);
                store.Change(data => data.Accounts.Codex.BringBack.RemoveAll(other => other.Channel == astra.Channel));
            }
        }
    }

    private void VerifyAstra(AstraToBringBack astra, IReadOnlyList<int> windows, IReadOnlyList<AgentSnapshot> current)
    {
        var card = current.Where(agent => LimitRecovery.ChannelOf(agent) == astra.Channel).OrderByDescending(agent => agent.IsAlive).ThenByDescending(agent => agent.LastEventAt).FirstOrDefault();
        // Back means working now, or a turn since the move that said something. A turn that only started is not: the turn the restart
        // starts again by itself can be aborted the same instant, and the Astra would then sit idle.
        if (card is { IsAlive: true } && windows.Count > 0 && (card.IsWorking || card.LastTextAt >= astra.AddedAt))
        {
            return;
        }

        if (windows.Count == 1)
        {
            var (isSent, how) = Type(windows[0], AgentKind.Codex, LimitRecovery.AstraPrompt(astra.Channel));
            if (!isSent)
            {
                Say($"Astra: {astra.Channel} did not start again after the account moved, and needs a message: {how}", WARN);
            }

            return;
        }

        Say($"Astra: {astra.Channel} did not come back after the account moved: {windows.Count} windows run it", WARN);
    }

    private void OpenAstra(AstraToBringBack astra, DateTimeOffset now)
    {
        store.Change(data =>
        {
            var record = data.Accounts.Codex.BringBack.FirstOrDefault(other => other.Channel == astra.Channel);
            if (record is not null)
            {
                record.OpenedAt = now;
            }
        });
        if (project is not { } folder)
        {
            Say($"Astra: {astra.Channel} needs a new window, but no orchestrator is attached to say where", WARN);
            return;
        }

        var script = Path.Combine(folder, ASTRA_SCRIPT);
        IReadOnlyList<string> arguments = LimitRecovery.IsThreadId(astra.Thread)
            ? [script, "--resume", astra.Channel, astra.Thread!]
            : [script, "--again", astra.Channel];
        var result = system.Run(PYTHON, arguments, folder, OPEN_TIMEOUT);
        AppLog.Info(LOG_AREA, $"astra.py {string.Join(' ', arguments.Skip(1))}: exit {result.ExitCode} · {Json.OneLine(result.Output, 200)}");
        Say(result.IsDone ? $"Astra: {astra.Channel} had lost its window, so it has a new one" : $"Astra: {astra.Channel} could not get a new window: {Json.OneLine(result.Output, 120)}", result.IsDone ? OK : WARN);
    }

    private void NudgeStopped(UsageProvider provider, AgentKind kind, IReadOnlyList<AgentSnapshot> current, IReadOnlyList<(int Pid, string? CommandLine)> processes, DateTimeOffset now)
    {
        var state = nudges[(int)provider];
        var stopped = store.Read(data => LimitRecovery.Stopped(current, kind, data.Accounts.For(provider), now));
        var waiting = new HashSet<string>(state.Waiting.Where(key => stopped.Any(agent => agent.Key == key)));
        foreach (var agent in stopped)
        {
            if (state.NextTry.TryGetValue(agent.Key, out var due) && now < due)
            {
                continue;
            }

            state.NextTry[agent.Key] = now + NUDGE_RETRY;
            var (isSent, how) = TryNudge(agent, processes);
            if (isSent)
            {
                waiting.Remove(agent.Key);
                store.Change(data => data.Accounts.For(provider).Nudged[agent.Key] = new NudgeRecord { StopAt = agent.LimitStopAt!.Value, At = now });
                AppLog.Info(LOG_AREA, $"{agent.Name}: prompted to carry on after the usage limit · {how}");
                continue;
            }

            waiting.Add(agent.Key);
            if (state.Said.Add(agent.Key + "@" + agent.LimitStopAt))
            {
                Say($"{agent.Name} stopped on the usage limit and needs a message: {how}", WARN);
            }
        }

        state.Waiting = waiting;
    }

    private (bool IsSent, string How) TryNudge(AgentSnapshot agent, IReadOnlyList<(int Pid, string? CommandLine)> processes)
    {
        if (agent.PendingQuestion || agent.WaitingFor is not null)
        {
            return (false, "a dialog is open in it");
        }

        if (LimitRecovery.ChannelOf(agent) is { } channel)
        {
            var windows = LimitRecovery.AstraWindows(channel, agent.SessionId, processes);
            return windows.Count == 1
                ? Type(windows[0], agent.Kind, LimitRecovery.AstraPrompt(channel))
                : (false, $"{windows.Count} windows run it, so there is no telling which to type into");
        }

        var plan = Delivery.Plan(agent, hasInboxOwner: false);
        return plan.Route == DeliveryRoute.Console ? Type(agent.Pid!.Value, agent.Kind, LimitRecovery.CARRY_ON) : (false, plan.Why);
    }

    private (bool IsSent, string How) Type(int pid, AgentKind kind, string text)
    {
        return system.WithConsole<(bool, string)>(pid, console => PromptTyping.TypeIfEmpty(kind, text, console, system.Wait), why => (false, why));
    }

    private AccountsStatus BuildStatus(Known facts, DateTimeOffset now)
    {
        var waitingText = NeedsMessageText(now);
        return store.Read(data =>
        {
            var isOn = data.Settings.AutoSwitchAccounts;
            var views = Views(UsageProvider.Claude, facts.Claude, facts.ClaudeRunning, data, now).Concat(Views(UsageProvider.Codex, facts.Codex, facts.CodexRunning.Id, data, now)).ToList();
            var bad = new[]
            {
                AccountRules.Alert(UsageProvider.Claude, facts.ClaudeRunning, facts.Claude, data.Accounts.Claude, isOn, now),
                AccountRules.Alert(UsageProvider.Codex, facts.CodexRunning.Id, facts.Codex, data.Accounts.Codex, isOn, now),
                waitingText,
            }.OfType<string>().ToList();
            var notes = new[] { data.Accounts.Claude, data.Accounts.Codex }
                .Where(book => book.LastSwitchAt is { } at && now - at < SWITCH_NOTE_SHOWS)
                .Select(book => book.LastSwitchNote)
                .OfType<string>()
                .ToList();
            var alert = string.Join(" · ", bad.Concat(notes));
            var usage = UsageBoard.Build(UsageProvider.Claude, facts.Claude, facts.ClaudeRunning, data.Accounts.Claude, now, ProblemsOf(UsageProvider.Claude))
                .Concat(UsageBoard.Build(UsageProvider.Codex, facts.Codex, facts.CodexRunning.Id, data.Accounts.Codex, now, ProblemsOf(UsageProvider.Codex)))
                .ToList();
            return new AccountsStatus(views, alert.Length == 0 ? null : alert, bad.Count > 0, usage);
        });
    }

    private Dictionary<string, string> ProblemsOf(UsageProvider provider)
    {
        return fetchProblems.Where(pair => pair.Key.Provider == provider).ToDictionary(pair => pair.Key.Id, pair => pair.Value);
    }

    private string? NeedsMessageText(DateTimeOffset now)
    {
        var names = agents
            .Where(agent => nudges[agent.Kind == AgentKind.Claude ? 0 : 1].Waiting.Contains(agent.Key) && LimitRecovery.IsStillStopped(agent, now))
            .Select(agent => agent.Name)
            .ToList();
        return names.Count == 0 ? null : "stopped on the limit, needs a message: " + string.Join(", ", names);
    }

    private static IEnumerable<AccountView> Views(UsageProvider provider, IReadOnlyList<AccountChoice> saved, string? runningId, StoreData data, DateTimeOffset now)
    {
        var book = data.Accounts.For(provider);
        return saved.Select(account =>
        {
            var usage = book.Usage.GetValueOrDefault(account.Id);
            return new AccountView(provider, account.Email, account.Id == runningId, usage?.UsedPercent, usage?.OutUntil ?? usage?.ResetsAt, AccountRules.IsOut(usage, now));
        });
    }
}
