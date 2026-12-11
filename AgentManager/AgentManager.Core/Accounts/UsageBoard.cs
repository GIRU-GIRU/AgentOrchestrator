using System.Globalization;
using AgentManager.Core.Model;

namespace AgentManager.Core.Accounts;

/// <summary>How a bar is coloured: plenty green, low amber, about to run out or out red, no figure grey.</summary>
public enum UsageLevel
{
    Unknown,
    Plenty,
    Low,
    Out,
}

/// <summary>The one word an account's pill says.</summary>
public enum UsageStatus
{
    Ready,
    Low,
    AtLimit,
    NoData,
    LoginExpired,
    FetchFailed,
}

/// <summary>One limit's row on the usage panel.</summary>
/// <param name="Label">What the user calls it: "5-hour", "Week", "Week (Opus)".</param>
/// <param name="UsedPercent">Null once the window has reset: nothing has been read since, so how much is used is not known.</param>
/// <param name="RanOutSinceRead">A refusal newer than the figures named this window, so it shows full, not the older figure.</param>
/// <param name="LongerWindowLeft">The effective percentage left when a longer account-wide limit constrains this row.</param>
public sealed record UsageMeter(string Label, double? UsedPercent, DateTimeOffset? ResetsAt, int? Minutes, bool IsReset, bool IsScoped, bool RanOutSinceRead = false, double? LongerWindowLeft = null)
{
    public double? LeftPercent => LongerWindowLeft ?? (UsedPercent is { } used ? Math.Clamp(AccountRules.FULL_PERCENT - used, 0, AccountRules.FULL_PERCENT) : null);

    public bool IsWeek => !IsScoped && Minutes == UsageLines.WEEK_MINUTES;

    public UsageLevel Level => UsageBoard.LevelOf(LeftPercent);
}

/// <summary>One saved account on the usage panel.</summary>
/// <param name="StatusUntil">When an account at its limit has room again.</param>
/// <param name="OutReason">What the refusal said, while the account is out.</param>
/// <param name="Note">The one dim line under it: what is not known and why, or how old its figures are.</param>
public sealed record UsageCard(
    UsageProvider Provider,
    string Email,
    string Plan,
    bool IsRunning,
    UsageStatus Status,
    DateTimeOffset? StatusUntil,
    string? OutReason,
    DateTimeOffset? ReadAt,
    bool HasCredits,
    IReadOnlyList<UsageMeter> Meters,
    string? Note,
    int ResetCredits = 0)
{
    public UsageMeter? Week => Meters.FirstOrDefault(meter => meter.IsWeek);
}

/// <summary>A provider's line at the top: the week left over every account with a weekly figure, and how many are in each state.</summary>
/// <param name="WeekLeftPercent">Their weekly % left summed over (that count × 100); null when none has one.</param>
/// <param name="Known">How many accounts the total is over.</param>
public sealed record UsageTotal(double? WeekLeftPercent, int Known, int Accounts, IReadOnlyDictionary<UsageStatus, int> Counts)
{
    public UsageLevel Level => UsageBoard.LevelOf(WeekLeftPercent);
}

/// <summary>What the usage panel (B) shows: every saved account's limits, from what the manager already reads and keeps. Pure, so every rule has a test.</summary>
public static class UsageBoard
{
    /// <summary>
    /// A reading with no windows has only its fullest figure. One that resets more than five hours after it was read cannot be
    /// the 5-hour window, and every plan has only that and the week, so it is the week.
    /// </summary>
    public const string SINGLE_FIGURE_NAME = "limit";

    /// <summary>Below this much left of any limit an account reads LOW and its bar turns amber.</summary>
    public const double LOW_LEFT_PERCENT = 20;

    /// <summary>Figures older than this get a line saying how old they are and how fresh ones come.</summary>
    public static readonly TimeSpan STALE_AFTER = TimeSpan.FromHours(1);

    private const string SCOPE_SEPARATOR = " · ";

    private const string SCOPE_SUFFIX = " only";

    private const string LIST_SEPARATOR = " · ";

    /// <summary>A refusal names the window it hit by that window's reset; times this close are the same reset.</summary>
    private static readonly TimeSpan RESET_MATCH = TimeSpan.FromMinutes(2);

    /// <summary>A day or more ahead the date is named, so a reset six days off never reads like yesterday's weekday.</summary>
    private const string DATE_FORMAT = "ddd d MMM HH:mm";

    /// <summary>Resets come to the second and wobble by one between answers, so a time is shown at its nearest minute.</summary>
    private const int HALF_MINUTE_SECONDS = 30;

    private static readonly UsageStatus[] COUNT_ORDER = [UsageStatus.Ready, UsageStatus.Low, UsageStatus.AtLimit, UsageStatus.LoginExpired, UsageStatus.FetchFailed, UsageStatus.NoData];

    /// <param name="problems">Why an account's last fetch failed, by id.</param>
    public static IReadOnlyList<UsageCard> Build(UsageProvider provider, IReadOnlyList<AccountChoice> saved, string? runningId, ProviderBook book, DateTimeOffset now, IReadOnlyDictionary<string, string>? problems = null)
    {
        return [.. saved.OrderByDescending(account => account.Id == runningId).Select(account => Card(provider, account, account.Id == runningId, book.Usage.GetValueOrDefault(account.Id), now, problems?.GetValueOrDefault(account.Id)))];
    }

    public static UsageTotal Total(IReadOnlyList<UsageCard> cards)
    {
        var weeks = cards.Select(card => card.Week?.LeftPercent).OfType<double>().ToList();
        double? left = weeks.Count > 0 ? weeks.Sum() / weeks.Count : null;
        var counts = cards.GroupBy(card => card.Status).ToDictionary(group => group.Key, group => group.Count());
        return new UsageTotal(left, weeks.Count, cards.Count, counts);
    }

    /// <summary>"1 ready · 1 at limit · 1 no data": only the states some account is in.</summary>
    public static string CountText(UsageTotal total)
    {
        return string.Join(LIST_SEPARATOR, COUNT_ORDER.Where(status => total.Counts.GetValueOrDefault(status) > 0).Select(status => $"{total.Counts[status]} {StatusWords(status)}"));
    }

    public static string StatusWords(UsageStatus status)
    {
        return status switch
        {
            UsageStatus.Ready => "ready",
            UsageStatus.Low => "low",
            UsageStatus.AtLimit => "at limit",
            UsageStatus.LoginExpired => "login expired",
            UsageStatus.FetchFailed => "couldn't fetch",
            _ => "fetching",
        };
    }

    public static UsageLevel LevelOf(double? leftPercent)
    {
        if (leftPercent is not { } left)
        {
            return UsageLevel.Unknown;
        }

        if (AccountRules.FULL_PERCENT - left >= AccountRules.ABOUT_TO_RUN_OUT_PERCENT)
        {
            return UsageLevel.Out;
        }

        return left < LOW_LEFT_PERCENT ? UsageLevel.Low : UsageLevel.Plenty;
    }

    /// <summary>"5-hour", "Week", "Week (Opus)": from the window's length, and its model from the name a reading gave it.</summary>
    public static string Label(UsageWindow window)
    {
        var parts = window.Name.Split(SCOPE_SEPARATOR, 2);
        var length = window.Minutes switch
        {
            UsageLines.WEEK_MINUTES => "Week",
            { } minutes => UsageLines.WindowName(minutes),
            null => Capitalised(parts[0]),
        };
        if (!window.IsScoped)
        {
            return length;
        }

        var model = parts.Length > 1 && parts[1].EndsWith(SCOPE_SUFFIX, StringComparison.Ordinal) ? parts[1][..^SCOPE_SUFFIX.Length] : "one model";
        return $"{length} ({model})";
    }

    private static UsageCard Card(UsageProvider provider, AccountChoice account, bool isRunning, AccountUsage? usage, DateTimeOffset now, string? problem)
    {
        var isOut = AccountRules.IsOut(usage, now);
        var meters = CappedByLongerWindows(RanOut(Meters(usage, now), isOut ? usage : null));
        var hasCredits = usage?.HasCredits == true;
        var (status, until) = StatusOf(account, usage, meters, isOut, hasCredits);
        if (status == UsageStatus.NoData && problem is not null)
        {
            status = UsageStatus.FetchFailed;
        }

        var reason = isOut && usage?.OutUntil is not null ? Reason(usage.RefusedFor) : null;
        var showsRoom = meters.Any(meter => !meter.IsScoped && meter.LeftPercent > 0);
        if (reason is not null && AccountRules.IsCreditsRefusal(usage!.RefusedFor) && showsRoom)
        {
            reason += ", so it is out whatever its limits show";
        }

        return new UsageCard(provider, account.Email, account.Plan, isRunning, status, until, reason, usage?.ReadAt, hasCredits, meters, Note(account, usage, meters, now, problem), usage?.ResetCredits ?? 0);
    }

    private static (UsageStatus Status, DateTimeOffset? Until) StatusOf(AccountChoice account, AccountUsage? usage, IReadOnlyList<UsageMeter> meters, bool isOut, bool hasCredits)
    {
        if (account.NeedsLogin)
        {
            return (UsageStatus.LoginExpired, null);
        }

        var full = meters.Where(meter => !meter.IsScoped && meter.UsedPercent >= AccountRules.FULL_PERCENT).ToList();
        if (isOut || (full.Count > 0 && !hasCredits))
        {
            var refusedUntil = isOut ? usage?.OutUntil ?? usage?.ResetsAt : null;
            return (UsageStatus.AtLimit, refusedUntil ?? full.Select(meter => meter.ResetsAt).Max());
        }

        if (meters.Count == 0)
        {
            return (UsageStatus.NoData, null);
        }

        var isLow = meters.Any(meter => meter.LeftPercent < LOW_LEFT_PERCENT);
        return (isLow ? UsageStatus.Low : UsageStatus.Ready, null);
    }

    /// <summary>A one-model week shows only while it is fuller than the whole week: the whole week caps every model, so until then it says nothing new.</summary>
    private static List<UsageMeter> Meters(AccountUsage? usage, DateTimeOffset now)
    {
        if (usage is null)
        {
            return [];
        }

        if (usage.Windows.Count > 0)
        {
            var meters = usage.Windows.OrderBy(window => window.Minutes ?? int.MaxValue).ThenBy(window => window.IsScoped).Select(window => Meter(window, now)).ToList();
            var week = meters.FirstOrDefault(meter => meter.IsWeek)?.UsedPercent;
            return [.. meters.Where(meter => !meter.IsScoped || (meter.UsedPercent is { } used && (week is not { } all || used > all)))];
        }

        if (usage.UsedPercent is not { } used)
        {
            return [];
        }

        var isWeek = usage.ResetsAt - usage.ReadAt > TimeSpan.FromMinutes(UsageLines.FIVE_HOURS_MINUTES);
        return [new UsageMeter(isWeek ? "Week" : Capitalised(SINGLE_FIGURE_NAME), used, usage.ResetsAt, isWeek ? UsageLines.WEEK_MINUTES : null, false, false)];
    }

    /// <summary>
    /// A refusal newer than the figures means the window it hit filled after they were read: that window (the one resetting when the
    /// refusal ends, else the week) shows full, so the pill and the bar never disagree. Figures newer than the refusal stand.
    /// </summary>
    private static List<UsageMeter> RanOut(List<UsageMeter> meters, AccountUsage? outUsage)
    {
        if (outUsage?.OutUntil is not { } until)
        {
            return meters;
        }

        var isRefusalNewer = outUsage.RefusedAt is { } refused && (outUsage.ReadAt is not { } read || refused > read);
        if (!isRefusalNewer)
        {
            return meters;
        }

        var hit = meters.FindIndex(meter => !meter.IsScoped && !meter.IsReset && meter.ResetsAt is { } resets && (resets - until).Duration() <= RESET_MATCH);
        if (hit < 0)
        {
            hit = meters.FindIndex(meter => meter.IsWeek && !meter.IsReset);
        }

        if (hit >= 0)
        {
            meters[hit] = meters[hit] with { UsedPercent = AccountRules.FULL_PERCENT, RanOutSinceRead = true };
        }

        return meters;
    }

    /// <summary>The five-hour display is limited by the account's week. An exhausted longer window also caps a shorter window awaiting a fresh reading.</summary>
    private static List<UsageMeter> CappedByLongerWindows(List<UsageMeter> meters)
    {
        var longestFull = meters.Where(meter => !meter.IsScoped && meter.UsedPercent >= AccountRules.FULL_PERCENT).Select(meter => meter.Minutes ?? 0).DefaultIfEmpty(0).Max();
        var weekLeft = meters.FirstOrDefault(meter => meter.IsWeek)?.LeftPercent;
        for (var i = 0; i < meters.Count; i++)
        {
            var meter = meters[i];
            if (meter.Minutes < longestFull)
            {
                meters[i] = meter with { LongerWindowLeft = 0 };
            }
            else if (meter.Minutes == UsageLines.FIVE_HOURS_MINUTES && weekLeft < meter.LeftPercent)
            {
                meters[i] = meter with { LongerWindowLeft = weekLeft };
            }
        }

        return meters;
    }

    private static UsageMeter Meter(UsageWindow window, DateTimeOffset now)
    {
        var isReset = window.ResetsAt is { } resets && resets <= now;
        return new UsageMeter(Label(window), isReset ? null : window.UsedPercent, window.ResetsAt, window.Minutes, isReset, window.IsScoped);
    }

    private static string? Note(AccountChoice account, AccountUsage? usage, IReadOnlyList<UsageMeter> meters, DateTimeOffset now, string? problem)
    {
        if (account.NeedsLogin)
        {
            return "its login has expired: add it again from the account menu";
        }

        var age = usage?.ReadAt is { } read && now - read > STALE_AFTER ? $"; these figures are from {Span(now - read)} ago" : "";
        if (problem is not null)
        {
            return meters.Count == 0 ? $"couldn't fetch: {problem}" : $"couldn't fetch: {problem}{age}";
        }

        if (meters.Count == 0)
        {
            return "fetching its figures…";
        }

        if (meters.All(meter => meter.IsReset))
        {
            return "every limit has reset since these were read, so it has room";
        }

        if (meters.Any(meter => meter.RanOutSinceRead))
        {
            return $"refused since its figures were read{(age.Length > 0 ? $" {Span(now - usage!.ReadAt!.Value)} ago" : "")}, so it shows as used up";
        }

        return age.Length > 0 ? $"figures from {Span(now - usage!.ReadAt!.Value)} ago" : null;
    }

    /// <summary>A refusal's own words, made readable: Codex gives a code, Claude a sentence.</summary>
    public static string? Reason(string? refusedFor)
    {
        if (string.IsNullOrWhiteSpace(refusedFor))
        {
            return null;
        }

        if (refusedFor == AccountRules.CODEX_CREDITS_DEPLETED)
        {
            return "the workspace's credits are used up";
        }

        return refusedFor.Contains(' ') ? refusedFor : refusedFor.Replace('_', ' ');
    }

    /// <summary>"in 2h 10m" under a day ahead, else the local date and time.</summary>
    public static string When(DateTimeOffset at, DateTimeOffset now)
    {
        var minute = at.AddSeconds(HALF_MINUTE_SECONDS);
        minute = minute.AddTicks(-(minute.Ticks % TimeSpan.TicksPerMinute));
        return at - now < TimeSpan.FromDays(1) ? $"in {Span(at - now)}" : minute.ToLocalTime().ToString(DATE_FORMAT, CultureInfo.InvariantCulture);
    }

    /// <summary>"3d 4h", "2h 10m", "12m": the two largest units, for a reset ahead or an age behind.</summary>
    public static string Span(TimeSpan span)
    {
        if (span < TimeSpan.FromMinutes(1))
        {
            return "under a minute";
        }

        if (span >= TimeSpan.FromDays(1))
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalDays}d {span.Hours}h");
        }

        return span >= TimeSpan.FromHours(1)
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours}h {span.Minutes}m")
            : string.Create(CultureInfo.InvariantCulture, $"{span.Minutes}m");
    }

    public static string Percent(double percent)
    {
        return Math.Round(percent).ToString("0", CultureInfo.InvariantCulture) + "%";
    }

    private static string Capitalised(string text)
    {
        return text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
    }
}
