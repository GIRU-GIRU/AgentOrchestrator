using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator;

/// <summary>
/// The orchestrator: every lane rule, the hooks, the CLI and the daemon. It began as a line-for-line port of a Python orch.py, so
/// its members keep that file's snake_case names, and a comment that names orch.py means that original.
/// </summary>
public sealed partial class Orchestrator
{
    public const string ORCH_CMD = "Tools/Orchestrator/orch.cmd";
    public const int INBOX_POLL_SECONDS = 2;
    public const string CHANNEL_BACKLOG_PREFIX = "channel:";
    public const string CHANNEL_MEMBERS_KEY = "channel_members:";

    /// <summary>Addresses that belong to one agent, never a channel: `msg --to master-agent` reaches only `agent:master-agent`, and reading it joins no one.
    /// As a channel every reader would join it, and one report to the Master Agent would wake every agent.</summary>
    public static readonly string[] PRIVATE_ADDRESSES = ["master-agent"];

    public const int STOP_GRACE = 90;
    public const int RUN_COPY_KEEP_SECONDS = 3600;
    public const int RELEASE_PIE_LAST_GRANTS = 3;
    public const int LANE_TURN = 20 * 60;
    public const int LANE_TURN_NOTICE = 3 * 60;
    public const int LANE_TURN_GRACE = 2 * 60;
    public const int LANE_TURN_HARD_STOP = 10 * 60;
    public const int PATCH_NOTE_NAMES_SHOWN = 3;
    public const int LANE_TURN_WARN = 5 * 60;
    public const int INTURN_SILENCE = 30 * 60;
    public const int CLI_SILENCE = 20 * 60;
    public const int HUNG_TOOL = 45 * 60;
    public const int USER_WAIT = 5 * 60;
    public const int ORPHANED_HOLD_SECONDS = 3 * 60;
    public const int HOLD_EDITOR_SEEN_SECONDS = 30;
    public const int FROZEN_EDITOR_SECONDS = 5 * 60;
    public const int EDITOR_REPORT_TTL = 30;
    public const string EDITOR_HUNG_KEY = "editor_hung";
    public const int FEED_TASKS = 20;
    public const int FEED_LEFTOVER_TASKS = 20;
    public const int TASK_AGE_OUT_DAYS = 14;
    public const int AGE_OUT_SECONDS = TASK_AGE_OUT_DAYS * 86400;
    public const int TITLE_MAX = 160;
    public const int TITLE_PROMPT_MAX = 80;
    public const string MASTER_AGENT_NAME = "MASTER AGENT";
    public const string NAMED_OWNER_PREFIX = "agent:";
    public const string ASTRA_OWNER_PREFIX = NAMED_OWNER_PREFIX + "astra-";
    public const string ASTRA_NAME_PREFIX = "Astra: ";
    public const int BACKGROUND_MAX = 60 * 60;
    public const int HEAD_GRACE = 120;
    public const int IMPLICIT_WAIT = 90;
    public const int P4_WAIT = 120;
    public const int P4_IDLE = 15;
    public const int WAITER_DB_RETRY = 3;
    public const int RECONCILE_INTERVAL = 5;
    public const int PIE_PROBE_TTL = 20;
    public const int PIE_PROBE_UNREACHABLE_TTL = 60;
    public const int RECLAIM_PIE_WAIT = 60;
    public const int HUMAN_IDLE_FOR_ORPHAN_PIE = 5 * 60;
    public const int UNREGISTERED_BUILD_MAX = 60 * 60;
    public const int RESUME_MAX_ATTEMPTS = 2;
    public const int RESUME_CLAIM_WINDOW = 10 * 60;
    public const int RESUME_TASK_MAX_AGE = 2 * 60 * 60;
    public const int DAEMON_PERIOD = 10;
    public const long FILETIME_TO_DOTNET_TICKS = 504911232000000000;
    public const long DOTNET_TICKS_AT_UNIX_EPOCH = 621355968000000000;
    public const int PROBE_COMMAND_PORT = 6786;
    public const uint DETACHED_FLAGS = 0x00000008 | 0x00000200 | 0x08000000;
    public const uint BREAKAWAY_FROM_JOB = 0x01000000;

    public static readonly string[] LONG_KINDS = ["PIE", "Build", "Editor", "Sync", "Test", "Deploy"];
    public static readonly string[] WORKING_STATES = ["busy", "working", "background"];
    public static readonly string[] SHOWN_WORKING_STATES = [.. WORKING_STATES, "waiting-user"];
    public static readonly string[] MASTER_AGENT_SESSION_NAMES = ["MASTER_AGENT", "Master Agent"];
    public static readonly string[] WRAPPED_PROMPT_PREFIXES = ["<", "Another Claude session sent a message", "[Request interrupted", "Caveat:", "This session is being continued",
        "[Cross-session"];
    public static readonly string[] DELIBERATE_END_REASONS = ["clear", "logout", "prompt_input_exit"];
    public static readonly string[] USER_WAIT_TOOLS = ["AskUserQuestion", "ExitPlanMode"];
    public static readonly string[] PATCH_NOTE_EXTENSIONS = [".cpp", ".h", ".py", ".ps1", ".sh", ".js"];
    public static readonly string[] WAITED_OUT_KINDS = ["ubt", "commandlet", "p4-sync"];

    private static readonly string[] KIND_ORDER = ["PIE", "Build", "Editor", "Sync", "Test", "Deploy", "P4"];

    private const string SCHEMA = """
        CREATE TABLE IF NOT EXISTS owners (
        	owner TEXT PRIMARY KEY, kind TEXT, pid INTEGER DEFAULT 0, ticks INTEGER DEFAULT 0, session_id TEXT DEFAULT '',
        	transcript TEXT DEFAULT '', in_turn INTEGER DEFAULT 1, last_active REAL DEFAULT 0, stopped_at REAL DEFAULT 0,
        	open_tools INTEGER DEFAULT 0, open_since REAL DEFAULT 0, open_desc TEXT DEFAULT '', user_wait_since REAL DEFAULT 0,
        	ended INTEGER DEFAULT 0, ended_reason TEXT DEFAULT '', last_shell_seen REAL DEFAULT 0,
        	hooked INTEGER DEFAULT 0, dead_at REAL DEFAULT 0, created REAL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS grants (
        	seq INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT UNIQUE, owner TEXT, kind TEXT, resources TEXT, purpose TEXT DEFAULT '',
        	requirements TEXT DEFAULT '', minutes INTEGER DEFAULT 15, state TEXT, phase TEXT, implicit INTEGER DEFAULT 0,
        	tool TEXT DEFAULT '', process_bound INTEGER DEFAULT 0, keep_processes INTEGER DEFAULT 0, queued_at REAL DEFAULT 0,
        	acquired_at REAL DEFAULT 0, started_at REAL DEFAULT 0, updated_at REAL DEFAULT 0, released_at REAL DEFAULT 0,
        	release_reason TEXT DEFAULT '', evidence TEXT DEFAULT '{}', claimable_since REAL DEFAULT 0, cleanup_by INTEGER DEFAULT 0,
        	cleanup_at REAL DEFAULT 0, pie_started INTEGER DEFAULT 0, last_command TEXT DEFAULT '', editor_pid INTEGER DEFAULT 0,
        	map TEXT DEFAULT '');
        CREATE TABLE IF NOT EXISTS procs (
        	pid INTEGER, start INTEGER, name TEXT, kind TEXT, cmd TEXT, owner TEXT DEFAULT '', grant_id TEXT DEFAULT '',
        	first_seen REAL, gone_at REAL DEFAULT 0, handed_to_user INTEGER DEFAULT 0, PRIMARY KEY (pid, start));
        CREATE TABLE IF NOT EXISTS inbox (id INTEGER PRIMARY KEY AUTOINCREMENT, owner TEXT, created REAL, text TEXT, delivered INTEGER DEFAULT 0);
        CREATE TABLE IF NOT EXISTS tasks (
        	id TEXT PRIMARY KEY, owner TEXT, session_id TEXT DEFAULT '', title TEXT, state TEXT, blocked_on TEXT DEFAULT '',
        	why TEXT DEFAULT '', next_step TEXT DEFAULT '', handoff TEXT DEFAULT '', files TEXT DEFAULT '', evidence TEXT DEFAULT '',
        	created REAL, updated REAL, resume_count INTEGER DEFAULT 0, resumed_at REAL DEFAULT 0, orphaned_at REAL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS files (path TEXT PRIMARY KEY, owner TEXT, at REAL);
        CREATE TABLE IF NOT EXISTS meta (key TEXT PRIMARY KEY, value TEXT);
        """;

    private static readonly (string Table, string Column, string Decl)[] ADDED_COLUMNS =
    [
        ("owners", "title", "TEXT DEFAULT ''"),
        ("owners", "cwd", "TEXT DEFAULT ''"),
        ("owners", "title_fixed", "INTEGER DEFAULT 0"),
    ];

    private readonly OrchEnvironment _env;
    private readonly OrchPaths _paths;

    public Orchestrator(OrchEnvironment env, OrchPaths paths)
    {
        _env = env;
        _paths = paths;
    }

    public OrchPaths Paths => _paths;

    public OrchEnvironment Env => _env;

    private string PROJECT => _paths.Project;

    private OrchProject PROJECT_INFO => _paths.Info;

    private double now()
    {
        return _env.Now();
    }

    private Snapshot SNAPSHOT()
    {
        return _env.TakeSnapshot();
    }

    private OrchOutput Out => _env.Out;

    private OrchOutput Err => _env.Err;

    public static PyDict KindResources(string kind)
    {
        return kind switch
        {
            "PIE" or "Build" or "Editor" or "Sync" => new PyDict { ["lane"] = "X" },
            "Test" => new PyDict { ["lane"] = "S" },
            "Deploy" => new PyDict { ["deploy"] = "X" },
            "P4" => new PyDict { ["p4"] = "X" },
            _ => throw new PyException("KeyError", PyStr.Repr(kind)),
        };
    }

    public static bool IsKind(string? kind)
    {
        return kind is not null && KIND_ORDER.Contains(kind);
    }

    public static string iso(double t)
    {
        if (t == 0)
        {
            return "";
        }
        var seconds = (long)Math.Floor(t);
        return DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    public static string iso(object? t)
    {
        return PyValue.Truthy(t) ? iso(PyValue.Num(t)) : "";
    }

    private string ago(double t)
    {
        if (t == 0)
        {
            return "never";
        }
        var s = (long)Math.Truncate(now() - t);
        if (s < 90)
        {
            return s.ToString(CultureInfo.InvariantCulture) + "s ago";
        }
        if (s < 5400)
        {
            return FloorDiv(s, 60).ToString(CultureInfo.InvariantCulture) + "m ago";
        }
        return PyFloat.Fixed1(s / 3600.0) + "h ago";
    }

    private string ago(object? t)
    {
        return PyValue.Truthy(t) ? ago(PyValue.Num(t)) : "never";
    }

    private static long FloorDiv(long a, long b)
    {
        var q = a / b;
        return (a % b != 0 && (a < 0) != (b < 0)) ? q - 1 : q;
    }

    private static string Uuid4Hex()
    {
        return Guid.NewGuid().ToString("N");
    }

    private static string D(long value)
    {
        return value.ToString(CultureInfo.InvariantCulture);
    }

    // ---------------------------------------------------------------- owner identity

    public string owner_key(string kind, Snapshot snap, Proc proc)
    {
        return kind + ":" + D(proc.Pid) + ":" + D(snap.Start(proc.Pid));
    }

    [GeneratedRegex(@"^(claude|codex):(\d+):(\d+)$")]
    private static partial Regex RxOwnerPid();

    public static (string? Kind, long Pid, long Ticks) parse_owner_pid(string? owner)
    {
        var m = RxOwnerPid().Match(owner ?? "");
        if (!m.Success)
        {
            return (null, 0, 0);
        }
        PyInt.TryParse(m.Groups[2].Value, out var pid);
        PyInt.TryParse(m.Groups[3].Value, out var ticks);
        return (m.Groups[1].Value, pid, ticks);
    }

    // ---------------------------------------------------------------- state

    public OrchDb connect()
    {
        Directory.CreateDirectory(_paths.StateDir);
        var db = new OrchDb(_paths.DbPath);
        try
        {
            db.Execute("PRAGMA busy_timeout=20000");
            db.Query("PRAGMA journal_mode=WAL");
            db.ExecuteScript(SCHEMA);
            foreach (var (table, column, decl) in ADDED_COLUMNS)
            {
                var columns = db.Query("PRAGMA table_info(" + table + ")").Select(r => r.Str("name")).ToList();
                if (!columns.Contains(column))
                {
                    try
                    {
                        db.Execute("ALTER TABLE " + table + " ADD COLUMN " + column + " " + decl);
                    }
                    catch (Microsoft.Data.Sqlite.SqliteException)
                    {
                    }
                }
            }
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public void journal(string? owner, string kind, string text)
    {
        try
        {
            var line = iso(now()) + " " + PyStr.Ljust(kind, 10) + " " + PyStr.Ljust(string.IsNullOrEmpty(owner) ? "-" : owner, 34) + " "
                + text.Replace("\n", " ") + "\n";
            using (var stream = new FileStream(_paths.EventsPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                var bytes = new UTF8Encoding(false).GetBytes(line.Replace("\n", "\r\n"));
                stream.Write(bytes, 0, bytes.Length);
            }
            if (new FileInfo(_paths.EventsPath).Length > 4 * 1024 * 1024)
            {
                File.Move(_paths.EventsPath, _paths.EventsPath + ".1", true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void notify(OrchDb db, string owner, string text)
    {
        db.Execute("INSERT INTO inbox(owner, created, text) VALUES(?, ?, ?)", owner, now(), text);
    }

    public static DbRow? get_owner(OrchDb db, string? owner)
    {
        return db.QueryOne("SELECT * FROM owners WHERE owner=?", owner);
    }

    internal DbRow? ensure_owner(OrchDb db, string owner, string kind, long pid = 0, long ticks = 0)
    {
        var row = get_owner(db, owner);
        if (row is null)
        {
            db.Execute("INSERT INTO owners(owner, kind, pid, ticks, last_active, created) VALUES(?, ?, ?, ?, ?, ?)", owner, kind, pid, ticks, now(), now());
            row = get_owner(db, owner);
        }
        else if (row.Real("dead_at") != 0 && row.Int("pid") == 0)
        {
            db.Execute("UPDATE owners SET dead_at=0, last_active=? WHERE owner=?", now(), owner);
            journal(owner, "back", "an owner with no process is calling again");
            row = get_owner(db, owner);
        }
        return row;
    }

    private void touch_owner(OrchDb db, string owner, params (string Column, object? Value)[] fields)
    {
        var list = fields.ToList();
        if (!list.Any(f => f.Column == "last_active"))
        {
            list.Add(("last_active", now()));
        }
        var cols = string.Join(", ", list.Select(f => f.Column + "=?"));
        db.Execute("UPDATE owners SET " + cols + " WHERE owner=?", list.Select(f => f.Value).Append(owner).ToArray());
    }

    /// <summary>A payload value bound into a TEXT column: SQLite's affinity stores what Python's str() would show for scalars.</summary>
    private static object? BindText(object? value)
    {
        return value switch
        {
            null => null,
            string s => s,
            bool b => b ? 1L : 0L,
            long or int or double => value,
            System.Numerics.BigInteger big => big.ToString(CultureInfo.InvariantCulture),
            _ => throw new PyException("ProgrammingError", "Error binding parameter 1: type '" + PyValue.TypeName(value) + "' is not supported"),
        };
    }

    [GeneratedRegex(@"^(\d{4})-(\d\d)-(\d\d)T(\d\d):(\d\d):(\d\d)(\.\d+)?")]
    private static partial Regex RxIso();

    public static double _parse_iso(object? value)
    {
        if (!PyValue.Truthy(value))
        {
            return 0;
        }
        var m = RxIso().Match(PyValue.AsStr(value));
        if (!m.Success)
        {
            return 0;
        }
        var parts = Enumerable.Range(1, 6).Select(i =>
        {
            PyInt.TryParse(m.Groups[i].Value, out var n);
            return n;
        }).ToArray();
        if (parts[0] < 1 || parts[0] > 9999 || parts[1] < 1 || parts[1] > 12)
        {
            throw new PyException("ValueError", parts[1] < 1 || parts[1] > 12 ? "month must be in 1..12" : "year " + parts[0] + " is out of range");
        }
        var days = new DateOnly((int)parts[0], (int)parts[1], 1).DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber + parts[2] - 1;
        double seconds = ((days * 24 + parts[3]) * 60 + parts[4]) * 60 + parts[5];
        if (m.Groups[7].Success)
        {
            seconds += double.Parse("0" + m.Groups[7].Value, CultureInfo.InvariantCulture);
        }
        return seconds;
    }

    private double _ticks_to_epoch(long ticks)
    {
        if (ticks == 0)
        {
            return now();
        }
        return (ticks - DOTNET_TICKS_AT_UNIX_EPOCH) / 1e7;
    }

    /// <summary>open(path, encoding=...).read() in text mode: universal newlines; utf-8-sig drops a leading BOM.</summary>
    private static string ReadTextFile(string path, bool stripBom)
    {
        var bytes = File.ReadAllBytes(path);
        var text = new UTF8Encoding(false, true).GetString(bytes);
        if (stripBom && text.Length > 0 && text[0] == '\ufeff')
        {
            text = text[1..];
        }
        return PyStr.TranslateNewlines(text);
    }

    /// <summary>open(path, 'w', encoding='utf-8').write(body): text mode on Windows writes CRLF.</summary>
    private static void WriteTextFile(string path, string body)
    {
        File.WriteAllBytes(path, new UTF8Encoding(false).GetBytes(body.Replace("\n", "\r\n")));
    }
}
