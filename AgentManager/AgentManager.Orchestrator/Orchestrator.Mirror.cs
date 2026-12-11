using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator;

public sealed partial class Orchestrator
{
    // ---------------------------------------------------------------- mirror & daemon

    private void write_mirror(OrchDb db, Snapshot snap)
    {
        PyDict Entry(DbRow g)
        {
            var o = get_owner(db, g.Str("owner"));
            var ev = EvidenceOf(g);
            return new PyDict
            {
                ["id"] = g["id"], ["owner"] = g["owner"], ["kind"] = g["kind"], ["phase"] = g["phase"], ["state"] = g["state"],
                ["purpose"] = PyValue.Or(g["purpose"], g["last_command"]), ["requirements"] = g["requirements"], ["minutes"] = g["minutes"],
                ["queuedAt"] = iso(g.Real("queued_at")), ["acquiredAt"] = iso(g.Real("acquired_at")), ["startedAt"] = iso(g.Real("started_at")),
                ["updatedAt"] = iso(g.Real("updated_at")), ["liveness"] = o is not null ? owner_state(o, snap) : "unknown", ["implicit"] = g.Truthy("implicit"),
                ["codeEvidence"] = ev.Get("codeEvidence", ""), ["blueprintEvidence"] = ev.Get("blueprintEvidence", ""),
                ["idleEvidence"] = ev.Get("idleEvidence", ""), ["editorPid"] = g["editor_pid"], ["map"] = g["map"],
            };
        }

        var holder = lane_holder(db);
        var history = new List<object?>();
        foreach (var g in db.Query("SELECT * FROM grants WHERE state='done' AND implicit=0 ORDER BY released_at DESC LIMIT 30"))
        {
            var entry = Entry(g);
            entry["releaseReason"] = g["release_reason"];
            entry["releasedAt"] = iso(g.Real("released_at"));
            history.Add(entry);
        }
        var state = new PyDict
        {
            ["version"] = 1L,
            ["orchestrator"] = "read-only mirror of Saved/Orchestration/orch.db; change state only through " + ORCH_CMD,
            ["active"] = holder is not null ? Entry(holder) : null,
            ["grants"] = active_grants(db).Select(g => (object?)Entry(g)).ToList(),
            ["queue"] = queued_grants(db).Select(q => (object?)Entry(q)).ToList(),
            ["history"] = history,
        };
        var body = PyJson.Dumps(state, 2);
        write_status(db, snap);
        try
        {
            if (ReadTextFile(_paths.MirrorPath, stripBom: true) == body)
            {
                return;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
        replace_file(_paths.MirrorPath, body);
    }

    /// <summary>A reader holding the file open makes the replace fail; the next write catches up.</summary>
    private void replace_file(string path, string body)
    {
        var tmp = path + "." + D(_env.CurrentPid) + ".tmp";
        try
        {
            WriteTextFile(tmp, body);
            File.Move(tmp, path, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(tmp);
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>What a person calls this agent; every reader of the feed shows this one name.</summary>
    public static string display_name(string owner, DbRow? o)
    {
        if (owner.StartsWith(ASTRA_OWNER_PREFIX, StringComparison.Ordinal))
        {
            return ASTRA_NAME_PREFIX + owner[ASTRA_OWNER_PREFIX.Length..];
        }
        var title = o is not null ? PyStr.Strip(o.Str("title")) : "";
        if (MASTER_AGENT_SESSION_NAMES.Contains(title))
        {
            return MASTER_AGENT_NAME;
        }
        if (title.Length > 0)
        {
            return title;
        }
        if (owner.StartsWith(NAMED_OWNER_PREFIX, StringComparison.Ordinal))
        {
            return owner[NAMED_OWNER_PREFIX.Length..];
        }
        var (kind, pid, _) = parse_owner_pid(owner);
        return kind is not null ? char.ToUpperInvariant(kind[0]) + kind[1..] + " " + D(pid) : owner;
    }

    /// <summary>An `agent:` owner has no process to check, so one quiet past CLI_SILENCE counts as gone; its next call brings it back.</summary>
    private static bool owner_is_alive(DbRow o, string state)
    {
        if (state is "dead" or "ended" or "unknown")
        {
            return false;
        }
        return o.Int("pid") != 0 || state != "silent";
    }

    internal static readonly Dictionary<string, string> AGENT_STATE_WORDS = new(StringComparer.Ordinal)
    {
        ["busy"] = "running a tool",
        ["working"] = "working",
        ["background"] = "running something in the background",
        ["waiting-user"] = "waiting for its user",
        ["idle"] = "idle",
        ["silent"] = "not heard from",
        ["hung"] = "a tool looks stuck",
        ["stale-background"] = "an old background job is still running",
    };

    private static string agent_state_words(string state)
    {
        return AGENT_STATE_WORDS.GetValueOrDefault(state, state);
    }

    private static Dictionary<string, string> live_sessions(Dictionary<string, DbRow> owners, Dictionary<string, string> states)
    {
        var sessions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, o) in owners)
        {
            if (o.Str("session_id").Length > 0 && owner_is_alive(o, states.GetValueOrDefault(key, "unknown")))
            {
                sessions[o.Str("session_id")] = key;
            }
        }
        return sessions;
    }

    /// <summary>The live owner a task is with, null if nobody. A resumed session runs under a new owner id and a `blocked` task stays on the old one, so the session decides.</summary>
    private static string? task_carrier(DbRow task, DbRow? o, Dictionary<string, string> states, Dictionary<string, string> sessions)
    {
        if (o is not null && owner_is_alive(o, states.GetValueOrDefault(task.Str("owner"), "unknown")))
        {
            return task.Str("owner");
        }
        var session = task.Str("session_id").Length > 0 ? task.Str("session_id") : o is not null ? o.Str("session_id") : "";
        return sessions.GetValueOrDefault(session);
    }

    /// <summary>What an editor's own plugin last wrote about its PIE (FOrchestratorStatus::ReportPieState), however old: pie, at, pieSince, pieByInput.</summary>
    private PyDict? read_editor_report(long pid)
    {
        object? report;
        try
        {
            report = PyJson.Loads(ReadTextFile(_paths.EditorReportPath(pid), stripBom: true));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PyException or DecoderFallbackException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        if (report is not PyDict entry || !Same(entry.Get("pid"), pid) || entry.Get("pie") is not bool || entry.Get("at") is not (long or double or bool or BigInteger))
        {
            return null;
        }
        return entry;
    }

    /// <summary>The report while the plugin keeps writing it. It answers while an agent holds the lane, when the probe must not talk over the agent's session, and a frozen editor stops writing it.</summary>
    private PyDict? editor_report(long pid, double t)
    {
        var report = read_editor_report(pid);
        return report is not null && t - PyValue.Num(report.Get("at")) < EDITOR_REPORT_TTL ? report : null;
    }

    /// <summary>True or false where something can tell, null where nothing can, never a guess: a -nullrhi editor runs without the plugin and on its own multicast group.</summary>
    private bool? editor_pie_state(long pid, PyDict probe, double t)
    {
        var report = editor_report(pid, t);
        if (report is not null)
        {
            return report.Get("pie") is true;
        }
        var isAnswer = Same(probe.Get("editor_pid"), pid) && PyValue.Truthy(probe.Get("reachable", true)) && t - PyValue.Num(probe.Get("at", 0L)) < PIE_PROBE_TTL * 3;
        return isAnswer ? PyValue.Truthy(probe.Get("running")) : null;
    }

    /// <summary>Who is on an editor, "" when nothing says. The lane is the main editor.</summary>
    private string editor_user(OrchDb db, Snapshot snap, long pid, bool isMain, PyDict h, DbRow? holder)
    {
        if (isMain)
        {
            if (PyValue.Truthy(h.Get("on")))
            {
                return "user";
            }
            return holder is not null ? holder.Str("owner") : "";
        }
        var row = db.QueryOne("SELECT owner FROM procs WHERE pid=? AND gone_at=0", pid);
        if (row is not null && row.Str("owner").Length > 0)
        {
            return row.Str("owner");
        }
        // A detached launch loses its parent; whoever held the lane when it started owns it, the rule attribute_processes applies.
        return holder is not null && holder.Real("acquired_at") - 5 <= _ticks_to_epoch(snap.Start((int)pid)) ? holder.Str("owner") : "";
    }

    /// <summary>What a grant is doing, in plain words, from what the machine shows. `phase` only records the PIE protocol, and 'preparing' read as waiting for the editor.</summary>
    private static string grant_activity(OrchDb db, Snapshot snap, DbRow g, DbRow? o, List<(Proc Proc, string Kind)> ue, bool? pie)
    {
        if (g.Str("state") == "queued")
        {
            return "queued";
        }
        if (g.Str("state") == "releasing")
        {
            return "finishing up";
        }
        var pid = o is not null ? o.Int("pid") : 0;
        var kinds = live_procs(db, snap, g.Str("id")).Select(r => r.Str("kind")).ToHashSet(StringComparer.Ordinal);
        if (pid != 0)
        {
            kinds.UnionWith(ue.Where(x => snap.Ancestors(x.Proc.Pid).Skip(1).Any(a => a.Pid == pid)).Select(x => x.Kind));
        }
        var isLane = LaneX(grant_resources(g));
        if (kinds.Contains("ubt") || (isLane && g.Str("kind") == "Build" && ue.Any(x => x.Kind == "ubt")))
        {
            return "building";
        }
        if (kinds.Contains("p4-sync"))
        {
            return "syncing from p4";
        }
        if (kinds.Contains("commandlet"))
        {
            return "running a commandlet";
        }
        if (kinds.Contains("game"))
        {
            return "testing";
        }
        if (isLane && (pie == true || (pie is null && g.Truthy("pie_started"))))
        {
            return "in PIE";
        }
        if (isLane && (owner_runs_remote_python(snap, pid) || (o is not null && o.Truthy("open_tools") && o.Str("open_desc").StartsWith("mcp__unreal", StringComparison.Ordinal))))
        {
            return "using the editor";
        }
        var kind = g.Str("kind");
        if (g.Truthy("implicit"))
        {
            return kind switch
            {
                "Build" => "building",
                "Editor" => "using the editor",
                "Sync" => "syncing from p4",
                "Test" => "testing",
                "Deploy" => "deploying",
                "P4" => "using p4",
                _ => kind,
            };
        }
        return kind switch
        {
            "PIE" => "has the editor for PIE",
            "Build" => "has the editor for a build",
            "Editor" => "using the editor",
            "Sync" => "has the editor for a p4 sync",
            "Test" => "has the editor for tests",
            "Deploy" => "deploying",
            "P4" => "using p4",
            _ => kind,
        };
    }

    private static bool owner_runs_remote_python(Snapshot snap, long pid)
    {
        if (pid == 0)
        {
            return false;
        }
        return snap.Procs.ToList().Any(p => p.Name is "python.exe" or "pythonw.exe" or "py.exe" && snap.Cmd(p.Pid).ToLowerInvariant().Contains("ue_python", StringComparison.Ordinal)
            && snap.Ancestors(p.Pid).Skip(1).Any(a => a.Pid == pid));
    }

    /// <summary>
    /// The one line and the dot the toolbar shows. An occupant with nobody queued behind it is the user's own PIE or build: no agent is waiting, so it stays green.
    /// The plugin ages the hold's line itself and says which window a PIE is in, the two things this file cannot know.
    /// </summary>
    private static PyDict feed_summary(PyDict h, PyDict? lane, List<PyDict> queue, List<string> occupied, List<PyDict> editors, List<PyDict> agents)
    {
        var laneQueue = queue.Where(q => PyValue.Truthy(q["lane"])).ToList();
        var names = (lane is not null ? [PyValue.ToStr(lane["displayName"])] : new List<string>()).Concat(laneQueue.Select(q => PyValue.ToStr(q["displayName"]))).Distinct(StringComparer.Ordinal).ToList();
        var piePid = editors.Where(e => PyValue.Truthy(e["pie"])).Select(e => e["pid"]).FirstOrDefault() ?? 0L;
        var isHold = PyValue.Truthy(h.Get("on"));
        string state, dot, text;
        if (isHold)
        {
            (state, dot, text) = ("hold", "blue", "You have the editor");
        }
        else if (lane is not null)
        {
            (state, dot, text) = ("lane", "orange", PyValue.ToStr(lane["displayName"]) + " - " + PyValue.ToStr(lane["activity"]));
        }
        else if (laneQueue.Count > 0)
        {
            (state, dot, text) = ("waiting", "orange", D(laneQueue.Count) + (laneQueue.Count == 1 ? " agent" : " agents") + " waiting for the editor");
        }
        else if (PyValue.Truthy(piePid))
        {
            (state, dot, text) = ("pie", "green", "Your PIE - no agent waiting");
        }
        else if (occupied.Count > 0)
        {
            (state, dot, text) = ("occupied", "green", "Editor busy outside the orchestrator - no agent waiting");
        }
        else
        {
            var working = agents.Count(a => PyValue.Truthy(a["working"]));
            (state, dot, text) = ("free", "green", "Editor free - " + D(working) + (working == 1 ? " agent" : " agents") + " working");
        }
        if (editors.Any(e => PyValue.Truthy(e["frozen"])))
        {
            dot = "red";
        }
        return new PyDict
        {
            ["state"] = state, ["dot"] = dot, ["text"] = text, ["piePid"] = piePid,
            ["takePauses"] = isHold ? new List<object?>() : names.Select(n => (object?)n).ToList(),
        };
    }

    /// <summary>The feed the editor's orchestrator panel polls (Plugins/AgentOrchestrator). Times are Unix seconds; the panel ages them.</summary>
    internal void write_status(OrchDb db, Snapshot snap)
    {
        var t = now();
        var owners = new Dictionary<string, DbRow>(StringComparer.Ordinal);
        var ownerOrder = new List<string>();
        foreach (var o in db.Query("SELECT * FROM owners WHERE dead_at=0"))
        {
            if (!owners.ContainsKey(o.Str("owner")))
            {
                ownerOrder.Add(o.Str("owner"));
            }
            owners[o.Str("owner")] = o;
        }
        var states = ownerOrder.ToDictionary(k => k, k => owner_state(owners[k], snap, t), StringComparer.Ordinal);
        var h = hold_get(db);
        var grants = active_grants(db);
        var queue = queued_grants(db);
        var holder = lane_holder(db);
        var probe = MetaDict(db, "pie_probe");
        var hung = MetaDict(db, EDITOR_HUNG_KEY);
        var ue = UnrealProcesses.List(snap, PROJECT_INFO);
        var rows = UnrealProcesses.EditorRows(snap, PROJECT_INFO);
        var mainPid = rows.Where(r => r.Rendering).Select(r => (long)r.Pid).FirstOrDefault();
        var editors = new List<PyDict>();
        foreach (var (pid, rendering) in rows)
        {
            var user = editor_user(db, snap, pid, pid == mainPid, h, holder);
            var since = hung.Get(D(pid), 0L);
            editors.Add(new PyDict
            {
                ["pid"] = (long)pid, ["role"] = pid == mainPid ? "main" : rendering ? "second" : "headless", ["rendering"] = rendering,
                ["pie"] = editor_pie_state(pid, probe, t), ["onIt"] = user,
                ["onItName"] = user == "user" ? "you" : user.Length > 0 ? display_name(user, owners.GetValueOrDefault(user) ?? get_owner(db, user)) : "",
                ["notRespondingSince"] = since, ["frozen"] = PyValue.Truthy(since) && t - PyValue.Num(since) >= FROZEN_EDITOR_SECONDS,
            });
        }
        var mainPie = editors.FirstOrDefault(e => Same(e["pid"], mainPid))?["pie"] as bool?;
        var mainReport = mainPid != 0 ? editor_report(mainPid, t) : null;

        PyDict Grant(DbRow g)
        {
            var o = owners.GetValueOrDefault(g.Str("owner")) ?? get_owner(db, g.Str("owner"));
            var due = lane_turn_due(db, g);
            var isLane = LaneX(grant_resources(g));
            return new PyDict
            {
                ["id"] = g["id"], ["owner"] = g["owner"], ["title"] = o is not null ? o.Str("title") : "", ["displayName"] = display_name(g.Str("owner"), o), ["sessionId"] = o is not null ? o.Str("session_id") : "",
                ["liveness"] = states.GetValueOrDefault(g.Str("owner")) is { Length: > 0 } known ? known : (o is not null ? owner_state(o, snap, t) : "unknown"),
                ["kind"] = g["kind"], ["state"] = g["state"],
                ["phase"] = g["phase"], ["activity"] = grant_activity(db, snap, g, o, ue, mainPie), ["purpose"] = g.Str("purpose"), ["lastCommand"] = g.Str("last_command"), ["implicit"] = g.Truthy("implicit"),
                ["minutes"] = g["minutes"], ["queuedAt"] = g["queued_at"], ["acquiredAt"] = g["acquired_at"], ["startedAt"] = g["started_at"],
                ["pieStarted"] = g.Truthy("pie_started"), ["lane"] = PyValue.Or(grant_resources(g).Get("lane"), ""), ["releaseReason"] = g.Str("release_reason"),
                ["editorPid"] = isLane ? (rows.Any(r => r.Pid == g.Int("editor_pid")) ? g.Int("editor_pid") : mainPid) : 0L,
                ["turnDueAt"] = due != 0 ? due : (object)0L, ["turnBackAt"] = due != 0 ? due + LANE_TURN_HARD_STOP : (object)0L,
                ["ownsPie"] = isLane && g.Str("state") == "active" && pie_verdict(g, mainReport) == "ours",
            };
        }

        var paused = PausedList(h);
        var agents = new List<PyDict>();
        foreach (var key in ownerOrder)
        {
            var o = owners[key];
            var st = states[key];
            if (st is "dead" or "ended")
            {
                continue;
            }
            var mine = grants.Where(g => g.Str("owner") == key).Select(g => g["id"]).Concat(queue.Where(q => q.Str("owner") == key).Select(q => q["id"])).ToList();
            agents.Add(new PyDict
            {
                ["owner"] = key, ["kind"] = o["kind"], ["pid"] = o["pid"], ["sessionId"] = o.Str("session_id"), ["title"] = o.Str("title"), ["displayName"] = display_name(key, o),
                ["cwd"] = o.Str("cwd"), ["transcript"] = o.Str("transcript"), ["state"] = st, ["stateText"] = agent_state_words(st), ["working"] = SHOWN_WORKING_STATES.Contains(st), ["inTurn"] = o.Truthy("in_turn"),
                ["lastActive"] = PyMax(o["last_active"], o["last_shell_seen"]), ["openTool"] = o.Truthy("open_tools") ? o["open_desc"] : "",
                ["openSince"] = o.Truthy("open_tools") ? o["open_since"] : 0L, ["waitingOnUser"] = o.Truthy("user_wait_since"), ["grants"] = mine,
                ["holdsLane"] = holder is not null && holder.Str("owner") == key, ["paused"] = paused.Any(p => Same(p, key)) && PyValue.Truthy(h.Get("on")),
            });
        }
        var sortedAgents = agents.Select((a, i) => (a, i))
            .OrderBy(x => (bool)x.a["holdsLane"]! ? 0 : 1)
            .ThenByDescending(x => PyValue.Num(x.a["lastActive"]))
            .ThenBy(x => x.i)
            .Select(x => (object?)x.a).ToList();
        var gone = new Dictionary<string, DbRow>(StringComparer.Ordinal);
        foreach (var o in db.Query("SELECT * FROM owners WHERE dead_at!=0"))
        {
            gone[o.Str("owner")] = o;
        }
        var sessions = live_sessions(owners, states);
        var liveTasks = new List<object?>();
        var leftOver = new List<object?>();
        foreach (var r in db.Query("SELECT * FROM tasks WHERE state NOT IN ('done','cancelled','expired') ORDER BY updated DESC"))
        {
            var taskOwner = r.Str("owner");
            var o = owners.GetValueOrDefault(taskOwner) ?? gone.GetValueOrDefault(taskOwner);
            var carrier = task_carrier(r, o, states, sessions);
            var isAlive = carrier is not null || r.Str("state") == "resuming";
            (isAlive ? liveTasks : leftOver).Add(new PyDict
            {
                ["id"] = r["id"], ["owner"] = r["owner"], ["ownerName"] = display_name(carrier ?? taskOwner, (carrier is not null ? owners.GetValueOrDefault(carrier) : null) ?? o),
                ["ownerAlive"] = isAlive, ["title"] = r.Str("title"), ["state"] = r["state"], ["nextStep"] = r.Str("next_step"),
                ["blockedOn"] = r.Str("blocked_on"), ["why"] = r.Str("why"), ["updated"] = r["updated"],
            });
        }
        var daemonPid = PyValue.ToInt(PyValue.Or(db.MetaGet("daemon_pid", "0"), "0"));
        var daemonTicks = PyValue.ToInt(PyValue.Or(db.MetaGet("daemon_ticks", "0"), "0"));
        var lane = holder is not null ? Grant(holder) : null;
        var queueEntries = queue.Select(q =>
        {
            var entry = Grant(q);
            entry["position"] = queue_position(db, q);
            return entry;
        }).ToList();
        var occupied = occupants(db, snap, new PyDict { ["lane"] = "X" });
        var state = new PyDict
        {
            ["version"] = 1L, ["generatedAt"] = t, ["writerPid"] = (long)_env.CurrentPid,
            ["daemon"] = new PyDict { ["pid"] = daemonPid, ["alive"] = daemonPid != 0 && snap.Alive(daemonPid, daemonTicks) },
            ["hold"] = new PyDict
            {
                ["on"] = PyValue.Truthy(h.Get("on")), ["by"] = PyValue.Or(h.Get("by"), ""), ["reason"] = PyValue.Or(h.Get("reason"), ""),
                ["since"] = PyValue.Or(h.Get("since"), 0L), ["source"] = PyValue.Or(h.Get("source"), ""), ["paused"] = PyValue.Or(h.Get("paused"), new List<object?>()),
                ["releasedAt"] = PyValue.Or(h.Get("released_at"), 0L),
                ["pausedNames"] = paused.Select(p => (object?)display_name(PyValue.ToStr(p), owners.GetValueOrDefault(PyValue.ToStr(p)) ?? get_owner(db, PyValue.ToStr(p)))).ToList(),
            },
            ["lane"] = lane,
            ["grants"] = grants.Select(g => (object?)Grant(g)).ToList(),
            ["queue"] = queueEntries.Select(q => (object?)q).ToList(),
            ["occupants"] = occupied.Select(x => (object?)x).ToList(),
            ["pie"] = new PyDict { ["running"] = PyValue.Truthy(probe.Get("running")), ["probedAt"] = PyValue.Or(probe.Get("at"), 0L) },
            ["agents"] = sortedAgents,
            ["tasks"] = liveTasks.Take(FEED_TASKS).Concat(leftOver.Take(FEED_LEFTOVER_TASKS)).ToList(),
            ["tasksLeftOver"] = (long)leftOver.Count,
            ["editors"] = editors.Select(e => (object?)e).ToList(),
            ["summary"] = feed_summary(h, lane, queueEntries, occupied, editors, agents),
        };
        replace_file(_paths.StatusPath, PyJson.Dumps(state, 1));
    }

    /// <summary>max(a, b) of two numbers: Python keeps the first when they are equal, and its type.</summary>
    private static object? PyMax(object? a, object? b)
    {
        return PyValue.Num(b) > PyValue.Num(a) ? b : a;
    }

    public Snapshot tick(OrchDb db, Snapshot? snap = null, bool force = false)
    {
        snap ??= SNAPSHOT();
        db.Tx(() => reconcile(db, snap, force));
        settle(db, snap);
        write_mirror(db, snap);
        return snap;
    }

    private void ensure_daemon(OrchDb db, Snapshot snap)
    {
        if (_env.IsSandbox || !string.IsNullOrEmpty(_env.GetEnv("ORCH_NO_DAEMON")))
        {
            return;
        }
        var pid = PyValue.ToInt(PyValue.Or(db.MetaGet("daemon_pid", "0"), "0"));
        var ticks = PyValue.ToInt(PyValue.Or(db.MetaGet("daemon_ticks", "0"), "0"));
        if (pid != 0 && snap.Alive(pid, ticks))
        {
            return;
        }
        foreach (var extra in new[] { BREAKAWAY_FROM_JOB, 0u })
        {
            try
            {
                _env.StartDetached([_env.ExecutablePath, "daemon"], PROJECT, DETACHED_FLAGS | extra, null);
                return;
            }
            catch (IOException)
            {
            }
        }
    }

    public static string DaemonMutexName(string stateDir)
    {
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(PyPath.NormCase(stateDir)));
        return "Local\\AgentOrchDaemon-" + Convert.ToHexStringLower(hash)[..16];
    }

    /// <summary>
    /// The background ticker. It exits when its own exe or the installed one changes (a new version was installed or synced), so
    /// the next call through orch.cmd stages and starts the new version.
    /// </summary>
    public int daemon(Func<bool>? keepRunning = null)
    {
        if (!_env.CreateNamedMutex(DaemonMutexName(_paths.StateDir)))
        {
            return 0;
        }
        var watched = new[] { _env.ExecutablePath, _paths.ShippedExe }.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var codeMtimes = watched.Select(_env.FileModifiedTime).ToList();
        remove_old_run_copies();
        using var db = connect();
        var snap = SNAPSHOT();
        db.Tx(() =>
        {
            db.MetaSet("daemon_pid", D(_env.CurrentPid));
            db.MetaSet("daemon_ticks", D(snap.Start(_env.CurrentPid)));
        });
        journal("", "daemon", "started pid " + D(_env.CurrentPid));
        var titles = new Dictionary<string, TranscriptTitles>(StringComparer.Ordinal);
        while (keepRunning is null || keepRunning())
        {
            try
            {
                refresh_titles(db, snap, titles);
                refresh_editor_watch(db, snap, now());
                snap = tick(db, null, true);
                if (lane_holder(db) is null && UnrealProcesses.EditorPids(snap, PROJECT_INFO).Count > 0)
                {
                    refresh_pie_probe(db, snap);
                    settle_unregistered_pie(db, SNAPSHOT());
                }
                resurrect(db, snap);
            }
            catch (Exception exception)
            {
                journal("", "daemon", "error: " + ExceptionRepr(exception));
            }
            _env.Sleep(DAEMON_PERIOD);
            var changed = watched.Select((path, i) => (Now: _env.FileModifiedTime(path), Then: codeMtimes[i])).Any(t => t.Now is not null && t.Now != t.Then);
            if (changed)
            {
                journal("", "daemon", "code changed; exiting so the next hook starts the new version");
                return 0;
            }
        }
        return 0;
    }

    /// <summary>
    /// A daemon run from a copy in RunDir deletes the other versions' folders once they are RUN_COPY_KEEP_SECONDS old. A folder whose
    /// exe still runs (a long waiter of the old version) cannot be deleted and is tried again by the next daemon.
    /// </summary>
    private void remove_old_run_copies()
    {
        var own = PyPath.DirName(_env.ExecutablePath);
        if (_env.IsSandbox || _env.IsShadow || PyPath.NormCase(PyPath.DirName(own)) != PyPath.NormCase(_paths.RunDir))
        {
            return;
        }
        try
        {
            foreach (var folder in Directory.GetDirectories(_paths.RunDir))
            {
                var age = now() - (Directory.GetLastWriteTimeUtc(folder) - DateTime.UnixEpoch).TotalSeconds;
                if (PyPath.NormCase(folder) == PyPath.NormCase(own) || age < RUN_COPY_KEEP_SECONDS)
                {
                    continue;
                }
                try
                {
                    Directory.Delete(folder, true);
                    journal("", "daemon", "removed old run copy " + Path.GetFileName(folder));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------- tasks & resurrection

    internal void resurrect(OrchDb db, Snapshot snap)
    {
        if (_env.IsSandbox || db.MetaGet("resurrect", "on") != "on")
        {
            return;
        }
        if (db.QueryOne("SELECT COUNT(*) c FROM tasks WHERE state='resuming'")!.Int("c") != 0)
        {
            return;
        }
        // A session already running again (the user restored it, e.g. from Agent Manager after a restart) is never relaunched:
        // that was the same agent running twice. It takes its task back on its next hook (adopt_resumed_session).
        var running = running_sessions(snap);
        var candidates = db.Query("""
            SELECT * FROM tasks WHERE state='orphaned' AND resume_count<? AND session_id!='' AND updated>?
            	ORDER BY updated DESC
            """, (long)RESUME_MAX_ATTEMPTS, now() - RESUME_TASK_MAX_AGE);
        var task = candidates.FirstOrDefault(t => !running.Contains(t.Str("session_id")));
        if (task is null)
        {
            return;
        }
        var claude = _env.FindClaudeCli();
        if (string.IsNullOrEmpty(claude))
        {
            return;
        }
        Directory.CreateDirectory(_paths.ResumeDir);
        var logPath = PyPath.Join(_paths.ResumeDir, PyStr.Head(task.Str("id"), 8) + "-" + D(task.Int("resume_count") + 1) + ".log");
        var tid = PyStr.Head(task.Str("id"), 8);
        var prompt = "The orchestrator restarted you: your previous process died in the middle of task " + tid + " (\"" + task.Str("title") + "\"). "
            + "Next step you recorded: " + (task.Str("next_step").Length > 0 ? task.Str("next_step") : "(none recorded)") + ". Handoff notes: "
            + (task.Str("handoff").Length > 0 ? task.Str("handoff") : "(none)") + ". Files: " + (task.Str("files").Length > 0 ? task.Str("files") : "(none)") + ". "
            + "Check the workspace state first (`" + ORCH_CMD + " status`, `" + ORCH_CMD + " task list`), then carry the task through to verified completion "
            + "and close it with `" + ORCH_CMD + " task done " + tid + " --evidence \"...\"`. If it now needs a decision from the user, record "
            + "`" + ORCH_CMD + " task block " + tid + " --on user --why \"...\"` and stop.";
        try
        {
            _env.StartDetached([claude, "-p", "--resume", task.Str("session_id"), "--permission-mode", "auto", prompt], PROJECT, DETACHED_FLAGS, logPath);
        }
        catch (IOException exception)
        {
            journal(task.Str("owner"), "resume", "task " + tid + ": launch failed: " + exception.Message);
            return;
        }
        db.Tx(() => db.Execute("UPDATE tasks SET state='resuming', resume_count=resume_count+1, resumed_at=? WHERE id=?", now(), task.Str("id")));
        journal(task.Str("owner"), "resume", "task " + tid + ": relaunched session " + task.Str("session_id") + " headless (log " + logPath + ")");
    }

    /// <summary>Session ids a live Claude process is running, from Claude Code's own registry (~/.claude/sessions/&lt;pid&gt;.json), which a process writes when it starts, before its first hook.</summary>
    public HashSet<string> running_sessions(Snapshot snap)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        string[] names;
        try
        {
            names = Directory.GetFileSystemEntries(_paths.ClaudeSessionsDir).Select(Path.GetFileName).OfType<string>().ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ids;
        }
        foreach (var name in names)
        {
            if (!name.EndsWith(".json", StringComparison.Ordinal))
            {
                continue;
            }
            object? loaded;
            try
            {
                loaded = PyJson.Loads(ReadSharedText(PyPath.Join(_paths.ClaudeSessionsDir, name)));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PyException or DecoderFallbackException)
            {
                continue;
            }
            if (loaded is not PyDict entry)
            {
                continue;
            }
            var pid = entry.Get("pid") switch
            {
                long l => l,
                bool b => b ? 1L : 0L,
                _ => (long?)null,
            };
            if (pid is not null && PyValue.Truthy(entry.Get("sessionId")) && entry.Get("sessionId") is string sessionId
                && pid.Value is >= int.MinValue and <= int.MaxValue && snap.Contains((int)pid.Value))
            {
                ids.Add(sessionId);
            }
        }
        return ids;
    }

    /// <summary>open(path, encoding='utf-8').read() of a file another process may be writing.</summary>
    private static string ReadSharedText(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return PyStr.TranslateNewlines(new UTF8Encoding(false, true).GetString(buffer.ToArray()));
    }

    private void adopt_resumed_session(OrchDb db, Snapshot snap, string owner, string sessionId)
    {
        if (sessionId.Length == 0)
        {
            return;
        }
        var n = db.Execute("UPDATE tasks SET owner=?, state='in_progress' WHERE session_id=? AND state IN ('resuming','orphaned') AND owner!=?", owner, sessionId, owner);
        if (n > 0)
        {
            journal(owner, "resume", "adopted " + D(n) + " task(s) of session " + sessionId);
        }
        foreach (var old in db.Query("SELECT owner, pid, ticks FROM owners WHERE session_id=? AND owner!=?", sessionId, owner))
        {
            if (!snap.Alive(old.Int("pid"), old.Int("ticks")))
            {
                adopt_dead_owner_mail(db, old.Str("owner"), owner);
            }
        }
    }

    /// <summary>
    /// An owner id holds a process id, so a restart strands a resumed session's channels and mail on the dead one. Called on every hook, so
    /// what still reaches the dead id later (a reply to its address) follows too.
    /// </summary>
    private void adopt_dead_owner_mail(OrchDb db, string dead, string owner)
    {
        var messages = db.Execute("UPDATE inbox SET owner=? WHERE owner=? AND delivered!=1", owner, dead);
        var channels = 0;
        foreach (var row in db.Query("SELECT key, value FROM meta WHERE key LIKE ?", CHANNEL_MEMBERS_KEY + "%"))
        {
            var raw = row.Str("value");
            if (PyJson.Loads(raw.Length > 0 ? raw : "[]") is not List<object?> members || !members.Any(m => Same(m, dead)))
            {
                continue;
            }
            var replaced = new List<object?>();
            foreach (var member in members)
            {
                object? current = Same(member, dead) ? owner : member;
                if (!replaced.Any(m => Same(m, current)))
                {
                    replaced.Add(current);
                }
            }
            db.MetaSet(row.Str("key"), PyJson.Dumps(replaced));
            channels++;
        }
        if (messages > 0 || channels > 0)
        {
            journal(owner, "resume", "took over " + D(messages) + " message(s) and " + D(channels) + " channel(s) from " + dead);
        }
    }

    /// <summary>A Claude with no hooks learns its session id only from Claude Code's own registry.</summary>
    private string registry_session_id(long pid)
    {
        object? loaded;
        try
        {
            loaded = PyJson.Loads(ReadSharedText(PyPath.Join(_paths.ClaudeSessionsDir, D(pid) + ".json")));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PyException or DecoderFallbackException)
        {
            return "";
        }
        return loaded is PyDict entry && entry.Get("pid") is long entryPid && entryPid == pid && entry.Get("sessionId") is string sessionId ? sessionId : "";
    }

    private void adopt_hookless_session(OrchDb db, Snapshot snap, DbRow row)
    {
        var (kind, pid, _) = parse_owner_pid(row.Str("owner"));
        if (kind != "claude" || row.Truthy("hooked"))
        {
            return;
        }
        var known = row.Str("session_id");
        var sessionId = known.Length > 0 ? known : registry_session_id(pid);
        if (sessionId.Length > 0 && known.Length == 0)
        {
            db.Execute("UPDATE owners SET session_id=? WHERE owner=?", sessionId, row.Str("owner"));
        }
        adopt_resumed_session(db, snap, row.Str("owner"), sessionId);
    }

    /// <summary>What orch.py's '%r' % exc prints, as near as .NET can tell it.</summary>
    public static string ExceptionRepr(Exception exception)
    {
        return exception switch
        {
            PyException py => py.Repr,
            Microsoft.Data.Sqlite.SqliteException sqlite => "OperationalError(" + PyStr.Repr(SqliteMessage(sqlite)) + ")",
            _ => exception.GetType().Name + "(" + PyStr.Repr(exception.Message) + ")",
        };
    }

    private static string SqliteMessage(Microsoft.Data.Sqlite.SqliteException exception)
    {
        var message = exception.Message;
        var open = message.IndexOf('\'');
        var close = message.LastIndexOf('\'');
        return open >= 0 && close > open ? message[(open + 1)..close] : message;
    }
}
