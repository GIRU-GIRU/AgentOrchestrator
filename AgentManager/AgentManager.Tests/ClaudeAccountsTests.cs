using System.Text.Json.Nodes;
using AgentManager.Core.Accounts;

namespace AgentManager.Tests;

/// <summary>Switching account: it must never lose a login or touch anything but the login.</summary>
public sealed class ClaudeAccountsTests : IDisposable
{
    private static readonly DateTimeOffset NOW = new(2026, 11, 3, 19, 0, 0, TimeSpan.Zero);

    private readonly string root = Path.Combine(Path.GetTempPath(), "am-accounts-" + Guid.NewGuid().ToString("N"));

    private readonly string claudeDir;

    private readonly string configPath;

    private readonly string storeDir;

    private readonly ClaudeAccounts accounts;

    public ClaudeAccountsTests()
    {
        claudeDir = Path.Combine(root, ".claude");
        configPath = Path.Combine(root, ".claude.json");
        storeDir = Path.Combine(root, "accounts");
        Directory.CreateDirectory(claudeDir);
        accounts = new ClaudeAccounts(claudeDir, configPath, storeDir);
        WriteLive("a-token", Account("a", "a@example.com"));
    }

    public void Dispose()
    {
        Directory.Delete(root, recursive: true);
    }

    private static JsonObject Account(string id, string email)
    {
        return new JsonObject { ["accountUuid"] = id, ["organizationUuid"] = "org-" + id, ["emailAddress"] = email, ["planDisplayName"] = "Max" };
    }

    private static JsonObject Tokens(string token, long? refreshExpiresAt = null)
    {
        var tokens = new JsonObject { ["accessToken"] = token, ["refreshToken"] = token + "-refresh" };
        if (refreshExpiresAt is { } expires)
        {
            tokens["refreshTokenExpiresAt"] = expires;
        }

        return tokens;
    }

    private void WriteLive(string token, JsonObject account)
    {
        var credentials = new JsonObject { ["claudeAiOauth"] = Tokens(token), ["mcpOAuth"] = new JsonObject { ["tracker"] = "keep-me" } };
        File.WriteAllText(Path.Combine(claudeDir, ".credentials.json"), credentials.ToJsonString());
        var config = new JsonObject { ["oauthAccount"] = account, ["numStartups"] = 7 };
        File.WriteAllText(configPath, config.ToJsonString());
    }

    private JsonNode Live()
    {
        return JsonNode.Parse(File.ReadAllText(Path.Combine(claudeDir, ".credentials.json")))!;
    }

    private JsonNode Config()
    {
        return JsonNode.Parse(File.ReadAllText(configPath))!;
    }

    private string AddAccount(string id, string email, long? refreshExpiresAt = null)
    {
        var folder = accounts.NewLoginFolder();
        var credentials = new JsonObject { ["claudeAiOauth"] = Tokens(id + "-token", refreshExpiresAt) };
        File.WriteAllText(Path.Combine(folder, ".credentials.json"), credentials.ToJsonString());
        File.WriteAllText(Path.Combine(folder, ".claude.json"), new JsonObject { ["oauthAccount"] = Account(id, email) }.ToJsonString());
        Assert.Equal([email], accounts.TakeFinishedLogins(NOW).Select(login => login.Email).ToList());
        return accounts.List(NOW).Single(a => a.Email == email).Id;
    }

    [Fact]
    public void ListSavesTheCurrentLoginSoItCanBeReturnedTo()
    {
        var account = Assert.Single(accounts.List(NOW));

        Assert.Equal("a@example.com", account.Email);
        Assert.True(account.IsCurrent);
        Assert.Single(Directory.GetFiles(storeDir, "*.account"));
    }

    [Fact]
    public void SwitchChangesTheLoginAndNothingElse()
    {
        var id = AddAccount("b", "b@example.com");

        var result = accounts.Switch(id, NOW);

        Assert.True(result.IsDone, result.How);
        Assert.Equal("b-token", Live()["claudeAiOauth"]!["accessToken"]!.GetValue<string>());
        Assert.Equal("keep-me", Live()["mcpOAuth"]!["tracker"]!.GetValue<string>());
        Assert.Equal("b@example.com", Config()["oauthAccount"]!["emailAddress"]!.GetValue<string>());
        Assert.Equal(7, Config()["numStartups"]!.GetValue<int>());
    }

    [Fact]
    public void SwitchingBackReturnsTheLatestTokensOfTheAccountLeft()
    {
        var firstId = accounts.List(NOW).Single().Id;
        var secondId = AddAccount("b", "b@example.com");
        WriteLive("a-token-refreshed", Account("a", "a@example.com"));

        accounts.Switch(secondId, NOW);
        var result = accounts.Switch(firstId, NOW);

        Assert.True(result.IsDone, result.How);
        Assert.Equal("a-token-refreshed", Live()["claudeAiOauth"]!["accessToken"]!.GetValue<string>());
    }

    [Fact]
    public void SecretsAreNotReadableInTheStore()
    {
        accounts.List(NOW);

        var saved = File.ReadAllText(Directory.GetFiles(storeDir, "*.account").Single());

        Assert.DoesNotContain("a-token", saved);
    }

    [Fact]
    public void TheSignInFolderIsGoneOnceSaved()
    {
        AddAccount("b", "b@example.com");

        Assert.Empty(Directory.GetDirectories(storeDir, ClaudeAccounts.LOGIN_FOLDER_PREFIX + "*"));
    }

    [Fact]
    public void ASignInStillBeingWrittenIsReportedOnceAndDeletedLater()
    {
        var folder = accounts.NewLoginFolder();
        var credentials = new JsonObject { ["claudeAiOauth"] = Tokens("b-token") };
        File.WriteAllText(Path.Combine(folder, ".credentials.json"), credentials.ToJsonString());
        File.WriteAllText(Path.Combine(folder, ".claude.json"), new JsonObject { ["oauthAccount"] = Account("b", "b@example.com") }.ToJsonString());
        var held = File.Open(Path.Combine(folder, "held.tmp"), FileMode.Create, FileAccess.Write, FileShare.None);

        Assert.Equal(["b@example.com"], accounts.TakeFinishedLogins(NOW).Select(login => login.Email).ToList());
        Assert.Empty(accounts.TakeFinishedLogins(NOW).Select(login => login.Email).ToList());
        Assert.True(Directory.Exists(folder));

        held.Dispose();
        Assert.Empty(accounts.TakeFinishedLogins(NOW).Select(login => login.Email).ToList());
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void AnUnfinishedSignInIsLeftAlone()
    {
        var folder = accounts.NewLoginFolder();

        Assert.Empty(accounts.TakeFinishedLogins(NOW).Select(login => login.Email).ToList());
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void TheSignInRunsTheInteractiveClaudeInItsOwnConfigFolder()
    {
        var folder = accounts.NewLoginFolder();

        var lines = File.ReadAllLines(accounts.WriteLoginScript(folder, "claude"));

        Assert.Contains($"set \"CLAUDE_CONFIG_DIR={folder}\"", lines);
        Assert.Equal("claude & exit /b 0", lines[^1]);
        Assert.DoesNotContain(lines, line => line.Contains("auth login"));
    }

    [Fact]
    public void AFinishedSignInEndsItsClaudeBeforeDeletingItsFolder()
    {
        var ended = new List<(string Script, bool WasFolderThere)>();
        var folder = "";
        var withWindow = new ClaudeAccounts(claudeDir, configPath, storeDir, script => ended.Add((script, Directory.Exists(folder))));
        folder = withWindow.NewLoginFolder();
        File.WriteAllText(Path.Combine(folder, ".credentials.json"), new JsonObject { ["claudeAiOauth"] = Tokens("b-token") }.ToJsonString());
        File.WriteAllText(Path.Combine(folder, ".claude.json"), new JsonObject { ["oauthAccount"] = Account("b", "b@example.com") }.ToJsonString());

        Assert.Equal(["b@example.com"], withWindow.TakeFinishedLogins(NOW).Select(login => login.Email).ToList());

        Assert.Equal([(folder + ".cmd", true)], ended);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void AScriptOutlivesItsFolderByOnePassSoItsShellCanFinish()
    {
        var folder = accounts.NewLoginFolder();
        var script = accounts.WriteLoginScript(folder, "claude");
        File.WriteAllText(Path.Combine(folder, ".credentials.json"), new JsonObject { ["claudeAiOauth"] = Tokens("b-token") }.ToJsonString());
        File.WriteAllText(Path.Combine(folder, ".claude.json"), new JsonObject { ["oauthAccount"] = Account("b", "b@example.com") }.ToJsonString());

        Assert.Equal(["b@example.com"], accounts.TakeFinishedLogins(NOW).Select(login => login.Email).ToList());
        Assert.False(Directory.Exists(folder));
        Assert.True(File.Exists(script));

        Assert.Empty(accounts.TakeFinishedLogins(NOW).Select(login => login.Email).ToList());
        Assert.False(File.Exists(script));
    }

    [Fact]
    public void AnUnfinishedSignInKeepsItsClaude()
    {
        var ended = new List<string>();
        var withWindow = new ClaudeAccounts(claudeDir, configPath, storeDir, ended.Add);
        var folder = withWindow.NewLoginFolder();
        File.WriteAllText(Path.Combine(folder, ".claude.json"), "{}");

        withWindow.TakeFinishedLogins(NOW);

        Assert.Empty(ended);
    }

    [Fact]
    public void AddingAnAccountLeavesTheLiveLoginAlone()
    {
        AddAccount("b", "b@example.com");

        Assert.Equal("a-token", Live()["claudeAiOauth"]!["accessToken"]!.GetValue<string>());
        Assert.Equal("a@example.com", accounts.List(NOW).Single(a => a.IsCurrent).Email);
    }

    [Fact]
    public void AnExpiredLoginIsRefusedAndChangesNothing()
    {
        var id = AddAccount("b", "b@example.com", NOW.AddDays(-1).ToUnixTimeMilliseconds());

        Assert.True(accounts.List(NOW).Single(a => a.Id == id).NeedsLogin);
        Assert.False(accounts.Switch(id, NOW).IsDone);
        Assert.Equal("a-token", Live()["claudeAiOauth"]!["accessToken"]!.GetValue<string>());
    }

    [Fact]
    public void AnUnknownAccountChangesNothing()
    {
        Assert.False(accounts.Switch("nobody", NOW).IsDone);
        Assert.Equal("a-token", Live()["claudeAiOauth"]!["accessToken"]!.GetValue<string>());
    }

    [Fact]
    public void TheRefreshLockIsReleasedAfterASwitch()
    {
        var id = AddAccount("b", "b@example.com");

        accounts.Switch(id, NOW);

        Assert.False(Directory.Exists(Path.Combine(claudeDir, ".oauth_refresh.lock")));
    }

    [Fact]
    public void AnAbandonedRefreshLockDoesNotBlockASwitch()
    {
        var id = AddAccount("b", "b@example.com");
        var lockPath = Path.Combine(claudeDir, ".oauth_refresh.lock");
        Directory.CreateDirectory(lockPath);
        Directory.SetLastWriteTimeUtc(lockPath, DateTime.UtcNow.AddMinutes(-5));

        Assert.True(accounts.Switch(id, NOW).IsDone);
    }

    [Fact]
    public void AnUnreadableConfigIsNeverReplaced()
    {
        var id = AddAccount("b", "b@example.com");
        File.WriteAllText(configPath, "{ not json");

        Assert.False(accounts.Switch(id, NOW).IsDone);
        Assert.Equal("{ not json", File.ReadAllText(configPath));
        Assert.Equal("a-token", Live()["claudeAiOauth"]!["accessToken"]!.GetValue<string>());
    }

    [Fact]
    public async Task ARefreshInFlightHoldsTheSwitchBack()
    {
        var id = AddAccount("b", "b@example.com");
        var lockPath = Path.Combine(claudeDir, ".oauth_refresh.lock");
        Directory.CreateDirectory(lockPath);

        var switching = Task.Run(() => accounts.Switch(id, NOW), TestContext.Current.CancellationToken);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.False(switching.IsCompleted);
        Assert.Equal("a-token", Live()["claudeAiOauth"]!["accessToken"]!.GetValue<string>());

        Directory.Delete(lockPath);
        Assert.True((await switching).IsDone);
        Assert.Equal("b-token", Live()["claudeAiOauth"]!["accessToken"]!.GetValue<string>());
    }

    [Fact]
    public void AnEmptyMachineListsNothing()
    {
        File.Delete(Path.Combine(claudeDir, ".credentials.json"));

        Assert.Empty(accounts.List(NOW));
    }

    private string AddExpiring(string id, string email)
    {
        var folder = accounts.NewLoginFolder();
        var tokens = Tokens(id + "-token");
        tokens["expiresAt"] = NOW.AddHours(-1).ToUnixTimeMilliseconds();
        tokens["scopes"] = new JsonArray("user:inference", "user:profile");
        File.WriteAllText(Path.Combine(folder, ".credentials.json"), new JsonObject { ["claudeAiOauth"] = tokens }.ToJsonString());
        File.WriteAllText(Path.Combine(folder, ".claude.json"), new JsonObject { ["oauthAccount"] = Account(id, email) }.ToJsonString());
        accounts.TakeFinishedLogins(NOW);
        return accounts.List(NOW).Single(a => a.Email == email).Id;
    }

    private static TokenGrant NeverRenew(string refresh, string scopes)
    {
        throw new InvalidOperationException("a valid or live login must never be renewed");
    }

    [Fact]
    public void AValidTokenIsReadAsItIs()
    {
        var id = AddAccount("b", "b@example.com");

        Assert.Equal("b-token", accounts.UsageTokenFor(id, NOW, NeverRenew).AccessToken);
    }

    [Fact]
    public void TheLiveLoginIsReadButNeverRenewed()
    {
        var live = Tokens("a-token");
        live["expiresAt"] = NOW.AddHours(-1).ToUnixTimeMilliseconds();
        File.WriteAllText(Path.Combine(claudeDir, ".credentials.json"), new JsonObject { ["claudeAiOauth"] = live }.ToJsonString());
        var id = accounts.List(NOW).Single(a => a.IsCurrent).Id;

        var token = accounts.UsageTokenFor(id, NOW, NeverRenew);

        Assert.Null(token.AccessToken);
        Assert.Contains("Claude Code renews", token.Problem);
    }

    [Fact]
    public void AnExpiredSavedLoginIsRenewedAndSavedBeforeItIsUsed()
    {
        var id = AddExpiring("b", "b@example.com");
        var asked = new List<(string Refresh, string Scopes)>();

        var token = accounts.UsageTokenFor(id, NOW, (refresh, scopes) =>
        {
            asked.Add((refresh, scopes));
            return new TokenGrant("b-new", "b-new-refresh", 3600, null, null, null);
        });

        Assert.Equal("b-new", token.AccessToken);
        Assert.Equal([("b-token-refresh", "user:inference user:profile")], asked);
        Assert.Equal("b-new", accounts.UsageTokenFor(id, NOW, NeverRenew).AccessToken);
        Assert.True(accounts.Switch(id, NOW).IsDone);
        Assert.Equal("b-new-refresh", Live()["claudeAiOauth"]!["refreshToken"]!.GetValue<string>());
        Assert.Equal(["user:inference", "user:profile"], Live()["claudeAiOauth"]!["scopes"]!.AsArray().Select(scope => scope!.GetValue<string>()));
    }

    [Fact]
    public void AFailedRenewalLeavesTheSavedLoginAsItWas()
    {
        var id = AddExpiring("b", "b@example.com");

        var token = accounts.UsageTokenFor(id, NOW, (_, _) => new TokenGrant(null, null, 0, null, null, "could not renew its login: invalid_grant"));

        Assert.Equal("could not renew its login: invalid_grant", token.Problem);
        Assert.True(accounts.Switch(id, NOW).IsDone);
        Assert.Equal("b-token-refresh", Live()["claudeAiOauth"]!["refreshToken"]!.GetValue<string>());
    }

    [Fact]
    public void WithoutLeaveToRenewAnExpiredLoginIsOnlyReported()
    {
        var id = AddExpiring("b", "b@example.com");

        Assert.Contains("expired", accounts.UsageTokenFor(id, NOW, null).Problem);
    }
}
