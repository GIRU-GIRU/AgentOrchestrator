"""Runs orch.py's real main() as its own process, with the two calls that reach outside the state dir disarmed.

    python -B py_orch_shim.py <orch.py arguments>

editor_exec (the PIE probe and PIE stop over remote execution) and kill_tree (taskkill of a grant's test processes)
would otherwise act on this machine's real editor and real test processes, which the harness's temp state knows
nothing about. Both are replaced by recorders that append to ORCH_PARITY_GUARD_LOG: the harness treats any line there
as "this step left the sandbox" and does not run that step on the C# side. Everything else is orch.py unchanged,
in a process of its own, so the process tree, argv, stdin, stdout, stderr and exit code are those of `python orch.py`.
"""
import json
import os
import sys

sys.dont_write_bytecode = True
ORCH_DIR = os.environ.get('ORCH_PARITY_ORCH_DIR') or os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', '..', '.claude', 'scripts', 'orch'))
sys.path.insert(0, ORCH_DIR)
import orch  # noqa: E402

GUARD_LOG = os.environ.get('ORCH_PARITY_GUARD_LOG')


def record(what, detail):
	if GUARD_LOG:
		with open(GUARD_LOG, 'a', encoding='utf-8') as f:
			f.write(json.dumps({'call': what, 'detail': detail, 'argv': sys.argv[1:]}) + '\n')


def guarded_editor_exec(code, timeout=2.5):
	record('editor_exec', code.strip().splitlines()[-1][:80] if code.strip() else '')
	return None


def guarded_kill_tree(pid):
	record('kill_tree', pid)


orch.editor_exec = guarded_editor_exec
orch.kill_tree = guarded_kill_tree

if __name__ == '__main__':
	sys.exit(orch.main(sys.argv[1:]))
