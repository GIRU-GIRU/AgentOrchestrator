"""Scenario parity: run scripted multi-agent scenarios through orch.py and orch.exe as real processes and diff them.

    python scenario_parity.py [--exe PATH] [--python-only] [--scenario NAME ...] [--list] [--keep-state]

Each scenario runs against two fresh copies of one seeded temp state dir (ORCH_STATE), one per implementation, with
ORCH_NO_DAEMON=1. Steps alternate: Python, then C#, then the next step, so both see the same machine at nearly the
same moment. Per step the exit code, stdout and stderr are compared after masking; after each scenario every orch.db
table (rows, after masking ids, uuids, times and pids), orch-status.json, orch-mirror.json and the journal.

Outputs: out/scenario-report.json (everything), out/scenario-diffs.txt (each difference, readable),
out/scenario-python.json (the masked Python transcript and final state, a golden reference for the port's own tests).
Exit code: 0 all equal, 1 differences, 3 the C# side did not run, 4 a Python expectation failed (the machine's state,
e.g. a build running, made a scenario invalid; see the report).
"""
import argparse
import base64
import datetime
import json
import os
import re
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import time

sys.dont_write_bytecode = True
import common  # noqa: E402
import scenarios as S  # noqa: E402

HOST = os.path.join(common.HERE, 'host.py')
SHIM = os.path.join(common.HERE, 'py_orch_shim.py')
STEP_TIMEOUT = 60
MAX_DIFFS = 40
PY_RUNTIME_FILES = ('python313.dll', 'python3.dll', 'vcruntime140.dll', 'vcruntime140_1.dll')
SELF_TEST = '<orch.py on both sides>'

RX_ISO = re.compile(r'\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?Z?')
RX_EPOCH = re.compile(r'(?<![\d.])1[6-9]\d{8}\.\d+(?![\d.])')
RX_AGO = re.compile(r'-?\d+s ago|-?\d+m ago|-?\d+\.\dh ago')
RX_HELD_FOR = re.compile(r'held for -?\d+(?:\.\d+)?[smh]\b')
RX_RUNNING = re.compile(r'running \d+s\b')
RX_HEX32 = re.compile(r'\b[0-9a-f]{32}\b')
RX_HEX8 = re.compile(r'\b[0-9a-f]{8}\b')
RX_PLACEHOLDER = re.compile(r'\{\{([A-Za-z_][\w]*)(?::([\w.\-]+))?\}\}')
RX_JOURNAL = re.compile(r'^(\S+) (\S+)\s+(\S+)\s*(.*)$')

TIME_COLUMNS = {'last_active', 'stopped_at', 'open_since', 'user_wait_since', 'dead_at', 'created', 'last_shell_seen', 'queued_at',
	'acquired_at', 'started_at', 'updated_at', 'released_at', 'claimable_since', 'cleanup_at', 'first_seen', 'gone_at', 'orphaned_at',
	'resumed_at', 'at', 'updated'}
JSON_COLUMNS = {('grants', 'resources'), ('grants', 'evidence')}
TIME_KEYS = {'generatedAt', 'heldSince', 'since', 'releasedAt', 'released_at', 'last_since', 'queuedAt', 'acquiredAt', 'startedAt', 'updatedAt',
	'lastActive', 'openSince', 'probedAt', 'updated', 'at'}
META_TIMES = {'reconciled_at'}
META_PIDS = {'daemon_pid', 'daemon_ticks'}
TABLE_ORDER = {'meta': 'key'}
# orch.py's `hold on` notifies `for o in set(affected)`: the row order follows the per-process string hash seed, so it
# differs between two runs of orch.py itself. These rows are compared as a set (their id column masked); the order in
# which one recipient reads its messages is still compared, through the step that prints them.
UNORDERED_ROWS = {'inbox': ('id',)}


def now_iso(offset=0):
	return datetime.datetime.fromtimestamp(time.time() + offset, datetime.timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ')


# ---------------------------------------------------------------- processes

class Host(object):
	"""A process that runs commands as its children (host.py serve)."""

	def __init__(self, name, argv, env, orphan=False):
		self.name = name
		self.proc = subprocess.Popen(argv, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env, cwd=common.HERE)
		if orphan:
			# The launcher exits after starting the server; only once it is gone is the server's parent missing.
			self.proc.wait(30)
		line = self.proc.stdout.readline()
		if not line:
			raise RuntimeError('host %s did not start' % name)
		self.pid = json.loads(line)['pid']

	def run(self, argv, env, stdin=b'', timeout=STEP_TIMEOUT):
		req = {'argv': argv, 'env': env, 'cwd': common.PROJECT, 'stdin': base64.b64encode(stdin).decode('ascii'), 'timeout': timeout}
		self.proc.stdin.write((json.dumps(req) + '\n').encode('utf-8'))
		self.proc.stdin.flush()
		line = self.proc.stdout.readline()
		if not line:
			raise RuntimeError('host %s died' % self.name)
		resp = json.loads(line)
		resp['stdout'] = base64.b64decode(resp['stdout']).decode('utf-8', 'replace')
		resp['stderr'] = base64.b64decode(resp['stderr']).decode('utf-8', 'replace')
		return resp

	def close(self):
		try:
			self.proc.stdin.write(b'{"op": "exit"}\n')
			self.proc.stdin.flush()
		except OSError:
			pass
		kill_pid(self.pid)
		try:
			self.proc.kill()
		except OSError:
			pass


def kill_pid(pid):
	try:
		subprocess.run(['taskkill', '/PID', str(pid), '/T', '/F'], capture_output=True, timeout=20)
	except (OSError, subprocess.TimeoutExpired):
		pass


def fake_claude(bin_dir):
	"""A copy of python.exe named claude.exe: orch.py and orch.exe find an agent by that process name."""
	os.makedirs(bin_dir, exist_ok=True)
	exe = os.path.join(bin_dir, 'claude.exe')
	if not os.path.isfile(exe):
		base = os.path.dirname(sys.executable)
		shutil.copy2(sys.executable, exe)
		for name in PY_RUNTIME_FILES:
			if os.path.isfile(os.path.join(base, name)):
				shutil.copy2(os.path.join(base, name), os.path.join(bin_dir, name))
	return exe


def clean_env():
	env = dict(os.environ)
	for k in common.DROPPED_ENV + ('PYTHONHOME', 'PYTHONPATH'):
		env.pop(k, None)
	return env


# ---------------------------------------------------------------- worlds

class World(object):
	"""One implementation running one scenario in its own state dir."""

	def __init__(self, name, argv_prefix, run_dir, seed_dir):
		self.name = name
		self.argv_prefix = argv_prefix
		self.dir = os.path.join(run_dir, name)
		self.state = os.path.join(self.dir, 'state')
		common.assert_not_live(self.state)
		shutil.copytree(seed_dir, self.state)
		self.guard_log = os.path.join(self.dir, 'guard.log')
		self.files = os.path.join(self.dir, 'files')
		os.makedirs(self.files, exist_ok=True)
		self.vars = {}
		self.ids = []
		self.id8 = {}
		self.enabled = True
		self.notes = []
		self.env = clean_env()
		self.env.update({'ORCH_STATE': self.state, 'ORCH_NO_DAEMON': '1', 'ORCH_NO_EDITOR': '1', 'ORCH_UPROJECT': common.UPROJECT,
			'PYTHONIOENCODING': 'utf-8:surrogateescape', 'ORCH_PARITY_GUARD_LOG': self.guard_log, 'ORCH_PARITY_ORCH_DIR': common.ORCH_DIR})
		self.state_variants = sorted({self.state, self.state.replace('\\', '/'), os.path.normcase(self.state),
			os.path.normcase(self.state).replace('\\', '/')}, key=len, reverse=True)

	def guard_lines(self):
		try:
			with open(self.guard_log, encoding='utf-8') as f:
				return f.read().splitlines()
		except OSError:
			return []

	def db_path(self):
		return os.path.join(self.state, 'orch.db')

	def refresh_ids(self):
		"""Ids are masked by order of creation, so both implementations' Nth grant reads <G#N>."""
		path = self.db_path()
		if not os.path.isfile(path):
			return
		try:
			con = sqlite3.connect(path, timeout=10)
			try:
				grants = [r[0] for r in con.execute('SELECT id FROM grants ORDER BY seq')]
				tasks = [r[0] for r in con.execute('SELECT id FROM tasks ORDER BY rowid')]
			finally:
				con.close()
		except sqlite3.Error:
			return
		ids, id8 = [], {}
		for prefix, rows in (('G', grants), ('T', tasks)):
			for n, gid in enumerate(rows, 1):
				if gid and len(gid) == 32:
					label = '<%s#%d>' % (prefix, n)
					ids.append((gid, label))
					id8[gid[:8]] = label
		self.ids, self.id8 = ids, id8


class Masker(object):
	def __init__(self, owners, pids):
		self.owners = sorted(owners.items(), key=lambda kv: -len(kv[0]))
		self.pids = pids

	def text(self, s, world):
		if not s:
			return s
		for v in world.state_variants:
			s = s.replace(v, '<STATE>')
		for key, label in self.owners:
			s = s.replace(key, label)
		for full, label in world.ids:
			s = s.replace(full, label)
		s = RX_HEX8.sub(lambda m: world.id8.get(m.group(0), m.group(0)), s)
		s = RX_HEX32.sub('<HEX32>', s)
		s = RX_ISO.sub('<TIME>', s)
		s = RX_EPOCH.sub('<T>', s)
		s = RX_AGO.sub('<AGO>', s)
		s = RX_HELD_FOR.sub('held for <DUR>', s)
		return RX_RUNNING.sub('running <DUR>', s)

	def json(self, obj, world, key=None):
		if isinstance(obj, dict):
			return {k: self.json(v, world, k) for k, v in obj.items()}
		if isinstance(obj, list):
			return [self.json(v, world, key) for v in obj]
		if isinstance(obj, str):
			return self.text(obj, world)
		if isinstance(obj, bool) or obj is None:
			return obj
		if key in TIME_KEYS:
			return '<T>' if obj else 0
		if key == 'writerPid':
			return '<PID>' if obj else 0
		if key == 'pid':
			return self.pids.get(obj, obj)
		return obj


# ---------------------------------------------------------------- state capture

def read_db(world, masker):
	path = world.db_path()
	if not os.path.isfile(path):
		return None, ['orch.db does not exist']
	out, raw_json = {}, {}
	try:
		con = sqlite3.connect(path, timeout=10)
		con.row_factory = sqlite3.Row
		try:
			tables = [r[0] for r in con.execute("SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name")]
			for t in tables:
				cols = [tuple(r)[1:] for r in con.execute('PRAGMA table_info(%s)' % t)]
				try:
					rows = con.execute('SELECT * FROM %s ORDER BY %s' % (t, TABLE_ORDER.get(t, 'rowid'))).fetchall()
				except sqlite3.Error:
					rows = con.execute('SELECT * FROM %s' % t).fetchall()
				norm_rows = []
				for r in rows:
					row = {}
					for col in r.keys():
						value, raw = mask_cell(t, col, r[col], dict(r), world, masker)
						row[col] = value
						if raw is not None:
							raw_json['%s.%s[%d]' % (t, col, len(norm_rows))] = raw
					norm_rows.append(row)
				if t in UNORDERED_ROWS:
					for row in norm_rows:
						for col in UNORDERED_ROWS[t]:
							if col in row:
								row[col] = '<%s>' % col
					norm_rows.sort(key=lambda row: json.dumps(row, sort_keys=True, default=str))
				out[t] = {'columns': cols, 'rows': norm_rows}
		finally:
			con.close()
	except sqlite3.Error as exc:
		return None, ['orch.db unreadable: %s' % exc]
	return {'tables': out, 'raw_json': raw_json}, []


def mask_cell(table, col, value, row, world, masker):
	"""-> (masked value, masked raw text of a JSON cell or None)."""
	if table == 'meta' and col == 'value':
		key = row.get('key') or ''
		if key in META_TIMES:
			return ('<T>' if value else value), None
		if key in META_PIDS:
			return ('<PID>' if value and value != '0' else value), None
		return mask_json_text(value, world, masker)
	if (table, col) in JSON_COLUMNS:
		return mask_json_text(value, world, masker)
	if isinstance(value, (int, float)) and not isinstance(value, bool):
		if col in TIME_COLUMNS:
			return ('<T>' if value else 0), None
		if table == 'owners' and col in ('pid', 'ticks'):
			return masker.pids.get(value, value), None
		if table == 'grants' and col == 'cleanup_by':
			return ('<PID>' if value else 0), None
		return value, None
	if isinstance(value, str):
		return masker.text(value, world), None
	return value, None


def mask_json_text(value, world, masker):
	if not isinstance(value, str):
		return value, None
	try:
		parsed = json.loads(value)
	except ValueError:
		return masker.text(value, world), None
	if not isinstance(parsed, (dict, list)):
		return masker.text(value, world), None
	masked = masker.json(parsed, world)
	return json.dumps(masked, sort_keys=True, ensure_ascii=False), masker.text(value, world)


def read_json_file(world, masker, name):
	path = os.path.join(world.state, name)
	if not os.path.isfile(path):
		return None
	try:
		with open(path, encoding='utf-8-sig') as f:
			return masker.json(json.load(f), world)
	except (OSError, ValueError) as exc:
		return {'<unparsable>': str(exc)}


def read_journal(world, masker):
	path = os.path.join(world.state, 'orch-events.log')
	if not os.path.isfile(path):
		return None
	out = []
	with open(path, encoding='utf-8', errors='replace') as f:
		for line in f:
			line = line.rstrip('\r\n')
			raw = masker.text(line, world)
			m = RX_JOURNAL.match(line)
			if not m:
				out.append({'kind': '<unparsable>', 'owner': '', 'text': raw, 'raw': raw})
				continue
			out.append({'kind': m.group(2), 'owner': masker.text(m.group(3), world), 'text': masker.text(m.group(4), world), 'raw': raw})
	return out


def capture_state(world, masker):
	db, notes = read_db(world, masker)
	return {'db': db, 'db_notes': notes, 'status': read_json_file(world, masker, 'orch-status.json'),
		'mirror': read_json_file(world, masker, 'orch-mirror.json'), 'journal': read_journal(world, masker)}


# ---------------------------------------------------------------- comparison

def deep_diff(a, b, path, out):
	if len(out) >= MAX_DIFFS:
		return
	if isinstance(a, dict) and isinstance(b, dict):
		for k in list(a) + [k for k in b if k not in a]:
			if k not in b:
				out.append((path + '.' + str(k), a[k], '<missing>'))
			elif k not in a:
				out.append((path + '.' + str(k), '<missing>', b[k]))
			else:
				deep_diff(a[k], b[k], path + '.' + str(k), out)
	elif isinstance(a, list) and isinstance(b, list):
		if len(a) != len(b):
			out.append((path + '.length', len(a), len(b)))
		for i, (x, y) in enumerate(zip(a, b)):
			deep_diff(x, y, '%s[%d]' % (path, i), out)
	elif a != b:
		out.append((path, a, b))


def compare_db(py, cs):
	if py is None or cs is None:
		return [('orch.db', 'present' if py else 'missing', 'present' if cs else 'missing')] if (py is None) != (cs is None) else [], []
	diffs, fmt = [], []
	pt, ct = py['tables'], cs['tables']
	for t in sorted(set(pt) | set(ct)):
		if t not in ct or t not in pt:
			diffs.append(('table ' + t, 'present' if t in pt else 'missing', 'present' if t in ct else 'missing'))
			continue
		if pt[t]['columns'] != ct[t]['columns']:
			diffs.append(('%s.columns' % t, [c[0] for c in pt[t]['columns']], [c[0] for c in ct[t]['columns']]))
			for pc, cc in zip(pt[t]['columns'], ct[t]['columns']):
				if pc != cc:
					diffs.append(('%s.column %s' % (t, pc[0]), list(pc), list(cc)))
		sub = []
		deep_diff(pt[t]['rows'], ct[t]['rows'], t, sub)
		diffs += sub
	for k, raw in py['raw_json'].items():
		other = cs['raw_json'].get(k)
		if other is not None and other != raw:
			fmt.append((k, raw, other))
	return diffs[:MAX_DIFFS * 3], fmt[:MAX_DIFFS]


def compare_journal(py, cs):
	if py is None or cs is None:
		return [('journal', 'present' if py is not None else 'missing', 'present' if cs is not None else 'missing')] if (py is None) != (cs is None) else [], []
	kinds = [('journal.length', len(py), len(cs))] if len(py) != len(cs) else []
	texts = []
	for i, (a, b) in enumerate(zip(py, cs)):
		if (a['kind'], a['owner']) != (b['kind'], b['owner']):
			kinds.append(('journal[%d]' % i, '%s %s' % (a['kind'], a['owner']), '%s %s' % (b['kind'], b['owner'])))
		elif a['text'] != b['text']:
			texts.append(('journal[%d] %s' % (i, a['kind']), a['text'], b['text']))
		elif a['raw'] != b['raw']:
			texts.append(('journal[%d] %s (column padding)' % (i, a['kind']), a['raw'], b['raw']))
	return kinds[:MAX_DIFFS], texts[:MAX_DIFFS]


def verdict(py, cs, mode):
	if py['code'] != cs['code']:
		return 'differs'
	if mode == 'code':
		return 'equal'
	if (py['stdout'], py['stderr']) == (cs['stdout'], cs['stderr']):
		return 'equal'
	squash = lambda s: '\n'.join(l.rstrip() for l in s.replace('\r\n', '\n').strip().split('\n'))
	if (squash(py['stdout']), squash(py['stderr'])) == (squash(cs['stdout']), squash(cs['stderr'])):
		return 'whitespace'
	return 'differs'


# ---------------------------------------------------------------- running

def expand(value, world):
	def sub(m):
		name, mod = m.group(1), m.group(2)
		if name == 'file':
			return os.path.join(world.files, mod)
		if name == 'project':
			return common.PROJECT
		v = world.vars.get(name)
		if v is None:
			return 'MISSING-' + name
		return v[:int(mod)] if mod and mod.isdigit() else v
	if isinstance(value, str):
		return RX_PLACEHOLDER.sub(sub, value)
	if isinstance(value, list):
		return [expand(v, world) for v in value]
	if isinstance(value, dict):
		return {k: expand(v, world) for k, v in value.items()}
	return value


class Cast(object):
	"""The processes standing in for the user and the agents, shared by both implementations within a scenario, so owner
	ids and pids are the same on both sides."""

	def __init__(self, run_dir, orch):
		self.run_dir = run_dir
		self.orch = orch
		self.claude = fake_claude(os.path.join(run_dir, 'agent-bin'))
		env = clean_env()
		self.user = Host('user', [sys.executable, '-B', HOST, 'orphan'], env, orphan=True)
		self.claude_env = dict(env, PYTHONHOME=sys.base_prefix)
		self.agents = {name: self.start_agent(name) for name in ('H', 'H2')}
		self.sleepers = {}

	def start_agent(self, name):
		return Host(name, [self.claude, '-B', HOST, 'serve'], self.claude_env)

	def start_sleepers(self):
		for p in self.sleepers.values():
			kill_pid(p.pid)
		self.sleepers = {name: subprocess.Popen([sys.executable, '-B', '-c', 'import time; time.sleep(3600)'],
			stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) for name in ('A', 'B')}

	def masker(self):
		owners, pids = {}, {}
		for name, host in self.agents.items():
			ticks = self.orch._win_start(host.pid)
			owners['claude:%d:%d' % (host.pid, ticks)] = 'claude:<%s>' % name
			pids[host.pid] = '<pid:%s>' % name
			pids[ticks] = '<ticks:%s>' % name
		for name, p in self.sleepers.items():
			pids[p.pid] = '<pid:%s>' % name
			pids[self.orch._win_start(p.pid)] = '<ticks:%s>' % name
		return Masker(owners, pids)

	def host_and_prefix(self, actor):
		if actor in self.agents:
			return self.agents[actor], []
		if actor in self.sleepers:
			return self.user, ['--owner', 'orchtest:' + actor, '--owner-pid', str(self.sleepers[actor].pid)]
		return self.user, []

	def kill(self, actor):
		if actor in self.sleepers:
			p = self.sleepers[actor]
			p.kill()
			p.wait(10)
		elif actor in self.agents:
			self.agents[actor].close()
			self.agents[actor] = self.start_agent(actor)

	def close(self):
		for p in self.sleepers.values():
			try:
				p.kill()
			except OSError:
				pass
		for h in [self.user] + list(self.agents.values()):
			h.close()


def make_seed(orch, seed_dir, kind):
	"""default: an orch.db as orch.py creates it, with a PIE probe stamped far in the future (so neither implementation
	probes the real editor) and resurrection off (so a stray daemon could never launch a headless Claude); empty: nothing."""
	os.makedirs(seed_dir, exist_ok=True)
	if kind == 'empty':
		return
	saved = (orch.STATE_DIR, orch.DB_PATH, orch.MIRROR_PATH, orch.EVENTS_PATH, orch.HOOK_FIELDS_PATH, orch.STATUS_PATH)
	orch.STATE_DIR = seed_dir
	orch.DB_PATH = os.path.join(seed_dir, 'orch.db')
	orch.MIRROR_PATH = os.path.join(seed_dir, 'orch-mirror.json')
	orch.EVENTS_PATH = os.path.join(seed_dir, 'orch-events.log')
	orch.HOOK_FIELDS_PATH = os.path.join(seed_dir, 'orch-hook-fields.log')
	orch.STATUS_PATH = os.path.join(seed_dir, 'orch-status.json')
	try:
		db = orch.connect()
		with orch.Tx(db):
			orch.meta_set(db, 'pie_probe', json.dumps({'at': 4102444800.0, 'running': False, 'editor_pid': 0, 'reachable': True}))
			orch.meta_set(db, 'resurrect', 'off')
		db.execute('PRAGMA wal_checkpoint(TRUNCATE)')
		db.close()
	finally:
		(orch.STATE_DIR, orch.DB_PATH, orch.MIRROR_PATH, orch.EVENTS_PATH, orch.HOOK_FIELDS_PATH, orch.STATUS_PATH) = saved
	for extra in ('orch.db-wal', 'orch.db-shm'):
		try:
			os.remove(os.path.join(seed_dir, extra))
		except OSError:
			pass


def describe_step(step):
	if isinstance(step, S.Cli):
		return '%s: orch %s' % (step.actor, ' '.join(step.argv) if step.argv else '(no arguments)')
	if isinstance(step, S.Hook):
		extra = step.payload.get('tool_name') or step.payload.get('reason') or ''
		cmd = (step.payload.get('tool_input') or {}).get('command') if isinstance(step.payload.get('tool_input'), dict) else ''
		return '%s: hook %s %s%s' % (step.actor, step.event, extra, (' ' + cmd[:60]) if cmd else '')
	if isinstance(step, S.Kill):
		return 'kill %s' % step.actor
	if isinstance(step, S.Sql):
		return 'sql %s' % step.statement
	return 'write file %s' % step.name


def run_step(step, world, cast, masker):
	host, prefix = cast.host_and_prefix(step.actor)
	if isinstance(step, S.Cli):
		argv = world.argv_prefix + prefix + expand(step.argv, world)
		stdin = b''
	else:
		payload = dict(expand(step.payload, world), hook_event_name=step.event, permission_mode='default')
		argv = world.argv_prefix + ['hook', step.event]
		stdin = json.dumps(payload).encode('utf-8')
	before = len(world.guard_lines())
	resp = host.run(argv, world.env, stdin, timeout=STEP_TIMEOUT)
	guard = world.guard_lines()[before:]
	for name, rx in step.capture.items():
		m = re.search(rx, resp['stdout'])
		if m:
			world.vars[name] = m.group(1)
	world.refresh_ids()
	out = {'code': resp['code'], 'stdout': masker.text(resp['stdout'], world), 'stderr': masker.text(resp['stderr'], world),
		'elapsed': resp.get('elapsed')}
	if resp.get('timeout'):
		out['timeout'] = True
	if resp.get('error'):
		out['error'] = resp['error']
	if guard:
		out['left_sandbox'] = guard
	return out


def check_expect(step, out):
	if not step.expect:
		return None
	code, needle = step.expect
	text = out['stdout'] + out['stderr']
	if out['code'] != code or (needle and needle not in text):
		return 'expected exit %s%s, got exit %s: %s' % (code, (' and %r' % needle) if needle else '', out['code'], text.strip()[:300])
	return None


def reap_daemon(world):
	"""ORCH_NO_DAEMON=1 means no daemon; one that started anyway is killed and reported."""
	path = world.db_path()
	if not os.path.isfile(path):
		return
	try:
		con = sqlite3.connect(path, timeout=10)
		try:
			row = con.execute("SELECT value FROM meta WHERE key='daemon_pid'").fetchone()
		finally:
			con.close()
	except sqlite3.Error:
		return
	if row and row[0] and row[0] != '0':
		world.notes.append('a daemon recorded itself (pid %s) despite ORCH_NO_DAEMON=1; killed it' % row[0])
		kill_pid(int(row[0]))


def ue_signature(orch):
	"""The machine's Unreal processes that make the lane occupied or get attributed to grants. Both sides see them, but a
	build that starts between a Python step and its C# twin makes the two disagree for a reason that is not the port's."""
	return sorted((p.pid, kind) for p, kind in orch.ue_processes(orch.take_snapshot()) if kind in ('ubt', 'game', 'commandlet', 'editor'))


def run_scenario(sc, cast, orch, run_dir, exe):
	machine_before = ue_signature(orch)
	sc_dir = os.path.join(run_dir, sc.name)
	seed = os.path.join(sc_dir, 'seed')
	make_seed(orch, seed, sc.seed)
	worlds = [World('python', [sys.executable, '-B', SHIM], sc_dir, seed)]
	if exe:
		worlds.append(World('csharp', [sys.executable, '-B', SHIM] if exe == SELF_TEST else [exe], sc_dir, seed))
	cast.start_sleepers()
	masker = cast.masker()
	steps = []
	first_db = None
	for i, step in enumerate(sc.steps, 1):
		rec = {'n': i, 'step': describe_step(step), 'about': step.about}
		if isinstance(step, S.Kill):
			cast.kill(step.actor)
			steps.append(rec)
			continue
		if isinstance(step, S.Sql):
			for w in worlds:
				con = sqlite3.connect(w.db_path(), timeout=10)
				try:
					with con:
						con.execute(step.statement)
				finally:
					con.close()
			steps.append(rec)
			continue
		if isinstance(step, S.WriteFile):
			for w in worlds:
				with open(os.path.join(w.files, step.name), 'w', encoding='utf-8', newline='\n') as f:
					f.write(step.text)
			steps.append(rec)
			continue
		for w in worlds:
			if not w.enabled:
				rec[w.name] = {'skipped': 'the Python side left the sandbox earlier in this scenario'}
				continue
			out = run_step(step, w, cast, masker)
			rec[w.name] = out
			if w.name == 'python' and out.get('left_sandbox'):
				# The C# twin of a step that reached the real editor or killed a process must not run unguarded.
				for other in worlds[1:]:
					other.enabled = False
					other.notes.append('step %d: the Python side reached %s; the C# side stopped here' % (i, out['left_sandbox']))
		problem = check_expect(step, rec['python'])
		if problem:
			rec['python_expectation'] = problem
		if 'csharp' in rec and 'code' in rec['csharp']:
			rec['verdict'] = verdict(rec['python'], rec['csharp'], step.compare)
			# A silent exit 0 matches a silent hook allow; the database says whether the step really did the same thing.
			db_diffs = compare_db(read_db(worlds[0], masker)[0], read_db(worlds[1], masker)[0])[0]
			rec['db_diffs'] = len(db_diffs)
			if db_diffs and first_db is None:
				first_db = {'step': i, 'desc': rec['step'], 'diffs': db_diffs[:12]}
		steps.append(rec)
	result = {'name': sc.name, 'about': sc.about, 'seed': sc.seed, 'steps': steps, 'db_first_diverged': first_db}
	states = {}
	for w in worlds:
		reap_daemon(w)
		states[w.name] = capture_state(w, masker)
		result.setdefault('notes', []).extend('%s: %s' % (w.name, n) for n in w.notes + states[w.name]['db_notes'])
	machine_after = ue_signature(orch)
	if machine_after != machine_before:
		result['notes'].append('the machine changed during this scenario (Unreal processes %s -> %s): a difference in a lane step '
			'may be that, not the port; run it again' % (machine_before, machine_after))
	busy = [p for p in machine_before if p[1] == 'ubt']
	if busy:
		result['notes'].append('a build (UnrealBuildTool %s) was running: both sides see the lane as occupied, so lane grants wait '
			'and the Python expectations of lane steps fail; the comparison still holds like for like' % [p[0] for p in busy])
	result['python_state'] = states['python']
	if 'csharp' in states:
		py, cs = states['python'], states['csharp']
		db_diffs, json_format = compare_db(py['db'], cs['db'])
		status, mirror = [], []
		deep_diff(py['status'], cs['status'], 'orch-status.json', status)
		deep_diff(py['mirror'], cs['mirror'], 'orch-mirror.json', mirror)
		j_kinds, j_texts = compare_journal(py['journal'], cs['journal'])
		result['state_diffs'] = {'db': db_diffs, 'db_json_format': json_format, 'status': status, 'mirror': mirror,
			'journal': j_kinds, 'journal_text': j_texts}
	return result


# ---------------------------------------------------------------- reporting

def clip(v, n=220):
	s = v if isinstance(v, str) else json.dumps(v, ensure_ascii=False)
	s = s.replace('\r', '').replace('\n', '\\n')
	return s if len(s) <= n else s[:n] + '...'


def summarize(results, exe, note, machine, path):
	lines = ['orch parity scenarios  %s' % now_iso(), 'C# side: %s' % ('%s (%s)' % (exe, note) if exe else 'not run: ' + note), machine, '']
	totals = {'equal': 0, 'whitespace': 0, 'differs': 0}
	invalid = 0
	for r in results:
		verdicts = [s.get('verdict') for s in r['steps'] if s.get('verdict')]
		for v in verdicts:
			totals[v] += 1
		expectations = [s for s in r['steps'] if s.get('python_expectation')]
		invalid += len(expectations)
		sd = r.get('state_diffs') or {}
		head = '%-14s steps %2d' % (r['name'], len(r['steps']))
		if exe:
			head += '  equal %2d  whitespace-only %2d  differ %2d | db %d  db-json-format %d  status %d  mirror %d  journal %d (+%d text)' % (
				verdicts.count('equal'), verdicts.count('whitespace'), verdicts.count('differs'), len(sd.get('db', [])),
				len(sd.get('db_json_format', [])), len(sd.get('status', [])), len(sd.get('mirror', [])), len(sd.get('journal', [])),
				len(sd.get('journal_text', [])))
			if r.get('db_first_diverged'):
				head += ' | db diverged at step %d' % r['db_first_diverged']['step']
		if expectations:
			head += '  [python expectation failed on %d step(s)]' % len(expectations)
		lines.append(head)
	lines.append('')
	if exe:
		lines.append('steps: %(equal)d equal, %(whitespace)d whitespace-only, %(differs)d differ' % totals)
	if invalid:
		lines.append('python expectations failed on %d step(s): the scenario did not run as designed on this machine (see below)' % invalid)
	detail = []
	for r in results:
		detail.append('=' * 100)
		detail.append('%s - %s (seed: %s)' % (r['name'], r['about'], r['seed']))
		for n in r.get('notes') or []:
			detail.append('  NOTE ' + n)
		first = r.get('db_first_diverged')
		if first:
			detail.append('  orch.db first diverged after step %d (%s):' % (first['step'], first['desc']))
			for p, a, b in first['diffs']:
				detail.append('    %s\n      python: %s\n      csharp: %s' % (p, clip(a, 160), clip(b, 160)))
		for s in r['steps']:
			if s.get('python_expectation'):
				detail.append('  step %d %s\n    PYTHON EXPECTATION: %s' % (s['n'], s['step'], s['python_expectation']))
			if s.get('verdict') in ('differs', 'whitespace'):
				detail.append('  step %d %s  [%s]' % (s['n'], s['step'], s['verdict']))
				for side in ('python', 'csharp'):
					o = s[side]
					detail.append('    %-6s exit %s%s  stdout: %s' % (side[:6], o.get('code'), ' TIMEOUT' if o.get('timeout') else '', clip(o.get('stdout') or '')))
					if o.get('stderr') or o.get('error'):
						detail.append('    %-6s        stderr: %s' % ('', clip((o.get('stderr') or '') + (o.get('error') or ''))))
		for key, label in (('db', 'DB'), ('db_json_format', 'DB JSON formatting (same values)'), ('status', 'orch-status.json'),
				('mirror', 'orch-mirror.json'), ('journal', 'journal kind/owner'), ('journal_text', 'journal text')):
			diffs = (r.get('state_diffs') or {}).get(key) or []
			if diffs:
				detail.append('  %s: %d difference(s)' % (label, len(diffs)))
				for p, a, b in diffs[:15]:
					detail.append('    %s\n      python: %s\n      csharp: %s' % (p, clip(a, 160), clip(b, 160)))
	with open(path, 'w', encoding='utf-8', newline='\n') as f:
		f.write('\n'.join(lines + detail) + '\n')
	return lines


def set_step_timeout(seconds):
	global STEP_TIMEOUT
	STEP_TIMEOUT = seconds


def machine_note(orch):
	snap = orch.take_snapshot()
	ue = orch.ue_processes(snap)
	if not ue:
		return 'machine: no Unreal processes running'
	kinds = {}
	for p, kind in ue:
		kinds.setdefault(kind, []).append(p.pid)
	note = 'machine: Unreal processes %s' % ', '.join('%s %s' % (k, v) for k, v in sorted(kinds.items()))
	if 'ubt' in kinds:
		note += ' - a full build is running: lane steps may be refused as occupied (both sides see it)'
	return note


def main(argv=None):
	ap = argparse.ArgumentParser(description='orch.py vs orch.exe scenario parity')
	ap.add_argument('--exe', default=None, help='orch.exe to test (default: Orch/publish/orch.exe, else the newest dev build)')
	ap.add_argument('--python-only', action='store_true')
	ap.add_argument('--self-test', action='store_true', help='run orch.py on both sides: any difference is the harness, not the port')
	ap.add_argument('--scenario', action='append', default=[], help='run only these (repeatable)')
	ap.add_argument('--list', action='store_true')
	ap.add_argument('--keep-state', action='store_true', help='keep the temp state dirs and print where they are')
	ap.add_argument('--step-timeout', type=int, default=STEP_TIMEOUT, help='seconds before one orch call is killed')
	args = ap.parse_args(argv)
	common.safe_console()
	set_step_timeout(args.step_timeout)
	if args.list:
		for sc in S.SCENARIOS:
			print('%-14s %2d steps  %s' % (sc.name, len(sc.steps), sc.about))
		return 0
	chosen = [sc for sc in S.SCENARIOS if not args.scenario or sc.name in args.scenario]
	unknown = set(args.scenario) - {sc.name for sc in S.SCENARIOS}
	if unknown:
		print('unknown scenario(s): %s' % ', '.join(sorted(unknown)), file=sys.stderr)
		return 2
	out_dir = common.ensure_out()
	run_dir = tempfile.mkdtemp(prefix='orch-parity-')
	contained = common.contain_children()
	orch = common.import_orch(os.path.join(run_dir, 'harness-state'))
	if args.self_test:
		exe, note = SELF_TEST, 'self-test'
	else:
		exe, note = (None, 'skipped (--python-only)') if args.python_only else common.find_exe(args.exe)
	machine = machine_note(orch)
	print('C# side: %s' % ('%s (%s)' % (exe, note) if exe else 'not run: ' + note))
	print(machine)
	if not contained:
		print('warning: could not put the harness in a kill-on-close job; processes are still killed explicitly')
	cast = Cast(run_dir, orch)
	results = []
	try:
		for sc in chosen:
			started = time.time()
			results.append(run_scenario(sc, cast, orch, run_dir, exe))
			print('  ran %-14s in %.1fs' % (sc.name, time.time() - started))
	finally:
		cast.close()
	prefix = 'selftest-' if args.self_test else 'scenario-'
	with open(os.path.join(out_dir, prefix + 'report.json'), 'w', encoding='utf-8') as f:
		json.dump({'exe': exe, 'exe_note': note, 'machine': machine, 'scenarios': results}, f, indent=1, ensure_ascii=False)
	if not args.self_test:
		golden = [{'name': r['name'], 'steps': [{k: v for k, v in s.items() if k not in ('csharp', 'verdict', 'db_diffs')} for s in r['steps']],
			'state': r['python_state']} for r in results]
		with open(os.path.join(out_dir, 'scenario-python.json'), 'w', encoding='utf-8') as f:
			json.dump(golden, f, indent=1, ensure_ascii=False)
	for line in summarize(results, exe, note, machine, os.path.join(out_dir, prefix + 'diffs.txt')):
		print(line)
	print('details: %s' % os.path.join(out_dir, prefix + 'diffs.txt'))
	if args.keep_state:
		print('state kept in %s' % run_dir)
	else:
		shutil.rmtree(run_dir, ignore_errors=True)
	if any(s.get('python_expectation') for r in results for s in r['steps']):
		return 4
	if not exe:
		return 3
	differs = any(s.get('verdict') in ('differs', 'whitespace') for r in results for s in r['steps'])
	state = any(v for r in results for k, v in (r.get('state_diffs') or {}).items())
	return 1 if differs or state else 0


if __name__ == '__main__':
	sys.exit(main())
