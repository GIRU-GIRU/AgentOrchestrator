"""Writes PythonGoldens.cs: reference values computed by running the live orch.py, for the C# port's tests.

    python AgentManager.Orchestrator.Tests/Goldens/make_goldens.py [path to .claude/scripts/orch]

The default is this repository's own .claude/scripts/orch. orch.py is imported the way .claude/scripts/tests/orch_test.py does
it (a temp ORCH_STATE, ORCH_NO_DAEMON=1, ORCH_UPROJECT=MyGame.uproject, a fake clock and process table), so nothing touches
Saved/Orchestration, the editor or the real process list. Regenerate when
orch.py changes, and read the diff: a changed golden is a behaviour change the port has to follow.
"""
import argparse
import contextlib
import gc
import hashlib
import io
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
ORCH_DIR = sys.argv[1] if len(sys.argv) > 1 else os.path.abspath(os.path.join(HERE, '..', '..', '..', '.claude', 'scripts', 'orch'))
OUTPUT = os.path.join(HERE, 'PythonGoldens.cs')

os.environ['COLUMNS'] = '80'
STATE = tempfile.mkdtemp(prefix='orch_gold_')
os.environ['ORCH_STATE'] = STATE
os.environ['ORCH_NO_DAEMON'] = '1'
os.environ['ORCH_UPROJECT'] = 'MyGame.uproject'
for _name in ('ORCH_SANDBOX', 'ORCH_OWNER', 'ORCH_DEPLOY_PATTERN', 'UE_ROOT'):
	os.environ.pop(_name, None)
sys.path.insert(0, ORCH_DIR)
import orch  # noqa: E402

START = 1_900_000_000.0
CLOCK = [START]
orch.now = lambda: CLOCK[0]
orch.time.sleep = lambda s: advance(s)
orch.kill_tree = lambda pid: None
orch.human_idle_seconds = lambda: 0
PROCS = {}
CURRENT = [None]


def advance(seconds):
	CLOCK[0] += seconds


def proc(pid, ppid, name, start=None, cmd=''):
	PROCS[pid] = orch.Proc(pid, ppid, name, start or pid * 10, cmd)


def fake_agent(snap, pid=None):
	p = snap.procs.get(CURRENT[0])
	return ('claude', p) if p else (None, None)


orch.SNAPSHOT = lambda: orch.Snapshot([orch.Proc(p.pid, p.ppid, p.name, p.start, p.cmd) for p in PROCS.values()])
orch.find_agent_process = fake_agent


def reset():
	fresh = tempfile.mkdtemp(dir=STATE)
	orch.STATE_DIR = fresh
	orch.DB_PATH = os.path.join(fresh, 'orch.db')
	orch.MIRROR_PATH = os.path.join(fresh, 'orch-mirror.json')
	orch.EVENTS_PATH = os.path.join(fresh, 'orch-events.log')
	orch.HOOK_FIELDS_PATH = os.path.join(fresh, 'orch-hook-fields.log')
	orch.STATUS_PATH = os.path.join(fresh, 'orch-status.json')
	orch.RESUME_DIR = os.path.join(fresh, 'resume')
	PROCS.clear()
	CLOCK[0] = START
	proc(1, 0, 'explorer.exe')
	for pid in (100, 200, 300):
		proc(pid, 1, 'claude.exe')
	return fresh


def owner(pid):
	return 'claude:%d:%d' % (pid, pid * 10)


def run_hook(pid, event, **payload):
	CURRENT[0] = pid
	buf = io.StringIO()
	with contextlib.redirect_stdout(buf):
		orch.hook(event, payload)
	return buf.getvalue()


def cli(pid, *argv):
	CURRENT[0] = pid
	out, err = io.StringIO(), io.StringIO()
	with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
		try:
			code = orch.main(list(argv))
		except SystemExit as exc:
			code = exc.code
	return code, out.getvalue() + err.getvalue()


def state_of(pid):
	db = orch.connect()
	return orch.owner_state(orch.get_owner(db, owner(pid)), orch.SNAPSHOT())


def normalize(text):
	"""Grant and task ids are uuid4 and writerPid is the writing process: placeholders, in order of first appearance."""
	ids = {}
	text = re.sub(r'"writerPid": \d+', '"writerPid": 0', text)
	return re.sub(r'\b[0-9a-f]{32}\b', lambda m: ids.setdefault(m.group(0), '<id%d>' % (len(ids) + 1)), text)


G = {}

# ------------------------------------------------------------ argparse (build_parser, Python 3.13 _parse_known_args)
ARGV = [
	['msg', 'hello there', '--to', 'bob'],
	['msg', '--to', 'bob', 'hello'],
	['msg', '--to', 'bob'],
	['msg', 'hi', '--to', 'bob', 'extra'],
	['msg', '--to', 'bob', '--', '--not-an-option'],
	['msg', '--to=bob', 'x'],
	['msg', '--t', 'bob', 'x'],
	['msg', '--to', 'bob', 'a b -c'],
	['msg', 'hi'],
	['task', 'start', '--next', 'build', 'Fix it'],
	['task', '--next', 'build', 'start', 'Fix it'],
	['task', 'start', 'Fix it', '--next', 'build', '--files', 'a.cpp'],
	['task', 'block', '--on', 'agent', 'abc123', '--why', 'waiting'],
	['task', 'handoff', '--note', 'n', 'abc', '--to', 'x', '--all'],
	['task', 'start', '--next', 'build'],
	['task', 'start', 'Fix', 'it'],
	['task', 'list', '--all', 'extra1', 'extra2'],
	['task', 'start', '--', '-5 things'],
	['task'],
	['task', 'nope'],
	['--as', 'Bob', 'task', 'start', 'T', '--to', 'x'],
	['hold', '--reason', 'x', 'on', '--source', 'editor'],
	['hold', '--json'],
	['hold', 'wait', '--wait', '0'],
	['hold', 'sideways'],
	['inbox', '--wait', '5', 'menu-work'],
	['inbox', 'menu-work', '--wait', '5'],
	['inbox', '-5'],
	['inbox', '--wait=-1'],
	['inbox', 'a', 'b'],
	['--as', 'Codex Bob', 'inbox', 'menu-work', '--wait', '3'],
	['--owner', 'codex:x', '--owner-pid', '42', 'status', '--json', '--history', '3'],
	['--owner-pid', 'x', 'status'],
	['hook', '--payload-file', 'p.json', 'PreToolUse'],
	['hook', 'Stop', '--payload-file=p.json'],
	['config', 'resurrect', 'off'],
	['config', 'resurrect', 'on', '--bogus'],
	['config', 'resurrect'],
	['acquire', '--kind', 'Build', '--purp', 'x', '--wa', '0'],
	['acquire', '--kind=Build', '--minutes=20'],
	['acquire', '--wait', '-1'],
	['acquire', '--purpose'],
	['acquire', '--minutes', 'abc'],
	['acquire', '--kind', 'Nope'],
	['acquire', '--keep-processes=yes'],
	['finish', '--keep'],
	['finish', '--keep-pie', '--id', 'abc', '--evidence', 'idle'],
	['name'],
	['name', 'Alice', 'Bob'],
	['recover'],
	['recover', '--id', 'abc', '--handoff-confirmed', '--reason', 'agreed'],
	['transfer', '--to', 'claude:1:2', '--id', 'x'],
	['status', 'x'],
	['bogus'],
	['guard', '--operation', 'PieStart'],
	['guard', '--operation', 'Nap'],
	['ready', '--code-evidence', 'c', '--editor-pid', '4242', '--map', '/Game/Menu'],
	[],
]
cases = []
for argv in ARGV:
	p = orch.build_parser()
	so, se = io.StringIO(), io.StringIO()
	with contextlib.redirect_stdout(so), contextlib.redirect_stderr(se):
		try:
			ns = p.parse_args(argv)
			cases.append((argv, 'ns:' + json.dumps(vars(ns))))
		except SystemExit as exc:
			cases.append((argv, 'exit:%d:%s' % (exc.code, se.getvalue() + so.getvalue())))
G['argparse'] = cases

# ------------------------------------------------------------ float repr, '%.1f', json.dumps / json.loads
G['repr'] = [(r, repr(float(r))) for r in ['1e16', '1234567890123456.0', '0.0001', '1e-05', '1e22', '123456789.98765433',
	'0.30000000000000004', '5e-324', '1900000000.0', '-0.0', '1.5', '100.0', '1e15', '9999999999999998.0', '0.001', '2.5e-07',
	'1.7976931348623157e308', '-12.75', '0.1', '1900000012.25']]
G['fixed1'] = [(r, '%.1f' % float(r)) for r in ['2.25', '0.25', '0.75', '2.75', '1.45', '1.55', '0.05', '2.35', '10.25', '1.5', '-0.25',
	'2.2502777777777778', '1.5013888888888889']]
dump_inputs = [
	('caf\u00e9\U0001F600\x7f\n"\\\t\x00\x1f\u2028\b\f\r/', None, True),
	({'a': [], 'b': {}, 'c': [1, 2.0, None, True, 'x'], 'd': {'e': [{}]}}, 1, True),
	({'a': [1, [2, []]], 'b': {'c': {}}}, 2, True),
	({'a': [1, {'b': None}], 'c': -0.0, 'd': 10 ** 20, 'e': float('nan'), 'f': float('inf'), 'g': float('-inf'), 'h': 1e16, 'i': 0.0001}, None, True),
	({'k\u00e9': 'v\U0001F600\x7f\x01'}, None, False),
	([], 1, True),
	({}, 2, True),
]
G['dumps'] = [(json.dumps(value), indent, ascii_only, json.dumps(value, indent=indent, ensure_ascii=ascii_only)) for value, indent, ascii_only in dump_inputs]
loads = []
for text in ['[1,]', '{"a" 1}', '1 2', '"abc', '"a\nb"', '"\\x"', '"\\u12G4"', '"\\u12', '{"a":1,}', '', '  ', 'tru', '[1 2]', '{1:2}', '-',
		'01', '"\\ud800"', '"\\ud83d\\ude00"', '[1, "a\\', '{"a": [1, 2', '\ufeff{}', '{"a": 1} x', '[1e5, -0, 1.5E-3, 2e+2, -12]', '{"a": 1, "a": 2}',
		'[NaN, Infinity, -Infinity]', '123456789012345678901234567890', '"\\/\\b\\f\\n\\r\\t"', '[]x', '{"a":}', '[,1]', '"\t"']:
	try:
		loads.append((text, 'value:' + json.dumps(json.loads(text))))
	except ValueError as exc:
		loads.append((text, 'error:%s: %s' % (type(exc).__name__, exc)))
G['loads'] = loads
normcase = []
for path in [r'C:\Work\MyGame\Saved\Orchestration', 'c:/work/mygame/saved/orchestration', 'C:\\State\\'] + [
		'C:\\Work\\' + chr(c) + '\\State' for c in (0xC9, 0xD6, 0x130, 0x3A3, 0x531, 0x1E9E, 0x212A, 0x2126, 0x216B, 0x24B6, 0xFF21, 0x13A0, 0x1C90, 0x10400)]:
	normcase.append((path, os.path.normcase(path), 'Local\\AgentOrchDaemon-' + hashlib.sha1(os.path.normcase(path).encode('utf-8')).hexdigest()[:16]))
G['normcase'] = normcase
G['list2cmdline'] = [(args, subprocess.list2cmdline(args)) for args in [
	['a b', 'c'], ['a"b'], ['a\\'], ['a\\ b\\'], [''], ['tab\there'], ['x\\"y'], ['C:\\fake\\claude.exe', '-p', '--resume', 'sess', '"quoted" `tick` \\"esc\\"'],
	['trailing\\\\'], ['two  spaces']]]

# ------------------------------------------------------------ write_status feed (orch-status.json)
BUILD = '"C:/UE/Engine/Build/BatchFiles/Build.bat" MyGameEditor Win64 Development -Project="C:/x/MyGame.uproject" -waitmutex'
reset()
run_hook(100, 'UserPromptSubmit', prompt='fix the menu', session_id='s100', session_title='Menu fix', cwd='C:\\x')
cli(100, 'acquire', '--kind', 'PIE', '--purpose', 'A: verify menu', '--wait', '0')
advance(7)
proc(201, 200, 'bash.exe')
cli(200, 'acquire', '--kind', 'Build', '--purpose', 'B: build', '--wait', '0')
advance(5)
run_hook(300, 'PreToolUse', tool_name='Bash', tool_input={'command': 'grep -rn foo Source'}, session_id='s300', transcript_path='')
cli(300, 'task', 'start', 'Fix the thing', '--next', 'build')
advance(3)
proc(400, 1, 'claude.exe')
run_hook(400, 'UserPromptSubmit', prompt='gone', session_id='s400')
cli(400, 'task', 'start', 'Left over')
PROCS.pop(400)
proc(700, 1, 'unrealeditor.exe', cmd='UnrealEditor.exe C:\\x\\MyGame.uproject')
proc(710, 1, 'unrealeditor.exe', cmd='UnrealEditor.exe C:\\x\\MyGame.uproject -nullrhi')
cli(None, 'hold', 'on', '--reason', 'tuning', '--source', 'editor', '--by', 'tester')
proc(800, 1, 'dotnet.exe', int((CLOCK[0] - 30) * 1e7) + orch.DOTNET_TICKS_AT_UNIX_EPOCH, 'dotnet UnrealBuildTool.dll MyGameEditor Win64 Development')
db = orch.connect()
with orch.Tx(db):
	orch.meta_set(db, 'pie_probe', json.dumps({'at': CLOCK[0], 'running': True, 'editor_pid': 700}))
	orch.meta_set(db, 'daemon_pid', '1')
	orch.meta_set(db, 'daemon_ticks', '10')
advance(2)
orch.tick(db, None, True)
G['feed_held'] = normalize(open(orch.STATUS_PATH, encoding='utf-8').read())
advance(4)
cli(None, 'hold', 'off')
orch.tick(db, None, True)
G['feed_released'] = normalize(open(orch.STATUS_PATH, encoding='utf-8').read())

# ------------------------------------------------------------ SessionEnd: deliberate reasons park, others orphan
session_end = []
for reason in ('clear', 'logout', 'prompt_input_exit', 'other', None, 'CLEAR', ''):
	reset()
	ids = []
	for title in ('in progress', 'blocked on user', 'blocked on agent', 'done'):
		ids.append(cli(100, 'task', 'start', title)[1].split()[1])
	cli(100, 'task', 'block', ids[1], '--on', 'user', '--why', 'which map?')
	cli(100, 'task', 'block', ids[2], '--on', 'agent', '--why', 'waiting on B')
	cli(100, 'task', 'done', ids[3], '--evidence', 'shipped')
	cli(200, 'task', 'start', 'someone else')
	advance(11)
	payload = {'session_id': 's100'}
	if reason is not None:
		payload['reason'] = reason
	run_hook(100, 'SessionEnd', **payload)
	db = orch.connect()
	tasks = ' '.join('%s=%s%s' % (r['title'].replace(' ', '_'), r['state'], '@%g' % (r['orphaned_at'] - START) if r['orphaned_at'] else '')
		for r in db.execute('SELECT * FROM tasks ORDER BY created, title').fetchall())
	o = orch.get_owner(db, owner(100))
	session_end.append((reason, '%s | ended=%d reason=%s in_turn=%d stopped=%g state=%s' % (
		tasks, o['ended'], o['ended_reason'], o['in_turn'], o['stopped_at'] - START, orch.owner_state(o, orch.SNAPSHOT()))))
G['session_end'] = session_end
reset()
cli(100, 'acquire', '--kind', 'PIE', '--purpose', 'A: pie', '--wait', '0')
run_hook(100, 'SessionEnd', reason='clear', session_id='s100')
db = orch.connect()
g = db.execute('SELECT * FROM grants').fetchone()
brief = json.loads(run_hook(100, 'SessionStart', session_id='s100'))['hookSpecificOutput']['additionalContext']
G['session_end_grant'] = '%s/%s/%s | after SessionStart: %s | brief: %s' % (g['state'], g['phase'], g['release_reason'], state_of(100),
	brief.splitlines()[-1].replace(g['id'][:8], '{id8}'))

# ------------------------------------------------------------ Notification and the user-wait tools
reset()
steps = []


def note(label):
	db = orch.connect()
	o = orch.get_owner(db, owner(100))
	steps.append('%s: wait=%g state=%s' % (label, (o['user_wait_since'] - START) if o['user_wait_since'] else -1, orch.owner_state(o, orch.SNAPSHOT())))


run_hook(100, 'UserPromptSubmit', prompt='go', session_id='s100')
note('prompt')
advance(10)
run_hook(100, 'Notification', notification_type='permission_prompt', message='Claude needs your permission to use Bash', session_id='s100')
note('permission')
advance(orch.USER_WAIT)
note('at USER_WAIT')
advance(1)
note('past USER_WAIT')
run_hook(100, 'Notification', notification_type='permission_prompt', message='again', session_id='s100')
note('second permission')
run_hook(100, 'PostToolUse', tool_name='Bash', tool_input={}, tool_response={}, session_id='s100')
note('post')
run_hook(100, 'Notification', notification_type='idle_prompt', message='Claude is waiting for your input', session_id='s100')
note('idle notification')
advance(5)
run_hook(100, 'Notification', message='PERMISSION needed', session_id='s100')
note('message only')
run_hook(100, 'UserPromptSubmit', prompt='yes', session_id='s100')
note('prompt clears')
advance(5)
run_hook(100, 'PreToolUse', tool_name='AskUserQuestion', tool_input={'questions': []}, session_id='s100')
note('ask')
advance(orch.USER_WAIT + 1)
note('ask past USER_WAIT')
cli(100, 'acquire', '--kind', 'PIE', '--purpose', 'A', '--wait', '0')
note('acquire')
db = orch.connect()
orch.tick(db, None, True)
steps.append('grant: ' + ' '.join('%s/%s' % (g['state'], g['release_reason']) for g in db.execute('SELECT * FROM grants').fetchall()))
steps.append('feed: waitingOnUser=%s' % [a['waitingOnUser'] for a in json.load(open(orch.STATUS_PATH, encoding='utf-8'))['agents'] if a['owner'] == owner(100)])
G['user_wait'] = steps

# ------------------------------------------------------------ hung tools
hung = []
for shell in (False, True):
	reset()
	if shell:
		proc(101, 100, 'bash.exe')
	cli(100, 'acquire', '--kind', 'PIE', '--purpose', 'A: pie', '--wait', '0')
	run_hook(100, 'PreToolUse', tool_name='Bash', tool_input={'command': 'grep -rn foo Source'}, session_id='s100')
	advance(orch.HUNG_TOOL - 1)
	before = state_of(100)
	advance(1)
	at = state_of(100)
	db = orch.connect()
	orch.tick(db, None, True)
	grants = ' '.join('%s/%s' % (g['state'], g['release_reason']) for g in db.execute('SELECT * FROM grants').fetchall())
	hung.append((shell, 'before=%s at=%s grant=%s' % (before, at, grants)))
G['hung'] = hung

# ------------------------------------------------------------ resurrect launch
reset()
cli(100, 'task', 'start', 'Long job', '--next', 'rebuild the menu widget')
db = orch.connect()
with orch.Tx(db):
	db.execute("UPDATE tasks SET session_id='sess-R', handoff='half done', files='Source/A.cpp'")
PROCS.pop(100)
orch.tick(db, None, True)
LAUNCHES = []


class FakePopen(object):
	def __init__(self, args, cwd=None, stdout=None, stderr=None, stdin=None, creationflags=0, close_fds=None):
		LAUNCHES.append((args, creationflags, os.path.relpath(stdout.name, orch.STATE_DIR), stderr == subprocess.STDOUT and stdin == subprocess.DEVNULL))


real_popen = subprocess.Popen
subprocess.Popen = FakePopen
orch._find_claude_cli = lambda: 'C:\\fake\\claude.exe'
orch.resurrect(db, orch.SNAPSHOT())
subprocess.Popen = real_popen
args, flags, log, stdio = LAUNCHES[0]
tid = db.execute('SELECT id FROM tasks').fetchone()['id'][:8]
row = db.execute('SELECT state, resume_count, resumed_at FROM tasks').fetchone()
G['resurrect'] = {
	'args': [a.replace(tid, '{tid}') for a in args],
	'flags': flags,
	'log': log.replace(tid, '{tid}'),
	'stdio': stdio,
	'task': '%s %d %g' % (row['state'], row['resume_count'], row['resumed_at'] - START),
	'journal': open(orch.EVENTS_PATH, encoding='utf-8').read().splitlines()[-1].replace(tid, '{tid}').replace(os.path.join(orch.RESUME_DIR, ''), '{resume}\\'),
}

# ------------------------------------------------------------ ensure_daemon launch: breakaway first, then without
reset()
os.environ.pop('ORCH_NO_DAEMON')
ATTEMPTS = []


class FailingPopen(object):
	def __init__(self, args, cwd=None, stdin=None, stdout=None, stderr=None, creationflags=0, close_fds=None):
		ATTEMPTS.append((creationflags, args[-1], all(s == subprocess.DEVNULL for s in (stdin, stdout, stderr)) and close_fds))
		if len(ATTEMPTS) == 1:
			raise OSError('no breakaway')


subprocess.Popen = FailingPopen
orch.ensure_daemon(orch.connect(), orch.SNAPSHOT())
subprocess.Popen = real_popen
os.environ['ORCH_NO_DAEMON'] = '1'
G['ensure_daemon'] = ATTEMPTS

# ------------------------------------------------------------ run_hook: an unusable orch.db fails closed for lane commands only
reset()
os.makedirs(orch.DB_PATH)
payload_path = os.path.join(STATE, 'payload.json')
hook_error = []
for event, command in (('PreToolUse', BUILD), ('PreToolUse', 'grep -rn foo Source'), ('PreToolUse', BUILD + ' -singlefile="C:/x/A.cpp"'),
		('PostToolUse', BUILD)):
	with open(payload_path, 'w', encoding='utf-8') as f:
		json.dump({'tool_name': 'Bash', 'tool_input': {'command': command}, 'session_id': 's100'}, f)
	CURRENT[0] = 100
	buf = io.StringIO()
	with contextlib.redirect_stdout(buf):
		code = orch.run_hook(argparse.Namespace(event=event, payload_file=payload_path))
	hook_error.append((event, command, code, buf.getvalue()))
G['hook_error'] = hook_error
G['hook_error_journal'] = open(orch.EVENTS_PATH, encoding='utf-8').read().splitlines()

# ------------------------------------------------------------ run_hook reads stdin as UTF-8 with errors replaced
stdin_cases = []
real_stdin = sys.stdin
for raw in (b'\xff', b'\xc3', b'\xe2\x82', b'\xe2\x82A', b'\xf0\x9f\x98', b'\xed\xa0\x80', b'\xc0\xaf', b'\xf4\x90\x80\x80', b'\x80\x80', b'a\xffb\xfe',
		b'\xef\xbf\xbd', b'\xf0\x9f\x98\x80'):
	reset()
	body = b'{"tool_name": "Read", "tool_input": {}, "session_id": "s' + raw + b'"}'
	sys.stdin = argparse.Namespace(buffer=io.BytesIO(body))
	CURRENT[0] = 100
	with contextlib.redirect_stdout(io.StringIO()):
		orch.run_hook(argparse.Namespace(event='PostToolUse', payload_file=None))
	stdin_cases.append((raw.hex(), orch.connect().execute('SELECT session_id FROM owners').fetchone()['session_id']))
sys.stdin = real_stdin
G['stdin'] = stdin_cases

# ------------------------------------------------------------ journal lines
reset()
orch.journal('claude:100:1000', 'grant', 'abc\ndef')
orch.journal('', 'daemon', 'x')
orch.journal(None, 'a-very-long-kind', 'y')
with open(orch.EVENTS_PATH, 'rb') as f:
	G['journal_bytes'] = f.read().decode('utf-8')

# ------------------------------------------------------------ ago() in hours, through status
reset()
proc(101, 100, 'bash.exe')
cli(100, 'acquire', '--kind', 'PIE', '--purpose', 'A: long', '--wait', '0')
advance(8100)
db = orch.connect()
gid = db.execute('SELECT id FROM grants').fetchone()['id'][:8]
G['status_8100'] = cli(None, 'status')[1].replace(gid, '{id8}').replace(orch.EVENTS_PATH, '{journal}')


# ------------------------------------------------------------ C#
def cs(s):
	out = ['"']
	for ch in s:
		o = ord(ch)
		if ch == '\\':
			out.append('\\\\')
		elif ch == '"':
			out.append('\\"')
		elif ch == '\n':
			out.append('\\n')
		elif ch == '\r':
			out.append('\\r')
		elif ch == '\t':
			out.append('\\t')
		elif o < 0x20 or o >= 0x7f:
			out.append('\\U%08x' % o if o > 0xffff else '\\u%04x' % o)
		else:
			out.append(ch)
	out.append('"')
	return ''.join(out)


def cs_lines(s, indent):
	parts = s.splitlines(True) or ['']
	return ('\n' + ' ' * indent + '+ ').join(cs(p) for p in parts)


def cs_array(items):
	return '[' + ', '.join(cs(i) for i in items) + ']'


def cs_value(v):
	if v is None:
		return 'null'
	if isinstance(v, bool):
		return 'true' if v else 'false'
	if isinstance(v, int):
		return str(v)
	return cs(v)


lines = [
	'// Generated by Goldens/make_goldens.py from the live orch.py; do not edit by hand, regenerate.',
	'namespace AgentManager.Orchestrator.Tests;',
	'',
	'internal static class PythonGoldens',
	'{',
]


def const(name, value):
	lines.append('    public const string %s = %s;' % (name, cs_lines(value, 8)))
	lines.append('')


def table(name, typ, rows):
	lines.append('    public static readonly %s[] %s =' % (typ, name))
	lines.append('    [')
	for row in rows:
		lines.append('        (%s),' % ', '.join(row))
	lines.append('    ];')
	lines.append('')


table('ARGPARSE', '(string[] Argv, string Expected)', [(cs_array(a), cs(e)) for a, e in G['argparse']])
table('REPR', '(string Input, string Repr)', [(cs(a), cs(b)) for a, b in G['repr']])
table('FIXED1', '(string Input, string Text)', [(cs(a), cs(b)) for a, b in G['fixed1']])
table('DUMPS', '(string Input, int? Indent, bool EnsureAscii, string Expected)', [(cs(i), cs_value(n), cs_value(a), cs(e)) for i, n, a, e in G['dumps']])
table('LOADS', '(string Input, string Expected)', [(cs(a), cs(b)) for a, b in G['loads']])
table('LIST2CMDLINE', '(string[] Args, string CommandLine)', [(cs_array(a), cs(b)) for a, b in G['list2cmdline']])
table('NORMCASE', '(string Path, string NormCase, string Mutex)', [(cs(a), cs(b), cs(c)) for a, b, c in G['normcase']])
const('FEED_HELD', G['feed_held'])
const('FEED_RELEASED', G['feed_released'])
table('SESSION_END', '(string? Reason, string Summary)', [(cs_value(r), cs(s)) for r, s in G['session_end']])
const('SESSION_END_GRANT', G['session_end_grant'])
lines.append('    public static readonly string[] USER_WAIT = %s;' % cs_array(G['user_wait']))
lines.append('')
table('HUNG', '(bool Shell, string Summary)', [(cs_value(s), cs(t)) for s, t in G['hung']])
lines.append('    public static readonly string[] RESURRECT_ARGS = %s;' % cs_array(G['resurrect']['args']))
lines.append('')
lines.append('    public const long RESURRECT_FLAGS = %d;' % G['resurrect']['flags'])
lines.append('')
const('RESURRECT_LOG', G['resurrect']['log'])
const('RESURRECT_TASK', G['resurrect']['task'])
const('RESURRECT_JOURNAL', G['resurrect']['journal'])
table('ENSURE_DAEMON', '(long Flags, string Verb, bool DetachedStdio)', [(str(f), cs(v), cs_value(d)) for f, v, d in G['ensure_daemon']])
table('HOOK_ERROR', '(string Event, string Command, int Code, string Output)', [(cs(e), cs(c), str(n), cs(o)) for e, c, n, o in G['hook_error']])
lines.append('    public static readonly string[] HOOK_ERROR_JOURNAL = %s;' % cs_array(G['hook_error_journal']))
lines.append('')
table('STDIN', '(string Hex, string SessionId)', [(cs(a), cs(b)) for a, b in G['stdin']])
const('JOURNAL_BYTES', G['journal_bytes'])
const('STATUS_8100', G['status_8100'])
while lines[-1] == '':
	lines.pop()
lines.append('}')
with open(OUTPUT, 'w', encoding='utf-8', newline='\n') as f:
	f.write('\n'.join(lines) + '\n')
db = None
gc.collect()
shutil.rmtree(STATE, ignore_errors=True)
print('wrote %s from %s (Python %s)' % (OUTPUT, orch.__file__, sys.version.split()[0]))
