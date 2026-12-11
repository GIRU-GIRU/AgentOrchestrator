"""Which orchestrator answers: orch.py (Python) or orch.exe (its C# port), kept as one switch so that rolling back is one
switch too.

	python orch_engine.py status
	python orch_engine.py csharp [--exe PATH] [--force]   hand over; refused while a grant is held or queued, unless --force
	python orch_engine.py python                          roll back: orch.py answers again and the C# daemon is stopped

The switch is Saved/Orchestration/engine. While it says `csharp`, orch.py forwards every call (hooks, orch.cmd, the editor
plugin) to the exe with the same arguments, stdin and exit code, and the Python daemon steps down. Both read and write the
same orch.db, so grants, the queue, tasks and the inbox carry across either way. The exe defaults to orch/bin/orch.exe:
copy it there from AgentManager/Orch/publish after AgentManager/publish-orch.cmd, or pass --exe.
"""
import argparse
import os
import subprocess
import sys

import orch


def engine_lines():
	try:
		with open(orch.ENGINE_PATH, encoding='utf-8-sig') as f:
			return [line.strip() for line in f.read().splitlines() if line.strip()]
	except OSError:
		return []


def daemon_process():
	db = orch.connect()
	pid = int(orch.meta_get(db, 'daemon_pid', '0') or 0)
	ticks = int(orch.meta_get(db, 'daemon_ticks', '0') or 0)
	snap = orch.SNAPSHOT()
	proc = snap.procs.get(pid)
	return (pid, proc.name) if proc and snap.alive(pid, ticks) else (0, '')


def status():
	lines = engine_lines()
	engine = orch.csharp_engine()
	print('engine: %s' % ('C# (%s)' % engine if engine else 'Python (orch.py)'))
	if lines and lines[0].lower() == 'csharp' and not engine:
		print('  the switch says csharp but %s is missing, so orch.py answers' % (lines[1] if len(lines) > 1 else orch.CSHARP_EXE))
	pid, name = daemon_process()
	print('daemon: %s' % ('pid %d (%s)' % (pid, name) if pid else 'not running'))
	return 0


def to_csharp(exe, force):
	exe = os.path.abspath(exe or orch.CSHARP_EXE)
	if not os.path.isfile(exe):
		print('REFUSED: %s does not exist; publish it (AgentManager/publish-orch.cmd), copy it from AgentManager/Orch/publish, or pass --exe.' % exe, file=sys.stderr)
		return 2
	db = orch.connect()
	held = db.execute("SELECT COUNT(*) c FROM grants WHERE state IN ('active','queued','releasing')").fetchone()['c']
	if held and not force:
		print('REFUSED: %d grant(s) held or queued; switch when the lane is idle, or pass --force.' % held, file=sys.stderr)
		return 2
	env = dict(os.environ, ORCH_NO_DAEMON='1')
	check = subprocess.run([exe, 'status', '--history', '0'], env=env, capture_output=True, cwd=orch.PROJECT)
	if check.returncode != 0:
		print('REFUSED: %s status failed (exit %d): %s' % (exe, check.returncode, (check.stderr or check.stdout).decode('utf-8', 'replace')[:400]), file=sys.stderr)
		return 2
	with open(orch.ENGINE_PATH, 'w', encoding='utf-8') as f:
		f.write('csharp\n' + (exe + '\n' if exe != os.path.abspath(orch.CSHARP_EXE) else ''))
	orch.journal('', 'engine', 'switched to the C# orchestrator (%s)' % exe)
	print('SWITCHED: orch.exe answers every call from now on; the Python daemon steps down within %d s. Roll back with `python %s python`.'
		% (orch.DAEMON_PERIOD, os.path.abspath(__file__)))
	return 0


def to_python():
	with open(orch.ENGINE_PATH, 'w', encoding='utf-8') as f:
		f.write('python\n')
	pid, name = daemon_process()
	stopped = ''
	if pid and name == 'orch.exe':
		orch.kill_tree(pid)
		stopped = ' and stopped the C# daemon (pid %d)' % pid
	orch.journal('', 'engine', 'switched back to orch.py%s' % stopped)
	print('SWITCHED: orch.py answers every call again%s; its own daemon starts with the next call.' % stopped)
	return 0


def main(argv):
	parser = argparse.ArgumentParser(description='Which orchestrator answers: orch.py or orch.exe.')
	parser.add_argument('engine', choices=['status', 'csharp', 'python'])
	parser.add_argument('--exe')
	parser.add_argument('--force', action='store_true')
	args = parser.parse_args(argv)
	if args.engine == 'csharp':
		return to_csharp(args.exe, args.force)
	if args.engine == 'python':
		return to_python()
	return status()


if __name__ == '__main__':
	sys.exit(main(sys.argv[1:]))
