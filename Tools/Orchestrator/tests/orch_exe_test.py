"""End-to-end tests of what the C# unit tests (AgentManager.Orchestrator.Tests) cannot reach: Tools/Orchestrator/tools/ue_python.py's
guard client against stub orch.cmd files, the installed orch.cmd + orch/bin/orch.exe as real processes (the real guard, the run
copy, a cp1252 console), and sync.py against a fake p4. It is the one automated test of the AOT binary itself; the unit tests run
the JIT build.

    python Tools/Orchestrator/tests/orch_exe_test.py                                  after AgentManager/publish-orch.cmd --install
    python Tools/Orchestrator/tests/orch_exe_test.py --bin AgentManager/Orch/publish  a new build, before --install

Every run is a sandbox project in a temporary folder with its own state (ORCH_STATE), no daemon and no editor.
"""
import contextlib
import hashlib
import importlib.util
import io
import json
import os
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
import uuid

PROJECT = os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', '..'))
SCRIPTS = os.path.join(PROJECT, 'Tools', 'Orchestrator')
BIN = os.path.abspath(sys.argv[sys.argv.index('--bin') + 1]) if '--bin' in sys.argv else os.path.join(SCRIPTS, 'orch', 'bin')
TEMP = tempfile.mkdtemp(prefix='orch_exe_test_')
FAILURES = []


def check(name, condition, detail=''):
	print('%s %s%s' % ('PASS' if condition else 'FAIL', name, ('  -- ' + detail) if detail and not condition else ''))
	if not condition:
		FAILURES.append(name)


FAKE_REMOTE_EXECUTION = '''import json, os
MODE_EXEC_FILE = 'ExecuteFile'
MODE_EXEC_STATEMENT = 'ExecuteStatement'
EDITOR = 'ORCH_EDITOR_TARGET=' + json.dumps({'pid': 1, 'command_line': 'UnrealEditor.exe MyGame.uproject'})
class RemoteExecution(object):
	remote_nodes = [{'project_root': os.environ['FAKE_PROJECT_ROOT'], 'node_id': 'n'}]
	def start(self):
		open(os.environ['FAKE_CONNECTED'], 'w').close()
	def stop(self):
		pass
	def open_command_connection(self, node):
		pass
	def close_command_connection(self):
		pass
	def run_command(self, command, exec_mode=MODE_EXEC_FILE, **kwargs):
		output = [{'type': 'Info', 'output': EDITOR}] if exec_mode == MODE_EXEC_STATEMENT else []
		return {'success': True, 'output': output, 'result': ''}
'''

GUARD_DENIED = '@echo DENIED: you hold no editor/build lane grant 1>&2\r\n@exit /b 2\r\n'
GUARD_ALLOWED = '@echo ALLOWED: yours\r\n@exit /b 0\r\n'
GUARD_NO_AGENT = '@echo ORCHESTRATOR: cannot tell which agent you are. 1>&2\r\n@exit /b 1\r\n'
GUARD_CRASH = '@echo Unhandled exception. 1>&2\r\n@exit /b 1\r\n'
GUARD_DENIED_ZERO = '@echo DENIED: but exit 0\r\n@exit /b 0\r\n'
GUARD_SILENT_FAILURE = '@exit /b 9009\r\n'
UE_PYTHON_FILE = 'ue_' + 'python.py'


def sandbox(orch_cmd=None, real_orch=False, guard_timeout=None):
	"""A project tree holding a copy of ue_python.py, a remote_execution stub that records a connection, and the given orch.cmd
	(a stub that first records it was called), or with real_orch the shipped orch.cmd and orch/bin."""
	root = tempfile.mkdtemp(dir=TEMP)
	tools = os.path.join(root, 'Tools', 'Orchestrator', 'tools')
	os.makedirs(tools)
	with open(os.path.join(SCRIPTS, 'tools', UE_PYTHON_FILE), encoding='utf-8') as f:
		body = f.read()
	if guard_timeout:
		replaced = body.replace('ORCH_GUARD_TIMEOUT_SECONDS = 5', 'ORCH_GUARD_TIMEOUT_SECONDS = %d' % guard_timeout)
		check('the sandbox can shorten the guard timeout', replaced != body)
		body = replaced
	with open(os.path.join(tools, UE_PYTHON_FILE), 'w', encoding='utf-8') as f:
		f.write(body)
	plugin = os.path.join(root, 'plugin')
	os.makedirs(plugin)
	with open(os.path.join(plugin, 'remote_execution.py'), 'w') as f:
		f.write(FAKE_REMOTE_EXECUTION)
	scripts = os.path.join(root, 'Tools', 'Orchestrator')
	os.makedirs(scripts, exist_ok=True)
	if orch_cmd is not None:
		with open(os.path.join(scripts, 'orch.cmd'), 'w', newline='') as f:
			f.write('@echo called> "%~dp0called.txt"\r\n' + orch_cmd)
	if real_orch:
		shutil.copy(os.path.join(SCRIPTS, 'orch.cmd'), scripts)
		bin_dir = os.path.join(scripts, 'orch', 'bin')
		os.makedirs(bin_dir)
		for name in ('orch.exe', 'e_sqlite3.dll'):
			shutil.copy(os.path.join(BIN, name), bin_dir)
		with open(os.path.join(bin_dir, 'orch.exe'), 'rb') as f:
			version = hashlib.sha256(f.read()).hexdigest()[:16]
		with open(os.path.join(bin_dir, 'orch.version'), 'w', newline='') as f:
			f.write(version + '\r\n')
	return root


def sandbox_env(root, **extra):
	env = dict(os.environ)
	for name in ('CLAUDE_PID', 'ORCH_OWNER', 'ORCH_UPROJECT', 'ORCH_SANDBOX', 'PYTHONIOENCODING', 'PYTHONUTF8'):
		env.pop(name, None)
	env.update(UE_PYTHON_PLUGIN_DIR=os.path.join(root, 'plugin'), FAKE_PROJECT_ROOT=root, FAKE_CONNECTED=os.path.join(root, 'connected'),
		ORCH_STATE=os.path.join(root, 'state'), ORCH_NO_DAEMON='1', ORCH_NO_EDITOR='1')
	env.update(extra)
	return env


def write_script(root, text='import unreal\n', name='step.py'):
	path = os.path.join(root, name)
	with open(path, 'w') as f:
		f.write(text)
	return path


def ue_python_command(root, script):
	return [sys.executable, '-B', os.path.join(root, 'Tools', 'Orchestrator', 'tools', UE_PYTHON_FILE), script]


def run_ue_python(root, script, **extra):
	"""-> (exit code, output, whether it connected to the "editor")."""
	done = subprocess.run(ue_python_command(root, script), env=sandbox_env(root, **extra), capture_output=True, text=True, timeout=60)
	return done.returncode, done.stdout + done.stderr, os.path.exists(os.path.join(root, 'connected'))


def test_ue_python_asks_before_it_connects():
	root = sandbox(GUARD_DENIED)
	code, out, connected = run_ue_python(root, write_script(root))
	check('DENIED: nothing runs', not connected, out)
	check('DENIED: a failure', code != 0, str(code))
	check('DENIED: the message is printed', out.startswith('DENIED: you hold no editor/build lane grant'), out)

	root = sandbox(GUARD_ALLOWED)
	code, out, connected = run_ue_python(root, write_script(root))
	check('ALLOWED: it runs', code == 0 and connected, out)

	root = sandbox(GUARD_DENIED)
	code, out, connected = run_ue_python(root, write_script(root, '"""ORCH: read-only"""\nimport unreal\n'))
	check('a read-only script runs under a refusal', code == 0 and connected, out)
	check('a read-only script does not even ask', not os.path.exists(os.path.join(root, 'Tools', 'Orchestrator', 'called.txt')))

	root = sandbox(GUARD_DENIED)
	code, out, connected = run_ue_python(root, write_script(root, '#' * 2100 + '\n"""ORCH: read-only"""\n'))
	check('a marker past the first 2000 bytes does not count, as in the orchestrator', not connected and code != 0, out)


def test_ue_python_fails_open_on_everything_but_denied():
	for name, stub in (('"cannot tell which agent"', GUARD_NO_AGENT), ('an orchestrator crash', GUARD_CRASH),
			('a failure with no message', GUARD_SILENT_FAILURE), ('DENIED text with exit 0', GUARD_DENIED_ZERO)):
		root = sandbox(stub)
		code, out, connected = run_ue_python(root, write_script(root))
		check('fails open on ' + name, code == 0 and connected, out)
	root = sandbox(None)
	code, out, connected = run_ue_python(root, write_script(root))
	check('fails open with no orch.cmd', code == 0 and connected, out)


def test_ue_python_timeout_is_short_even_when_the_orchestrator_hangs():
	root = sandbox('@"%s" -c "import threading; threading.Event().wait(15)"\r\n' % sys.executable, guard_timeout=1)
	started = time.time()
	code, out, connected = run_ue_python(root, write_script(root))
	elapsed = time.time() - started
	check('fails open on a hung orchestrator', code == 0 and connected, out)
	check('the hang costs the timeout, not the hung process: %.1f s' % elapsed, elapsed < 10, '%.1f s' % elapsed)


def fake_claude(folder):
	"""A copy of python.exe named claude.exe, sleeping: the orchestrator finds an agent by that name."""
	os.makedirs(folder)
	exe = os.path.join(folder, 'claude.exe')
	shutil.copy2(sys.executable, exe)
	for name in ('python%d%d.dll' % sys.version_info[:2], 'python3.dll', 'vcruntime140.dll', 'vcruntime140_1.dll'):
		source = os.path.join(os.path.dirname(sys.executable), name)
		if os.path.isfile(source):
			shutil.copy2(source, folder)
	env = dict(os.environ, PYTHONHOME=sys.base_prefix)
	return subprocess.Popen([exe, '-c', 'import threading; threading.Event().wait(120)'], env=env, stdin=subprocess.DEVNULL,
		stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def run_ue_python_detached(root, script, **extra):
	"""What a `( ... ) &` chain is once its tool shell has exited: a process whose parent is gone. The launcher starts the waiter and exits
	before ue_python.py gets as far as asking, so the orchestrator's walk up the process tree stops at the waiter."""
	result = os.path.join(root, 'result.json')
	if os.path.exists(result):
		os.remove(result)
	connected = os.path.join(root, 'connected')
	if os.path.exists(connected):
		os.remove(connected)
	waiter = ("import json, subprocess, sys\n"
		"done = subprocess.run(sys.argv[2:], capture_output=True, text=True)\n"
		"json.dump({'code': done.returncode, 'out': done.stdout + done.stderr}, open(sys.argv[1], 'w'))\n")
	launcher = ("import subprocess, sys\n"
		"subprocess.Popen([sys.executable, '-B', '-c', sys.argv[1]] + sys.argv[2:], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)\n")
	subprocess.run([sys.executable, '-B', '-c', launcher, waiter, result] + ue_python_command(root, script), env=sandbox_env(root, **extra), timeout=30)
	deadline = time.time() + 45
	while time.time() < deadline and not os.path.exists(result):
		threading.Event().wait(0.1)
	threading.Event().wait(0.1)
	with open(result) as f:
		outcome = json.load(f)
	return outcome['code'], outcome['out'], os.path.exists(connected)


def grant_lane_to(root, owner_id):
	t = time.time()
	db = sqlite3.connect(os.path.join(root, 'state', 'orch.db'))
	db.execute("""INSERT INTO grants(id, owner, kind, resources, state, phase, queued_at, acquired_at, updated_at)
		VALUES(?,?,'Build','{"lane": "X"}','active','preparing',?,?,?)""", (uuid.uuid4().hex, owner_id, t, t, t))
	db.commit()
	db.close()


def owners_in(root):
	db = sqlite3.connect(os.path.join(root, 'state', 'orch.db'))
	rows = [r[0] for r in db.execute('SELECT owner FROM owners')]
	db.close()
	return rows


def test_ue_python_against_the_real_guard():
	root = sandbox(real_orch=True)
	script = write_script(root)
	code, out, connected = run_ue_python_detached(root, script)
	check('real guard: a human in a plain terminal runs', code == 0 and connected, out)
	with open(os.path.join(root, 'Tools', 'Orchestrator', 'orch', 'bin', 'orch.version')) as f:
		version = f.read().strip()
	check('orch.cmd runs the shipped version from its own copy', os.path.isfile(os.path.join(root, 'Saved', 'Orchestration', 'run', version, 'orch.exe')))

	code, out, connected = run_ue_python_detached(root, script, ORCH_OWNER='orchtest:e2e')
	check('real guard: no grant, no run', code != 0 and not connected and out.startswith('DENIED'), out)
	grant_lane_to(root, 'orchtest:e2e')
	code, out, connected = run_ue_python_detached(root, script, ORCH_OWNER='orchtest:e2e')
	check('real guard: with the grant it runs', code == 0 and connected, out)

	claude = fake_claude(os.path.join(root, 'fake-claude'))
	try:
		code, out, connected = run_ue_python_detached(root, script, CLAUDE_PID=str(claude.pid))
		check('real guard: a chain cut off from its agent, no grant, nothing runs', code != 0 and not connected and out.startswith('DENIED'), out)
		mine = [o for o in owners_in(root) if o.startswith('claude:%d:' % claude.pid)]
		check('real guard: it is refused as that agent', len(mine) == 1, repr(owners_in(root)))
		grant_lane_to(root, mine[0])
		code, out, connected = run_ue_python_detached(root, script, CLAUDE_PID=str(claude.pid))
		check('real guard: while that agent holds the lane the chain runs', code == 0 and connected, out)
	finally:
		claude.kill()
		claude.wait()
	code, out, connected = run_ue_python_detached(root, script, CLAUDE_PID=str(claude.pid))
	check('real guard: a chain whose agent is gone fails open (known limit)', code == 0 and connected, out)


def test_project_without_claude_and_legacy_launcher():
	root = sandbox(real_orch=True)
	launcher = os.path.join(root, 'Tools', 'Orchestrator', 'orch.cmd')
	env = sandbox_env(root)
	env.pop('ORCH_STATE')
	work = os.path.join(root, 'Content')
	os.makedirs(work)

	def run(cmd, *args):
		return subprocess.run([cmd, '--as', 'lighting', *args], cwd=work, env=env, capture_output=True, text=True, timeout=60)

	acquired = run(launcher, 'acquire', '--kind', 'PIE', '--purpose', 'Check lighting', '--minutes', '15', '--wait', '0')
	check('a named client acquires without a project .claude directory', acquired.returncode == 0 and 'GRANTED' in acquired.stdout and not os.path.exists(os.path.join(root, '.claude')), acquired.stdout + acquired.stderr)
	state = os.path.join(root, 'Saved', 'Orchestration', 'orch.db')
	check('the CLI discovers the project from a subdirectory', os.path.isfile(state))
	if acquired.returncode != 0 or not os.path.isfile(state):
		return
	with contextlib.closing(sqlite3.connect(state)) as db:
		grant = db.execute("SELECT id FROM grants WHERE owner=? AND state='active'", ('agent:lighting',)).fetchone()
	check('the neutral launcher records the named owner', grant is not None)
	if grant is None:
		return
	legacy = os.path.join(root, '.claude', 'scripts', 'orch.cmd')
	os.makedirs(os.path.dirname(legacy))
	shutil.copyfile(os.path.join(PROJECT, '.claude', 'scripts', 'orch.cmd'), legacy)
	ended = run(legacy, 'finish', '--id', grant[0], '--evidence', 'PIE stopped')
	check('an older caller can finish the same grant', ended.returncode == 0 and 'FINISHED' in ended.stdout, ended.stdout + ended.stderr)
	bad = run(launcher, 'invalid-command')
	check('the compatibility launcher preserves failure exit codes', bad.returncode != 0 and run(legacy, 'invalid-command').returncode == bad.returncode)


def test_inbox_survives_what_the_code_page_lacks():
	root = sandbox(real_orch=True)
	brief = os.path.join(root, 'bom_brief.txt')
	with open(brief, 'wb') as f:
		f.write('﻿Round 5 → passes'.encode('utf-8'))
	orch_cmd = os.path.join(root, 'Tools', 'Orchestrator', 'orch.cmd')
	env = sandbox_env(root, PYTHONIOENCODING='cp1252')
	subprocess.run([orch_cmd, '--as', 'bom-writer', 'msg', '--to', 'bom-work', '--file', brief], env=env, capture_output=True, timeout=60)
	done = subprocess.run([orch_cmd, '--as', 'bom-reader', 'inbox', 'bom-work'], env=env, capture_output=True, timeout=60)
	text = done.stdout.decode('cp1252')
	check('a character the code page lacks does not crash the inbox', done.returncode == 0, done.stderr.decode('cp1252', 'replace'))
	check('and the message reaches the reader', 'Round 5 \\u2192 passes' in text, text)
	check('with the byte-order mark of its file gone', '\\ufeff' not in text, text)


def load_sync():
	spec = importlib.util.spec_from_file_location('orchtest_sync', os.path.join(SCRIPTS, 'tools', 'sync.py'))
	module = importlib.util.module_from_spec(spec)
	spec.loader.exec_module(module)
	module.PROGRESS_PATH = os.path.join(tempfile.mkdtemp(dir=TEMP), 'progress', 'sync.json')
	return module


SYNC_CHANGES = '... change 12\n... user someone\n... time 1700000000\n... desc Fix the menu\n\n... change 11\n... user other\n... time 1699999000\n... desc Add a level\n'


def fake_p4(answers, calls):
	def p4(*arguments, timeout=0):
		calls.append(arguments)
		for prefix, answer in answers:
			if arguments[:len(prefix)] == prefix:
				return answer
		return 0, '', ''
	return p4


def test_the_sync_check_reports_what_is_behind():
	sync = load_sync()
	calls = []
	sync.p4 = fake_p4([
		(('changes', '-s', 'submitted', '-m1'), (0, "Change 12 on 2000/01/01 by someone@ws 'Fix the menu'\n", '')),
		(('changes', '-m1'), (0, "Change 10 on 2000/01/01 by someone@ws 'Older'\n", '')),
		(('sync', '-n'), (0, '//stream/Source/Game/A.cpp#3 - updating C:\\p\\Source\\Game\\A.cpp\n'
			'//stream/Content/B.uasset#2 - updating C:\\p\\Content\\B.uasset\n//stream/Game.uproject#4 - updating C:\\p\\Game.uproject\n',
			'//stream/Source/Game/C.h - must resolve #5 before submitting\n')),
		(('-ztag', 'changes'), (0, SYNC_CHANGES, '')),
	], calls)
	out = io.StringIO()
	with contextlib.redirect_stdout(out):
		code = sync.check()
	answer = json.loads(out.getvalue())
	check('the check answers in one JSON line', code == 0 and answer['error'] == '', out.getvalue())
	check('with have and head', answer['have'] == 10 and answer['head'] == 12, repr(answer))
	check('and the files, content and code coming', (answer['files'], answer['content'], answer['code']) == (4, 1, 3), repr(answer))
	check('and the changes, newest first, with who and when', answer['changes'] == 2 and answer['recent'][0] == {'change': 12, 'who': 'someone', 'time': 1700000000, 'desc': 'Fix the menu'}, repr(answer))
	check('the workspace is the project folder, as p4 maps it, with no depot path', all('//' not in ' '.join(c) for c in calls if c[0] != '-x'), repr(calls))
	os.makedirs(os.path.dirname(sync.PROGRESS_PATH))
	with open(sync.PROGRESS_PATH, 'w') as f:
		json.dump({'state': 'failed', 'summary': 'A.cpp did not sync'}, f)
	sync.p4 = fake_p4([(('changes', '-s', 'submitted', '-m1'), (0, "Change 12 on 2000/01/01 by someone@ws 'x'\n", '')),
		(('changes', '-m1'), (0, "Change 12 on 2000/01/01 by someone@ws 'x'\n", ''))], calls)
	with contextlib.redirect_stdout(io.StringIO()):
		sync.check()
	with open(sync.PROGRESS_PATH) as f:
		progress = json.load(f)
	check('a failed sync finished another way is cleared by the check', progress['state'] == 'succeeded' and 'another way' in progress['summary'], repr(progress))
	sync.p4 = fake_p4([(('changes',), (1, '', 'Perforce password (P4PASSWD) invalid or unset.'))], calls)
	out = io.StringIO()
	with contextlib.redirect_stdout(out):
		code = sync.check()
	check('a p4 failure is the error field and exit 4', code == 4 and 'P4PASSWD' in json.loads(out.getvalue())['error'], out.getvalue())


def test_a_sync_writes_its_progress():
	sync = load_sync()
	sync.lane_ok = lambda owner, users_hold: (True, '')
	preview = (0, '//stream/Source/Game/A.cpp#3 - updating C:\\p\\Source\\Game\\A.cpp\n//stream/Content/B.uasset#2 - updating C:\\p\\Content\\B.uasset\n', '')
	state = {'synced': False}

	def p4(*arguments, timeout=0):
		if arguments[:4] == ('changes', '-s', 'submitted', '-m1'):
			return 0, "Change 12 on 2000/01/01 by someone@ws 'x'\n", ''
		if arguments[:2] == ('sync', '-n'):
			return (0, '', 'File(s) up-to-date.') if state['synced'] else preview
		if arguments[0] == '-x' and arguments[2] == 'sync':
			state['synced'] = True
		return 0, '', ''
	sync.p4 = p4
	with contextlib.redirect_stdout(io.StringIO()):
		code = sync.sync(True, 'Tester', '', False)
	with open(sync.PROGRESS_PATH) as f:
		progress = json.load(f)
	check('a code-only sync succeeds and leaves content for later', code == 0 and progress['state'] == 'succeeded' and progress['contentLeft'] == 1, repr(progress))
	check('the progress file has what Agent Manager reads', all(key in progress for key in ('startedAt', 'endedAt', 'updatedAt', 'state', 'summary', 'pid',
		'by', 'done', 'total', 'current', 'codeOnly', 'resolves')) and progress['by'] == 'Tester' and progress['done'] == progress['total'] == 1, repr(progress))
	sync.lane_ok = lambda owner, users_hold: (False, 'DENIED: no grant')
	with contextlib.redirect_stdout(io.StringIO()):
		code = sync.sync(False, '', '', False)
	check('with no lane it syncs nothing', code == sync.EXIT_NO_LANE, str(code))


def main():
	if not os.path.isfile(os.path.join(BIN, 'orch.exe')):
		print('no orch.exe in %s: run AgentManager/publish-orch.cmd --install first, or pass --bin AgentManager/Orch/publish' % BIN)
		return 1
	try:
		test_ue_python_asks_before_it_connects()
		test_ue_python_fails_open_on_everything_but_denied()
		test_ue_python_timeout_is_short_even_when_the_orchestrator_hangs()
		test_ue_python_against_the_real_guard()
		test_project_without_claude_and_legacy_launcher()
		test_inbox_survives_what_the_code_page_lacks()
		test_the_sync_check_reports_what_is_behind()
		test_a_sync_writes_its_progress()
	finally:
		shutil.rmtree(TEMP, ignore_errors=True)
	print('\n%d failure(s)' % len(FAILURES) + (': ' + ', '.join(FAILURES) if FAILURES else ''))
	return 1 if FAILURES else 0


if __name__ == '__main__':
	sys.exit(main())
