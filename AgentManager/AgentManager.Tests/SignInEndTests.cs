using System.Text;
using System.Text.Json.Nodes;
using AgentManager.Core.Accounts;

namespace AgentManager.Tests;

/// <summary>A sign-in must never end silently. Fake tokens in a scratch folder.</summary>
public sealed class SignInEndTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "am-signin-" + Guid.NewGuid().ToString("N"));

    private readonly string codexDir;

    private readonly string storeDir;

    private bool isWindowOpen = true;

    private readonly CodexAccounts accounts;

    public SignInEndTests()
    {
        codexDir = Path.Combine(root, ".codex");
        storeDir = Path.Combine(root, "accounts", "codex");
        Directory.CreateDirectory(codexDir);
        accounts = new CodexAccounts(codexDir, storeDir, _ => isWindowOpen);
        File.WriteAllText(Path.Combine(codexDir, "auth.json"), Auth("a"));
        accounts.List();
    }

    public void Dispose()
    {
        Directory.Delete(root, recursive: true);
    }

    private static string Segment(JsonObject value)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string Auth(string who)
    {
        var claims = new JsonObject { ["email"] = who + "@example.com", ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_user_id"] = "user-" + who, ["chatgpt_account_id"] = "workspace-" + who } };
        var token = Segment(new JsonObject { ["alg"] = "none" }) + "." + Segment(claims) + ".fake-signature";
        return new JsonObject { ["auth_mode"] = "chatgpt", ["OPENAI_API_KEY"] = null, ["tokens"] = new JsonObject { ["id_token"] = token, ["access_token"] = token, ["refresh_token"] = "fake-refresh-" + who, ["account_id"] = "workspace-" + who } }.ToJsonString();
    }

    private static DateTimeOffset AfterGrace => DateTimeOffset.UtcNow.AddMinutes(1);

    [Fact]
    public void ANewAccountIsAdded()
    {
        File.WriteAllText(Path.Combine(accounts.NewLoginFolder(), "auth.json"), Auth("b"));

        var result = Assert.Single(accounts.TakeFinishedLogins(DateTimeOffset.UtcNow));

        Assert.Equal(new SignInResult(SignInEnd.Added, "b@example.com"), result);
        Assert.Equal(2, accounts.List().Count);
    }

    [Fact]
    public void SigningInAsAnAccountAlreadySavedSaysSoInsteadOfLookingLikeANewOne()
    {
        File.WriteAllText(Path.Combine(accounts.NewLoginFolder(), "auth.json"), Auth("a"));

        var result = Assert.Single(accounts.TakeFinishedLogins(DateTimeOffset.UtcNow));

        Assert.Equal(new SignInResult(SignInEnd.AlreadySaved, "a@example.com"), result);
        Assert.Single(accounts.List());
    }

    [Fact]
    public void TwoAccountsNeverCollapseIntoOne()
    {
        File.WriteAllText(Path.Combine(accounts.NewLoginFolder(), "auth.json"), Auth("b"));
        File.WriteAllText(Path.Combine(accounts.NewLoginFolder(), "auth.json"), Auth("c"));

        accounts.TakeFinishedLogins(DateTimeOffset.UtcNow);

        Assert.Equal(["a@example.com", "b@example.com", "c@example.com"], accounts.List().Select(account => account.Email).Order().ToArray());
    }

    [Fact]
    public void AWindowClosedWithNoLoginIsSaidOnceAndLeavesNothingBehind()
    {
        var folder = accounts.NewLoginFolder();
        isWindowOpen = false;

        var result = Assert.Single(accounts.TakeFinishedLogins(AfterGrace));

        Assert.Equal(SignInEnd.WindowClosed, result.End);
        Assert.False(Directory.Exists(folder));
        Assert.Empty(accounts.TakeFinishedLogins(AfterGrace));
    }

    [Fact]
    public void AWindowStillOpenIsLeftToFinish()
    {
        var folder = accounts.NewLoginFolder();

        Assert.Empty(accounts.TakeFinishedLogins(AfterGrace));
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void AWindowJustStartedIsNotTakenForClosed()
    {
        var folder = accounts.NewLoginFolder();
        isWindowOpen = false;

        Assert.Empty(accounts.TakeFinishedLogins(DateTimeOffset.UtcNow));
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void ALoginThatCannotBeNamedWaitsForItsWindowAndIsThenSaidOnce()
    {
        File.WriteAllText(Path.Combine(accounts.NewLoginFolder(), "auth.json"), "{\"tokens\":{}}");

        Assert.Empty(accounts.TakeFinishedLogins(AfterGrace));

        isWindowOpen = false;
        Assert.Equal(SignInEnd.Unreadable, Assert.Single(accounts.TakeFinishedLogins(AfterGrace)).End);
        Assert.Empty(accounts.TakeFinishedLogins(AfterGrace));
    }
}
