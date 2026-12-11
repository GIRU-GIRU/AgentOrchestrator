"""Close the shared editor, run the full build and bring the editor back, under the agent's lane grant.

    python .claude/scripts/tools/editor_rebuild.py [--discard /Game/Path/Asset ...] [--check] [--no-relaunch]

--check     says what a close would do and changes nothing; needs no grant.
A close throws away by itself whatever an agent's script left unsaved (dirty_packages.py), your own scripts' included, and
refuses only over what no script recorded, which may be the user's own work.

--discard   packages to throw away instead of refusing the close, for unsaved work of yours no script recorded (an editor
            MCP call). A package on disk is reloaded. A map, a package never saved, and one that comes back dirty the
            moment it is reloaded (a plugin rewrites it from its own data) go with the editor, which is stopped without
            saving once nothing else unsaved stands in the way: a map is never reloaded, because reloading the open map
            from Python while the script holds its package fatals the editor with "World Memory Leaks". Only ever name
            work you own, or that its owner told you to discard.
--no-relaunch   leaves the editor closed after the build.
--relaunch-only brings a closed editor back, with no build: the Master Agent's recovery after a crash.
--restart-only closes and reopens the editor without compiling, with the same PIE/unsaved-work checks.

Exit codes: 0 done, 3 no lane grant, 4 build failed (the editor is back if the binaries it had still load, closed
otherwise), 5 close refused (unsaved work, named on the way out), 6 the editor did not close or did not come back,
7 a PIE is up, 8 no project or engine found. A refused close returns at once: nothing waits on an editor that was told no.

A failed build can leave the binaries the editor would load unusable: it may have relinked an engine module (on a
source engine that gives the engine a new BuildId, so every project module reads as built for another engine) or
deleted a project DLL before its link failed. Launched onto that, the editor stops at "the following modules are
missing or built with a different engine version, rebuild them?", a dialog that waits for a person. So after a failed
build the editor comes back only when every module manifest that loaded before the build still matches the engine and
still has its files.

The project is the single *.uproject in the project root (the folder that holds .claude/), or the file
ORCH_UPROJECT names; the editor target is <Name>Editor. The engine is UE_ROOT, else the one the project's
EngineAssociation names in the registry, else the launcher's default folder for that version.
"""
import argparse
import glob
import json
import os
import re
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, '..', '..', '..'))
UE_PYTHON = os.path.join(HERE, 'ue_python.py')
ORCH_CMD = os.path.abspath(os.path.join(HERE, '..', 'orch.cmd'))
sys.path.insert(0, HERE)
import dirty_packages  # noqa: E402
WORK_DIR = os.path.join(ROOT, 'Saved', 'Orchestration', 'editor_rebuild')
RESTORE_DATA = os.path.join(ROOT, 'Saved', 'Autosaves', 'PackageRestoreData.json')
NO_WINDOW = getattr(subprocess, 'CREATE_NO_WINDOW', 0)
INSTALLS_KEY = 'SOFTWARE\\EpicGames\\Unreal Engine\\'
BUILDS_KEY = 'Software\\Epic Games\\Unreal Engine\\Builds'
# A full build fills every core; below normal (inherited by the compilers) keeps the desktop and cursor responsive.
BUILD_PRIORITY = getattr(subprocess, 'BELOW_NORMAL_PRIORITY_CLASS', 0)

CLOSE_TIMEOUT_SECONDS = 90
CLOSE_POLL_SECONDS = 1
LAUNCH_TIMEOUT_SECONDS = 450
LAUNCH_POLL_SECONDS = 5
EDITOR_CALL_TIMEOUT_SECONDS = 40
MAX_ERROR_LINES = 14

EXIT_DONE = 0
EXIT_NO_LANE = 3
EXIT_BUILD_FAILED = 4
EXIT_REFUSED = 5
EXIT_STUCK = 6
EXIT_PIE = 7
EXIT_NO_PROJECT = 8


def find_uproject():
	"""ORCH_UPROJECT (absolute, or relative to the project root), else the single *.uproject in the root; '' otherwise."""
	override = os.environ.get('ORCH_UPROJECT')
	if override:
		return os.path.abspath(os.path.join(ROOT, override))
	found = glob.glob(os.path.join(glob.escape(ROOT), '*.uproject'))
	return os.path.abspath(found[0]) if len(found) == 1 else ''


def registry_engine_root(association):
	"""A registered source build is a value of HKCU Builds; a launcher install is HKLM <version>\\InstalledDirectory."""
	try:
		import winreg
	except ImportError:
		return ''
	for hive, key, value in ((winreg.HKEY_CURRENT_USER, BUILDS_KEY, association), (winreg.HKEY_LOCAL_MACHINE, INSTALLS_KEY + association, 'InstalledDirectory')):
		try:
			with winreg.OpenKey(hive, key) as handle:
				return winreg.QueryValueEx(handle, value)[0]
		except OSError:
			continue
	return ''


def find_engine(uproject):
	"""The Engine folder holding an editor binary: UE_ROOT's, else the engine's the project's EngineAssociation names, else the launcher's default folder for it."""
	try:
		with open(uproject, encoding='utf-8-sig') as f:
			association = json.load(f).get('EngineAssociation') or ''
	except (OSError, ValueError, AttributeError):
		association = ''
	roots = [os.environ.get('UE_ROOT') or '']
	if association and isinstance(association, str):
		roots.append(registry_engine_root(association))
		if os.environ.get('ProgramFiles'):
			roots.append(os.path.join(os.environ['ProgramFiles'], 'Epic Games', 'UE_' + association))
	for root in roots:
		engine = os.path.join(root, 'Engine')
		if root and os.path.isfile(os.path.join(engine, 'Binaries', 'Win64', 'UnrealEditor.exe')):
			return engine
	return ''


PROJECT = find_uproject()
PROJECT_NAME = os.path.splitext(os.path.basename(PROJECT))[0] if PROJECT else ''
EDITOR_TARGET = PROJECT_NAME + 'Editor'
ENGINE = find_engine(PROJECT) if PROJECT else ''
EDITOR = os.path.join(ENGINE, 'Binaries', 'Win64', 'UnrealEditor.exe')
BUILD = os.path.join(ENGINE, 'Build', 'BatchFiles', 'Build.bat')
ENGINE_MANIFEST = os.path.join(ENGINE, 'Binaries', 'Win64', 'UnrealEditor.modules')
PROJECT_MANIFEST = os.path.join(ROOT, 'Binaries', 'Win64', 'UnrealEditor.modules')
UHT_TIMESTAMPS = os.path.join(ROOT, 'Intermediate', 'Build', 'Win64', EDITOR_TARGET, EDITOR_TARGET + '.uhttimestamps')

CLOSE_SCRIPT = '''{marker}
import json
import os

import unreal

DISCARD = {discard!r}
SHOULD_CLOSE = {should_close!r}


def on_disk(name):
	# Engine and plugin content (/Niagara/..., /Engine/...) lives outside Content/, so the asset registry says whether it is on disk.
	if not name.startswith('/Game/'):
		registry = unreal.AssetRegistryHelpers.get_asset_registry()
		return bool(registry.get_assets_by_package_name(name, include_only_on_disk_assets=True))
	relative = name[len('/Game/'):] + '.uasset'
	return os.path.exists(os.path.join(unreal.SystemLibrary.convert_to_absolute_path(unreal.Paths.project_content_dir()), relative))


def dirty_packages():
	names = [p.get_name() for p in unreal.EditorLoadingAndSavingUtils.get_dirty_content_packages()]
	names += [p.get_name() for p in unreal.EditorLoadingAndSavingUtils.get_dirty_map_packages() if not p.get_name().startswith('/Temp')]
	return names


if unreal.EditorLevelLibrary.get_pie_worlds(False):
	print('REBUILD_PIE_UP')
else:
	if SHOULD_CLOSE:
		for package in list(unreal.EditorLoadingAndSavingUtils.get_dirty_content_packages()):
			name = package.get_name()
			# A package never saved has nothing to reload: it goes with the editor, below.
			if name in DISCARD and on_disk(name):
				# The default mode is interactive, and in it a dirty package is left as it was.
				unreal.EditorLoadingAndSavingUtils.reload_packages([package], unreal.ReloadPackagesInteractionMode.ASSUME_POSITIVE)
	dirty = dirty_packages()
	print('REBUILD_DIRTY', dirty)
	maps = [p.get_name() for p in unreal.EditorLoadingAndSavingUtils.get_dirty_map_packages()]
	print('REBUILD_DIRTY_DETAIL ' + json.dumps([{{'name': name, 'onDisk': on_disk(name), 'map': name in maps}} for name in dirty]))
	if SHOULD_CLOSE and dirty and all(name in DISCARD for name in dirty):
		print('REBUILD_REDIRTIED', dirty)
	elif SHOULD_CLOSE and not dirty:
		print('REBUILD_CLOSING')
		unreal.SystemLibrary.quit_editor()
'''

PROBE_SCRIPT = '''# ORCH: read-only
print('REBUILD_EDITOR_UP')
'''


def say(text):
	print(text, flush=True)


def lane_grant():
	"""(has the lane, (grant id prefix, owner) or None, the guard's message) from the orchestrator's lane check."""
	done = subprocess.run([ORCH_CMD, 'guard', '--operation', 'Work'], stdin=subprocess.DEVNULL, capture_output=True, text=True, errors='replace', creationflags=NO_WINDOW)
	return done.returncode == 0, dirty_packages.grant_of(done.stdout + done.stderr), (done.stdout + done.stderr).strip()[:300]


def powershell_quote(text):
	return "'%s'" % text.replace("'", "''")


def editor_processes():
	"""PowerShell for the editors of this project in this folder: another copy of the project elsewhere on the machine is not ours to close."""
	pattern = '*%s*%s.uproject*' % (os.path.basename(os.path.dirname(PROJECT)), PROJECT_NAME)
	return "Get-CimInstance Win32_Process -Filter \"name='UnrealEditor.exe'\" | Where-Object { $_.CommandLine -like %s }" % powershell_quote(pattern)


def editor_running():
	done = subprocess.run(['powershell.exe', '-NoProfile', '-Command', '@(%s).Count' % editor_processes()], capture_output=True, text=True, errors='replace', creationflags=NO_WINDOW)
	return done.stdout.strip() not in ('', '0')


def stop_editor():
	subprocess.run(['powershell.exe', '-NoProfile', '-Command', '%s | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }' % editor_processes()],
		capture_output=True, text=True, errors='replace', creationflags=NO_WINDOW)


def run_in_editor(source, name):
	os.makedirs(WORK_DIR, exist_ok=True)
	path = os.path.join(WORK_DIR, '%s_%d.py' % (name, os.getpid()))
	with open(path, 'w', encoding='utf-8') as script:
		script.write(source)
	try:
		done = subprocess.run([sys.executable, UE_PYTHON, path, '--timeout', str(EDITOR_CALL_TIMEOUT_SECONDS)], capture_output=True, text=True, errors='replace', creationflags=NO_WINDOW)
		return done.stdout + done.stderr
	finally:
		os.remove(path)


def newest_crash():
	folders = glob.glob(os.path.join(ROOT, 'Saved', 'Crashes', '*', ''))
	return max(folders, key=os.path.getmtime) if folders else None


def weigh_dirty(output, current_grant):
	"""[(package, verdict, why)] for what the close script found unsaved (dirty_packages.verdict), or None if it did not say."""
	detail = re.search(r'REBUILD_DIRTY_DETAIL (\[.*\])\s*$', output, re.MULTILINE)
	if not detail:
		return None
	records = dirty_packages.load()
	return [(package['name'],) + dirty_packages.verdict(package, records, current_grant) for package in json.loads(detail.group(1))]


def close_editor(discard, check, current_grant=None):
	weighed = None
	if not check:
		# What an ended grant's script left unsaved is thrown away in the same close; anything else still refuses it.
		looked = run_in_editor(CLOSE_SCRIPT.format(marker='# ORCH: read-only', discard=[], should_close=False), 'close')
		weighed = weigh_dirty(looked, current_grant) or []
		left = [name for name, verdict, _ in weighed if verdict == dirty_packages.DISCARD and name not in discard]
		for name, _, why in weighed:
			if name in left:
				say('throwing away %s: %s' % (name, why))
		discard = list(discard) + left
	marker = '# ORCH: read-only' if check else '# Closes the shared editor for a build.'
	output = run_in_editor(CLOSE_SCRIPT.format(marker=marker, discard=discard, should_close=not check), 'close')
	dirty = re.search(r'REBUILD_DIRTY (\[.*?\])', output)
	if 'REBUILD_PIE_UP' in output:
		say('REFUSED: a PIE is up')
		return EXIT_PIE
	if check:
		weighed = weigh_dirty(output, current_grant)
		say('editor state: ' + (dirty.group(1) if dirty else output.strip()[-300:]))
		for name, verdict, why in weighed or []:
			say('  %s: a close would %s (%s)' % (name, 'throw it away' if verdict == dirty_packages.DISCARD else 'refuse over it', why))
		return EXIT_DONE
	redirtied = re.search(r'REBUILD_REDIRTIED (\[.*?\])', output)
	if redirtied:
		# A map, a package never saved and one that came back dirty on reload cannot be cleared from inside, and quit_editor
		# would stop on its save dialog over them, so the process goes, and they with it.
		say('stopping the editor without saving %s: all of it was to be thrown away, and nothing else is unsaved' % redirtied.group(1))
		stop_editor()
	elif 'REBUILD_CLOSING' not in output:
		say('REFUSED: unsaved work ' + (dirty.group(1) if dirty else output.strip()[-300:]))
		refused = weigh_dirty(output, current_grant) or []
		for name, verdict, why in refused:
			say('  %s: %s' % (name, why))
		dirty_packages.note_refusal('close', [(name, why) for name, verdict, why in refused if verdict != dirty_packages.DISCARD]
			or [(dirty.group(1) if dirty else output.strip()[-200:], 'the close script did not say why')], current_grant)
		# Never a question for the user, even over the agent's own dirt: a held lane stops every agent's build. The Master Agent traces it.
		say('No agent script recorded leaving these unsaved. If one is yours (an editor MCP call or anything done outside '
			'ue_python.py, which nothing records), save it or pass --discard. If that is refused, or it is not yours: do NOT '
			'ask the user. Finish your grant now and message the Master Agent with these lines and what you ran in the editor '
			'(.claude/scripts/orch.cmd msg --to master-agent "..."); it clears agent dirt itself and puts the rest to the user.')
		return EXIT_REFUSED

	before = newest_crash()
	start = time.time()
	while editor_running():
		if time.time() - start > CLOSE_TIMEOUT_SECONDS:
			say('STUCK: the editor is still running after %d s. It belongs to the Master Agent now: message it with this line.' % CLOSE_TIMEOUT_SECONDS)
			return EXIT_STUCK
		time.sleep(CLOSE_POLL_SECONDS)
	dirty_packages.clear()
	after = newest_crash()
	say('closed in %.0f s%s' % (time.time() - start, '; it crashed on the way out: ' + after if after != before else ''))
	return EXIT_DONE


def build():
	os.makedirs(WORK_DIR, exist_ok=True)
	log_path = os.path.join(WORK_DIR, 'build_%d.log' % os.getpid())
	if os.path.exists(UHT_TIMESTAMPS):
		os.remove(UHT_TIMESTAMPS)
	with open(log_path, 'w', encoding='utf-8') as log:
		subprocess.run([BUILD, EDITOR_TARGET, 'Win64', 'Development', '-Project=' + PROJECT, '-waitmutex'], stdout=log, stderr=subprocess.STDOUT, creationflags=NO_WINDOW | BUILD_PRIORITY)
	text = open(log_path, encoding='utf-8', errors='replace').read()
	result = re.search(r'^Result: (\w+)', text, re.M)
	took = re.search(r'Total execution time: ([\d.]+)', text)
	compiled = len(re.findall(r'\] Compile \[x64\]', text))
	say('build: %s, %s s, %d compiled; log %s' % (result.group(1) if result else 'no result', took.group(1) if took else '?', compiled, log_path))
	if result and result.group(1) == 'Succeeded':
		return True
	for line in [l for l in text.splitlines() if ' error ' in l or 'Error:' in l][:MAX_ERROR_LINES]:
		say(line[:260])
	return False


def read_manifest(path):
	try:
		with open(path, encoding='utf-8-sig') as manifest:
			return json.load(manifest)
	except (OSError, ValueError):
		return None


def loadable_manifests():
	"""The project's module manifests (its own and its plugins') whose BuildId is the engine's and whose files exist."""
	engine = read_manifest(ENGINE_MANIFEST)
	if not engine:
		return set()
	paths = [PROJECT_MANIFEST]
	paths += glob.glob(os.path.join(ROOT, 'Plugins', '**', 'Binaries', 'Win64', 'UnrealEditor.modules'), recursive=True)
	loadable = set()
	for path in paths:
		manifest = read_manifest(path)
		if not manifest or manifest.get('BuildId') != engine.get('BuildId'):
			continue
		folder = os.path.dirname(path)
		if all(os.path.exists(os.path.join(folder, name)) for name in manifest.get('Modules', {}).values()):
			loadable.add(path)
	return loadable


def set_aside_restore_data():
	"""After a crash the editor stops at a Restore Packages dialog until someone clicks, and nobody is there to click. Only the list that raises the dialog moves; the autosaves stay in Saved/Autosaves."""
	if not os.path.exists(RESTORE_DATA):
		return
	# The editor writes this file as UTF-16, and not always with a byte order mark.
	text = open(RESTORE_DATA, 'rb').read().replace(b'\x00', b'').decode('utf-8', errors='replace')
	names = re.findall(r'"PackagePathName"\s*:\s*"([^"]+)"', text)
	if not names or not re.search(r'"RestoreEnabled"\s*:\s*true', text):
		return
	aside = '%s.%s-set-aside.json' % (RESTORE_DATA[:-len('.json')], time.strftime('%Y%m%d-%H%M%S'))
	os.replace(RESTORE_DATA, aside)
	say('the last session crashed; not restoring %s. Autosaves are still in Saved/Autosaves, listed in %s' % (names, aside))


def relaunch():
	set_aside_restore_data()
	command = "Start-Process -FilePath %s -ArgumentList %s,'-NoLiveCoding'" % (powershell_quote(EDITOR), powershell_quote('"%s"' % PROJECT))
	subprocess.run(['powershell.exe', '-NoProfile', '-Command', command], creationflags=NO_WINDOW)
	start = time.time()
	while time.time() - start < LAUNCH_TIMEOUT_SECONDS:
		time.sleep(LAUNCH_POLL_SECONDS)
		if 'REBUILD_EDITOR_UP' in run_in_editor(PROBE_SCRIPT, 'probe'):
			say('editor up in %.0f s' % (time.time() - start))
			return True
	say('STUCK: the editor did not come back in %d s. Message the Master Agent.' % LAUNCH_TIMEOUT_SECONDS)
	return False


def package_name(argument):
	# Git Bash rewrites a leading-slash argument into a path under its install ('/Niagara/X' arrives as
	# 'C:/Program Files/Git/Niagara/X'), so a --discard from Bash would never match the dirty package.
	rewritten = re.match(r'^[A-Za-z]:[/\\](?:.*[/\\])?Git[/\\](.+)$', argument)
	return '/' + rewritten.group(1).replace('\\', '/') if rewritten else argument


def main():
	parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
	parser.add_argument('--discard', nargs='*', default=[], type=package_name)
	parser.add_argument('--check', action='store_true')
	parser.add_argument('--no-relaunch', action='store_true')
	parser.add_argument('--relaunch-only', action='store_true')
	parser.add_argument('--restart-only', action='store_true')
	options = parser.parse_args()

	if not PROJECT:
		say('NO PROJECT: put one *.uproject in %s, or set ORCH_UPROJECT' % ROOT)
		return EXIT_NO_PROJECT
	if not ENGINE and not options.check:
		say('NO ENGINE: no editor found for %s; set UE_ROOT to the engine folder' % PROJECT)
		return EXIT_NO_PROJECT
	if options.relaunch_only:
		if editor_running():
			say('the editor is already running')
			return EXIT_STUCK
		if PROJECT_MANIFEST not in loadable_manifests():
			# Another build on the same engine can leave the engine's BuildId ahead of the project's modules: opened now, the
			# editor stops on the "rebuild these modules?" dialog.
			say('NOT RELAUNCHED: the project modules are not built for the engine as it is now (another build relinked an engine '
				'module). Run editor_rebuild.py under a Build grant: it builds, then opens the editor.')
			return EXIT_BUILD_FAILED
		return EXIT_DONE if relaunch() else EXIT_STUCK
	has_lane, grant, refusal = lane_grant()
	if options.check:
		return close_editor(options.discard, True, grant) if editor_running() else EXIT_DONE
	if not has_lane:
		say(refusal)
		return EXIT_NO_LANE
	if editor_running():
		closed = close_editor(options.discard, False, grant)
		if closed != EXIT_DONE:
			return closed

	loaded_before = loadable_manifests()
	is_built = True if options.restart_only else build()
	if not is_built:
		broken = sorted(os.path.relpath(path, ROOT) for path in loaded_before - loadable_manifests())
		if broken:
			say('the editor stays closed: the failed build left %s out of step with the engine or missing a module, and the editor '
				'would open on a "rebuild these modules?" dialog. Fix the build and run this again.' % ', '.join(broken))
			return EXIT_BUILD_FAILED
	if not options.no_relaunch and not relaunch():
		return EXIT_STUCK
	return EXIT_DONE if is_built else EXIT_BUILD_FAILED


if __name__ == '__main__':
	sys.exit(main())
