"""Sync this workspace from Perforce with its progress on show in Agent Manager, under a Sync lane grant.

    python Tools/Orchestrator/tools/sync.py --check                    what is behind, as one JSON line; read-only, needs no grant
    python Tools/Orchestrator/tools/sync.py [--code-only] [--by NAME] [--as OWNER]

The workspace and server are p4's own (P4CONFIG, P4CLIENT, `p4 set`); the files synced are the project folder, the one that
contains Tools/Orchestrator/, as that workspace maps it. Nothing here names a depot path or a client.

The sync pins the depot's head change first and previews the sync to it, so the total is exact; then it syncs that list in
batches, because p4 writing into a pipe holds its per-file lines back until it ends, and after each batch it rewrites
Saved/Orchestration/progress/sync.json (PROGRESS_PATH), which Agent Manager reads (`DepotSync` in AgentManager.Core). After
the sync, `sync -n` must list nothing. Two things it settles itself: a writable, unopened file p4 cannot clobber is compared
with its have revision (`same_as_have`) and, when it is byte-identical (left writable by a submit from another client), synced
with `-f`; an opened file the sync leaves needing a resolve is merged with `resolve -am` when it is text. What is left (a real
local change, a conflict, a binary) is the user's call: the run fails and says which file in one short sentence, the last line
it prints and the progress file's `summary`, which Agent Manager shows as it is.

--check prints have, head, files, content, code, changes, resolves, recent [{change, who, time, desc}], notes and error. It
also clears a failed progress file once nothing is behind and nothing waits for a resolve, so Agent Manager's red bar goes
when someone finished the sync another way.

--code-only   leaves .uasset/.umap (and their .uexp/.ubulk) for later: the open editor holds the assets it has loaded,
              so p4 cannot replace them and retries each for minutes. Sync the content once it closes.
--by NAME     who runs it, as Agent Manager shows it. --as OWNER is the orchestrator owner whose grant it runs under (the
              manager's own `user-sync-...`); an agent leaves it out and the orchestrator finds it from the process.
--users-hold  Agent Manager only, for the user's own click: while the user's hold is on, the guard refuses every grant's
              commands, the user's own included, so the sync the user asked for goes through it.

Exit codes: 0 synced and nothing left, 3 no lane grant, 4 p4 failed or files were left unsynced, 5 synced but a file needs a resolve by hand.
"""
import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
import time

ROOT = os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', '..'))
ORCH_CMD = os.path.join(ROOT, 'Tools', 'Orchestrator', 'orch.cmd')
DEPOT = os.path.join(ROOT, '...')
PROGRESS_PATH = os.path.join(ROOT, 'Saved', 'Orchestration', 'progress', 'sync.json')
STATUS_PATH = os.path.join(ROOT, 'Saved', 'Orchestration', 'orch-status.json')
NO_WINDOW = getattr(subprocess, 'CREATE_NO_WINDOW', 0)

CONTENT_EXTENSIONS = ('.uasset', '.umap', '.uexp', '.ubulk')
CODE_FOLDERS = ('/Source/', '/Plugins/', '/Shaders/')
CODE_EXTENSIONS = ('.h', '.hpp', '.cpp', '.c', '.inl', '.cs', '.usf', '.ush', '.uplugin', '.uproject')
# About this many batches, so the bar moves in steps of a percent or so and a large sync pays only that many p4 starts; a
# small one still takes several files a start, since each start costs about as much as syncing a few files.
BATCHES = 80
MIN_BATCH = 5
MAX_BATCH = 200
CHECK_CHANGES = 8
P4_TIMEOUT_SECONDS = 60

EXIT_DONE = 0
EXIT_NO_LANE = 3
EXIT_FAILED = 4
EXIT_RESOLVE = 5

RX_FILE = re.compile(r'^(?P<depot>//\S+?)#(?P<rev>\d+) - (?P<action>updating|added as|deleted as|refreshing|replacing) (?P<local>.+)$')
# An opened file the depot has moved on from: the sync schedules a resolve on it rather than updating it, and says so this way.
RX_MUST_RESOLVE = re.compile(r'^(?:\.\.\. )?(?P<depot>//[^#\s]+)(?:#\d+)? - must resolve #(?P<rev>\d+)')
RX_CLOBBER = re.compile(r"Can't clobber writable file (?P<local>.+?)\s*$")
TEXT_TYPES = ('text', 'unicode', 'utf8', 'utf16', 'symlink')
RX_CHANGE = re.compile(r"^Change (?P<change>\d+) on (?P<date>\S+) by (?P<who>\S+) '(?P<desc>.*)'$")


def p4(*arguments, timeout=P4_TIMEOUT_SECONDS):
	done = subprocess.run(['p4'] + list(arguments), cwd=ROOT, capture_output=True, text=True, encoding='utf-8',
		errors='replace', stdin=subprocess.DEVNULL, timeout=timeout, creationflags=NO_WINDOW)
	return done.returncode, done.stdout, done.stderr


def head_change():
	code, out, err = p4('changes', '-s', 'submitted', '-m1', DEPOT)
	match = RX_CHANGE.match(out.strip())
	if code != 0 or not match:
		raise RuntimeError('p4 changes: ' + (err or out).strip()[:300])
	return int(match.group('change'))


def have_change():
	code, out, _ = p4('changes', '-m1', DEPOT + '#have')
	match = RX_CHANGE.match(out.strip())
	return int(match.group('change')) if code == 0 and match else 0


def preview(head):
	"""-> ([(depot#rev, local path, action)], [lines p4 said that are not a file it would sync]) for a sync to `head`."""
	_, out, err = p4('sync', '-n', '%s@%d' % (DEPOT, head), timeout=P4_TIMEOUT_SECONDS * 5)
	files, notes, seen = [], [], set()
	for line in (out + '\n' + err).splitlines():
		line = line.strip()
		match = RX_FILE.match(line)
		resolve = RX_MUST_RESOLVE.match(line)
		if match:
			files.append(('%s#%s' % (match.group('depot'), match.group('rev')), match.group('local'), match.group('action')))
			seen.add(match.group('depot').lower())
		elif resolve and resolve.group('depot').lower() not in seen:
			files.append(('%s#%s' % (resolve.group('depot'), resolve.group('rev')), '', 'resolve'))
			seen.add(resolve.group('depot').lower())
		elif line and 'up-to-date' not in line and ' - is opened ' not in line:
			notes.append(line)
	return files, notes


def is_content(depot_path):
	return depot_path.split('#')[0].lower().endswith(CONTENT_EXTENSIONS)


def is_code(depot_path):
	path = depot_path.split('#')[0]
	return (path.lower().endswith(CODE_EXTENSIONS) and any(folder in path for folder in CODE_FOLDERS)) or path.lower().endswith('.uproject')


def recent_changes(have, head):
	if head <= have:
		return 0, []
	code, out, _ = p4('-ztag', 'changes', '-l', '-s', 'submitted', '%s@%d,@%d' % (DEPOT, have + 1, head))
	rows = []
	for record in re.split(r'\n(?=\.\.\. change )', out.strip()) if code == 0 else []:
		fields = dict(re.findall(r'^\.\.\. (\w+) ?(.*)$', record, re.M))
		if fields.get('change', '').isdigit():
			rows.append({'change': int(fields['change']), 'who': fields.get('user', ''), 'time': int(fields.get('time') or 0), 'desc': fields.get('desc', '').strip()[:120]})
	return len(rows), rows[:CHECK_CHANGES]


def check():
	try:
		head = head_change()
		have = have_change()
		files, notes = preview(head)
		count, changes = recent_changes(have, head)
		resolves = len(unresolved())
		answer = {'have': have, 'head': head, 'files': len(files), 'content': sum(1 for f in files if is_content(f[0])),
			'code': sum(1 for f in files if is_code(f[0])), 'changes': count, 'recent': changes, 'resolves': resolves,
			'notes': notes[:5], 'error': ''}
		if not files and not resolves:
			clear_failed_progress(head)
	except (RuntimeError, OSError, subprocess.TimeoutExpired) as error:
		answer = {'error': str(error)[:300]}
	print(json.dumps(answer))
	return EXIT_DONE if not answer['error'] else EXIT_FAILED


def clear_failed_progress(head):
	"""A failed sync that someone finished another way: the progress file says so, so the red bar goes."""
	try:
		with open(PROGRESS_PATH, encoding='utf-8') as text:
			state = json.load(text)
	except (OSError, ValueError):
		return
	if state.get('state') != 'failed':
		return
	state.update(state='succeeded', left=0, resolves=0, errors=[], head=head, clearedAt=time.time(), updatedAt=time.time(),
		summary='nothing behind: the sync was finished another way')
	write_json(state)


def write_json(state):
	os.makedirs(os.path.dirname(PROGRESS_PATH), exist_ok=True)
	handle, temp = tempfile.mkstemp(dir=os.path.dirname(PROGRESS_PATH), suffix='.tmp')
	with os.fdopen(handle, 'w', encoding='utf-8') as out:
		json.dump(state, out)
	os.replace(temp, PROGRESS_PATH)


def unresolved():
	"""-> [(depot path, local path, is text)] for every file in the workspace's tree that is open and waits for a resolve."""
	code, out, _ = p4('-ztag', 'fstat', '-Ru', '-T', 'depotFile,clientFile,headType,type', DEPOT)
	rows = []
	for record in re.split(r'\n\s*\n', out.strip()) if code == 0 else []:
		fields = dict(re.findall(r'^\.\.\. (\w+) ?(.*)$', record, re.M))
		if fields.get('depotFile'):
			kind = fields.get('type') or fields.get('headType') or ''
			rows.append((fields['depotFile'], fields.get('clientFile', ''), kind.startswith(TEXT_TYPES)))
	return rows


def same_as_have(local):
	"""True when an unopened workspace file holds exactly its have revision. A binary's p4 digest is the MD5 of its bytes; a text
	file's is of the depot's form (LF, UTF-8), so for text `diff -se` (unopened files that differ) is asked instead."""
	code, out, _ = p4('fstat', '-Ol', '-T', 'digest,headType', local + '#have')
	digest = re.search(r'^\.\.\. digest (\w+)', out, re.M)
	kind = re.search(r'^\.\.\. headType (\S+)', out, re.M)
	if code != 0 or not digest:
		return False
	if kind and not kind.group(1).startswith(TEXT_TYPES):
		md5 = hashlib.md5()
		with open(local, 'rb') as data:
			for block in iter(lambda: data.read(1 << 20), b''):
				md5.update(block)
		return md5.hexdigest().lower() == digest.group(1).lower()
	code, out, err = p4('diff', '-se', local)
	return code == 0 and not out.strip() and 'error' not in err.lower()


def one_line(text, limit=90):
	line = ' '.join(text.split())
	return line if len(line) <= limit else line[:limit - 1].rstrip() + '…'


def short_name(path):
	return re.split(r'[\\/]', path.split('#')[0])[-1]


def one_sentence(names, single, plural):
	"""'X.umap was changed here' / 'X.umap and 2 more were changed here'."""
	if len(names) == 1:
		return '%s %s.' % (names[0], single)
	return '%s and %d more %s.' % (names[0], len(names) - 1, plural)


class Progress:
	def __init__(self, by, code_only):
		self.state = {'version': 1, 'kind': 'sync', 'by': by, 'pid': os.getpid(), 'codeOnly': code_only, 'state': 'running',
			'startedAt': time.time(), 'updatedAt': time.time(), 'endedAt': 0, 'head': 0, 'total': 0, 'done': 0, 'current': '',
			'contentLeft': 0, 'left': 0, 'resolves': 0, 'codeChanged': 0, 'errors': [], 'summary': 'looking at what is coming'}
		self.write()

	def update(self, **values):
		self.state.update(values, updatedAt=time.time())
		self.write()

	def write(self):
		write_json(self.state)


def users_hold_on():
	try:
		with open(STATUS_PATH, encoding='utf-8') as status:
			return bool(json.load(status).get('hold', {}).get('on'))
	except (OSError, ValueError):
		return False


def lane_ok(owner, users_hold):
	if users_hold and users_hold_on():
		return True, 'the user holds the editor and asked for this sync'
	command = [ORCH_CMD] + (['--as', owner] if owner else []) + ['guard', '--operation', 'Work']
	done = subprocess.run(command, cwd=ROOT, capture_output=True, text=True, errors='replace', stdin=subprocess.DEVNULL, creationflags=NO_WINDOW)
	return done.returncode == 0, (done.stdout + done.stderr).strip()[:300]


def sync(code_only, by, owner, users_hold):
	has_lane, refusal = lane_ok(owner, users_hold)
	if not has_lane:
		print('NO LANE: ' + refusal)
		return EXIT_NO_LANE

	progress = Progress(by, code_only)
	try:
		head = head_change()
		files, notes = preview(head)
		held_back = [f for f in files if code_only and is_content(f[0])]
		files = [f for f in files if f not in held_back]
		progress.update(head=head, total=len(files), contentLeft=len(held_back), codeChanged=sum(1 for f in files if is_code(f[0])),
			summary='syncing to %d' % head)
		print('syncing %d files to change %d%s' % (len(files), head, ', leaving %d content files' % len(held_back) if held_back else ''), flush=True)
		errors, clobbered = [], []
		size = max(MIN_BATCH, min(MAX_BATCH, -(-len(files) // BATCHES)))
		for start in range(0, len(files), size):
			batch = files[start:start + size]
			progress.update(done=start, current=batch[0][0].split('#')[0])
			with tempfile.NamedTemporaryFile('w', encoding='utf-8', suffix='.txt', delete=False) as listing:
				listing.write('\n'.join(f[0] for f in batch))
			try:
				_, out, err = p4('-x', listing.name, 'sync', timeout=P4_TIMEOUT_SECONDS * 30)
			finally:
				os.remove(listing.name)
			for line in out.splitlines() + err.splitlines():
				if RX_CLOBBER.search(line):
					clobbered.append(RX_CLOBBER.search(line).group('local'))
			errors += [line.strip() for line in err.splitlines() if line.strip() and 'up-to-date' not in line and not RX_CLOBBER.search(line)]
		progress.update(done=len(files), current='')

		changed_here = []
		for local in clobbered:
			if os.path.isfile(local) and same_as_have(local):
				_, _, err = p4('sync', '-f', '%s@%d' % (local, head), timeout=P4_TIMEOUT_SECONDS * 5)
				print('%s was writable but unchanged: synced with -f' % short_name(local), flush=True)
				errors += [line.strip() for line in err.splitlines() if line.strip()]
			else:
				changed_here.append(local)

		waiting = unresolved()
		merge = [row[0] for row in waiting if row[2]]
		if merge:
			with tempfile.NamedTemporaryFile('w', encoding='utf-8', suffix='.txt', delete=False) as listing:
				listing.write('\n'.join(merge))
			try:
				_, out, _ = p4('-x', listing.name, 'resolve', '-am', timeout=P4_TIMEOUT_SECONDS * 5)
			finally:
				os.remove(listing.name)
			print('resolve -am on %d text files:' % len(merge), flush=True)
			for line in out.splitlines():
				if line.strip():
					print('  ' + line.strip(), flush=True)
			waiting = unresolved()
		conflicts = [row[0] for row in waiting]

		after, _ = preview(head)
		left = [f for f in after if not (code_only and is_content(f[0]))]
		changed_names = [short_name(path) for path in changed_here]
		if changed_names:
			summary = one_sentence(changed_names, 'was changed here without a checkout', 'were changed here without a checkout')
		elif conflicts:
			summary = one_sentence([short_name(path) for path in conflicts], 'needs a resolve by hand', 'need a resolve by hand')
		elif left:
			summary = one_sentence([short_name(f[0]) for f in left], 'did not sync', 'did not sync')
		else:
			summary = 'synced %d files to %d' % (len(files), head)
		state = 'failed' if changed_here or conflicts or left else 'succeeded'
		progress.update(state=state, endedAt=time.time(), left=len(left), resolves=len(conflicts), errors=errors[:10], summary=summary)
		for line in errors[:10]:
			print('  p4: ' + line)
		print(summary)
		if changed_here or left:
			return EXIT_FAILED
		return EXIT_RESOLVE if conflicts else EXIT_DONE
	except (RuntimeError, OSError, subprocess.TimeoutExpired) as error:
		reason = one_line(str(error))
		progress.update(state='failed', endedAt=time.time(), errors=[str(error)[:300]], summary='p4 failed: ' + reason)
		print('p4 failed: ' + reason)
		return EXIT_FAILED


def main():
	parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
	parser.add_argument('--check', action='store_true')
	parser.add_argument('--code-only', action='store_true')
	parser.add_argument('--by', default='')
	parser.add_argument('--as', dest='owner', default='')
	parser.add_argument('--users-hold', action='store_true')
	options = parser.parse_args()
	if options.check:
		return check()
	return sync(options.code_only, options.by or os.environ.get('ORCH_AS', '') or 'an agent', options.owner, options.users_hold)


if __name__ == '__main__':
	sys.exit(main())
