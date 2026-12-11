"""Shadow run of the C# orchestrator beside orch.py, so the port is checked against real calls before it takes over.

orch.py stays in charge and answers every call. While Saved/Orchestration/shadow/on names an orch.exe, each hook and CLI call
(not the daemon) also runs that exe with the same arguments and stdin, on a copy of orch.db taken before orch.py acts, with
ORCH_SHADOW, ORCH_NO_EDITOR and ORCH_NO_DAEMON so it kills, launches and asks the editor nothing. Whether the two
answers match goes to shadow/shadow.log; `python orch_shadow.py report` sums it up. Nothing here may change orch.py's answer:
every failure is swallowed and logged, and the C# run gets FINISH_TIMEOUT seconds after orch.py is done before it is killed.
"""
import datetime
import io
import json
import os
import re
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import time

FINISH_TIMEOUT = 3.0
LOG_MAX_BYTES = 20 * 1024 * 1024
STALE_RUN_SECONDS = 60 * 60
CREATE_NO_WINDOW = 0x08000000
GLOBAL_OPTIONS_WITH_VALUE = ('--owner', '--owner-pid', '--as')
SKIPPED_ACTIONS = ('daemon',)
KEPT_OUTPUT = 4000

MASKS = [
	(re.compile(r'[0-9a-f]{32}'), '<ID>'),
	(re.compile(r'\b[0-9a-f]{8}\b'), '<ID8>'),
	(re.compile(r'\d{4}-\d\d-\d\d[T ][0-9:.]+Z?'), '<TIME>'),
	(re.compile(r'\b\d+(?:\.\d+)?(?:ms|s|m|h|d)\b'), '<DUR>'),
	(re.compile(r'daemon pid \d+'), 'daemon pid <PID>'),
]


class _Tee(object):
	def __init__(self, inner):
		self.inner = inner
		self.parts = []

	def write(self, text):
		self.parts.append(text)
		return self.inner.write(text)

	def __getattr__(self, name):
		return getattr(self.inner, name)


def run(main, argv, state_dir, db_path, project):
	session = None
	try:
		session = _start(argv, state_dir, db_path, project)
	except Exception as exc:
		_log(state_dir, {'call': _label(argv), 'error': 'start: %r' % (exc,)})
	if session is None:
		return main(argv)
	out, err = _Tee(sys.stdout), _Tee(sys.stderr)
	sys.stdout, sys.stderr = out, err
	code = 0
	try:
		code = main(argv)
		return code
	except SystemExit as exc:
		code = exc.code
		raise
	except BaseException as exc:
		code = 'exception %r' % (exc,)
		raise
	finally:
		sys.stdout, sys.stderr = out.inner, err.inner
		try:
			_finish(session, code, ''.join(out.parts), ''.join(err.parts))
		except Exception as exc:
			_log(state_dir, {'call': session['label'], 'error': 'finish: %r' % (exc,)})
			shutil.rmtree(session['work'], ignore_errors=True)


def _start(argv, state_dir, db_path, project):
	shadow_dir = os.path.join(state_dir, 'shadow')
	switch = os.path.join(shadow_dir, 'on')
	if not os.path.isfile(switch):
		return None
	action = _action(argv)
	if action is None or action in SKIPPED_ACTIONS:
		return None
	with open(switch, encoding='utf-8-sig') as f:
		lines = [line.strip() for line in f.read().splitlines() if line.strip()]
	exe = lines[0] if lines else ''
	if not exe or not os.path.isfile(exe) or not os.path.isfile(db_path):
		return None
	data = b''
	if action == 'hook' and '--payload-file' not in argv:
		data = sys.stdin.buffer.read()
		sys.stdin = io.TextIOWrapper(io.BytesIO(data), encoding='utf-8')
	runs = os.path.join(shadow_dir, 'runs')
	os.makedirs(runs, exist_ok=True)
	_sweep(runs)
	work = tempfile.mkdtemp(prefix='run-', dir=runs)
	try:
		source = sqlite3.connect('file:%s?mode=ro' % db_path.replace('\\', '/'), uri=True, timeout=5)
		try:
			copy = sqlite3.connect(os.path.join(work, 'orch.db'))
			try:
				source.backup(copy)
			finally:
				copy.close()
		finally:
			source.close()
		_copy_editor_reports(state_dir, work)
		env = dict(os.environ)
		env.update(ORCH_STATE=work, ORCH_NO_DAEMON='1', ORCH_NO_EDITOR='1', ORCH_SHADOW='1')
		proc = subprocess.Popen([exe] + list(argv), stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
			env=env, cwd=project, creationflags=CREATE_NO_WINDOW)
	except Exception:
		shutil.rmtree(work, ignore_errors=True)
		raise
	return {'proc': proc, 'data': data, 'work': work, 'state_dir': state_dir, 'label': _label(argv), 'started': time.time()}


def _copy_editor_reports(state_dir, work):
	"""Both sides decide about a PIE from the plugin's report, so a shadow without it would disagree whenever one is up."""
	source = os.path.join(state_dir, 'editors')
	try:
		names = [name for name in os.listdir(source) if name[:-len('.json')].isdigit() and name.endswith('.json')]
		if names:
			os.makedirs(os.path.join(work, 'editors'))
		for name in names:
			shutil.copyfile(os.path.join(source, name), os.path.join(work, 'editors', name))
	except OSError:
		pass


def _finish(session, code, py_out, py_err):
	proc = session['proc']
	is_timed_out = False
	try:
		cs_out, cs_err = proc.communicate(input=session['data'], timeout=FINISH_TIMEOUT)
	except subprocess.TimeoutExpired:
		proc.kill()
		cs_out, cs_err = proc.communicate()
		is_timed_out = True
	if isinstance(code, str) and not code.startswith('exception '):
		py_err += code + '\n'
		code = 1
	py_code = 0 if code is None else code
	paths = [session['work'], session['state_dir']]
	python = {'code': py_code, 'out': _mask(py_out, paths), 'err': _mask(py_err, paths)}
	csharp = {'code': proc.returncode, 'out': _mask(cs_out.decode('utf-8', 'replace'), paths), 'err': _mask(cs_err.decode('utf-8', 'replace'), paths)}
	is_equal = not is_timed_out and python == csharp
	entry = {'call': session['label'], 'equal': is_equal}
	if not is_equal:
		entry.update(timed_out=is_timed_out, python=_clip(python), csharp=_clip(csharp))
	_log(session['state_dir'], entry)
	shutil.rmtree(session['work'], ignore_errors=True)


def _action(argv):
	i = 0
	while i < len(argv):
		arg = argv[i]
		if arg in GLOBAL_OPTIONS_WITH_VALUE:
			i += 2
			continue
		if any(arg.startswith(option + '=') for option in GLOBAL_OPTIONS_WITH_VALUE):
			i += 1
			continue
		return None if arg.startswith('-') else arg
	return None


def _label(argv):
	action = _action(argv)
	if action is None:
		return ' '.join(argv[:3])
	rest = argv[argv.index(action) + 1:]
	return action + (' ' + rest[0] if rest and not rest[0].startswith('-') and action in ('hook', 'task', 'hold', 'config') else '')


def _mask(text, paths):
	text = text.replace('\r\n', '\n')
	for path in paths:
		for form in {path, path.replace('\\', '/'), os.path.normcase(path)}:
			text = re.sub(re.escape(form), '<STATE>', text, flags=re.IGNORECASE)
	for pattern, replacement in MASKS:
		text = pattern.sub(replacement, text)
	return text


def _clip(side):
	return {key: (value[:KEPT_OUTPUT] if isinstance(value, str) else value) for key, value in side.items()}


def _sweep(runs):
	cutoff = time.time() - STALE_RUN_SECONDS
	try:
		for name in os.listdir(runs):
			path = os.path.join(runs, name)
			if os.path.getmtime(path) < cutoff:
				shutil.rmtree(path, ignore_errors=True)
	except OSError:
		pass


def _log(state_dir, entry):
	try:
		path = os.path.join(state_dir, 'shadow', 'shadow.log')
		if os.path.exists(path) and os.path.getsize(path) > LOG_MAX_BYTES:
			os.replace(path, path + '.1')
		entry = dict({'at': datetime.datetime.now(datetime.timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ'), 'pid': os.getpid()}, **entry)
		with open(path, 'a', encoding='utf-8') as f:
			f.write(json.dumps(entry) + '\n')
	except Exception:
		pass


def report(state_dir):
	path = os.path.join(state_dir, 'shadow', 'shadow.log')
	counts, mismatches, errors = {}, [], []
	if os.path.exists(path):
		with open(path, encoding='utf-8') as f:
			for line in f:
				try:
					entry = json.loads(line)
				except ValueError:
					continue
				if 'error' in entry:
					errors.append(entry)
					continue
				bucket = counts.setdefault(entry['call'], [0, 0])
				bucket[0 if entry['equal'] else 1] += 1
				if not entry['equal']:
					mismatches.append(entry)
	total_equal = sum(c[0] for c in counts.values())
	total_differ = sum(c[1] for c in counts.values())
	print('shadow log %s: %d calls, %d equal, %d differ, %d shadow errors' % (path, total_equal + total_differ, total_equal, total_differ, len(errors)))
	for call, (equal, differ) in sorted(counts.items(), key=lambda kv: -sum(kv[1])):
		print('  %-28s %6d equal %5d differ' % (call, equal, differ))
	for entry in mismatches[-10:]:
		print('\nDIFFER %s %s%s\n  python: %s\n  csharp: %s' % (entry['at'], entry['call'], ' (timed out)' if entry.get('timed_out') else '',
			json.dumps(entry['python'])[:600], json.dumps(entry['csharp'])[:600]))
	for entry in errors[-5:]:
		print('\nERROR %s %s: %s' % (entry['at'], entry['call'], entry['error']))
	return 1 if total_differ or errors else 0


if __name__ == '__main__':
	project = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
	state = os.environ.get('ORCH_STATE') or os.path.join(project, 'Saved', 'Orchestration')
	sys.exit(report(state) if sys.argv[1:2] == ['report'] else 2)
