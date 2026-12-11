"""A long-lived process that runs orchestrator commands as its own children, so they see a chosen process tree.

    host.py serve    read JSON requests on stdin, run each, answer on stdout (first line: {"pid": <own pid>})
    host.py orphan   start `serve` with this process's stdin/stdout and exit at once: the server's parent is then gone,
                     so its children have no agent ancestor (the user's own terminal, as orch.py sees it)

scenario_parity.py starts `serve` under a copy of python.exe named claude.exe to stand in for a hooked Claude session
(orch.py and orch.exe find their owner by walking the process tree for claude.exe), and `orphan` for the user.
Request: {"argv": [...], "env": {...}, "cwd": str, "stdin": base64, "timeout": seconds}; {"op": "exit"} ends it.
Answer: {"code": int|null, "stdout": base64, "stderr": base64, "elapsed": s, "timeout": bool, "error": str}.
"""
import base64
import json
import os
import subprocess
import sys
import time


def b64(data):
	return base64.b64encode(data or b'').decode('ascii')


def serve():
	sys.stdout.write(json.dumps({'pid': os.getpid()}) + '\n')
	sys.stdout.flush()
	while True:
		line = sys.stdin.readline()
		if not line:
			return 0
		req = json.loads(line)
		if req.get('op') == 'exit':
			return 0
		started = time.time()
		resp = {'code': None, 'stdout': '', 'stderr': '', 'timeout': False, 'error': ''}
		try:
			proc = subprocess.run(req['argv'], input=base64.b64decode(req.get('stdin') or ''), capture_output=True,
				env=req.get('env'), cwd=req.get('cwd'), timeout=req.get('timeout') or 60)
			resp.update(code=proc.returncode, stdout=b64(proc.stdout), stderr=b64(proc.stderr))
		except subprocess.TimeoutExpired as exc:
			resp.update(timeout=True, stdout=b64(exc.stdout), stderr=b64(exc.stderr))
		except OSError as exc:
			resp['error'] = str(exc)
		resp['elapsed'] = round(time.time() - started, 3)
		sys.stdout.write(json.dumps(resp) + '\n')
		sys.stdout.flush()


def orphan():
	subprocess.Popen([sys.executable, '-B', os.path.abspath(__file__), 'serve'], stdin=sys.stdin, stdout=sys.stdout,
		stderr=subprocess.DEVNULL)
	os._exit(0)


if __name__ == '__main__':
	sys.exit(serve() if sys.argv[1:] == ['serve'] else orphan())
