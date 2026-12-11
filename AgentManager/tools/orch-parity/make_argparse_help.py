"""Regenerates AgentManager.Orchestrator/Cli/argparse-help.json from orch.py's own parser, at 80 columns.

    python tools/orch-parity/make_argparse_help.py

The C# argparse port prints these texts as they are, so run this after any change to orch.py's build_parser. orch.py is
imported with a temporary ORCH_STATE, ORCH_SANDBOX and ORCH_NO_DAEMON, so nothing on the machine is read or touched.
"""
import json
import os
import sys
import tempfile

sys.dont_write_bytecode = True
HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, '..', '..', '..'))
ORCH_DIR = os.environ.get('ORCH_PARITY_ORCH_DIR') or os.path.join(REPO, '.claude', 'scripts', 'orch')
OUT = os.path.join(HERE, '..', '..', 'AgentManager.Orchestrator', 'Cli', 'argparse-help.json')

os.environ['ORCH_STATE'] = tempfile.mkdtemp(prefix='orch_help_')
os.environ['ORCH_SANDBOX'] = '1'
os.environ['ORCH_NO_DAEMON'] = '1'
os.environ['COLUMNS'] = '80'
sys.path.insert(0, ORCH_DIR)
import orch  # noqa: E402


def main():
	parser = orch.build_parser()
	texts = {'': {'usage': parser.format_usage(), 'help': parser.format_help()}}
	for action in parser._subparsers._group_actions:
		for name, sub in action.choices.items():
			texts[name] = {'usage': sub.format_usage(), 'help': sub.format_help()}
	with open(OUT, 'w', encoding='utf-8', newline='\n') as f:
		f.write(json.dumps(texts, indent=1) + '\n')
	print('wrote %d parsers to %s' % (len(texts), os.path.normpath(OUT)))


if __name__ == '__main__':
	main()
