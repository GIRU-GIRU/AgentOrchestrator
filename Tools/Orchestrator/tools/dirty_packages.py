"""Which grant left which package unsaved in the shared editor: Saved/Orchestration/dirty-packages.json.

ue_python.py records every package a script leaves dirty, with the lane grant it ran under (READ_ONLY_GRANT for an
`ORCH: read-only` script, since reading a Blueprint's graph can dirty it). editor_rebuild.py's close throws away every
recorded one (verdict), whoever's grant it was, because kept dirt refused every agent's close until someone noticed (a
child Blueprint dirtied only because a script changed its parent, an actor re-instanced by a Blueprint compile), and
engine content the engine dirtied by itself. It refuses only over dirt nobody recorded, which may be the user's own work
in the editor.
"""
import json
import os
import re
import time

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), '..', '..', '..'))
RECORD_PATH = os.path.join(ROOT, 'Saved', 'Orchestration', 'dirty-packages.json')
REFUSALS_PATH = os.path.join(ROOT, 'Saved', 'Orchestration', 'close-refusals.jsonl')
GRANT_PATTERN = re.compile(r'^ALLOWED: ([0-9a-f]{8}) \| [^|]*\| [^|]*\| owner=(\S+)', re.MULTILINE)
PROBE_MARKER = 'ORCH_DIRTY='

# The same packages the close weighs: content packages, and maps that are not transient.
PROBE = ('import json, unreal; print("' + PROBE_MARKER + '" + json.dumps('
	'[p.get_name() for p in unreal.EditorLoadingAndSavingUtils.get_dirty_content_packages()] + '
	'[p.get_name() for p in unreal.EditorLoadingAndSavingUtils.get_dirty_map_packages() if not p.get_name().startswith("/Temp")]))')

DISCARD = 'discard'
# The grant recorded for an `ORCH: read-only` script, which runs under none: what it left dirty it did not mean to change.
READ_ONLY_GRANT = 'read-only'
REFUSE = 'refuse'

# Content mounts that belong to the project: /Game and each project plugin with a Content folder, mounted under its .uplugin name.
# The orchestrator's editor plugin keeps engine content from reading as unsaved (FOrchestratorDerivedDirt), so is_engine_content
# only matters for an editor without it.
PROJECT_MOUNTS = {'Game', 'Temp', 'Memory'} | {
	os.path.splitext(name)[0]
	for folder, _, names in os.walk(os.path.join(ROOT, 'Plugins'))
	for name in names
	if name.endswith('.uplugin') and os.path.isdir(os.path.join(folder, 'Content'))
}


def is_engine_content(name):
	"""Engine or engine-plugin content (/Engine/..., /Niagara/...): outside version control, so it holds no one's work. The engine
	dirties it by itself, e.g. a material whose usage flag a PIE sets, and it would refuse every close."""
	parts = name.split('/')
	return len(parts) > 2 and parts[1] not in PROJECT_MOUNTS


def grant_of(guard_text):
	"""(grant id prefix, owner) from `orch.cmd guard` output that allowed the call, or None."""
	match = GRANT_PATTERN.search(guard_text or '')
	return (match.group(1), match.group(2)) if match else None


def parse_probe(lines):
	for line in lines:
		text = line.strip()
		if text.startswith(PROBE_MARKER):
			try:
				return json.loads(text[len(PROBE_MARKER):])
			except ValueError:
				return None
	return None


def load():
	try:
		with open(RECORD_PATH, encoding='utf-8') as record:
			return json.load(record)
	except (OSError, ValueError):
		return {}


def _save(records):
	os.makedirs(os.path.dirname(RECORD_PATH), exist_ok=True)
	temporary = RECORD_PATH + '.%d.tmp' % os.getpid()
	with open(temporary, 'w', encoding='utf-8') as record:
		json.dump(records, record, indent=1, sort_keys=True)
	os.replace(temporary, RECORD_PATH)


def record(left, dirty_now, grant, script):
	"""Notes who left `left` dirty and drops entries for packages that are no longer dirty."""
	records = {name: entry for name, entry in load().items() if name in dirty_now}
	for name in left:
		records[name] = {
			'grant': grant[0] if grant else None,
			'owner': grant[1] if grant else None,
			'script': os.path.basename(script),
			'at': time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime()),
		}
	_save(records)


def note_refusal(what, packages, grant):
	"""Appends a refused close or map load to REFUSALS_PATH, which the Master Agent's watcher raises as CLOSE REFUSED, so a
	blocked lane never waits on the blocked agent remembering to send a message. `packages` is [(name, why)]."""
	try:
		os.makedirs(os.path.dirname(REFUSALS_PATH), exist_ok=True)
		with open(REFUSALS_PATH, 'a', encoding='utf-8') as log:
			log.write(json.dumps({'at': time.time(), 'what': what, 'grant': grant[0] if grant else None,
				'owner': grant[1] if grant else None, 'packages': [list(package) for package in packages]}) + '\n')
	except OSError:
		pass


def clear():
	"""The editor has closed, so nothing it held is dirty any more."""
	if os.path.exists(RECORD_PATH):
		_save({})


def verdict(package, records, current_grant):
	"""(DISCARD or REFUSE, why) for one dirty package: `package` is {name, onDisk, map}.

	Everything an agent's script left unsaved is thrown away, the caller's own included: the script's LEFT UNSAVED line told
	its agent to save what it meant to keep, and each kept refusal stopped every agent's build until someone noticed.
	A package on disk is reloaded; a map, or a package never saved, goes with the editor, which the close then stops without
	saving, because reloading the open map from Python fatals the editor ("World Memory Leaks")."""
	name = package['name']
	is_reloadable = package.get('onDisk') and not package.get('map')
	how = 'reloaded from disk' if is_reloadable else 'the editor is stopped without saving it (%s)' % (
		'a map is never reloaded' if package.get('map') else 'it was never saved')
	if is_engine_content(name) and package.get('onDisk'):
		return DISCARD, 'engine content outside version control, dirtied by the engine itself (a usage flag set during a PIE): no one\'s work'
	entry = records.get(name)
	if not entry or not entry.get('grant'):
		return REFUSE, 'no agent script recorded leaving it unsaved, so it may be the user\'s own work'
	if entry['grant'] == READ_ONLY_GRANT:
		return DISCARD, 'left unsaved by the read-only script %s, which changes nothing on purpose; %s' % (entry['script'], how)
	if current_grant and entry['grant'] == current_grant[0]:
		return DISCARD, 'your own script %s left it unsaved; %s. Rerun the script and save if you meant to keep it' % (entry['script'], how)
	return DISCARD, 'left unsaved by %s under grant %s (%s), which has ended; %s' % (entry['script'], entry['grant'], entry['owner'], how)
