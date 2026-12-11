using System.Text;
using System.Text.RegularExpressions;
using AgentManager.Orchestrator.Core;
using AgentManager.Orchestrator.Py;

namespace AgentManager.Orchestrator;

public sealed partial class Orchestrator
{
    // ---------------------------------------------------------------- hooks

    private int hook_output(PyDict? obj)
    {
        if (obj is not null && obj.Count > 0)
        {
            Out.Write(PyJson.Dumps(obj));
        }
        return 0;
    }

    public static PyDict pre_deny(string reason)
    {
        return new PyDict
        {
            ["hookSpecificOutput"] = new PyDict { ["hookEventName"] = "PreToolUse", ["permissionDecision"] = "deny", ["permissionDecisionReason"] = reason },
        };
    }

    private static PyDict context(string @event, string text)
    {
        return new PyDict { ["hookSpecificOutput"] = new PyDict { ["hookEventName"] = @event, ["additionalContext"] = text } };
    }

    private static List<string> drain_inbox(OrchDb db, string owner)
    {
        var rows = db.Query("SELECT * FROM inbox WHERE owner=? AND delivered!=1 ORDER BY id", owner);
        if (rows.Count > 0)
        {
            db.Execute("UPDATE inbox SET delivered=1 WHERE owner=? AND delivered!=1", owner);
        }
        return rows.Select(r => "[orchestrator] " + r.Str("text")).ToList();
    }

    /// <summary>
    /// Wakes a foreground acquire once per message (delivered=2). The next hook or `inbox` still delivers it whole: most waiters pipe their
    /// output through tail or head, so what is printed here may never be read.
    /// </summary>
    private static List<string> messages_for_waiter(OrchDb db, string owner)
    {
        var rows = db.Query("SELECT * FROM inbox WHERE owner=? AND delivered=0 ORDER BY id", owner);
        if (rows.Count > 0)
        {
            db.Execute("UPDATE inbox SET delivered=2 WHERE owner=? AND delivered=0", owner);
        }
        return rows.Select(r => "[orchestrator] " + string.Concat(r.Str("text").EnumerateRunes().Select(c => c.IsAscii ? c.ToString() : "?"))).ToList();
    }

    private static string? resolve_recipient(OrchDb db, string target)
    {
        if (get_owner(db, target) is not null)
        {
            return target;
        }
        var wanted = PyStr.Strip(target).ToLowerInvariant();
        var named = db.Query("SELECT owner, title, ended FROM owners ORDER BY last_active DESC")
            .Where(r => PyStr.Strip(r.Str("title")).ToLowerInvariant() == wanted).ToList();
        var live = named.Where(r => !r.Truthy("ended")).ToList();
        var pick = live.Count > 0 ? live : named;
        return pick.Count > 0 ? pick[0].Str("owner") : null;
    }

    /// <summary>`msg --to astra-x` is the agent `--as astra-x`, unless that agent is on a channel of the name: then the channel is real and reaches it too.</summary>
    private static string? named_agent(OrchDb db, string work, string sender)
    {
        var agent = "agent:" + work;
        if (agent == sender || get_owner(db, agent) is null)
        {
            return null;
        }
        var raw = db.MetaGet(CHANNEL_MEMBERS_KEY + work, "[]") ?? "";
        var members = PyJson.Loads(raw.Length > 0 ? raw : "[]") as List<object?> ?? [];
        return members.Any(m => Same(m, agent)) ? null : agent;
    }

    /// <summary>The owner a private address reaches, and its channel row emptied: agents joined it while it was a channel.</summary>
    private static string private_address(OrchDb db, string work)
    {
        var raw = db.MetaGet(CHANNEL_MEMBERS_KEY + work, "[]");
        if (!string.IsNullOrEmpty(raw) && raw != "[]")
        {
            db.MetaSet(CHANNEL_MEMBERS_KEY + work, "[]");
        }
        return "agent:" + work;
    }

    private static (List<object?> Members, bool Joined) join_channel(OrchDb db, string work, string owner)
    {
        var raw = db.MetaGet(CHANNEL_MEMBERS_KEY + work, "[]") ?? "";
        var members = PyJson.Loads(raw.Length > 0 ? raw : "[]") as List<object?>
            ?? throw new PyException("AttributeError", "'dict' object has no attribute 'append'");
        var joined = !members.Any(m => Same(m, owner));
        if (joined)
        {
            members.Add(owner);
            db.MetaSet(CHANNEL_MEMBERS_KEY + work, PyJson.Dumps(members));
        }
        return (members, joined);
    }

    private static List<string> drain_channel_backlog(OrchDb db, string work, string reader)
    {
        var rows = db.Query("SELECT * FROM inbox WHERE owner=? AND delivered=0 ORDER BY id", CHANNEL_BACKLOG_PREFIX + work);
        var theirs = rows.Where(r => !r.Str("text").Split('\n', 2)[0].EndsWith("[" + reader + "]:", StringComparison.Ordinal)).ToList();
        foreach (var r in theirs)
        {
            db.Execute("UPDATE inbox SET delivered=1 WHERE id=?", r.Int("id"));
        }
        return theirs.Select(r => "[orchestrator] " + r.Str("text")).ToList();
    }

    // Agents talk to each other through the inbox: a Claude session's hooks show its messages on its next tool call, a client
    // without hooks (Codex) reads them with `inbox`, and `inbox --wait` blocks until one arrives, for a back-and-forth.
    private int cmd_msg(OrchDb db, Snapshot snap, Cli.ParsedArgs args, string owner)
    {
        var text = args.Str("text");
        if (!string.IsNullOrEmpty(args.StrOrNull("file")))
        {
            text = ReadTextFile(args.Str("file"), stripBom: true);
        }
        if (PyStr.Strip(text).Length == 0)
        {
            Err.Print("ORCHESTRATOR: msg needs some text, or --file <path>.");
            return 2;
        }
        var to = args.Str("to");
        string target = "";
        var refused = db.Tx(() =>
        {
            var me = get_owner(db, owner);
            var name = me is not null ? PyStr.Strip(me.Str("title")) : "";
            var sender = PyStr.Head(name, 40) + " [" + owner + "]";
            var work = PyStr.Strip(to).ToLowerInvariant();
            var resolved = resolve_recipient(db, to);
            if (string.IsNullOrEmpty(resolved))
            {
                resolved = named_agent(db, work, owner);
            }
            if (PRIVATE_ADDRESSES.Contains(work))
            {
                var agent = private_address(db, work);
                resolved = get_owner(db, agent) is not null ? agent : null;
                if (resolved is null)
                {
                    target = "the " + work + " backlog";
                    notify(db, CHANNEL_BACKLOG_PREFIX + work, "Message on " + work + " from " + sender + ":\n" + PyStr.Strip(text) + "\n(reply with: " + ORCH_CMD + " msg --to " + owner + " \"...\")");
                    return false;
                }
            }
            if (resolved is not null && resolved.Length > 0)
            {
                target = resolved;
                notify(db, resolved, "Message from " + sender + ":\n" + PyStr.Strip(text) + "\n(reply with: " + ORCH_CMD + " msg --to " + owner + " \"...\")");
            }
            else if (parse_owner_pid(to).Kind is not null || work.StartsWith("agent:", StringComparison.Ordinal))
            {
                Err.Print("ORCHESTRATOR: no agent " + to + ".");
                return true;
            }
            else
            {
                var (members, joined) = join_channel(db, work, owner);
                var others = members.Where(m => !Same(m, owner)).ToList();
                var body = "Message on " + work + " from " + sender + ":\n" + PyStr.Strip(text) + "\n(reply with: " + ORCH_CMD + " msg --to " + work
                    + " \"...\", wait with: " + ORCH_CMD + " inbox " + work + " --wait 540)";
                foreach (var member in others.Count > 0 ? others : [CHANNEL_BACKLOG_PREFIX + work])
                {
                    notify(db, PyValue.ToStr(member), body);
                }
                target = others.Count > 0 ? string.Join(", ", others.Select(PyValue.ToStr)) : "the " + work + " backlog" + (joined ? ": a new channel, no agent has that name" : "");
            }
            return false;
        });
        if (refused)
        {
            return 2;
        }
        journal(owner, "msg", "-> " + target + " (" + D(PyStr.Len(text)) + " chars)");
        Out.Print("SENT to " + target);
        return 0;
    }

    private void log_hook_fields(string @event, object? payload)
    {
        try
        {
            if (File.Exists(_paths.HookFieldsPath) && new FileInfo(_paths.HookFieldsPath).Length > 256 * 1024)
            {
                return;
            }
            using var stream = new FileStream(_paths.HookFieldsPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var line = iso(now()) + " " + @event + " " + string.Join(",", PyStr.Sorted(PyValue.AsDict(payload).Keys)) + "\n";
            var bytes = new UTF8Encoding(false).GetBytes(line.Replace("\n", "\r\n"));
            stream.Write(bytes, 0, bytes.Length);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string PayloadStr(PyDict payload, string key)
    {
        var value = PyValue.Or(payload.Get(key), "");
        return value is string s ? s : PyValue.ToStr(BindText(value));
    }

    public int hook(string @event, object? payloadValue)
    {
        log_hook_fields(@event, payloadValue);
        var payload = PyValue.AsDict(payloadValue);
        var snap = SNAPSHOT();
        var (kind, proc) = _env.FindAgentProcess(snap);
        if (proc is null || kind is null)
        {
            return 0;
        }
        var owner = owner_key(kind, snap, proc);
        var tool = PyValue.AsStr(PyValue.Or(payload.Get("tool_name"), ""));
        var tinValue = PyValue.Or(payload.Get("tool_input"), new PyDict());
        var classification = Classification.None();
        if (@event == "PreToolUse")
        {
            classification = Classifier.ClassifyTool(tool, tinValue, snap, PROJECT_INFO);
        }

        using var db = connect();
        var t = now();
        db.Tx(() =>
        {
            ensure_owner(db, owner, kind, proc.Pid, snap.Start(proc.Pid));
            var sid = PayloadStr(payload, "session_id");
            touch_owner(db, owner, ("hooked", 1L), ("session_id", sid), ("transcript", PayloadStr(payload, "transcript_path")));
            if (@event is "PreToolUse" or "UserPromptSubmit" or "SessionStart")
            {
                adopt_resumed_session(db, snap, owner, sid);
            }
            var o = get_owner(db, owner)!;
            // Only UserPromptSubmit and SessionStart carry the session title; this prompt stands in until the transcript has one, and refresh_titles keeps it current.
            var sessionTitle = PyStr.Strip(PyValue.AsStr(PyValue.Or(payload.Get("session_title"), "")));
            var title = sessionTitle;
            if (title.Length == 0 && o.Str("title").Length == 0)
            {
                var titles = transcript_titles(payload.Get("transcript_path"));
                title = titles.Name.Length > 0 ? titles.Name : titles.Ai.Length > 0 ? titles.Ai : titles.Prompt;
            }
            if (title.Length == 0 && @event == "UserPromptSubmit" && o.Str("title").Length == 0)
            {
                title = PyStr.Head(string.Join(' ', PyStr.SplitWhitespace(PyValue.AsStr(PyValue.Or(payload.Get("prompt"), "")))), TITLE_PROMPT_MAX);
            }
            if (title.Length > 0 && title != o.Str("title"))
            {
                db.Execute("UPDATE owners SET title=?, title_fixed=? WHERE owner=?", PyStr.Head(title, TITLE_MAX), sessionTitle.Length > 0 ? 1L : o.Int("title_fixed"), owner);
            }
            var cwd = payload.Get("cwd");
            if (PyValue.Truthy(cwd) && !Same(cwd, o["cwd"]))
            {
                db.Execute("UPDATE owners SET cwd=? WHERE owner=?", BindText(cwd), owner);
            }
            switch (@event)
            {
                case "PreToolUse":
                    touch_owner(db, owner, ("in_turn", 1L), ("open_tools", o.Int("open_tools") + 1), ("open_since", o.Int("open_tools") != 0 ? o["open_since"] : t),
                        ("open_desc", tool), ("user_wait_since", USER_WAIT_TOOLS.Contains(tool) ? t : o["user_wait_since"]));
                    break;
                case "PostToolUse" or "PostToolUseFailure":
                    touch_owner(db, owner, ("in_turn", 1L), ("open_tools", Math.Max(0, o.Int("open_tools") - 1)), ("user_wait_since", 0L),
                        ("open_since", o.Int("open_tools") > 1 ? t : 0L));
                    break;
                case "UserPromptSubmit":
                    touch_owner(db, owner, ("in_turn", 1L), ("open_tools", 0L), ("open_since", 0L), ("user_wait_since", 0L), ("ended", 0L));
                    break;
                case "Stop":
                    touch_owner(db, owner, ("in_turn", 0L), ("stopped_at", t), ("open_tools", 0L), ("open_since", 0L));
                    break;
                case "Notification":
                    var ntype = PyValue.ToStr(PyValue.Or(payload.Get("notification_type"), "")) + " " + PyValue.ToStr(PyValue.Or(payload.Get("message"), ""));
                    if (ntype.ToLowerInvariant().Contains("permission", StringComparison.Ordinal))
                    {
                        touch_owner(db, owner, ("user_wait_since", o.Truthy("user_wait_since") ? o["user_wait_since"] : t));
                    }
                    break;
                case "SessionEnd":
                    var reason = PayloadStr(payload, "reason");
                    if (reason.Length == 0)
                    {
                        reason = "other";
                    }
                    touch_owner(db, owner, ("ended", 1L), ("ended_reason", reason), ("in_turn", 0L), ("stopped_at", t));
                    if (DELIBERATE_END_REASONS.Contains(reason))
                    {
                        db.Execute("UPDATE tasks SET state='parked' WHERE owner=? AND state IN ('in_progress','blocked')", owner);
                    }
                    else
                    {
                        db.Execute("UPDATE tasks SET state='orphaned', orphaned_at=? WHERE owner=? AND state IN ('in_progress','blocked') AND blocked_on NOT IN ('user','user-test')", t, owner);
                    }
                    break;
                case "SessionStart":
                    touch_owner(db, owner, ("in_turn", 1L), ("ended", 0L));
                    break;
            }
            reconcile(db, snap, @event is "Stop" or "SessionEnd");
        });

        PyDict? result = null;
        try
        {
            switch (@event)
            {
                case "PreToolUse":
                    result = hook_pre(db, snap, owner, tool, tinValue, classification);
                    if (result is not null)
                    {
                        db.Tx(() =>
                        {
                            var o = get_owner(db, owner)!;
                            touch_owner(db, owner, ("open_tools", Math.Max(0, o.Int("open_tools") - 1)));
                        });
                    }
                    break;
                case "PostToolUse" or "PostToolUseFailure":
                    result = hook_post(db, snap, owner, tool, tinValue, payload);
                    break;
                case "Stop":
                    result = hook_stop(db, snap, owner, payload);
                    break;
                case "SessionStart":
                    result = context("SessionStart", session_brief(db, snap, owner));
                    break;
                case "UserPromptSubmit":
                    var msgs = db.Tx(() => drain_inbox(db, owner));
                    // The user answering is the end of looking at what was staged for them; a message the harness delivers (another
                    // session's idle notice) is not the user and leaves it up.
                    var typedPrompt = PyStr.Strip(PyValue.AsStr(PyValue.Or(payload.Get("prompt"), "")));
                    var typed = !WRAPPED_PROMPT_PREFIXES.Any(p => typedPrompt.StartsWith(p, StringComparison.Ordinal));
                    if (typed && release_handed_pie(db, snap, owner, "the user sent the next prompt to the agent that staged it"))
                    {
                        msgs.Add("[orchestrator] Stopped the PIE you left running for the user (finish --keep-pie): they replied, so "
                            + "the editor is released. Stage it again (acquire, then finish --keep-pie) if they still need it.");
                    }
                    if (msgs.Count > 0)
                    {
                        result = context("UserPromptSubmit", string.Join('\n', msgs));
                    }
                    break;
            }
        }
        finally
        {
            if (@event != "PreToolUse")
            {
                settle(db, snap);
            }
            write_mirror(db, snap);
            ensure_daemon(db, snap);
        }
        return hook_output(result);
    }

    private PyDict? hook_pre(OrchDb db, Snapshot snap, string owner, string tool, object? tinValue, Classification classification)
    {
        var category = classification.Category;
        if (category is null or "inspect" or "free")
        {
            return null;
        }
        var kind = classification.Kind!;
        var flags = classification.Flags;
        var tin = PyValue.AsDict(tinValue);
        var commandValue = tin.Get("command");
        if (category is "build" or "editor" or "test")
        {
            var engineClash = engine_path_clash(PyValue.Truthy(commandValue) ? PyValue.AsStr(commandValue) : "");
            if (engineClash is not null)
            {
                return pre_deny(engineClash);
            }
        }
        var command = PyStr.Head(PyValue.Truthy(commandValue) ? PyValue.AsStr(commandValue) : PyJson.Dumps(tin), 400);
        if (category == "sync" && Same(flags.Get("p4verb"), "revert"))
        {
            var p4args = PyValue.Or(flags.Get("p4args"), new List<object?>()) as List<object?> ?? [];
            var clash = revert_clash(db, snap, owner, p4args.Select(PyValue.ToStr).ToList());
            if (clash.Length > 0)
            {
                return pre_deny("ORCHESTRATOR: refusing p4 revert - " + clash + ". Revert only files you changed yourself, by explicit path.");
            }
        }
        var need = KindResources(kind);
        var deadline = now() + (kind == "P4" ? P4_WAIT : IMPLICIT_WAIT);
        while (true)
        {
            var current = snap;
            db.Tx(() => reconcile(db, current, true));
            settle(db, snap);
            if (LaneX(need) && lane_holder(db) is null)
            {
                refresh_pie_probe(db, snap);
            }
            var decision = db.Tx(() => _pre_decide(db, current, owner, tool, tin, need, kind, command, flags));
            if (decision.Verdict == "allow")
            {
                return null;
            }
            if (decision.Verdict == "wait" && now() < deadline)
            {
                _env.Sleep(2);
                snap = SNAPSHOT();
                continue;
            }
            return pre_deny(decision.Why);
        }
    }

    private (string Verdict, string Why) _pre_decide(OrchDb db, Snapshot snap, string owner, string tool, PyDict tin, PyDict need, string kind, string command, PyDict flags)
    {
        if (PyValue.Truthy(need.Get("lane")))
        {
            var h = hold_get(db);
            if (PyValue.Truthy(h.Get("on")))
            {
                hold_note_paused(db, h, owner);
                return ("wait", hold_pause_text(db, h, owner));
            }
        }
        foreach (var g in db.Query("SELECT * FROM grants WHERE owner=? AND state='active' ORDER BY seq", owner))
        {
            if (covers(grant_resources(g), need))
            {
                if (lane_turn_overrun(db, g, now()) != 0)
                {
                    return ("deny", lane_turn_text(db, g, now()));
                }

                if (PyValue.Truthy(flags.Get("pie_start")))
                {
                    db.Execute("""
                        UPDATE grants SET pie_started=1, started_at=?,
                        	phase=CASE WHEN phase IN ('preparing','ready') THEN 'running' ELSE phase END WHERE id=?
                        """, now(), g.Str("id"));
                }
                db.Execute("UPDATE grants SET last_command=?, updated_at=? WHERE id=?", command, now(), g.Str("id"));
                return ("allow", "");
            }
        }
        foreach (var q in db.Query("SELECT * FROM grants WHERE owner=? AND state='queued' ORDER BY seq", owner))
        {
            if (covers(grant_resources(q), need))
            {
                var (granted, why) = try_activate(db, snap, q);
                if (granted is not null)
                {
                    return ("allow", "");
                }
                return ("deny", "ORCHESTRATOR: you are queued (#" + D(queue_position(db, q)) + ") for " + q.Str("kind") + " but it is not free yet: " + why
                    + ".\nYour command was NOT run. Run `" + ORCH_CMD + " acquire --id " + PyStr.Head(q.Str("id"), 8) + " --until-granted` in the background and go by its exit code (0 granted, 2 dropped); do other work meanwhile.");
            }
        }
        var (ok, reason) = grantable(db, snap, need, owner);
        if (ok)
        {
            var g = new_grant(db, owner, kind, state: "active", @implicit: true, tool: tool, command: command);
            var bound = kind == "Test" || PyValue.Truthy(tin.Get("run_in_background"));
            db.Execute("UPDATE grants SET process_bound=?, pie_started=? WHERE id=?", bound ? 1L : 0L, PyValue.Truthy(flags.Get("pie_start")) ? 1L : 0L, g.Str("id"));
            journal(owner, "implicit", PyStr.Head(g.Str("id"), 8) + " " + kind + ": " + PyStr.Head(command, 120));
            return ("allow", "");
        }
        DbRow? holder = null;
        foreach (var g in active_grants(db))
        {
            if (g.Str("owner") != owner && conflicts(need, grant_resources(g)))
            {
                holder = g;
            }
        }
        if (kind == "P4" || (holder is not null && (holder.Truthy("implicit") || holder.Str("state") == "releasing")))
        {
            return ("wait", reason);
        }
        return ("deny", "ORCHESTRATOR: " + (PyValue.Truthy(need.Get("lane")) ? "the editor/build lane" : kind) + " is not free - " + reason
            + ".\nYour command was NOT run. Queue for it and do other work while you wait:\n"
            + "  " + ORCH_CMD + " acquire --kind " + kind + " --purpose \"<agent/task: why>\" --minutes <n> --wait 540\n"
            + "Exit 0 is granted. Exit 3 is queued and prints the id: run `" + ORCH_CMD + " acquire --id <id> --until-granted` in the background and go by its exit "
            + "code (0 granted, 2 dropped), never by words in the output. Reading, searching, editing and "
            + "-singlefile compiles never need a grant.");
    }

    private string revert_clash(OrchDb db, Snapshot snap, string owner, List<string> args)
    {
        var others = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in db.Query("SELECT * FROM files WHERE owner!=? AND at>?", owner, now() - 6 * 3600))
        {
            var o = get_owner(db, row.Str("owner"));
            if (o is not null && queue_entry_alive(owner_state(o, snap)))
            {
                others[PyPath.NormCase(PyPath.AbsPath(row.Str("path")))] = row.Str("owner");
            }
        }
        if (others.Count == 0)
        {
            return "";
        }
        var paths = args.Where(a => !a.StartsWith('-')).Select(a => PyStr.StripChars(a, "\"'")).ToList();
        if (paths.Count == 0 || paths.Any(p => p.Contains("...", StringComparison.Ordinal) || p.Contains('*') || p.StartsWith("//", StringComparison.Ordinal)))
        {
            return "a wildcard/depot-wide revert while " + D(others.Count) + " file(s) are being edited by live sessions ("
                + PyStr.Head(string.Join(", ", PyStr.Sorted(others.Values.Distinct())), 200) + ")";
        }
        foreach (var p in paths)
        {
            var full = PyPath.NormCase(PyPath.AbsPath(PyPath.Join(PROJECT, p)));
            if (others.TryGetValue(full, out var who))
            {
                return p + " is being edited by live session " + who;
            }
        }
        return "";
    }

    [GeneratedRegex(@"([A-Za-z]:[\\/][^()\r\n:""]+?\.(?:h|hpp|cpp|inl|cs))\((\d+)(?:,\d+)?\)\s*:\s*(?:fatal\s+)?error", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RxCompileError();

    private PyDict? hook_post(OrchDb db, Snapshot snap, string owner, string tool, object? tinValue, PyDict payload)
    {
        var notes = new List<string>();
        db.Tx(() =>
        {
            if (tool is "Edit" or "Write" or "NotebookEdit" or "MultiEdit")
            {
                var tin = PyValue.AsDict(tinValue);
                var path = PyValue.Or(tin.Get("file_path"), tin.Get("notebook_path"));
                if (PyValue.Truthy(path))
                {
                    db.Execute("INSERT INTO files(path, owner, at) VALUES(?,?,?) ON CONFLICT(path) DO UPDATE SET owner=excluded.owner, at=excluded.at",
                        PyPath.NormCase(PyPath.AbsPath(PyValue.AsStr(path))), owner, now());
                    var note = lane_patch_note(db, owner, PyValue.AsStr(path));
                    if (note.Length > 0)
                    {
                        notes.Add(note);
                    }
                }
            }
            foreach (var g in db.Query("SELECT * FROM grants WHERE owner=? AND state='active' AND implicit=1 AND process_bound=0", owner))
            {
                if (g.Str("tool").Length == 0 || g.Str("tool") == tool)
                {
                    begin_release(db, g, "command finished", false);
                    finish_release(db, g.Str("id"));
                }
            }
            if (tool is "Bash" or "PowerShell")
            {
                var dumped = PyJson.Dumps(PyValue.Or(payload.Get("tool_response"), ""));
                var output = (dumped.Length > 400000 ? dumped[..400000] : dumped).Replace("\\\\", "\\");
                var blamed = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                var blamedOrder = new List<string>();
                foreach (Match m in RxCompileError().Matches(output))
                {
                    var full = PyPath.NormCase(PyPath.AbsPath(m.Groups[1].Value));
                    var row = db.QueryOne("SELECT * FROM files WHERE path=?", full);
                    if (row is not null && row.Str("owner") != owner && now() - row.Real("at") < 12 * 3600)
                    {
                        if (!blamed.TryGetValue(row.Str("owner"), out var set))
                        {
                            set = new HashSet<string>(StringComparer.Ordinal);
                            blamed[row.Str("owner")] = set;
                            blamedOrder.Add(row.Str("owner"));
                        }
                        set.Add(PyPath.RelPath(full, PyPath.NormCase(PROJECT)));
                    }
                }
                foreach (var other in blamedOrder)
                {
                    var files = string.Join(", ", PyStr.Sorted(blamed[other]));
                    var o = get_owner(db, other);
                    var st = o is not null ? owner_state(o, snap) : "unknown";
                    notes.Add("Compile errors in " + files + " come from files last edited by session " + other + " [" + st + "], not by you. Do not fix or revert "
                        + "them; that session has been told. Rebuild once they compile again, or carry on with other work.");
                    notify(db, other, "Another session's build failed on files you are editing: " + files + ". Get them compiling again promptly - "
                        + "every build on this workspace compiles them.");
                    journal(owner, "blame", "build errors in " + files + " -> " + other);
                }
            }
            var turnNote = lane_turn_note(db, owner);
            if (turnNote.Length > 0)
            {
                notes.Add(turnNote);
            }
            notes.AddRange(drain_inbox(db, owner));
        });
        if (notes.Count > 0)
        {
            return context("PostToolUse", string.Join('\n', notes));
        }
        return null;
    }

    private PyDict? hook_stop(OrchDb db, Snapshot snap, string owner, PyDict payload)
    {
        if (PyValue.Truthy(payload.Get("stop_hook_active")))
        {
            return null;
        }
        var reasons = new List<string>();
        var o = get_owner(db, owner);
        var background = o is not null && o.Int("pid") != 0 && snap.ToolShells(o.Int("pid")).Count > 0;
        var h = hold_get(db);
        foreach (var g in owner_long_grants(db, owner))
        {
            var id8 = PyStr.Head(g.Str("id"), 8);
            if (g.Str("state") == "active")
            {
                reasons.Add("You still hold the " + g.Str("kind") + " grant " + id8 + " (" + g.Str("phase") + ", \"" + PyStr.Head(g.Str("purpose"), 80) + "\"). If you are done, run `"
                    + ORCH_CMD + " finish --id " + id8 + " --evidence \"<what is idle>\"`. "
                    + "If work remains, continue it now. If you must wait for the user you may stop: " + D(STOP_GRACE) + "s after the turn ends the "
                    + "orchestrator reclaims the grant and stops the PIE / test processes it launched.");
                if (PyValue.Truthy(h.Get("on")) && HasLane(grant_resources(g)))
                {
                    reasons.Add("The editor is paused for the user (" + hold_reason(h) + "). To keep your grant, wait it out with `" + ORCH_CMD + " hold wait` "
                        + "(repeat until RELEASED); stopping now gives the grant up.");
                }
            }
            else if (g.Str("state") == "queued" && !background)
            {
                reasons.Add("You are queued (#" + D(queue_position(db, g)) + ") for " + g.Str("kind") + " (" + id8 + "). Ending the turn drops you from the queue in "
                    + D(STOP_GRACE) + "s. Keep your place with `" + ORCH_CMD + " acquire --id " + id8 + " --until-granted` in the background (exit 0 granted, 2 dropped; then do the work yourself), or `"
                    + ORCH_CMD + " cancel --id " + id8 + "` if you no longer need it.");
            }
        }
        foreach (var task in db.Query("SELECT * FROM tasks WHERE owner=? AND state='in_progress'", owner))
        {
            var tid = PyStr.Head(task.Str("id"), 8);
            var next = PyStr.Head(task.Str("next_step"), 120);
            reasons.Add("Task " + tid + " \"" + PyStr.Head(task.Str("title"), 80) + "\" is still in progress (next: " + (next.Length > 0 ? next : "?")
                + "). Finish and verify it, or record why you are stopping: `" + ORCH_CMD + " task done " + tid + " --evidence ...`, `" + ORCH_CMD + " task test " + tid
                + " --why \"<what the user should test>\"`, `" + ORCH_CMD + " task block " + tid
                + " --on user --why ...` (or `--on agent:<owner>` while another agent has the job, `--on background` while your own background work will wake you), or `"
                + ORCH_CMD + " task handoff " + tid + " --note ...`.");
        }
        if (reasons.Count == 0)
        {
            return null;
        }
        return new PyDict { ["decision"] = "block", ["reason"] = "[orchestrator] Before you stop:\n- " + string.Join("\n- ", reasons) };
    }

    /// <summary>
    /// Why a build, editor or game command on this project goes through another engine version's folder, or null.
    /// After an engine upgrade the old `UE_&lt;version&gt;` path still resolves, and a command line kept from before it would compile
    /// the project against the old engine and overwrite the binaries the project's own engine needs.
    /// </summary>
    internal string? engine_path_clash(string cmd)
    {
        var versions = RxEngineVersion().Matches(cmd).Select(m => m.Groups[1].Value).ToHashSet();
        if (versions.Count == 0 || PROJECT_INFO.Uproject.Length == 0 || !PROJECT_INFO.RxUproject.IsMatch(cmd))
        {
            return null;
        }
        var association = PROJECT_INFO.Association();
        if (!RxAssociationVersion().IsMatch(association))
        {
            return null;
        }
        var wrong = PyStr.Sorted(versions.Where(v => v != association));
        if (wrong.Count == 0)
        {
            return null;
        }
        return "ORCHESTRATOR: refusing a command that runs " + PROJECT_INFO.Name + ".uproject through UE_" + string.Join(", UE_", wrong)
            + ", but the project is on " + association + ". Your command was NOT run. Use the engine the project asks for, e.g. the UE_" + association + " folder.";
    }

    /// <summary>
    /// The ENGINE CHECK line from EngineCheck (tools/engine_check.py) when this machine lacks the engine the project asks for (someone
    /// upgraded the engine and this machine has not installed it yet), else "". Best effort: nothing in it may stop a session starting.
    /// </summary>
    internal string engine_check_line()
    {
        if (_env.IsSandbox || PROJECT_INFO.Uproject.Length == 0)
        {
            return "";
        }
        try
        {
            var (code, line) = EngineCheck.Check(PROJECT_INFO.Uproject, _env.GetEnv);
            return code == EngineCheck.EXIT_MISSING ? line : "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    [GeneratedRegex(@"UE_(\d+\.\d+)(?![\d.])")]
    private static partial Regex RxEngineVersion();

    [GeneratedRegex(@"^\d+\.\d+$")]
    private static partial Regex RxAssociationVersion();

    private string session_brief(OrchDb db, Snapshot snap, string owner)
    {
        var lines = new List<string>
        {
            "[orchestrator] Shared editor/build/PIE/p4 access is coordinated by `" + ORCH_CMD + "` (.claude/scripts/orchestration.md). "
                + "Single lane commands auto-acquire when free; for multi-step editor work run `" + ORCH_CMD + " acquire --kind PIE|Build|Editor|Test|Sync|Deploy "
                + "--purpose \"...\" --wait 540`; on exit 3 run `" + ORCH_CMD + " acquire --id <id> --until-granted` in the background and go by its exit code (0 granted, "
                + "2 dropped); `" + ORCH_CMD + " finish --id <id>` when idle. Track multi-turn work with "
                + "`" + ORCH_CMD + " task start \"...\"`.",
        };
        var engine = engine_check_line();
        if (engine.Length > 0)
        {
            lines.Add(engine);
        }
        var holder = lane_holder(db);
        lines.Add("Lane: " + (holder is not null ? describe(db, snap, holder) : "free") + "; queued: " + D(queued_grants(db).Count) + ".");
        var h = hold_get(db);
        if (PyValue.Truthy(h.Get("on")))
        {
            lines.Add("HOLD: " + hold_reason(h) + ". Lane commands wait until the user releases it (`" + ORCH_CMD + " hold wait`).");
        }
        foreach (var task in db.Query("SELECT * FROM tasks WHERE owner=? AND state IN ('in_progress','blocked')", owner))
        {
            lines.Add("Your task " + PyStr.Head(task.Str("id"), 8) + ": " + PyStr.Head(task.Str("title"), 100) + " [" + task.Str("state") + "] next: " + PyStr.Head(task.Str("next_step"), 120));
        }
        foreach (var task in db.Query("SELECT * FROM tasks WHERE state IN ('orphaned','open','parked') ORDER BY updated DESC LIMIT 5"))
        {
            lines.Add("Unowned task " + PyStr.Head(task.Str("id"), 8) + " (" + task.Str("state") + "): " + PyStr.Head(task.Str("title"), 100) + " - claim it with `"
                + ORCH_CMD + " task claim " + PyStr.Head(task.Str("id"), 8) + "` only if the user asks you to pick it up.");
        }
        lines.AddRange(db.Tx(() => drain_inbox(db, owner)));
        return string.Join('\n', lines);
    }

    /// <summary>run_hook: the payload is stdin (or --payload-file); any error fails closed for lane commands and open for the rest.</summary>
    public int run_hook(string @event, string? payloadFile)
    {
        object? payload;
        try
        {
            string raw;
            if (!string.IsNullOrEmpty(payloadFile))
            {
                raw = ReadTextFile(payloadFile, stripBom: true);
            }
            else
            {
                raw = Encoding.UTF8.GetString(_env.ReadStdin());
            }
            payload = PyStr.Strip(raw).Length > 0 ? PyJson.Loads(raw) : new PyDict();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PyException or DecoderFallbackException)
        {
            payload = new PyDict();
        }
        try
        {
            return hook(@event, payload);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            journal("", "hook-error", @event + ": " + ExceptionRepr(exception));
            if (@event == "PreToolUse")
            {
                var dict = PyValue.AsDict(payload);
                var category = Classifier.ClassifyTool(PyValue.AsStr(PyValue.Or(dict.Get("tool_name"), "")), PyValue.Or(dict.Get("tool_input"), new PyDict()), null, PROJECT_INFO).Category;
                if (category is not (null or "inspect" or "free"))
                {
                    return hook_output(pre_deny("ORCHESTRATOR internal error (" + ExceptionRepr(exception) + "). The command touches shared editor/build state, so it was "
                        + "not run. Retry once; if it repeats, run `" + ORCH_CMD + " status` and report the error."));
                }
            }
            return 0;
        }
    }
}
