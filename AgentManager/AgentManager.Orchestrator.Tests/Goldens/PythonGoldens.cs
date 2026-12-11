// Captured from the Python orch.py the C# orchestrator replaced, by a generator that went with it. Frozen: a deliberate
// behaviour change edits the value here, with the reason in the test that reads it.
namespace AgentManager.Orchestrator.Tests;

internal static class PythonGoldens
{
    public static readonly (string[] Argv, string Expected)[] ARGPARSE =
    [
        (["msg", "hello there", "--to", "bob"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"msg\", \"to\": \"bob\", \"file\": null, \"text\": \"hello there\"}"),
        (["msg", "--to", "bob", "hello"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"msg\", \"to\": \"bob\", \"file\": null, \"text\": \"hello\"}"),
        (["msg", "--to", "bob"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"msg\", \"to\": \"bob\", \"file\": null, \"text\": \"\"}"),
        (["msg", "hi", "--to", "bob", "extra"], "exit:2:usage: orch [-h] [--owner OWNER] [--owner-pid OWNER_PID] [--as AS_NAME]\n            {status,acquire,queue,finish,cancel,release-pie,ready,begin,prepare,heartbeat,guard,transfer,reorder,recover,task,hold,inbox,msg,name,reap,config,hook,daemon} ...\norch: error: unrecognized arguments: extra\n"),
        (["msg", "--to", "bob", "--", "--not-an-option"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"msg\", \"to\": \"bob\", \"file\": null, \"text\": \"--not-an-option\"}"),
        (["msg", "--to=bob", "x"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"msg\", \"to\": \"bob\", \"file\": null, \"text\": \"x\"}"),
        (["msg", "--t", "bob", "x"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"msg\", \"to\": \"bob\", \"file\": null, \"text\": \"x\"}"),
        (["msg", "--to", "bob", "a b -c"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"msg\", \"to\": \"bob\", \"file\": null, \"text\": \"a b -c\"}"),
        (["msg", "hi"], "exit:2:usage: orch msg [-h] --to TO [--file FILE] [text]\norch msg: error: the following arguments are required: --to\n"),
        (["task", "start", "--next", "build", "Fix it"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"task\", \"task_action\": \"start\", \"id_or_title\": \"Fix it\", \"next\": \"build\", \"files\": null, \"on\": \"user\", \"why\": \"\", \"evidence\": \"\", \"note\": \"\", \"to\": \"\", \"all\": false}"),
        (["task", "--next", "build", "start", "Fix it"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"task\", \"task_action\": \"start\", \"id_or_title\": \"Fix it\", \"next\": \"build\", \"files\": null, \"on\": \"user\", \"why\": \"\", \"evidence\": \"\", \"note\": \"\", \"to\": \"\", \"all\": false}"),
        (["task", "start", "Fix it", "--next", "build", "--files", "a.cpp"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"task\", \"task_action\": \"start\", \"id_or_title\": \"Fix it\", \"next\": \"build\", \"files\": \"a.cpp\", \"on\": \"user\", \"why\": \"\", \"evidence\": \"\", \"note\": \"\", \"to\": \"\", \"all\": false}"),
        (["task", "block", "--on", "agent", "abc123", "--why", "waiting"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"task\", \"task_action\": \"block\", \"id_or_title\": \"abc123\", \"next\": null, \"files\": null, \"on\": \"agent\", \"why\": \"waiting\", \"evidence\": \"\", \"note\": \"\", \"to\": \"\", \"all\": false}"),
        (["task", "handoff", "--note", "n", "abc", "--to", "x", "--all"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"task\", \"task_action\": \"handoff\", \"id_or_title\": \"abc\", \"next\": null, \"files\": null, \"on\": \"user\", \"why\": \"\", \"evidence\": \"\", \"note\": \"n\", \"to\": \"x\", \"all\": true}"),
        (["task", "start", "--next", "build"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"task\", \"task_action\": \"start\", \"id_or_title\": null, \"next\": \"build\", \"files\": null, \"on\": \"user\", \"why\": \"\", \"evidence\": \"\", \"note\": \"\", \"to\": \"\", \"all\": false}"),
        (["task", "start", "Fix", "it"], "exit:2:usage: orch [-h] [--owner OWNER] [--owner-pid OWNER_PID] [--as AS_NAME]\n            {status,acquire,queue,finish,cancel,release-pie,ready,begin,prepare,heartbeat,guard,transfer,reorder,recover,task,hold,inbox,msg,name,reap,config,hook,daemon} ...\norch: error: unrecognized arguments: it\n"),
        (["task", "list", "--all", "extra1", "extra2"], "exit:2:usage: orch [-h] [--owner OWNER] [--owner-pid OWNER_PID] [--as AS_NAME]\n            {status,acquire,queue,finish,cancel,release-pie,ready,begin,prepare,heartbeat,guard,transfer,reorder,recover,task,hold,inbox,msg,name,reap,config,hook,daemon} ...\norch: error: unrecognized arguments: extra2\n"),
        (["task", "start", "--", "-5 things"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"task\", \"task_action\": \"start\", \"id_or_title\": \"-5 things\", \"next\": null, \"files\": null, \"on\": \"user\", \"why\": \"\", \"evidence\": \"\", \"note\": \"\", \"to\": \"\", \"all\": false}"),
        (["task"], "exit:2:usage: orch task [-h] [--next NEXT] [--files FILES] [--on ON] [--why WHY]\n                 [--evidence EVIDENCE] [--note NOTE] [--to TO] [--all]\n                 {start,update,block,test,done,cancel,handoff,claim,list}\n                 [id_or_title]\norch task: error: the following arguments are required: task_action\n"),
        (["task", "nope"], "exit:2:usage: orch task [-h] [--next NEXT] [--files FILES] [--on ON] [--why WHY]\n                 [--evidence EVIDENCE] [--note NOTE] [--to TO] [--all]\n                 {start,update,block,test,done,cancel,handoff,claim,list}\n                 [id_or_title]\norch task: error: argument task_action: invalid choice: 'nope' (choose from start, update, block, test, done, cancel, handoff, claim, list)\n"),
        (["--as", "Bob", "task", "start", "T", "--to", "x"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": \"Bob\", \"action\": \"task\", \"task_action\": \"start\", \"id_or_title\": \"T\", \"next\": null, \"files\": null, \"on\": \"user\", \"why\": \"\", \"evidence\": \"\", \"note\": \"\", \"to\": \"x\", \"all\": false}"),
        (["hold", "--reason", "x", "on", "--source", "editor"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"hold\", \"hold_action\": \"on\", \"by\": null, \"reason\": \"x\", \"source\": \"editor\", \"stop_pie\": false, \"stopped_pie\": false, \"user_asked\": false, \"wait\": 540, \"json\": false}"),
        (["hold", "--json"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"hold\", \"hold_action\": \"status\", \"by\": null, \"reason\": null, \"source\": null, \"stop_pie\": false, \"stopped_pie\": false, \"user_asked\": false, \"wait\": 540, \"json\": true}"),
        (["hold", "wait", "--wait", "0"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"hold\", \"hold_action\": \"wait\", \"by\": null, \"reason\": null, \"source\": null, \"stop_pie\": false, \"stopped_pie\": false, \"user_asked\": false, \"wait\": 0, \"json\": false}"),
        (["hold", "sideways"], "exit:2:usage: orch hold [-h] [--by BY] [--reason REASON] [--source SOURCE]\n                 [--stop-pie] [--stopped-pie] [--user-asked] [--wait WAIT]\n                 [--json]\n                 [{on,off,wait,status}]\norch hold: error: argument hold_action: invalid choice: 'sideways' (choose from on, off, wait, status)\n"),
        (["inbox", "--wait", "5", "menu-work"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"inbox\", \"channel\": \"menu-work\", \"wait\": 5}"),
        (["inbox", "menu-work", "--wait", "5"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"inbox\", \"channel\": \"menu-work\", \"wait\": 5}"),
        (["inbox", "-5"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"inbox\", \"channel\": \"-5\", \"wait\": 0}"),
        (["inbox", "--wait=-1"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"inbox\", \"channel\": null, \"wait\": -1}"),
        (["inbox", "a", "b"], "exit:2:usage: orch [-h] [--owner OWNER] [--owner-pid OWNER_PID] [--as AS_NAME]\n            {status,acquire,queue,finish,cancel,release-pie,ready,begin,prepare,heartbeat,guard,transfer,reorder,recover,task,hold,inbox,msg,name,reap,config,hook,daemon} ...\norch: error: unrecognized arguments: b\n"),
        (["--as", "Codex Bob", "inbox", "menu-work", "--wait", "3"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": \"Codex Bob\", \"action\": \"inbox\", \"channel\": \"menu-work\", \"wait\": 3}"),
        (["--owner", "codex:x", "--owner-pid", "42", "status", "--json", "--history", "3"], "ns:{\"owner\": \"codex:x\", \"owner_pid\": 42, \"as_name\": null, \"action\": \"status\", \"json\": true, \"probe\": false, \"history\": 3}"),
        (["--owner-pid", "x", "status"], "exit:2:usage: orch [-h] [--owner OWNER] [--owner-pid OWNER_PID] [--as AS_NAME]\n            {status,acquire,queue,finish,cancel,release-pie,ready,begin,prepare,heartbeat,guard,transfer,reorder,recover,task,hold,inbox,msg,name,reap,config,hook,daemon} ...\norch: error: argument --owner-pid: invalid int value: 'x'\n"),
        (["hook", "--payload-file", "p.json", "PreToolUse"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"hook\", \"event\": \"PreToolUse\", \"payload_file\": \"p.json\"}"),
        (["hook", "Stop", "--payload-file=p.json"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"hook\", \"event\": \"Stop\", \"payload_file\": \"p.json\"}"),
        (["config", "resurrect", "off"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"config\", \"key\": \"resurrect\", \"value\": \"off\"}"),
        (["config", "resurrect", "on", "--bogus"], "exit:2:usage: orch [-h] [--owner OWNER] [--owner-pid OWNER_PID] [--as AS_NAME]\n            {status,acquire,queue,finish,cancel,release-pie,ready,begin,prepare,heartbeat,guard,transfer,reorder,recover,task,hold,inbox,msg,name,reap,config,hook,daemon} ...\norch: error: unrecognized arguments: --bogus\n"),
        (["config", "resurrect"], "exit:2:usage: orch config [-h] {resurrect,lane-turn} {on,off}\norch config: error: the following arguments are required: value\n"),
        (["acquire", "--kind", "Build", "--purp", "x", "--wa", "0"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"acquire\", \"kind\": \"Build\", \"purpose\": \"x\", \"requirements\": \"\", \"minutes\": 15, \"wait\": 0, \"id\": null, \"keep_processes\": false, \"until_granted\": false}"),
        (["acquire", "--kind=Build", "--minutes=20"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"acquire\", \"kind\": \"Build\", \"purpose\": \"\", \"requirements\": \"\", \"minutes\": 20, \"wait\": null, \"id\": null, \"keep_processes\": false, \"until_granted\": false}"),
        (["acquire", "--wait", "-1"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"acquire\", \"kind\": null, \"purpose\": \"\", \"requirements\": \"\", \"minutes\": 15, \"wait\": -1, \"id\": null, \"keep_processes\": false, \"until_granted\": false}"),
        (["acquire", "--purpose"], "exit:2:usage: orch acquire [-h] [--kind {PIE,Build,Editor,Sync,Test,Deploy}]\n                    [--purpose PURPOSE] [--requirements REQUIREMENTS]\n                    [--minutes MINUTES] [--wait WAIT] [--id ID]\n                    [--keep-processes] [--until-granted]\norch acquire: error: argument --purpose: expected one argument\n"),
        (["acquire", "--minutes", "abc"], "exit:2:usage: orch acquire [-h] [--kind {PIE,Build,Editor,Sync,Test,Deploy}]\n                    [--purpose PURPOSE] [--requirements REQUIREMENTS]\n                    [--minutes MINUTES] [--wait WAIT] [--id ID]\n                    [--keep-processes] [--until-granted]\norch acquire: error: argument --minutes: invalid int value: 'abc'\n"),
        (["acquire", "--kind", "Nope"], "exit:2:usage: orch acquire [-h] [--kind {PIE,Build,Editor,Sync,Test,Deploy}]\n                    [--purpose PURPOSE] [--requirements REQUIREMENTS]\n                    [--minutes MINUTES] [--wait WAIT] [--id ID]\n                    [--keep-processes] [--until-granted]\norch acquire: error: argument --kind: invalid choice: 'Nope' (choose from PIE, Build, Editor, Sync, Test, Deploy)\n"),
        (["acquire", "--keep-processes=yes"], "exit:2:usage: orch acquire [-h] [--kind {PIE,Build,Editor,Sync,Test,Deploy}]\n                    [--purpose PURPOSE] [--requirements REQUIREMENTS]\n                    [--minutes MINUTES] [--wait WAIT] [--id ID]\n                    [--keep-processes] [--until-granted]\norch acquire: error: argument --keep-processes: ignored explicit argument 'yes'\n"),
        (["finish", "--keep"], "exit:2:usage: orch finish [-h] [--id ID] [--evidence EVIDENCE] [--keep-processes]\n                   [--keep-pie]\norch finish: error: ambiguous option: --keep could match --keep-processes, --keep-pie\n"),
        (["finish", "--keep-pie", "--id", "abc", "--evidence", "idle"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"finish\", \"id\": \"abc\", \"evidence\": \"idle\", \"keep_processes\": false, \"keep_pie\": true}"),
        (["name"], "exit:2:usage: orch name [-h] agent_name\norch name: error: the following arguments are required: agent_name\n"),
        (["name", "Alice", "Bob"], "exit:2:usage: orch [-h] [--owner OWNER] [--owner-pid OWNER_PID] [--as AS_NAME]\n            {status,acquire,queue,finish,cancel,release-pie,ready,begin,prepare,heartbeat,guard,transfer,reorder,recover,task,hold,inbox,msg,name,reap,config,hook,daemon} ...\norch: error: unrecognized arguments: Bob\n"),
        (["recover"], "exit:2:usage: orch recover [-h] --id ID [--reason REASON] [--handoff-confirmed]\norch recover: error: the following arguments are required: --id\n"),
        (["recover", "--id", "abc", "--handoff-confirmed", "--reason", "agreed"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"recover\", \"id\": \"abc\", \"reason\": \"agreed\", \"handoff_confirmed\": true}"),
        (["transfer", "--to", "claude:1:2", "--id", "x"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"transfer\", \"id\": \"x\", \"to\": \"claude:1:2\"}"),
        (["status", "x"], "exit:2:usage: orch [-h] [--owner OWNER] [--owner-pid OWNER_PID] [--as AS_NAME]\n            {status,acquire,queue,finish,cancel,release-pie,ready,begin,prepare,heartbeat,guard,transfer,reorder,recover,task,hold,inbox,msg,name,reap,config,hook,daemon} ...\norch: error: unrecognized arguments: x\n"),
        (["bogus"], "exit:2:usage: orch [-h] [--owner OWNER] [--owner-pid OWNER_PID] [--as AS_NAME]\n            {status,acquire,queue,finish,cancel,release-pie,ready,begin,prepare,heartbeat,guard,transfer,reorder,recover,task,hold,inbox,msg,name,reap,config,hook,daemon} ...\norch: error: argument action: invalid choice: 'bogus' (choose from status, acquire, queue, finish, cancel, release-pie, ready, begin, prepare, heartbeat, guard, transfer, reorder, recover, task, hold, inbox, msg, name, reap, config, hook, daemon)\n"),
        (["guard", "--operation", "PieStart"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"guard\", \"operation\": \"PieStart\"}"),
        (["guard", "--operation", "Nap"], "exit:2:usage: orch guard [-h] [--operation {Work,Compile,PieStart,PieStop,Inspect}]\norch guard: error: argument --operation: invalid choice: 'Nap' (choose from Work, Compile, PieStart, PieStop, Inspect)\n"),
        (["ready", "--code-evidence", "c", "--editor-pid", "4242", "--map", "/Game/Menu"], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": \"ready\", \"id\": null, \"code_evidence\": \"c\", \"blueprint_evidence\": \"\", \"schedule_evidence\": \"\", \"evidence\": \"\", \"editor_pid\": 4242, \"map\": \"/Game/Menu\"}"),
        ([], "ns:{\"owner\": null, \"owner_pid\": 0, \"as_name\": null, \"action\": null}"),
    ];

    public static readonly (string Input, string Repr)[] REPR =
    [
        ("1e16", "1e+16"),
        ("1234567890123456.0", "1234567890123456.0"),
        ("0.0001", "0.0001"),
        ("1e-05", "1e-05"),
        ("1e22", "1e+22"),
        ("123456789.98765433", "123456789.98765433"),
        ("0.30000000000000004", "0.30000000000000004"),
        ("5e-324", "5e-324"),
        ("1900000000.0", "1900000000.0"),
        ("-0.0", "-0.0"),
        ("1.5", "1.5"),
        ("100.0", "100.0"),
        ("1e15", "1000000000000000.0"),
        ("9999999999999998.0", "9999999999999998.0"),
        ("0.001", "0.001"),
        ("2.5e-07", "2.5e-07"),
        ("1.7976931348623157e308", "1.7976931348623157e+308"),
        ("-12.75", "-12.75"),
        ("0.1", "0.1"),
        ("1900000012.25", "1900000012.25"),
    ];

    public static readonly (string Input, string Text)[] FIXED1 =
    [
        ("2.25", "2.2"),
        ("0.25", "0.2"),
        ("0.75", "0.8"),
        ("2.75", "2.8"),
        ("1.45", "1.4"),
        ("1.55", "1.6"),
        ("0.05", "0.1"),
        ("2.35", "2.4"),
        ("10.25", "10.2"),
        ("1.5", "1.5"),
        ("-0.25", "-0.2"),
        ("2.2502777777777778", "2.3"),
        ("1.5013888888888889", "1.5"),
    ];

    public static readonly (string Input, int? Indent, bool EnsureAscii, string Expected)[] DUMPS =
    [
        ("\"caf\\u00e9\\ud83d\\ude00\\u007f\\n\\\"\\\\\\t\\u0000\\u001f\\u2028\\b\\f\\r/\"", null, true, "\"caf\\u00e9\\ud83d\\ude00\\u007f\\n\\\"\\\\\\t\\u0000\\u001f\\u2028\\b\\f\\r/\""),
        ("{\"a\": [], \"b\": {}, \"c\": [1, 2.0, null, true, \"x\"], \"d\": {\"e\": [{}]}}", 1, true, "{\n \"a\": [],\n \"b\": {},\n \"c\": [\n  1,\n  2.0,\n  null,\n  true,\n  \"x\"\n ],\n \"d\": {\n  \"e\": [\n   {}\n  ]\n }\n}"),
        ("{\"a\": [1, [2, []]], \"b\": {\"c\": {}}}", 2, true, "{\n  \"a\": [\n    1,\n    [\n      2,\n      []\n    ]\n  ],\n  \"b\": {\n    \"c\": {}\n  }\n}"),
        ("{\"a\": [1, {\"b\": null}], \"c\": -0.0, \"d\": 100000000000000000000, \"e\": NaN, \"f\": Infinity, \"g\": -Infinity, \"h\": 1e+16, \"i\": 0.0001}", null, true, "{\"a\": [1, {\"b\": null}], \"c\": -0.0, \"d\": 100000000000000000000, \"e\": NaN, \"f\": Infinity, \"g\": -Infinity, \"h\": 1e+16, \"i\": 0.0001}"),
        ("{\"k\\u00e9\": \"v\\ud83d\\ude00\\u007f\\u0001\"}", null, false, "{\"k\u00e9\": \"v\U0001f600\u007f\\u0001\"}"),
        ("[]", 1, true, "[]"),
        ("{}", 2, true, "{}"),
    ];

    public static readonly (string Input, string Expected)[] LOADS =
    [
        ("[1,]", "error:JSONDecodeError: Illegal trailing comma before end of array: line 1 column 3 (char 2)"),
        ("{\"a\" 1}", "error:JSONDecodeError: Expecting ':' delimiter: line 1 column 6 (char 5)"),
        ("1 2", "error:JSONDecodeError: Extra data: line 1 column 3 (char 2)"),
        ("\"abc", "error:JSONDecodeError: Unterminated string starting at: line 1 column 1 (char 0)"),
        ("\"a\nb\"", "error:JSONDecodeError: Invalid control character at: line 1 column 3 (char 2)"),
        ("\"\\x\"", "error:JSONDecodeError: Invalid \\escape: line 1 column 2 (char 1)"),
        ("\"\\u12G4\"", "error:JSONDecodeError: Invalid \\uXXXX escape: line 1 column 3 (char 2)"),
        ("\"\\u12", "error:JSONDecodeError: Invalid \\uXXXX escape: line 1 column 3 (char 2)"),
        ("{\"a\":1,}", "error:JSONDecodeError: Illegal trailing comma before end of object: line 1 column 7 (char 6)"),
        ("", "error:JSONDecodeError: Expecting value: line 1 column 1 (char 0)"),
        ("  ", "error:JSONDecodeError: Expecting value: line 1 column 3 (char 2)"),
        ("tru", "error:JSONDecodeError: Expecting value: line 1 column 1 (char 0)"),
        ("[1 2]", "error:JSONDecodeError: Expecting ',' delimiter: line 1 column 4 (char 3)"),
        ("{1:2}", "error:JSONDecodeError: Expecting property name enclosed in double quotes: line 1 column 2 (char 1)"),
        ("-", "error:JSONDecodeError: Expecting value: line 1 column 1 (char 0)"),
        ("01", "error:JSONDecodeError: Extra data: line 1 column 2 (char 1)"),
        ("\"\\ud800\"", "value:\"\\ud800\""),
        ("\"\\ud83d\\ude00\"", "value:\"\\ud83d\\ude00\""),
        ("[1, \"a\\", "error:JSONDecodeError: Unterminated string starting at: line 1 column 5 (char 4)"),
        ("{\"a\": [1, 2", "error:JSONDecodeError: Expecting ',' delimiter: line 1 column 12 (char 11)"),
        ("\ufeff{}", "error:JSONDecodeError: Unexpected UTF-8 BOM (decode using utf-8-sig): line 1 column 1 (char 0)"),
        ("{\"a\": 1} x", "error:JSONDecodeError: Extra data: line 1 column 10 (char 9)"),
        ("[1e5, -0, 1.5E-3, 2e+2, -12]", "value:[100000.0, 0, 0.0015, 200.0, -12]"),
        ("{\"a\": 1, \"a\": 2}", "value:{\"a\": 2}"),
        ("[NaN, Infinity, -Infinity]", "value:[NaN, Infinity, -Infinity]"),
        ("123456789012345678901234567890", "value:123456789012345678901234567890"),
        ("\"\\/\\b\\f\\n\\r\\t\"", "value:\"/\\b\\f\\n\\r\\t\""),
        ("[]x", "error:JSONDecodeError: Extra data: line 1 column 3 (char 2)"),
        ("{\"a\":}", "error:JSONDecodeError: Expecting value: line 1 column 6 (char 5)"),
        ("[,1]", "error:JSONDecodeError: Expecting value: line 1 column 2 (char 1)"),
        ("\"\t\"", "error:JSONDecodeError: Invalid control character at: line 1 column 2 (char 1)"),
    ];

    public static readonly (string[] Args, string CommandLine)[] LIST2CMDLINE =
    [
        (["a b", "c"], "\"a b\" c"),
        (["a\"b"], "a\\\"b"),
        (["a\\"], "a\\"),
        (["a\\ b\\"], "\"a\\ b\\\\\""),
        ([""], "\"\""),
        (["tab\there"], "\"tab\there\""),
        (["x\\\"y"], "x\\\\\\\"y"),
        (["C:\\fake\\claude.exe", "-p", "--resume", "sess", "\"quoted\" `tick` \\\"esc\\\""], "C:\\fake\\claude.exe -p --resume sess \"\\\"quoted\\\" `tick` \\\\\\\"esc\\\\\\\"\""),
        (["trailing\\\\"], "trailing\\\\"),
        (["two  spaces"], "\"two  spaces\""),
    ];

    public static readonly (string Path, string NormCase, string Mutex)[] NORMCASE =
    [
        ("C:\\Work\\MyGame\\Saved\\Orchestration", "c:\\work\\mygame\\saved\\orchestration", "Local\\AgentOrchDaemon-83ce2bedd62f92fd"),
        ("c:/work/mygame/saved/orchestration", "c:\\work\\mygame\\saved\\orchestration", "Local\\AgentOrchDaemon-83ce2bedd62f92fd"),
        ("C:\\State\\", "c:\\state\\", "Local\\AgentOrchDaemon-58940c483e25658f"),
        ("C:\\Work\\\u00c9\\State", "c:\\work\\\u00e9\\state", "Local\\AgentOrchDaemon-9e743809e82fa185"),
        ("C:\\Work\\\u00d6\\State", "c:\\work\\\u00f6\\state", "Local\\AgentOrchDaemon-b1e07a4178714e91"),
        ("C:\\Work\\\u0130\\State", "c:\\work\\\u0130\\state", "Local\\AgentOrchDaemon-a20d2ceda5282c94"),
        ("C:\\Work\\\u03a3\\State", "c:\\work\\\u03c3\\state", "Local\\AgentOrchDaemon-0cb3b707aee03691"),
        ("C:\\Work\\\u0531\\State", "c:\\work\\\u0561\\state", "Local\\AgentOrchDaemon-96af835203da2310"),
        ("C:\\Work\\\u1e9e\\State", "c:\\work\\\u1e9e\\state", "Local\\AgentOrchDaemon-3cd5b5be37edcd9c"),
        ("C:\\Work\\\u212a\\State", "c:\\work\\\u212a\\state", "Local\\AgentOrchDaemon-51f09e9f8a372b91"),
        ("C:\\Work\\\u2126\\State", "c:\\work\\\u2126\\state", "Local\\AgentOrchDaemon-2e7b05b2ae011a33"),
        ("C:\\Work\\\u216b\\State", "c:\\work\\\u217b\\state", "Local\\AgentOrchDaemon-c494b6acf28abd97"),
        ("C:\\Work\\\u24b6\\State", "c:\\work\\\u24d0\\state", "Local\\AgentOrchDaemon-73d4869d859a313d"),
        ("C:\\Work\\\uff21\\State", "c:\\work\\\uff41\\state", "Local\\AgentOrchDaemon-3df7be7f787b73ed"),
        ("C:\\Work\\\u13a0\\State", "c:\\work\\\u13a0\\state", "Local\\AgentOrchDaemon-a45fb58ec71f70c6"),
        ("C:\\Work\\\u1c90\\State", "c:\\work\\\u1c90\\state", "Local\\AgentOrchDaemon-b3b0d6245444ca9b"),
        ("C:\\Work\\\U00010400\\State", "c:\\work\\\U00010428\\state", "Local\\AgentOrchDaemon-26cb256000e33815"),
    ];

    public const string FEED_HELD = "{\n"
        + " \"version\": 1,\n"
        + " \"generatedAt\": 1900000017.0,\n"
        + " \"writerPid\": 0,\n"
        + " \"daemon\": {\n"
        + "  \"pid\": 1,\n"
        + "  \"alive\": true\n"
        + " },\n"
        + " \"hold\": {\n"
        + "  \"on\": true,\n"
        + "  \"by\": \"tester\",\n"
        + "  \"reason\": \"tuning\",\n"
        + "  \"since\": 1900000015.0,\n"
        + "  \"source\": \"editor\",\n"
        + "  \"paused\": [\n"
        + "   \"claude:100:1000\",\n"
        + "   \"claude:200:2000\"\n"
        + "  ],\n"
        + "  \"releasedAt\": 0,\n"
        + "  \"pausedNames\": [\n"
        + "   \"Menu fix\",\n"
        + "   \"Claude 200\"\n"
        + "  ]\n"
        + " },\n"
        + " \"lane\": {\n"
        + "  \"id\": \"<id1>\",\n"
        + "  \"owner\": \"claude:100:1000\",\n"
        + "  \"title\": \"Menu fix\",\n"
        + "  \"displayName\": \"Menu fix\",\n"
        + "  \"sessionId\": \"s100\",\n"
        + "  \"liveness\": \"working\",\n"
        + "  \"kind\": \"PIE\",\n"
        + "  \"state\": \"active\",\n"
        + "  \"phase\": \"preparing\",\n"
        + "  \"activity\": \"in PIE\",\n"
        + "  \"purpose\": \"A: verify menu\",\n"
        + "  \"lastCommand\": \"\",\n"
        + "  \"implicit\": false,\n"
        + "  \"minutes\": 15,\n"
        + "  \"queuedAt\": 1900000000.0,\n"
        + "  \"acquiredAt\": 1900000000.0,\n"
        + "  \"startedAt\": 0.0,\n"
        + "  \"pieStarted\": false,\n"
        + "  \"lane\": \"X\",\n"
        + "  \"releaseReason\": \"\",\n"
        + "  \"editorPid\": 700,\n"
        + "  \"turnDueAt\": 0,\n"
        + "  \"turnBackAt\": 0,\n"
        + "  \"ownsPie\": false\n"
        + " },\n"
        + " \"grants\": [\n"
        + "  {\n"
        + "   \"id\": \"<id1>\",\n"
        + "   \"owner\": \"claude:100:1000\",\n"
        + "   \"title\": \"Menu fix\",\n"
        + "   \"displayName\": \"Menu fix\",\n"
        + "   \"sessionId\": \"s100\",\n"
        + "   \"liveness\": \"working\",\n"
        + "   \"kind\": \"PIE\",\n"
        + "   \"state\": \"active\",\n"
        + "   \"phase\": \"preparing\",\n"
        + "   \"activity\": \"in PIE\",\n"
        + "   \"purpose\": \"A: verify menu\",\n"
        + "   \"lastCommand\": \"\",\n"
        + "   \"implicit\": false,\n"
        + "   \"minutes\": 15,\n"
        + "   \"queuedAt\": 1900000000.0,\n"
        + "   \"acquiredAt\": 1900000000.0,\n"
        + "   \"startedAt\": 0.0,\n"
        + "   \"pieStarted\": false,\n"
        + "   \"lane\": \"X\",\n"
        + "   \"releaseReason\": \"\",\n"
        + "   \"editorPid\": 700,\n"
        + "   \"turnDueAt\": 0,\n"
        + "   \"turnBackAt\": 0,\n"
        + "   \"ownsPie\": false\n"
        + "  }\n"
        + " ],\n"
        + " \"queue\": [\n"
        + "  {\n"
        + "   \"id\": \"<id2>\",\n"
        + "   \"owner\": \"claude:200:2000\",\n"
        + "   \"title\": \"\",\n"
        + "   \"displayName\": \"Claude 200\",\n"
        + "   \"sessionId\": \"\",\n"
        + "   \"liveness\": \"busy\",\n"
        + "   \"kind\": \"Build\",\n"
        + "   \"state\": \"queued\",\n"
        + "   \"phase\": \"queued\",\n"
        + "   \"activity\": \"queued\",\n"
        + "   \"purpose\": \"B: build\",\n"
        + "   \"lastCommand\": \"\",\n"
        + "   \"implicit\": false,\n"
        + "   \"minutes\": 15,\n"
        + "   \"queuedAt\": 1900000007.0,\n"
        + "   \"acquiredAt\": 0.0,\n"
        + "   \"startedAt\": 0.0,\n"
        + "   \"pieStarted\": false,\n"
        + "   \"lane\": \"X\",\n"
        + "   \"releaseReason\": \"\",\n"
        + "   \"editorPid\": 700,\n"
        + "   \"turnDueAt\": 0,\n"
        + "   \"turnBackAt\": 0,\n"
        + "   \"ownsPie\": false,\n"
        + "   \"position\": 1\n"
        + "  }\n"
        + " ],\n"
        + " \"occupants\": [\n"
        + "  \"an unregistered UnrealBuildTool (pid 800, running 32s) - it will finish on its own\",\n"
        + "  \"PIE is running in editor 700 with no grant (a human, or an agent outside the protocol); it is stopped automatically once nobody has touched the keyboard for 5 min\"\n"
        + " ],\n"
        + " \"pie\": {\n"
        + "  \"running\": true,\n"
        + "  \"probedAt\": 1900000015.0\n"
        + " },\n"
        + " \"agents\": [\n"
        + "  {\n"
        + "   \"owner\": \"claude:100:1000\",\n"
        + "   \"kind\": \"claude\",\n"
        + "   \"pid\": 100,\n"
        + "   \"sessionId\": \"s100\",\n"
        + "   \"title\": \"Menu fix\",\n"
        + "   \"displayName\": \"Menu fix\",\n"
        + "   \"cwd\": \"C:\\\\x\",\n"
        + "   \"transcript\": \"\",\n"
        + "   \"state\": \"working\",\n"
        + "   \"stateText\": \"working\",\n"
        + "   \"working\": true,\n"
        + "   \"inTurn\": true,\n"
        + "   \"lastActive\": 1900000000.0,\n"
        + "   \"openTool\": \"\",\n"
        + "   \"openSince\": 0,\n"
        + "   \"waitingOnUser\": false,\n"
        + "   \"grants\": [\n"
        + "    \"<id1>\"\n"
        + "   ],\n"
        + "   \"holdsLane\": true,\n"
        + "   \"paused\": true\n"
        + "  },\n"
        + "  {\n"
        + "   \"owner\": \"claude:200:2000\",\n"
        + "   \"kind\": \"claude\",\n"
        + "   \"pid\": 200,\n"
        + "   \"sessionId\": \"\",\n"
        + "   \"title\": \"\",\n"
        + "   \"displayName\": \"Claude 200\",\n"
        + "   \"cwd\": \"\",\n"
        + "   \"transcript\": \"\",\n"
        + "   \"state\": \"busy\",\n"
        + "   \"stateText\": \"running a tool\",\n"
        + "   \"working\": true,\n"
        + "   \"inTurn\": true,\n"
        + "   \"lastActive\": 1900000017.0,\n"
        + "   \"openTool\": \"\",\n"
        + "   \"openSince\": 0,\n"
        + "   \"waitingOnUser\": false,\n"
        + "   \"grants\": [\n"
        + "    \"<id2>\"\n"
        + "   ],\n"
        + "   \"holdsLane\": false,\n"
        + "   \"paused\": true\n"
        + "  },\n"
        + "  {\n"
        + "   \"owner\": \"claude:300:3000\",\n"
        + "   \"kind\": \"claude\",\n"
        + "   \"pid\": 300,\n"
        + "   \"sessionId\": \"s300\",\n"
        + "   \"title\": \"\",\n"
        + "   \"displayName\": \"Claude 300\",\n"
        + "   \"cwd\": \"\",\n"
        + "   \"transcript\": \"\",\n"
        + "   \"state\": \"busy\",\n"
        + "   \"stateText\": \"running a tool\",\n"
        + "   \"working\": true,\n"
        + "   \"inTurn\": true,\n"
        + "   \"lastActive\": 1900000012.0,\n"
        + "   \"openTool\": \"Bash\",\n"
        + "   \"openSince\": 1900000012.0,\n"
        + "   \"waitingOnUser\": false,\n"
        + "   \"grants\": [],\n"
        + "   \"holdsLane\": false,\n"
        + "   \"paused\": false\n"
        + "  }\n"
        + " ],\n"
        + " \"tasks\": [\n"
        + "  {\n"
        + "   \"id\": \"<id3>\",\n"
        + "   \"owner\": \"claude:300:3000\",\n"
        + "   \"ownerName\": \"Claude 300\",\n"
        + "   \"ownerAlive\": true,\n"
        + "   \"title\": \"Fix the thing\",\n"
        + "   \"state\": \"in_progress\",\n"
        + "   \"nextStep\": \"build\",\n"
        + "   \"blockedOn\": \"\",\n"
        + "   \"why\": \"\",\n"
        + "   \"updated\": 1900000012.0\n"
        + "  },\n"
        + "  {\n"
        + "   \"id\": \"<id4>\",\n"
        + "   \"owner\": \"claude:400:4000\",\n"
        + "   \"ownerName\": \"gone\",\n"
        + "   \"ownerAlive\": false,\n"
        + "   \"title\": \"Left over\",\n"
        + "   \"state\": \"orphaned\",\n"
        + "   \"nextStep\": \"\",\n"
        + "   \"blockedOn\": \"\",\n"
        + "   \"why\": \"\",\n"
        + "   \"updated\": 1900000015.0\n"
        + "  }\n"
        + " ],\n"
        + " \"tasksLeftOver\": 1,\n"
        + " \"editors\": [\n"
        + "  {\n"
        + "   \"pid\": 700,\n"
        + "   \"role\": \"main\",\n"
        + "   \"rendering\": true,\n"
        + "   \"pie\": true,\n"
        + "   \"onIt\": \"user\",\n"
        + "   \"onItName\": \"you\",\n"
        + "   \"notRespondingSince\": 0,\n"
        + "   \"frozen\": false\n"
        + "  },\n"
        + "  {\n"
        + "   \"pid\": 710,\n"
        + "   \"role\": \"headless\",\n"
        + "   \"rendering\": false,\n"
        + "   \"pie\": null,\n"
        + "   \"onIt\": \"\",\n"
        + "   \"onItName\": \"\",\n"
        + "   \"notRespondingSince\": 0,\n"
        + "   \"frozen\": false\n"
        + "  }\n"
        + " ],\n"
        + " \"summary\": {\n"
        + "  \"state\": \"hold\",\n"
        + "  \"dot\": \"blue\",\n"
        + "  \"text\": \"You have the editor\",\n"
        + "  \"piePid\": 700,\n"
        + "  \"takePauses\": []\n"
        + " }\n"
        + "}";

    public const string FEED_RELEASED = "{\n"
        + " \"version\": 1,\n"
        + " \"generatedAt\": 1900000021.0,\n"
        + " \"writerPid\": 0,\n"
        + " \"daemon\": {\n"
        + "  \"pid\": 1,\n"
        + "  \"alive\": true\n"
        + " },\n"
        + " \"hold\": {\n"
        + "  \"on\": false,\n"
        + "  \"by\": \"tester\",\n"
        + "  \"reason\": \"\",\n"
        + "  \"since\": 0,\n"
        + "  \"source\": \"\",\n"
        + "  \"paused\": [],\n"
        + "  \"releasedAt\": 1900000021.0,\n"
        + "  \"pausedNames\": []\n"
        + " },\n"
        + " \"lane\": {\n"
        + "  \"id\": \"<id1>\",\n"
        + "  \"owner\": \"claude:100:1000\",\n"
        + "  \"title\": \"Menu fix\",\n"
        + "  \"displayName\": \"Menu fix\",\n"
        + "  \"sessionId\": \"s100\",\n"
        + "  \"liveness\": \"working\",\n"
        + "  \"kind\": \"PIE\",\n"
        + "  \"state\": \"active\",\n"
        + "  \"phase\": \"preparing\",\n"
        + "  \"activity\": \"in PIE\",\n"
        + "  \"purpose\": \"A: verify menu\",\n"
        + "  \"lastCommand\": \"\",\n"
        + "  \"implicit\": false,\n"
        + "  \"minutes\": 15,\n"
        + "  \"queuedAt\": 1900000000.0,\n"
        + "  \"acquiredAt\": 1900000000.0,\n"
        + "  \"startedAt\": 0.0,\n"
        + "  \"pieStarted\": false,\n"
        + "  \"lane\": \"X\",\n"
        + "  \"releaseReason\": \"\",\n"
        + "  \"editorPid\": 700,\n"
        + "  \"turnDueAt\": 1900001206.0,\n"
        + "  \"turnBackAt\": 1900001806.0,\n"
        + "  \"ownsPie\": false\n"
        + " },\n"
        + " \"grants\": [\n"
        + "  {\n"
        + "   \"id\": \"<id1>\",\n"
        + "   \"owner\": \"claude:100:1000\",\n"
        + "   \"title\": \"Menu fix\",\n"
        + "   \"displayName\": \"Menu fix\",\n"
        + "   \"sessionId\": \"s100\",\n"
        + "   \"liveness\": \"working\",\n"
        + "   \"kind\": \"PIE\",\n"
        + "   \"state\": \"active\",\n"
        + "   \"phase\": \"preparing\",\n"
        + "   \"activity\": \"in PIE\",\n"
        + "   \"purpose\": \"A: verify menu\",\n"
        + "   \"lastCommand\": \"\",\n"
        + "   \"implicit\": false,\n"
        + "   \"minutes\": 15,\n"
        + "   \"queuedAt\": 1900000000.0,\n"
        + "   \"acquiredAt\": 1900000000.0,\n"
        + "   \"startedAt\": 0.0,\n"
        + "   \"pieStarted\": false,\n"
        + "   \"lane\": \"X\",\n"
        + "   \"releaseReason\": \"\",\n"
        + "   \"editorPid\": 700,\n"
        + "   \"turnDueAt\": 1900001206.0,\n"
        + "   \"turnBackAt\": 1900001806.0,\n"
        + "   \"ownsPie\": false\n"
        + "  }\n"
        + " ],\n"
        + " \"queue\": [\n"
        + "  {\n"
        + "   \"id\": \"<id2>\",\n"
        + "   \"owner\": \"claude:200:2000\",\n"
        + "   \"title\": \"\",\n"
        + "   \"displayName\": \"Claude 200\",\n"
        + "   \"sessionId\": \"\",\n"
        + "   \"liveness\": \"busy\",\n"
        + "   \"kind\": \"Build\",\n"
        + "   \"state\": \"queued\",\n"
        + "   \"phase\": \"queued\",\n"
        + "   \"activity\": \"queued\",\n"
        + "   \"purpose\": \"B: build\",\n"
        + "   \"lastCommand\": \"\",\n"
        + "   \"implicit\": false,\n"
        + "   \"minutes\": 15,\n"
        + "   \"queuedAt\": 1900000007.0,\n"
        + "   \"acquiredAt\": 0.0,\n"
        + "   \"startedAt\": 0.0,\n"
        + "   \"pieStarted\": false,\n"
        + "   \"lane\": \"X\",\n"
        + "   \"releaseReason\": \"\",\n"
        + "   \"editorPid\": 700,\n"
        + "   \"turnDueAt\": 0,\n"
        + "   \"turnBackAt\": 0,\n"
        + "   \"ownsPie\": false,\n"
        + "   \"position\": 1\n"
        + "  }\n"
        + " ],\n"
        + " \"occupants\": [\n"
        + "  \"an unregistered UnrealBuildTool (pid 800, running 36s) - it will finish on its own\",\n"
        + "  \"PIE is running in editor 700 with no grant (a human, or an agent outside the protocol); it is stopped automatically once nobody has touched the keyboard for 5 min\"\n"
        + " ],\n"
        + " \"pie\": {\n"
        + "  \"running\": true,\n"
        + "  \"probedAt\": 1900000015.0\n"
        + " },\n"
        + " \"agents\": [\n"
        + "  {\n"
        + "   \"owner\": \"claude:100:1000\",\n"
        + "   \"kind\": \"claude\",\n"
        + "   \"pid\": 100,\n"
        + "   \"sessionId\": \"s100\",\n"
        + "   \"title\": \"Menu fix\",\n"
        + "   \"displayName\": \"Menu fix\",\n"
        + "   \"cwd\": \"C:\\\\x\",\n"
        + "   \"transcript\": \"\",\n"
        + "   \"state\": \"working\",\n"
        + "   \"stateText\": \"working\",\n"
        + "   \"working\": true,\n"
        + "   \"inTurn\": true,\n"
        + "   \"lastActive\": 1900000000.0,\n"
        + "   \"openTool\": \"\",\n"
        + "   \"openSince\": 0,\n"
        + "   \"waitingOnUser\": false,\n"
        + "   \"grants\": [\n"
        + "    \"<id1>\"\n"
        + "   ],\n"
        + "   \"holdsLane\": true,\n"
        + "   \"paused\": false\n"
        + "  },\n"
        + "  {\n"
        + "   \"owner\": \"claude:200:2000\",\n"
        + "   \"kind\": \"claude\",\n"
        + "   \"pid\": 200,\n"
        + "   \"sessionId\": \"\",\n"
        + "   \"title\": \"\",\n"
        + "   \"displayName\": \"Claude 200\",\n"
        + "   \"cwd\": \"\",\n"
        + "   \"transcript\": \"\",\n"
        + "   \"state\": \"busy\",\n"
        + "   \"stateText\": \"running a tool\",\n"
        + "   \"working\": true,\n"
        + "   \"inTurn\": true,\n"
        + "   \"lastActive\": 1900000021.0,\n"
        + "   \"openTool\": \"\",\n"
        + "   \"openSince\": 0,\n"
        + "   \"waitingOnUser\": false,\n"
        + "   \"grants\": [\n"
        + "    \"<id2>\"\n"
        + "   ],\n"
        + "   \"holdsLane\": false,\n"
        + "   \"paused\": false\n"
        + "  },\n"
        + "  {\n"
        + "   \"owner\": \"claude:300:3000\",\n"
        + "   \"kind\": \"claude\",\n"
        + "   \"pid\": 300,\n"
        + "   \"sessionId\": \"s300\",\n"
        + "   \"title\": \"\",\n"
        + "   \"displayName\": \"Claude 300\",\n"
        + "   \"cwd\": \"\",\n"
        + "   \"transcript\": \"\",\n"
        + "   \"state\": \"busy\",\n"
        + "   \"stateText\": \"running a tool\",\n"
        + "   \"working\": true,\n"
        + "   \"inTurn\": true,\n"
        + "   \"lastActive\": 1900000012.0,\n"
        + "   \"openTool\": \"Bash\",\n"
        + "   \"openSince\": 1900000012.0,\n"
        + "   \"waitingOnUser\": false,\n"
        + "   \"grants\": [],\n"
        + "   \"holdsLane\": false,\n"
        + "   \"paused\": false\n"
        + "  }\n"
        + " ],\n"
        + " \"tasks\": [\n"
        + "  {\n"
        + "   \"id\": \"<id3>\",\n"
        + "   \"owner\": \"claude:300:3000\",\n"
        + "   \"ownerName\": \"Claude 300\",\n"
        + "   \"ownerAlive\": true,\n"
        + "   \"title\": \"Fix the thing\",\n"
        + "   \"state\": \"in_progress\",\n"
        + "   \"nextStep\": \"build\",\n"
        + "   \"blockedOn\": \"\",\n"
        + "   \"why\": \"\",\n"
        + "   \"updated\": 1900000012.0\n"
        + "  },\n"
        + "  {\n"
        + "   \"id\": \"<id4>\",\n"
        + "   \"owner\": \"claude:400:4000\",\n"
        + "   \"ownerName\": \"gone\",\n"
        + "   \"ownerAlive\": false,\n"
        + "   \"title\": \"Left over\",\n"
        + "   \"state\": \"orphaned\",\n"
        + "   \"nextStep\": \"\",\n"
        + "   \"blockedOn\": \"\",\n"
        + "   \"why\": \"\",\n"
        + "   \"updated\": 1900000015.0\n"
        + "  }\n"
        + " ],\n"
        + " \"tasksLeftOver\": 1,\n"
        + " \"editors\": [\n"
        + "  {\n"
        + "   \"pid\": 700,\n"
        + "   \"role\": \"main\",\n"
        + "   \"rendering\": true,\n"
        + "   \"pie\": true,\n"
        + "   \"onIt\": \"claude:100:1000\",\n"
        + "   \"onItName\": \"Menu fix\",\n"
        + "   \"notRespondingSince\": 0,\n"
        + "   \"frozen\": false\n"
        + "  },\n"
        + "  {\n"
        + "   \"pid\": 710,\n"
        + "   \"role\": \"headless\",\n"
        + "   \"rendering\": false,\n"
        + "   \"pie\": null,\n"
        + "   \"onIt\": \"\",\n"
        + "   \"onItName\": \"\",\n"
        + "   \"notRespondingSince\": 0,\n"
        + "   \"frozen\": false\n"
        + "  }\n"
        + " ],\n"
        + " \"summary\": {\n"
        + "  \"state\": \"lane\",\n"
        + "  \"dot\": \"orange\",\n"
        + "  \"text\": \"Menu fix - in PIE\",\n"
        + "  \"piePid\": 700,\n"
        + "  \"takePauses\": [\n"
        + "   \"Menu fix\",\n"
        + "   \"Claude 200\"\n"
        + "  ]\n"
        + " }\n"
        + "}";

    public static readonly (string? Reason, string Summary)[] SESSION_END =
    [
        ("clear", "blocked_on_agent=parked blocked_on_user=parked done=done in_progress=parked someone_else=in_progress | ended=1 reason=clear in_turn=0 stopped=11 state=ended"),
        ("logout", "blocked_on_agent=parked blocked_on_user=parked done=done in_progress=parked someone_else=in_progress | ended=1 reason=logout in_turn=0 stopped=11 state=ended"),
        ("prompt_input_exit", "blocked_on_agent=parked blocked_on_user=parked done=done in_progress=parked someone_else=in_progress | ended=1 reason=prompt_input_exit in_turn=0 stopped=11 state=ended"),
        ("other", "blocked_on_agent=orphaned@11 blocked_on_user=blocked done=done in_progress=orphaned@11 someone_else=in_progress | ended=1 reason=other in_turn=0 stopped=11 state=ended"),
        (null, "blocked_on_agent=orphaned@11 blocked_on_user=blocked done=done in_progress=orphaned@11 someone_else=in_progress | ended=1 reason=other in_turn=0 stopped=11 state=ended"),
        ("CLEAR", "blocked_on_agent=orphaned@11 blocked_on_user=blocked done=done in_progress=orphaned@11 someone_else=in_progress | ended=1 reason=CLEAR in_turn=0 stopped=11 state=ended"),
        ("", "blocked_on_agent=orphaned@11 blocked_on_user=blocked done=done in_progress=orphaned@11 someone_else=in_progress | ended=1 reason=other in_turn=0 stopped=11 state=ended"),
    ];

    public const string SESSION_END_GRANT = "done/reclaimed/owner stopped working (ended) | after SessionStart: working | brief: [orchestrator] The orchestrator reclaimed your PIE grant {id8} because you stopped working (ended). Its PIE is stopped and the test processes it launched are killed before the lane moves on (a PIE stays up only while the user holds the editor), and a ue_python.py call from a background chain of yours is refused until you hold the lane again. Acquire again when ready: Tools/Orchestrator/orch.cmd acquire --kind PIE --purpose \"...\" --wait 540";

    public static readonly string[] USER_WAIT = ["prompt: wait=-1 state=working", "permission: wait=10 state=working", "at USER_WAIT: wait=10 state=working", "past USER_WAIT: wait=10 state=waiting-user", "second permission: wait=10 state=waiting-user", "post: wait=-1 state=working", "idle notification: wait=-1 state=working", "message only: wait=316 state=working", "prompt clears: wait=-1 state=working", "ask: wait=321 state=busy", "ask past USER_WAIT: wait=321 state=waiting-user", "acquire: wait=321 state=waiting-user", "grant: done/queued owner stopped working (waiting-user)", "feed: waitingOnUser=[True]"];

    public static readonly (bool Shell, string Summary)[] HUNG =
    [
        (false, "before=busy at=hung grant=done/owner stopped working (hung)"),
        (true, "before=busy at=busy grant=active/"),
    ];

    public static readonly string[] RESURRECT_ARGS = ["C:\\fake\\claude.exe", "-p", "--resume", "sess-R", "--permission-mode", "auto", "The orchestrator restarted you: your previous process died in the middle of task {tid} (\"Long job\"). Next step you recorded: rebuild the menu widget. Handoff notes: half done. Files: Source/A.cpp. Check the workspace state first (`Tools/Orchestrator/orch.cmd status`, `Tools/Orchestrator/orch.cmd task list`), then carry the task through to verified completion and close it with `Tools/Orchestrator/orch.cmd task done {tid} --evidence \"...\"`. If it now needs a decision from the user, record `Tools/Orchestrator/orch.cmd task block {tid} --on user --why \"...\"` and stop."];

    public const long RESURRECT_FLAGS = 134218248;

    public const string RESURRECT_LOG = "resume\\{tid}-1.log";

    public const string RESURRECT_TASK = "resuming 1 0";

    public const string RESURRECT_JOURNAL = "2030-03-17T17:46:40Z resume     claude:100:1000                    task {tid}: relaunched session sess-R headless (log {resume}\\{tid}-1.log)";

    public static readonly (long Flags, string Verb, bool DetachedStdio)[] ENSURE_DAEMON =
    [
        (150995464, "daemon", true),
        (134218248, "daemon", true),
    ];

    public static readonly (string Event, string Command, int Code, string Output)[] HOOK_ERROR =
    [
        ("PreToolUse", "\"C:/UE/Engine/Build/BatchFiles/Build.bat\" MyGameEditor Win64 Development -Project=\"C:/x/MyGame.uproject\" -waitmutex", 0, "{\"hookSpecificOutput\": {\"hookEventName\": \"PreToolUse\", \"permissionDecision\": \"deny\", \"permissionDecisionReason\": \"ORCHESTRATOR internal error (OperationalError('unable to open database file')). The command touches shared editor/build state, so it was not run. Retry once; if it repeats, run `Tools/Orchestrator/orch.cmd status` and report the error.\"}}"),
        ("PreToolUse", "grep -rn foo Source", 0, ""),
        ("PreToolUse", "\"C:/UE/Engine/Build/BatchFiles/Build.bat\" MyGameEditor Win64 Development -Project=\"C:/x/MyGame.uproject\" -waitmutex -singlefile=\"C:/x/A.cpp\"", 0, ""),
        ("PostToolUse", "\"C:/UE/Engine/Build/BatchFiles/Build.bat\" MyGameEditor Win64 Development -Project=\"C:/x/MyGame.uproject\" -waitmutex", 0, ""),
    ];

    public static readonly string[] HOOK_ERROR_JOURNAL = ["2030-03-17T17:46:40Z hook-error -                                  PreToolUse: OperationalError('unable to open database file')", "2030-03-17T17:46:40Z hook-error -                                  PreToolUse: OperationalError('unable to open database file')", "2030-03-17T17:46:40Z hook-error -                                  PreToolUse: OperationalError('unable to open database file')", "2030-03-17T17:46:40Z hook-error -                                  PostToolUse: OperationalError('unable to open database file')"];

    public static readonly (string Hex, string SessionId)[] STDIN =
    [
        ("ff", "s\ufffd"),
        ("c3", "s\ufffd"),
        ("e282", "s\ufffd"),
        ("e28241", "s\ufffdA"),
        ("f09f98", "s\ufffd"),
        ("eda080", "s\ufffd\ufffd\ufffd"),
        ("c0af", "s\ufffd\ufffd"),
        ("f4908080", "s\ufffd\ufffd\ufffd\ufffd"),
        ("8080", "s\ufffd\ufffd"),
        ("61ff62fe", "sa\ufffdb\ufffd"),
        ("efbfbd", "s\ufffd"),
        ("f09f9880", "s\U0001f600"),
    ];

    public const string JOURNAL_BYTES = "2030-03-17T17:46:40Z grant      claude:100:1000                    abc def\r\n"
        + "2030-03-17T17:46:40Z daemon     -                                  x\r\n"
        + "2030-03-17T17:46:40Z a-very-long-kind -                                  y\r\n";

    public const string STATUS_8100 = "ORCHESTRATOR status (2030-03-17T20:01:40Z)\n"
        + "  GRANT    {id8} | PIE | preparing | owner=claude:100:1000 [busy] | A: long | expected 15 min | since 2.2h ago\n"
        + "  PIE      not running (probed 2.2h ago)\n"
        + "  AGENT    claude:100:1000                      busy             active 0s ago\n"
        + "  daemon pid - | resurrection on | journal {journal}\n";
}
