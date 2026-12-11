"""Run a Python file inside the already-running editor of this project.

    python .claude/scripts/tools/ue_python.py <script.py> [--set key=value ...] [--timeout 900]

Uses Unreal's own remote-execution channel (UDP discovery on 127.0.0.1, then a TCP
command connection), so the script gets the full `unreal` module. The in-editor MCP
toolsets only expose the tools they were written for and cannot, for instance,
import an animation-only FBX - this can.

Needs `bRemoteExecution=True` under
`[/Script/PythonScriptPlugin.PythonScriptPluginSettings]` in Config/DefaultEngine.ini.
The plugin reads that key at startup, so if the editor was launched before the key
existed, it costs one editor restart.

The project is the single *.uproject in the project root (the folder that holds .claude/),
or the file ORCH_UPROJECT names. Unreal's remote_execution.py is found through
UE_PYTHON_PLUGIN_DIR, UE_ROOT, the engine the project's EngineAssociation names, or any
engine the registry lists as installed.

`--set k=v` pairs arrive in the target script as a module-level `ARGS` dict. Read them
with `ARGS = globals().get("ARGS", {})` so the script still runs when pasted into the
editor's own Python console.

Under an agent, a script without `ORCH: read-only` in its first 2000 bytes runs only while
that agent holds the editor lane (`.claude/scripts/orch.cmd guard`), so a background test
chain cannot outlive its grant. A human in a plain terminal has no agent to ask about.

A script's output ends with LEFT UNSAVED when it left packages dirty, and they are recorded with its grant, a read-only
script's under dirty_packages.READ_ONLY_GRANT (dirty_packages.py): the next editor close throws them away, the caller's
own close included. A write script that opens a map (load_level, load_map, new_level) is refused while a map is unsaved,
since that load crashes the editor; the refusal says how to clear it (editor_rebuild.py --restart-only, when agent
scripts left it).
"""
import argparse
import glob
import json
import re
import os
import shlex
import subprocess
import sys
import tempfile
import time

HERE = os.path.dirname(os.path.abspath(__file__))
PROJECT_DIR = os.path.abspath(os.path.join(HERE, "..", "..", ".."))
ORCH_CMD = os.path.abspath(os.path.join(HERE, "..", "orch.cmd"))
ORCH_GUARD_TIMEOUT_SECONDS = 5
READ_ONLY_MARKER = "ORCH: read-only"
READ_ONLY_HEADER_BYTES = 2000
EDITOR_TARGET_MARKER = "ORCH_EDITOR_TARGET="
PLUGIN_PYTHON = os.path.join("Engine", "Plugins", "Experimental", "PythonScriptPlugin", "Content", "Python")
INSTALLS_KEY = r"SOFTWARE\EpicGames\Unreal Engine"
BUILDS_KEY = r"Software\Epic Games\Unreal Engine\Builds"


def find_uproject():
    """ORCH_UPROJECT (absolute, or relative to the project root), else the single *.uproject in the root; '' otherwise."""
    override = os.environ.get("ORCH_UPROJECT")
    if override:
        return os.path.abspath(os.path.join(PROJECT_DIR, override))
    found = glob.glob(os.path.join(glob.escape(PROJECT_DIR), "*.uproject"))
    return os.path.abspath(found[0]) if len(found) == 1 else ""


def engine_association(uproject):
    try:
        with open(uproject, encoding="utf-8-sig") as f:
            association = json.load(f).get("EngineAssociation") or ""
    except (OSError, ValueError, AttributeError):
        return ""
    return association if isinstance(association, str) else ""


def registry_engine_roots(association):
    """The engine `association` names (a launcher version or a registered source build) first, then every launcher install."""
    try:
        import winreg
    except ImportError:
        return []
    lookups = []
    if association:
        lookups.append((winreg.HKEY_CURRENT_USER, BUILDS_KEY, association))
        lookups.append((winreg.HKEY_LOCAL_MACHINE, INSTALLS_KEY + "\\" + association, "InstalledDirectory"))
    try:
        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, INSTALLS_KEY) as installs:
            index = 0
            while True:
                try:
                    version = winreg.EnumKey(installs, index)
                except OSError:
                    break
                lookups.append((winreg.HKEY_LOCAL_MACHINE, INSTALLS_KEY + "\\" + version, "InstalledDirectory"))
                index += 1
    except OSError:
        pass
    roots = []
    for hive, key, value in lookups:
        try:
            with winreg.OpenKey(hive, key) as handle:
                roots.append(winreg.QueryValueEx(handle, value)[0])
        except OSError:
            continue
    return roots


def find_engine_python():
    """Directory holding Unreal's remote_execution.py, or None."""
    override = os.environ.get("UE_PYTHON_PLUGIN_DIR")
    if override and os.path.isfile(os.path.join(override, "remote_execution.py")):
        return override

    association = engine_association(find_uproject())
    roots = [os.environ.get("UE_ROOT") or ""] + registry_engine_roots(association)
    if association and os.environ.get("ProgramFiles"):
        roots.append(os.path.join(os.environ["ProgramFiles"], "Epic Games", "UE_" + association))

    for root in roots:
        cand = os.path.join(root, PLUGIN_PYTHON)
        if root and os.path.isfile(os.path.join(cand, "remote_execution.py")):
            return cand
    return None


_engine_py = find_engine_python()
if not _engine_py:
    raise SystemExit(
        "Could not locate Unreal's PythonScriptPlugin Content/Python folder. "
        "Set UE_ROOT to the engine folder, or UE_PYTHON_PLUGIN_DIR to that folder itself.")
sys.path.insert(0, _engine_py)
import remote_execution as rex  # noqa: E402

try:
    sys.path.insert(0, HERE)
    import dirty_packages  # noqa: E402
except ImportError:
    dirty_packages = None


PROJECT_ROOT = os.path.normcase(PROJECT_DIR)


def _is_this_project(node):
    root = node.get("project_root")
    return bool(root) and os.path.normcase(os.path.abspath(root)) == PROJECT_ROOT


def _is_editor_connection(conn):
    # Game/server processes advertise the same project as the editor. Editor APIs can crash them.
    probe = conn.run_command(
        'import json, os, unreal; print("%s" + json.dumps({"pid": os.getpid(), '
        '"command_line": unreal.SystemLibrary.get_command_line()}))' % EDITOR_TARGET_MARKER,
        unattended=True, exec_mode=rex.MODE_EXEC_STATEMENT, raise_on_failure=False)
    if not probe.get("success"):
        return False
    for line in probe.get("output") or []:
        output = line.get("output", "").strip()
        if not output.startswith(EDITOR_TARGET_MARKER):
            continue
        try:
            target = json.loads(output[len(EDITOR_TARGET_MARKER):])
            tokens = [token.strip('"').lower() for token in shlex.split(target["command_line"], posix=False)]
        except (ValueError, KeyError, TypeError):
            return False
        return not any(token in ("-game", "-server", "-pieviaconsole") or token.startswith("-run=")
                       for token in tokens)
    return False


def is_read_only(path):
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            return READ_ONLY_MARKER in f.read(READ_ONLY_HEADER_BYTES)
    except OSError:
        return False


def orch_guard(script):
    """(exit code, output) of the orchestrator's lane check for a write script, or None when it is read-only or cannot be asked."""
    if is_read_only(script) or not os.path.isfile(ORCH_CMD):
        return None
    try:
        # A file, not a pipe: after a timeout, reading a pipe would wait for the orchestrator process the kill does not reach.
        with tempfile.TemporaryFile() as output:
            done = subprocess.run([ORCH_CMD, "guard", "--operation", "Work"], stdin=subprocess.DEVNULL, stdout=output, stderr=output,
                                  timeout=ORCH_GUARD_TIMEOUT_SECONDS, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            output.seek(0)
            return done.returncode, output.read().decode("ascii", "ignore").strip()
    except Exception:
        return None


def lane_refusal(script, guard=None):
    """The orchestrator's DENIED message when this agent holds no lane grant, else None.
    Anything short of a clear DENIED lets the script run."""
    guard = guard or orch_guard(script)
    return guard[1] if guard and guard[0] != 0 and guard[1].startswith("DENIED") else None


MAP_LOAD_PATTERN = re.compile(r"\b(load_level|load_map|new_level|new_level_from_template)\s*\(")
DIRTY_MAPS_MARKER = "ORCH_DIRTY_MAPS="
DIRTY_MAPS_PROBE = ('import json, unreal; print("' + DIRTY_MAPS_MARKER + '" + json.dumps([p.get_name() for p in '
                    'unreal.EditorLoadingAndSavingUtils.get_dirty_map_packages() if not p.get_name().startswith("/Temp")]))')


def map_load_refusal(body, conn):
    """Why a script that opens another map must not run now, or None. Opening a map while the open one is unsaved is fatal
    to the editor ("World Memory Leaks", EditorServer.cpp: a modified world cannot be unloaded)."""
    if not MAP_LOAD_PATTERN.search(body):
        return None
    try:
        probe = conn.run_command(DIRTY_MAPS_PROBE, unattended=True, exec_mode=rex.MODE_EXEC_STATEMENT, raise_on_failure=False)
        for line in probe.get("output") or []:
            text = line.get("output", "").strip()
            if text.startswith(DIRTY_MAPS_MARKER):
                maps = json.loads(text[len(DIRTY_MAPS_MARKER):])
                if not maps:
                    return None
                records = dirty_packages.load() if dirty_packages else {}
                if all((records.get(name) or {}).get("grant") for name in maps):
                    # A map is never reloaded from Python (the same crash), so a restart is the way to throw it away.
                    return ("REFUSED: this script opens a map, and %s is unsaved in the editor, left by agent scripts: opening a map "
                            "then crashes the editor (World Memory Leaks). If it is your own work you mean to keep, save it "
                            "(unreal.EditorLoadingAndSavingUtils.save_dirty_packages(True, True)). Otherwise run "
                            "`python .claude/scripts/tools/editor_rebuild.py --restart-only` (about a minute, no compile: the editor "
                            "is stopped without saving it and reopened), then run this again." % maps)
                if dirty_packages:
                    dirty_packages.note_refusal("map load", [(name, "no agent script recorded leaving it unsaved") for name in maps], None)
                return ("REFUSED: this script opens a map, and %s is unsaved in the editor: opening a map then crashes the "
                        "editor (World Memory Leaks). No agent script recorded leaving it, so it may be the user's own work. If "
                        "it is yours (a bake or compile that ran on after your script returned, an editor MCP call), save it and "
                        "run this again; otherwise do not save or discard it: message the Master Agent with this line "
                        "(.claude/scripts/orch.cmd msg --to master-agent \"...\") and finish your grant." % maps)
    except Exception:
        return None
    return None


def _dirty_now(conn):
    """The packages unsaved in the editor right now, or None if the editor did not say."""
    try:
        probe = conn.run_command(dirty_packages.PROBE, unattended=True, exec_mode=rex.MODE_EXEC_STATEMENT, raise_on_failure=False)
        return dirty_packages.parse_probe(line.get("output", "") for line in probe.get("output") or [])
    except Exception:
        return None


def _note_left_dirty(conn, result, before, script, grant):
    """Tells the agent, in the script's own output, what its script left unsaved, and records it for the next close."""
    try:
        after = _dirty_now(conn)
        if after is None:
            return
        left = [name for name in after if name not in before]
        dirty_packages.record(left, after, grant, script)
        if left and grant and grant[0] == dirty_packages.READ_ONLY_GRANT:
            result.setdefault("output", []).append({"type": "Warning", "output": (
                "LEFT UNSAVED by a read-only script: %s. Recorded as agent dirt, so the next editor close throws it away; "
                "nothing to do.\n" % left)})
        elif left:
            result.setdefault("output", []).append({"type": "Warning", "output": (
                "LEFT UNSAVED: %s. Save now each one you mean to keep (unreal.EditorAssetLibrary.save_loaded_asset; a map with "
                "unreal.EditorLoadingAndSavingUtils.save_dirty_packages(True, True)): the next editor close, your own included, "
                "throws away whatever your scripts left unsaved.\n" % left)})
    except Exception:
        pass


def run_file(path, args=None, timeout=900.0, guard=None):
    """Execute `path` in the editor with `args` exposed to it as ARGS.

    Returns the remote-execution result dict: `success`, `result`, `output`.
    A write script's output ends with a LEFT UNSAVED line naming any package it left dirty (dirty_packages.py)."""
    body = open(path, "r", encoding="utf-8-sig").read()  # a BOM would land mid-file after the ARGS line
    staged = os.path.abspath(path)
    if args:
        fd, staged = tempfile.mkstemp(suffix=".py", prefix="ue_python_")
        with os.fdopen(fd, "w", encoding="utf-8") as f:
            f.write("ARGS = %r\n" % (dict(args),) + body)

    conn = rex.RemoteExecution()
    conn.start()
    try:
        # Discovery includes standalone games and servers, even when a real editor is also open.
        deadline = time.time() + 20
        node = None
        checked = set()
        while node is None and time.time() < deadline:
            for candidate in conn.remote_nodes:
                if not _is_this_project(candidate) or candidate["node_id"] in checked:
                    continue
                checked.add(candidate["node_id"])
                try:
                    conn.open_command_connection(candidate["node_id"])
                    if _is_editor_connection(conn):
                        node = candidate
                        break
                except Exception:
                    pass
                conn.close_command_connection()
            if node is None:
                time.sleep(0.5)
        if node is None:
            others = ", ".join(n.get("project_name", "?") for n in conn.remote_nodes) or "none"
            raise RuntimeError(
                "No editor on this project answered remote execution (other editors: %s). Either no "
                "editor is open on this project (game/server nodes are excluded), or bRemoteExecution is off in "
                "DefaultEngine.ini (and the editor has not been restarted since it was "
                "turned on)." % others)
        # The default command-channel timeout is far shorter than a batch import.
        try:
            conn._command_connection._command_channel_socket.settimeout(timeout)
        except Exception:
            pass
        # A read-only script is watched too: reading a Blueprint's graph can leave it dirty, and unrecorded dirt refuses every
        # agent's close as possibly the user's.
        is_watched = dirty_packages is not None
        refusal = map_load_refusal(body, conn) if not is_read_only(path) else None
        if refusal:
            return {"success": False, "result": refusal, "output": [{"type": "Error", "output": refusal + "\n"}]}
        before = _dirty_now(conn) if is_watched else None
        result = conn.run_command(staged, unattended=True,
                                  exec_mode=rex.MODE_EXEC_FILE, raise_on_failure=False)
        if before is not None:
            if is_read_only(path):
                grant = (dirty_packages.READ_ONLY_GRANT, None)
            else:
                guard = guard or orch_guard(path)
                grant = dirty_packages.grant_of(guard[1]) if guard else None
            _note_left_dirty(conn, result, before, path, grant)
        return result
    finally:
        conn.stop()
        if args and staged != os.path.abspath(path):
            try:
                os.unlink(staged)
            except OSError:
                pass


def main():
    ap = argparse.ArgumentParser(description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("script")
    ap.add_argument("--set", action="append", default=[], metavar="KEY=VALUE",
                    help="value placed in the script's ARGS dict; repeatable")
    ap.add_argument("--timeout", type=float, default=900.0)
    opts = ap.parse_args()

    args = {}
    for pair in opts.set:
        k, _, v = pair.partition("=")
        args[k] = v

    guard = orch_guard(opts.script)
    refusal = lane_refusal(opts.script, guard)
    if refusal:
        sys.stdout.write(refusal + "\n")
        return 1

    res = run_file(opts.script, args, opts.timeout, guard)
    for line in res.get("output") or []:
        sys.stdout.write("[%s] %s" % (line["type"], line["output"]))
        if not line["output"].endswith("\n"):
            sys.stdout.write("\n")
    if not res.get("success"):
        sys.stdout.write("FAILED: %s\n" % res.get("result"))
    return 0 if res.get("success") else 1


if __name__ == "__main__":
    sys.exit(main())
