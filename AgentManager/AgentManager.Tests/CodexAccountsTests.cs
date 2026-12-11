using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using AgentManager.Core.Accounts;

namespace AgentManager.Tests;

/// <summary>Switching OpenAI login: fake tokens in a scratch folder, and only the login may change.</summary>
public sealed class CodexAccountsTests : IDisposable
{
    private static readonly DateTimeOffset NOW = new(2026, 11, 4, 12, 0, 0, TimeSpan.Zero);

    private readonly string root = Path.Combine(Path.GetTempPath(), "am-codex-" + Guid.NewGuid().ToString("N"));

    private readonly string codexDir;

    private readonly string storeDir;

    private readonly CodexAccounts accounts;

    public CodexAccountsTests()
    {
        codexDir = Path.Combine(root, ".codex");
        storeDir = Path.Combine(root, "accounts", "codex");
        Directory.CreateDirectory(codexDir);
        accounts = new CodexAccounts(codexDir, storeDir);
        File.WriteAllText(Path.Combine(codexDir, "auth.json"), AuthJson("a@example.com", "plus", "user-a", "workspace-1", "a-refresh"));
    }

    public void Dispose()
    {
        Directory.Delete(root, recursive: true);
    }

    private static string Segment(JsonObject value)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string Jwt(string email, string plan, string user, string workspace)
    {
        var claims = new JsonObject
        {
            ["email"] = email,
            ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_plan_type"] = plan, ["chatgpt_user_id"] = user, ["chatgpt_account_id"] = workspace },
        };
        return Segment(new JsonObject { ["alg"] = "none" }) + "." + Segment(claims) + ".fake-signature";
    }

    private static string AuthJson(string email, string plan, string user, string workspace, string refresh)
    {
        var token = Jwt(email, plan, user, workspace);
        var auth = new JsonObject
        {
            ["auth_mode"] = "chatgpt",
            ["OPENAI_API_KEY"] = null,
            ["tokens"] = new JsonObject { ["id_token"] = token, ["access_token"] = token, ["refresh_token"] = refresh, ["account_id"] = workspace },
            ["last_refresh"] = "2026-11-04T10:00:00.000000000Z",
            ["unknown_future_key"] = "kept",
        };
        return auth.ToJsonString();
    }

    private string Live()
    {
        return File.ReadAllText(Path.Combine(codexDir, "auth.json"));
    }

    private string Add(string email, string user = "user-b", string workspace = "workspace-2")
    {
        var folder = accounts.NewLoginFolder();
        File.WriteAllText(Path.Combine(folder, "auth.json"), AuthJson(email, "pro", user, workspace, email + "-refresh"));
        Assert.Equal([email], accounts.TakeFinishedLogins(NOW).Select(login => login.Email).ToList());
        return accounts.List().Single(a => a.Email == email).Id;
    }

    private void WriteDaemonPid(Process process)
    {
        var folder = Path.Combine(codexDir, "app-server-daemon");
        Directory.CreateDirectory(folder);
        var pid = new JsonObject { ["pid"] = process.Id, ["processStartTime"] = process.StartTime.ToFileTimeUtc().ToString() };
        File.WriteAllText(Path.Combine(folder, "daemon.pid"), pid.ToJsonString());
    }

    [Fact]
    public void ListNamesTheCurrentLoginFromItsTokenClaimsAndSavesIt()
    {
        var account = Assert.Single(accounts.List());

        Assert.Equal("a@example.com", account.Email);
        Assert.Equal("Plus", account.Plan);
        Assert.True(account.IsCurrent);
        Assert.Single(Directory.GetFiles(storeDir, "*.account"));
    }

    [Fact]
    public void NothingAboutALoginIsReadableInTheStore()
    {
        accounts.List();

        var path = Directory.GetFiles(storeDir, "*.account").Single();
        var bytes = File.ReadAllText(path);
        Assert.DoesNotContain("a-refresh", bytes);
        Assert.DoesNotContain("a@example.com", bytes);
        Assert.DoesNotContain("user-a", path);
        Assert.DoesNotContain("workspace-1", path);
        Assert.DoesNotContain("example", path);
    }

    [Fact]
    public void SwitchReplacesTheLoginAndNothingElseInTheFolder()
    {
        var other = Path.Combine(codexDir, "config.toml");
        File.WriteAllText(other, "model = \"keep-me\"");
        var id = Add("b@example.com");

        var result = accounts.Switch(id);

        Assert.True(result.IsDone, result.How);
        Assert.Contains("b@example.com-refresh", Live());
        Assert.Contains("unknown_future_key", Live());
        Assert.Equal("model = \"keep-me\"", File.ReadAllText(other));
        Assert.Equal(["auth.json", "auth.lock", "config.toml"], Directory.GetFiles(codexDir).Select(file => Path.GetFileName(file)).Order().ToArray());
        Assert.Equal("b@example.com", accounts.List().Single(a => a.IsCurrent).Email);
    }

    [Fact]
    public void ASavedLoginIsTheFileExactlySoSwitchingBackRestoresEveryByte()
    {
        var firstBytes = Live().Replace("{", "{ ");
        File.WriteAllText(Path.Combine(codexDir, "auth.json"), firstBytes);
        var firstId = accounts.List().Single().Id;
        var secondId = Add("b@example.com");

        accounts.Switch(secondId);
        accounts.Switch(firstId);

        Assert.Equal(firstBytes, Live());
    }

    [Fact]
    public void TheAccountLeftIsSavedWithItsLatestTokens()
    {
        var firstId = accounts.List().Single().Id;
        var secondId = Add("b@example.com");
        File.WriteAllText(Path.Combine(codexDir, "auth.json"), AuthJson("a@example.com", "plus", "user-a", "workspace-1", "a-refresh-rotated"));

        accounts.Switch(secondId);
        var result = accounts.Switch(firstId);

        Assert.True(result.IsDone, result.How);
        Assert.Contains("a-refresh-rotated", Live());
    }

    [Fact]
    public void AddingAnAccountLeavesTheLiveLoginAlone()
    {
        Add("b@example.com");

        Assert.Contains("a-refresh", Live());
        Assert.Equal("a@example.com", accounts.List().Single(a => a.IsCurrent).Email);
    }

    [Fact]
    public void AnotherUserInTheSameWorkspaceIsAnotherAccount()
    {
        accounts.List();

        Add("c@example.com", "user-c", "workspace-1");

        Assert.Equal(2, accounts.List().Count);
    }

    [Fact]
    public void AnApiKeyLoginIsKeptSoItCanBeReturnedTo()
    {
        var keyLogin = new JsonObject { ["auth_mode"] = "apikey", ["OPENAI_API_KEY"] = "sk-fake-key" }.ToJsonString();
        File.WriteAllText(Path.Combine(codexDir, "auth.json"), keyLogin);
        var keyId = Assert.Single(accounts.List()).Id;
        var id = Add("b@example.com");

        accounts.Switch(id);
        accounts.Switch(keyId);

        Assert.Equal(keyLogin, Live());
        Assert.DoesNotContain("sk-fake-key", File.ReadAllText(Directory.GetFiles(storeDir, keyId + ".account").Single()));
    }

    [Fact]
    public void ALoginItCannotNameIsNeverReplaced()
    {
        var id = Add("b@example.com");
        File.WriteAllText(Path.Combine(codexDir, "auth.json"), "{ not json");

        Assert.False(accounts.Switch(id).IsDone);
        Assert.Equal("{ not json", Live());

        File.WriteAllText(Path.Combine(codexDir, "auth.json"), "{\"auth_mode\":\"something-new\"}");
        Assert.False(accounts.Switch(id).IsDone);
        Assert.Equal("{\"auth_mode\":\"something-new\"}", Live());
    }

    [Fact]
    public void AnUnknownAccountChangesNothing()
    {
        Assert.False(accounts.Switch("nobody").IsDone);
        Assert.Contains("a-refresh", Live());
    }

    [Fact]
    public void ANewMachineWithNoLoginCanTakeOne()
    {
        var id = Add("b@example.com");
        File.Delete(Path.Combine(codexDir, "auth.json"));

        Assert.True(accounts.Switch(id).IsDone);
        Assert.Contains("b@example.com-refresh", Live());
    }

    [Fact]
    public async Task AWriteInFlightHoldsTheSwitchBack()
    {
        var id = Add("b@example.com");
        using var held = new FileStream(Path.Combine(codexDir, "auth.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        held.Lock(0, long.MaxValue);

        var switching = Task.Run(() => accounts.Switch(id), TestContext.Current.CancellationToken);
        await Task.Delay(500, TestContext.Current.CancellationToken);
        Assert.False(switching.IsCompleted);
        Assert.Contains("a-refresh", Live());

        held.Unlock(0, long.MaxValue);
        Assert.True((await switching).IsDone);
        Assert.Contains("b@example.com-refresh", Live());
    }

    [Fact]
    public void TheLockIsReleasedAfterASwitch()
    {
        var id = Add("b@example.com");

        accounts.Switch(id);

        using var again = new FileStream(Path.Combine(codexDir, "auth.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        again.Lock(0, long.MaxValue);
    }

    [Fact]
    public void AnUnfinishedSignInIsLeftAlone()
    {
        var folder = accounts.NewLoginFolder();

        Assert.Empty(accounts.TakeFinishedLogins(NOW).Select(login => login.Email).ToList());
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void AnAbandonedSignInIsDeleted()
    {
        var folder = accounts.NewLoginFolder();

        Assert.Empty(accounts.TakeFinishedLogins(NOW.AddYears(1)));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void TheSignInFolderGoesOnceSavedAndItsScriptAPassLater()
    {
        var folder = accounts.NewLoginFolder();
        var script = accounts.WriteLoginScript(folder, "codex");
        File.WriteAllText(Path.Combine(folder, "auth.json"), AuthJson("b@example.com", "pro", "user-b", "workspace-2", "b-refresh"));

        Assert.Equal(["b@example.com"], accounts.TakeFinishedLogins(NOW).Select(login => login.Email).ToList());
        Assert.False(Directory.Exists(folder));
        Assert.True(File.Exists(script));

        Assert.Empty(accounts.TakeFinishedLogins(NOW).Select(login => login.Email).ToList());
        Assert.False(File.Exists(script));
    }

    [Fact]
    public void AHalfWrittenSignInWaits()
    {
        var folder = accounts.NewLoginFolder();
        File.WriteAllText(Path.Combine(folder, "auth.json"), "{ \"tokens\": ");

        Assert.Empty(accounts.TakeFinishedLogins(NOW).Select(login => login.Email).ToList());
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void TheScriptSignsInUnderItsOwnHomeAndLeavesAFailureReadable()
    {
        var folder = accounts.NewLoginFolder();

        var lines = File.ReadAllLines(accounts.WriteLoginScript(folder, "codex"));

        Assert.Contains($"set \"CODEX_HOME={folder}\"", lines);
        Assert.Equal("codex login && exit /b 0 || pause", lines[^1]);
    }

    [Fact]
    public void WithNoDaemonRunningNothingIsLeftBehind()
    {
        var id = Add("b@example.com");

        accounts.Switch(id);

        Assert.Null(accounts.DaemonStillOn());
    }

    [Fact]
    public void ARunningDaemonIsSaidToKeepTheOldLogin()
    {
        WriteDaemonPid(Process.GetCurrentProcess());
        var id = Add("b@example.com");

        accounts.Switch(id);

        Assert.Equal("a@example.com", accounts.DaemonStillOn());
        Assert.DoesNotContain("example", File.ReadAllText(Path.Combine(storeDir, "stale-daemon.txt")));
    }

    [Fact]
    public void ASecondSwitchStillNamesWhatTheDaemonHolds()
    {
        WriteDaemonPid(Process.GetCurrentProcess());
        var second = Add("b@example.com");
        var third = Add("c@example.com", "user-c", "workspace-3");

        accounts.Switch(second);
        accounts.Switch(third);

        Assert.Equal("a@example.com", accounts.DaemonStillOn());
    }

    [Fact]
    public void SwitchingBackToWhatTheDaemonHoldsClearsTheNote()
    {
        WriteDaemonPid(Process.GetCurrentProcess());
        var first = accounts.List().Single().Id;
        var second = Add("b@example.com");

        accounts.Switch(second);
        accounts.Switch(first);

        Assert.Null(accounts.DaemonStillOn());
    }

    [Fact]
    public void ARestartedDaemonIsNoLongerBehind()
    {
        WriteDaemonPid(Process.GetCurrentProcess());
        var id = Add("b@example.com");
        accounts.Switch(id);

        var pidFile = Path.Combine(codexDir, "app-server-daemon", "daemon.pid");
        var moved = new JsonObject { ["pid"] = Environment.ProcessId, ["processStartTime"] = (Process.GetCurrentProcess().StartTime.ToFileTimeUtc() + TimeSpan.TicksPerHour).ToString() };
        File.WriteAllText(pidFile, moved.ToJsonString());

        Assert.Null(accounts.DaemonStillOn());
    }

    [Fact]
    public void AUsageTokenComesWithItsWorkspace()
    {
        var id = accounts.List().Single().Id;

        var token = accounts.UsageTokenFor(id, NOW);

        Assert.NotNull(token.AccessToken);
        Assert.Equal("workspace-1", token.AccountId);
    }

    [Fact]
    public void AnExpiredTokenIsNeverSentAndNeverRenewedHere()
    {
        var claims = new JsonObject { ["email"] = "a@example.com", ["exp"] = NOW.AddMinutes(-1).ToUnixTimeSeconds(), ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_user_id"] = "user-a" } };
        var token = Segment(new JsonObject { ["alg"] = "none" }) + "." + Segment(claims) + ".fake-signature";
        var auth = new JsonObject { ["tokens"] = new JsonObject { ["id_token"] = token, ["access_token"] = token, ["refresh_token"] = "a-refresh", ["account_id"] = "workspace-1" } };
        File.WriteAllText(Path.Combine(codexDir, "auth.json"), auth.ToJsonString());
        var id = accounts.List().Single().Id;
        var before = Live();

        var answer = accounts.UsageTokenFor(id, NOW);

        Assert.Null(answer.AccessToken);
        Assert.Contains("Codex renews it", answer.Problem);
        Assert.Equal(before, Live());
    }
}
