using System.Globalization;
using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator;

public sealed partial class Orchestrator
{
    private const string RECLAIM_CLEANUP_TEXT = "Its PIE is stopped and the test processes it launched are killed before the lane moves on (a PIE stays up only while "
        + "the user holds the editor), and a ue_python.py call from a background chain of yours is refused until you hold the lane again.";

    /// <summary>Reap what provably stopped working, attribute Unreal processes, and mark releases. Runs inside a Tx.</summary>
    public void reconcile(OrchDb db, Snapshot snap, bool force = false)
    {
        var t = now();
        var lastText = db.MetaGet("reconciled_at", "0");
        var last = string.IsNullOrEmpty(lastText) ? 0 : double.Parse(PyStr.Strip(lastText), NumberStyles.Float, CultureInfo.InvariantCulture);
        if (!force && t - last < RECONCILE_INTERVAL)
        {
            return;
        }
        db.MetaSet("reconciled_at", PyFloat.Repr(t));
        end_orphaned_hold(db, snap, t);

        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var o in db.Query("SELECT * FROM owners WHERE dead_at=0"))
        {
            var st = owner_state(o, snap, t);
            states[o.Str("owner")] = st;
            if (o.Int("pid") != 0 && st != "dead" && snap.ToolShells(o.Int("pid")).Count > 0)
            {
                db.Execute("UPDATE owners SET last_shell_seen=? WHERE owner=?", t, o.Str("owner"));
            }
            if (st == "dead")
            {
                db.Execute("UPDATE owners SET dead_at=? WHERE owner=?", t, o.Str("owner"));
                if (!o.Truthy("ended"))
                {
                    var n = db.Execute("""
                        UPDATE tasks SET state='orphaned', orphaned_at=? WHERE owner=? AND state IN ('in_progress','blocked')
                        	AND blocked_on NOT IN ('user','user-test')
                        """, t, o.Str("owner"));
                    if (n > 0)
                    {
                        journal(o.Str("owner"), "orphan", D(n) + " task(s) orphaned: the owner process vanished without SessionEnd");
                    }
                }
            }
            else if (o.Int("pid") == 0 && st == "silent" && t - Math.Max(o.Real("last_active"), o.Real("last_shell_seen")) >= AGE_OUT_SECONDS)
            {
                // It has no process to die, so nothing else would ever mark it, and the name can come back: ensure_owner, with its channels and mail where they were.
                db.Execute("UPDATE owners SET dead_at=? WHERE owner=?", t, o.Str("owner"));
                journal(o.Str("owner"), "gone", "no process to check and silent for " + D(TASK_AGE_OUT_DAYS) + " days");
            }
        }

        string StateOf(string owner)
        {
            if (!states.TryGetValue(owner, out var st))
            {
                st = owner_state(get_owner(db, owner), snap, t);
                states[owner] = st;
            }
            return st;
        }

        attribute_processes(db, snap);

        foreach (var g in active_grants(db))
        {
            if (g.Str("state") != "active")
            {
                continue;
            }
            var st = StateOf(g.Str("owner"));
            var isP4 = g.Truthy("implicit") && g.Str("kind") == "P4";
            if (isP4 && p4_grant_is_idle(db, snap, g, t))
            {
                begin_release(db, g, "no p4 ran under its owner for " + D(P4_IDLE) + "s", false);
                journal(g.Str("owner"), "release", PyStr.Head(g.Str("id"), 8) + " P4: no p4 ran under its owner for " + D(P4_IDLE) + "s");
                continue;
            }
            if (g.Truthy("process_bound"))
            {
                if (!isP4 && live_procs(db, snap, g.Str("id"), ["game", .. WAITED_OUT_KINDS]).Count == 0 && t - g.Real("acquired_at") > 20)
                {
                    begin_release(db, g, "the processes its command launched have exited", false);
                    continue;
                }
            }
            else if (g.Truthy("implicit") && st != "busy")
            {
                begin_release(db, g, "command grant outlived its tool call (owner " + st + ")", !WORKING_STATES.Contains(st));
                continue;
            }
            if (!WORKING_STATES.Contains(st))
            {
                begin_release(db, g, "owner stopped working (" + st + ")", true);
                if (st != "dead" && !g.Truthy("implicit"))
                {
                    notify(db, g.Str("owner"), "The orchestrator reclaimed your " + g.Str("kind") + " grant " + PyStr.Head(g.Str("id"), 8)
                        + " because you stopped working (" + st + "). " + RECLAIM_CLEANUP_TEXT + " Acquire again when ready: "
                        + ORCH_CMD + " acquire --kind " + g.Str("kind") + " --purpose \"...\" --wait 540");
                }
            }
        }

        foreach (var q in queued_grants(db))
        {
            var st = StateOf(q.Str("owner"));
            if (!queue_entry_alive(st))
            {
                db.Execute("UPDATE grants SET state='done', phase='abandoned', released_at=?, release_reason=? WHERE id=?",
                    t, "queued owner stopped working (" + st + ")", q.Str("id"));
                journal(q.Str("owner"), "abandon", PyStr.Head(q.Str("id"), 8) + " " + q.Str("kind") + " queue entry dropped (" + st + ")");
            }
        }
        // After the sweep, so a waiter that died in this pass cannot end anyone's turn.
        foreach (var g in active_grants(db))
        {
            if (g.Str("state") == "active" && lane_turn_ended(db, snap, g, t))
            {
                begin_release(db, g, "its turn on the lane ended: held " + D((long)Math.Floor((t - g.Real("acquired_at")) / 60)) + " min with agents waiting", true);
                notify(db, g.Str("owner"), "The orchestrator took the lane back from your " + g.Str("kind") + " grant " + PyStr.Head(g.Str("id"), 8)
                    + ": your turn ended and others were waiting. " + RECLAIM_CLEANUP_TEXT + " Fix your test script or code with the lane released, then queue again: "
                    + ORCH_CMD + " acquire --kind " + g.Str("kind") + " --purpose \"...\" --wait 540");
            }
        }
        // A head that could take a free slot but does not must not block everyone behind it.
        foreach (var q in queued_grants(db))
        {
            var (ok, _) = grantable(db, snap, grant_resources(q), q.Str("owner"), q.Int("seq"), t);
            if (ok && q.Real("claimable_since") == 0)
            {
                db.Execute("UPDATE grants SET claimable_since=? WHERE id=?", t, q.Str("id"));
            }
            else if (!ok && q.Real("claimable_since") != 0)
            {
                db.Execute("UPDATE grants SET claimable_since=0 WHERE id=?", q.Str("id"));
            }
        }

        foreach (var task in db.Query("SELECT * FROM tasks WHERE state='resuming'"))
        {
            if (t - task.Real("resumed_at") > RESUME_CLAIM_WINDOW)
            {
                db.Execute("UPDATE tasks SET state='orphaned' WHERE id=?", task.Str("id"));
                journal(task.Str("owner"), "resume", "task " + PyStr.Head(task.Str("id"), 8) + ": the relaunched session never reported in");
            }
        }
        expire_old_tasks(db, states, t);
    }

    /// <summary>
    /// Nothing else ever closes a task whose session has gone, and they piled up in the panel. The row and its notes stay, and `task claim` brings one back.
    /// Almost every pass stops at the first query.
    /// </summary>
    internal void expire_old_tasks(OrchDb db, Dictionary<string, string> states, double t)
    {
        var old = db.Query("SELECT * FROM tasks WHERE state NOT IN ('done','cancelled','expired','resuming') AND updated<?", t - (double)AGE_OUT_SECONDS);
        if (old.Count == 0)
        {
            return;
        }
        var owners = new Dictionary<string, DbRow>(StringComparer.Ordinal);
        foreach (var o in db.Query("SELECT * FROM owners"))
        {
            owners[o.Str("owner")] = o;
        }
        var sessions = live_sessions(owners, states);
        foreach (var r in old)
        {
            if (task_carrier(r, owners.GetValueOrDefault(r.Str("owner")), states, sessions) is null)
            {
                db.Execute("UPDATE tasks SET state='expired' WHERE id=?", r.Str("id"));
                journal(r.Str("owner"), "expire", "task " + PyStr.Head(r.Str("id"), 8) + " was " + r.Str("state") + ": no live owner and no update for " + D(TASK_AGE_OUT_DAYS) + " days: " + PyStr.Head(r.Str("title"), 100));
            }
        }
    }

    /// <summary>
    /// The P4 mutex guards p4 itself, not the tool call it came in: a p4 edit chained with a long run held every other agent's p4 for over 5 minutes.
    /// A p4 later in that chain then runs unprotected. `updated_at` is when p4 last ran under the grant's owner.
    /// </summary>
    private static bool p4_grant_is_idle(OrchDb db, Snapshot snap, DbRow g, double t)
    {
        var pid = get_owner(db, g.Str("owner"))?.Int("pid") ?? 0;
        if (pid != 0 && snap.Procs.Any(p => p.Name == UnrealProcesses.P4_EXE && snap.Ancestors(p.Pid).Skip(1).Any(a => a.Pid == pid)))
        {
            db.Execute("UPDATE grants SET updated_at=? WHERE id=?", t, g.Str("id"));
            return false;
        }
        return t - g.Real("updated_at") >= P4_IDLE;
    }

    private void attribute_processes(OrchDb db, Snapshot snap)
    {
        var t = now();
        var known = db.Query("SELECT pid, start FROM procs WHERE gone_at=0").Select(r => (r.Int("pid"), r.Int("start"))).ToHashSet();
        var seen = new HashSet<(long, long)>();
        var owners = new Dictionary<long, string>();
        foreach (var o in db.Query("SELECT owner, pid FROM owners WHERE pid>0 AND dead_at=0"))
        {
            owners[o.Int("pid")] = o.Str("owner");
        }
        foreach (var (p, kind) in UnrealProcesses.List(snap, PROJECT_INFO))
        {
            var key = ((long)p.Pid, snap.Start(p.Pid));
            seen.Add(key);
            if (known.Contains(key))
            {
                continue;
            }
            var owner = "";
            foreach (var a in snap.Ancestors(p.Pid).Skip(1))
            {
                if (owners.TryGetValue(a.Pid, out var found))
                {
                    owner = found;
                    break;
                }
            }
            var created = _ticks_to_epoch(key.Item2);
            var grantId = "";
            var candidates = active_grants(db).Where(g => g.Str("state") == "active").ToList();
            if (owner.Length > 0)
            {
                var mine = candidates.Where(g => g.Str("owner") == owner).ToList();
                if (mine.Count > 0)
                {
                    grantId = mine[^1].Str("id");
                }
            }
            // Detached launches lose their parent; whoever held the lane when it started owns it. Only an editor binary run as
            // -game/-server can be such a launch: a packaged client with no agent ancestor is the user's own game (Steam starts it),
            // which this rule would otherwise kill at the end of an unrelated build grant.
            if (grantId.Length == 0 && kind != "editor" && p.Name is "unrealeditor.exe" or "unrealeditor-cmd.exe")
            {
                foreach (var g in candidates)
                {
                    if (g.Real("acquired_at") != 0 && g.Real("acquired_at") - 5 <= created && HasLane(grant_resources(g)))
                    {
                        grantId = g.Str("id");
                        owner = owner.Length > 0 ? owner : g.Str("owner");
                    }
                }
            }
            db.Execute("INSERT OR IGNORE INTO procs(pid, start, name, kind, cmd, owner, grant_id, first_seen) VALUES(?,?,?,?,?,?,?,?)",
                (long)p.Pid, key.Item2, p.Name, kind, PyStr.Head(snap.Cmd(p.Pid), 600), owner, grantId, t);
        }
        foreach (var r in db.Query("SELECT pid, start FROM procs WHERE gone_at=0"))
        {
            if (!seen.Contains((r.Int("pid"), r.Int("start"))))
            {
                db.Execute("UPDATE procs SET gone_at=? WHERE pid=? AND start=?", t, r.Int("pid"), r.Int("start"));
            }
        }
        db.Execute("DELETE FROM procs WHERE gone_at>0 AND gone_at<?", t - 86400);
    }

    private static List<DbRow> live_procs(OrchDb db, Snapshot snap, string grantId, string[]? kinds = null)
    {
        var found = new List<DbRow>();
        foreach (var r in db.Query("SELECT * FROM procs WHERE grant_id=? AND gone_at=0 AND handed_to_user=0", grantId))
        {
            if (snap.Alive(r.Int("pid"), r.Int("start")) && (kinds is null || kinds.Contains(r.Str("kind"))))
            {
                found.Add(r);
            }
        }
        return found;
    }

    /// <summary>Second half of a release, outside the transaction: kill leftover test processes, stop orphaned PIE, wait out builds.</summary>
    private void run_cleanups(OrchDb db, Snapshot snap)
    {
        foreach (var listed in db.Query("SELECT * FROM grants WHERE state='releasing'"))
        {
            var g = db.Tx(() =>
            {
                var row = GrantById(db, listed.Str("id"));
                if (row is null || row.Str("state") != "releasing")
                {
                    return null;
                }
                if (row.Int("cleanup_by") != 0 && row.Int("cleanup_by") != _env.CurrentPid && now() - row.Real("cleanup_at") < 60)
                {
                    return null;
                }
                db.Execute("UPDATE grants SET cleanup_by=?, cleanup_at=? WHERE id=?", (long)_env.CurrentPid, now(), row.Str("id"));
                return row;
            });
            if (g is null)
            {
                continue;
            }
            var evidence = EvidenceOf(g);
            var notes = new List<string>();
            if (!g.Truthy("keep_processes"))
            {
                foreach (var r in live_procs(db, snap, g.Str("id"), ["game"]))
                {
                    _env.KillTree((int)r.Int("pid"));
                    notes.Add("killed " + r.Str("name") + " pid " + D(r.Int("pid")));
                }
            }
            var pending = live_procs(db, snap, g.Str("id"), WAITED_OUT_KINDS);
            var isStopDue = PyValue.Truthy(evidence.Get("abnormal")) && LaneX(grant_resources(g)) && pending.Count == 0 && !g.Truthy("implicit");
            var isStopSettled = !isStopDue || stop_reclaimed_pie(db, snap, g, notes);
            db.Tx(() =>
            {
                if (pending.Count > 0 || !isStopSettled)
                {
                    db.Execute("UPDATE grants SET cleanup_by=0, cleanup_at=? WHERE id=?", now(), g.Str("id"));
                }
                else
                {
                    finish_release(db, g.Str("id"), PyValue.Truthy(evidence.Get("abnormal")) ? "reclaimed" : "finished");
                }
            });
            if (notes.Count > 0)
            {
                journal(g.Str("owner"), "cleanup", PyStr.Head(g.Str("id"), 8) + ": " + string.Join("; ", notes));
            }
        }
    }

    private void settle(OrchDb db, Snapshot snap)
    {
        if (db.QueryOne("SELECT COUNT(*) c FROM grants WHERE state='releasing'")!.Int("c") != 0)
        {
            run_cleanups(db, snap);
        }
    }
}
