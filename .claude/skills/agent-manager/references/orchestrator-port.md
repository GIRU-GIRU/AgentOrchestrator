The orchestrator is C#, and every agent in a host project runs it on every tool call: its shape, the contracts it keeps, how it is built, installed, tested and changed, and what is not faithful to the Python original it replaced. The lane rules it enforces are in `Tools/Orchestrator/orchestration.md` (its *The orchestrator's code* is the short version of this file).

## Shape

Library `AgentManager.Orchestrator` (rules, state, classification, Win32, the editor's remote execution) and the Native AOT exe `orch.exe` (project `Orch`); `orch.exe daemon` is the background ticker, its own process, never inside the app window, because reclaims must run with the window closed. It is a faithful port of a Python `orch.py`, which it replaced: its members keep that file's snake_case names, a comment that names `orch.py` or `orch_test.py` means that original, and Python's behaviour stays the spec for anything the code does not explain.

| `orch.py` area | C# |
|---|---|
| constants, schema, `connect`, `Tx`, meta, journal, notify, owners | `Orchestrator.cs`, `Core/OrchDb.cs`, `Core/DbRow.cs` |
| the project (`find_uproject`, `use_project`, `deploy_pattern`, `named_like_game`) | `Core/OrchProject.cs`; `OrchPaths.Info` holds the one for this run |
| the engine lookup (the same rules as `tools/engine_check.py`, which the Python editor tools keep using) | `Core/EngineCheck.cs` |
| processes, start ticks, command lines, idle time, `kill_tree` | `Core/Proc.cs`, `Core/Snapshot.cs`, `Core/UnrealProcesses.cs`, `Native/` |
| owner state, grants, hold, queue | `Orchestrator.Grants.cs` |
| `reconcile`, attribution, cleanups | `Orchestrator.Reconcile.cs` |
| the PIE probe and stops over remote execution | `Orchestrator.Editor.cs`, `Native/EditorRemoteExecution.cs` (UE's protocol in C#; the engine folder from `OrchProject.EngineRoots`) |
| classification | `Core/Classifier.cs`, `Core/Classification.cs` (source-generated regexes, quirks kept) |
| resurrect, mirror, status feed, tick, `ensure_daemon`, daemon | `Orchestrator.Mirror.cs` |
| hooks, msg, inbox, channels, the session brief, the engine-path guard | `Orchestrator.Hooks.cs` |
| the CLI and `main` | `Orchestrator.Commands.cs`; argparse is a port of Python's `_parse_known_args` (`Cli/ArgParser.cs`), its help and usage texts, captured from Python's argparse at 80 columns, in `Cli/argparse-help.json` |
| the Python semantics the contracts depend on | `Py/` (json byte for byte, float repr, code-point slicing, ntpath, `int()`, %-format), `Native/PyStdio.cs` (stdout and stderr bytes as Python writes them) |
| entry points | `OrchMain.cs`, `Orch/Program.cs`; `OrchEnvironment.cs` is the one injectable environment (clock, sleep, snapshot, kill, launch, mutex, editor exec, env, stdio) |

The exe finds its project as the nearest folder above the exe, then above the working directory, that holds `Tools/Orchestrator/orch.cmd`, else the working directory (`OrchPaths.Resolve`): the installed exe, its run copy under `Saved/Orchestration/run` and a dev build all find the same root. The `.uproject` and everything named from it come from that root (`ORCH_UPROJECT`, else the single `*.uproject`).

## Contracts kept exactly

CLI output lines and exit codes, the hook JSON, the `orch.db` schema, `orch-status.json`, `orch-mirror.json`, the journal format, the inbox message text (Agent Manager's parsers read it), the owner id `kind:pid:ticks`, the daemon mutex `Local\AgentOrchDaemon-<first 16 hex of sha1(normcase(state dir))>`, and the switches `ORCH_STATE`, `ORCH_NO_DAEMON`, `ORCH_SANDBOX`, `ORCH_OWNER`, `ORCH_UPROJECT`, `ORCH_DEPLOY_PATTERN` and `UE_ROOT`. A change to one of them changes its readers in the same change: Agent Manager (`StatusFeed.Parse`, `InboxParser`, `OrchestratorReader`), the editor plugin (`FOrchestratorStatus::Parse`), `watch.py`, `bench.py`.

Test switches: `ORCH_NO_EDITOR=1` (no remote execution: every editor call reads as unreachable, so no PIE probe and no PIE stop), `ORCH_SHADOW` (kills and launches succeed without happening; `OrchEnvironment.IsShadow`) and `orch debug-classify` (stdin `{"tool": ..., "input": {...}}` lines, one classification per line).

## How it is installed

- **Built on each machine, never committed.** `AgentManager/publish-orch.cmd --install [<project root>]` publishes the AOT exe to `Orch/publish/` and copies `orch.exe` and `e_sqlite3.dll` into `<root>/Tools/Orchestrator/orch/bin` (this repository's root by default) with `orch.version`, the first 16 hex digits of the exe's SHA-256. `.gitignore` keeps `orch/bin/`, `*.exe` and `Saved/` out of git.
- **`orch.cmd` never runs `bin/orch.exe` in place**: a running exe cannot be replaced, so a reinstall would fail on it. It copies each version once to `Saved/Orchestration/run/<version>` (a staging folder renamed into place, so two first calls cannot collide) and runs that; with no `orch.version` it runs the installed exe, and with no exe it says how to install one and exits 1.
- **The daemon hands over by itself**: it exits when its own exe or the installed exe (`OrchPaths.ShippedExe`) changes, so after an install the next call starts the new version (`code changed; exiting...` then `started pid` in the journal). A daemon running from a run copy deletes the other run copies once they are `RUN_COPY_KEEP_SECONDS` old; a copy still running cannot be deleted and is skipped. Neither happens under `ORCH_SANDBOX` or `ORCH_SHADOW`.
- **Hooks** live in each machine's `.claude/settings.local.json` and call `Tools/Orchestrator/orch.cmd hook <Event>` (`orchestration.md`, *Installation and configuration*). The editor plugin runs `orch.cmd` through `cmd.exe` (`FOrchestratorStatus::RunOrch`); `ue_python.py`, `sync.py` and the skill scripts call `orch.cmd` too.

## Changing it

A broken orchestrator stops every agent in the project, so:

1. Change the code; `dotnet test AgentManager/AgentManager.Orchestrator.Tests` (build with `-warnaserror`). A new behaviour gets a test there; a scenario across real processes gets one in `Tools/Orchestrator/tests/orch_exe_test.py`.
2. `publish-orch.cmd` (no argument) builds the AOT exe to `Orch/publish/`; `python Tools/Orchestrator/tests/orch_exe_test.py --bin AgentManager/Orch/publish` runs it as real processes in a sandbox (the run copy, `ue_python.py`'s guard, a cp1252 console, `sync.py`). AOT has failures the JIT tests cannot see: the library is `IsAotCompatible`, with no reflection-based serialization.
3. For anything touching hooks, the daemon or the lane, try the published exe in a sandbox project first (`ORCH_STATE`, `ORCH_NO_DAEMON=1`, `ORCH_NO_EDITOR=1`), never on a `Saved/Orchestration` that agents are using.
4. `publish-orch.cmd --install <project root>`, then check the journal shows the daemon handing over and no `error` lines.

- **The runtime pin.** `orch.exe` links the .NET runtime in, so `Orch.csproj` pins `RuntimeFrameworkVersion` past the advisory NuGet audit reports as NU1903 for the SDK's bundled runtime (`-warnaserror` makes it an error); the AOT compiler follows that version. Move the pin forward with each runtime security release.
- **No migration code.** It imports no older state format. The one schema step it keeps is `ADDED_COLUMNS`, which adds the `owners` columns `title`, `cwd` and `title_fixed` to a db created before them.
- **Frozen expectations.** `Cli/argparse-help.json` was captured from Python's argparse at 80 columns; a new option means editing that text by hand. `Goldens/PythonGoldens.cs` holds values captured from `orch.py` with a fake clock and process table: they are frozen, and a deliberate behaviour change edits the golden with the reason in the test that reads it.

## Tests

- `ScenarioTests`, `ClassificationTests` and the area files (`GrantLifecycleTests`, `MessagingTests`, `LaunchTests`, `ProjectTests`, `EngineCheckTests`, ...) carry `orch_test.py`'s checks and the ones added since, with fake processes (`OrchHarness`, `FakeEnvironment`: project `MyGame`, `ORCH_UPROJECT=MyGame.uproject`, `ORCH_NO_DAEMON=1`; `FakeEnvironment.FileTimes` fakes the exe times the daemon watches, and `EngineCheck`'s registry reader is passed in, so nothing reads this machine's engines).
- `PyGoldenTests`, `StatusFeedTests` and `SessionLifecycleTests` compare with the frozen goldens.
- `Tools/Orchestrator/tests/orch_exe_test.py`: the installed (or `--bin`) exe as real processes, each run in a temporary project with its own state, no daemon and no editor.

## Not faithful to the Python original

Known at the port and left so:

- **`ORCH_DEPLOY_PATTERN`** is compiled as a .NET regex, not a Python one; a pattern that does not compile falls back to the default, but syntax only one engine knows behaves differently.
- **Uncaught exceptions** print `Traceback (most recent call last):`, `File "orch.exe", in main`, `<Type>: <message>` and exit 1. The `%r` of an exception in the hook-error deny and the daemon's error journal uses Python type names for the port's own errors and `OperationalError(...)` for SQLite; other .NET exceptions show their .NET name.
- **argparse help and usage** are fixed at 80 columns.
- **`hold on`'s notices** go out in first-seen order.
- **Unicode corners:** `ToLowerInvariant` is the simple mapping where Python's `.lower()` is full Unicode lowercasing, and regex `\s`, `\w`, `\b` differ at a few exotic code points.
- **Malformed values** (non-dict JSON in meta or a payload, non-string payload fields, absurd ints, a `.uproject`, `Build.version` or `LauncherInstalled.dat` with values of the wrong JSON type) raise at the same points, but not always with Python's exact exception.
- **Remote execution:** a non-UTF-8 discovery packet is ignored, where Python's listener died.
- **stdio:** the ANSI code page uses .NET's cp1252 table, which maps 0x81, 0x8D, 0x8F, 0x90 and 0x9D.

## Known fixes still to make

Each is one change, decided with the user where it changes what agents see: Codex owners per thread instead of the shared app-server owner; quote-aware command splitting (a reader whose quoted text names `ue_python.py` can be refused as an editor call); PIE probe timeouts; a parallel PostToolUse releasing another call's implicit grant; `recover` on a queued grant stopping a PIE. A `ue_python.py` script that quotes the read-only marker anywhere in its first 2000 bytes counts as read-only: the check is a plain substring, so a script that must take the lane never quotes the marker (`panel_selftest.py`'s header says so).
