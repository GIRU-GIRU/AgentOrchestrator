using AgentManager.Core.Accounts;
using AgentManager.Core.Model;

namespace AgentManager.Tests;

public sealed class UsageBoardTests
{
    private static readonly DateTimeOffset NOW = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    private static readonly AccountChoice FIRST = new("a", "first@example.com", Plan: "Max");

    private static readonly AccountChoice SECOND = new("b", "second@example.com");

    private static UsageWindow Week(double used, DateTimeOffset resets)
    {
        return new UsageWindow("week", used, resets, UsageLines.WEEK_MINUTES);
    }

    [Fact]
    public void TheAccountInUseComesFirstWithEachWindowAndHowMuchIsLeft()
    {
        var book = new ProviderBook();
        var usage = book.UsageOf("b");
        usage.ReadAt = NOW.AddMinutes(-5);
        usage.Windows = [new UsageWindow("5-hour", 30, NOW.AddHours(1), UsageLines.FIVE_HOURS_MINUTES), Week(62, NOW.AddDays(3))];

        var cards = UsageBoard.Build(UsageProvider.Codex, [FIRST, SECOND], "b", book, NOW);

        Assert.Equal(["second@example.com", "first@example.com"], cards.Select(card => card.Email));
        Assert.True(cards[0].IsRunning);
        Assert.Equal([38.0, 38.0], cards[0].Meters.Select(meter => meter.LeftPercent!.Value));
        Assert.Null(cards[0].Note);
        Assert.Equal("Max", cards[1].Plan);
    }

    [Fact]
    public void AUsedUpWeekLeavesNothingInTheFiveHourWindow()
    {
        var book = new ProviderBook();
        var usage = book.UsageOf("a");
        usage.ReadAt = NOW.AddMinutes(-5);
        usage.Windows = [new UsageWindow("5-hour", 0, null, UsageLines.FIVE_HOURS_MINUTES), Week(100, NOW.AddDays(1))];

        var meters = UsageBoard.Build(UsageProvider.Claude, [FIRST], "a", book, NOW)[0].Meters;

        Assert.True(meters[0].LongerWindowLeft.HasValue);
        Assert.Equal(0.0, meters[0].LeftPercent);
        Assert.Equal(UsageLevel.Out, meters[0].Level);
        Assert.False(meters[1].LongerWindowLeft.HasValue);
    }

    [Theory]
    [InlineData(0, 75, 25, true)]
    [InlineData(90, 75, 10, false)]
    [InlineData(75, 75, 25, false)]
    public void FiveHourRoomIsClampedToTheAccountWideWeek(double shortUsed, double weekUsed, double expectedLeft, bool capped)
    {
        var book = new ProviderBook();
        var usage = book.UsageOf("a");
        usage.ReadAt = NOW.AddMinutes(-5);
        usage.Windows = [new UsageWindow("5-hour", shortUsed, null, UsageLines.FIVE_HOURS_MINUTES), Week(weekUsed, NOW.AddDays(1)), new UsageWindow("week (Opus)", 99, NOW.AddDays(1), UsageLines.WEEK_MINUTES, IsScoped: true)];

        var meters = UsageBoard.Build(UsageProvider.Claude, [FIRST], "a", book, NOW)[0].Meters;

        Assert.Equal(capped, meters[0].LongerWindowLeft.HasValue);
        Assert.Equal(expectedLeft, meters[0].LeftPercent);
        Assert.Equal(shortUsed, meters[0].UsedPercent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAbsentOrResetWeekLeavesTheFiveHourReadingAvailable(bool hasResetWeek)
    {
        var usage = new AccountUsage { Windows = [new UsageWindow("5-hour", 15, NOW.AddHours(2), UsageLines.FIVE_HOURS_MINUTES)] };
        if (hasResetWeek)
        {
            usage.Windows.Add(Week(98, NOW.AddMinutes(-1)));
        }

        var shortWindow = CardOf(usage).Meters[0];

        Assert.Null(shortWindow.LongerWindowLeft);
        Assert.Equal(85, shortWindow.LeftPercent);
    }

    [Fact]
    public void AWeekRefusedSinceItsFiguresWereReadCapsTheFiveHourWindowToo()
    {
        var book = new ProviderBook();
        var usage = book.UsageOf("a");
        usage.ReadAt = NOW.AddHours(-2);
        usage.RefusedAt = NOW.AddMinutes(-5);
        usage.OutUntil = NOW.AddDays(1);
        usage.Windows = [new UsageWindow("5-hour", 10, NOW.AddHours(3), UsageLines.FIVE_HOURS_MINUTES), Week(62, NOW.AddDays(1))];

        var meters = UsageBoard.Build(UsageProvider.Claude, [FIRST], "a", book, NOW)[0].Meters;

        Assert.True(meters[1].RanOutSinceRead);
        Assert.True(meters[0].LongerWindowLeft.HasValue);
        Assert.Equal(0.0, meters[0].LeftPercent);
    }

    [Fact]
    public void AWindowPastItsResetShowsNoFigureBecauseNothingWasReadSince()
    {
        var book = new ProviderBook();
        var usage = book.UsageOf("a");
        usage.ReadAt = NOW.AddDays(-2);
        usage.Windows = [new UsageWindow("5-hour", 90, NOW.AddHours(-1), UsageLines.FIVE_HOURS_MINUTES), Week(62, NOW.AddDays(3))];

        var card = UsageBoard.Build(UsageProvider.Claude, [FIRST], "a", book, NOW)[0];

        Assert.True(card.Meters[0].IsReset);
        Assert.Null(card.Meters[0].UsedPercent);
        Assert.Equal(UsageLevel.Unknown, card.Meters[0].Level);
        Assert.Equal(62, card.Meters[1].UsedPercent);
        Assert.Equal("figures from 2d 0h ago", card.Note);
    }

    [Fact]
    public void EveryWindowResetMeansRoom()
    {
        var book = new ProviderBook();
        book.UsageOf("a").Windows = [Week(100, NOW.AddMinutes(-1))];

        var card = UsageBoard.Build(UsageProvider.Codex, [FIRST], null, book, NOW)[0];

        Assert.Contains("has room", card.Note);
        Assert.Equal(UsageStatus.Ready, card.Status);
    }

    [Fact]
    public void AnAccountNotFetchedYetSaysSo()
    {
        var card = UsageBoard.Build(UsageProvider.Claude, [FIRST], null, new ProviderBook(), NOW)[0];

        Assert.Empty(card.Meters);
        Assert.Equal(UsageStatus.NoData, card.Status);
        Assert.Contains("fetching", card.Note);
        Assert.Equal("fetching", UsageBoard.StatusWords(card.Status));
    }

    [Fact]
    public void AFailedFetchSaysWhyInsteadOfNoData()
    {
        var problems = new Dictionary<string, string> { ["a"] = "Anthropic rejected its login (401)" };

        var card = UsageBoard.Build(UsageProvider.Claude, [FIRST], null, new ProviderBook(), NOW, problems)[0];

        Assert.Equal(UsageStatus.FetchFailed, card.Status);
        Assert.Equal("couldn't fetch: Anthropic rejected its login (401)", card.Note);
    }

    [Fact]
    public void AFailedFetchOverOlderFiguresKeepsThemAndSaysHowOld()
    {
        var book = new ProviderBook();
        var usage = book.UsageOf("a");
        usage.ReadAt = NOW.AddHours(-3);
        usage.Windows = [Week(30, NOW.AddDays(3))];
        var problems = new Dictionary<string, string> { ["a"] = "could not reach OpenAI: timed out" };

        var card = UsageBoard.Build(UsageProvider.Codex, [FIRST], null, book, NOW, problems)[0];

        Assert.Equal(UsageStatus.Ready, card.Status);
        Assert.Equal("couldn't fetch: could not reach OpenAI: timed out; these figures are from 3h 0m ago", card.Note);
    }

    [Fact]
    public void ARecordFromBeforeWindowsShowsItsOneFigure()
    {
        var book = new ProviderBook();
        var usage = book.UsageOf("a");
        usage.UsedPercent = 41;
        usage.ReadAt = NOW;
        usage.ResetsAt = NOW.AddDays(6);

        var meter = Assert.Single(UsageBoard.Build(UsageProvider.Codex, [FIRST], null, book, NOW)[0].Meters);

        Assert.Equal("Week", meter.Label);
        Assert.Equal(41, meter.UsedPercent);
    }

    [Fact]
    public void ARefusedAccountIsOutUntilItsResetAndSaysWhy()
    {
        var book = new ProviderBook();
        AccountRules.Observe(book.UsageOf("a"), new UsageReading(NOW.AddMinutes(-10), null, NOW.AddDays(2), IsRefused: true, RefusedFor: "workspace_owner_credits_depleted"));

        var card = UsageBoard.Build(UsageProvider.Codex, [FIRST], "a", book, NOW)[0];

        Assert.Equal(UsageStatus.AtLimit, card.Status);
        Assert.Equal(NOW.AddDays(2), card.StatusUntil);
        Assert.Equal("the workspace's credits are used up", card.OutReason);
    }

    [Fact]
    public void AnExpiredLoginSaysSo()
    {
        var card = UsageBoard.Build(UsageProvider.Claude, [FIRST with { NeedsLogin = true }], null, new ProviderBook(), NOW)[0];

        Assert.Equal(UsageStatus.LoginExpired, card.Status);
        Assert.Contains("expired", card.Note);
    }

    [Fact]
    public void FiguresAlreadyReadGetTheirWindowsWhenTheSameReadingComesWithThem()
    {
        var usage = new AccountUsage { ReadAt = NOW, UsedPercent = 62 };

        var changed = AccountRules.Observe(usage, new UsageReading(NOW, 62, NOW.AddDays(3), Windows: [Week(62, NOW.AddDays(3))]));

        Assert.True(changed);
        Assert.Single(usage.Windows);
        Assert.False(AccountRules.Observe(usage, new UsageReading(NOW, 62, NOW.AddDays(3), Windows: [Week(62, NOW.AddDays(3))])));
    }

    [Fact]
    public void NewerFiguresReplaceTheWindows()
    {
        var usage = new AccountUsage();
        AccountRules.Observe(usage, new UsageReading(NOW, 62, NOW.AddDays(3), Windows: [Week(62, NOW.AddDays(3))]));

        AccountRules.Observe(usage, new UsageReading(NOW.AddMinutes(1), 63, NOW.AddDays(3), Windows: [Week(63, NOW.AddDays(3))]));

        Assert.Equal(63, Assert.Single(usage.Windows).UsedPercent);
    }

    [Fact]
    public void AFullWindowIsAtItsLimitUntilItResets()
    {
        var book = new ProviderBook();
        book.UsageOf("a").Windows = [new UsageWindow("5-hour", 100, NOW.AddHours(2), UsageLines.FIVE_HOURS_MINUTES), Week(100, NOW.AddDays(2))];

        var card = UsageBoard.Build(UsageProvider.Claude, [FIRST], "a", book, NOW)[0];

        Assert.Equal(UsageStatus.AtLimit, card.Status);
        Assert.Equal(NOW.AddDays(2), card.StatusUntil);
        Assert.All(card.Meters, meter => Assert.Equal(UsageLevel.Out, meter.Level));
    }

    [Fact]
    public void CreditsPastTheLimitKeepAFullAccountWorkingButLow()
    {
        var book = new ProviderBook();
        var usage = book.UsageOf("a");
        usage.UsedPercent = 100;
        usage.HasCredits = true;
        usage.Windows = [Week(100, NOW.AddDays(2))];

        Assert.Equal(UsageStatus.Low, UsageBoard.Build(UsageProvider.Codex, [FIRST], "a", book, NOW)[0].Status);
    }

    [Fact]
    public void AFullWindowForOneModelOnlyIsLowNotAtTheLimit()
    {
        var book = new ProviderBook();
        book.UsageOf("a").Windows = [Week(40, NOW.AddDays(2)), new UsageWindow("week · Opus only", 100, NOW.AddDays(2), UsageLines.WEEK_MINUTES, IsScoped: true)];

        var card = UsageBoard.Build(UsageProvider.Claude, [FIRST], "a", book, NOW)[0];

        Assert.Equal(UsageStatus.Low, card.Status);
        Assert.Equal(["Week", "Week (Opus)"], card.Meters.Select(meter => meter.Label));
    }

    [Fact]
    public void UnderAFifthLeftOfAnyWindowIsLow()
    {
        var book = new ProviderBook();
        book.UsageOf("a").Windows = [new UsageWindow("5-hour", 85, NOW.AddHours(2), UsageLines.FIVE_HOURS_MINUTES), Week(10, NOW.AddDays(2))];

        var card = UsageBoard.Build(UsageProvider.Claude, [FIRST], "a", book, NOW)[0];

        Assert.Equal(UsageStatus.Low, card.Status);
        Assert.Equal([UsageLevel.Low, UsageLevel.Plenty], card.Meters.Select(meter => meter.Level));
    }

    [Theory]
    [InlineData(null, UsageLevel.Unknown)]
    [InlineData(100.0, UsageLevel.Plenty)]
    [InlineData(UsageBoard.LOW_LEFT_PERCENT, UsageLevel.Plenty)]
    [InlineData(UsageBoard.LOW_LEFT_PERCENT - 1, UsageLevel.Low)]
    [InlineData(AccountRules.FULL_PERCENT - AccountRules.ABOUT_TO_RUN_OUT_PERCENT, UsageLevel.Out)]
    [InlineData(0.0, UsageLevel.Out)]
    public void BarsAreGreenThenYellowThenRedAsTheyRunOut(double? left, UsageLevel level)
    {
        Assert.Equal(level, UsageBoard.LevelOf(left));
    }

    [Fact]
    public void TheTotalIsTheWeekLeftOverEveryAccountWithAWeeklyFigure()
    {
        var book = new ProviderBook();
        book.UsageOf("a").Windows = [Week(62, NOW.AddDays(3))];
        book.UsageOf("b").Windows = [Week(100, NOW.AddDays(1))];
        var third = new AccountChoice("c", "third@example.com");

        var total = UsageBoard.Total(UsageBoard.Build(UsageProvider.Claude, [FIRST, SECOND, third], "a", book, NOW));

        Assert.Equal(19, total.WeekLeftPercent);
        Assert.Equal(2, total.Known);
        Assert.Equal(3, total.Accounts);
        Assert.Equal("1 ready · 1 at limit · 1 fetching", UsageBoard.CountText(total));
    }

    [Fact]
    public void NoWeeklyFigureMeansNoTotal()
    {
        var total = UsageBoard.Total(UsageBoard.Build(UsageProvider.Codex, [FIRST], null, new ProviderBook(), NOW));

        Assert.Null(total.WeekLeftPercent);
        Assert.Equal(UsageLevel.Unknown, total.Level);
    }

    [Fact]
    public void FreshFiguresNeedNoNote()
    {
        var book = new ProviderBook();
        var usage = book.UsageOf("a");
        usage.ReadAt = NOW.AddMinutes(-5);
        usage.Windows = [Week(30, NOW.AddDays(3))];

        Assert.Null(UsageBoard.Build(UsageProvider.Claude, [FIRST], null, book, NOW)[0].Note);
    }

    [Theory]
    [InlineData("5-hour", UsageLines.FIVE_HOURS_MINUTES, false, "5-hour")]
    [InlineData("week", UsageLines.WEEK_MINUTES, false, "Week")]
    [InlineData("week · Sonnet only", UsageLines.WEEK_MINUTES, true, "Week (Sonnet)")]
    [InlineData("week", UsageLines.WEEK_MINUTES, true, "Week (one model)")]
    [InlineData("extra usage", null, false, "Extra usage")]
    public void LimitsAreNamedTheWayThePlanNamesThem(string name, int? minutes, bool isScoped, string label)
    {
        Assert.Equal(label, UsageBoard.Label(new UsageWindow(name, 10, NOW, minutes, isScoped)));
    }

    [Theory]
    [InlineData("self_serve_business_prolite", "Self serve business prolite")]
    [InlineData("plus", "Plus")]
    [InlineData(null, "")]
    public void ACodexPlanReadsAsWords(string? plan, string name)
    {
        Assert.Equal(name, CodexAccounts.PlanName(plan));
    }

    [Theory]
    [InlineData(30, "under a minute")]
    [InlineData(600, "10m")]
    [InlineData(7800, "2h 10m")]
    [InlineData(266400, "3d 2h")]
    public void SpansReadInTheirTwoLargestUnits(int seconds, string text)
    {
        Assert.Equal(text, UsageBoard.Span(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void ARefusalOlderThanFiguresWithRoomDoesNotPutTheAccountOut()
    {
        var usage = new AccountUsage();
        AccountRules.Observe(usage, new UsageReading(NOW, 41, NOW.AddDays(6), Windows: [Week(41, NOW.AddDays(6))]));

        AccountRules.Observe(usage, new UsageReading(NOW.AddHours(-13), null, NOW.AddDays(6), IsRefused: true, RefusedFor: "usage_limit_reached"));

        Assert.False(AccountRules.IsOut(usage, NOW));
        Assert.Equal(NOW.AddHours(-13), usage.RefusedAt);
    }

    [Fact]
    public void AOneModelWeekShowsOnlyWhileItIsFullerThanTheWholeWeek()
    {
        var book = new ProviderBook();
        book.UsageOf("a").Windows = [Week(100, NOW.AddDays(2)), new UsageWindow("week · Fable only", 0, NOW.AddDays(2), UsageLines.WEEK_MINUTES, IsScoped: true)];

        var card = UsageBoard.Build(UsageProvider.Claude, [FIRST], "a", book, NOW)[0];

        Assert.Equal(["Week"], card.Meters.Select(meter => meter.Label));
    }

    private static AccountUsage ReadThenRefused(DateTimeOffset readAt, double weekUsed, DateTimeOffset refusedAt, DateTimeOffset? refusalResets, string refusedFor = "You've hit your weekly limit")
    {
        var usage = new AccountUsage();
        AccountRules.Observe(usage, new UsageReading(readAt, weekUsed, NOW.AddDays(3), Windows: [new UsageWindow("5-hour", 20, NOW.AddHours(2), UsageLines.FIVE_HOURS_MINUTES), Week(weekUsed, NOW.AddDays(3))]));
        AccountRules.Observe(usage, new UsageReading(refusedAt, null, refusalResets, IsRefused: true, RefusedFor: refusedFor));
        return usage;
    }

    private static UsageCard CardOf(AccountUsage usage, UsageProvider provider = UsageProvider.Claude)
    {
        var book = new ProviderBook();
        book.Usage["a"] = usage;
        return UsageBoard.Build(provider, [FIRST], "a", book, NOW)[0];
    }

    [Fact]
    public void ARefusalNewerThanTheFiguresShowsTheWindowItHitUsedUp()
    {
        var card = CardOf(ReadThenRefused(NOW.AddDays(-2), 62, NOW.AddHours(-1), NOW.AddDays(3)));

        Assert.Equal(UsageStatus.AtLimit, card.Status);
        var week = card.Week!;
        Assert.Equal(0, week.LeftPercent);
        Assert.True(week.RanOutSinceRead);
        Assert.True(card.Meters[0].LongerWindowLeft.HasValue);
        Assert.Equal(0, card.Meters[0].LeftPercent);
        Assert.Contains("refused since its figures were read 2d 0h ago", card.Note);
        Assert.Equal(0, UsageBoard.Total([card]).WeekLeftPercent);
    }

    [Fact]
    public void ARefusalWhoseEndMatchesNoWindowFillsTheWeek()
    {
        var card = CardOf(ReadThenRefused(NOW.AddDays(-2), 62, NOW.AddMinutes(-10), NOW.AddHours(5)));

        Assert.Equal(UsageStatus.AtLimit, card.Status);
        Assert.Equal(0, card.Week!.LeftPercent);
    }

    [Fact]
    public void FiguresNewerThanARefusalWithRoomEndTheOutState()
    {
        var usage = ReadThenRefused(NOW.AddDays(-2), 62, NOW.AddHours(-1), NOW.AddDays(3));

        AccountRules.Observe(usage, new UsageReading(NOW, 41, NOW.AddDays(3), Windows: [Week(41, NOW.AddDays(3))]));

        var card = CardOf(usage);
        Assert.Equal(UsageStatus.Ready, card.Status);
        Assert.Equal(59, card.Week!.LeftPercent);
        Assert.False(card.Week.RanOutSinceRead);
    }

    [Fact]
    public void ACreditsRefusalOutlastsFiguresWithRoomAndSaysSo()
    {
        var usage = ReadThenRefused(NOW.AddDays(-1), 30, NOW.AddHours(-1), NOW.AddDays(3), AccountRules.CODEX_CREDITS_DEPLETED);

        AccountRules.Observe(usage, new UsageReading(NOW, 41, NOW.AddDays(3), Windows: [Week(41, NOW.AddDays(3))]));

        var card = CardOf(usage, UsageProvider.Codex);
        Assert.Equal(UsageStatus.AtLimit, card.Status);
        Assert.Equal("the workspace's credits are used up, so it is out whatever its limits show", card.OutReason);
    }

    [Fact]
    public void ACodexTurnsOwnWordsForCreditsCountAsACreditsRefusal()
    {
        Assert.True(AccountRules.IsCreditsRefusal("Your workspace is out of credits. Add credits to continue."));
        Assert.False(AccountRules.IsCreditsRefusal("You've hit your weekly limit"));
    }

    [Fact]
    public void TheServerSayingAllowedEndsEvenACreditsRefusal()
    {
        var usage = ReadThenRefused(NOW.AddDays(-1), 30, NOW.AddHours(-1), NOW.AddDays(3), AccountRules.CODEX_CREDITS_DEPLETED);

        AccountRules.Observe(usage, new UsageReading(NOW, 41, NOW.AddDays(3), Windows: [Week(41, NOW.AddDays(3))], SaysAllowed: true));
        AccountRules.Observe(usage, new UsageReading(NOW.AddMinutes(-30), null, null, IsRefused: true, RefusedFor: AccountRules.CODEX_CREDITS_DEPLETED));

        Assert.False(AccountRules.IsOut(usage, NOW));
        Assert.Equal(UsageStatus.Ready, CardOf(usage, UsageProvider.Codex).Status);
    }

    [Fact]
    public void ARefusalStoredBeforeNewerFiguresWithRoomNoLongerCountsAsOut()
    {
        var usage = new AccountUsage
        {
            UsedPercent = 41,
            ResetsAt = NOW.AddDays(6),
            ReadAt = NOW.AddHours(-17),
            RefusedAt = NOW.AddHours(-30),
            OutUntil = NOW.AddDays(6),
        };

        Assert.False(AccountRules.IsOut(usage, NOW));
        usage.RefusedFor = AccountRules.CODEX_CREDITS_DEPLETED;
        Assert.True(AccountRules.IsOut(usage, NOW));
        usage.AllowedAt = NOW.AddMinutes(-1);
        Assert.False(AccountRules.IsOut(usage, NOW));
    }
}
