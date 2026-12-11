using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentManager.Core.Accounts;
using AgentManager.Core.Chat;
using AgentManager.Core.Claude;
using AgentManager.Core.Codex;
using AgentManager.Core.Model;
using AgentManager.Core.Transcripts;

namespace AgentManager.Tests;

/// <summary>The lines have the shape Codex's rollouts write, with made-up figures; Claude's are built from the CLI's own code.</summary>
public sealed class UsageLinesTests
{
    private static readonly DateTimeOffset AT = new(2026, 11, 4, 12, 0, 0, TimeSpan.Zero);

    private const string WEEK_FULL = """
        {"timestamp":"2026-11-04T12:08:06.992Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":74467,"cached_input_tokens":32896,"output_tokens":171},"last_token_usage":{"input_tokens":41389},"model_context_window":258400},"rate_limits":{"limit_id":"codex","limit_name":null,"primary":{"used_percent":100.0,"window_minutes":10080,"resets_at":1794048359},"secondary":null,"credits":{"has_credits":false,"unlimited":false,"balance":null},"individual_limit":null,"spend_control_reached":null,"plan_type":null,"rate_limit_reached_type":null}}}
        """;

    private const string PREMIUM_REFUSED = """
        {"timestamp":"2026-11-04T12:10:39.909Z","type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":1}},"rate_limits":{"limit_id":"premium","limit_name":null,"primary":null,"secondary":null,"credits":{"has_credits":false,"unlimited":false,"balance":null},"plan_type":null,"rate_limit_reached_type":"workspace_owner_credits_depleted"}}}
        """;

    private const string TURN_REFUSED = """
        {"timestamp":"2026-11-04T12:10:39.921Z","type":"event_msg","payload":{"type":"task_complete","turn_id":"t","last_agent_message":null,"error":{"message":"Your workspace is out of credits. Add credits to continue.","codex_error_info":"usage_limit_exceeded"},"started_at":1793794106,"completed_at":1793794239}}
        """;

    private const string TURN_OVERLOADED = """
        {"timestamp":"2026-11-03T22:25:11.992Z","type":"event_msg","payload":{"type":"task_complete","error":{"message":"Selected model is at capacity. Please try a different model.","codex_error_info":"server_overloaded"}}}
        """;

    private static JsonElement Payload(string line)
    {
        return JsonDocument.Parse(line).RootElement.GetProperty("payload").Clone();
    }

    private static JsonElement Line(string line)
    {
        return JsonDocument.Parse(line).RootElement.Clone();
    }

    private static string ClaudeLine(string text, string extra)
    {
        var quoted = JsonSerializer.Serialize(text);
        return $$"""{"type":"assistant","timestamp":"2026-11-04T12:00:00.000Z","uuid":"u","message":{"model":"<synthetic>","role":"assistant","stop_reason":"stop_sequence","content":[{"type":"text","text":{{quoted}}}]},"isApiErrorMessage":true{{extra}}}""";
    }

    [Fact]
    public void AFullWeekReadsAsTheMeasuredFiguresWithItsReset()
    {
        var reading = UsageLines.CodexRateLimits(Payload(WEEK_FULL), AT);

        Assert.Equal(100, reading!.UsedPercent);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1794048359), reading.ResetsAt);
        Assert.False(reading.IsRefused);
        Assert.False(reading.HasCredits);
    }

    [Fact]
    public void AnotherLimitsReachedTypeIsARefusalWithNoFiguresToBelieve()
    {
        var reading = UsageLines.CodexRateLimits(Payload(PREMIUM_REFUSED), AT);

        Assert.True(reading!.IsRefused);
        Assert.Null(reading.UsedPercent);
    }

    [Fact]
    public void AWindowOfNoMinutesIsNoFiguresAtAll()
    {
        var line = """{"payload":{"rate_limits":{"limit_id":"codex","primary":{"used_percent":0.0,"window_minutes":0,"resets_at":1793732365},"secondary":null,"credits":{"has_credits":false},"rate_limit_reached_type":null}}}""";

        Assert.Null(UsageLines.CodexRateLimits(Payload(line), AT));
    }

    [Fact]
    public void NoLimitsAtAllSaysNothing()
    {
        var line = """{"payload":{"rate_limits":{"limit_id":"codex","primary":null,"secondary":null,"credits":null,"rate_limit_reached_type":null}}}""";

        Assert.Null(UsageLines.CodexRateLimits(Payload(line), AT));
        Assert.Null(UsageLines.CodexRateLimits(Payload("""{"payload":{"type":"token_count"}}"""), AT));
    }

    [Fact]
    public void TheWorseOfTwoWindowsCounts()
    {
        var line = """{"payload":{"rate_limits":{"limit_id":"codex","primary":{"used_percent":20,"window_minutes":300,"resets_at":1000},"secondary":{"used_percent":70,"window_minutes":10080,"resets_at":2000},"rate_limit_reached_type":null}}}""";

        var reading = UsageLines.CodexRateLimits(Payload(line), AT);

        Assert.Equal(70, reading!.UsedPercent);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(2000), reading.ResetsAt);
    }

    [Fact]
    public void CreditsKeepAFullAccountGoing()
    {
        var line = """{"payload":{"rate_limits":{"limit_id":"codex","primary":{"used_percent":100,"window_minutes":10080,"resets_at":2000},"credits":{"has_credits":true},"rate_limit_reached_type":null}}}""";

        Assert.True(UsageLines.CodexRateLimits(Payload(line), AT)!.HasCredits);
    }

    [Fact]
    public void OnlyTheLimitErrorCountsAsARefusedTurn()
    {
        Assert.True(UsageLines.IsCodexTurnRefused(Payload(TURN_REFUSED)));
        Assert.False(UsageLines.IsCodexTurnRefused(Payload(TURN_OVERLOADED)));
        Assert.False(UsageLines.IsCodexTurnRefused(Payload("""{"payload":{"type":"task_complete","last_agent_message":"done"}}""")));
    }

    [Fact]
    public void ACodexThreadStopsOnARefusedTurnAndItsNextTurnClearsIt()
    {
        var thread = new CodexThread("rollout.jsonl");
        void Apply(string line) => CodexLines.Apply(Encoding.UTF8.GetBytes(line), thread, new ChatLog(), key => key);

        Apply(WEEK_FULL);
        Apply(PREMIUM_REFUSED);
        Apply(TURN_REFUSED);

        Assert.NotNull(thread.Tracker.LimitStopAt);
        Assert.Equal(100, thread.Tracker.LatestUsage!.UsedPercent);
        Assert.True(thread.Tracker.LatestRefusal!.IsRefused);

        Apply("""{"timestamp":"2026-11-04T12:20:00.000Z","type":"event_msg","payload":{"type":"task_started"}}""");

        Assert.Null(thread.Tracker.LimitStopAt);
    }

    [Fact]
    public void AClaudeLimitLineGivesItsResetFromTheParameters()
    {
        var line = ClaudeLine("You've hit your session limit · resets 3pm", ""","error":"rate_limit","apiError":"usage_limit_reached","apiErrorParams":{"rate_limit_info":{"status":"rejected","resetsAt":1794048359,"rateLimitType":"five_hour"}}""");

        var reading = UsageLines.ClaudeRefusal(Line(line), AT);

        Assert.True(reading!.IsRefused);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1794048359), reading.ResetsAt);
    }

    [Fact]
    public void AClaudeLimitLineWithNoParametersIsKnownByItsWordsAndHasNoReset()
    {
        var reading = UsageLines.ClaudeRefusal(Line(ClaudeLine("You've reached your Fable limit.", ""","error":"rate_limit" """)), AT);

        Assert.True(reading!.IsRefused);
        Assert.Null(reading.ResetsAt);
    }

    [Theory]
    [InlineData("Opus is experiencing high load, please use /model to switch to Sonnet", "rate_limit")]
    [InlineData("No response requested.", "rate_limit")]
    [InlineData("Login expired · Please run /login", "authentication_failed")]
    [InlineData("API Error: Connection lost mid-response. The response above may be incomplete.", "server_error")]
    public void OtherClaudeErrorsAreNotTheLimit(string text, string code)
    {
        Assert.Null(UsageLines.ClaudeRefusal(Line(ClaudeLine(text, $""","error":"{code}" """)), AT));
    }

    [Fact]
    public void AnAssistantLineThatOnlyTalksAboutLimitsIsNotOne()
    {
        var line = """{"type":"assistant","message":{"content":[{"type":"text","text":"You've hit your limit, it says"}]}}""";

        Assert.Null(UsageLines.ClaudeRefusal(Line(line), AT));
    }

    [Fact]
    public void AClaudeSessionStopsOnALimitLineAndCallingTheModelAgainClearsIt()
    {
        var tracker = new SessionTracker();
        var context = new ClaudeChatContext("claude:a", "a", address => (address, null));
        void Apply(string line) => ClaudeLines.Apply(Encoding.UTF8.GetBytes(line), "id", tracker, context, new ChatLog());

        Apply(ClaudeLine("You've hit your weekly limit · resets Sun", ""","error":"rate_limit","apiError":"usage_limit_reached","apiErrorParams":{"rate_limit_info":{"resetsAt":1794048359}}"""));

        Assert.NotNull(tracker.LimitStopAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1794048359), tracker.LatestRefusal!.ResetsAt);

        Apply("""{"type":"api-request","source":"repl_main_thread"}""");

        Assert.Null(tracker.LimitStopAt);
    }

    [Fact]
    public void ClaudesCacheCountsTheAccountWideLimitAndNamesItsAccount()
    {
        var cache = JsonNode.Parse("""
            {"fetchedAtMs":1793712779969,"accountUuid":"uuid-a","utilization":{"five_hour":null,"seven_day":{"utilization":62,"resets_at":"2026-11-08T13:00:00.455929+00:00"},
            "extra_usage":{"is_enabled":false,"spend_limit_reached":false},
            "limits":[{"kind":"weekly_all","group":"weekly","percent":62,"severity":"normal","resets_at":"2026-11-08T13:00:00.455929+00:00","scope":null,"is_active":true},
            {"kind":"weekly_scoped","group":"weekly","percent":90,"severity":"normal","resets_at":"2026-11-08T13:00:00+00:00","scope":{"model":{"id":null,"display_name":"Fable"},"surface":null},"is_active":false}]}}
            """);

        var reading = UsageLines.ClaudeCache(cache);

        Assert.Equal(62, reading!.UsedPercent);
        Assert.Equal("uuid-a", reading.AccountUuid);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1793712779969), reading.At);
        Assert.Equal(new DateTimeOffset(2026, 11, 8, 13, 0, 0, TimeSpan.Zero), reading.ResetsAt!.Value.ToUniversalTime().AddTicks(-reading.ResetsAt!.Value.Ticks % TimeSpan.TicksPerSecond));
        Assert.False(reading.HasCredits);
    }

    [Fact]
    public void ClaudesCacheWithoutItsLimitsFallsBackOnItsWindows()
    {
        var cache = JsonNode.Parse("""{"fetchedAtMs":1000,"utilization":{"five_hour":{"utilization":80,"resets_at":"2026-11-04T13:00:00+00:00"},"seven_day":{"utilization":30,"resets_at":"2026-11-08T13:00:00+00:00"}}}""");

        Assert.Equal(80, UsageLines.ClaudeCache(cache)!.UsedPercent);
    }

    [Fact]
    public void EachCodexWindowKeepsItsOwnFigureShortestFirst()
    {
        var line = """{"payload":{"rate_limits":{"limit_id":"codex","primary":{"used_percent":70,"window_minutes":10080,"resets_at":2000},"secondary":{"used_percent":20,"window_minutes":300,"resets_at":1000},"rate_limit_reached_type":null}}}""";

        var windows = UsageLines.CodexRateLimits(Payload(line), AT)!.Windows!;

        Assert.Equal(["5-hour", "week"], windows.Select(window => window.Name));
        Assert.Equal([20.0, 70.0], windows.Select(window => window.UsedPercent));
        Assert.Equal([UsageLines.FIVE_HOURS_MINUTES, UsageLines.WEEK_MINUTES], windows.Select(window => window.Minutes!.Value));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1000), windows[0].ResetsAt);
    }

    [Fact]
    public void AModelLimitsFiguresAreNoWindowsOfTheAccountButItsRefusalIsKeptInItsWords()
    {
        var reading = UsageLines.CodexRateLimits(Payload(PREMIUM_REFUSED), AT)!;

        Assert.Null(reading.Windows);
        Assert.Equal("workspace_owner_credits_depleted", reading.RefusedFor);
    }

    [Theory]
    [InlineData(300, "5-hour")]
    [InlineData(10080, "week")]
    [InlineData(2880, "2-day")]
    [InlineData(120, "2-hour")]
    [InlineData(45, "45-minute")]
    public void AWindowIsNamedByItsLength(int minutes, string name)
    {
        Assert.Equal(name, UsageLines.WindowName(minutes));
    }

    [Fact]
    public void ClaudesCacheKeepsEveryLimitHeadlineOrNotAndMarksTheOneModelOnes()
    {
        var cache = JsonNode.Parse("""
            {"fetchedAtMs":1000,"utilization":{"limits":[
            {"kind":"session","group":"session","percent":12,"resets_at":"2026-11-05T18:00:00+00:00","scope":null,"is_active":true},
            {"kind":"weekly_all","group":"weekly","percent":62,"resets_at":"2026-11-08T13:00:00+00:00","scope":null,"is_active":true},
            {"kind":"weekly_scoped","group":"weekly","percent":90,"resets_at":"2026-11-08T13:00:00+00:00","scope":{"model":{"id":null,"display_name":"Fable"},"surface":null},"is_active":true},
            {"kind":"weekly_scoped","group":"weekly","percent":99,"resets_at":"2026-11-08T13:00:00+00:00","scope":{"model":{"id":null,"display_name":"Opus"},"surface":null},"is_active":false}]}}
            """);

        var reading = UsageLines.ClaudeCache(cache)!;

        Assert.Equal(["5-hour", "week", "week · Fable only", "week · Opus only"], reading.Windows!.Select(window => window.Name));
        Assert.Equal([false, false, true, true], reading.Windows!.Select(window => window.IsScoped));
        Assert.Equal(UsageLines.FIVE_HOURS_MINUTES, reading.Windows![0].Minutes);
        Assert.Equal(62, reading.UsedPercent);
    }

    [Fact]
    public void ClaudesPerWindowFieldsNameTheirWindowsTheSameWay()
    {
        var cache = JsonNode.Parse("""{"fetchedAtMs":1000,"utilization":{"five_hour":{"utilization":80,"resets_at":"2026-11-04T13:00:00+00:00"},"seven_day":{"utilization":30,"resets_at":"2026-11-08T13:00:00+00:00"},"seven_day_opus":{"utilization":95,"resets_at":"2026-11-08T13:00:00+00:00"}}}""");

        var reading = UsageLines.ClaudeCache(cache)!;

        Assert.Equal(["5-hour", "week", "week · Opus only"], reading.Windows!.Select(window => window.Name));
        Assert.Equal(80, reading.UsedPercent);
    }

    [Fact]
    public void AClaudeRefusalKeepsTheFirstLineOfWhatItSaid()
    {
        var line = ClaudeLine("You've hit your weekly limit · resets Sun 1pm\nUpgrade for more", "");

        Assert.Equal("You've hit your weekly limit · resets Sun 1pm", UsageLines.ClaudeRefusal(Line(line), AT)!.RefusedFor);
    }

    [Fact]
    public void NoClaudeCacheSaysNothing()
    {
        Assert.Null(UsageLines.ClaudeCache(null));
        Assert.Null(UsageLines.ClaudeCache(JsonNode.Parse("""{"fetchedAtMs":1000,"utilization":{"limits":[]}}""")));
    }

    [Fact]
    public void ClaudesFetchedUsageReadsLikeItsCacheWithEveryRow()
    {
        var at = new DateTimeOffset(2026, 11, 5, 18, 0, 0, TimeSpan.Zero);
        var response = JsonNode.Parse("""
            {"five_hour":{"utilization":10.0,"resets_at":"2026-11-05T23:29:59+00:00"},"seven_day":{"utilization":31.0,"resets_at":"2026-11-10T10:59:59+00:00"},
            "extra_usage":{"is_enabled":false},
            "limits":[{"kind":"session","group":"session","percent":10,"resets_at":"2026-11-05T23:29:59+00:00","scope":null,"is_active":false},
            {"kind":"weekly_all","group":"weekly","percent":31,"resets_at":"2026-11-10T10:59:59+00:00","scope":null,"is_active":true}]}
            """);

        var reading = UsageLines.ClaudeUsage(response, at)!;

        Assert.Equal(at, reading.At);
        Assert.Equal(["5-hour", "week"], reading.Windows!.Select(window => window.Name));
        Assert.Equal(31, reading.UsedPercent);
    }

    [Fact]
    public void CodexsFetchedUsageGivesItsWindowsAndARefusalWhileTheLimitIsReached()
    {
        var at = new DateTimeOffset(2026, 11, 5, 18, 0, 0, TimeSpan.Zero);
        using var document = JsonDocument.Parse("""
            {"rate_limit":{"allowed":false,"limit_reached":true,"primary_window":{"used_percent":100,"limit_window_seconds":604800,"reset_after_seconds":144608,"reset_at":1794048360},"secondary_window":null},
            "credits":{"has_credits":false,"unlimited":false},"rate_limit_reached_type":{"type":"workspace_owner_credits_depleted","details":null},
            "rate_limit_reset_credits":{"available_count":3,"applicable_available_count":3}}
            """);

        var feed = UsageLines.CodexUsage(document.RootElement, at);

        Assert.Equal("week", Assert.Single(feed.Numbers!.Windows!).Name);
        Assert.Equal(100, feed.Numbers.UsedPercent);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1794048360), feed.Numbers.ResetsAt);
        Assert.Equal("workspace_owner_credits_depleted", feed.Refusal!.RefusedFor);
        Assert.Equal(3, feed.Numbers.ResetCredits);
        Assert.False(feed.Numbers.SaysAllowed);
    }

    [Fact]
    public void CodexsFetchedUsageWithRoomIsNoRefusal()
    {
        using var document = JsonDocument.Parse("""
            {"rate_limit":{"allowed":true,"limit_reached":false,"primary_window":{"used_percent":12,"limit_window_seconds":18000,"reset_at":1794001852},"secondary_window":{"used_percent":41,"limit_window_seconds":604800,"reset_at":1794401852}},
            "credits":{"has_credits":false},"rate_limit_reached_type":null}
            """);

        var feed = UsageLines.CodexUsage(document.RootElement, DateTimeOffset.UnixEpoch);

        Assert.Null(feed.Refusal);
        Assert.True(feed.Numbers!.SaysAllowed);
        Assert.Null(feed.Numbers.ResetCredits);
        Assert.Equal(["5-hour", "week"], feed.Numbers.Windows!.Select(window => window.Name));
        Assert.Equal(41, feed.Numbers.UsedPercent);
    }
}
