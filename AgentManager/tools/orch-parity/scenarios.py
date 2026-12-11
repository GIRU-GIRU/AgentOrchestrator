"""Scripted multi-agent scenarios for scenario_parity.py.

Actors
  user    no agent in its process tree (a host whose parent has exited): the user's own terminal or the editor button
  A, B    CLI agents without hooks: `--owner orchtest:A --owner-pid <pid of a sleeping child>` from the user's host,
          so their kind is `other`; killing the sleeper is a crashed agent
  H, H2   hooked Claude sessions: hosts running under a copy of python.exe named claude.exe, so hooks and CLI calls
          from them resolve to owner claude:<host pid>:<start ticks> in both implementations, wherever the harness runs

Placeholders in argv and payload strings: {{var}} / {{var:8}} (a value captured from an earlier step's stdout, per
implementation), {{file:name}} (a file the scenario wrote), {{project}} (the project root).

What the scenarios leave out, and why: see README.md, *What the scenarios do not cover*.
"""
import os

import common

PROJECT = common.PROJECT
BUILD = ('"C:/UE/Engine/Build/BatchFiles/Build.bat" MyGameEditor Win64 Development '
	'-Project="C:/x/MyGame.uproject" -waitmutex')
EDITOR_LAUNCH = '& "C:\\UE\\UnrealEditor.exe" "C:\\x\\MyGame.uproject" -log'
PROBE_FILE = os.path.join(PROJECT, 'Source', 'MyGame', 'ParityProbe_Zzz.cpp')
ID = r'id=([0-9a-f]{32})'
TASK = r'TASK ([0-9a-f]{8}) started'


class Cli(object):
	def __init__(self, actor, *argv, capture=None, compare='full', expect=None, about=''):
		self.actor, self.argv, self.capture, self.compare, self.expect, self.about = actor, list(argv), capture or {}, compare, expect, about


class Hook(object):
	def __init__(self, actor, event, compare='full', expect=None, about='', **payload):
		self.actor, self.event, self.payload, self.compare, self.expect, self.about = actor, event, payload, compare, expect, about
		self.capture = {}


class Kill(object):
	def __init__(self, actor, about=''):
		self.actor, self.about = actor, about


class WriteFile(object):
	def __init__(self, name, text, about=''):
		self.name, self.text, self.about = name, text, about


class Sql(object):
	"""Runs on both worlds' orch.db directly: how a scenario ages a row past a limit nobody can wait out."""
	def __init__(self, statement, about=''):
		self.statement, self.about = statement, about


class Scenario(object):
	def __init__(self, name, about, steps, seed='default'):
		self.name, self.about, self.steps, self.seed = name, about, steps, seed


def pre(actor, tool, tool_input, **kw):
	return Hook(actor, 'PreToolUse', tool_name=tool, tool_input=tool_input, tool_use_id='toolu_parity', **kw)


def post(actor, tool, tool_input, tool_response=None, **kw):
	return Hook(actor, 'PostToolUse', tool_name=tool, tool_input=tool_input, tool_response=tool_response or {}, tool_use_id='toolu_parity', **kw)


def bash(command):
	return {'command': command, 'description': 'parity probe'}


DENY = (0, 'permissionDecision')
OK = (0, None)


SCENARIOS = [
	Scenario('schema', 'A fresh, empty state dir: each implementation creates orch.db itself (schema, meta) and the feeds.', [
		Cli('user', 'status', expect=(0, 'grants: none')),
		Cli('A', 'heartbeat', expect=(0, 'OK')),
		Cli('A', 'task', 'list', expect=(0, 'no open tasks')),
		Cli('user', 'status', '--json', expect=(0, '"orchestrator"')),
	], seed='empty'),


	Scenario('queue', 'Acquire granted / waiting / --id re-wait / finish / cancel on the Deploy resource (no lane, so no editor or occupant can interfere).', [
		Cli('A', 'acquire', '--kind', 'Deploy', '--purpose', 'A: package the client', '--requirements', 'nothing else running',
			'--minutes', '20', '--wait', '0', '--keep-processes', capture={'gA': ID}, expect=(0, 'GRANTED')),
		Cli('B', 'acquire', '--kind', 'Deploy', '--purpose', 'B: package the server', '--wait', '0', '--keep-processes',
			capture={'gB': ID}, expect=(3, 'WAITING #1')),
		Cli('B', 'acquire', '--id', '{{gB:8}}', '--wait', '0', expect=(3, 'WAITING #1')),
		Cli('A', 'acquire', '--id', '{{gB:8}}', '--wait', '0', expect=(2, 'belongs to orchtest:B')),
		Cli('A', 'acquire', '--id', 'deadbeef', '--wait', '0', expect=(2, 'you have no queued/active grant')),
		Cli('A', 'acquire', '--kind', 'Deploy', '--wait', '0', expect=(2, '--purpose')),
		Cli('user', 'status', '--history', '3', expect=(0, 'QUEUED   #1')),
		Cli('A', 'finish', '--id', '{{gA:8}}', '--evidence', 'nothing in flight', '--keep-processes', expect=(0, 'FINISHED')),
		Cli('B', 'acquire', '--id', '{{gB:8}}', '--wait', '0', expect=(0, 'GRANTED')),
		Cli('A', 'queue', '--kind', 'Deploy', '--purpose', 'A: again', '--keep-processes', capture={'gA2': ID}, expect=(3, 'WAITING #1')),
		Cli('A', 'cancel', '--id', '{{gA2:8}}', expect=(0, 'CANCELLED')),
		Cli('A', 'cancel', expect=(2, 'no matching grant')),
		Cli('B', 'finish', '--keep-processes', expect=(0, 'FINISHED')),
		Cli('user', 'status', expect=(0, 'grants: none')),
		Cli('user', 'status', '--json'),
	]),

	Scenario('deadlock', 'Waiting while holding a different grant is refused.', [
		Cli('B', 'acquire', '--kind', 'Build', '--purpose', 'B: full editor build', '--wait', '0', '--keep-processes', expect=(0, 'GRANTED')),
		Cli('A', 'acquire', '--kind', 'Deploy', '--purpose', 'A: deploy', '--wait', '0', '--keep-processes', expect=(0, 'GRANTED')),
		Cli('A', 'acquire', '--kind', 'Build', '--purpose', 'A: build as well', '--wait', '0', expect=(2, 'deadlock')),
		Cli('user', 'status'),
		Cli('A', 'finish', '--keep-processes', expect=(0, 'FINISHED')),
		Cli('B', 'finish', '--keep-processes', expect=(0, 'FINISHED')),
		Cli('user', 'status', expect=(0, 'grants: none')),
	]),

	Scenario('crash', 'An agent process dies while queued and holding tasks: its queue entry is abandoned and its tasks orphaned.', [
		Cli('A', 'acquire', '--kind', 'Deploy', '--purpose', 'A: deploy', '--wait', '0', '--keep-processes', expect=(0, 'GRANTED')),
		Cli('B', 'acquire', '--kind', 'Deploy', '--purpose', 'B: deploy next', '--wait', '0', '--keep-processes', expect=(3, 'WAITING #1')),
		Cli('B', 'task', 'start', 'B long job', '--next', 'wait for the deploy', capture={'tB': TASK}, expect=(0, 'started')),
		Cli('B', 'task', 'start', 'B question', '--next', 'ask', capture={'tB2': TASK}, expect=(0, 'started')),
		Cli('B', 'task', 'block', '{{tB2:8}}', '--on', 'user', '--why', 'which map?', expect=(0, 'block')),
		Kill('B', about='B crashes'),
		Cli('user', 'reap', expect=(0, 'GRANT')),
		Cli('user', 'task', 'list', expect=(1, 'cannot tell which agent')),
		Cli('A', 'task', 'list', expect=(0, 'orphaned')),
		Cli('A', 'task', 'claim', '{{tB:8}}', expect=(0, 'claim')),
		Cli('A', 'finish', '--keep-processes', expect=(0, 'FINISHED')),
		Cli('user', 'status'),
	]),

	Scenario('hold', 'The user takes the editor from a terminal (no agent ancestor); an agent is refused; queued and holding agents are paused and told.', [
		Cli('A', 'acquire', '--kind', 'Build', '--purpose', 'A: verify the menu', '--wait', '0', '--keep-processes', capture={'gA': ID}, expect=(0, 'GRANTED')),
		Cli('B', 'acquire', '--kind', 'Build', '--purpose', 'B: build', '--wait', '0', '--keep-processes', capture={'gB': ID}, expect=(3, 'WAITING #1')),
		Cli('H', 'hold', 'on', expect=(2, 'only the user')),
		Cli('user', 'hold', 'on', '--reason', 'tuning the menu BP', '--source', 'editor', expect=(0, 'HELD')),
		Cli('user', 'hold', 'status', expect=(0, 'HELD')),
		Cli('A', 'hold', 'wait', '--wait', '0', expect=(3, 'STILL HELD')),
		Cli('B', 'acquire', '--id', '{{gB:8}}', '--wait', '0', expect=(3, 'has taken the editor')),
		Cli('A', 'guard', '--operation', 'PieStart', expect=(2, 'taken the editor')),
		Cli('A', 'guard', '--operation', 'Inspect', expect=(0, 'ALLOWED')),
		Cli('user', 'status', expect=(0, 'HOLD')),
		Cli('user', 'hold', 'status', '--json', expect=(0, '"on": true')),
		Cli('user', 'hold', 'off', expect=(0, 'RELEASED')),
		Cli('A', 'inbox', expect=(0, 'released the editor')),
		Cli('A', 'hold', 'wait', '--wait', '0', expect=(0, 'RELEASED')),
		Cli('A', 'finish', '--keep-processes', expect=(0, 'FINISHED')),
		Cli('B', 'acquire', '--id', '{{gB:8}}', '--wait', '0', expect=(0, 'GRANTED')),
		Cli('B', 'inbox', expect=(0, 'taken the editor')),
		Cli('B', 'finish', '--keep-processes', expect=(0, 'FINISHED')),
		Cli('user', 'hold', 'off', expect=(0, 'RELEASED')),
		Cli('user', 'hold', expect=(0, 'last hold released')),
	]),

	Scenario('tasks', 'The task ledger: start / update / block / test / list / handoff / done / cancel and its refusals.', [
		Cli('A', 'task', 'start', 'Fix the menu layout', '--next', 'build the editor', '--files', 'Source/MyGame/Menu.cpp', capture={'tA': TASK}, expect=(0, 'started')),
		Cli('A', 'task', 'start', expect=(2, 'needs a title')),
		Cli('A', 'task', 'update', expect=(2, 'needs a task id')),
		Cli('A', 'task', 'update', 'zzzzzzzz', expect=(2, 'matches 0 tasks')),
		Cli('A', 'task', 'update', '{{tA:8}}', '--next', 'rebuild and test', expect=(0, 'update')),
		Cli('A', 'task', 'block', '{{tA:8}}', '--on', 'user', '--why', 'which map?', expect=(0, 'block')),
		Cli('A', 'task', 'list', expect=(0, 'blocked on user')),
		Cli('A', 'task', 'test', '{{tA:8}}', '--why', 'open the menu in PIE', expect=(0, 'test')),
		Cli('A', 'task', 'list', expect=(0, 'blocked on user-test: open the menu in PIE')),
		Cli('B', 'task', 'update', '{{tA:8}}', '--next', 'mine now', expect=(2, 'claim it first')),
		Cli('A', 'task', 'handoff', '{{tA:8}}', '--note', 'B finishes the test', '--to', 'orchtest:B', expect=(0, 'handoff')),
		Cli('B', 'inbox', expect=(0, 'was handed to you')),
		Cli('B', 'task', 'done', '{{tA:8}}', '--evidence', 'tested in PIE', expect=(0, 'done')),
		Cli('A', 'task', 'start', 'Second job', '--next', 'later', capture={'tA2': TASK}, expect=(0, 'started')),
		Cli('A', 'task', 'handoff', '{{tA2:8}}', '--note', 'anyone may take it', expect=(0, 'handoff')),
		Cli('A', 'task', 'list', expect=(0, 'handoff: anyone')),
		Cli('A', 'task', 'cancel', '{{tA2:8}}', '--why', 'dropped', expect=(0, 'cancel')),
		Cli('A', 'task', 'list', expect=(0, 'no open tasks')),
		Cli('A', 'task', 'list', '--all', expect=(0, 'Fix the menu layout')),
		Cli('user', 'status'),
	]),

	Scenario('age-out', 'A task with no live owner and no update for TASK_AGE_OUT_DAYS closes itself, keeps its row, and a claim brings it back; a live owner keeps its own.', [
		Cli('A', 'task', 'start', 'Gone with its owner', '--next', 'keep this note', capture={'tA': TASK}, expect=(0, 'started')),
		Cli('B', 'task', 'start', 'Still with a live owner', capture={'tB': TASK}, expect=(0, 'started')),
		Kill('A'),
		Cli('user', 'reap'),
		Sql('UPDATE tasks SET updated=updated-1300000', about='fifteen days pass'),
		Cli('B', 'heartbeat'),
		Cli('user', 'reap', expect=(0, 'Still with a live owner')),
		Cli('B', 'task', 'list', expect=(0, 'Still with a live owner')),
		Cli('B', 'task', 'list', '--all', expect=(0, 'expired')),
		Cli('B', 'task', 'claim', '{{tA:8}}', expect=(0, 'claim')),
		Cli('B', 'task', 'list', expect=(0, 'keep this note')),
		Cli('user', 'reap'),
		Cli('user', 'status', expect=(0, 'Gone with its owner')),
		Cli('user', '--as', 'quiet-agent', 'inbox', 'parity-age', expect=(0, 'You are on the parity-age channel')),
		Sql("UPDATE owners SET last_active=last_active-1300000 WHERE owner='agent:quiet-agent'", about='it says nothing for fifteen days'),
		Cli('user', 'reap'),
		Cli('B', 'msg', '--to', 'parity-age', 'still on the channel', expect=(0, 'agent:quiet-agent')),
		Cli('user', '--as', 'quiet-agent', 'inbox', expect=(0, 'still on the channel')),
		Cli('user', 'reap'),
	]),

	Scenario('messages', 'The AI bridge: names, direct messages, a channel backlog, joining, draining, --file, --as, and a hook delivering a message.', [
		Cli('A', 'name', 'Alpha Agent', expect=(0, 'NAMED')),
		Cli('B', 'msg', '--to', 'alpha agent', 'hello from B', expect=(0, 'SENT to orchtest:A')),
		Cli('B', 'msg', '--to', 'codex:1:2', 'nobody home', expect=(2, 'no agent')),
		Cli('B', 'msg', '--to', 'orchtest:A', '', expect=(2, 'needs some text')),
		Cli('A', 'msg', '--to', 'Parity-Work', 'first on the channel \u2192 with an arrow', expect=(0, 'backlog')),
		Cli('B', 'inbox', 'parity-work', expect=(0, 'You are on the parity-work channel')),
		WriteFile('reply.txt', 'line one of the reply\nline two \u2192 three\n'),
		Cli('B', 'msg', '--to', 'parity-work', '--file', '{{file:reply.txt}}', expect=(0, 'SENT to orchtest:A')),
		Cli('A', 'inbox', expect=(0, 'Message from')),
		Cli('A', 'inbox', 'parity-work', expect=(0, 'inbox empty')),
		Cli('A', 'inbox', expect=(0, 'inbox empty')),
		Hook('H', 'SessionStart', source='startup', session_id='sess-H', cwd=PROJECT, transcript_path=''),
		Cli('H', 'inbox', 'parity-work', expect=(0, 'You are on the parity-work channel')),
		Cli('user', '--as', 'Parity Bot', 'msg', '--to', 'parity-work', 'a bot joins', expect=(0, 'SENT to')),
		Cli('A', 'msg', '--to', 'parity-work', 'to everyone on it', expect=(0, 'SENT to orchtest:B')),
		post('H', 'Read', {'file_path': os.path.join(PROJECT, 'CLAUDE.md')}, session_id='sess-H', cwd=PROJECT, transcript_path='',
			expect=(0, 'additionalContext')),
		Cli('B', 'inbox', '--wait', '0', expect=(0, 'Message on parity-work')),
		Cli('user', 'status'),
	]),

	Scenario('hooks', 'A hooked session: session brief, prompt title, readers, lane commands refused while a CLI agent holds the lane, an implicit grant, Stop block text, permission wait, SessionEnd.', [
		Hook('H', 'SessionStart', source='startup', session_id='sess-H', cwd=PROJECT, transcript_path='', expect=(0, 'additionalContext')),
		Hook('H', 'UserPromptSubmit', prompt='fix the   menu\n lock bar please', session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK),
		pre('H', 'Bash', bash('grep -rn "Build.bat" Source'), session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK),
		post('H', 'Bash', bash('grep -rn "Build.bat" Source'), {'stdout': '', 'stderr': ''}, session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK),
		Cli('A', 'acquire', '--kind', 'Build', '--purpose', 'A: full build', '--wait', '0', '--keep-processes', capture={'gA': ID}, expect=(0, 'GRANTED')),
		pre('H', 'Bash', bash(BUILD), session_id='sess-H', cwd=PROJECT, transcript_path='', expect=DENY),
		pre('H', 'PowerShell', {'command': EDITOR_LAUNCH}, session_id='sess-H', cwd=PROJECT, transcript_path='', expect=DENY),
		pre('H', 'mcp__unreal-mcp__call_tool', {'toolset': 'editor', 'tool': 'IsPIERunning', 'arguments': {}}, session_id='sess-H',
			cwd=PROJECT, transcript_path='', expect=OK),
		post('H', 'mcp__unreal-mcp__call_tool', {'toolset': 'editor', 'tool': 'IsPIERunning', 'arguments': {}}, {'result': 'false'},
			session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK),
		pre('H', 'mcp__unreal-mcp__call_tool', {'toolset': 'actors', 'tool': 'spawn_actor', 'arguments': {'class': 'PointLight'}},
			session_id='sess-H', cwd=PROJECT, transcript_path='', expect=DENY),
		pre('H', 'Bash', bash(BUILD + ' -singlefile="C:/x/A.cpp"'), session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK),
		post('H', 'Bash', bash(BUILD + ' -singlefile="C:/x/A.cpp"'), {'stdout': 'Result: Succeeded'}, session_id='sess-H', cwd=PROJECT,
			transcript_path='', expect=OK),
		Cli('A', 'finish', '--keep-processes', expect=(0, 'FINISHED')),
		pre('H', 'Bash', bash(BUILD), session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK, about='lane free: implicit Build grant'),
		Cli('user', 'status', expect=(0, 'command: ')),
		post('H', 'Bash', bash(BUILD), {'stdout': 'Result: Succeeded'}, session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK),
		Cli('user', 'status', expect=(0, 'grants: none')),
		Cli('H', 'acquire', '--kind', 'Deploy', '--purpose', 'H: deploy the server', '--wait', '0', '--keep-processes', capture={'gH': ID}, expect=(0, 'GRANTED')),
		Cli('H', 'task', 'start', 'H task', '--next', 'deploy it', capture={'tH': TASK}, expect=(0, 'started')),
		Hook('H', 'Stop', stop_hook_active=False, session_id='sess-H', cwd=PROJECT, transcript_path='', expect=(0, '"decision": "block"')),
		Hook('H', 'Stop', stop_hook_active=True, session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK),
		Hook('H', 'Notification', notification_type='permission_prompt', message='Claude needs your permission to use Bash',
			session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK),
		Cli('user', 'status', '--json'),
		Hook('H', 'UserPromptSubmit', prompt='go on', session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK),
		Cli('H', 'finish', '--keep-processes', expect=(0, 'FINISHED')),
		Hook('H', 'SessionEnd', reason='other', session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK),
		Cli('user', 'status', expect=(0, 'orphaned')),
	]),

	Scenario('revert-blame', 'Two hooked sessions: p4 revert of a file a live session edits is refused, a wildcard revert too, and a failed build is blamed on the file\'s editor.', [
		pre('H', 'Write', {'file_path': PROBE_FILE, 'content': '// parity'}, session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK),
		post('H', 'Write', {'file_path': PROBE_FILE, 'content': '// parity'}, {'type': 'create'}, session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK),
		pre('H2', 'Bash', bash('p4 revert Source/MyGame/ParityProbe_Zzz.cpp'), session_id='sess-H2', cwd=PROJECT, transcript_path='', expect=DENY),
		pre('H2', 'Bash', bash('p4 revert //stream/main/MyGame/...'), session_id='sess-H2', cwd=PROJECT, transcript_path='', expect=DENY),
		pre('H2', 'Bash', bash('p4 edit Source/MyGame/Other.cpp'), session_id='sess-H2', cwd=PROJECT, transcript_path='', expect=OK,
			about='P4 mutex: implicit P4 grant'),
		post('H2', 'Bash', bash('p4 edit Source/MyGame/Other.cpp'), {'stdout': 'opened for edit'}, session_id='sess-H2', cwd=PROJECT,
			transcript_path='', expect=OK),
		pre('H2', 'Bash', bash(BUILD), session_id='sess-H2', cwd=PROJECT, transcript_path='', expect=OK),
		post('H2', 'Bash', bash(BUILD), {'stdout': '%s(12): error C2065: x undeclared\nResult: Failed' % PROBE_FILE},
			session_id='sess-H2', cwd=PROJECT, transcript_path='', expect=(0, 'not by you')),
		post('H', 'Read', {'file_path': os.path.join(PROJECT, 'CLAUDE.md')}, session_id='sess-H', cwd=PROJECT, transcript_path='',
			expect=(0, 'failed on files you are editing')),
		Cli('user', 'status'),
	]),

	Scenario('patch-note', 'The PLAN line on a lane grant, and the note to a holder that changes a script or C++ with someone queued: once per grant, never a refusal.', [
		Hook('H', 'UserPromptSubmit', prompt='hold the lane', session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK),
		Cli('H', 'acquire', '--kind', 'Build', '--purpose', 'H: build and run', '--wait', '0', '--keep-processes', capture={'gH': ID}, expect=(0, 'PLAN: one prepared run')),
		post('H', 'Edit', {'file_path': 'C:/x/harness.py'}, session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK, about='nobody queued'),
		Cli('A', 'acquire', '--kind', 'Build', '--purpose', 'A: next', '--wait', '0', '--keep-processes', capture={'gA': ID}, expect=(3, 'WAITING #1')),
		post('H', 'Edit', {'file_path': 'C:/x/notes.md'}, session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK, about='not a script'),
		pre('H', 'Write', {'file_path': 'C:/x/harness.py'}, session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK, about='a note never refuses'),
		post('H', 'Write', {'file_path': 'C:/x/harness.py'}, session_id='sess-H', cwd=PROJECT, transcript_path='', expect=(0, 'You hold the lane')),
		post('H', 'Edit', {'file_path': 'C:/x/Fighter.cpp'}, session_id='sess-H', cwd=PROJECT, transcript_path='', expect=OK, about='once per grant'),
		Cli('user', 'status', '--json'),
		Cli('H', 'finish', '--id', '{{gH:8}}', '--evidence', 'built', '--keep-processes', expect=(0, 'FINISHED')),
		Cli('A', 'acquire', '--id', '{{gA:8}}', '--wait', '0', expect=(0, 'PLAN: one prepared run')),
		Cli('A', 'finish', '--keep-processes', expect=(0, 'FINISHED')),
		Cli('user', 'status', expect=(0, 'grants: none')),
	]),

	Scenario('restart', 'A resumed session under a new owner keeps its channels and undelivered mail; a bare name reaches its agent, not a new channel.', [
		Hook('H', 'SessionStart', source='startup', session_id='sess-R', cwd=PROJECT, transcript_path=''),
		Cli('H', 'inbox', 'parity-bridge', expect=(0, 'You are on the parity-bridge channel')),
		Cli('user', '--as', 'astra-parity', 'inbox', 'parity-bridge', expect=(0, 'You are on the parity-bridge channel')),
		Cli('A', 'msg', '--to', 'astra-parity', 'by bare name', expect=(0, 'SENT to agent:astra-parity')),
		Cli('user', '--as', 'astra-parity', 'inbox', expect=(0, 'by bare name')),
		Cli('A', 'msg', '--to', 'agent:nobody-here', 'x', expect=(2, 'no agent')),
		Kill('H', about='H dies with the PC'),
		Cli('user', 'reap'),
		Cli('user', '--as', 'astra-parity', 'msg', '--to', 'parity-bridge', 'sent while it was down', expect=(0, 'SENT to')),
		Hook('H2', 'SessionStart', source='resume', session_id='sess-R', cwd=PROJECT, transcript_path='', expect=(0, 'sent while it was down')),
		Cli('user', '--as', 'astra-parity', 'msg', '--to', 'parity-bridge', 'after the restart', expect=(0, 'SENT to')),
		post('H2', 'Read', {'file_path': os.path.join(PROJECT, 'CLAUDE.md')}, session_id='sess-R', cwd=PROJECT, transcript_path='', expect=(0, 'after the restart')),
		Cli('A', 'msg', '--to', 'parity-new-work', 'a new channel', expect=(0, 'a new channel')),
		Cli('user', 'status'),
	]),

	Scenario('reorder', 'Reorder counts what queue_position counts, a no-op changes nothing, an ambiguous prefix is refused; a handed-over grant starts a fresh turn.', [
		Cli('A', 'acquire', '--kind', 'Deploy', '--purpose', 'A holds deploy', '--wait', '0', '--keep-processes', capture={'gA': ID}, expect=(0, 'GRANTED')),
		Cli('B', 'acquire', '--kind', 'Build', '--purpose', 'B holds the lane', '--wait', '0', '--keep-processes', capture={'gB': ID}, expect=(0, 'GRANTED')),
		Cli('H', 'acquire', '--kind', 'Deploy', '--purpose', 'H queues for deploy', '--wait', '0', '--keep-processes', capture={'gD': ID}, expect=(3, 'WAITING #1')),
		Cli('H2', 'acquire', '--kind', 'Build', '--purpose', 'H2 queues for the lane', '--wait', '0', '--keep-processes', capture={'gL': ID}, expect=(3, 'WAITING #1')),
		Cli('A', 'reorder', '--id', '{{gL:8}}', '--to', '1', '--reason', 'no-op', expect=(0, 'already there')),
		Cli('A', 'reorder', '--id', '', '--to', '1', '--reason', 'every id matches', expect=(2, 'matches 2')),
		Cli('A', 'reorder', '--id', 'deadbeef', '--to', '1', '--reason', 'none', expect=(2, 'no queued grant')),
		Cli('user', 'status', expect=(0, 'QUEUED   #1')),
		Cli('B', 'transfer', '--id', '{{gB:8}}', '--to', 'orchtest:A', expect=(0, 'TRANSFERRED')),
		Cli('user', 'status', '--json'),
		Cli('A', 'finish', '--id', '{{gB:8}}', '--keep-processes', expect=(0, 'FINISHED')),
		Cli('A', 'finish', '--id', '{{gA:8}}', '--keep-processes', expect=(0, 'FINISHED')),
		Cli('H', 'cancel', '--id', '{{gD:8}}', expect=(0, 'CANCELLED')),
		Cli('H2', 'cancel', '--id', '{{gL:8}}', expect=(0, 'CANCELLED')),
		Cli('user', 'status', expect=(0, 'grants: none')),
	]),

	Scenario('misc', 'Legacy phase commands and guard, transfer, recover, queue, the shared Test lane, --as, config, reap and usage errors.', [
		Cli('B', 'heartbeat', expect=(0, 'OK')),
		Cli('user', 'heartbeat', expect=(1, 'cannot tell which agent')),
		Cli('user', '--as', 'Parity Bot', 'heartbeat', expect=(0, 'OK')),
		Cli('A', 'guard', '--operation', 'Work', expect=(2, 'hold no editor/build lane grant')),
		Cli('A', 'guard', '--operation', 'Inspect', expect=(0, 'ALLOWED')),
		Cli('A', 'acquire', '--kind', 'Build', '--purpose', 'A: verify the menu', '--minutes', '30', '--wait', '0', '--keep-processes',
			capture={'gA': ID}, expect=(0, 'GRANTED')),
		Cli('A', 'ready', '--id', '{{gA:8}}', '--code-evidence', 'compiled', '--blueprint-evidence', 'BP wired', '--map', '/Game/Maps/Menu', expect=(0, '| ready |')),
		Cli('A', 'guard', '--operation', 'Compile', expect=(0, 'ALLOWED')),
		Cli('A', 'begin', '--id', '{{gA:8}}', expect=(0, '| running |')),
		Cli('A', 'guard', '--operation', 'Compile', expect=(2, 'your PIE is running')),
		Cli('A', 'prepare', '--id', '{{gA:8}}', '--evidence', 'PIE stopped', expect=(0, '| preparing |')),
		Cli('A', 'guard', '--operation', 'PieStart', expect=(0, 'ALLOWED')),
		Cli('A', 'heartbeat', '--id', '{{gA:8}}', expect=(0, 'OK')),
		Cli('A', 'transfer', '--id', '{{gA:8}}', '--to', 'orchtest:nobody', expect=(2, 'not a live, working agent')),
		Cli('A', 'transfer', '--id', '{{gA:8}}', '--to', 'orchtest:B', expect=(0, 'TRANSFERRED')),
		Cli('A', 'finish', '--id', '{{gA:8}}', expect=(2, 'belongs to orchtest:B')),
		Cli('B', 'inbox', expect=(0, 'handed you its Build grant')),
		Cli('B', 'finish', '--id', '{{gA:8}}', '--keep-processes', '--evidence', 'done', expect=(0, 'FINISHED')),
		Cli('A', 'acquire', '--kind', 'Deploy', '--purpose', 'A: upload', '--wait', '0', '--keep-processes', capture={'gD': ID}, expect=(0, 'GRANTED')),
		Cli('B', 'recover', '--id', '{{gD:8}}', expect=(2, 'REFUSED')),
		Cli('B', 'recover', '--id', '{{gD:8}}', '--handoff-confirmed', '--reason', 'parity check', expect=(0, 'RECOVERED')),
		Cli('B', 'recover', '--id', 'deadbeef', expect=(0, 'Nothing to recover')),
		Cli('A', 'queue', '--kind', 'Test', '--purpose', 'A: run the server', '--keep-processes', expect=(0, 'GRANTED')),
		Cli('B', 'acquire', '--kind', 'Test', '--purpose', 'B: run a client', '--wait', '0', '--keep-processes', expect=(0, 'GRANTED')),
		Cli('user', 'status'),
		Cli('A', 'finish', '--keep-processes', expect=(0, 'FINISHED')),
		Cli('B', 'finish', '--keep-processes', expect=(0, 'FINISHED')),
		Cli('user', 'config', 'resurrect', 'off', expect=(0, 'resurrect=off')),
		Cli('user', 'reap', expect=(0, 'resurrection off')),
		Cli('user', 'acquire', '--kind', 'Bogus', compare='code', expect=(2, None)),
		Cli('user', compare='code', expect=(0, None), about='no subcommand: help'),
		Cli('user', 'status', '--json'),
	]),
]
