namespace AgentManager.Core.Model;

/// <summary>What a transcript, or a CLI's own cache, said about the usage limit of the account it runs on. Holds no secret.</summary>
/// <param name="IsRefused">A request was refused because of the limit, which outweighs any figures.</param>
/// <param name="HasCredits">The account keeps working past the limit on paid credits, so a full window does not stop it.</param>
/// <param name="AccountUuid">Who it is about, when the source says; a transcript never does, so it belongs to whoever ran at that moment.</param>
/// <param name="Windows">Every limit window the source named, each with its own figure; <paramref name="UsedPercent"/> is the fullest account-wide one.</param>
/// <param name="RefusedFor">What the refusal said, in the source's own words.</param>
/// <param name="SaysAllowed">The server itself said requests are allowed now, which ends any refusal before it, a credits one included.</param>
/// <param name="ResetCredits">How many limit resets the account can spend now (Codex's <c>applicable_available_count</c>); null when the source does not say.</param>
public sealed record UsageReading(
    DateTimeOffset At,
    double? UsedPercent,
    DateTimeOffset? ResetsAt,
    bool IsRefused = false,
    bool HasCredits = false,
    string? AccountUuid = null,
    IReadOnlyList<UsageWindow>? Windows = null,
    string? RefusedFor = null,
    bool SaysAllowed = false,
    int? ResetCredits = null);

/// <summary>One limit window: the 5-hour one, the week, or a week that counts one model only.</summary>
/// <param name="Minutes">How long the window is, when the source says or the kind fixes it.</param>
/// <param name="IsScoped">Counts one model only, so running it out leaves the others working.</param>
public sealed record UsageWindow(string Name, double UsedPercent, DateTimeOffset? ResetsAt, int? Minutes = null, bool IsScoped = false);

/// <summary>The newest figures and the newest refusal a provider's transcripts hold.</summary>
public readonly record struct UsageFeed(UsageReading? Numbers, UsageReading? Refusal)
{
    public UsageFeed With(UsageReading? numbers, UsageReading? refusal)
    {
        return new UsageFeed(Newer(Numbers, numbers), Newer(Refusal, refusal));
    }

    private static UsageReading? Newer(UsageReading? first, UsageReading? second)
    {
        return second is not null && (first is null || second.At > first.At) ? second : first;
    }
}
