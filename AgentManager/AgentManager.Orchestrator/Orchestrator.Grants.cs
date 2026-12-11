using System.Text;
using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator;

public sealed partial class Orchestrator
{
    // ---------------------------------------------------------------- liveness

    /// <summary>busy | working | background keep everything; any other state means the owner has stopped working.</summary>
    public string owner_state(DbRow? o, Snapshot snap, double t = 0)
    {
        if (t == 0)
        {
            t = now();
        }
        if (o is null)
        {
            return "unknown";
        }
        if (o.Int("pid") != 0 && !snap.Alive(o.Int("pid"), o.Int("ticks")))
        {
            return "dead";
        }
        if (o.Truthy("ended"))
        {
            return "ended";
        }
        if (o.Real("user_wait_since") != 0 && t - o.Real("user_wait_since") > USER_WAIT)
        {
            return "waiting-user";
        }
        var shells = o.Int("pid") != 0 ? snap.ToolShells(o.Int("pid")) : [];
        if (o.Int("open_tools") > 0 && o.Real("open_since") != 0 && t - o.Real("open_since") < HUNG_TOOL && o.Str("kind") == "claude")
        {
            return "busy";
        }
        if (shells.Count > 0)
        {
            if (o.Truthy("in_turn"))
            {
                return "busy";
            }
            if (t - Math.Max(o.Real("stopped_at"), o.Real("last_active")) < BACKGROUND_MAX)
            {
                return "background";
            }
            return "stale-background";
        }
        if (o.Str("kind") == "claude" && o.Truthy("hooked") && !o.Truthy("in_turn"))
        {
            var latest = Math.Max(o.Real("stopped_at"), Math.Max(o.Real("last_active"), o.Real("last_shell_seen")));
            return t - latest < STOP_GRACE ? "working" : "idle";
        }
        if (o.Str("kind") == "claude" && !o.Truthy("hooked") && o.Int("pid") != 0)
        {
            var idleSince = registry_idle_since(o.Int("pid"));
            if (idleSince != 0)
            {
                var latest = Math.Max(idleSince, Math.Max(o.Real("last_active"), o.Real("last_shell_seen")));
                return t - latest < STOP_GRACE ? "working" : "idle";
            }
        }
        if (o.Int("open_tools") > 0 && o.Real("open_since") != 0 && t - o.Real("open_since") >= HUNG_TOOL)
        {
            return "hung";
        }
        double limit = o.Str("kind") == "claude" ? INTURN_SILENCE : CLI_SILENCE;
        var last = Math.Max(o.Real("last_active"), o.Real("last_shell_seen"));
        return t - last < limit ? "working" : "silent";
    }

    /// <summary>
    /// When a Claude with no hooks went idle, from Claude Code's own registry; 0 while it works or when the entry says nothing.
    /// A session started outside the project runs none of its hooks, so this is the only sign that its turn ended.
    /// </summary>
    internal double registry_idle_since(long pid)
    {
        object? loaded;
        try
        {
            loaded = PyJson.Loads(ReadSharedText(PyPath.Join(_paths.ClaudeSessionsDir, D(pid) + ".json")));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PyException or DecoderFallbackException)
        {
            return 0;
        }

        if (loaded is not PyDict entry || entry.Get("pid") is not long entryPid || entryPid != pid || !Same(entry.Get("status"), "idle"))
        {
            return 0;
        }

        return entry.Get("statusUpdatedAt") switch
        {
            long milliseconds => milliseconds / 1000.0,
            double milliseconds => milliseconds / 1000,
            _ => 0,
        };
    }

    private static List<DbRow> lane_turn_waiters(OrchDb db, DbRow g)
    {
        var held = grant_resources(g);
        return queued_grants(db).Where(q => q.Str("owner") != g.Str("owner") && conflicts(grant_resources(q), held)).ToList();
    }

    /// <summary>How long the user's last hold sat inside this grant: the turn clock stands still for it.</summary>
    private static double last_hold_inside(OrchDb db, DbRow g)
    {
        var h = hold_get(db);
        var released = PyValue.Num(PyValue.Or(h.Get("released_at"), 0L));
        var since = PyValue.Num(PyValue.Or(h.Get("last_since"), 0L));
        return released != 0 && since != 0 ? Math.Max(0, released - Math.Max(since, g.Real("acquired_at"))) : 0;
    }

    /// <summary>
    /// When a holder's turn on the lane ends, 0 while it has no limit. With nobody waiting a hold has no limit; with someone
    /// waiting it has LANE_TURN from when it was granted, and always LANE_TURN_NOTICE from when the first of them queued.
    /// </summary>
    public static double lane_turn_due(OrchDb db, DbRow g)
    {
        if (g.Truthy("implicit") || g.Str("state") != "active" || !LaneX(grant_resources(g)))
        {
            return 0;
        }

        if (db.MetaGet("lane-turn", "on") != "on" || hold_active(db))
        {
            return 0;
        }

        var waiters = lane_turn_waiters(db, g);
        if (waiters.Count == 0)
        {
            return 0;
        }

        return Math.Max(g.Real("acquired_at") + LANE_TURN, waiters.Min(q => q.Real("queued_at")) + LANE_TURN_NOTICE) + last_hold_inside(db, g);
    }

    /// <summary>Seconds a holder is past its turn on the lane, 0 while it has time.</summary>
    public static double lane_turn_overrun(OrchDb db, DbRow g, double t)
    {
        var due = lane_turn_due(db, g);
        return due != 0 ? Math.Max(0, t - due) : 0;
    }

    /// <summary>
    /// A holder past its turn is refused its next lane command, so it can only finish. The lane comes back once it is past
    /// LANE_TURN_GRACE with no command running, and at LANE_TURN_HARD_STOP whatever it is doing; a running build is still waited out.
    /// </summary>
    private static bool lane_turn_ended(OrchDb db, Snapshot snap, DbRow g, double t)
    {
        var over = lane_turn_overrun(db, g, t);
        if (over == 0)
        {
            return false;
        }

        if (over >= LANE_TURN_HARD_STOP)
        {
            return true;
        }

        var o = get_owner(db, g.Str("owner"));
        if (o is null)
        {
            return true;
        }

        var isRunning = o.Truthy("hooked") ? o.Int("open_tools") > 0 : o.Int("pid") != 0 && snap.ToolShells(o.Int("pid")).Count > 0;
        return over >= LANE_TURN_GRACE && !isRunning;
    }

    private static string lane_turn_text(OrchDb db, DbRow g, double t)
    {
        var id8 = PyStr.Head(g.Str("id"), 8);
        return "ORCHESTRATOR: your turn on the lane is over: " + g.Str("kind") + " grant " + id8 + " has held it " + D((long)Math.Floor((t - g.Real("acquired_at")) / 60))
            + " min and " + D(lane_turn_waiters(db, g).Count) + " agent(s) are waiting.\nYour command was NOT run. Release it now: " + ORCH_CMD + " finish --id " + id8
            + " --evidence \"<what is proven, PIE stopped>\"\nFix your test script or code with the lane released, then `" + ORCH_CMD + " acquire --kind " + g.Str("kind")
            + " --purpose \"...\" --wait 540` to queue again for one prepared run.";
    }

    private static string lane_plan_text(DbRow g)
    {
        return "PLAN: one prepared run, then finish --id " + PyStr.Head(g.Str("id"), 8) + ". Write fixes and new scripts after you release, then queue again; "
            + "every minute here is a minute everyone behind you waits.";
    }

    private string queued_label(OrchDb db, DbRow q)
    {
        var o = get_owner(db, q.Str("owner"));
        var name = o is not null ? PyStr.Head(PyStr.Strip(o.Str("title")), 40) : "";
        return (name.Length > 0 ? name : q.Str("owner")) + " (queued " + ago(q.Real("queued_at")) + ")";
    }

    /// <summary>
    /// Shows a lane holder its clock: once when someone queues behind it and its turn starts counting, and once more with
    /// LANE_TURN_WARN or less left, so it can fit its run inside the turn instead of learning the limit from a refusal.
    /// </summary>
    private string lane_turn_note(OrchDb db, string owner)
    {
        var t = now();
        foreach (var g in db.Query("SELECT * FROM grants WHERE owner=? AND state='active' AND implicit=0 ORDER BY seq", owner))
        {
            var due = lane_turn_due(db, g);
            if (due == 0 || t >= due)
            {
                continue;
            }

            var left = due - t;
            long level = left <= LANE_TURN_WARN ? 2 : 1;
            var evidence = EvidenceOf(g);
            var noted = evidence.Get("turnNoted");
            if (PyValue.Truthy(noted) && PyValue.Num(noted) >= level)
            {
                continue;
            }

            evidence["turnNoted"] = level;
            db.Execute("UPDATE grants SET evidence=? WHERE id=?", PyJson.Dumps(evidence), g.Str("id"));
            var waiting = lane_turn_waiters(db, g).Count;
            var minutes = (long)Math.Floor((left + 59) / 60);
            var id8 = PyStr.Head(g.Str("id"), 8);
            journal(owner, "turn-note", id8 + " " + g.Str("kind") + ": " + D(waiting) + " queued, " + D(minutes) + " min left");
            return "[orchestrator] " + D(waiting) + " agent(s) queued behind your " + g.Str("kind") + " grant " + id8 + ": your turn on the lane ends in "
                + D(minutes) + " min. After that your next lane command is refused and only `" + ORCH_CMD + " finish --id " + id8
                + "` works, so fit the rest of this run inside it.";
        }

        return "";
    }

    private string lane_patch_note(OrchDb db, string owner, string path)
    {
        var lowered = path.ToLowerInvariant();
        if (!PATCH_NOTE_EXTENSIONS.Any(extension => lowered.EndsWith(extension, StringComparison.Ordinal)) || hold_active(db))
        {
            return "";
        }

        foreach (var g in db.Query("SELECT * FROM grants WHERE owner=? AND state='active' AND implicit=0 ORDER BY seq", owner))
        {
            var evidence = EvidenceOf(g);
            if (PyValue.Truthy(evidence.Get("patchNoted")) || !HasLane(grant_resources(g)))
            {
                continue;
            }

            var waiters = lane_turn_waiters(db, g);
            if (waiters.Count == 0)
            {
                continue;
            }

            evidence["patchNoted"] = true;
            db.Execute("UPDATE grants SET evidence=? WHERE id=?", PyJson.Dumps(evidence), g.Str("id"));
            var id8 = PyStr.Head(g.Str("id"), 8);
            journal(owner, "patch-note", id8 + " " + g.Str("kind") + ": " + D(waiters.Count) + " queued, " + path);
            var names = string.Join(", ", waiters.Take(PATCH_NOTE_NAMES_SHOWN).Select(q => queued_label(db, q)));
            var more = waiters.Count - PATCH_NOTE_NAMES_SHOWN;
            return "[orchestrator] You hold the lane (" + g.Str("kind") + " grant " + id8 + ") and changed a script or C++ with " + names
                + (more > 0 ? " and " + D(more) + " more" : "") + " behind you. A fix can wait: `" + ORCH_CMD + " finish --id " + id8
                + " --evidence \"<what is proven>\"`, write it after you release, then queue again. If you need the live run to "
                + "investigate, carry on: this is a note, and it shows once per grant.";
        }

        return "";
    }

    public static bool queue_entry_alive(string state)
    {
        return WORKING_STATES.Contains(state) || state == "stale-background";
    }

    // ---------------------------------------------------------------- grants

    public static PyDict grant_resources(DbRow g)
    {
        var raw = g.Str("resources");
        return PyValue.AsDict(PyJson.Loads(raw.Length > 0 ? raw : "{}"));
    }

    private static bool Same(object? a, object? b)
    {
        return PyValue.PyEquals(a, b);
    }

    public static bool covers(PyDict held, PyDict need)
    {
        return need.All(pair => Same(held.Get(pair.Key), "X") || Same(held.Get(pair.Key), pair.Value));
    }

    public static bool conflicts(PyDict a, PyDict b)
    {
        foreach (var (res, mode) in a)
        {
            var other = b.Get(res);
            if (PyValue.Truthy(other) && (Same(mode, "X") || Same(other, "X")))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasLane(PyDict resources)
    {
        return PyValue.Truthy(resources.Get("lane"));
    }

    private static bool LaneX(PyDict resources)
    {
        return Same(resources.Get("lane"), "X");
    }

    public static List<DbRow> active_grants(OrchDb db)
    {
        return db.Query("SELECT * FROM grants WHERE state IN ('active','releasing') ORDER BY seq");
    }

    public static List<DbRow> queued_grants(OrchDb db)
    {
        return db.Query("SELECT * FROM grants WHERE state='queued' ORDER BY seq");
    }

    public static DbRow? lane_holder(OrchDb db)
    {
        foreach (var g in active_grants(db))
        {
            if (LaneX(grant_resources(g)))
            {
                return g;
            }
        }
        return null;
    }

    private static DbRow? GrantById(OrchDb db, string id)
    {
        return db.QueryOne("SELECT * FROM grants WHERE id=?", id);
    }

    // ---------------------------------------------------------------- human hold

    public static PyDict hold_get(OrchDb db)
    {
        var raw = db.MetaGet("human_hold", "") ?? "";
        return PyValue.AsDict(PyJson.Loads(raw.Length > 0 ? raw : "{}"));
    }

    public static bool hold_active(OrchDb db)
    {
        return PyValue.Truthy(hold_get(db).Get("on"));
    }

    private static void hold_set(OrchDb db, PyDict h)
    {
        db.MetaSet("human_hold", PyJson.Dumps(h));
    }

    private string hold_reason(PyDict h)
    {
        var reason = h.Get("reason");
        return "the user (" + PyValue.ToStr(PyValue.Or(h.Get("by"), "user")) + ") has taken the editor"
            + (PyValue.Truthy(reason) ? ": \"" + PyStr.Head(PyValue.AsStr(reason), 120) + "\"" : "")
            + " - held for " + ago(h.Get("since")).Replace(" ago", "");
    }

    private static List<object?> PausedList(PyDict h)
    {
        return PyValue.Or(h.Get("paused"), new List<object?>()) as List<object?> ?? [];
    }

    /// <summary>Everyone the hold turned away hears about the release.</summary>
    private static void hold_note_paused(OrchDb db, PyDict h, string? owner)
    {
        if (!string.IsNullOrEmpty(owner) && !PausedList(h).Any(p => Same(p, owner)))
        {
            var paused = new List<object?>(PausedList(h)) { owner };
            h["paused"] = paused;
            hold_set(db, h);
        }
    }

    private string hold_pause_text(OrchDb db, PyDict h, string owner)
    {
        var held = owner_long_grants(db, owner).Where(g => g.Str("state") == "active" && HasLane(grant_resources(g))).ToList();
        var keep = held.Count > 0
            ? " Your " + held[0].Str("kind") + " grant " + PyStr.Head(held[0].Str("id"), 8) + " stays yours while you wait; do not finish it unless you are giving the work up."
            : "";
        return "ORCHESTRATOR: PAUSED - " + hold_reason(h) + ".\nYour command was NOT run. While the user holds the editor no agent may use it, "
            + "build, start PIE or test processes, or p4 sync." + keep + " Wait with `" + ORCH_CMD + " hold wait` (it blocks up to 9 minutes and prints RELEASED "
            + "when the user lets go; repeat it until then) and do independent work meanwhile: reading, searching, editing and "
            + "-singlefile compiles still work. Only the user lifts the hold; never work around it.";
    }

    /// <summary>The editor's own button runs orch under UnrealEditor, which an agent may have launched; the editor wins.</summary>
    private bool caller_is_agent(Snapshot snap)
    {
        foreach (var p in snap.Ancestors(_env.CurrentPid))
        {
            if (p.Name is "unrealeditor.exe" or "unrealeditor-cmd.exe")
            {
                return false;
            }
        }
        var (_, proc) = _env.FindAgentProcess(snap);
        return proc is not null;
    }

    /// <summary>Things holding the lane that no grant accounts for (a build or PIE started outside the protocol).</summary>
    private List<string> occupants(OrchDb db, Snapshot snap, PyDict needs)
    {
        var found = new List<string>();
        if (!Same(needs.Get("lane"), "X"))
        {
            return found;
        }
        var attributed = new HashSet<long>();
        foreach (var row in db.Query("SELECT p.pid FROM procs p JOIN grants g ON g.id=p.grant_id WHERE g.state IN ('active','releasing') AND p.gone_at=0"))
        {
            attributed.Add(row.Int("pid"));
        }
        foreach (var (p, kind) in UnrealProcesses.List(snap, PROJECT_INFO))
        {
            if (kind == "ubt" && !attributed.Contains(p.Pid))
            {
                var age = now() - _ticks_to_epoch(snap.Start(p.Pid));
                if (age < UNREGISTERED_BUILD_MAX)
                {
                    found.Add("an unregistered UnrealBuildTool (pid " + D(p.Pid) + ", running " + D((long)Math.Truncate(age)) + "s) - it will finish on its own");
                }
            }
        }
        var pieEditor = unclaimed_pie_editor(db, snap, now());
        if (pieEditor is not null)
        {
            found.Add("PIE is running in editor " + PyValue.ToStr(pieEditor) + " with no grant (a human, or an agent outside the protocol); "
                + "it is stopped automatically once nobody has touched the keyboard for " + D(HUMAN_IDLE_FOR_ORPHAN_PIE / 60) + " min");
        }
        return found;
    }

    /// <summary>
    /// The editor a PIE no grant accounts for is up in, null if there is none. The editor's own report is live where the probe can be a minute old, and a PIE
    /// that came up during a grant is that grant's concern until it ends. A map load blocks the ticker that writes the report, so 'up' is believed for
    /// FROZEN_EDITOR_SECONDS, past which the editor is someone's emergency, not a PIE. With no fresh report, the probe decides.
    /// </summary>
    private object? unclaimed_pie_editor(OrchDb db, Snapshot snap, double t)
    {
        if (lane_holder(db) is null)
        {
            foreach (var (pid, _) in UnrealProcesses.EditorRows(snap, PROJECT_INFO))
            {
                var report = read_editor_report(pid);
                if (report is not null && report.Get("pie") is true && t - PyValue.Num(report.Get("at")) < FROZEN_EDITOR_SECONDS)
                {
                    return (long)pid;
                }
            }
        }
        var probe = MetaDict(db, "pie_probe");
        var probePid = probe.Get("editor_pid");
        var isToldOtherwise = editor_report(probePid is long known ? known : 0, t) is not null;
        if (PyValue.Truthy(probe.Get("running")) && t - PyValue.Num(probe.Get("at", 0L)) < PIE_PROBE_TTL * 3 && !isToldOtherwise)
        {
            return PyValue.Truthy(probePid) ? probePid : 0L;
        }
        return null;
    }

    private static PyDict MetaDict(OrchDb db, string key)
    {
        var raw = db.MetaGet(key, "{}") ?? "";
        return PyValue.AsDict(PyJson.Loads(raw.Length > 0 ? raw : "{}"));
    }

    /// <summary>(ok, reason). Strict FIFO among conflicting requests, except a head that leaves a free slot unclaimed.</summary>
    private (bool Ok, string Why) grantable(OrchDb db, Snapshot snap, PyDict need, string owner, long? seq = null, double t = 0)
    {
        if (t == 0)
        {
            t = now();
        }
        if (PyValue.Truthy(need.Get("lane")))
        {
            var h = hold_get(db);
            if (PyValue.Truthy(h.Get("on")))
            {
                return (false, hold_reason(h));
            }
        }
        foreach (var g in active_grants(db))
        {
            if (g.Str("owner") == owner)
            {
                continue;
            }
            if (conflicts(need, grant_resources(g)))
            {
                return (false, "held by " + describe(db, snap, g));
            }
        }
        foreach (var q in queued_grants(db))
        {
            if (seq is not null && q.Int("seq") >= seq.Value)
            {
                break;
            }
            if (q.Str("owner") == owner)
            {
                continue;
            }
            if (conflicts(need, grant_resources(q)))
            {
                if (q.Real("claimable_since") != 0 && t - q.Real("claimable_since") > HEAD_GRACE)
                {
                    continue;
                }
                return (false, "queued ahead of you: " + describe(db, snap, q));
            }
        }
        var occ = occupants(db, snap, need);
        if (occ.Count > 0)
        {
            return (false, occ[0]);
        }
        return (true, "");
    }

    private string describe(OrchDb db, Snapshot snap, DbRow g)
    {
        var o = get_owner(db, g.Str("owner"));
        var state = o is not null ? owner_state(o, snap) : "unknown";
        var since = g.Real("acquired_at") != 0 ? g.Real("acquired_at") : g.Real("queued_at");
        var what = g.Truthy("implicit")
            ? "command: " + PyStr.Head(g.Str("last_command").Length > 0 ? g.Str("last_command") : g.Str("tool"), 90)
            : PyStr.Head(g.Str("purpose"), 140);
        return PyStr.Head(g.Str("id"), 8) + " | " + g.Str("kind") + " | " + g.Str("phase") + " | owner=" + g.Str("owner") + " [" + state + "] | " + what
            + " | expected " + D(g.Int("minutes")) + " min | since " + ago(since);
    }

    private DbRow new_grant(OrchDb db, string owner, string kind, string purpose = "", string requirements = "", long minutes = 15, string state = "queued",
        bool @implicit = false, string tool = "", string command = "")
    {
        var gid = Uuid4Hex();
        var t = now();
        db.Execute("""
            INSERT INTO grants(id, owner, kind, resources, purpose, requirements, minutes, state, phase, implicit,
            	tool, queued_at, acquired_at, updated_at, last_command) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
            """,
            gid, owner, kind, PyJson.Dumps(KindResources(kind)), purpose, requirements, minutes, state,
            state == "active" ? "preparing" : "queued", @implicit ? 1L : 0L, tool, t, state == "active" ? t : 0L, t, PyStr.Head(command, 400));
        return GrantById(db, gid)!;
    }

    private DbRow activate(OrchDb db, DbRow g, string how)
    {
        db.Execute("UPDATE grants SET state='active', phase='preparing', acquired_at=?, updated_at=?, claimable_since=0 WHERE id=?", now(), now(), g.Str("id"));
        journal(g.Str("owner"), "grant", PyStr.Head(g.Str("id"), 8) + " " + g.Str("kind") + " "
            + PyStr.Head(g.Str("purpose").Length > 0 ? g.Str("purpose") : g.Str("last_command"), 80) + " (" + how + ")");
        return GrantById(db, g.Str("id"))!;
    }

    private void begin_release(OrchDb db, DbRow g, string reason, bool abnormal)
    {
        var ev = EvidenceOf(g);
        ev["abnormal"] = abnormal;
        db.Execute("UPDATE grants SET state='releasing', release_reason=?, updated_at=?, evidence=? WHERE id=?", reason, now(), PyJson.Dumps(ev), g.Str("id"));
        if (!g.Truthy("implicit") || abnormal)
        {
            journal(g.Str("owner"), "release", PyStr.Head(g.Str("id"), 8) + " " + g.Str("kind") + ": " + reason);
        }
    }

    private static PyDict EvidenceOf(DbRow g)
    {
        var raw = g.Str("evidence");
        return PyValue.AsDict(PyJson.Loads(raw.Length > 0 ? raw : "{}"));
    }

    private void finish_release(OrchDb db, string gId, string phase = "finished")
    {
        db.Execute("UPDATE grants SET state='done', phase=?, released_at=?, updated_at=? WHERE id=?", phase, now(), now(), gId);
        db.Execute("""
            DELETE FROM grants WHERE state='done' AND id NOT IN
            	(SELECT id FROM grants WHERE state='done' ORDER BY released_at DESC LIMIT 200)
            """);
    }

    // ---------------------------------------------------------------- acquisition

    private static List<DbRow> owner_long_grants(OrchDb db, string owner)
    {
        return db.Query("SELECT * FROM grants WHERE owner=? AND state IN ('active','releasing','queued') ORDER BY seq", owner)
            .Where(g => LONG_KINDS.Contains(g.Str("kind")) && !g.Truthy("implicit")).ToList();
    }

    /// <summary>Create or reuse this owner's grant. Waiting while holding a different grant is refused: that is how deadlocks form.</summary>
    private (DbRow? Grant, string Error) request(OrchDb db, Snapshot snap, string owner, string kind, string purpose, string requirements = "",
        long minutes = 15, string? grantId = null, bool keep = false)
    {
        var need = KindResources(kind);
        var mine = owner_long_grants(db, owner).Where(g => g.Str("state") != "releasing").ToList();
        if (!string.IsNullOrEmpty(grantId))
        {
            var matching = mine.Where(g => g.Str("id").StartsWith(grantId, StringComparison.Ordinal)).ToList();
            if (matching.Count > 0)
            {
                mine = matching;
            }
        }
        foreach (var g in mine)
        {
            var held = grant_resources(g);
            if (covers(held, need))
            {
                return (g, "");
            }
            if (g.Str("state") == "queued")
            {
                db.Execute("UPDATE grants SET kind=?, resources=?, purpose=? WHERE id=?", kind, PyJson.Dumps(need), purpose.Length > 0 ? purpose : g.Str("purpose"), g.Str("id"));
                return (GrantById(db, g.Str("id")), "");
            }
            var (ok, why) = grantable(db, snap, need, owner);
            if (!ok)
            {
                return (null, "you hold " + g.Str("kind") + " grant " + PyStr.Head(g.Str("id"), 8) + " and are asking for " + kind + ", which is not free (" + why
                    + "). Waiting while holding a grant is refused because that is how deadlocks form: finish " + PyStr.Head(g.Str("id"), 8)
                    + " first, or carry on with it.");
            }
            var merged = held.Copy();
            foreach (var (r, m) in need)
            {
                if (!Same(merged.Get(r), "X"))
                {
                    merged[r] = m;
                }
            }
            db.Execute("UPDATE grants SET resources=?, kind=? WHERE id=?", PyJson.Dumps(merged), Same(need.Get("lane"), "X") ? kind : g.Str("kind"), g.Str("id"));
            return (GrantById(db, g.Str("id")), "");
        }
        var created = new_grant(db, owner, kind, purpose, requirements, minutes);
        if (keep)
        {
            db.Execute("UPDATE grants SET keep_processes=1 WHERE id=?", created.Str("id"));
        }
        journal(owner, "queue", PyStr.Head(created.Str("id"), 8) + " " + kind + " " + PyStr.Head(purpose, 100));
        return (created, "");
    }

    private (DbRow? Grant, string Why) try_activate(OrchDb db, Snapshot snap, DbRow g)
    {
        if (g.Str("state") == "active")
        {
            return (g, "");
        }
        var (ok, why) = grantable(db, snap, grant_resources(g), g.Str("owner"), g.Int("seq"));
        if (!ok)
        {
            return (null, why);
        }
        return (activate(db, g, "acquired"), "");
    }

    internal static long queue_position(OrchDb db, DbRow g)
    {
        long pos = 1;
        foreach (var q in queued_grants(db))
        {
            if (q.Str("id") == g.Str("id"))
            {
                return pos;
            }
            if (conflicts(grant_resources(q), grant_resources(g)))
            {
                pos++;
            }
        }
        return pos;
    }
}
