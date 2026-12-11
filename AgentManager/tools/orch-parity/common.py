"""Shared helpers for the orch.py / orch.exe parity harness (stdlib only, Windows)."""
import ctypes
import glob
import json
import msvcrt
import os
import sys
from ctypes import wintypes as wt

HERE = os.path.dirname(os.path.abspath(__file__))
OUT_DIR = os.path.join(HERE, 'out')
AGENT_MANAGER = os.path.abspath(os.path.join(HERE, '..', '..'))
PROJECT = os.environ.get('ORCH_PARITY_PROJECT') or os.path.abspath(os.path.join(AGENT_MANAGER, '..'))
ORCH_DIR = os.environ.get('ORCH_PARITY_ORCH_DIR') or os.path.join(PROJECT, '.claude', 'scripts', 'orch')
ORCH_PY = os.path.join(ORCH_DIR, 'orch.py')
LIVE_STATE = os.path.join(PROJECT, 'Saved', 'Orchestration')
UPROJECT = os.environ.get('ORCH_PARITY_UPROJECT') or 'MyGame.uproject'
# Names either implementation reads from the environment; the harness sets its own and drops whatever the shell had.
DROPPED_ENV = ('ORCH_OWNER', 'ORCH_STATE', 'ORCH_SANDBOX', 'ORCH_SHADOW', 'ORCH_DEPLOY_PATTERN', 'UE_ROOT')
PUBLISHED_EXE = os.path.join(AGENT_MANAGER, 'Orch', 'publish', 'orch.exe')

_k32 = ctypes.WinDLL('kernel32', use_last_error=True)
_k32.CreateFileW.restype = wt.HANDLE
_k32.CreateFileW.argtypes = [wt.LPCWSTR, wt.DWORD, wt.DWORD, ctypes.c_void_p, wt.DWORD, wt.DWORD, wt.HANDLE]
_k32.CreateJobObjectW.restype = wt.HANDLE
_k32.CreateJobObjectW.argtypes = [ctypes.c_void_p, wt.LPCWSTR]
_k32.SetInformationJobObject.argtypes = [wt.HANDLE, ctypes.c_int, ctypes.c_void_p, wt.DWORD]
_k32.AssignProcessToJobObject.argtypes = [wt.HANDLE, wt.HANDLE]
_k32.GetCurrentProcess.restype = wt.HANDLE

GENERIC_READ = 0x80000000
FILE_SHARE_ALL = 0x1 | 0x2 | 0x4
OPEN_EXISTING = 3
INVALID_HANDLE = ctypes.c_void_p(-1).value


def safe_console():
	"""A console in cp1252 (any shell without PYTHONIOENCODING) must not crash a report on a command containing an arrow."""
	for stream in (sys.stdout, sys.stderr):
		try:
			stream.reconfigure(errors='backslashreplace')
		except (AttributeError, ValueError):
			pass


def ensure_out():
	os.makedirs(OUT_DIR, exist_ok=True)
	return OUT_DIR


def open_shared(path, buffering=1 << 20):
	"""Read-only open that shares read, write and delete, so an agent appending to (or rotating) the file is never blocked."""
	handle = _k32.CreateFileW(path, GENERIC_READ, FILE_SHARE_ALL, None, OPEN_EXISTING, 0, None)
	if not handle or handle == INVALID_HANDLE:
		raise OSError(ctypes.get_last_error(), 'CreateFileW failed', path)
	try:
		fd = msvcrt.open_osfhandle(handle, os.O_RDONLY | os.O_BINARY)
	except OSError:
		ctypes.windll.kernel32.CloseHandle(handle)
		raise
	return os.fdopen(fd, 'rb', buffering=buffering)


def same_path(a, b):
	return os.path.normcase(os.path.abspath(a)).rstrip('\\/') == os.path.normcase(os.path.abspath(b)).rstrip('\\/')


def assert_not_live(state_dir):
	if same_path(state_dir, LIVE_STATE) or os.path.normcase(os.path.abspath(state_dir)).startswith(os.path.normcase(LIVE_STATE)):
		raise SystemExit('refusing to use the live orchestrator state dir: %s' % state_dir)


def import_orch(state_dir):
	"""Import orch.py as a module the way tests/orch_test.py does: state and daemon switches set before the import."""
	assert_not_live(state_dir)
	os.makedirs(state_dir, exist_ok=True)
	for name in DROPPED_ENV:
		os.environ.pop(name, None)
	os.environ['ORCH_STATE'] = state_dir
	os.environ['ORCH_NO_DAEMON'] = '1'
	os.environ['ORCH_UPROJECT'] = UPROJECT
	sys.dont_write_bytecode = True
	if ORCH_DIR not in sys.path:
		sys.path.insert(0, ORCH_DIR)
	import orch
	if not same_path(orch.STATE_DIR, state_dir):
		raise SystemExit('orch.py picked state dir %s, expected %s' % (orch.STATE_DIR, state_dir))
	return orch


def find_exe(explicit=None):
	"""-> (path or None, note). The published AOT exe first; otherwise the newest dev build, so the harness runs against
	whatever the port has so far."""
	if explicit:
		return (explicit, 'given') if os.path.isfile(explicit) else (None, 'given exe %s does not exist' % explicit)
	if os.path.isfile(PUBLISHED_EXE):
		return PUBLISHED_EXE, 'published'
	builds = glob.glob(os.path.join(AGENT_MANAGER, 'Orch', 'bin', '*', '*', 'orch.exe'))
	if builds:
		newest = max(builds, key=os.path.getmtime)
		return newest, 'dev build (no %s yet)' % PUBLISHED_EXE
	return None, 'no orch.exe: neither %s nor a build under Orch\\bin' % PUBLISHED_EXE


class _BasicLimits(ctypes.Structure):
	_fields_ = [('PerProcessUserTimeLimit', ctypes.c_int64), ('PerJobUserTimeLimit', ctypes.c_int64), ('LimitFlags', wt.DWORD),
		('MinimumWorkingSetSize', ctypes.c_size_t), ('MaximumWorkingSetSize', ctypes.c_size_t), ('ActiveProcessLimit', wt.DWORD),
		('Affinity', ctypes.c_size_t), ('PriorityClass', wt.DWORD), ('SchedulingClass', wt.DWORD)]


class _IoCounters(ctypes.Structure):
	_fields_ = [(n, ctypes.c_ulonglong) for n in ('ReadOps', 'WriteOps', 'OtherOps', 'ReadBytes', 'WriteBytes', 'OtherBytes')]


class _ExtendedLimits(ctypes.Structure):
	_fields_ = [('BasicLimitInformation', _BasicLimits), ('IoInfo', _IoCounters), ('ProcessMemoryLimit', ctypes.c_size_t),
		('JobMemoryLimit', ctypes.c_size_t), ('PeakProcessMemoryUsed', ctypes.c_size_t), ('PeakJobMemoryUsed', ctypes.c_size_t)]


_JOB = []


def contain_children():
	"""Put this process in a kill-on-close job without breakaway, so every process the harness starts (and anything
	they start, a daemon included) dies when the harness exits, however it exits. -> True if contained."""
	job = _k32.CreateJobObjectW(None, None)
	if not job:
		return False
	info = _ExtendedLimits()
	info.BasicLimitInformation.LimitFlags = 0x2000  # JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
	if not _k32.SetInformationJobObject(job, 9, ctypes.byref(info), ctypes.sizeof(info)):
		return False
	if not _k32.AssignProcessToJobObject(job, _k32.GetCurrentProcess()):
		return False
	_JOB.append(job)
	return True


def write_jsonl(path, rows):
	with open(path, 'w', encoding='utf-8', newline='\n') as f:
		for r in rows:
			f.write(json.dumps(r, ensure_ascii=False, sort_keys=True) + '\n')
