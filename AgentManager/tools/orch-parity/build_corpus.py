"""Collect every real tool call orch.py classifies into out/corpus.jsonl.

    python build_corpus.py [--claude-root DIR] [--codex-root DIR] [--out DIR]

Sources:
  Claude transcripts  ~/.claude/projects/<project>/<session>.jsonl and <session>/subagents/**/*.jsonl:
                      assistant tool_use blocks (also the tool_use blocks older versions nested in `progress` lines)
                      for Bash and PowerShell (`command` only: the rest of the input does not reach classify_tool)
                      and every tool whose name starts with mcp__unreal (whole input).
  Codex rollouts      ~/.codex/sessions/**/rollout-*.jsonl: item_completed CommandExecution items (argv), plus the
                      older function_call shell / exec_command and local_shell_call records. A PowerShell argv
                      becomes tool PowerShell with the -Command script; bash/sh -c becomes Bash; anything else is
                      Bash with the argv joined. Codex has no hooks, so these are classified only as a corpus of
                      real commands, under the tool name a Claude hook would carry.

Every file is opened read-only with full sharing and streamed line by line; a line that cannot hold a tool call
is skipped on a byte test before any JSON parsing. Output (all under out/, which stays out of Perforce):
  corpus.jsonl         {"tool": ..., "input": {...}} per unique call, sorted
  corpus-counts.jsonl  the same order: how often each call occurred, per source
  corpus-stats.json    files, bytes, lines, calls per source and tool
"""
import argparse
import json
import os
import subprocess
import sys
import time

sys.dont_write_bytecode = True
import common  # noqa: E402

CLAUDE_ROOT = os.path.expanduser(os.path.join('~', '.claude', 'projects'))
CODEX_ROOT = os.path.expanduser(os.path.join('~', '.codex', 'sessions'))
SHELL_TOOLS = ('Bash', 'PowerShell')
POWERSHELLS = ('powershell', 'pwsh')
POSIX_SHELLS = ('bash', 'sh', 'zsh', 'dash')
CODEX_FUNCTION_SHELLS = ('shell', 'exec_command', 'shell_command', 'local_shell', 'container.exec')


def claude_files(root):
	if not os.path.isdir(root):
		return
	for proj in sorted(os.scandir(root), key=lambda e: e.name):
		if not proj.is_dir():
			continue
		for entry in sorted(os.scandir(proj.path), key=lambda e: e.name):
			if entry.is_file() and entry.name.endswith('.jsonl'):
				yield entry.path
			elif entry.is_dir():
				# Workflow agents nest one level deeper: <session>/subagents/workflows/<run>/agent-*.jsonl.
				for dirpath, dirnames, filenames in os.walk(os.path.join(entry.path, 'subagents')):
					dirnames.sort()
					for f in sorted(filenames):
						if f.endswith('.jsonl'):
							yield os.path.join(dirpath, f)


def codex_files(root):
	if not os.path.isdir(root):
		return
	for dirpath, dirnames, filenames in os.walk(root):
		dirnames.sort()
		for f in sorted(filenames):
			if f.startswith('rollout-') and f.endswith('.jsonl'):
				yield os.path.join(dirpath, f)


class Corpus(object):
	def __init__(self):
		self.entries = {}
		self.stats = {'claude': {'files': 0, 'bytes': 0, 'lines': 0, 'candidates': 0, 'bad_json': 0, 'unreadable': 0, 'calls': {}},
			'codex': {'files': 0, 'bytes': 0, 'lines': 0, 'candidates': 0, 'bad_json': 0, 'unreadable': 0, 'calls': {}}}

	def add(self, source, tool, tin):
		key = json.dumps([tool, tin], sort_keys=True, ensure_ascii=False)
		e = self.entries.get(key)
		if e is None:
			e = self.entries[key] = {'tool': tool, 'input': tin, 'count': 0, 'claude': 0, 'codex': 0}
		e['count'] += 1
		e[source] += 1
		calls = self.stats[source]['calls']
		calls[tool] = calls.get(tool, 0) + 1


def claude_blocks(obj):
	if obj.get('type') == 'assistant':
		msg = obj.get('message')
	elif obj.get('type') == 'progress':
		inner = ((obj.get('data') or {}).get('message') or {})
		msg = inner.get('message') if isinstance(inner, dict) and inner.get('type') == 'assistant' else None
	else:
		msg = None
	content = msg.get('content') if isinstance(msg, dict) else None
	if isinstance(content, list):
		for block in content:
			if isinstance(block, dict) and block.get('type') == 'tool_use':
				yield block


def scan_claude(corpus, path):
	st = corpus.stats['claude']
	try:
		f = common.open_shared(path)
	except OSError:
		st['unreadable'] += 1
		return
	st['files'] += 1
	with f:
		for raw in f:
			st['lines'] += 1
			st['bytes'] += len(raw)
			if b'"tool_use"' not in raw or not (b'"Bash"' in raw or b'"PowerShell"' in raw or b'mcp__unreal' in raw):
				continue
			st['candidates'] += 1
			try:
				obj = json.loads(raw)
			except ValueError:
				st['bad_json'] += 1
				continue
			if not isinstance(obj, dict):
				continue
			for block in claude_blocks(obj):
				name = block.get('name') or ''
				tin = block.get('input')
				if name in SHELL_TOOLS:
					cmd = tin.get('command') if isinstance(tin, dict) else None
					if isinstance(cmd, str):
						corpus.add('claude', name, {'command': cmd})
				elif name.startswith('mcp__unreal'):
					corpus.add('claude', name, tin if isinstance(tin, dict) else {})


def codex_argv_call(argv):
	"""-> (tool, command) for an argv Codex ran."""
	if isinstance(argv, str):
		return 'PowerShell', argv
	if not isinstance(argv, list) or not argv or not all(isinstance(a, str) for a in argv):
		return None, None
	exe = os.path.basename(argv[0].replace('/', '\\')).lower()
	if exe.endswith('.exe'):
		exe = exe[:-4]
	lowered = [a.lower() for a in argv]
	if exe in POWERSHELLS:
		for flag in ('-command', '-c'):
			if flag in lowered:
				return 'PowerShell', ' '.join(argv[lowered.index(flag) + 1:])
		return 'PowerShell', subprocess.list2cmdline(argv[1:])
	if exe in POSIX_SHELLS:
		for flag in ('-lc', '-c', '-ic'):
			if flag in lowered:
				return 'Bash', ' '.join(argv[lowered.index(flag) + 1:])
	if exe == 'cmd':
		for flag in ('/c', '/k'):
			if flag in lowered:
				return 'Bash', ' '.join(argv[lowered.index(flag) + 1:])
	return 'Bash', subprocess.list2cmdline(argv)


def codex_calls(obj):
	p = obj.get('payload')
	if not isinstance(p, dict):
		return
	kind = p.get('type')
	if kind == 'item_completed':
		item = p.get('item') or {}
		if isinstance(item, dict) and item.get('type') == 'CommandExecution':
			yield codex_argv_call(item.get('command'))
	elif kind == 'function_call' and (p.get('name') or '') in CODEX_FUNCTION_SHELLS:
		try:
			args = json.loads(p.get('arguments') or '{}')
		except ValueError:
			return
		if isinstance(args, dict):
			if isinstance(args.get('cmd'), str):
				yield 'PowerShell', args['cmd']
			elif 'command' in args:
				yield codex_argv_call(args.get('command'))
	elif kind == 'local_shell_call':
		action = p.get('action') or {}
		if isinstance(action, dict):
			yield codex_argv_call(action.get('command'))


def scan_codex(corpus, path):
	st = corpus.stats['codex']
	try:
		f = common.open_shared(path)
	except OSError:
		st['unreadable'] += 1
		return
	st['files'] += 1
	with f:
		for raw in f:
			st['lines'] += 1
			st['bytes'] += len(raw)
			if not ((b'CommandExecution' in raw and b'item_completed' in raw) or b'local_shell_call' in raw
					or (b'"function_call"' in raw and (b'exec_command' in raw or b'"shell' in raw or b'container.exec' in raw))):
				continue
			st['candidates'] += 1
			try:
				obj = json.loads(raw)
			except ValueError:
				st['bad_json'] += 1
				continue
			if not isinstance(obj, dict):
				continue
			for tool, cmd in codex_calls(obj):
				if tool and isinstance(cmd, str) and cmd.strip():
					corpus.add('codex', tool, {'command': cmd})


def main(argv=None):
	ap = argparse.ArgumentParser(description=__doc__.split('\n')[0])
	ap.add_argument('--claude-root', default=CLAUDE_ROOT)
	ap.add_argument('--codex-root', default=CODEX_ROOT)
	ap.add_argument('--out', default=common.OUT_DIR)
	args = ap.parse_args(argv)
	common.safe_console()
	os.makedirs(args.out, exist_ok=True)
	started = time.time()
	corpus = Corpus()
	for path in claude_files(args.claude_root):
		scan_claude(corpus, path)
	for path in codex_files(args.codex_root):
		scan_codex(corpus, path)
	rows = sorted(corpus.entries.values(), key=lambda e: (e['tool'], json.dumps(e['input'], sort_keys=True, ensure_ascii=False)))
	with open(os.path.join(args.out, 'corpus.jsonl'), 'w', encoding='utf-8', newline='\n') as f:
		for e in rows:
			f.write(json.dumps({'tool': e['tool'], 'input': e['input']}, ensure_ascii=False) + '\n')
	with open(os.path.join(args.out, 'corpus-counts.jsonl'), 'w', encoding='utf-8', newline='\n') as f:
		for e in rows:
			f.write(json.dumps({'count': e['count'], 'claude': e['claude'], 'codex': e['codex']}) + '\n')
	unique = {}
	for e in rows:
		label = 'mcp__unreal*' if e['tool'].startswith('mcp__unreal') else e['tool']
		unique[label] = unique.get(label, 0) + 1
	summary = {'claude_root': args.claude_root, 'codex_root': args.codex_root, 'seconds': round(time.time() - started, 1),
		'unique': len(rows), 'unique_by_tool': unique, 'sources': corpus.stats}
	with open(os.path.join(args.out, 'corpus-stats.json'), 'w', encoding='utf-8') as f:
		json.dump(summary, f, indent=1, sort_keys=True)
	for src, st in corpus.stats.items():
		print('%-6s %5d files %7.1f MB %9d lines %7d candidates %5d bad  calls: %s' % (src, st['files'], st['bytes'] / 1e6,
			st['lines'], st['candidates'], st['bad_json'], ', '.join('%s=%d' % kv for kv in sorted(st['calls'].items())) or '-'))
	print('%d unique calls (%s) in %.1fs -> %s' % (len(rows), ', '.join('%s=%d' % kv for kv in sorted(unique.items())),
		time.time() - started, os.path.join(args.out, 'corpus.jsonl')))
	return 0


if __name__ == '__main__':
	sys.exit(main())
