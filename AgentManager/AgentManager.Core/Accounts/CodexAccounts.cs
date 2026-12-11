using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentManager.Core.Diagnostics;
using AgentManager.Core.Windows;

namespace AgentManager.Core.Accounts;

/// <summary>One OpenAI login the manager can switch to. Holds no secret.</summary>
public sealed record CodexAccount(string Id, string Email, string Plan, bool IsCurrent);

/// <summary>Whose login running Codex is really on: the daemon's, when one runs. <see cref="Since"/> is when it started; nothing it reports from before then is about this login.</summary>
public sealed record CodexRunning(string? Id, DateTimeOffset? Since, string? DaemonStart);

/// <summary>
/// The OpenAI logins on this machine. Codex keeps one login, the whole of <c>auth.json</c> in its home folder, so a saved login is
/// that file's exact bytes, DPAPI-protected, and a switch replaces that file and nothing else. A running Codex does not reread the
/// file: every window talks to one app-server daemon, which keeps the login it loaded until it restarts, so new windows stay on the
/// old account too. A switch by hand leaves the daemon alone and says so, because a restart interrupts running work; only
/// <see cref="AccountGuard"/> restarts it, when the account it holds has run out.
/// </summary>
public sealed class CodexAccounts
{
    public const string LOGIN_FOLDER_PREFIX = "login-";

    private const string AUTH_FILE = "auth.json";

    /// <summary>The lock Codex takes around a write to the login, with LockFileEx. Held for a switch, so a refresh in flight cannot write over the new login.</summary>
    private const string AUTH_LOCK = "auth.lock";

    private const string DAEMON_PID_FILE = "daemon.pid";

    private const string DAEMON_FOLDER = "app-server-daemon";

    private const string SAVED_EXTENSION = ".account";

    /// <summary>Which daemon was running at a switch, and the login it holds. Only a start time and a hash: nothing a reader could use.</summary>
    private const string STALE_DAEMON_FILE = "stale-daemon.txt";

    private const string AUTH_CLAIMS = "https://api.openai.com/auth";

    private const string PROFILE_CLAIMS = "https://api.openai.com/profile";

    private const int ID_LENGTH = 32;

    private const int WRITE_ATTEMPTS = 20;

    private static readonly TimeSpan LOCK_WAIT = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan RETRY_DELAY = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan ABANDONED_LOGIN = TimeSpan.FromDays(1);

    /// <summary>A token this close to its end is not sent: it would be refused on the way.</summary>
    private static readonly TimeSpan TOKEN_MARGIN = TimeSpan.FromMinutes(2);

    /// <summary>A sign-in's shell may not be up yet when its folder is first looked at.</summary>
    private static readonly TimeSpan SIGN_IN_START_GRACE = TimeSpan.FromSeconds(15);

    private readonly string codexDir;

    private readonly string storeDir;

    private readonly object gate = new();

    private readonly HashSet<string> takenLogins = [];

    private readonly Func<string, bool> isSignInRunning;

    /// <param name="isSignInRunning">Whether a sign-in script's window is still open, given the script's path.</param>
    public CodexAccounts(string codexDir, string storeDir, Func<string, bool>? isSignInRunning = null)
    {
        this.codexDir = codexDir;
        this.storeDir = storeDir;
        this.isSignInRunning = isSignInRunning ?? (_ => true);
    }

    public string Home => codexDir;

    private string AuthPath => Path.Combine(codexDir, AUTH_FILE);

    private string StaleDaemonPath => Path.Combine(storeDir, STALE_DAEMON_FILE);

    /// <summary>Every login: the current one first, then the saved ones by email. Saves the current one, so it is there to come back to.</summary>
    public IReadOnlyList<CodexAccount> List()
    {
        lock (gate)
        {
            var currentId = SaveCurrent();
            var accounts = new List<CodexAccount>();
            foreach (var path in SavedPaths())
            {
                var identity = Identify(ReadSaved(path));
                if (identity is not null)
                {
                    accounts.Add(new CodexAccount(identity.Id, identity.Email, identity.Plan, identity.Id == currentId));
                }
            }

            return [.. accounts.OrderByDescending(a => a.IsCurrent).ThenBy(a => a.Email, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>
    /// A token to read an account's usage with, from its saved copy (the live one is saved on every <see cref="List"/>). Never renewed
    /// here: OpenAI rotates the refresh token, and the running daemon may still hold the same one, so a renewal here could log it out.
    /// </summary>
    public UsageToken UsageTokenFor(string id, DateTimeOffset now)
    {
        lock (gate)
        {
            var bytes = ReadSavedBytes(SavedPath(id));
            JsonNode? auth;
            try
            {
                auth = bytes is null ? null : JsonNode.Parse(bytes);
            }
            catch (JsonException)
            {
                auth = null;
            }

            var tokens = auth?["tokens"];
            var access = Text(tokens?["access_token"]);
            if (access is null)
            {
                return UsageToken.Missing(Text(auth?["OPENAI_API_KEY"]) is null ? "no login is saved for it" : "an API key login has no plan limits to read");
            }

            var expires = ClaimsOf(access)?["exp"] is JsonValue exp && exp.TryGetValue<long>(out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : (DateTimeOffset?)null;
            if (expires is { } end && end - TOKEN_MARGIN <= now)
            {
                return UsageToken.Missing("its token has expired; Codex renews it the next time it runs on this account");
            }

            return new UsageToken(access, Text(tokens?["account_id"]), null);
        }
    }

    /// <summary>Whose login the running daemon still holds, when a switch has left it behind; null once it has restarted or holds the current one.</summary>
    public string? DaemonStillOn()
    {
        lock (gate)
        {
            var stale = ReadStaleDaemon();
            if (stale is null || stale.Value.Started != RunningDaemon())
            {
                return null;
            }

            return Identify(ReadSaved(SavedPath(stale.Value.Id)))?.Email ?? "the previous account";
        }
    }

    public CodexRunning WhoIsRunning()
    {
        lock (gate)
        {
            var started = RunningDaemon();
            var since = long.TryParse(started, out var fileTime) ? DateTimeOffset.FromFileTime(fileTime) : (DateTimeOffset?)null;
            var id = started is not null && ReadStaleDaemon() is { } stale && stale.Started == started ? stale.Id : SaveCurrent();
            return new CodexRunning(id, since, started);
        }
    }

    public AccountResult Switch(string id)
    {
        lock (gate)
        {
            var targetBytes = ReadSavedBytes(SavedPath(id));
            var target = targetBytes is null ? null : Identify(targetBytes);
            if (targetBytes is null || target is null)
            {
                return new AccountResult(false, "that account is not saved here");
            }

            using var authLock = TakeLock();
            if (authLock is null)
            {
                return new AccountResult(false, "Codex is saving its login; try again in a moment");
            }

            string? leftId;
            try
            {
                var live = ReadLive();
                var left = live is null ? null : Identify(live);
                if (live is not null && left is null)
                {
                    return new AccountResult(false, "could not read Codex's login, nothing was changed");
                }

                leftId = left is null ? null : Save(live!, left.Id);
                if (leftId == id)
                {
                    return new AccountResult(true, $"already on {target.Email}");
                }

                WriteAtomically(AuthPath, targetBytes);
                RememberDaemon(leftId, id);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
            {
                AppLog.Error("accounts", "codex switch failed", exception);
                return new AccountResult(false, "could not write the login: " + exception.Message);
            }

            AppLog.Info("accounts", $"codex switched to {target.Email}");
            return new AccountResult(true, $"now on {target.Email}");
        }
    }

    /// <summary>A new home folder for one <c>codex login</c>, so adding an account changes nothing until the user switches to it.</summary>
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

                var bytes = ReadBytes(Path.Combine(folder, AUTH_FILE));
                var identity = bytes is null ? null : Identify(bytes);
                var age = now - new DateTimeOffset(Directory.GetCreationTimeUtc(folder), TimeSpan.Zero);
                if (bytes is not null && identity is not null)
                {
                    var wasSaved = File.Exists(SavedPath(identity.Id));
                    Save(bytes, identity.Id);
                    takenLogins.Add(folder);
                    ended.Add(new SignInResult(wasSaved ? SignInEnd.AlreadySaved : SignInEnd.Added, identity.Email));
                    AppLog.Info("accounts", $"OpenAI sign-in finished: {identity.Email}, {(wasSaved ? "already saved, so nothing new" : "saved as a new account")}");
                    DeleteQuietly(folder);
                }
                else if (age > SIGN_IN_START_GRACE && !isSignInRunning(folder + ".cmd"))
                {
                    ended.Add(new SignInResult(bytes is null ? SignInEnd.WindowClosed : SignInEnd.Unreadable));
                    AppLog.Warn("accounts", $"OpenAI sign-in {Path.GetFileName(folder)}: its window closed with {(bytes is null ? "no login" : "a login this code cannot name")}, so nothing was added");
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

    /// <summary>The batch file that runs one sign-in. A sign-in that worked closes its window; a failure pauses, so it can be read.</summary>
    public string WriteLoginScript(string folder, string codexCommand)
    {
        var path = folder + ".cmd";
        var lines = new[]
        {
            "@echo off",
            $"set \"CODEX_HOME={folder}\"",
            "echo Sign in with the account to add. If the browser opens on the wrong one, log out on that page first.",
            $"{codexCommand} login && exit /b 0 || pause",
        };
        File.WriteAllLines(path, lines, Encoding.ASCII);
        return path;
    }

    private sealed record Identity(string Id, string Email, string Plan);

    private static Identity? Identify(byte[] authBytes)
    {
        JsonNode? auth;
        try
        {
            auth = JsonNode.Parse(authBytes);
        }
        catch (JsonException)
        {
            return null;
        }

        var tokens = auth?["tokens"];
        var claims = ClaimsOf(Text(tokens?["id_token"])) ?? ClaimsOf(Text(tokens?["access_token"]));
        if (claims is not null && Text(tokens?["refresh_token"]) is not null)
        {
            var login = claims[AUTH_CLAIMS];
            var user = Text(login?["chatgpt_user_id"]) ?? Text(login?["user_id"]) ?? Text(claims["sub"]);
            var workspace = Text(tokens?["account_id"]) ?? Text(login?["chatgpt_account_id"]);
            if (user is not null)
            {
                var email = Text(claims["email"]) ?? Text(claims[PROFILE_CLAIMS]?["email"]) ?? "unknown";
                return new Identity(HashOf("chatgpt", user, workspace ?? ""), email, PlanName(Text(login?["chatgpt_plan_type"])));
            }
        }

        var key = Text(auth?["OPENAI_API_KEY"]);
        return key is null ? null : new Identity(HashOf("apikey", key), "API key", "");
    }

    /// <summary>The payload of a JWT, read and never checked: Codex and its servers judge the token, and this only names whose it is.</summary>
    private static JsonNode? ClaimsOf(string? token)
    {
        var parts = token?.Split('.');
        if (parts is null || parts.Length < 2)
        {
            return null;
        }

        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            return JsonNode.Parse(Convert.FromBase64String(payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=')));
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return null;
        }
    }

    /// <summary>"self_serve_business_prolite" reads "Self serve business prolite".</summary>
    public static string PlanName(string? plan)
    {
        if (string.IsNullOrEmpty(plan))
        {
            return "";
        }

        var words = plan.Replace('_', ' ');
        return char.ToUpperInvariant(words[0]) + words[1..];
    }

    /// <summary>A hash names the saved file, because the file's name is the one thing about a login that is not protected.</summary>
    private static string HashOf(params string[] parts)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts)));
        return Convert.ToHexStringLower(hash)[..ID_LENGTH];
    }

    private static string? Text(JsonNode? node)
    {
        return node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;
    }

    /// <summary>Saves the live login under its own id and returns that id, or null when nobody is logged in or the file cannot be named.</summary>
    private string? SaveCurrent()
    {
        var live = ReadLive();
        var identity = live is null ? null : Identify(live);
        return identity is null ? null : Save(live!, identity.Id);
    }

    private string Save(byte[] authBytes, string id)
    {
        Directory.CreateDirectory(storeDir);
        var protectedBytes = ProtectedData.Protect(authBytes, null, DataProtectionScope.CurrentUser);
        var path = SavedPath(id);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, protectedBytes);
        File.Move(temporary, path, overwrite: true);
        return id;
    }

    private IEnumerable<string> SavedPaths()
    {
        return Directory.Exists(storeDir) ? Directory.GetFiles(storeDir, "*" + SAVED_EXTENSION) : [];
    }

    private string SavedPath(string id)
    {
        return Path.Combine(storeDir, id + SAVED_EXTENSION);
    }

    private static byte[] ReadSaved(string path)
    {
        return ReadSavedBytes(path) ?? [];
    }

    private static byte[]? ReadSavedBytes(string path)
    {
        try
        {
            return File.Exists(path) ? ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            AppLog.Error("accounts", "could not read a saved codex account", exception);
            return null;
        }
    }

    private byte[]? ReadLive()
    {
        return ReadBytes(AuthPath);
    }

    private static byte[]? ReadBytes(string path)
    {
        for (var attempt = 0; attempt < WRITE_ATTEMPTS; attempt++)
        {
            try
            {
                return File.Exists(path) ? File.ReadAllBytes(path) : null;
            }
            catch (IOException)
            {
                Thread.Sleep(RETRY_DELAY);
            }
        }

        throw new IOException("could not read " + Path.GetFileName(path));
    }

    private static void WriteAtomically(string path, byte[] content)
    {
        var temporary = path + ".manager-" + Environment.ProcessId + ".tmp";
        File.WriteAllBytes(temporary, content);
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

    /// <summary>Codex's own lock, with the same call. A lock nobody else takes is harmless, and its file is created the way Codex creates it, empty.</summary>
    private FileStream? TakeLock()
    {
        Directory.CreateDirectory(codexDir);
        var deadline = DateTimeOffset.UtcNow + LOCK_WAIT;
        while (true)
        {
            FileStream? stream = null;
            try
            {
                stream = new FileStream(Path.Combine(codexDir, AUTH_LOCK), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                stream.Lock(0, long.MaxValue);
                return stream;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                stream?.Dispose();
                if (DateTimeOffset.UtcNow > deadline)
                {
                    return null;
                }

                Thread.Sleep(RETRY_DELAY);
            }
        }
    }

    /// <summary>The running daemon's start time, which names this run of it; a restart changes it. Null when no daemon runs.</summary>
    private string? RunningDaemon()
    {
        try
        {
            var path = Path.Combine(codexDir, DAEMON_FOLDER, DAEMON_PID_FILE);
            var pidFile = File.Exists(path) ? JsonNode.Parse(File.ReadAllBytes(path)) : null;
            var started = Text(pidFile?["processStartTime"]);
            if (pidFile?["pid"] is not JsonValue pidValue || !pidValue.TryGetValue<int>(out var pid) || !long.TryParse(started, out var startTime))
            {
                return null;
            }

            return ProcessTable.Capture().IsAlive(pid, startTime) ? started : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>What the running daemon holds is the login it was left on: a second switch keeps the first answer, and switching back to it clears the note.</summary>
    private void RememberDaemon(string? leftId, string newId)
    {
        var daemon = RunningDaemon();
        var known = ReadStaleDaemon();
        var holds = known is { } stale && stale.Started == daemon ? stale.Id : leftId;
        if (daemon is null || holds is null || holds == newId)
        {
            File.Delete(StaleDaemonPath);
            return;
        }

        File.WriteAllText(StaleDaemonPath, daemon + "\n" + holds);
    }

    private (string Started, string Id)? ReadStaleDaemon()
    {
        try
        {
            var lines = File.Exists(StaleDaemonPath) ? File.ReadAllLines(StaleDaemonPath) : [];
            return lines.Length == 2 ? (lines[0], lines[1]) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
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
            AppLog.Error("accounts", "could not delete a codex sign-in folder", exception);
        }
    }

    /// <summary>A script outlives its folder by one pass: cmd rereads the file when what it ran ends, and with the file gone it fails, which keeps the window open.</summary>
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
                AppLog.Error("accounts", "could not delete a codex sign-in script", exception);
            }
        }
    }
}
