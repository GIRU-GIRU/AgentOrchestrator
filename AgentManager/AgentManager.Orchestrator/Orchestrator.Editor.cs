using System.Numerics;
using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator;

public sealed partial class Orchestrator
{
    public const string PIE_PROBE = "import unreal\n"
        + "s = unreal.get_editor_subsystem(unreal.LevelEditorSubsystem)\n"
        + "print('ORCH_PIE=%d' % (1 if s.is_in_play_in_editor() else 0))\n";

    public const string PIE_STOP = "import unreal\n"
        + "s = unreal.get_editor_subsystem(unreal.LevelEditorSubsystem)\n"
        + "if s.is_in_play_in_editor():\n"
        + "\ts.editor_request_end_play()\n"
        + "\tprint('ORCH_STOPPED')\n";

    private string? editor_exec(string code)
    {
        return _env.EditorExec(code, PROJECT_INFO);
    }

    /// <summary>Only called while nobody holds the lane, so the probe never talks over an agent's own editor session.</summary>
    internal PyDict refresh_pie_probe(OrchDb db, Snapshot snap, bool force = false)
    {
        var probe = MetaDict(db, "pie_probe");
        double ttl = PyValue.Truthy(probe.Get("reachable", true)) ? PIE_PROBE_TTL : PIE_PROBE_UNREACHABLE_TTL;
        // The probe runs Python inside the editor; while the user holds it, nothing of ours runs there.
        if (hold_active(db) || (!force && now() - PyValue.Num(probe.Get("at", 0L)) < ttl))
        {
            return probe;
        }
        var pids = UnrealProcesses.EditorPids(snap, PROJECT_INFO);
        var report = pids.Count > 0 ? editor_report(pids[0], now()) : null;
        if (report is not null)
        {
            var reported = new PyDict { ["at"] = now(), ["running"] = report.Get("pie") is true, ["editor_pid"] = (long)pids[0], ["reachable"] = true };
            db.Tx(() => db.MetaSet("pie_probe", PyJson.Dumps(reported)));
            return reported;
        }
        // Not asking is no answer: the last one stands, and `at` stays the time of that answer, so occupants() still ages it out.
        if (pids.Count > 0 && UnrealProcesses.RemotePythonBusy(snap))
        {
            return probe;
        }
        var result = new PyDict { ["at"] = now(), ["running"] = false, ["editor_pid"] = pids.Count > 0 ? (long)pids[0] : 0L };
        if (pids.Count > 0)
        {
            var output = editor_exec(PIE_PROBE);
            result["running"] = output is not null && output.Length > 0 && output.Contains("ORCH_PIE=1", StringComparison.Ordinal);
            result["reachable"] = output is not null;
        }
        db.Tx(() => db.MetaSet("pie_probe", PyJson.Dumps(result)));
        return result;
    }

    private string stop_orphaned_pie(OrchDb db, Snapshot snap, string why)
    {
        var pids = UnrealProcesses.EditorPids(snap, PROJECT_INFO);
        if (pids.Count == 0 || UnrealProcesses.RemotePythonBusy(snap) || hold_active(db))
        {
            return "";
        }
        var output = editor_exec(PIE_STOP);
        db.Tx(() => db.MetaSet("pie_probe", PyJson.Dumps(new PyDict { ["at"] = now(), ["running"] = false, ["editor_pid"] = (long)pids[0] })));
        if (!string.IsNullOrEmpty(output) && output.Contains("ORCH_STOPPED", StringComparison.Ordinal))
        {
            journal("", "pie-stop", "stopped PIE: " + why);
            return "stopped PIE";
        }
        return "";
    }

    /// <summary>An unregistered PIE is protected while a human is at the machine; with nobody at the keyboard it is an orphan.</summary>
    private void settle_unregistered_pie(OrchDb db, Snapshot snap)
    {
        var probe = MetaDict(db, "pie_probe");
        if (!PyValue.Truthy(probe.Get("running")) || lane_holder(db) is not null)
        {
            return;
        }
        if (_env.HumanIdleSeconds() > HUMAN_IDLE_FOR_ORPHAN_PIE)
        {
            stop_orphaned_pie(db, snap, "unregistered PIE, no grant, no keyboard/mouse input for " + D(HUMAN_IDLE_FOR_ORPHAN_PIE / 60) + " min");
        }
    }

    /// <summary>Stop the editor's PIE for an agent that is done with it. True if a PIE was stopped.</summary>
    private bool stop_pie_now(OrchDb db, Snapshot snap, string owner, string why)
    {
        if (UnrealProcesses.EditorPids(snap, PROJECT_INFO).Count == 0 || hold_active(db))
        {
            return false;
        }
        var output = editor_exec(PIE_STOP);
        db.Tx(() => db.MetaSet("pie_probe", PyJson.Dumps(new PyDict { ["at"] = now(), ["running"] = false, ["editor_pid"] = (long)UnrealProcesses.EditorPids(snap, PROJECT_INFO)[0] })));
        if (!string.IsNullOrEmpty(output) && output.Contains("ORCH_STOPPED", StringComparison.Ordinal))
        {
            journal(owner, "pie-stop", "stopped PIE: " + why);
            return true;
        }
        return false;
    }

    private PyDict? main_editor_report(Snapshot snap, double t)
    {
        var rows = UnrealProcesses.EditorRows(snap, PROJECT_INFO).Where(r => r.Rendering).ToList();
        return rows.Count > 0 ? editor_report(rows[0].Pid, t) : null;
    }

    /// <summary>
    /// Whether a PIE on the editor is this grant's to stop, as far as anything can say. "none": the editor says none is up. "ours": it came up inside the grant and the
    /// grant's owner started it. "not ours": it was up before the grant, or someone at the keyboard started it and the holder did not. "unknown": nothing can say.
    /// A harness starts PIE from a script, so `pie_started` is usually 0 and the plugin's report is the evidence: no input in that editor just before a PIE
    /// came up, while this agent held the lane, means the agent started it.
    /// </summary>
    internal static string pie_verdict(DbRow g, PyDict? report)
    {
        if (report is not null && report.Get("pie") is not true)
        {
            return "none";
        }
        var since = report?.Get("pieSince");
        if (!PyValue.Truthy(since) || since is not (long or double or bool or BigInteger))
        {
            return g.Truthy("pie_started") ? "ours" : "unknown";
        }
        var held = EvidenceOf(g).Get("heldSince");
        if (PyValue.Num(since) < (PyValue.Truthy(held) ? PyValue.Num(held) : g.Real("acquired_at")))
        {
            return "not ours";
        }
        var isHoldersStart = g.Truthy("pie_started") && PyValue.Num(since) >= g.Real("started_at");
        return PyValue.Truthy(report!.Get("pieByInput")) && !isHoldersStart ? "not ours" : "ours";
    }

    /// <summary>Only when nothing else can say: this runs Python in the editor.</summary>
    private bool editor_says_pie_is_up(OrchDb db, Snapshot snap)
    {
        if (UnrealProcesses.EditorPids(snap, PROJECT_INFO).Count == 0 || hold_active(db))
        {
            return false;
        }
        return (editor_exec(PIE_PROBE) ?? "").Contains("ORCH_PIE=1", StringComparison.Ordinal);
    }

    /// <summary>
    /// Taking a lane grant back stops a PIE that grant started, whatever its kind: its work, or a chain of its owner's, may have left one. Any other PIE stays.
    /// False to try again at the next settle. The grant stays `releasing` until this is true, which keeps the lane shut, so the stop can never
    /// reach the next holder's PIE. A remote python still running may be about to start a PIE, and an editor that does not answer may only be
    /// hitching, so both get RECLAIM_PIE_WAIT.
    /// </summary>
    private bool stop_reclaimed_pie(OrchDb db, Snapshot snap, DbRow g, List<string> notes)
    {
        var pids = UnrealProcesses.EditorPids(snap, PROJECT_INFO);
        if (pids.Count == 0 || hold_active(db))
        {
            return true;
        }
        var isOutOfTime = now() - g.Real("updated_at") >= RECLAIM_PIE_WAIT;
        if (UnrealProcesses.RemotePythonBusy(snap) && !isOutOfTime)
        {
            return false;
        }
        var verdict = pie_verdict(g, main_editor_report(snap, now()));
        if (verdict == "none")
        {
            return true;
        }
        if (verdict == "not ours")
        {
            journal(g.Str("owner"), "pie-left", "left a PIE running after reclaiming grant " + PyStr.Head(g.Str("id"), 8) + ": not started by it");
            return true;
        }
        var output = editor_exec(verdict == "ours" ? PIE_STOP : PIE_PROBE);
        if (verdict == "unknown" && output is not null)
        {
            if (output.Contains("ORCH_PIE=1", StringComparison.Ordinal))
            {
                journal(g.Str("owner"), "pie-left", "left a PIE running after reclaiming grant " + PyStr.Head(g.Str("id"), 8) + ": nothing says it started it");
                db.Tx(() => notify(db, g.Str("owner"), "A PIE is up and nothing says your " + g.Str("kind") + " grant " + PyStr.Head(g.Str("id"), 8)
                    + " started it, so it was left running. If it is yours, stop it with `" + ORCH_CMD + " release-pie`."));
            }
            return true;
        }
        if (output is null)
        {
            // A shadow copy's editor never answers while the real run's does: holding the lane here would only make the two disagree.
            if (_env.IsShadow)
            {
                return true;
            }
            if (!isOutOfTime)
            {
                return false;
            }
            journal(g.Str("owner"), "pie-stop", "could not stop PIE: no answer from the editor for " + D(RECLAIM_PIE_WAIT) + "s after reclaiming grant " + PyStr.Head(g.Str("id"), 8));
            db.Tx(() => notify(db, g.Str("owner"), "The editor did not answer, so the orchestrator could not stop a PIE your " + g.Str("kind") + " grant " + PyStr.Head(g.Str("id"), 8)
                + " may have left up. If it is yours, stop it with `" + ORCH_CMD + " release-pie`."));
            return true;
        }
        db.Tx(() => db.MetaSet("pie_probe", PyJson.Dumps(new PyDict { ["at"] = now(), ["running"] = false, ["editor_pid"] = (long)UnrealProcesses.EditorPids(snap, PROJECT_INFO)[0] })));
        if (output.Contains("ORCH_STOPPED", StringComparison.Ordinal))
        {
            journal(g.Str("owner"), "pie-stop", "stopped PIE: reclaimed grant " + PyStr.Head(g.Str("id"), 8));
            notes.Add("stopped PIE");
        }
        return true;
    }

    /// <summary>A PIE an agent left running for the user (finish --keep-pie) is that agent's last claim on the editor.</summary>
    private bool release_handed_pie(OrchDb db, Snapshot snap, string owner, string why)
    {
        var handoff = MetaDict(db, "pie_handoff");
        if (!Same(handoff.Get("owner"), owner))
        {
            return false;
        }
        db.Tx(() => db.MetaSet("pie_handoff", "{}"));
        if (lane_holder(db) is not null)
        {
            return false;
        }
        var report = main_editor_report(snap, now());
        if (report is null || report.Get("pie") is not true)
        {
            return false;
        }
        var since = PyValue.Truthy(report.Get("pieSince")) ? PyValue.Num(report.Get("pieSince")) : 0;
        if (since == 0 || since > PyValue.Num(handoff.Get("at", 0L)))
        {
            journal(owner, "pie-left", since != 0 ? "left a PIE running: it came up after the one handed over" : "left a PIE running: nothing says it is the one handed over");
            return false;
        }
        return stop_pie_now(db, snap, owner, why);
    }
}
