using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentManager.Core.Model;
using AgentManager.Core.Transcripts;

namespace AgentManager.Core.Accounts;

/// <summary>Reads what each CLI writes down about its usage limit. The formats are not ours: anything missing reads as nothing known.</summary>
public static class UsageLines
{
    /// <summary>Other limit ids ("premium") belong to one model, so their figures say nothing about the account as a whole.</summary>
    private const string CODEX_MAIN_LIMIT = "codex";

    private const string CODEX_LIMIT_ERROR = "usage_limit_exceeded";

    private const string CLAUDE_LIMIT_ERROR = "usage_limit_reached";

    private const string CLAUDE_BILLING_ERROR = "billing_error";

    public const int FIVE_HOURS_MINUTES = 5 * MINUTES_PER_HOUR;

    public const int WEEK_MINUTES = 7 * MINUTES_PER_DAY;

    private const int MINUTES_PER_HOUR = 60;

    private const long SECONDS_PER_MINUTE = 60;

    /// <summary>What a Codex refusal says when the server names no reason.</summary>
    private const string CODEX_LIMIT_REACHED = "limit_reached";

    private const int MINUTES_PER_DAY = 24 * MINUTES_PER_HOUR;

    /// <summary>Claude's meter kinds, from the CLI's own schema ("Classify a row on this, never on a label").</summary>
    private const string CLAUDE_SESSION_KIND = "session";

    private const string CLAUDE_WEEKLY_GROUP = "weekly";

    /// <summary>The per-window fields read when there is no <c>limits</c> list: the field, its name here, its length, and the model it counts alone.</summary>
    private static readonly (string Field, int Minutes, string? Model)[] CLAUDE_FIELD_WINDOWS =
    [
        ("five_hour", FIVE_HOURS_MINUTES, null),
        ("seven_day", WEEK_MINUTES, null),
        ("seven_day_opus", WEEK_MINUTES, "Opus"),
        ("seven_day_sonnet", WEEK_MINUTES, "Sonnet"),
    ];

    /// <summary>
    /// From the CLI's own list of usage-limit messages. <c>error: "rate_limit"</c> alone does not mean this: the CLI also gives it to
    /// "Opus is experiencing high load" and to "No response requested."
    /// </summary>
    private static readonly string[] CLAUDE_LIMIT_OPENINGS =
    [
        "You've hit your",
        "You've reached your",
        "You're out of usage credits",
        "You're out of extra usage",
        "Your org is out of usage",
    ];

    /// <summary>A <c>token_count</c> event's <c>rate_limits</c>. A window of zero minutes reads 0% with no window behind it, so it would wrongly clear a full account.</summary>
    public static UsageReading? CodexRateLimits(JsonElement payload, DateTimeOffset at)
    {
        var limits = payload.Obj("rate_limits");
        if (limits.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var reachedType = limits.Str("rate_limit_reached_type");
        var isRefused = !string.IsNullOrEmpty(reachedType);
        var credits = limits.Obj("credits");
        var hasCredits = credits.Flag("has_credits") || credits.Flag("unlimited");
        var isMainLimit = limits.Str("limit_id") is null or CODEX_MAIN_LIMIT;
        var (used, resets) = isMainLimit ? WorstWindow(limits) : (null, null);
        var windows = isMainLimit ? CodexWindows(limits) : null;
        return !isRefused && used is null ? null : new UsageReading(at, used, resets, isRefused, hasCredits, Windows: windows, RefusedFor: isRefused ? reachedType : null);
    }

    private static List<UsageWindow> CodexWindows(JsonElement limits)
    {
        var windows = new List<UsageWindow>();
        foreach (var window in new[] { limits.Obj("primary"), limits.Obj("secondary") })
        {
            var minutes = window.Num("window_minutes");
            if (minutes <= 0)
            {
                continue;
            }

            var seconds = window.Num("resets_at");
            windows.Add(new UsageWindow(WindowName((int)minutes), window.Real("used_percent"), seconds > 0 ? Json.FromUnixSeconds(seconds) : null, (int)minutes));
        }

        return [.. windows.OrderBy(window => window.Minutes)];
    }

    /// <summary>What the user calls a window of this length: "5-hour" and "week" for the two every plan has.</summary>
    public static string WindowName(int minutes)
    {
        return minutes switch
        {
            FIVE_HOURS_MINUTES => "5-hour",
            WEEK_MINUTES => "week",
            _ when minutes % MINUTES_PER_DAY == 0 => $"{minutes / MINUTES_PER_DAY}-day",
            _ when minutes % MINUTES_PER_HOUR == 0 => $"{minutes / MINUTES_PER_HOUR}-hour",
            _ => $"{minutes}-minute",
        };
    }

    private static (double? Used, DateTimeOffset? Resets) WorstWindow(JsonElement limits)
    {
        double? used = null;
        DateTimeOffset? resets = null;
        foreach (var window in new[] { limits.Obj("primary"), limits.Obj("secondary") })
        {
            if (window.Num("window_minutes") <= 0)
            {
                continue;
            }

            var percent = window.Real("used_percent");
            var seconds = window.Num("resets_at");
            var windowResets = seconds > 0 ? Json.FromUnixSeconds(seconds) : (DateTimeOffset?)null;
            var isWorse = used is null || percent > used || (percent == used && windowResets > resets);
            if (isWorse)
            {
                used = percent;
                resets = windowResets;
            }
        }

        return (used, resets);
    }

    /// <summary>A turn that failed on the limit ends with <c>task_complete</c> carrying this error, and the window then sits at its prompt.</summary>
    public static bool IsCodexTurnRefused(JsonElement payload)
    {
        var info = payload.Obj("error").Obj("codex_error_info");
        return info.ValueKind switch
        {
            JsonValueKind.String => info.GetString() == CODEX_LIMIT_ERROR,
            JsonValueKind.Object => info.TryGetProperty(CODEX_LIMIT_ERROR, out _),
            _ => false,
        };
    }

    /// <summary>
    /// The synthetic assistant line Claude Code writes when a request is refused: <c>isApiErrorMessage</c>, <c>apiError</c> and
    /// <c>apiErrorParams.rate_limit_info.resetsAt</c> (Unix seconds, read in the CLI's code; no real limit line was on this machine to check it against).
    /// </summary>
    public static UsageReading? ClaudeRefusal(JsonElement root, DateTimeOffset at)
    {
        if (!root.Flag("isApiErrorMessage"))
        {
            return null;
        }

        var text = root.Obj("message").Items("content").Select(block => block.Str("text")).FirstOrDefault(t => t is not null) ?? "";
        var isLimit = root.Str("apiError") == CLAUDE_LIMIT_ERROR
            || root.Str("error") == CLAUDE_BILLING_ERROR
            || CLAUDE_LIMIT_OPENINGS.Any(opening => text.StartsWith(opening, StringComparison.Ordinal));
        if (!isLimit)
        {
            return null;
        }

        var seconds = root.Obj("apiErrorParams").Obj("rate_limit_info").Num("resetsAt");
        var said = text.Split('\n', 2)[0].Trim();
        return new UsageReading(at, null, seconds > 0 ? Json.FromUnixSeconds(seconds) : null, IsRefused: true, RefusedFor: said.Length > 0 ? said : root.Str("error"));
    }

    /// <summary>
    /// <c>cachedUsageUtilization</c> in <c>.claude.json</c>: what Claude Code last fetched for <c>/usage</c>, so it can be a day old, but use
    /// only grows inside a window, so an old figure never overstates. A limit with a scope belongs to one model, as for Codex above.
    /// </summary>
    public static UsageReading? ClaudeCache(JsonNode? cache)
    {
        var fetchedAt = Whole(cache?["fetchedAtMs"]);
        var utilization = cache?["utilization"];
        if (fetchedAt is null || utilization is null)
        {
            return null;
        }

        return ClaudeReading(utilization, Json.FromUnixMilliseconds(fetchedAt.Value), Text(cache?["accountUuid"]));
    }

    /// <summary>What <c>GET /api/oauth/usage</c> answers, the call Claude Code's <c>/usage</c> makes: the same shape as the cache's <c>utilization</c>.</summary>
    public static UsageReading? ClaudeUsage(JsonNode? response, DateTimeOffset at)
    {
        return response is null ? null : ClaudeReading(response, at, null);
    }

    private static UsageReading? ClaudeReading(JsonNode utilization, DateTimeOffset at, string? accountUuid)
    {
        var windows = ClaudeWindows(utilization);
        var worst = windows.Where(window => !window.IsScoped).OrderByDescending(window => window.UsedPercent).FirstOrDefault();
        if (worst is null)
        {
            return null;
        }

        var extra = utilization["extra_usage"];
        var hasCredits = Flag(extra?["is_enabled"]) == true && Flag(extra?["spend_limit_reached"]) != true;
        return new UsageReading(at, worst.UsedPercent, worst.ResetsAt, false, hasCredits, accountUuid, windows);
    }

    /// <summary>
    /// What <c>GET /wham/usage</c> answers, the call Codex's <c>/status</c> makes: the figures, and a refusal beside them while the server
    /// says the limit is reached, in its own words (<c>rate_limit_reached_type</c>).
    /// </summary>
    public static UsageFeed CodexUsage(JsonElement response, DateTimeOffset at)
    {
        var limit = response.Obj("rate_limit");
        var windows = new List<UsageWindow>();
        foreach (var window in new[] { limit.Obj("primary_window"), limit.Obj("secondary_window") })
        {
            var minutes = window.Num("limit_window_seconds") / SECONDS_PER_MINUTE;
            if (minutes <= 0)
            {
                continue;
            }

            var seconds = window.Num("reset_at");
            windows.Add(new UsageWindow(WindowName((int)minutes), window.Real("used_percent"), seconds > 0 ? Json.FromUnixSeconds(seconds) : null, (int)minutes));
        }

        var credits = response.Obj("credits");
        var hasCredits = credits.Flag("has_credits") || credits.Flag("unlimited");
        var worst = windows.OrderByDescending(window => window.UsedPercent).ThenByDescending(window => window.ResetsAt).FirstOrDefault();
        var isAllowed = limit.ValueKind != JsonValueKind.Object || !limit.TryGetProperty("allowed", out var allowed) || allowed.ValueKind != JsonValueKind.False;
        var isRefused = limit.Flag("limit_reached") || !isAllowed;
        var resets = response.Obj("rate_limit_reset_credits");
        int? resetCredits = resets.ValueKind == JsonValueKind.Object ? (int)resets.Num("applicable_available_count") : null;
        var numbers = worst is null ? null : new UsageReading(at, worst.UsedPercent, worst.ResetsAt, false, hasCredits, Windows: [.. windows.OrderBy(window => window.Minutes)], SaysAllowed: limit.Flag("allowed") && !isRefused, ResetCredits: resetCredits);
        var reachedType = response.Obj("rate_limit_reached_type").Str("type") ?? response.Str("rate_limit_reached_type") ?? CODEX_LIMIT_REACHED;
        var refusal = isRefused ? new UsageReading(at, worst?.UsedPercent, worst?.ResetsAt, IsRefused: true, HasCredits: hasCredits, RefusedFor: reachedType) : null;
        return new UsageFeed(numbers, refusal);
    }

    /// <summary>
    /// The windows in the order the CLI shows them. Every row applies: <c>is_active</c> is only the server's headline pick, the row a
    /// one-figure indicator shows (the CLI's own schema says so), so a row it is false on still limits the account.
    /// </summary>
    private static List<UsageWindow> ClaudeWindows(JsonNode utilization)
    {
        var windows = new List<UsageWindow>();
        if (utilization["limits"] is JsonArray limits)
        {
            foreach (var limit in limits)
            {
                var percent = Real(limit?["percent"]);
                if (percent is null)
                {
                    continue;
                }

                var model = Text(limit?["scope"]?["model"]?["display_name"]);
                var isScoped = limit?["scope"] is JsonObject;
                var kind = Text(limit?["kind"]) ?? "";
                var group = Text(limit?["group"]) ?? "";
                int? minutes = kind == CLAUDE_SESSION_KIND || group == CLAUDE_SESSION_KIND ? FIVE_HOURS_MINUTES : group == CLAUDE_WEEKLY_GROUP ? WEEK_MINUTES : null;
                var name = minutes is { } length ? WindowName(length) : kind.Replace('_', ' ');
                windows.Add(new UsageWindow(isScoped ? $"{name} · {model ?? "one model"} only" : name, percent.Value, Time(limit?["resets_at"]), minutes, isScoped));
            }

            return windows;
        }

        foreach (var (field, minutes, model) in CLAUDE_FIELD_WINDOWS)
        {
            var window = utilization[field];
            if (Real(window?["utilization"]) is { } percent)
            {
                var name = WindowName(minutes);
                windows.Add(new UsageWindow(model is null ? name : $"{name} · {model} only", percent, Time(window?["resets_at"]), minutes, model is not null));
            }
        }

        return windows;
    }

    private static DateTimeOffset? Time(JsonNode? node)
    {
        return DateTimeOffset.TryParse(Text(node), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed.ToLocalTime() : null;
    }

    private static string? Text(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;
    }

    private static long? Whole(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;
    }

    private static double? Real(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;
    }

    private static bool? Flag(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;
    }
}
