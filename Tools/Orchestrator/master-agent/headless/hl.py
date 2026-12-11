"""Headless parallel test driver: a -nullrhi editor from the project folder, running an unchanged PIE harness beside the main editor.

Hold an Editor or PIE grant for anything that starts an editor or a harness (orchestration.md). Slots: main, 1, 2, 3.

    python hl.py start 1 [--map /Game/...]        launch slot 1, hidden; waits until it answers and prints the start-up time
    python hl.py run main,1 SUITE --reps 3        the suite in those slots at once, repeated; one line per run
    python hl.py q 1 "print(1)"                   run Python in a slot
    python hl.py exec 1 "t.MaxFPS 60"             run a console command in a slot
    python hl.py stop 1 [--kill] | stop all       quit (or kill) a slot and its watchdog
    python hl.py hash save NAME | hash diff NAME  user settings: hash, then compare
    python hl.py changed EPOCH                    files in the main project changed since then
    python hl.py handles 1                        content files the slot holds open, and which would refuse a save
    python hl.py summary [FILE]                   every run so far, as a table

Everything a slot writes goes under Saved/Orchestration/Headless/u<slot> (-UserDir), so its Saved, Intermediate, logs and config
never touch the project's. Results: Saved/Orchestration/Headless/results.jsonl, load.csv.

The project is the single *.uproject in the project root, or ORCH_UPROJECT; the engine comes from engine_check.py. Suites are the
project's own PIE harnesses, listed in headless/suites.json (or the file ORCH_HEADLESS_SUITES names):

    {"map": "/Game/Maps/Test",                       default map for `start`; without one the editor opens its own
     "setup": ["t.MaxFPS 60"],                       console commands every slot runs once it answers
     "seed": ["Tools/Tests/report.py"],              project files copied into each slot's folder (a report that finds Saved from its own path)
     "editor_args": [],                              extra editor arguments
     "suites": {"smoke": {"script": "Tools/Tests/pie_smoke.py", "args": {"mode": "x"}, "marker": "Tests/done.txt",
                          "result": "Tests/result.json", "kind": "checks", "timeout": 270}}}

`marker` and `result` are relative to the slot's Saved folder and may name args as %(name)s. A suite's `kind` says how its
result is read: `checks` (a "checks" list of {name or check, ok or pass, detail}), `report` (its `report` script, run from the
slot's seeded copy, prints PASS and FAIL lines) or `exists` (the marker alone).
"""
import argparse
import csv
import ctypes
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from ctypes import wintypes

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.abspath(os.path.join(HERE, '..', '..', '..', '..'))
sys.path.insert(0, os.path.join(ROOT, 'Tools', 'Orchestrator', 'tools'))
from ue_python import lane_refusal, rex  # noqa: E402
import engine_check  # noqa: E402

WORK = os.path.join(ROOT, 'Saved', 'Orchestration', 'Headless')
STATE = os.path.join(WORK, 'state.json')
RESULTS = os.path.join(WORK, 'results.jsonl')
UPROJECT = engine_check.find_uproject(ROOT)
PROJECT_NAME = os.path.splitext(os.path.basename(UPROJECT))[0] if UPROJECT else ''
EDITOR = os.path.join(engine_check.engine_root(UPROJECT or None) or '', 'Engine', 'Binaries', 'Win64', 'UnrealEditor.exe')
SUITES_PATH = os.environ.get('ORCH_HEADLESS_SUITES') or os.path.join(HERE, 'suites.json')
FPS_METER = os.path.join(HERE, 'fps_meter.py')
WATCHDOG_MINUTES = 25
STOP_WAIT_SECONDS = 120
CREATE_NO_WINDOW = 0x08000000
DETACHED = 0x00000008 | 0x00000200 | CREATE_NO_WINDOW
BREAKAWAY = 0x01000000

SLOTS = {
    'main': {'group': ('239.0.0.1', 6766), 'cmd': 6800},
    '1': {'group': ('239.0.0.11', 6811), 'cmd': 6812, 'pie': 17811},
    '2': {'group': ('239.0.0.12', 6821), 'cmd': 6822, 'pie': 17821},
    '3': {'group': ('239.0.0.13', 6831), 'cmd': 6832, 'pie': 17831},
}



def load_config():
    try:
        with open(SUITES_PATH, encoding='utf-8-sig') as handle:
            config = json.load(handle)
    except (OSError, ValueError):
        config = {}
    return config if isinstance(config, dict) else {}


CONFIG = load_config()
SUITES = CONFIG.get('suites') or {}
DEFAULT_MAP = CONFIG.get('map') or ''


# ---------------------------------------------------------------- process and machine facts

class FILETIME(ctypes.Structure):
    _fields_ = [('lo', wintypes.DWORD), ('hi', wintypes.DWORD)]

    def value(self):
        return (self.hi << 32 | self.lo) / 1e7


class MEMORYSTATUSEX(ctypes.Structure):
    _fields_ = [('dwLength', wintypes.DWORD), ('dwMemoryLoad', wintypes.DWORD), ('ullTotalPhys', ctypes.c_ulonglong),
                ('ullAvailPhys', ctypes.c_ulonglong), ('ullTotalPageFile', ctypes.c_ulonglong), ('ullAvailPageFile', ctypes.c_ulonglong),
                ('ullTotalVirtual', ctypes.c_ulonglong), ('ullAvailVirtual', ctypes.c_ulonglong), ('ullExtended', ctypes.c_ulonglong)]


class PMC(ctypes.Structure):
    _fields_ = [('cb', wintypes.DWORD), ('PageFaultCount', wintypes.DWORD), ('PeakWorkingSetSize', ctypes.c_size_t),
                ('WorkingSetSize', ctypes.c_size_t), ('QuotaPeakPagedPoolUsage', ctypes.c_size_t), ('QuotaPagedPoolUsage', ctypes.c_size_t),
                ('QuotaPeakNonPagedPoolUsage', ctypes.c_size_t), ('QuotaNonPagedPoolUsage', ctypes.c_size_t),
                ('PagefileUsage', ctypes.c_size_t), ('PeakPagefileUsage', ctypes.c_size_t), ('PrivateUsage', ctypes.c_size_t)]


kernel32 = ctypes.WinDLL('kernel32', use_last_error=True)
psapi = ctypes.WinDLL('psapi', use_last_error=True)
kernel32.OpenProcess.restype = wintypes.HANDLE
kernel32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
kernel32.GetProcessTimes.argtypes = [wintypes.HANDLE] + [ctypes.POINTER(FILETIME)] * 4
kernel32.GetExitCodeProcess.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD)]
psapi.GetProcessMemoryInfo.argtypes = [wintypes.HANDLE, ctypes.POINTER(PMC), wintypes.DWORD]
PROCESS_QUERY_LIMITED = 0x1000
STILL_ACTIVE = 259


def proc_alive(pid):
    handle = kernel32.OpenProcess(PROCESS_QUERY_LIMITED, False, pid)
    if not handle:
        return False
    code = wintypes.DWORD()
    ok = kernel32.GetExitCodeProcess(handle, ctypes.byref(code))
    kernel32.CloseHandle(handle)
    return bool(ok) and code.value == STILL_ACTIVE


def proc_usage(pid):
    handle = kernel32.OpenProcess(PROCESS_QUERY_LIMITED, False, pid)
    if not handle:
        return None
    try:
        created, exited, kern, user = FILETIME(), FILETIME(), FILETIME(), FILETIME()
        kernel32.GetProcessTimes(handle, ctypes.byref(created), ctypes.byref(exited), ctypes.byref(kern), ctypes.byref(user))
        counters = PMC()
        counters.cb = ctypes.sizeof(PMC)
        psapi.GetProcessMemoryInfo(handle, ctypes.byref(counters), counters.cb)
        return kern.value() + user.value(), counters.PrivateUsage / 2**30
    finally:
        kernel32.CloseHandle(handle)


def system_times():
    idle, kern, user = FILETIME(), FILETIME(), FILETIME()
    kernel32.GetSystemTimes(ctypes.byref(idle), ctypes.byref(kern), ctypes.byref(user))
    return idle.value(), kern.value() + user.value()


def ram_available_gb():
    status = MEMORYSTATUSEX()
    status.dwLength = ctypes.sizeof(MEMORYSTATUSEX)
    kernel32.GlobalMemoryStatusEx(ctypes.byref(status))
    return status.ullAvailPhys / 2**30


def gpu_now():
    try:
        out = subprocess.run(['nvidia-smi', '--query-gpu=utilization.gpu,memory.used', '--format=csv,noheader,nounits'], capture_output=True,
                             text=True, timeout=5, creationflags=CREATE_NO_WINDOW).stdout
        util, used = out.strip().split(',')
        return float(util), float(used) / 1024.0
    except Exception:
        return None, None


def editor_processes():
    out = subprocess.run(['powershell', '-NoProfile', '-Command',
                          "Get-CimInstance Win32_Process -Filter \"Name='UnrealEditor.exe' or Name='UnrealEditor-Cmd.exe'\" | ForEach-Object { '{0}|{1}' -f $_.ProcessId,$_.CommandLine }"],
                         capture_output=True, text=True, timeout=30, creationflags=CREATE_NO_WINDOW).stdout
    rows = []
    for line in out.splitlines():
        pid, _, cmd = line.partition('|')
        if pid.strip().isdigit():
            rows.append((int(pid), cmd))
    return rows


def main_editor_pid():
    for pid, cmd in editor_processes():
        if PROJECT_NAME and PROJECT_NAME.lower() + '.uproject' in cmd.lower() and '-nullrhi' not in cmd.lower() and '-game' not in cmd.lower() and '-server' not in cmd.lower():
            return pid
    return 0


class Sampler(threading.Thread):
    """One row a second: whole-machine CPU, GPU, VRAM, free RAM, and each slot's CPU (in cores) and private bytes."""

    def __init__(self, pids, label):
        super().__init__(daemon=True)
        self.pids = pids
        self.label = label
        self.rows = []
        self.halt = threading.Event()

    def run(self):
        last_idle, last_total = system_times()
        last = {name: proc_usage(pid) for name, pid in self.pids.items()}
        last_t = time.time()
        while not self.halt.wait(1.0):
            t = time.time()
            idle, total = system_times()
            cpu = 100.0 * (1.0 - (idle - last_idle) / max(total - last_total, 1e-6))
            last_idle, last_total = idle, total
            util, vram = gpu_now()
            row = {'t': round(t, 1), 'cpu': round(cpu, 1), 'gpu': util, 'vram': vram, 'ram_free': round(ram_available_gb(), 2)}
            for name, pid in self.pids.items():
                usage = proc_usage(pid)
                if usage and last.get(name):
                    row[name + '_cores'] = round((usage[0] - last[name][0]) / max(t - last_t, 1e-3), 2)
                    row[name + '_gb'] = round(usage[1], 2)
                last[name] = usage
            last_t = t
            self.rows.append(row)

    def stop_and_summarize(self):
        self.halt.set()
        self.join(5)
        path = os.path.join(WORK, 'load.csv')
        keys = sorted({k for r in self.rows for k in r})
        fresh = not os.path.exists(path)
        with open(path, 'a', newline='') as handle:
            writer = csv.writer(handle)
            for row in self.rows:
                writer.writerow([self.label] + ['%s=%s' % (k, row.get(k)) for k in keys])
        if not self.rows:
            return {}
        out = {}
        for key in keys:
            if key == 't':
                continue
            values = [r[key] for r in self.rows if r.get(key) is not None]
            if values:
                out[key] = {'mean': round(sum(values) / len(values), 2), 'max': round(max(values), 2), 'min': round(min(values), 2)}
        return out


# ---------------------------------------------------------------- talking to an editor

def connect(slot, timeout=20.0):
    info = SLOTS[slot]
    config = rex.RemoteExecutionConfig()
    config.multicast_group_endpoint = info['group']
    config.command_endpoint = ('127.0.0.1', info['cmd'])
    conn = rex.RemoteExecution(config)
    conn.start()
    deadline = time.time() + timeout
    target = os.path.normcase(ROOT)
    node = None
    while time.time() < deadline and node is None:
        for candidate in conn.remote_nodes:
            root = candidate.get('project_root') or ''
            if root and os.path.normcase(os.path.abspath(root)) == target:
                node = candidate
        if node is None:
            time.sleep(0.25)
    if node is None:
        conn.stop()
        raise RuntimeError('slot %s did not answer in %.0f s' % (slot, timeout))
    conn.open_command_connection(node['node_id'])
    conn._command_connection._command_channel_socket.settimeout(600.0)
    return conn


def exec_code(conn, code):
    return conn.run_command(code, unattended=True, exec_mode=rex.MODE_EXEC_FILE, raise_on_failure=False)


def exec_file(conn, path, args):
    with open(path, encoding='utf-8') as handle:
        body = handle.read()
    fd, staged = tempfile.mkstemp(suffix='.py', prefix='hl_')
    try:
        with os.fdopen(fd, 'w', encoding='utf-8') as out:
            out.write('ARGS = %r\n' % (dict(args),) + body)
        return conn.run_command(staged, unattended=True, exec_mode=rex.MODE_EXEC_FILE, raise_on_failure=False)
    finally:
        try:
            os.unlink(staged)
        except OSError:
            pass


def query(slot, code):
    conn = connect(slot)
    try:
        result = exec_code(conn, code)
    finally:
        conn.stop()
    text = ''.join(line.get('output', '') for line in result.get('output') or [])
    return bool(result.get('success')), text, result.get('result')


def wait_idle(slot, timeout=45.0):
    deadline = time.time() + timeout
    while time.time() < deadline:
        ok, text, _ = query(slot, "import unreal\nprint('HLPIE=%d' % len(unreal.EditorLevelLibrary.get_pie_worlds(True)))")
        if ok and 'HLPIE=0' in text:
            return True
        time.sleep(1.0)
    return False


# ---------------------------------------------------------------- slots

def load_state():
    if os.path.exists(STATE):
        with open(STATE) as handle:
            return json.load(handle)
    return {}


def save_state(state):
    os.makedirs(WORK, exist_ok=True)
    with open(STATE, 'w') as handle:
        json.dump(state, handle, indent=1)


def user_dir(slot):
    return os.path.join(WORK, 'u' + slot)


def saved_dir(slot):
    return os.path.join(ROOT, 'Saved') if slot == 'main' else os.path.join(user_dir(slot), 'Saved')


def slot_pid(slot):
    if slot == 'main':
        return main_editor_pid()
    return load_state().get(slot, {}).get('pid', 0)


def seed(slot):
    """Only what the editor reads as its per-user state; never content. The registry cache saves a full asset scan at start-up."""
    user = user_dir(slot)
    config = os.path.join(user, 'Saved', 'Config', 'WindowsEditor')
    os.makedirs(config, exist_ok=True)
    source = os.path.join(ROOT, 'Saved', 'Config', 'WindowsEditor')
    for name in os.listdir(source):
        if name.endswith('.ini') and name != 'SourceControlSettings.ini':
            shutil.copyfile(os.path.join(source, name), os.path.join(config, name))
    settings = os.path.join(config, 'EditorPerProjectUserSettings.ini')
    with open(settings, encoding='utf-8', errors='replace') as handle:
        text = handle.read()
    with open(settings, 'w', encoding='utf-8') as handle:
        handle.write(re.sub(r'(?m)^ServerPort=\d+', 'ServerPort=%d' % SLOTS[slot]['pie'], text))
    group = SLOTS[slot]['group']
    with open(os.path.join(config, 'Engine.ini'), 'a', encoding='utf-8') as handle:
        handle.write('\n[/Script/PythonScriptPlugin.PythonScriptPluginSettings]\nbRemoteExecution=True\n'
                     'RemoteExecutionMulticastGroupEndpoint=%s:%d\nRemoteExecutionMulticastBindAddress=127.0.0.1\n' % group)
    saves = os.path.join(ROOT, 'Saved', 'SaveGames')
    if os.path.isdir(saves):
        shutil.copytree(saves, os.path.join(user, 'Saved', 'SaveGames'), dirs_exist_ok=True)
    cache = os.path.join(ROOT, 'Intermediate', 'CachedAssetRegistry')
    target = os.path.join(user, 'Intermediate', 'CachedAssetRegistry')
    if os.path.isdir(cache) and not os.path.isdir(target):
        shutil.copytree(cache, target)
    discovery = os.path.join(ROOT, 'Intermediate', 'CachedAssetRegistryDiscovery.bin')
    if os.path.exists(discovery):
        shutil.copyfile(discovery, os.path.join(user, 'Intermediate', 'CachedAssetRegistryDiscovery.bin'))
    # A report script that finds Saved and its log from its own path reads this slot's from a copy here.
    for relative in CONFIG.get('seed') or []:
        target = os.path.join(user, relative)
        os.makedirs(os.path.dirname(target), exist_ok=True)
        shutil.copyfile(os.path.join(ROOT, relative), target)


def command_line(slot, game_map):
    pie = SLOTS[slot]['pie']
    return [EDITOR, UPROJECT] + ([game_map] if game_map else []) + ['-nullrhi', '-unattended', '-NoLiveCoding', '-nosplash', '-nopause', '-Multiprocess', '-nowrite',
            '-UserDir=%s' % user_dir(slot).replace('\\', '/'), '-SCCProvider=None', '-noliveupdate',
            '-DisablePlugins=AgentOrchestrator',
            '-ini:EditorPerProjectUserSettings:[/Script/UnrealEd.LevelEditorPlaySettings]:ServerPort=%d' % pie,
            '-ini:EditorPerProjectUserSettings:[/Script/ModelContextProtocol.ModelContextProtocolSettings]:bAutoStartServer=False'] + list(
                CONFIG.get('editor_args') or [])


def listening(pid):
    out = subprocess.run(['netstat', '-ano'], capture_output=True, text=True, timeout=30, creationflags=CREATE_NO_WINDOW).stdout
    ports = []
    for line in out.splitlines():
        parts = line.split()
        if len(parts) >= 4 and parts[-1] == str(pid) and (parts[0] == 'UDP' or (parts[0] == 'TCP' and parts[3] == 'LISTENING')):
            ports.append('%s %s' % (parts[0], parts[1]))
    return sorted(set(ports))


def cmd_start(opts):
    slot = opts.slot
    state = load_state()
    if slot in state and proc_alive(state[slot]['pid']):
        print('slot %s already running, pid %d' % (slot, state[slot]['pid']))
        return 0
    t0 = time.time()
    seed(slot)
    seed_seconds = time.time() - t0
    args = command_line(slot, opts.map)
    t0 = time.time()
    proc = subprocess.Popen(args, cwd=ROOT, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                            creationflags=DETACHED | BREAKAWAY)
    state[slot] = {'pid': proc.pid, 'started': t0, 'cmd': args}
    watchdog = subprocess.Popen([sys.executable, os.path.abspath(__file__), 'watchdog', str(proc.pid), str(WATCHDOG_MINUTES)], cwd=WORK,
                                stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, creationflags=DETACHED | BREAKAWAY)
    state[slot]['watchdog'] = watchdog.pid
    save_state(state)
    print('slot %s pid %d, seeded in %.1f s' % (slot, proc.pid, seed_seconds))
    deadline = t0 + opts.timeout
    answered = None
    while time.time() < deadline:
        if not proc_alive(proc.pid):
            print('STARTUP FAILED: process gone after %.1f s; log %s' % (time.time() - t0, os.path.join(saved_dir(slot), 'Logs', PROJECT_NAME + '.log')))
            return 2
        try:
            conn = connect(slot, 3.0)
            conn.stop()
            answered = time.time() - t0
            break
        except Exception:
            pass
    if answered is None:
        print('STARTUP FAILED: no answer in %d s' % opts.timeout)
        return 3
    probe = ("import json, unreal as u\n"
             "play = u.find_object(None, '/Script/UnrealEd.Default__LevelEditorPlaySettings')\n"
             "w = u.EditorLevelLibrary.get_editor_world()\n"
             "print('HLINFO ' + json.dumps({'saved': u.Paths.project_saved_dir(), 'intermediate': u.Paths.project_intermediate_dir(),\n"
             " 'map': w.get_outer().get_path_name() if w else '', 'port': u.ToolsetLibrary.get_object_properties(play, ['ServerPort']),\n"
             " 'registry_loading': u.AssetRegistryHelpers.get_asset_registry().is_loading_assets()}))\n")
    ok, text, _ = query(slot, probe)
    print('slot %s answers at %.1f s' % (slot, answered))
    print(text.strip())
    # The GPU no longer limits it; held at 60 so it spends no more CPU than a game does and physics steps as usual. Nothing
    # renders, so a game system that skips unseen actors (an animation budget) needs its off switch in the config's setup.
    for line in ['t.MaxFPS 60'] + list(CONFIG.get('setup') or []):
        query(slot, "import unreal\nunreal.SystemLibrary.execute_console_command(None, %r)" % line)
    log = os.path.join(saved_dir(slot), 'Logs', PROJECT_NAME + '.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as handle:
            for line in handle:
                if re.search(r'\(Engine Initialization\) Total time|AssetRegistryGather time|Premade AssetRegistry|Fatal|Error: Unable|DLSS|Running engine for game', line):
                    print('  log: ' + line.strip()[:170])
    print('  ports: ' + ', '.join(listening(proc.pid)))
    usage = proc_usage(proc.pid)
    print('  private %.1f GB, machine free RAM %.1f GB' % (usage[1], ram_available_gb()))
    return 0


def still_listed(pid):
    """A quitting editor can read as exited to GetExitCodeProcess and stay in the process list for over a minute: measured."""
    return any(p == pid for p, _ in editor_processes())


def kill_tree(pid):
    subprocess.run(['taskkill', '/T', '/F', '/PID', str(pid)], capture_output=True, creationflags=CREATE_NO_WINDOW)


def cmd_stop(opts):
    state = load_state()
    names = [s for s in state if s in SLOTS] if opts.slot == 'all' else [opts.slot]
    code = 0
    for slot in names:
        info = state.get(slot)
        if not info:
            continue
        pid = info['pid']
        if proc_alive(pid):
            t0 = time.time()
            if not opts.kill:
                try:
                    query(slot, "import unreal\nunreal.SystemLibrary.quit_editor()")
                except Exception as error:
                    print('slot %s quit request: %s' % (slot, error))
                while still_listed(pid) and time.time() - t0 < STOP_WAIT_SECONDS:
                    time.sleep(1.0)
                print('slot %s %s after %.1f s' % (slot, 'still up' if still_listed(pid) else 'quit', time.time() - t0))
            if still_listed(pid):
                kill_tree(pid)
                time.sleep(1.0)
                print('slot %s killed, listed now: %s' % (slot, still_listed(pid)))
        watchdog = info.get('watchdog')
        if watchdog and proc_alive(watchdog):
            kill_tree(watchdog)
        state.pop(slot, None)
    save_state(state)
    left = [p for p, c in editor_processes() if '-nullrhi' in c.lower()]
    print('headless editors left: %s' % (left or 'none'))
    return 1 if left else code


def cmd_watchdog(opts):
    deadline = time.time() + opts.minutes * 60
    while time.time() < deadline:
        if not proc_alive(opts.pid):
            return 0
        time.sleep(5.0)
    if proc_alive(opts.pid):
        kill_tree(opts.pid)
    return 0


# ---------------------------------------------------------------- suites

def parse_result(slot, suite, spec, args):
    saved = saved_dir(slot)
    path = os.path.join(saved, spec['result'] % args if '%(' in spec.get('result', '') else spec.get('result', ''))
    row = {'passed': None, 'total': None, 'fails': [], 'extra': {}}
    kind = spec.get('kind') or 'checks'
    if kind == 'exists':
        row['total'] = row['passed'] = 1
        return row
    data = {}
    if kind != 'report' or spec.get('result'):
        if not os.path.exists(path):
            row['fails'].append('no result file')
            return row
        with open(path, encoding='utf-8', errors='replace') as handle:
            data = json.load(handle)
    if kind == 'checks':
        checks = data.get('checks') or []
        passed = [c for c in checks if c.get('ok', c.get('pass'))]
        row['total'] = len(checks)
        row['passed'] = len(passed)
        row['fails'] = ['%s (%s)' % (c.get('name') or c.get('check'), str(c.get('detail') or '')[:70]) for c in checks if c not in passed]
        row['extra'] = {'result': data.get('result'), 'error': (data.get('error') or '')[-200:]}
        if data.get('error'):
            row['fails'].append('harness error')
    elif kind == 'report':
        base = ROOT if slot == 'main' else user_dir(slot)
        out = subprocess.run([sys.executable, os.path.join(base, spec['report'])], capture_output=True, text=True, timeout=60,
                             creationflags=CREATE_NO_WINDOW)
        lines = out.stdout.splitlines()
        passes = [l for l in lines if l.startswith('PASS')]
        failed = [l for l in lines if l.startswith('FAIL')]
        row['total'] = len(passes) + len(failed)
        row['passed'] = len(passes)
        row['fails'] = [l[:150] for l in failed]
        row['extra'] = {'error': (data.get('error') or '')[-300:], 'report_err': out.stderr[-200:]}
    return row


def run_one(slot, suite, rep, overrides, out):
    spec = SUITES[suite]
    args = dict(spec.get('args') or {})
    args.update(overrides)
    script = spec['script'] if os.path.isabs(spec['script']) else os.path.join(ROOT, spec['script'])
    fps_path = os.path.join(WORK, 'fps', '%s_%s_%d_%d.json' % (slot, suite, rep, int(time.time())))
    os.makedirs(os.path.dirname(fps_path), exist_ok=True)
    marker = os.path.join(saved_dir(slot), spec['marker'] % args if '%(' in spec['marker'] else spec['marker'])
    t0 = time.time()
    row = {'slot': slot, 'suite': suite, 'rep': rep, 'at': round(t0, 1), 'args': args}
    conn = connect(slot)
    try:
        exec_file(conn, FPS_METER, {'out': fps_path})
        result = exec_file(conn, script, args)
    finally:
        conn.stop()
    if not result.get('success'):
        row.update({'wall': round(time.time() - t0, 1), 'passed': None, 'total': None,
                    'fails': ['script failed: %s' % str(result.get('result'))[-300:]], 'extra': {}})
        out.append(row)
        return
    timeout = spec.get('timeout', 300)
    deadline = t0 + timeout
    finished = False
    while time.time() < deadline:
        if os.path.exists(marker) and os.path.getmtime(marker) >= t0 - 1.0:
            finished = True
            break
        time.sleep(0.25)
    row['wall'] = round(time.time() - t0, 1)
    if not finished:
        row.update({'passed': None, 'total': None, 'fails': ['no marker in %d s' % timeout], 'extra': {}})
        out.append(row)
        return
    idle = wait_idle(slot)
    row.update(parse_result(slot, suite, spec, args))
    row['pie_ended'] = idle
    time.sleep(1.2)
    if os.path.exists(fps_path):
        with open(fps_path) as handle:
            row['fps'] = json.load(handle)
    out.append(row)


def cmd_run(opts):
    if opts.suite not in SUITES:
        print('NO SUITE %s: %s lists %s' % (opts.suite, SUITES_PATH, ', '.join(sorted(SUITES)) or 'none'))
        return 2
    slots = opts.slots.split(',')
    overrides = dict(pair.split('=', 1) for pair in opts.set)
    pids = {s: slot_pid(s) for s in slots}
    code = 0
    for rep in range(1, opts.reps + 1):
        rows = []
        label = '%s %s rep %d' % (opts.slots, opts.suite, rep)
        sampler = Sampler(pids, label)
        sampler.start()
        threads = []
        for slot in slots:
            args = dict(overrides)
            threads.append(threading.Thread(target=run_one, args=(slot, opts.suite, rep, args, rows)))
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join()
        load = sampler.stop_and_summarize()
        rows.sort(key=lambda r: r['slot'])
        for row in rows:
            row['label'] = opts.label or ''
            row['together'] = slots
            row['load'] = load
            with open(RESULTS, 'a', encoding='utf-8') as handle:
                handle.write(json.dumps(row) + '\n')
            print_row(row)
            if row.get('passed') is None or row.get('passed') != row.get('total'):
                code = 1
        print_load(load, slots)
    return code


def print_load(load, slots):
    if not load:
        return
    pieces = ['cpu mean %.0f max %.0f' % (load['cpu']['mean'], load['cpu']['max'])] if 'cpu' in load else []
    if 'gpu' in load:
        pieces.append('gpu mean %.0f max %.0f' % (load['gpu']['mean'], load['gpu']['max']))
    if 'vram' in load:
        pieces.append('vram max %.1f GB' % load['vram']['max'])
    if 'ram_free' in load:
        pieces.append('free RAM min %.1f GB' % load['ram_free']['min'])
    for slot in slots:
        if slot + '_cores' in load:
            pieces.append('%s %.1f cores max %.1f, %.1f GB' % (slot, load[slot + '_cores']['mean'], load[slot + '_cores']['max'], load[slot + '_gb']['max']))
    print('   load: ' + ', '.join(pieces))


def print_row(row):
    fps = row.get('fps') or {}
    print('%-5s %-9s rep %d  wall %5.1f  checks %s/%s  fps %s (p50 %s, p99 %s ms, worst %s ms)  %s' % (
        row['slot'], row['suite'], row['rep'], row.get('wall') or 0, row.get('passed'), row.get('total'), fps.get('fps'), fps.get('p50_fps'),
        fps.get('p99_ms'), fps.get('max_ms'), {k: v for k, v in (row.get('extra') or {}).items() if v not in (None, '', [])}))
    for fail in row.get('fails') or []:
        print('      FAIL ' + fail)


def cmd_summary(opts):
    path = opts.file or RESULTS
    with open(path, encoding='utf-8') as handle:
        for line in handle:
            row = json.loads(line)
            print('%s %s' % (row.get('label') or '-', '+'.join(row.get('together') or [])))
            print_row(row)
    return 0


# ---------------------------------------------------------------- isolation checks

def settings_files():
    local = os.environ.get('LOCALAPPDATA', '')
    version = engine_check.engine_version(engine_check.engine_root(UPROJECT or None) or '')
    roots = [os.path.join(ROOT, 'Saved', 'Config'), os.path.join(local, 'UnrealEngine', 'Common')]
    if version:
        roots.insert(1, os.path.join(local, 'UnrealEngine', version[0], 'Saved', 'Config'))
    found = []
    for root in roots:
        for folder, _, names in os.walk(root):
            for name in names:
                if name.endswith(('.ini', '.json')):
                    found.append(os.path.join(folder, name))
    return found


def cmd_hash(opts):
    path = os.path.join(WORK, 'hash_%s.json' % opts.name)
    now = {}
    for name in settings_files():
        try:
            with open(name, 'rb') as handle:
                now[name] = hashlib.sha256(handle.read()).hexdigest()
        except OSError as error:
            now[name] = 'unreadable ' + str(error)
    if opts.op == 'save':
        os.makedirs(WORK, exist_ok=True)
        with open(path, 'w') as handle:
            json.dump(now, handle, indent=0)
        shutil.rmtree(path + '.files', ignore_errors=True)
        for name in now:
            copy = os.path.join(path + '.files', name.replace(':', '').replace('\\', '_'))
            os.makedirs(os.path.dirname(copy), exist_ok=True)
            try:
                shutil.copyfile(name, copy)
            except OSError:
                pass
        print('hashed %d settings files as %s' % (len(now), opts.name))
        return 0
    with open(path) as handle:
        old = json.load(handle)
    changed = [n for n in now if n in old and old[n] != now[n]]
    added = [n for n in now if n not in old]
    gone = [n for n in old if n not in now]
    print('%d files compared with %s: %d changed, %d new, %d gone' % (len(old), opts.name, len(changed), len(added), len(gone)))
    for name in changed:
        print('  CHANGED ' + name)
        copy = os.path.join(path + '.files', name.replace(':', '').replace('\\', '_'))
        try:
            before = set(open(copy, encoding='utf-8', errors='replace').read().splitlines())
            after = set(open(name, encoding='utf-8', errors='replace').read().splitlines())
            for line in sorted(after - before)[:8]:
                print('    + ' + line[:160])
            for line in sorted(before - after)[:8]:
                print('    - ' + line[:160])
        except OSError:
            pass
    for name in added + gone:
        print('  %s %s' % ('NEW' if name in added else 'GONE', name))
    return 0


def cmd_changed(opts):
    since = float(opts.since)
    hits = []
    skip = {os.path.join(ROOT, 'Saved', 'Orchestration')}
    for top in ('Saved', 'Content', 'Config', 'Intermediate\\CachedAssetRegistry'):
        for folder, dirs, names in os.walk(os.path.join(ROOT, top)):
            dirs[:] = [d for d in dirs if os.path.join(folder, d) not in skip]
            for name in names:
                path = os.path.join(folder, name)
                try:
                    if os.path.getmtime(path) >= since:
                        hits.append(path)
                except OSError:
                    pass
    if UPROJECT and os.path.getmtime(UPROJECT) >= since:
        hits.append(UPROJECT)
    print('%d files in the project changed since %s' % (len(hits), time.strftime('%H:%M:%S', time.localtime(since))))
    for path in hits[:60]:
        print('  ' + os.path.relpath(path, ROOT))
    return 0


def cmd_handles(opts):
    import handles
    pid = slot_pid(opts.slot)
    files = handles.open_files(pid)
    content = [f for f in files if f.lower().endswith(('.uasset', '.umap', '.uexp', '.ubulk'))]
    project = [f for f in content if os.path.normcase(f).startswith(os.path.normcase(ROOT))]
    print('slot %s pid %d: %d open file handles, %d on packages, %d of them in this project' % (opts.slot, pid, len(files), len(content), len(project)))
    other = {}
    if opts.compare:
        for name in handles.open_files(slot_pid(opts.compare)):
            other[os.path.normcase(name)] = True
    only = [f for f in project if os.path.normcase(f) not in other]
    if opts.compare:
        print('  held only by slot %s, not by slot %s: %d' % (opts.slot, opts.compare, len(only)))
    refused = [f for f in only if not handles.save_would_work(f)]
    print('  of those, a save would be refused on %d (opened for DELETE, sharing violation)' % len(refused))
    for path in refused[:12]:
        print('    ' + os.path.relpath(path, ROOT))
    with open(os.path.join(WORK, 'handles_%s.json' % opts.slot), 'w') as handle:
        json.dump({'files': files, 'project_packages': project, 'refused': refused}, handle, indent=0)
    dlls = handles.loaded_modules(pid, ROOT)
    print('  project DLLs loaded: %d, e.g. %s' % (len(dlls), [os.path.basename(d) for d in dlls[:3]]))
    sys.stdout.flush()
    # A path query left blocked on a pipe's handle would keep a normal exit waiting for its thread.
    os._exit(0)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest='cmd', required=True)
    p = sub.add_parser('start')
    p.add_argument('slot')
    p.add_argument('--map', default=DEFAULT_MAP)
    p.add_argument('--timeout', type=int, default=420)
    p.set_defaults(func=cmd_start)
    p = sub.add_parser('run')
    p.add_argument('slots')
    p.add_argument('suite')
    p.add_argument('--reps', type=int, default=1)
    p.add_argument('--set', action='append', default=[])
    p.add_argument('--label', default='')
    p.set_defaults(func=cmd_run)
    p = sub.add_parser('q')
    p.add_argument('slot')
    p.add_argument('code')
    p.set_defaults(func=lambda o: print(query(o.slot, o.code)) or 0)
    p = sub.add_parser('exec')
    p.add_argument('slot')
    p.add_argument('line')
    p.set_defaults(func=lambda o: print(query(o.slot, "import unreal\nunreal.SystemLibrary.execute_console_command(None, %r)\nprint('ok')" % o.line)[0]) or 0)
    p = sub.add_parser('stop')
    p.add_argument('slot')
    p.add_argument('--kill', action='store_true')
    p.set_defaults(func=cmd_stop)
    p = sub.add_parser('watchdog')
    p.add_argument('pid', type=int)
    p.add_argument('minutes', type=float)
    p.set_defaults(func=cmd_watchdog)
    p = sub.add_parser('hash')
    p.add_argument('op', choices=['save', 'diff'])
    p.add_argument('name')
    p.set_defaults(func=cmd_hash)
    p = sub.add_parser('changed')
    p.add_argument('since')
    p.set_defaults(func=cmd_changed)
    p = sub.add_parser('handles')
    p.add_argument('slot')
    p.add_argument('--compare', default='')
    p.set_defaults(func=cmd_handles)
    p = sub.add_parser('summary')
    p.add_argument('file', nargs='?')
    p.set_defaults(func=cmd_summary)
    opts = parser.parse_args()
    os.makedirs(WORK, exist_ok=True)
    # The same guard ue_python.py asks: this driver reaches editors without it, and a chain must not outlive its grant.
    if opts.cmd in ('start', 'run', 'q', 'exec') and not UPROJECT:
        print('NO PROJECT: put one *.uproject in %s, or set ORCH_UPROJECT' % ROOT)
        return 2
    if opts.cmd in ('start', 'run', 'q', 'exec'):
        refusal = lane_refusal(os.path.abspath(__file__))
        if refusal:
            print(refusal)
            return 1
    return opts.func(opts)


if __name__ == '__main__':
    sys.exit(main())
