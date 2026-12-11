# orch parity harness

Proves the C# orchestrator (`orch.exe`, projects `AgentManager.Orchestrator` + `Orch`) behaves like the Python original,
this repository's `.claude/scripts/orch/orch.py`. Python 3.13 stdlib only, Windows. It runs against whatever the C# side
has so far and says what fails.

Paths and names, each with an environment override: the project root is the repository root (`ORCH_PARITY_PROJECT`),
orch.py is its `.claude/scripts/orch` (`ORCH_PARITY_ORCH_DIR`), and both sides get `ORCH_UPROJECT=MyGame.uproject`
(`ORCH_PARITY_UPROJECT`), so the Unreal project names the classifier uses are the same on both and need no `.uproject` on
disk. The harness drops `ORCH_OWNER`, `ORCH_STATE`, `ORCH_SANDBOX`, `ORCH_SHADOW`, `ORCH_DEPLOY_PATTERN` and `UE_ROOT`
from its own environment before it starts either side.

Which `orch.exe` is tested: `--exe PATH`, else `Orch\publish\orch.exe` (what `publish-orch.cmd` writes), else the newest
dev build under `Orch\bin\*\*\orch.exe` (the harness says when it falls back).

## Part 1: classification on real traffic

```
python build_corpus.py        # ~8 s: out\corpus.jsonl from this machine's transcripts
python classify_parity.py     # orch.py classify_tool vs orch.exe debug-classify
```

`build_corpus.py` streams every Claude transcript (`~\.claude\projects\<project>\<session>.jsonl` and
`<session>\subagents\**\*.jsonl`: Bash and PowerShell `command`, every `mcp__unreal*` tool with its input) and every
Codex rollout (`~\.codex\sessions\**\rollout-*.jsonl`: `item_completed` `CommandExecution` argv, plus the older
`function_call` shell records). Files are opened read-only with read, write and delete sharing, and a line is skipped on a
byte test before any JSON parsing. A Codex PowerShell argv becomes tool `PowerShell` with its `-Command` script; Codex has
no hooks, so its commands are corpus only, under the tool name a Claude hook would carry. Duplicates are merged; the
output is `out\corpus.jsonl` (`{"tool", "input"}` per line, sorted), `out\corpus-counts.jsonl` (occurrences, same order)
and `out\corpus-stats.json`.

`classify_parity.py` imports orch.py as a module (`ORCH_STATE` = a temp dir, `ORCH_NO_DAEMON=1` and `ORCH_UPROJECT` set first, as
`tests\orch_test.py` does) and calls `classify_tool(tool, input, snapshot)` with an empty process snapshot. The C# side
gets the same lines on stdin; the contract agreed with the port:

```
orch.exe debug-classify    stdin:  {"tool": ..., "input": {...}}                     one JSON line per call
                           stdout: {"category": str|null, "kind": str|null, "flags": {...}}  one line per input
```

flags with sorted keys and values as Python gives them (`p4args` a list of tokens, booleans `true`), an empty process
snapshot, no state touched. Outputs: `out\classify-python.jsonl` (the expected answer for every line, a golden file for
xUnit), `out\classify-csharp.jsonl`, `out\classify-mismatches.jsonl` (`tool, input, count, python, csharp, differs`) and
`out\classify-summary.json`. Exit 0 all equal, 1 mismatches or C# broken, 3 C# not run.

`classify_tool` reads `ue_python.py` script headers from disk (the `ORCH: read-only` marker), so both sides must see the
same files: run both from the same checkout at the same time, which the script does.

## Part 2: scenario replay

```
python scenario_parity.py --list
python scenario_parity.py                  # every scenario, Python vs C#
python scenario_parity.py --scenario hold  # one (repeatable)
python scenario_parity.py --self-test      # orch.py on both sides: any difference is the harness or the machine
python scenario_parity.py --python-only    # just the golden transcript
```

Each scenario (`scenarios.py`) runs against two fresh copies of one seeded temp state dir, one per implementation, both
as real processes with `ORCH_NO_DAEMON=1`. Steps alternate (Python, C#, next step), so both see the machine at nearly
the same moment. Compared per step: exit code, stdout, stderr (after masking), and the whole `orch.db` (to find the first
step where the two diverge: a silent exit 0 looks like a silent hook allow). Compared after each scenario: every `orch.db`
table (columns, then rows), `orch-status.json`, `orch-mirror.json`, and the journal (kind and owner per line strictly,
text and column padding reported separately). JSON cells (`resources`, `evidence`, meta values) compare by value, and a
byte-level formatting difference is listed on its own (`db-json-format`), since some readers match the text.

Outputs: `out\scenario-diffs.txt` (readable), `out\scenario-report.json` (everything), `out\scenario-python.json` (the
masked Python transcript and final state of every scenario: golden data for the port's own tests). `--self-test` writes
`out\selftest-*`. Exit 0 all equal, 1 differences, 3 C# not run, 4 a Python expectation failed (see *Noise*).

### Scenarios

| name | covers |
|---|---|
| schema | a fresh empty state dir: each side creates `orch.db` itself (schema, meta) and both feeds |
| queue | acquire granted / waiting (`WAITING #1`, exit 3) / `--id` re-wait / someone else's id / unknown id / missing purpose / finish / queue / cancel, on Deploy |
| deadlock | holding Deploy and asking for a busy Build is refused |
| crash | a CLI agent's process dies while queued with tasks: queue entry abandoned, tasks orphaned, `reap`, an unidentified caller (exit 1), claim |
| hold | the user (no agent ancestor) takes and releases the hold; an agent is refused; holder and queued agent are paused, guard refused, `hold wait` STILL HELD (3) / RELEASED, the notices |
| tasks | start / update / block / list / handoff (to an owner and open) / done / cancel / `--all` and every refusal |
| age-out | a task with no live owner, aged by a `Sql` step past `TASK_AGE_OUT_DAYS`, closes itself and keeps its row; a live owner keeps its own; a claim brings one back |
| messages | `name`, direct by title, unknown owner id, empty text, a channel backlog, join text, `--file`, `--as`, three members, a hook delivering the message |
| hooks | SessionStart brief, prompt title, readers, lane commands (Bash, PowerShell, Unreal MCP) denied while a CLI agent holds the lane, `-singlefile` and `IsPIERunning` allowed, an implicit Build grant and its release, Stop block text, Notification, SessionEnd |
| revert-blame | `p4 revert` of a file a live session edits is denied, a wildcard revert too, the P4 mutex, and a failed build blamed on the file's editor |
| patch-note | the `PLAN:` line on a lane grant; a holder changing a script or C++ with someone queued gets one note per grant, never a refusal |
| restart | a resumed session under a new owner takes over its dead owner's channels and undelivered mail; a bare name reaches its agent, an `agent:` id nobody has is refused, a new channel says so |
| reorder | `--to` counts what `queue_position` counts, a no-op changes nothing, an ambiguous or unknown id is refused, a handed-over grant |
| misc | ready / begin / prepare / heartbeat / guard, transfer, recover (refused, confirmed, nothing), queue, the shared Test lane, `--as`, config, reap, usage errors (exit code only) |

### How agents are stood in for

- **A hooked Claude session (H, H2)** is a long-lived host process (`host.py serve`) running under a copy of
  `python.exe` named `claude.exe`. Hooks (`hook <Event>` with the JSON payload on stdin) and CLI calls run as its
  children, so both implementations walk the process tree, find that `claude.exe` first, and use owner
  `claude:<host pid>:<start ticks>`. That is the same tree for both, whether or not the harness itself runs under Claude,
  so the hook steps compare like for like and do not depend on the session running the harness.
- **CLI agents without hooks (A, B)** are `--owner orchtest:A --owner-pid <pid of a sleeping child>`, the recipe in
  orchestration.md, *Installation*. Killing the sleeper is a crashed agent.
- **The user** is `host.py orphan`: it starts the server and exits, so the server's parent is gone and nothing above it
  is an agent (`caller_is_agent` is false). `hold on/off` from there is the user's.
- The same hosts serve both implementations, so owner ids and pids are equal on both sides; they are still masked
  (`claude:<H>`, `<pid:A>`) so the golden files stay stable between runs.

### Masking

Grant and task ids become `<G#n>` / `<T#n>` by order of creation (full ids and 8-character prefixes), other 32-hex values
`<HEX32>`, ISO times `<TIME>`, epoch floats and time columns/keys `<T>` (zero stays zero: whether a time is set is
behaviour), `Ns ago` `<AGO>`, `held for Ns` `held for <DUR>`, the state dir `<STATE>`, `writerPid`, `cleanup_by` and the
daemon pid `<PID>`. `inbox` rows compare as a set: orch.py's `hold on` notifies `for o in set(affected)`, so their order
follows Python's per-process hash seed and differs between two runs of orch.py itself (the order one recipient reads its
messages in is still compared, through the step that prints them).

### Safety

Other agents use the live orchestrator, the real editor and real test processes while this runs:

- State is always a temp dir; the live `Saved\Orchestration` is refused outright. `ORCH_NO_DAEMON=1` on every call; a
  daemon that records itself anyway is killed and reported. The harness puts itself in a kill-on-close job without
  breakaway, so everything it starts dies with it, and it kills its hosts and sleepers explicitly.
- The Python side runs through `py_orch_shim.py`: orch.py's real `main()` in its own process with `editor_exec` (the PIE
  probe and PIE stop over remote execution) and `kill_tree` replaced by recorders. A Python step that reaches either
  stops the scenario's C# side at that step. None of the scenarios reaches them today.
- The C# side cannot be patched, so the scenarios avoid every path that talks to the editor or kills: the seed's
  `pie_probe` is stamped far in the future (no probe), no PIE or Editor grant is finished, no lane grant is reclaimed
  abnormally, every explicit grant carries `--keep-processes`, and `resurrect` is off in the seed. The harness also sets
  `ORCH_NO_EDITOR=1`, which the port honours (no remote execution, so no PIE probe or PIE stop) and orch.py ignores, so
  a C# bug on those paths can never reach the real editor.

### Noise

The machine's real Unreal processes are visible to both sides: `status` lists them, and another agent's running full
build (an unattributed UnrealBuildTool) makes the lane occupied in both temp worlds, so lane grants wait. The comparison
still holds like for like, but the scenario no longer runs as designed: the Python expectations of those steps fail (exit
4) and the report says a build was running. A build that starts or ends between a Python step and its C# twin can make
them disagree; the report notes when the machine changed during a scenario. `--self-test` shows what is left once the port
is taken out: with nothing changing on the machine it reports no differences.

### What the scenarios do not cover

Left out because they wait, race or reach outside the sandbox:

- **PreToolUse waits**: a lane command during a hold (`PAUSED`), behind an implicit or releasing holder, or a P4 command
  behind another P4 holder blocks in the hook for `IMPLICIT_WAIT` (90 s) / `P4_WAIT` (120 s) before it denies.
- **Grace periods**: the Stop grace reclaim (90 s), the head grace (120 s), `waiting-user` (5 min), hung tools (45 min),
  stale background shells (1 h), resume windows. Scenario steps stay well inside every one of them.
- **The PIE paths**: the probe, `status --probe`, `finish` of a PIE/Editor grant, `--keep-pie`, `release-pie`,
  `hold --stop-pie`, the stop after an abnormal reclaim, the orphaned-PIE rule. They talk to the real editor.
- **Test-process cleanup and attribution**: killing a grant's `-game` processes and the detached-launch rule need Unreal
  processes the harness would have to start; with real ones on the machine they would be someone else's.
- **The daemon and resurrection** (would launch `claude -p --resume`), **background tool shells** (owner states driven
  by shell children of the agent), the `run_hook` internal-error path, journal rotation, `acquire` waits longer than 0 s.
- `reconcile`'s shared 5 s throttle: a non-forced reconcile can run in one world and not the other when steps straddle
  it; scenarios rely on forced reconciles (`acquire`, `reap`, Stop) where it matters.

### Side effects on the machine

The fake `claude.exe` hosts live under `%TEMP%\orch-parity-*` only for the run. They are not in `~\.claude\sessions`,
which is where Agent Manager finds Claude sessions, and the live orchestrator only walks the ancestors of its own hook
processes, so neither sees them. Each run writes only `out\` and its temp dir.
