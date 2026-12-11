"""Start one independent interactive agent for Saved/Orchestration/briefs/<work>/brief.md.

Enforces the master-agent skill's *Dispatch rules*: a cap on live workers, only the user's existing canvas boxes,
a proper name per worker, and the worker rules appended to every brief.
"""
import argparse
import ctypes
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
from urllib.parse import quote

from astra import ROOT, WINDOWS_TERMINAL, clean_environment


CODEX_EFFORT = {'max': 'xhigh'}
# The editor is one serial lane: past this many workers they spend their time queueing for it rather than working.
MAX_LIVE_WORKERS = 6
STILL_ACTIVE = 259
PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
WORKER_RULES_MARK = '## Worker rules (from dispatch.py)'
WORKER_RULES = WORKER_RULES_MARK + '''
These come with every dispatched assignment (master-agent skill, *Dispatch rules*).
- One deliverable: this brief. When it is done, report and stop; do not pick up follow-up work on your own.
- A follow-up the user gives you in this window is batched into one change and one build, never a series of patch rounds.
- Reflected-header edits (UPROPERTY, UFUNCTION, USTRUCT, a new UCLASS) stay in a private shadow until the Master Agent
  sends PLACE NOW for a combined build, or until you hold a Build grant of your own. Never save one while another
  agent's build runs.
- Test only your own change, once, in the shortest run that answers it; regression checks go on
  Saved/Orchestration/regression-wanted.md for the push.
- Message other agents only when they cannot go on without it.
'''


def is_alive(pid):
    if not pid:
        return False
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    handle = kernel.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, int(pid))
    if not handle:
        return False
    try:
        code = ctypes.c_ulong()
        return bool(kernel.GetExitCodeProcess(handle, ctypes.byref(code))) and code.value == STILL_ACTIVE
    finally:
        kernel.CloseHandle(handle)


def live_workers(root):
    alive = []
    for receipt in (root / 'Saved/Orchestration/briefs').glob('*/launch.json'):
        try:
            assignment = json.loads(receipt.read_text(encoding='utf8'))
        except (OSError, ValueError):
            continue
        if is_alive(assignment.get('pid')):
            alive.append(assignment.get('title') or assignment.get('work'))
    return alive


def canvas_boxes():
    data = os.environ.get('AGENTMANAGER_DATA') or os.path.join(os.environ.get('LOCALAPPDATA', ''), 'AgentManager')
    try:
        with open(os.path.join(data, 'state.json'), encoding='utf-8-sig') as f:
            return [box.get('Name') for box in json.load(f).get('Canvas', {}).get('Categories', []) if box.get('Name')]
    except (OSError, ValueError):
        return None


def append_worker_rules(brief):
    text = brief.read_text(encoding='utf-8-sig')
    if WORKER_RULES_MARK not in text:
        brief.write_text(text.rstrip() + '\n\n' + WORKER_RULES, encoding='utf-8')


def launch(kind, work, inside=False, category=None, effort=None, title=None, over_cap=False):
    if not re.fullmatch(r'[a-z0-9]+(?:-[a-z0-9]+)*', work):
        raise ValueError('Use a lower-case, hyphenated assignment name.')
    root = Path(ROOT)
    relative = Path('Saved/Orchestration/briefs') / work / 'brief.md'
    brief = root / relative
    if not brief.is_file() or not brief.read_text(encoding='utf-8-sig').strip():
        raise ValueError(f'Missing or empty assignment: {brief}')
    executable = shutil.which(kind + '.exe')
    if not executable:
        raise FileNotFoundError(f'{kind}.exe is unavailable')
    receipt = brief.with_name('launch.json')
    tab_title = 'Work: ' + work
    if inside:
        assignment = json.loads(receipt.read_text(encoding='utf8'))
        # Windows Terminal can inherit its host's environment. Clean it at the actual CLI boundary too.
        prompt = (f'Assignment {work}. Read {relative.as_posix()} and carry it out in this project. '
                  f'After reading the brief, register with Tools/Orchestrator/orch.cmd --as work-{work} inbox work-{work}. '
                  'Check that inbox at handoffs for corrections. Use the normal project workflow for tasks and lane grants. '
                  f'Report your result or blocker to agent:master-agent using orch.cmd --as work-{work} msg '
                  f'--to agent:master-agent --file <report-path>. Include assignment {work} in the report.')
        if assignment.get('category'):
            # The canvas can read this from the opening prompt even before a transcript exists.
            prompt = f"Workstream [{quote(assignment['category'], safe=' ')}] " + prompt
        command = [executable]
        effort = assignment.get('effort')
        if kind == 'claude':
            command += ['-n', assignment.get('title') or work]
            if effort:
                command += ['--effort', effort]
        elif effort:
            command += ['-c', f'model_reasoning_effort="{CODEX_EFFORT.get(effort, effort)}"']
        worker = subprocess.Popen([*command, prompt], cwd=root, env=clean_environment())
        update = receipt.with_suffix('.tmp')
        assignment['pid'] = worker.pid
        update.write_text(json.dumps(assignment), encoding='utf8')
        update.replace(receipt)
        return worker.wait()
    if receipt.exists():
        print(f'Already dispatched or starting. Check {receipt} and the existing card.')
        return 0
    if not title or not title.strip():
        raise ValueError('Give the worker a proper name with --title "Job Name".')
    boxes = canvas_boxes()
    if category and boxes is not None and category.lower() not in (box.lower() for box in boxes):
        raise ValueError(f'"{category}" is not one of the canvas boxes ({", ".join(boxes)}). '
                         'Use an existing one; dispatch never creates boxes.')
    alive = live_workers(root)
    if len(alive) >= MAX_LIVE_WORKERS and not over_cap:
        raise ValueError(f'{len(alive)} dispatched workers are alive ({", ".join(alive)}), the cap is {MAX_LIVE_WORKERS}. '
                         'Stage this one and launch it when a slot frees; --over-cap only when the person asks.')
    append_worker_rules(brief)
    try:
        with receipt.open('x', encoding='utf8') as f:
            json.dump({'kind': kind, 'work': work, 'title': title.strip(), 'pid': None, 'category': category,
                       'effort': effort}, f)
    except FileExistsError:
        print(f'Already dispatched or starting. Check {receipt} and the existing card.')
        return 0
    # Only the assignment slug goes through wt. All user-supplied brief text stays in the file.
    args = [WINDOWS_TERMINAL, '-w', 'new', 'new-tab', '--title', tab_title, '-d', str(root),
            sys.executable, str(Path(__file__).resolve()), kind, work, '--inside']
    try:
        started = subprocess.Popen(args, cwd=root, env=clean_environment())
    except OSError:
        receipt.unlink()
        raise
    try:
        code = started.wait(timeout=2)
    except subprocess.TimeoutExpired:
        # A terminal host may outlive its initial command. The worker PID is the handoff receipt.
        code = 0
    print(f'Check {receipt} and Agent Manager for {work}.')
    return code


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('kind', choices=['claude', 'codex'])
    parser.add_argument('work')
    parser.add_argument('--category', help='Agent Manager canvas category for this workstream')
    parser.add_argument('--effort', choices=['low', 'medium', 'high', 'xhigh', 'max'],
                        help='Reasoning effort for the worker (a Codex gets max as xhigh)')
    parser.add_argument('--title', help='The worker\'s name on its card and window, the words a person would use for the job')
    parser.add_argument('--over-cap', action='store_true', help=f'Launch past MAX_LIVE_WORKERS ({MAX_LIVE_WORKERS}); only when the person asks')
    parser.add_argument('--inside', action='store_true', help=argparse.SUPPRESS)
    args = parser.parse_args()
    try:
        sys.exit(launch(args.kind, args.work, args.inside, args.category, args.effort, args.title, args.over_cap))
    except ValueError as refusal:
        print('REFUSED: ' + str(refusal))
        sys.exit(2)
