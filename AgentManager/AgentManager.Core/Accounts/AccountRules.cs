using System.Globalization;
using AgentManager.Core.Model;

namespace AgentManager.Core.Accounts;

public enum UsageProvider
{
    Claude,
    Codex,
}

/// <summary>What is known about one saved account's limit. The manager's own record, kept in its state file: no secret.</summary>
public sealed class AccountUsage
{
    public double? UsedPercent { get; set; }

    public DateTimeOffset? ResetsAt { get; set; }

    public DateTimeOffset? ReadAt { get; set; }

    public bool HasCredits { get; set; }

    /// <summary>Refused for the limit, and so not to be used again, until this time.</summary>
    public DateTimeOffset? OutUntil { get; set; }

    public DateTimeOffset? RefusedAt { get; set; }

    /// <summary>What the last refusal said, in the CLI's words.</summary>
    public string? RefusedFor { get; set; }

    /// <summary>When the server last said requests are allowed (a fetched Codex answer); a refusal from before then no longer holds.</summary>
    public DateTimeOffset? AllowedAt { get; set; }

    /// <summary>Limit resets the account can spend now, from the last figures that said.</summary>
    public int? ResetCredits { get; set; }

    /// <summary>Each window of the last figures, for the usage panel; the rules above go by the fullest account-wide one.</summary>
    public List<UsageWindow> Windows { get; set; } = [];
}

/// <summary>An Astra whose window must still be there once a switch has settled, or gets a new one.</summary>
public sealed class AstraToBringBack
{
    public string Channel { get; set; } = "";

    public string? Thread { get; set; }

    public DateTimeOffset AddedAt { get; set; }

    public DateTimeOffset? OpenedAt { get; set; }
}

public sealed class NudgeRecord
{
    public DateTimeOffset StopAt { get; set; }

    public DateTimeOffset At { get; set; }
}

public sealed class ProviderBook
{
    public Dictionary<string, AccountUsage> Usage { get; set; } = [];

    public string? RunningId { get; set; }

    /// <summary>When the running account last changed. Null until a change has been seen, so every transcript line counts on the first run.</summary>
    public DateTimeOffset? RunningSince { get; set; }

    public DateTimeOffset? LastSwitchAt { get; set; }

    public DateTimeOffset? LastTryAt { get; set; }

    public bool IsNoRoomSaid { get; set; }

    public string? LastSwitchNote { get; set; }

    /// <summary>The run of the daemon that would not restart, so the manager does not try again until something else has restarted it.</summary>
    public string? RestartFailedFor { get; set; }

    public List<AstraToBringBack> BringBack { get; set; } = [];

    public Dictionary<string, NudgeRecord> Nudged { get; set; } = [];

    public AccountUsage UsageOf(string id)
    {
        if (!Usage.TryGetValue(id, out var usage))
        {
            usage = new AccountUsage();
            Usage[id] = usage;
        }

        return usage;
    }
}

public sealed class AccountBook
{
    public ProviderBook Claude { get; set; } = new();

    public ProviderBook Codex { get; set; } = new();

    public ProviderBook For(UsageProvider provider)
    {
        return provider == UsageProvider.Claude ? Claude : Codex;
    }
}

public sealed record AccountChoice(string Id, string Email, bool NeedsLogin = false, string Plan = "");

public enum AccountMove
{
    Stay,
    SwitchTo,
    NoRoom,
}

public sealed record AccountDecision(AccountMove Move, AccountChoice? Target = null, DateTimeOffset? OpensAt = null);

public sealed record AccountView(UsageProvider Provider, string Email, bool IsRunning, double? UsedPercent, DateTimeOffset? ResetsAt, bool IsOut);

/// <param name="Usage">Every saved account's usage panel row, Claude's first.</param>
public sealed record AccountsStatus(IReadOnlyList<AccountView> Accounts, string? Alert, bool IsBad, IReadOnlyList<UsageCard>? Usage = null)
{
    public static readonly AccountsStatus Empty = new([], null, false);
}

/// <summary>When an account counts as out of usage, and when the manager moves off it. Pure, so every rule has a test.</summary>
public static class AccountRules
{
    public const double ABOUT_TO_RUN_OUT_PERCENT = 95;

    /// <summary>Codex's code for a workspace out of paid credits: that refusal does not depend on the limits' percentages.</summary>
    public const string CODEX_CREDITS_DEPLETED = "workspace_owner_credits_depleted";

    /// <summary>The same refusal in the words Codex ends a turn with.</summary>
    private const string OUT_OF_CREDITS_WORDS = "out of credits";

    public const double FULL_PERCENT = 100;

    /// <summary>Where an account nobody has a figure for sorts: behind one known to be nearly empty, ahead of one known to be nearly full.</summary>
    private const double UNKNOWN_USED_PERCENT = 50;

    private const string TIME_FORMAT = "ddd HH:mm";

    /// <summary>A refusal that names no reset ("your org is out of usage") holds this long, then the account gets another try.</summary>
    public static readonly TimeSpan UNKNOWN_RESET_HOLD = TimeSpan.FromHours(1);

    /// <summary>However wrong a reading is, the login moves at most this often.</summary>
    public static readonly TimeSpan MIN_SWITCH_GAP = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan FAILED_SWITCH_RETRY = TimeSpan.FromMinutes(2);

    /// <summary>The figures of the turn before a refusal arrive around it, so only figures this much newer say the refusal no longer holds.</summary>
    public static readonly TimeSpan REFUSAL_SETTLE = TimeSpan.FromMinutes(2);

    /// <summary>A request already out when the login moved can still be refused on the old account, written after the switch.</summary>
    public static readonly TimeSpan IN_FLIGHT_SETTLE = TimeSpan.FromSeconds(30);

    public static string NameOf(UsageProvider provider)
    {
        return provider == UsageProvider.Claude ? "Claude" : "OpenAI";
    }

    /// <summary>Takes one reading; true when it changed anything. A reading older than what is known is ignored, so one repeated every tick costs nothing.</summary>
    public static bool Observe(AccountUsage usage, UsageReading reading)
    {
        return reading.IsRefused ? ObserveRefusal(usage, reading) : ObserveNumbers(usage, reading);
    }

    /// <summary>A refusal for paid credits, not for a usage window, so figures with room say nothing about it.</summary>
    public static bool IsCreditsRefusal(string? refusedFor)
    {
        return refusedFor is not null && (refusedFor == CODEX_CREDITS_DEPLETED || refusedFor.Contains(OUT_OF_CREDITS_WORDS, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ObserveRefusal(AccountUsage usage, UsageReading reading)
    {
        if (usage.RefusedAt is { } seen && reading.At <= seen)
        {
            return false;
        }

        usage.RefusedAt = reading.At;
        usage.RefusedFor = reading.RefusedFor ?? usage.RefusedFor;
        var isAllowedSince = usage.AllowedAt is { } allowed && allowed > reading.At;
        var hasRoomSince = usage.ReadAt is { } read && read - reading.At > REFUSAL_SETTLE && (usage.HasCredits || usage.UsedPercent < FULL_PERCENT) && !IsCreditsRefusal(reading.RefusedFor);
        if (isAllowedSince || hasRoomSince)
        {
            return true;
        }

        usage.ResetsAt = reading.ResetsAt ?? usage.ResetsAt;
        usage.UsedPercent = reading.UsedPercent ?? usage.UsedPercent;
        var isResetAhead = usage.ResetsAt is { } resets && resets > reading.At;
        usage.OutUntil = isResetAhead ? usage.ResetsAt : reading.At + UNKNOWN_RESET_HOLD;
        return true;
    }

    private static bool ObserveNumbers(AccountUsage usage, UsageReading reading)
    {
        var isFirstWindows = usage.ReadAt == reading.At && usage.Windows.Count == 0 && reading.Windows is { Count: > 0 };
        if (isFirstWindows)
        {
            usage.Windows = [.. reading.Windows!];
            return true;
        }

        if (usage.ReadAt is { } read && reading.At <= read)
        {
            return false;
        }

        usage.ReadAt = reading.At;
        usage.UsedPercent = reading.UsedPercent;
        usage.ResetsAt = reading.ResetsAt;
        usage.HasCredits = reading.HasCredits;
        usage.Windows = [.. reading.Windows ?? []];
        usage.ResetCredits = reading.ResetCredits;
        if (reading.SaysAllowed)
        {
            usage.AllowedAt = reading.At;
        }

        var saysThereIsRoom = reading.HasCredits || reading.UsedPercent < FULL_PERCENT;
        var isLongAfterRefusal = usage.RefusedAt is { } refused && reading.At - refused > REFUSAL_SETTLE;
        var isAfterRefusal = usage.RefusedAt is not { } refusedAt || reading.At > refusedAt;
        var roomEndsIt = saysThereIsRoom && isLongAfterRefusal && !IsCreditsRefusal(usage.RefusedFor);
        if (roomEndsIt || (reading.SaysAllowed && isAfterRefusal))
        {
            usage.OutUntil = null;
        }

        return true;
    }

    /// <summary>A reset time that has passed clears what was known, so a switch back happens exactly then and never sooner.</summary>
    public static bool Expire(AccountUsage usage, DateTimeOffset now)
    {
        var changed = false;
        var isWindowOver = usage.ResetsAt is { } resets ? resets <= now : usage.ReadAt is { } read && now - read >= UNKNOWN_RESET_HOLD;
        if (isWindowOver && (usage.UsedPercent is not null || usage.ResetsAt is not null))
        {
            usage.UsedPercent = null;
            usage.ResetsAt = null;
            usage.HasCredits = false;
            changed = true;
        }

        if (usage.OutUntil is { } until && until <= now)
        {
            usage.OutUntil = null;
            changed = true;
        }

        return changed;
    }

    public static bool IsOut(AccountUsage? usage, DateTimeOffset now)
    {
        if (usage is null)
        {
            return false;
        }

        var isRefused = usage.OutUntil is { } until && until > now && !IsRefusalOvertaken(usage);
        return isRefused || (usage.UsedPercent >= FULL_PERCENT && !usage.HasCredits);
    }

    /// <summary>
    /// Figures read after a refusal end it, whatever order they were taken in: the server saying requests are allowed always does, and
    /// room in the windows does unless the refusal was for paid credits, which no window measures.
    /// </summary>
    private static bool IsRefusalOvertaken(AccountUsage usage)
    {
        if (usage.RefusedAt is not { } refused)
        {
            return false;
        }

        if (usage.AllowedAt is { } allowed && allowed > refused)
        {
            return true;
        }

        var hasRoom = usage.HasCredits || usage.UsedPercent < FULL_PERCENT;
        return usage.ReadAt is { } read && read - refused > REFUSAL_SETTLE && hasRoom && !IsCreditsRefusal(usage.RefusedFor);
    }

    public static bool IsNearlyOut(AccountUsage? usage)
    {
        return usage is not null && usage.UsedPercent >= ABOUT_TO_RUN_OUT_PERCENT && !usage.HasCredits;
    }

    /// <summary>
    /// Moves only off an account that is out or nearly out, and only onto one with room, so a switch back happens by this same rule: the
    /// account it left has passed its reset, and the one in use has run out. Nothing moves within <see cref="MIN_SWITCH_GAP"/> of the last
    /// move, which is what stops two accounts trading places on bad readings.
    /// </summary>
    public static AccountDecision Decide(string? runningId, IReadOnlyList<AccountChoice> saved, ProviderBook book, bool isOn, DateTimeOffset now)
    {
        if (runningId is null)
        {
            return new AccountDecision(AccountMove.Stay);
        }

        var running = book.Usage.GetValueOrDefault(runningId);
        var isOut = IsOut(running, now);
        if (!isOut && !IsNearlyOut(running))
        {
            return new AccountDecision(AccountMove.Stay);
        }

        var target = saved
            .Where(account => account.Id != runningId && !account.NeedsLogin)
            .Where(account => !IsOut(book.Usage.GetValueOrDefault(account.Id), now) && !IsNearlyOut(book.Usage.GetValueOrDefault(account.Id)))
            .OrderBy(account => book.Usage.GetValueOrDefault(account.Id)?.UsedPercent ?? UNKNOWN_USED_PERCENT)
            .ThenBy(account => account.Id, StringComparer.Ordinal)
            .FirstOrDefault();
        if (target is null)
        {
            return isOut ? new AccountDecision(AccountMove.NoRoom, null, OpensAt(saved, book, now)) : new AccountDecision(AccountMove.Stay);
        }

        var isTooSoon = (book.LastSwitchAt is { } switched && now - switched < MIN_SWITCH_GAP) || (book.LastTryAt is { } tried && now - tried < FAILED_SWITCH_RETRY);
        return isOn && !isTooSoon ? new AccountDecision(AccountMove.SwitchTo, target) : new AccountDecision(AccountMove.Stay);
    }

    /// <summary>The soonest any saved account has room again; null when one has no known reset.</summary>
    public static DateTimeOffset? OpensAt(IReadOnlyList<AccountChoice> saved, ProviderBook book, DateTimeOffset now)
    {
        var times = saved.Select(account => book.Usage.GetValueOrDefault(account.Id)).Select(usage => usage?.OutUntil ?? usage?.ResetsAt).Where(at => at > now).ToList();
        return times.Count == 0 ? null : times.Min();
    }

    public static string TimeText(DateTimeOffset at)
    {
        return at.ToLocalTime().ToString(TIME_FORMAT, CultureInfo.InvariantCulture);
    }

    /// <summary>The right-hand side of an account's menu row.</summary>
    public static string Hint(AccountUsage? usage, string plan, DateTimeOffset now)
    {
        var parts = new List<string>();
        if (plan.Length > 0)
        {
            parts.Add(plan);
        }

        if (IsOut(usage, now))
        {
            parts.Add("out");
        }
        else if (usage?.UsedPercent is { } used)
        {
            parts.Add(used.ToString("0", CultureInfo.InvariantCulture) + "%");
        }

        var resets = usage?.OutUntil ?? usage?.ResetsAt;
        if (resets is { } at && at > now)
        {
            parts.Add("resets " + TimeText(at));
        }

        return string.Join(" · ", parts);
    }

    /// <summary>What the top bar says about one provider, or null with nothing to say.</summary>
    public static string? Alert(UsageProvider provider, string? runningId, IReadOnlyList<AccountChoice> saved, ProviderBook book, bool isOn, DateTimeOffset now)
    {
        var name = NameOf(provider);
        if (book.RestartFailedFor is not null)
        {
            return $"{name}: its daemon would not restart, so running Codex is on the old login";
        }

        var running = runningId is null ? null : book.Usage.GetValueOrDefault(runningId);
        if (!IsOut(running, now))
        {
            return null;
        }

        var hasRoomElsewhere = saved.Any(account => account.Id != runningId && !account.NeedsLogin && !IsOut(book.Usage.GetValueOrDefault(account.Id), now));
        if (hasRoomElsewhere)
        {
            return isOn ? null : $"{name} is out of usage · another account has room, but switching automatically is off";
        }

        var opens = OpensAt(saved, book, now);
        var when = opens is { } at ? "resets " + TimeText(at) : "reset time unknown";
        return $"{name}: nothing has room · {when}";
    }
}
