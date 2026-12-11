using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentManager.Core.Diagnostics;

namespace AgentManager.Core.Accounts;

/// <summary>One Claude login the manager can switch to. Holds no secret.</summary>
public sealed record ClaudeAccount(string Id, string Email, string Plan, bool IsCurrent, bool NeedsLogin);

public sealed record AccountResult(bool IsDone, string How);

public enum SignInEnd
{
    Added,

    /// <summary>The sign-in came back as an account already saved, usually because the browser was logged in to it. Nothing new, and the user has to be told so.</summary>
    AlreadySaved,

    Unreadable,

    WindowClosed,
}

public sealed record SignInResult(SignInEnd End, string Email = "");

/// <summary>
/// The Claude logins on this machine. Claude Code keeps one login: <c>claudeAiOauth</c> in <c>.credentials.json</c> (the tokens)
/// and <c>oauthAccount</c> in <c>.claude.json</c> (who they belong to). A running Claude rereads that login when the credentials
/// file's time changes, so a switch moves every running agent with no restart. Each saved login is one DPAPI-protected file in
/// the manager's own folder, readable only by this Windows user. Only those two keys are ever replaced: <c>mcpOAuth</c> in the
/// same file holds the MCP servers' logins, which belong to this machine and not to an account.
/// </summary>
public sealed class ClaudeAccounts
{
    public const string LOGIN_FOLDER_PREFIX = "login-";

    private const string TOKENS_KEY = "claudeAiOauth";

    private const string ACCOUNT_KEY = "oauthAccount";

    private const string USAGE_CACHE_KEY = "cachedUsageUtilization";

    private const string CREDENTIALS_FILE = ".credentials.json";

    private const string CONFIG_FILE = ".claude.json";

    private const string SAVED_EXTENSION = ".account";

    /// <summary>The lock a running Claude takes around a token refresh. Held for a switch, so a refresh in flight cannot write the old account's tokens over the new ones.</summary>
    private const string REFRESH_LOCK = ".oauth_refresh.lock";

    /// <summary>A sign-in's shell may not be up yet when its folder is first looked at.</summary>
    private static readonly TimeSpan SIGN_IN_START_GRACE = TimeSpan.FromSeconds(15);

    /// <summary>Claude Code treats an older refresh lock as abandoned; the same age here.</summary>
    private static readonly TimeSpan LOCK_STALE = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan LOCK_WAIT = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan RETRY_DELAY = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan ABANDONED_LOGIN = TimeSpan.FromDays(1);

    /// <summary>A token this close to its end is renewed first rather than sent and refused on the way.</summary>
    private static readonly TimeSpan TOKEN_MARGIN = TimeSpan.FromMinutes(2);

    private const int WRITE_ATTEMPTS = 20;

    private static readonly JsonSerializerOptions INDENTED = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string claudeDir;

    private readonly string configPath;

    private readonly string storeDir;

    private readonly object gate = new();

    /// <summary>A sign-in's folder stays until the Claude that wrote it lets go, and it is reported once, not on every retry of the delete.</summary>
    private readonly HashSet<string> takenLogins = [];

    private readonly Action<string> endSignIn;

    private readonly Func<string, bool> isSignInRunning;

    /// <param name="endSignIn">
    /// Ends the Claude a sign-in script started, given the script's path. A Claude left running in the sign-in's folder would one day
    /// refresh its token, which rotates it and kills the copy saved here.
    /// </param>
    /// <param name="isSignInRunning">Whether a sign-in script's window is still open, given the script's path.</param>
    public ClaudeAccounts(string claudeDir, string configPath, string storeDir, Action<string>? endSignIn = null, Func<string, bool>? isSignInRunning = null)
    {
        this.claudeDir = claudeDir;
        this.configPath = configPath;
        this.storeDir = storeDir;
        this.endSignIn = endSignIn ?? (_ => { });
        this.isSignInRunning = isSignInRunning ?? (_ => true);
    }

    /// <summary>Where Claude Code keeps its global config: inside a redirected config folder, else beside the home folder's <c>.claude</c>.</summary>
    public static string ConfigPathFor(string claudeDir)
    {
        var inFolder = Path.Combine(claudeDir, CONFIG_FILE);
        if (File.Exists(inFolder))
        {
            return inFolder;
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), CONFIG_FILE);
    }

    private string CredentialsPath => Path.Combine(claudeDir, CREDENTIALS_FILE);

    /// <summary>Every login: the current one first, then the saved ones by email. Saves the current one, so it is there to come back to.</summary>
    public IReadOnlyList<ClaudeAccount> List(DateTimeOffset now)
    {
        lock (gate)
        {
            var currentId = SaveCurrent();
            var accounts = new List<ClaudeAccount>();
            foreach (var path in SavedPaths())
            {
                var saved = ReadSaved(path);
                if (saved is null)
                {
                    continue;
                }

                accounts.Add(Describe(saved, Path.GetFileNameWithoutExtension(path) == currentId, now));
            }

            return [.. accounts.OrderByDescending(a => a.IsCurrent).ThenBy(a => a.Email, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>Who the current login belongs to, read without touching the saved logins.</summary>
    public string? CurrentEmail()
    {
        return Text(ReadJson(configPath)?[ACCOUNT_KEY]?["emailAddress"]);
    }

    /// <summary>What Claude Code last fetched for <c>/usage</c>. It names its own account, so it is good whoever is logged in now.</summary>
    public Model.UsageReading? CachedUsage()
    {
        return UsageLines.ClaudeCache(ReadJson(configPath)?[USAGE_CACHE_KEY]);
    }

    /// <summary>
    /// A token to read an account's usage with. The live login is Claude Code's, so it is only read, never renewed here. A saved login
    /// lives nowhere but this store, so an expired one is renewed when <paramref name="renew"/> is given: the refresh token rotates, so the
    /// new tokens are saved under the same lock as a switch, before anything uses them, and a switch can never copy out the old ones.
    /// </summary>
    public UsageToken UsageTokenFor(string id, DateTimeOffset now, Func<string, string, TokenGrant>? renew)
    {
        lock (gate)
        {
            var liveAccount = ReadJson(configPath)?[ACCOUNT_KEY];
            var isLive = liveAccount?["accountUuid"] is not null && IdOf(liveAccount) == id;
            var saved = isLive ? null : ReadSaved(SavedPath(id));
            var tokens = isLive ? ReadJson(CredentialsPath)?[TOKENS_KEY] : saved?[TOKENS_KEY];
            var access = Text(tokens?["accessToken"]);
            if (tokens is null || access is null)
            {
                return UsageToken.Missing("no login is saved for it");
            }

            var expiresAt = Number(tokens["expiresAt"]);
            var isValid = expiresAt is not { } milliseconds || DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) - TOKEN_MARGIN > now;
            if (isValid)
            {
                return new UsageToken(access, null, null);
            }

            if (isLive)
            {
                return UsageToken.Missing("Claude Code renews this login when an agent next runs on it");
            }

            if (Describe(saved!, false, now).NeedsLogin)
            {
                return UsageToken.Missing("its login has expired: add it again from the account menu");
            }

            var refresh = Text(tokens["refreshToken"]);
            if (renew is null || refresh is null)
            {
                return UsageToken.Missing("its token has expired; the manager renews it while it runs");
            }

            var scopes = tokens["scopes"] is JsonArray list ? string.Join(' ', list.Select(Text).OfType<string>()) : "";
            var grant = renew(refresh, scopes);
            if (grant.AccessToken is null)
            {
                return UsageToken.Missing(grant.Problem ?? "could not renew its login");
            }

            tokens["accessToken"] = grant.AccessToken;
            tokens["refreshToken"] = grant.RefreshToken ?? refresh;
            tokens["expiresAt"] = now.AddSeconds(grant.ExpiresInSeconds).ToUnixTimeMilliseconds();
            if (grant.RefreshExpiresInSeconds is { } refreshSeconds)
            {
                tokens["refreshTokenExpiresAt"] = now.AddSeconds(refreshSeconds).ToUnixTimeMilliseconds();
            }

            if (grant.Scope is { Length: > 0 } granted)
            {
                tokens["scopes"] = new JsonArray([.. granted.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(scope => (JsonNode)scope)]);
            }

            var email = Text(saved![ACCOUNT_KEY]?["emailAddress"]) ?? id;
            try
            {
                Save(tokens, saved[ACCOUNT_KEY]!);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
            {
                AppLog.Error("accounts", $"renewed the saved Claude login of {email} but could not save it, so it has to be added again", exception);
                return UsageToken.Missing("its renewed login could not be saved: add it again");
            }

            AppLog.Info("accounts", $"renewed the saved Claude login of {email} to read its usage");
            return new UsageToken(grant.AccessToken, null, null);
        }
    }

    public AccountResult Switch(string id, DateTimeOffset now)
    {
        lock (gate)
        {
            var target = ReadSaved(SavedPath(id));
            if (target is null)
            {
                return new AccountResult(false, "that account is not saved here");
            }

            var described = Describe(target, false, now);
            if (described.NeedsLogin)
            {
                return new AccountResult(false, $"{described.Email}: its login has expired, add it again");
            }

            var lockPath = Path.Combine(claudeDir, REFRESH_LOCK);
            if (!TakeLock(lockPath))
            {
                return new AccountResult(false, "a Claude is refreshing its login; try again in a moment");
            }

            try
            {
                var credentials = ReadJson(CredentialsPath);
                var isUnreadable = (credentials is null && File.Exists(CredentialsPath)) || (ReadJson(configPath) is null && File.Exists(configPath));
                if (isUnreadable)
                {
                    return new AccountResult(false, "could not read Claude's login files, nothing was changed");
                }

                var currentId = SaveCurrent();
                if (currentId == id)
                {
                    return new AccountResult(true, $"already on {described.Email}");
                }

                credentials ??= new JsonObject();
                credentials[TOKENS_KEY] = target[TOKENS_KEY]?.DeepClone();
                WriteAtomically(CredentialsPath, credentials);
                WriteAccount(target[ACCOUNT_KEY]);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                AppLog.Error("accounts", "switch failed", exception);
                return new AccountResult(false, "could not write the login: " + exception.Message);
            }
            finally
            {
                ReleaseLock(lockPath);
            }

            AppLog.Info("accounts", $"switched to {described.Email}");
            return new AccountResult(true, $"now on {described.Email}");
        }
    }

    /// <summary>
    /// A new folder for one <c>claude auth login</c>. Pointing Claude at its own config folder keeps the sign-in away from the live
    /// login, so adding an account changes nothing until the user switches to it.
    /// </summary>
    public string NewLoginFolder()
    {
        var folder = Path.Combine(storeDir, LOGIN_FOLDER_PREFIX + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>Saves any sign-in that has finished, deletes its plain-text folder, and says how each one that is over ended.</summary>
    public IReadOnlyList<SignInResult> TakeFinishedLogins(DateTimeOffset now)
    {
        lock (gate)
        {
            if (!Directory.Exists(storeDir))
            {
                return [];
            }

            DeleteFinishedScripts();
            var ended = new List<SignInResult>();
            foreach (var folder in Directory.GetDirectories(storeDir, LOGIN_FOLDER_PREFIX + "*"))
            {
                if (takenLogins.Contains(folder))
                {
                    DeleteQuietly(folder);
                    continue;
                }

                var tokens = ReadJson(Path.Combine(folder, CREDENTIALS_FILE))?[TOKENS_KEY];
                var account = ReadJson(Path.Combine(folder, CONFIG_FILE))?[ACCOUNT_KEY];
                var isSignedIn = tokens?["accessToken"] is not null && tokens["refreshToken"] is not null && account?["accountUuid"] is not null;
                var age = now - new DateTimeOffset(Directory.GetCreationTimeUtc(folder), TimeSpan.Zero);
                if (isSignedIn)
                {
                    var email = Text(account!["emailAddress"]) ?? "account";
                    var wasSaved = File.Exists(SavedPath(IdOf(account!)));
                    Save(tokens!, account!);
                    takenLogins.Add(folder);
                    ended.Add(new SignInResult(wasSaved ? SignInEnd.AlreadySaved : SignInEnd.Added, email));
                    AppLog.Info("accounts", $"Claude sign-in finished: {email}, {(wasSaved ? "already saved, so nothing new" : "saved as a new account")}");
                    endSignIn(folder + ".cmd");
                    DeleteQuietly(folder);
                }
                else if (age > SIGN_IN_START_GRACE && !isSignInRunning(folder + ".cmd"))
                {
                    ended.Add(new SignInResult(SignInEnd.WindowClosed));
                    AppLog.Warn("accounts", $"Claude sign-in {Path.GetFileName(folder)}: its window closed with no login, so nothing was added");
                    DeleteQuietly(folder);
                }
                else if (age > ABANDONED_LOGIN)
                {
                    DeleteQuietly(folder);
                }
            }

            return ended;
        }
    }

    /// <summary>
    /// The batch file that runs one sign-in. A file, because a set and a quoted path do not survive Windows Terminal's and cmd's quoting
    /// on one command line. It runs the interactive Claude, not <c>claude auth login</c>, whose prompt reads with the console's echo off:
    /// a paste shows nothing, Enter on nothing prints the same "Invalid code" as a wrong code, and it never says which it got. The manager
    /// ends this Claude once it has the login, and the clean exit is what lets Windows Terminal close the window.
    /// </summary>
    public string WriteLoginScript(string folder, string claudeCommand)
    {
        var path = folder + ".cmd";
        var lines = new[]
        {
            "@echo off",
            $"set \"CLAUDE_CONFIG_DIR={folder}\"",
            $"{claudeCommand} & exit /b 0",
        };
        File.WriteAllLines(path, lines, Encoding.ASCII);
        return path;
    }

    /// <summary>Saves the live login under its own id and returns that id, or null when nobody is logged in.</summary>
    private string? SaveCurrent()
    {
        var tokens = ReadJson(CredentialsPath)?[TOKENS_KEY];
        var account = ReadJson(configPath)?[ACCOUNT_KEY];
        if (tokens?["accessToken"] is null || account?["accountUuid"] is null)
        {
            return null;
        }

        return Save(tokens, account);
    }

    private string Save(JsonNode tokens, JsonNode account)
    {
        Directory.CreateDirectory(storeDir);
        var id = IdOf(account);
        var saved = new JsonObject { [TOKENS_KEY] = tokens.DeepClone(), [ACCOUNT_KEY] = account.DeepClone() };
        var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(saved.ToJsonString()), null, DataProtectionScope.CurrentUser);
        var path = SavedPath(id);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, protectedBytes);
        File.Move(temporary, path, overwrite: true);
        return id;
    }

    private static string IdOf(JsonNode account)
    {
        var parts = new[] { Text(account["accountUuid"]), Text(account["organizationUuid"]) };
        var joined = string.Join('_', parts.Where(p => !string.IsNullOrEmpty(p)));
        return new string([.. joined.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')]);
    }

    private static ClaudeAccount Describe(JsonNode saved, bool isCurrent, DateTimeOffset now)
    {
        var account = saved[ACCOUNT_KEY];
        var tokens = saved[TOKENS_KEY];
        var plan = Text(account?["planDisplayName"]) ?? Text(tokens?["subscriptionType"]) ?? "";
        var expiresAt = Number(tokens?["refreshTokenExpiresAt"]);
        var hasExpired = expiresAt is { } milliseconds && DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) <= now;
        return new ClaudeAccount(IdOf(account!), Text(account?["emailAddress"]) ?? "unknown", plan, isCurrent, hasExpired && !isCurrent);
    }

    private static string? Text(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;
    }

    private static long? Number(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;
    }

    private IEnumerable<string> SavedPaths()
    {
        return Directory.Exists(storeDir) ? Directory.GetFiles(storeDir, "*" + SAVED_EXTENSION) : [];
    }

    private string SavedPath(string id)
    {
        return Path.Combine(storeDir, id + SAVED_EXTENSION);
    }

    private static JsonNode? ReadSaved(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            return JsonNode.Parse(bytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            AppLog.Error("accounts", "could not read a saved account", exception);
            return null;
        }
    }

    private static JsonNode? ReadJson(string path)
    {
        for (var attempt = 0; attempt < WRITE_ATTEMPTS; attempt++)
        {
            try
            {
                return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null;
            }
            catch (IOException)
            {
                Thread.Sleep(RETRY_DELAY);
            }
            catch (JsonException)
            {
                // Claude replaces these files whole, so a bad parse is a read that caught a write.
                Thread.Sleep(RETRY_DELAY);
            }
        }

        return null;
    }

    /// <summary>
    /// Running Claudes rewrite <c>.claude.json</c> every few seconds, each merging its change into what is on disk, so only the one key
    /// is replaced, on the newest copy, and checked afterwards in case a rewrite that had already read the file put the old one back.
    /// </summary>
    private void WriteAccount(JsonNode? account)
    {
        var wanted = Text(account?["accountUuid"]);
        for (var attempt = 0; attempt < WRITE_ATTEMPTS; attempt++)
        {
            var config = ReadJson(configPath);
            if (config is null && File.Exists(configPath))
            {
                throw new IOException("could not read " + CONFIG_FILE);
            }

            config ??= new JsonObject();
            config[ACCOUNT_KEY] = account?.DeepClone();
            WriteAtomically(configPath, config);
            Thread.Sleep(RETRY_DELAY);
            if (Text(ReadJson(configPath)?[ACCOUNT_KEY]?["accountUuid"]) == wanted)
            {
                return;
            }
        }

        throw new IOException("the account details kept being overwritten");
    }

    private static void WriteAtomically(string path, JsonNode content)
    {
        var temporary = path + ".manager-" + Environment.ProcessId + ".tmp";
        File.WriteAllText(temporary, content.ToJsonString(INDENTED), new UTF8Encoding(false));
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temporary, path, overwrite: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && attempt < WRITE_ATTEMPTS)
            {
                Thread.Sleep(RETRY_DELAY);
            }
        }
    }

    /// <summary>A rename, because creating a folder that already exists succeeds, and only a rename fails when someone else got there first.</summary>
    private static bool TakeLock(string path)
    {
        var claim = path + ".manager-" + Environment.ProcessId;
        var deadline = DateTimeOffset.UtcNow + LOCK_WAIT;
        Directory.CreateDirectory(claim);
        while (true)
        {
            var isAbandoned = Directory.Exists(path) && DateTimeOffset.UtcNow - Directory.GetLastWriteTimeUtc(path) > LOCK_STALE;
            if (isAbandoned)
            {
                ReleaseLock(path);
            }

            try
            {
                Directory.Move(claim, path);
                Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (DateTimeOffset.UtcNow > deadline)
                {
                    ReleaseLock(claim);
                    return false;
                }

                Thread.Sleep(RETRY_DELAY);
            }
        }
    }

    private static void ReleaseLock(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("accounts", "could not release the refresh lock", exception);
        }
    }

    private static void DeleteQuietly(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("accounts", "could not delete a sign-in folder", exception);
        }
    }

    /// <summary>
    /// A script outlives its folder by one pass: cmd rereads the file when what it ran ends, and with the file gone it fails with
    /// "The batch file cannot be found", exit code 1, which keeps the window open. It holds nothing but the folder's path.
    /// </summary>
    private void DeleteFinishedScripts()
    {
        foreach (var script in Directory.GetFiles(storeDir, LOGIN_FOLDER_PREFIX + "*.cmd"))
        {
            try
            {
                if (!Directory.Exists(Path.ChangeExtension(script, null)))
                {
                    File.Delete(script);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                AppLog.Error("accounts", "could not delete a sign-in script", exception);
            }
        }
    }
}
