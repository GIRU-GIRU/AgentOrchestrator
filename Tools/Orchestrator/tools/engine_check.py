"""Says whether this machine has the engine the project asks for, so an engine upgrade synced from source control is caught
before a build or an editor launch fails on it.

    python Tools/Orchestrator/tools/engine_check.py [path/to/Project.uproject]

Prints one line. Exit 0: the engine is here. Exit 1: it is not, and the line says what to tell the user. Exit 2: it cannot
tell (no project file, no EngineAssociation, not Windows), which is never a warning.

The project is the file given, else ORCH_UPROJECT (absolute, or relative to the project root), else the single *.uproject in
the project root (the folder that contains Tools/Orchestrator/). UE_ROOT, when it holds an engine, wins over everything below, whatever
its version: it is the user's explicit override.

EngineAssociation resolves the way the engine's Windows desktop platform resolves it: a version such as "5.6" is the Epic
Games Launcher's `UE_5.6` entry in LauncherInstalled.dat, then the old launcher's registry key; any other name, such as a
`{GUID}`, is a source build under HKCU\\Software\\Epic Games\\Unreal Engine\\Builds. A version is also accepted from the
Launcher's default folder (`<Program Files>\\Epic Games\\UE_5.6`). The folder must hold Engine/Build/Build.version, and for a
version association its MajorVersion.MinorVersion must match.

editor_rebuild.py, ue_python.py and hl.py take the engine from here (orch.exe's SessionStart brief and engine-path guard keep the
same rules in AgentManager.Orchestrator/Core/EngineCheck.cs),
so it stays fast, has no side effects and never raises.
"""
import glob
import json
import os
import re
import sys

PROJECT_ROOT = os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', '..'))
LAUNCHER_LIST = os.path.join(os.environ.get('ProgramData') or 'C:\\ProgramData', 'Epic', 'UnrealEngineLauncher', 'LauncherInstalled.dat')
LAUNCHER_DEFAULT_ROOT = os.path.join(os.environ.get('ProgramFiles') or 'C:\\Program Files', 'Epic Games')
LEGACY_LAUNCHER_KEY = 'SOFTWARE\\EpicGames\\Unreal Engine'
SOURCE_BUILDS_KEY = 'Software\\Epic Games\\Unreal Engine\\Builds'
BUILD_VERSION_FILE = os.path.join('Engine', 'Build', 'Build.version')
VERSION_ASSOCIATION = re.compile(r'^\d+\.\d+$')

EXIT_FOUND = 0
EXIT_MISSING = 1
EXIT_UNKNOWN = 2


def find_uproject(root=PROJECT_ROOT):
	"""ORCH_UPROJECT, else the single *.uproject in `root`; '' when there is none or more than one."""
	override = os.environ.get('ORCH_UPROJECT')
	if override:
		return os.path.abspath(os.path.join(root, override))
	found = glob.glob(os.path.join(glob.escape(root), '*.uproject'))
	return os.path.abspath(found[0]) if len(found) == 1 else ''


def read_json(path):
	with open(path, encoding='utf-8-sig') as f:
		return json.load(f)


def engine_version(folder):
	"""('5.6', '5.6.1') from the folder's Build.version, or None when it holds no engine."""
	try:
		data = read_json(os.path.join(folder, BUILD_VERSION_FILE))
		major, minor = int(data['MajorVersion']), int(data['MinorVersion'])
		return '%d.%d' % (major, minor), '%d.%d.%d' % (major, minor, int(data.get('PatchVersion') or 0))
	except (OSError, ValueError, KeyError, TypeError, AttributeError):
		return None


def registry_value(hive, key, name):
	try:
		import winreg
		with winreg.OpenKey(getattr(winreg, hive), key) as handle:
			return winreg.QueryValueEx(handle, name)[0]
	except (ImportError, OSError, AttributeError):
		return None


def launcher_installs():
	"""[(app name, folder)] from the Launcher's own list, e.g. ('UE_5.6', 'C:\\Program Files\\Epic Games\\UE_5.6')."""
	try:
		installs = read_json(LAUNCHER_LIST).get('InstallationList') or []
	except (OSError, ValueError, AttributeError):
		return []
	return [(entry.get('AppName') or '', entry['InstallLocation']) for entry in installs
		if isinstance(entry, dict) and entry.get('InstallLocation')]


def registrations(association):
	"""(where it is registered, folder) in the order the engine looks."""
	found = []
	if VERSION_ASSOCIATION.match(association):
		found += [('the Epic Games Launcher', folder) for name, folder in launcher_installs() if name == 'UE_' + association]
		legacy = registry_value('HKEY_LOCAL_MACHINE', LEGACY_LAUNCHER_KEY + '\\' + association, 'InstalledDirectory')
		if legacy:
			found.append(('the old launcher registry key', legacy))
	build = registry_value('HKEY_CURRENT_USER', SOURCE_BUILDS_KEY, association)
	if build:
		found.append(('the source builds registry key', build))
	return found


def locate(association):
	"""-> ((folder, source, full version) or None, [why each registration that names it was refused])."""
	is_version = bool(VERSION_ASSOCIATION.match(association))
	candidates = registrations(association)
	if is_version:
		candidates.append(('the Launcher default folder', os.path.join(LAUNCHER_DEFAULT_ROOT, 'UE_' + association)))
	wrong, seen = [], set()
	for source, folder in candidates:
		key = os.path.normcase(os.path.normpath(folder))
		if key in seen:
			continue
		seen.add(key)
		version = engine_version(folder)
		if version and (not is_version or version[0] == association):
			return (folder, source, version[1]), wrong
		if source != 'the Launcher default folder':
			wrong.append('%s lists it at %s, which holds %s' % (source, folder, 'Unreal Engine ' + version[1] if version else 'no engine'))
	return None, wrong


def association_of(project_file=None):
	"""The project's EngineAssociation, or '' when it cannot be read."""
	project_file = project_file or find_uproject()
	try:
		association = read_json(project_file).get('EngineAssociation') or ''
	except (OSError, ValueError, AttributeError, TypeError):
		return ''
	return association.strip() if isinstance(association, str) else ''


def ue_root():
	"""UE_ROOT when it holds an engine, else None."""
	root = os.environ.get('UE_ROOT') or ''
	return root if root and engine_version(root) else None


def engine_root(project_file=None):
	"""The engine folder (the one holding Engine/) the project asks for, as this machine reaches it, or None. Tools that start
	the editor, UBT or remote execution take the engine from here, so an engine upgrade needs no edit to them."""
	override = ue_root()
	if override:
		return override
	association = association_of(project_file)
	if not association or os.name != 'nt':
		return None
	found, _ = locate(association)
	return found[0] if found else None


def installed_roots():
	"""Every engine the Launcher or the old launcher key lists, for a tool that can use any of them."""
	roots = [folder for _, folder in launcher_installs()]
	try:
		import winreg
		with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, LEGACY_LAUNCHER_KEY) as installs:
			index = 0
			while True:
				try:
					version = winreg.EnumKey(installs, index)
				except OSError:
					break
				folder = registry_value('HKEY_LOCAL_MACHINE', LEGACY_LAUNCHER_KEY + '\\' + version, 'InstalledDirectory')
				if folder:
					roots.append(folder)
				index += 1
	except (ImportError, OSError):
		pass
	found, seen = [], set()
	for root in roots:
		key = os.path.normcase(os.path.normpath(root))
		if key not in seen and engine_version(root):
			seen.add(key)
			found.append(root)
	return found


def check(project_file=None):
	"""-> (exit code, one line to print)."""
	project_file = project_file or find_uproject()
	if not project_file:
		return EXIT_UNKNOWN, 'Engine check skipped: no single *.uproject in %s and no ORCH_UPROJECT.' % PROJECT_ROOT
	name = os.path.basename(project_file)
	try:
		association = read_json(project_file).get('EngineAssociation') or ''
	except (OSError, ValueError, AttributeError) as exc:
		return EXIT_UNKNOWN, 'Engine check skipped: cannot read %s (%s).' % (project_file, exc)
	association = association.strip() if isinstance(association, str) else ''
	if not association:
		return EXIT_UNKNOWN, 'Engine check skipped: %s names no EngineAssociation.' % name
	override = ue_root()
	if override:
		version = engine_version(override)
		mismatch = VERSION_ASSOCIATION.match(association) and version[0] != association
		return EXIT_FOUND, 'Engine OK: %s needs %s; UE_ROOT overrides it with Unreal Engine %s at %s%s.' % (name, association, version[1],
			override, ' (another version: UE_ROOT wins)' if mismatch else '')
	if os.name != 'nt':
		return EXIT_UNKNOWN, 'Engine check skipped: it reads the Windows engine registrations only; set UE_ROOT.'
	is_version = bool(VERSION_ASSOCIATION.match(association))
	found, wrong = locate(association)
	if found:
		return EXIT_FOUND, 'Engine OK: %s needs %s; Unreal Engine %s is at %s (%s).' % (name, association, found[2], found[0], found[1])
	detail = ' (%s)' % '; '.join(wrong) if wrong else ''
	if is_version:
		return EXIT_MISSING, ('ENGINE CHECK: %s needs Unreal Engine %s and this machine does not have it%s. Tell the user before '
			'any build, editor launch or asset save: install %s from the Epic Games Launcher (Library > Engine Versions > +) or set '
			'UE_ROOT to it, close any editor of the old version, then rebuild.' % (name, association, detail, association))
	return EXIT_MISSING, ('ENGINE CHECK: %s needs the source engine build registered as %s and this machine has none under '
		'HKCU\\%s%s. Tell the user before any build or editor launch; register the build (its Setup or UnrealVersionSelector) '
		'or set UE_ROOT. A local change to the project\'s EngineAssociation is the usual cause.' % (name, association, SOURCE_BUILDS_KEY, detail))


def main(argv=None):
	argv = sys.argv[1:] if argv is None else argv
	code, line = check(os.path.abspath(argv[0]) if argv else None)
	print(line)
	return code


if __name__ == '__main__':
	sys.exit(main())
