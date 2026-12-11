"""Classification parity: orch.py's classify_tool against `orch.exe debug-classify` on the real-traffic corpus.

    python build_corpus.py            (once, or whenever you want fresh traffic)
    python classify_parity.py [--exe PATH] [--python-only] [--corpus out/corpus.jsonl]

The Python side imports orch.py as a module (ORCH_STATE = a temp dir, ORCH_NO_DAEMON=1 and ORCH_UPROJECT set before the
import, as tests/orch_test.py does) and calls classify_tool(tool, input, snapshot) with an empty process snapshot.
The C# side gets the same lines on stdin and must print one line per input:
    {"category": str|null, "kind": str|null, "flags": {sorted keys, values as Python gives them}}
with an empty process snapshot and no state touched.

Outputs (out/):
  classify-python.jsonl      the Python result for every corpus line (the expected answers, usable as a golden file)
  classify-csharp.jsonl      what orch.exe printed, when it ran
  classify-mismatches.jsonl  {tool, input, count, python, csharp, differs} for every disagreement
  classify-summary.json      the counts printed below
Exit code: 0 all equal, 1 mismatches or the C# side broken, 2 usage error, 3 the C# side did not run.
"""
import argparse
import collections
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time

sys.dont_write_bytecode = True
import common  # noqa: E402

EXAMPLES = 8


def contract(result):
	category, kind, flags = result
	return {'category': category, 'kind': kind, 'flags': {k: flags[k] for k in sorted(flags)}}


def load_corpus(path, limit):
	rows, counts = [], []
	counts_path = os.path.join(os.path.dirname(path), 'corpus-counts.jsonl')
	with open(path, encoding='utf-8') as f:
		for line in f:
			if line.strip():
				rows.append(json.loads(line))
			if limit and len(rows) >= limit:
				break
	if os.path.isfile(counts_path):
		with open(counts_path, encoding='utf-8') as f:
			for line in f:
				if line.strip():
					counts.append(json.loads(line).get('count', 1))
	counts = (counts + [1] * len(rows))[:len(rows)]
	return rows, counts


def run_python(orch, rows):
	snap = orch.Snapshot([])
	out = []
	for r in rows:
		try:
			out.append(contract(orch.classify_tool(r['tool'], r['input'], snap)))
		except Exception as exc:  # a crash is a result too: the C# side should not crash where Python did not
			out.append({'category': None, 'kind': None, 'flags': {}, 'error': repr(exc)})
	return out


def run_csharp(exe, rows, state_dir, timeout):
	env = dict(os.environ)
	for name in common.DROPPED_ENV:
		env.pop(name, None)
	env.update({'ORCH_STATE': state_dir, 'ORCH_NO_DAEMON': '1', 'ORCH_NO_EDITOR': '1', 'ORCH_UPROJECT': common.UPROJECT})
	payload = ''.join(json.dumps({'tool': r['tool'], 'input': r['input']}, ensure_ascii=False) + '\n' for r in rows).encode('utf-8')
	started = time.time()
	try:
		proc = subprocess.run([exe, 'debug-classify'], input=payload, capture_output=True, env=env, cwd=common.PROJECT, timeout=timeout)
	except subprocess.TimeoutExpired as exc:
		return None, 'timed out after %ds (%d bytes of stdout so far)' % (timeout, len(exc.stdout or b'')), []
	except OSError as exc:
		return None, 'could not start: %s' % exc, []
	elapsed = time.time() - started
	lines = [l for l in proc.stdout.decode('utf-8', 'replace').splitlines() if l.strip()]
	err = proc.stderr.decode('utf-8', 'replace').strip()
	if proc.returncode != 0 or len(lines) != len(rows):
		why = 'exit %s, %d output line(s) for %d input(s)' % (proc.returncode, len(lines), len(rows))
		if not lines and proc.returncode == 0:
			why += ' - the debug-classify subcommand is not implemented yet'
		if err:
			why += '; stderr: ' + err[:300].replace('\n', ' | ')
		if lines:
			why += '; first line: ' + lines[0][:200]
		return None, why, lines
	parsed = []
	for l in lines:
		try:
			obj = json.loads(l)
		except ValueError:
			obj = {'unparsable': l[:500]}
		parsed.append(obj)
	return parsed, 'ran in %.1fs' % elapsed, lines


def canonical(obj):
	if not isinstance(obj, dict) or 'unparsable' in obj:
		return obj
	flags = obj.get('flags')
	return {'category': obj.get('category'), 'kind': obj.get('kind'),
		'flags': {k: flags[k] for k in sorted(flags)} if isinstance(flags, dict) else flags}


def differs(py, cs):
	if not isinstance(cs, dict) or 'unparsable' in cs:
		return ['unparsable']
	out = [k for k in ('category', 'kind') if py.get(k) != cs.get(k)]
	if py.get('flags') != cs.get('flags'):
		out.append('flags')
	extra = sorted(set(cs) - {'category', 'kind', 'flags'})
	if extra:
		out.append('extra keys: ' + ', '.join(extra))
	return out


def short(r):
	return '%s/%s%s' % (r.get('category'), r.get('kind'), (' ' + json.dumps(r.get('flags'), sort_keys=True)) if r.get('flags') else '')


def main(argv=None):
	ap = argparse.ArgumentParser(description='orch.py vs orch.exe classification parity on real traffic')
	ap.add_argument('--corpus', default=os.path.join(common.OUT_DIR, 'corpus.jsonl'))
	ap.add_argument('--exe', default=None, help='orch.exe to test (default: Orch/publish/orch.exe, else the newest dev build)')
	ap.add_argument('--python-only', action='store_true')
	ap.add_argument('--limit', type=int, default=0, help='only the first N corpus lines')
	ap.add_argument('--timeout', type=int, default=600)
	args = ap.parse_args(argv)
	common.safe_console()
	if not os.path.isfile(args.corpus):
		print('no corpus at %s; run build_corpus.py first' % args.corpus, file=sys.stderr)
		return 2
	out_dir = common.ensure_out()
	state = tempfile.mkdtemp(prefix='orch-parity-classify-')
	try:
		orch = common.import_orch(os.path.join(state, 'python'))
		rows, counts = load_corpus(args.corpus, args.limit)
		py = run_python(orch, rows)
		common.write_jsonl(os.path.join(out_dir, 'classify-python.jsonl'), py)

		by_cat = collections.Counter()
		by_cat_weighted = collections.Counter()
		by_kind = collections.Counter()
		errors = 0
		for r, n in zip(py, counts):
			by_cat[str(r['category'])] += 1
			by_cat_weighted[str(r['category'])] += n
			by_kind['%s/%s' % (r['category'], r['kind'])] += 1
			errors += 1 if 'error' in r else 0
		print('corpus: %d unique calls (%d occurrences) from %s' % (len(rows), sum(counts), args.corpus))
		print('python classify_tool, per category (unique / occurrences):')
		for cat, n in sorted(by_cat.items(), key=lambda kv: -kv[1]):
			print('  %-8s %6d %8d' % (cat, n, by_cat_weighted[cat]))
		if errors:
			print('  python raised on %d line(s) (recorded with an "error" key)' % errors)
		summary = {'corpus': args.corpus, 'unique': len(rows), 'occurrences': sum(counts), 'python_by_category': dict(by_cat),
			'python_by_category_occurrences': dict(by_cat_weighted), 'python_by_category_kind': dict(by_kind), 'python_errors': errors}

		exe, note = (None, 'skipped (--python-only)') if args.python_only else common.find_exe(args.exe)
		summary['exe'] = exe
		summary['exe_note'] = note
		if not exe:
			print('C# side not run: %s' % note)
			summary['csharp'] = 'not run'
			with open(os.path.join(out_dir, 'classify-summary.json'), 'w', encoding='utf-8') as f:
				json.dump(summary, f, indent=1, sort_keys=True)
			return 3
		print('C# side: %s (%s)' % (exe, note))
		cs, why, raw = run_csharp(exe, rows, os.path.join(state, 'csharp'), args.timeout)
		with open(os.path.join(out_dir, 'classify-csharp.jsonl'), 'w', encoding='utf-8', newline='\n') as f:
			f.write(''.join(l + '\n' for l in raw))
		if cs is None:
			print('C# side BROKEN: %s' % why)
			summary['csharp'] = 'broken: ' + why
			with open(os.path.join(out_dir, 'classify-summary.json'), 'w', encoding='utf-8') as f:
				json.dump(summary, f, indent=1, sort_keys=True)
			return 1
		print('C# side %s' % why)

		mismatches = []
		pairs = collections.Counter()
		pairs_weighted = collections.Counter()
		fields = collections.Counter()
		for r, p, c, n in zip(rows, py, cs, counts):
			c = canonical(c)
			d = differs(p, c)
			if not d:
				continue
			mismatches.append({'tool': r['tool'], 'input': r['input'], 'count': n, 'python': p, 'csharp': c, 'differs': d})
			key = '%s -> %s' % (short({'category': p['category'], 'kind': p['kind']}), short({'category': c.get('category'), 'kind': c.get('kind')})
				if isinstance(c, dict) else 'unparsable')
			pairs[key] += 1
			pairs_weighted[key] += n
			for k in d:
				fields[k] += 1
		common.write_jsonl(os.path.join(out_dir, 'classify-mismatches.jsonl'), mismatches)
		summary.update({'csharp': why, 'mismatches': len(mismatches), 'mismatch_occurrences': sum(m['count'] for m in mismatches),
			'mismatch_pairs': dict(pairs), 'mismatch_fields': dict(fields)})
		with open(os.path.join(out_dir, 'classify-summary.json'), 'w', encoding='utf-8') as f:
			json.dump(summary, f, indent=1, sort_keys=True)
		print('mismatches: %d of %d unique calls (%d of %d occurrences) -> %s' % (len(mismatches), len(rows),
			summary['mismatch_occurrences'], sum(counts), os.path.join(out_dir, 'classify-mismatches.jsonl')))
		for key, n in pairs.most_common():
			print('  %5d (%d occurrences)  python %s' % (n, pairs_weighted[key], key))
		for k, n in fields.most_common():
			print('  field %-10s differs on %d' % (k, n))
		for m in sorted(mismatches, key=lambda m: -m['count'])[:EXAMPLES]:
			cmd = m['input'].get('command') if isinstance(m['input'], dict) and 'command' in m['input'] else json.dumps(m['input'])
			print('  e.g. %s x%d: %r\n       python %s | C# %s' % (m['tool'], m['count'], (cmd or '')[:110], short(m['python']),
				short(m['csharp']) if isinstance(m['csharp'], dict) else m['csharp']))
		return 1 if mismatches else 0
	finally:
		shutil.rmtree(state, ignore_errors=True)


if __name__ == '__main__':
	sys.exit(main())
