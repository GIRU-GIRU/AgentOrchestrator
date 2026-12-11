using AgentManager.Orchestrator.Cli;
using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator;

public sealed partial class Orchestrator
{
    // ---------------------------------------------------------------- CLI

    private (string Owner, string Kind, long Pid) cli_owner(ParsedArgs args, Snapshot snap)
    {
        // Any model or client can take part: one the orchestrator does not recognise names itself.
        if (!string.IsNullOrEmpty(args.StrOrNull("as_name")))
        {
            return ("agent:" + PyStr.Strip(args.Str("as_name")).ToLowerInvariant(), "other", args.Int("owner_pid"));
        }
        var (kind, proc) = _env.FindAgentProcess(snap);
        if (!string.IsNullOrEmpty(args.StrOrNull("owner")))
        {
            var pid = args.Int("owner_pid") != 0 ? args.Int("owner_pid") : proc?.Pid ?? 0;
            return (args.Str("owner"), kind ?? "other", pid);
        }
        if (proc is not null && kind is not null)
        {
            return (owner_key(kind, snap, proc), kind, proc.Pid);
        }
        var env = _env.GetEnv("ORCH_OWNER");
        if (!string.IsNullOrEmpty(env))
        {
            return (env, "other", args.Int("owner_pid"));
        }
        var detached = args.StrOrNull("action") == "guard" ? detached_agent(snap) : null;
        if (detached is not null)
        {
            args.Set("detached", true);
            return (owner_key("claude", snap, detached), "claude", detached.Pid);
        }
        throw new OrchExit(1, "ORCHESTRATOR: cannot tell which agent you are. Pass --as <your name>, or --owner <stable-unique-id> "
            + "(e.g. codex:<session>) and --owner-pid <your agent process id> if you know it.");
    }

    /// <summary>
    /// The Claude that started a background chain, once the tool shell between them has exited and cut the process tree: the variable it set
    /// in that shell is all that is left. A human's terminal has none.
    /// </summary>
    private Proc? detached_agent(Snapshot snap)
    {
        var value = _env.GetEnv("CLAUDE_PID");
        var p = int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid) ? snap.Get(pid) : null;
        return p is { Name: "claude.exe" or "claude" } ? p : null;
    }

    private static DbRow? find_grant(OrchDb db, string owner, string? gid, params string[] states)
    {
        var marks = string.Join(",", states.Select(_ => "?"));
        var rows = db.Query("SELECT * FROM grants WHERE state IN (" + marks + ") ORDER BY seq", states.Cast<object?>().ToArray());
        rows = !string.IsNullOrEmpty(gid)
            ? rows.Where(g => g.Str("id").StartsWith(gid, StringComparison.Ordinal)).ToList()
            : rows.Where(g => g.Str("owner") == owner && !g.Truthy("implicit")).ToList();
        return rows.Count > 0 ? rows[^1] : null;
    }

    private static string Fmt(string format, params object?[] args)
    {
        return PyFormat.Percent(format, args);
    }

    private int cmd_status(OrchDb db, Snapshot snap, bool json, bool probe, long history)
    {
        tick(db, snap);
        if (probe && lane_holder(db) is null)
        {
            refresh_pie_probe(db, snap, true);
        }
        if (json)
        {
            Out.Print(ReadTextFile(_paths.MirrorPath, stripBom: false));
            return 0;
        }
        Out.Print("ORCHESTRATOR status (" + iso(now()) + ")");
        var h = hold_get(db);
        if (PyValue.Truthy(h.Get("on")))
        {
            Out.Print("  HOLD     " + hold_reason(h) + " - lane commands wait; `" + ORCH_CMD + " hold off` releases it");
        }
        var grants = active_grants(db);
        if (grants.Count == 0)
        {
            Out.Print("  grants: none - the lane is free");
        }
        foreach (var g in grants)
        {
            Out.Print("  GRANT    " + describe(db, snap, g) + (g.Str("state") == "releasing" ? "  [releasing: " + g.Str("release_reason") + "]" : ""));
        }
        foreach (var q in queued_grants(db))
        {
            Out.Print("  QUEUED   #" + D(queue_position(db, q)) + " " + describe(db, snap, q));
        }
        foreach (var item in occupants(db, snap, new PyDict { ["lane"] = "X" }))
        {
            Out.Print("  OCCUPANT " + item);
        }
        foreach (var (p, kind) in UnrealProcesses.List(snap, PROJECT_INFO))
        {
            var row = db.QueryOne("SELECT owner, grant_id FROM procs WHERE pid=? AND gone_at=0", (long)p.Pid);
            Out.Print(Fmt("  PROCESS  %-6d %-24s %-10s %s", (long)p.Pid, p.Name, kind,
                row is not null && row.Str("owner").Length > 0 ? "owner=" + row.Str("owner") + " grant=" + PyStr.Head(row.Str("grant_id"), 8) : ""));
        }
        var pie = MetaDict(db, "pie_probe");
        if (PyValue.Truthy(pie.Get("at")))
        {
            Out.Print("  PIE      " + (PyValue.Truthy(pie.Get("running")) ? "RUNNING" : "not running") + " (probed " + ago(pie.Get("at")) + ")");
        }
        foreach (var o in db.Query("SELECT * FROM owners WHERE dead_at=0 ORDER BY last_active DESC"))
        {
            var st = owner_state(o, snap);
            if (st == "dead")
            {
                continue;
            }
            Out.Print(Fmt("  AGENT    %-36s %-16s active %s%s", o.Str("owner"), st, ago(PyValue.Num(PyMax(o["last_active"], o["last_shell_seen"]))),
                o.Truthy("open_tools") ? " | open tool: " + o.Str("open_desc") : ""));
        }
        foreach (var task in db.Query("SELECT * FROM tasks WHERE state NOT IN ('done','cancelled','expired') ORDER BY updated DESC LIMIT 15"))
        {
            Out.Print(Fmt("  TASK     %s %-11s %-36s %s%s", PyStr.Head(task.Str("id"), 8), task.Str("state"), task.Str("owner"), PyStr.Head(task.Str("title"), 80),
                task.Str("blocked_on").Length > 0 ? " | blocked on " + task.Str("blocked_on") + ": " + PyStr.Head(task.Str("why"), 80) : ""));
        }
        foreach (var g in db.Query("SELECT * FROM grants WHERE state='done' AND implicit=0 ORDER BY released_at DESC LIMIT " + D(Math.Max(0, history))))
        {
            Out.Print(Fmt("  DONE     %s %-6s %-9s %-9s %s | %s", PyStr.Head(g.Str("id"), 8), g.Str("kind"), g.Str("phase"), ago(g.Real("released_at")), g.Str("owner"),
                PyStr.Head(g.Str("release_reason").Length > 0 ? g.Str("release_reason") : g.Str("purpose"), 110)));
        }
        Out.Print("  daemon pid " + PyValue.ToStr(db.MetaGet("daemon_pid", "-")) + " | resurrection " + PyValue.ToStr(db.MetaGet("resurrect", "on"))
            + " | journal " + _paths.EventsPath);
        return 0;
    }

    private int cmd_acquire(OrchDb db, Snapshot snap, ParsedArgs args, string owner, long waitDefault)
    {
        var wait = args.IntOrNull("wait") ?? waitDefault;
        var deadline = args.Bool("until_granted") ? double.PositiveInfinity : now() + Math.Max(0, wait);
        var id = args.StrOrNull("id");
        DbRow? g = null;
        var early = db.Tx(() =>
        {
            touch_owner(db, owner);
            reconcile(db, snap);
            var existing = !string.IsNullOrEmpty(id) ? find_grant(db, owner, id, "queued", "active") : null;
            if (existing is not null && existing.Str("owner") != owner)
            {
                Err.Print("ORCHESTRATOR: grant " + id + " belongs to " + existing.Str("owner") + ".");
                return 2;
            }
            if (!string.IsNullOrEmpty(id) && existing is null)
            {
                Err.Print("ORCHESTRATOR: you have no queued/active grant " + id + " (it was dropped because you stopped working, or it finished). "
                    + "Run acquire again without --id.");
                return 2;
            }
            if (existing is null && args.Str("purpose").Length == 0)
            {
                Err.Print("ORCHESTRATOR: --purpose \"<agent/task: why>\" is required for a new request.");
                return 2;
            }
            var kind = existing is not null && !args.Bool("kind_given") ? existing.Str("kind") : args.Str("kind");
            var purpose = args.Str("purpose").Length > 0 ? args.Str("purpose") : existing is not null ? existing.Str("purpose") : "";
            var (requested, err) = request(db, snap, owner, kind, purpose, args.Str("requirements"), args.Int("minutes"), existing?.Str("id"), args.Bool("keep_processes"));
            if (err.Length > 0)
            {
                Err.Print("ORCHESTRATOR: " + err);
                return 2;
            }
            g = requested;
            return -1;
        });
        if (early >= 0)
        {
            return early;
        }
        while (true)
        {
            var current = snap;
            db.Tx(() => reconcile(db, current, true));
            settle(db, snap);
            if (LaneX(grant_resources(g!)) && lane_holder(db) is null)
            {
                refresh_pie_probe(db, snap);
            }
            DbRow? got = null;
            var why = "";
            long pos = 0;
            var msgs = new List<string>();
            var dropped = db.Tx(() =>
            {
                touch_owner(db, owner);
                g = GrantById(db, g!.Str("id"));
                if (g is null || g.Str("state") is not ("queued" or "active"))
                {
                    Err.Print("ORCHESTRATOR: your request " + PyStr.Head(g?.Str("id") ?? "", 8) + " was dropped (" + (g?.Str("release_reason") ?? "") + "). Acquire again.");
                    return true;
                }
                (got, why) = try_activate(db, current, g);
                pos = got is not null ? 0 : queue_position(db, g);
                // --until-granted runs in the background and promises exit 0 or 2; the hooks deliver its owner's messages.
                if (got is null && !args.Bool("until_granted"))
                {
                    msgs = messages_for_waiter(db, owner);
                }
                return false;
            });
            if (dropped)
            {
                return 2;
            }
            if (got is not null)
            {
                Out.Print("GRANTED " + describe(db, snap, got));
                Out.Print("id=" + got.Str("id") + "  finish with: " + ORCH_CMD + " finish --id " + PyStr.Head(got.Str("id"), 8) + " --evidence \"<PIE stopped, nothing in flight>\"");
                if (LaneX(grant_resources(got)))
                {
                    Out.Print("TURN: " + D(LANE_TURN / 60) + " min on the lane once another agent queues, then your next lane command is refused.");
                }

                if (HasLane(grant_resources(got)))
                {
                    Out.Print(lane_plan_text(got));
                }

                var h = hold_get(db);
                if (PyValue.Truthy(h.Get("on")) && HasLane(grant_resources(got)))
                {
                    Out.Print("PAUSED: " + hold_reason(h) + ". The grant is yours, but its commands wait until the user releases the editor (`" + ORCH_CMD + " hold wait`).");
                }
                print_build_advice(got);
                write_mirror(db, snap);
                return 0;
            }
            if (msgs.Count > 0 || now() >= deadline)
            {
                foreach (var msg in msgs)
                {
                    Out.Print(msg);
                }
                Out.Print("WAITING #" + D(pos) + " " + describe(db, snap, g!));
                Out.Print("blocked by: " + why);
                Out.Print("id=" + g!.Str("id") + "  re-run `" + ORCH_CMD + " acquire --id " + PyStr.Head(g.Str("id"), 8) + " --wait 540` to keep your place; do independent work in between.");
                Out.Print("To be woken once instead of polling, run `" + ORCH_CMD + " acquire --id " + PyStr.Head(g.Str("id"), 8) + " --until-granted` in the background: exit 0 granted, 2 dropped.");
                print_build_advice(g);
                write_mirror(db, snap);
                return 3;
            }
            _env.Sleep(3);
            snap = SNAPSHOT();
        }
    }

    private int cmd_finish(OrchDb db, Snapshot snap, ParsedArgs args, string owner, bool cancel)
    {
        var id = args.StrOrNull("id");
        var evidence = args.Str("evidence");
        var keepProcesses = args.Bool("keep_processes");
        var keepPie = args.Bool("keep_pie");
        DbRow? g = null;
        var verdict = "";
        var isKept = false;
        var early = db.Tx(() =>
        {
            touch_owner(db, owner);
            g = cancel ? find_grant(db, owner, id, "queued") : find_grant(db, owner, id, "active", "queued");
            if (g is null)
            {
                Err.Print("ORCHESTRATOR: no matching grant of yours" + (!string.IsNullOrEmpty(id) ? " " + id : "") + " (already finished or reclaimed?).");
                return 2;
            }
            if (g.Str("owner") != owner)
            {
                Err.Print("ORCHESTRATOR: grant " + PyStr.Head(g.Str("id"), 8) + " belongs to " + g.Str("owner") + ". Only its owner finishes it; a stopped owner is reclaimed automatically.");
                return 2;
            }
            var ev = EvidenceOf(g);
            if (evidence.Length > 0)
            {
                ev["idleEvidence"] = evidence;
            }
            db.Execute("UPDATE grants SET evidence=?, keep_processes=? WHERE id=?", PyJson.Dumps(ev), keepProcesses || g.Truthy("keep_processes") ? 1L : 0L, g.Str("id"));
            if (g.Str("state") == "queued")
            {
                db.Execute("UPDATE grants SET state='done', phase='cancelled', released_at=?, release_reason='cancelled by owner' WHERE id=?", now(), g.Str("id"));
                journal(owner, "cancel", PyStr.Head(g.Str("id"), 8));
                Out.Print("CANCELLED " + g.Str("id"));
                write_mirror(db, snap);
                return 0;
            }
            if (keepProcesses)
            {
                db.Execute("UPDATE procs SET handed_to_user=1 WHERE grant_id=? AND gone_at=0", g.Str("id"));
            }
            // Only the kinds that run PIE: a Build or Sync grant must not end a PIE the user started meanwhile.
            var holdsLane = LaneX(grant_resources(g)) && g.Str("kind") is "PIE" or "Editor";
            verdict = holdsLane ? pie_verdict(g, main_editor_report(snap, now())) : "";
            // Keeping a PIE that is not the grant's would hand it to this agent, and its next prompt would stop the user's game.
            isKept = keepPie && verdict is "ours" or "unknown";
            if (isKept)
            {
                db.MetaSet("pie_handoff", PyJson.Dumps(new PyDict { ["owner"] = owner, ["at"] = now(), ["grant"] = g.Str("id") }));
            }
            g = GrantById(db, g.Str("id"))!;
            begin_release(db, g, "finished by owner" + (evidence.Length > 0 ? ": " + PyStr.Head(evidence, 200) : ""), false);
            return -1;
        });
        if (early >= 0)
        {
            return early;
        }
        // Done means nothing held: a PIE this grant started is an occupant that blocks every other agent's lane. Any other PIE is not its to stop.
        var stopped = verdict == "ours" && !keepPie && stop_pie_now(db, snap, owner, "finish by its grant owner");
        var isLeft = verdict == "not ours" || (verdict == "unknown" && !keepPie && editor_says_pie_is_up(db, snap));
        if (isLeft)
        {
            journal(owner, "pie-left", "finish of " + PyStr.Head(g!.Str("id"), 8) + " left a PIE running: not started by it");
        }
        settle(db, snap);
        Out.Print("FINISHED " + g!.Str("id") + (stopped ? " (stopped its PIE)" : isLeft ? " (left a PIE running: not started by this grant)" : isKept ? " (PIE kept for the user until your next prompt)" : ""));
        write_mirror(db, snap);
        return 0;
    }

    /// <summary>The verdict on a running PIE for an agent asking to stop it: its grants, each only up to when it ended, and what it handed over.</summary>
    private static string pie_left_by(List<DbRow> mine, PyDict? handoff, PyDict? report)
    {
        if (report is not null && report.Get("pie") is not true)
        {
            return "none";
        }
        var since = report is not null && PyValue.Truthy(report.Get("pieSince")) ? PyValue.Num(report.Get("pieSince")) : 0;
        var verdicts = mine.Select(g => since != 0 && since > g.Real("released_at") ? "not ours" : pie_verdict(g, report)).ToList();
        if (handoff is not null)
        {
            verdicts.Add(since == 0 ? "unknown" : since <= PyValue.Num(handoff.Get("at", 0L)) ? "ours" : "not ours");
        }
        return verdicts.Contains("ours") ? "ours" : verdicts.Contains("unknown") ? "unknown" : "not ours";
    }

    /// <summary>
    /// The PIE is the caller's when they handed it over, or when one of the last few grants on the lane was theirs: a later agent's
    /// finish --keep-pie must not take it away. --master is the Master Agent's override, for a PIE it has checked is idle and not the user's.
    /// </summary>
    private int cmd_release_pie(OrchDb db, Snapshot snap, string owner, ParsedArgs args)
    {
        string why;
        var verdict = "";
        if (args.Bool("master"))
        {
            if (string.IsNullOrEmpty(args.Str("reason")))
            {
                Err.Print("ORCHESTRATOR: release-pie --master needs --reason.");
                return 2;
            }
            if (lane_holder(db) is not null && !args.Bool("past_holder"))
            {
                Err.Print("ORCHESTRATOR: the lane is held by " + describe(db, snap, lane_holder(db)!) + ", and that PIE may be its own. Read what is running now; --past-holder only if it is not.");
                return 2;
            }
            why = "Master Agent override: " + args.Str("reason");
        }
        else
        {
            if (lane_holder(db) is not null)
            {
                Err.Print("ORCHESTRATOR: the lane is held by " + describe(db, snap, lane_holder(db)!) + "; that PIE is theirs.");
                return 2;
            }
            var handoff = MetaDict(db, "pie_handoff");
            var recent = new List<DbRow>();
            foreach (var row in db.Query("SELECT * FROM grants WHERE state='done' AND released_at>0 ORDER BY released_at DESC LIMIT 20"))
            {
                if (LaneX(grant_resources(row)) && recent.Count < RELEASE_PIE_LAST_GRANTS)
                {
                    recent.Add(row);
                }
            }
            var mine = recent.Where(row => row.Str("owner") == owner).ToList();
            if (!Same(handoff.Get("owner"), owner) && mine.Count == 0)
            {
                Err.Print("ORCHESTRATOR: you did not leave the running PIE behind; only its agent or the user stops it.");
                return 2;
            }
            verdict = pie_left_by(mine, Same(handoff.Get("owner"), owner) ? handoff : null, main_editor_report(snap, now()));
            if (verdict == "not ours")
            {
                Err.Print("ORCHESTRATOR: that PIE is not yours: it was up before your grant or someone at the keyboard started it, so it stays up. "
                    + "The Master Agent can override with --master.");
                return 2;
            }
            if (verdict == "unknown" && editor_says_pie_is_up(db, snap))
            {
                Err.Print("ORCHESTRATOR: nothing says whose that PIE is, so it stays up. The Master Agent can override with --master.");
                return 2;
            }
            why = "release-pie by the agent that left it";
        }
        db.Tx(() => db.MetaSet("pie_handoff", "{}"));
        if ((args.Bool("master") || verdict == "ours") && stop_pie_now(db, snap, owner, why))
        {
            Out.Print("RELEASED: stopped the PIE");
        }
        else
        {
            Out.Print("RELEASED: no PIE was running (or the user holds the editor)");
        }
        settle(db, snap);
        write_mirror(db, snap);
        return 0;
    }

    private int cmd_phase(OrchDb db, Snapshot snap, ParsedArgs args, string owner, string action)
    {
        var id = args.StrOrNull("id");
        DbRow? g = null;
        var refused = db.Tx(() =>
        {
            touch_owner(db, owner);
            g = find_grant(db, owner, id, "active");
            if (g is null || g.Str("owner") != owner)
            {
                Err.Print("ORCHESTRATOR: no active grant of yours" + (!string.IsNullOrEmpty(id) ? " " + id : "") + ".");
                return true;
            }
            var ev = EvidenceOf(g);
            foreach (var (attr, key) in new[] { ("code_evidence", "codeEvidence"), ("blueprint_evidence", "blueprintEvidence"), ("schedule_evidence", "scheduleEvidence"), ("evidence", "idleEvidence") })
            {
                if (args.Str(attr).Length > 0)
                {
                    ev[key] = args.Str(attr);
                }
            }
            var phase = action switch { "ready" => "ready", "begin" => "running", _ => "preparing" };
            db.Execute("UPDATE grants SET phase=?, evidence=?, updated_at=?, editor_pid=?, map=?, started_at=?, pie_started=? WHERE id=?",
                phase, PyJson.Dumps(ev), now(), args.Int("editor_pid") != 0 ? args.Int("editor_pid") : g["editor_pid"], args.Str("map").Length > 0 ? args.Str("map") : g["map"],
                action == "begin" ? now() : g["started_at"], action == "begin" ? 1L : g["pie_started"], g.Str("id"));
            g = GrantById(db, g.Str("id"));
            return false;
        });
        if (refused)
        {
            return 2;
        }
        Out.Print(describe(db, snap, g!));
        write_mirror(db, snap);
        return 0;
    }

    private int cmd_guard(OrchDb db, Snapshot snap, ParsedArgs args, string owner)
    {
        var operation = args.Str("operation");
        return db.Tx(() =>
        {
            // A chain cut off from its agent is not the agent working: it must not keep a grant alive past the agent's turn.
            if (!args.Bool("detached"))
            {
                touch_owner(db, owner);
            }
            reconcile(db, snap);
            if (operation == "Inspect")
            {
                Out.Print("ALLOWED: read-only inspection.");
                return 0;
            }
            var h = hold_get(db);
            if (PyValue.Truthy(h.Get("on")))
            {
                hold_note_paused(db, h, owner);
                Err.Print("DENIED: " + hold_reason(h) + ". Wait with `" + ORCH_CMD + " hold wait`.");
                return 2;
            }
            var lane = active_grants(db).Where(g => g.Str("owner") == owner && g.Str("state") == "active" && LaneX(grant_resources(g))).ToList();
            if (lane.Count == 0)
            {
                var holder = lane_holder(db);
                Err.Print("DENIED: you hold no editor/build lane grant" + (holder is not null ? " (held by " + describe(db, snap, holder) + ")" : "") + ". Run `" + ORCH_CMD
                    + " acquire --kind " + (operation == "Compile" ? "Build" : "PIE") + " --purpose \"...\" --wait 540` first.");
                return 2;
            }
            var g = lane[^1];
            if (operation == "Compile" && g.Str("phase") == "running")
            {
                Err.Print("DENIED: your PIE is running. Stop it, then `" + ORCH_CMD + " prepare --id " + PyStr.Head(g.Str("id"), 8) + " --evidence \"PIE stopped\"` before compiling.");
                return 2;
            }
            if (operation == "PieStart")
            {
                db.Execute("UPDATE grants SET phase='running', pie_started=1, started_at=? WHERE id=?", now(), g.Str("id"));
            }
            Out.Print("ALLOWED: " + describe(db, snap, g));
            return 0;
        });
    }

    /// <summary>
    /// The rows swap their seq values, so every reader's ORDER BY seq sees the new order and the schema stays as it is. Only the rows that
    /// conflict with the moved one take part: they are what queue_position counts, so --to means the place the entry then shows.
    /// </summary>
    private int cmd_reorder(OrchDb db, Snapshot snap, ParsedArgs args, string owner)
    {
        var id = args.Str("id");
        var to = args.Int("to");
        var reason = args.Str("reason");
        DbRow? moved = null;
        long position = 0;
        var isAlreadyThere = false;
        var refused = db.Tx(() =>
        {
            touch_owner(db, owner);
            var rows = queued_grants(db);
            var matches = rows.Where(q => q.Str("id").StartsWith(id, StringComparison.Ordinal)).ToList();
            if (matches.Count == 0)
            {
                Err.Print("ORCHESTRATOR: no queued grant " + id + ".");
                return true;
            }
            if (matches.Count > 1)
            {
                Err.Print("ORCHESTRATOR: " + id + " matches " + D(matches.Count) + " queued grants; give more of the id.");
                return true;
            }
            moved = matches[0];
            var movedId = moved.Str("id");
            var movedResources = grant_resources(moved);
            var peers = rows.Where(q => q.Str("id") == movedId || conflicts(grant_resources(q), movedResources)).ToList();
            position = Math.Max(1, Math.Min(to, peers.Count));
            var order = peers.Where(q => q.Str("id") != movedId).ToList();
            order.Insert((int)position - 1, moved);
            if (order.Select(q => q.Str("id")).SequenceEqual(peers.Select(q => q.Str("id"))))
            {
                isAlreadyThere = true;
                return false;
            }
            var seqs = peers.Select(q => q.Int("seq")).ToList();
            foreach (var q in peers)
            {
                db.Execute("UPDATE grants SET seq=? WHERE id=?", -q.Int("seq"), q.Str("id"));
            }
            for (var i = 0; i < order.Count; i++)
            {
                db.Execute("UPDATE grants SET seq=? WHERE id=?", seqs[i], order[i].Str("id"));
            }
            db.Execute("UPDATE grants SET claimable_since=0 WHERE id=?", movedId);
            journal(owner, "reorder", PyStr.Head(movedId, 8) + " " + moved.Str("kind") + " to #" + D(position) + ": " + reason);
            return false;
        });
        if (refused)
        {
            return 2;
        }
        Out.Print("MOVED " + moved!.Str("id") + " to #" + D(position) + (isAlreadyThere ? " (it was already there)" : ""));
        return 0;
    }

    private int cmd_transfer(OrchDb db, Snapshot snap, ParsedArgs args, string owner)
    {
        var to = args.Str("to");
        DbRow? g = null;
        var refused = db.Tx(() =>
        {
            touch_owner(db, owner);
            g = find_grant(db, owner, args.StrOrNull("id"), "active", "queued");
            if (g is null || g.Str("owner") != owner)
            {
                Err.Print("ORCHESTRATOR: you can only transfer your own grant.");
                return true;
            }
            var target = get_owner(db, to);
            if (target is null || !WORKING_STATES.Contains(owner_state(target, snap)))
            {
                Err.Print("ORCHESTRATOR: " + to + " is not a live, working agent.");
                return true;
            }
            // A PIE that came up under the previous holder comes with the grant, though the new holder's turn starts now.
            var ev = EvidenceOf(g);
            if (g.Str("state") == "active" && !ev.ContainsKey("heldSince"))
            {
                ev["heldSince"] = g["acquired_at"];
            }
            db.Execute("UPDATE grants SET owner=?, updated_at=?, acquired_at=?, evidence=? WHERE id=?", to, now(), g.Str("state") == "active" ? now() : g["acquired_at"], PyJson.Dumps(ev), g.Str("id"));
            notify(db, to, owner + " handed you its " + g.Str("kind") + " grant " + PyStr.Head(g.Str("id"), 8) + " (\"" + PyStr.Head(g.Str("purpose"), 100) + "\"). It is yours now: use it and finish it.");
            journal(owner, "transfer", PyStr.Head(g.Str("id"), 8) + " -> " + to);
            return false;
        });
        if (refused)
        {
            return 2;
        }
        Out.Print("TRANSFERRED " + g!.Str("id") + " to " + to);
        return 0;
    }

    private int cmd_recover(OrchDb db, Snapshot snap, ParsedArgs args, string owner)
    {
        DbRow? g = null;
        var early = db.Tx(() =>
        {
            touch_owner(db, owner);
            reconcile(db, snap, true);
            g = find_grant(db, owner, args.StrOrNull("id"), "active", "queued");
            if (g is null)
            {
                Out.Print("Nothing to recover: that grant is already released or being released.");
                return 0;
            }
            var o = get_owner(db, g.Str("owner"));
            var st = o is not null ? owner_state(o, snap) : "unknown";
            if (g.Str("owner") != owner && WORKING_STATES.Contains(st) && !args.Bool("handoff_confirmed"))
            {
                Err.Print("REFUSED: the owner " + g.Str("owner") + " is still working (" + st + "). Grants are reclaimed automatically once their owner stops; "
                    + "ask the owner to hand it over with `" + ORCH_CMD + " transfer` if you need it sooner.");
                return 2;
            }
            begin_release(db, g, "recovered by " + owner + ": " + (args.Str("reason").Length > 0 ? args.Str("reason") : st), true);
            return -1;
        });
        if (early >= 0)
        {
            return early;
        }
        settle(db, snap);
        Out.Print("RECOVERED " + g!.Str("id"));
        return 0;
    }

    private void print_hold(PyDict h)
    {
        if (PyValue.Truthy(h.Get("on")))
        {
            var paused = PausedList(h);
            Out.Print("HELD " + hold_reason(h) + " (since " + iso(h.Get("since")) + ", " + PyValue.ToStr(PyValue.Or(h.Get("source"), "cli")) + ")"
                + (PyValue.Truthy(h.Get("paused")) ? " | paused agents: " + string.Join(", ", paused.Select(PyValue.ToStr)) : ""));
        }
        else
        {
            Out.Print("RELEASED - agents may use the editor" + (PyValue.Truthy(h.Get("released_at")) ? " (last hold released " + ago(h.Get("released_at")) + ")" : ""));
        }
    }

    /// <summary>The user's own claim on the editor. Agents are paused at their next lane command, never preempted mid-command.</summary>
    private PyDict release_hold(OrchDb db, Snapshot snap, PyDict h, string why)
    {
        var paused = PausedList(h);
        var released = new PyDict { ["on"] = false, ["by"] = h.Get("by"), ["released_at"] = now(), ["last_since"] = h.Get("since") };
        hold_set(db, released);
        journal("user", "hold", "off" + why + " (" + D(paused.Count) + " agent(s) were paused)");
        foreach (var pausedOwner in paused)
        {
            var o = PyValue.ToStr(pausedOwner);
            var row = get_owner(db, o);
            if (row is not null && queue_entry_alive(owner_state(row, snap)))
            {
                var mine = owner_long_grants(db, o).Where(g => g.Str("state") == "active" && HasLane(grant_resources(g))).ToList();
                notify(db, o, "The user released the editor; you may use it again." + (mine.Count > 0
                    ? " Your " + mine[0].Str("kind") + " grant " + PyStr.Head(mine[0].Str("id"), 8) + " is still yours - carry on."
                    : " Acquire as usual when you need it."));
            }
        }
        return released;
    }

    /// <summary>A hold taken in the editor's toolbar can only be seen and released there, so it ends with that editor. A restart is not its end.</summary>
    private void end_orphaned_hold(OrchDb db, Snapshot snap, double t)
    {
        var h = hold_get(db);
        if (!PyValue.Truthy(h.Get("on")) || !PyValue.PyEquals(h.Get("source"), "editor"))
        {
            return;
        }
        var seen = PyValue.Num(PyValue.Or(h.Get("editor_seen"), 0L));
        if (UnrealProcesses.EditorPids(snap, PROJECT_INFO).Count > 0)
        {
            if (t - seen >= HOLD_EDITOR_SEEN_SECONDS)
            {
                h["editor_seen"] = t;
                hold_set(db, h);
            }
        }
        else if (t - Math.Max(seen, PyValue.Num(PyValue.Or(h.Get("since"), 0L))) >= ORPHANED_HOLD_SECONDS)
        {
            release_hold(db, snap, h, ": the editor it was taken in is gone");
        }
    }

    private int cmd_hold(OrchDb db, Snapshot snap, ParsedArgs args)
    {
        var action = args.Str("hold_action");
        if (action is "on" or "off" && caller_is_agent(snap) && !args.Bool("user_asked"))
        {
            Err.Print("ORCHESTRATOR: only the user takes or releases the editor hold (the editor's Agent Orchestrator panel, or "
                + "`" + ORCH_CMD + " hold on|off` in their own terminal). An agent may pass --user-asked only when the user asked for it in chat.");
            return 2;
        }
        if (action == "status")
        {
            tick(db, snap);
            var current = hold_get(db);
            if (args.Bool("json"))
            {
                Out.Print(PyJson.Dumps(current, 1));
            }
            else
            {
                print_hold(current);
            }
            return 0;
        }
        if (action == "wait")
        {
            string? owner = null;
            try
            {
                owner = cli_owner(args, snap).Owner;
            }
            catch (OrchExit)
            {
            }
            var deadline = now() + Math.Max(0, args.Int("wait"));
            while (true)
            {
                var h = db.Tx(() =>
                {
                    if (owner is not null && get_owner(db, owner) is not null)
                    {
                        touch_owner(db, owner);
                    }
                    var held = hold_get(db);
                    if (PyValue.Truthy(held.Get("on")) && owner is not null)
                    {
                        hold_note_paused(db, held, owner);
                    }
                    return held;
                });
                if (!PyValue.Truthy(h.Get("on")))
                {
                    Out.Print("RELEASED - the user let go of the editor; carry on (an active grant of yours is still yours).");
                    return 0;
                }
                if (now() >= deadline)
                {
                    Out.Print("STILL HELD - " + hold_reason(h) + ". Run `" + ORCH_CMD + " hold wait` again; do independent work in between.");
                    return 3;
                }
                _env.Sleep(3);
            }
        }
        var stopped = "";
        if (action == "on" && args.Bool("stop_pie") && !hold_active(db) && lane_holder(db) is not null && pie_verdict(lane_holder(db)!, main_editor_report(snap, now())) == "ours")
        {
            stopped = stop_orphaned_pie(db, snap, "the user took the editor");
            if (stopped.Length > 0)
            {
                Out.Print(stopped);
            }
        }
        PyDict hold = new();
        var printedEarly = db.Tx(() =>
        {
            reconcile(db, snap, true);
            hold = hold_get(db);
            var t = now();
            if (action == "on")
            {
                var fresh = !PyValue.Truthy(hold.Get("on"));
                if (fresh)
                {
                    hold = new PyDict { ["on"] = true, ["since"] = t, ["paused"] = new List<object?>() };
                }
                hold["by"] = PyValue.Or(args.StrOrNull("by"), PyValue.Or(hold.Get("by"), PyValue.Or(_env.GetEnv("USERNAME"), PyValue.Or(_env.GetEnv("USER"), "user"))));
                hold["reason"] = args.StrOrNull("reason") ?? hold.Get("reason", "");
                hold["source"] = PyValue.Or(args.StrOrNull("source"), PyValue.Or(hold.Get("source"), "cli"));
                var holder = lane_holder(db);
                var affected = active_grants(db).Concat(queued_grants(db)).Where(g => HasLane(grant_resources(g))).Select(g => g.Str("owner")).ToList();
                if (hold["paused"] is not List<object?> paused)
                {
                    throw new PyException("AttributeError", "'" + PyValue.TypeName(hold["paused"]) + "' object has no attribute 'append'");
                }
                foreach (var o in affected)
                {
                    if (!paused.Any(p => Same(p, o)))
                    {
                        paused.Add(o);
                    }
                }
                hold_set(db, hold);
                if (fresh)
                {
                    journal("user", "hold", "on by " + PyValue.ToStr(hold["by"]) + " (" + PyValue.ToStr(hold["source"]) + ")" + (PyValue.Truthy(hold["reason"]) ? ": " + PyValue.ToStr(hold["reason"]) : ""));
                    var stoppedNote = "";
                    if (holder is not null && (args.Bool("stopped_pie") || stopped.Length > 0) && !holder.Truthy("implicit"))
                    {
                        db.Execute("UPDATE grants SET phase='preparing', pie_started=0, updated_at=? WHERE id=?", t, holder.Str("id"));
                        stoppedNote = " Your PIE was stopped so the user has the editor to themselves; start it again after the release.";
                    }
                    foreach (var o in affected.Distinct())
                    {
                        notify(db, o, "The user has taken the editor (" + hold_reason(hold) + "). Your editor, PIE, build, test and p4 sync commands now wait until "
                            + "they release it. Keep any grant you hold and wait with `" + ORCH_CMD + " hold wait` (repeat until RELEASED)."
                            + (holder is not null && o == holder.Str("owner") ? stoppedNote : ""));
                    }
                }
            }
            else
            {
                if (!PyValue.Truthy(hold.Get("on")))
                {
                    print_hold(hold);
                    return true;
                }
                hold = release_hold(db, snap, hold, "");
            }
            return false;
        });
        if (printedEarly)
        {
            return 0;
        }
        write_mirror(db, snap);
        print_hold(hold);
        return 0;
    }

    private int cmd_task(OrchDb db, Snapshot snap, ParsedArgs args, string owner)
    {
        var t = now();
        var o = get_owner(db, owner);
        var sid = o is not null && o.Truthy("hooked") ? o.Str("session_id") : "";
        var action = args.Str("task_action");
        var id = args.StrOrNull("id");
        DbRow? task = null;
        var early = db.Tx(() =>
        {
            touch_owner(db, owner);
            if (action == "start")
            {
                var tid = Uuid4Hex();
                var title = args.Str("title");
                db.Execute("""
                    INSERT INTO tasks(id, owner, session_id, title, state, next_step, files, created, updated)
                    	VALUES(?,?,?,?,'in_progress',?,?,?,?)
                    """, tid, owner, sid, title, args.Str("next"), args.Str("files"), t, t);
                journal(owner, "task", "start " + PyStr.Head(tid, 8) + " " + PyStr.Head(title, 100));
                Out.Print("TASK " + PyStr.Head(tid, 8) + " started");
                return 0;
            }
            if (action == "list")
            {
                var where = args.Bool("all") ? "1=1" : "state NOT IN ('done','cancelled','expired')";
                var rows = db.Query("SELECT * FROM tasks WHERE " + where + " ORDER BY updated DESC LIMIT 40");
                foreach (var r in rows)
                {
                    Out.Print(Fmt("%s %-11s %-36s %s\n    next: %s%s%s", PyStr.Head(r.Str("id"), 8), r.Str("state"), r.Str("owner"), r.Str("title"),
                        r.Str("next_step").Length > 0 ? r.Str("next_step") : "-",
                        r.Str("blocked_on").Length > 0 ? "\n    blocked on " + r.Str("blocked_on") + ": " + r.Str("why") : "",
                        r.Str("handoff").Length > 0 ? "\n    handoff: " + r.Str("handoff") : ""));
                }
                if (rows.Count == 0)
                {
                    Out.Print("no open tasks");
                }
                return 0;
            }
            if (string.IsNullOrEmpty(id))
            {
                Err.Print("ORCHESTRATOR: task " + action + " needs a task id.");
                return 2;
            }
            var rowsById = db.Query("SELECT * FROM tasks").Where(r => r.Str("id").StartsWith(id, StringComparison.Ordinal)).ToList();
            if (rowsById.Count != 1)
            {
                Err.Print("ORCHESTRATOR: task id " + id + " matches " + D(rowsById.Count) + " tasks.");
                return 2;
            }
            task = rowsById[0];
            if (action == "claim")
            {
                db.Execute("UPDATE tasks SET owner=?, session_id=?, state='in_progress', blocked_on='', why='', updated=? WHERE id=?", owner, sid, t, task.Str("id"));
            }
            else if (task.Str("owner") != owner)
            {
                Err.Print("ORCHESTRATOR: task " + PyStr.Head(task.Str("id"), 8) + " belongs to " + task.Str("owner") + "; claim it first.");
                return 2;
            }
            else if (action == "update")
            {
                db.Execute("""
                    UPDATE tasks SET next_step=COALESCE(?, next_step), files=COALESCE(?, files), state='in_progress',
                    	blocked_on='', why='', updated=? WHERE id=?
                    """, args.StrOrNull("next"), args.StrOrNull("files"), t, task.Str("id"));
            }
            else if (action == "block")
            {
                db.Execute("UPDATE tasks SET state='blocked', blocked_on=?, why=?, updated=? WHERE id=?", args.Str("on"), args.Str("why"), t, task.Str("id"));
            }
            else if (action == "test")
            {
                db.Execute("UPDATE tasks SET state='blocked', blocked_on='user-test', why=?, updated=? WHERE id=?", args.Str("why"), t, task.Str("id"));
            }
            else if (action == "done")
            {
                db.Execute("UPDATE tasks SET state='done', evidence=?, updated=? WHERE id=?", args.Str("evidence"), t, task.Str("id"));
            }
            else if (action == "cancel")
            {
                db.Execute("UPDATE tasks SET state='cancelled', why=?, updated=? WHERE id=?", args.Str("why"), t, task.Str("id"));
            }
            else if (action == "handoff")
            {
                var target = args.Str("to");
                db.Execute("UPDATE tasks SET state=?, owner=?, handoff=?, updated=? WHERE id=?",
                    target.Length > 0 ? "in_progress" : "open", target.Length > 0 ? target : task.Str("owner"), args.Str("note"), t, task.Str("id"));
                if (target.Length > 0)
                {
                    notify(db, target, "Task " + PyStr.Head(task.Str("id"), 8) + " \"" + PyStr.Head(task.Str("title"), 100) + "\" was handed to you by " + owner + ": " + args.Str("note"));
                }
            }
            journal(owner, "task", action + " " + PyStr.Head(task.Str("id"), 8));
            return -1;
        });
        if (early >= 0)
        {
            return early;
        }
        Out.Print("TASK " + PyStr.Head(task!.Str("id"), 8) + " " + action);
        return 0;
    }

    /// <summary>orch.py's main(): the parse, the dispatch, and the daemon check before and after each command.</summary>
    public int main(string[] argv)
    {
        // Not in orch.py: the parity harness classifies commands through both implementations with this.
        if (argv.Length > 0 && argv[0] == "debug-classify")
        {
            return DebugClassify.Run(_env, PROJECT_INFO);
        }
        var parser = ArgParser.Build();
        ParsedArgs args;
        try
        {
            args = parser.Parse(argv);
        }
        catch (ArgParseExit exit)
        {
            if (exit.Stdout.Length > 0)
            {
                Out.Write(exit.Stdout);
            }
            if (exit.Stderr.Length > 0)
            {
                Err.Write(exit.Stderr);
            }
            return exit.Code;
        }
        var action = args.StrOrNull("action");
        if (action is null)
        {
            Out.Write(ArgParser.Help(""));
            return 0;
        }
        if (action == "hook")
        {
            return run_hook(args.Str("event"), args.StrOrNull("payload_file"));
        }
        if (action == "daemon")
        {
            daemon();
            return 0;
        }
        if (action is "acquire" or "queue")
        {
            args.Set("kind_given", args.StrOrNull("kind") is not null);
            args.Set("kind", args.StrOrNull("kind") ?? "PIE");
        }
        while (true)
        {
            try
            {
                return run_command(args, action);
            }
            catch (Microsoft.Data.Sqlite.SqliteException exception) when (args.Bool("until_granted") && exception.SqliteErrorCode is 5 or 6)
            {
                journal("", "queue", "a waiter retries: " + SqliteMessage(exception));
            }
            _env.Sleep(WAITER_DB_RETRY);
        }
    }

    private int run_command(ParsedArgs args, string action)
    {
        using var db = connect();
        var snap = SNAPSHOT();
        ensure_daemon(db, snap);
        switch (action)
        {
            case "status":
                return cmd_status(db, snap, args.Bool("json"), args.Bool("probe"), args.Int("history"));
            case "reap":
                tick(db, snap, true);
                return cmd_status(db, SNAPSHOT(), false, false, 5);
            case "config":
                db.Tx(() => db.MetaSet(args.Str("key"), args.Str("value")));
                Out.Print(args.Str("key") + "=" + args.Str("value"));
                return 0;
            case "hold":
                return cmd_hold(db, snap, args);
        }
        var (owner, okind, opid) = cli_owner(args, snap);
        db.Tx(() => adopt_hookless_session(db, snap, ensure_owner(db, owner, okind, opid, opid is not 0 and >= int.MinValue and <= int.MaxValue ? snap.Start((int)opid) : 0)!));
        try
        {
            switch (action)
            {
                case "acquire" or "queue":
                    return cmd_acquire(db, snap, args, owner, action == "acquire" ? 540 : 0);
                case "finish" or "cancel":
                    return cmd_finish(db, snap, args, owner, action == "cancel");
                case "release-pie":
                    return cmd_release_pie(db, snap, owner, args);
                case "heartbeat":
                    db.Tx(() => touch_owner(db, owner));
                    Out.Print("OK");
                    return 0;
                case "ready" or "begin" or "prepare":
                    return cmd_phase(db, snap, args, owner, action);
                case "guard":
                    return cmd_guard(db, snap, args, owner);
                case "transfer":
                    return cmd_transfer(db, snap, args, owner);
                case "reorder":
                    return cmd_reorder(db, snap, args, owner);
                case "recover":
                    return cmd_recover(db, snap, args, owner);
                case "task":
                    if (args.Str("task_action") == "start")
                    {
                        args.Set("title", args.StrOrNull("id_or_title") ?? "");
                        if (args.Str("title").Length == 0)
                        {
                            Err.Print("ORCHESTRATOR: task start needs a title.");
                            return 2;
                        }
                    }
                    else
                    {
                        args.Set("id", args.StrOrNull("id_or_title"));
                    }
                    return cmd_task(db, snap, args, owner);
                case "inbox":
                    return cmd_inbox(db, args, owner);
                case "msg":
                    return cmd_msg(db, snap, args, owner);
                case "name":
                    var name = PyStr.Strip(args.Str("agent_name"));
                    db.Tx(() => touch_owner(db, owner, ("title", name), ("title_fixed", 1L)));
                    Out.Print("NAMED " + owner + " as " + name);
                    return 0;
            }
        }
        finally
        {
            ensure_daemon(db, SNAPSHOT());
        }
        return 0;
    }

    private int cmd_inbox(OrchDb db, ParsedArgs args, string owner)
    {
        var work = PyStr.Strip(args.Str("channel")).ToLowerInvariant();
        if (PRIVATE_ADDRESSES.Contains(work))
        {
            db.Tx(() => private_address(db, work));
            if (owner != "agent:" + work)
            {
                Err.Print("ORCHESTRATOR: " + work + " is not a channel; it is read only with --as " + work + ".");
                return 2;
            }
        }
        else if (work.Length > 0)
        {
            var joined = db.Tx(() => join_channel(db, work, owner).Joined);
            if (joined)
            {
                Out.Print("[orchestrator] You are on the " + work + " channel (the AI bridge: .claude/skills/ai-bridge/SKILL.md). Every message on "
                    + "it reaches you here. Reply: " + ORCH_CMD + " msg --to " + work + " \"...\". Wait for the next one: " + ORCH_CMD + " inbox " + work + " --wait 540. If the "
                    + "orchestrator cannot tell who you are, put --as <your name> before the command word on every call.");
            }
        }
        var started = now();
        var deadline = started + Math.Max(args.Int("wait"), 0);
        List<string> msgs;
        while (true)
        {
            msgs = db.Tx(() =>
            {
                var found = drain_inbox(db, owner);
                if (work.Length > 0)
                {
                    found.AddRange(drain_channel_backlog(db, work, owner));
                }
                return found;
            });
            // A grant that lands during the wait ends it too, or an agent waiting on mail sits on a free editor.
            if (msgs.Count == 0 && args.Int("wait") > 0)
            {
                foreach (var g in db.Query("SELECT id, kind FROM grants WHERE owner=? AND state='active' AND implicit=0 AND acquired_at>=?", owner, started))
                {
                    msgs.Add("[orchestrator] GRANTED " + g.Str("kind") + " " + g.Str("id")[..8] + " to you while you waited on the inbox: the lane is yours now.");
                }
            }
            if (msgs.Count > 0 || now() >= deadline)
            {
                break;
            }
            _env.Sleep(INBOX_POLL_SECONDS);
        }
        var text = string.Join('\n', msgs);
        Out.Print(text.Length > 0 ? text : "inbox empty");
        return 0;
    }
}
