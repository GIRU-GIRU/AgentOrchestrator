The orchestrator's C# port: `orch.exe`, a faithful port of `.claude/scripts/orch/orch.py`. Its shape, the contracts it keeps, what it adds, how it is tested and checked against `orch.py`, and where it is not faithful. The shadow run and the engine switch that hands calls to it are in `.claude/scripts/orchestration.md`, *The C# port (shadow and cutover)*.

## Shape

Library `AgentManager.Orchestrator` (rules, state, classification, Win32, the editor's remote execution) and the Native AOT exe `orch.exe` (project `Orch`); `orch.exe daemon` is the background ticker, its own process, never inside the app window, because reclaims must run with the window closed. Function names follow `orch.py`'s, so the two read side by side:

| `orch.py` area | C# |
|---|---|
| constants, schema, `connect`, `Tx`, meta, journal, notify, owners | `Orchestrator.cs`, `Core/OrchDb.cs`, `Core/DbRow.cs` |
| the project (`find_uproject`, `use_project`, `deploy_pattern`, `named_like_game`) | `Core/OrchProject.cs`; `OrchPaths.Info` holds the one for this run |
| the engine lookup (`tools/engine_check.py`'s `engine_root` and `check`) | `Core/EngineCheck.cs` |
| processes, start ticks, command lines, idle time, `kill_tree` | `Core/Proc.cs`, `Core/Snapshot.cs`, `Core/UnrealProcesses.cs`, `Native/` |
| owner state, grants, hold, queue | `Orchestrator.Grants.cs` |
| `reconcile`, attribution, cleanups | `Orchestrator.Reconcile.cs` |
| the PIE probe and stops over remote execution | `Orchestrator.Editor.cs`, `Native/EditorRemoteExecution.cs` (UE's protocol in C#; the engine folder from `OrchProject.EngineRoots`) |
| classification | `Core/Classifier.cs`, `Core/Classification.cs` (source-generated regexes, quirks kept) |
| resurrect, mirror, status feed, tick, `ensure_daemon`, daemon | `Orchestrator.Mirror.cs` |
| hooks, msg, inbox, channels, the session brief, the engine-path guard | `Orchestrator.Hooks.cs` |
| the CLI and `main` | `Orchestrator.Commands.cs`; argparse is a port of Python's `_parse_known_args` (`Cli/ArgParser.cs`), its help and usage texts captured from `orch.py` at 80 columns in `Cli/argparse-help.json` |
| the Python semantics the contracts depend on | `Py/` (json byte for byte, float repr, code-point slicing, ntpath, `int()`, %-format), `Native/PyStdio.cs` (stdout and stderr bytes as Python writes them) |
| entry points | `OrchMain.cs`, `Orch/Program.cs`; `OrchEnvironment.cs` is the one injectable environment (clock, sleep, snapshot, kill, launch, mutex, editor exec, env, stdio) |

The exe finds its project as the nearest folder above the exe, then above the working directory, that holds `.claude/scripts/orch`, else the working directory (`OrchPaths.Resolve`); `orch.py` takes the folder three levels above itself. The `.uproject` and everything named from it come from that root as in `orch.py` (`ORCH_UPROJECT`, else the single `*.uproject`).

## Contracts kept exactly

CLI output lines and exit codes, the hook JSON, the `orch.db` schema (so grants, the queue, tasks and the inbox carry across either way), `orch-status.json`, `orch-mirror.json`, the journal format, the inbox message text, the owner id `kind:pid:ticks`, the daemon mutex `Local\AgentOrchDaemon-<first 16 hex of sha1(normcase(state dir))>`, and every `ORCH_*` switch `orch.py` reads (`ORCH_STATE`, `ORCH_NO_DAEMON`, `ORCH_SANDBOX`, `ORCH_OWNER`, `ORCH_UPROJECT`, `ORCH_DEPLOY_PATTERN`; `UE_ROOT`).

The port's only additions are for testing it: `ORCH_NO_EDITOR=1` (no remote execution: every editor call reads as unreachable, so no PIE probe and no PIE stop), `ORCH_SHADOW` (what the shadow run sets: kills nothing, launches nothing, asks no editor; `OrchEnvironment.IsShadow`) and the subcommand `orch debug-classify` (one JSON line in, one classification out, for the parity harness).

## Rules for changing it

- **Change both together.** `orch.py` is the specification; a behaviour change to it goes into the port in the same change, with its test, or the shadow log and the parity harness fill with differences that are not bugs. Regenerate any inventory of `orch.py` from the code rather than trusting a copy.
- **AOT.** The library is `IsAotCompatible`: no reflection-based serialization. `publish-orch.cmd` publishes `Orch/publish/orch.exe` (ignored by git); that is the exe the parity harness prefers, and the one copied to `.claude/scripts/orch/bin`, where the engine switch looks for it by default.
- **The ILCompiler pin.** The SDK's implicit `Microsoft.DotNet.ILCompiler` carries a NuGet audit advisory (NU1903), which `-warnaserror` turns into an error. `Orch.csproj` moves the SDK's own `KnownILCompilerPack` to a fixed version; an explicit `PackageReference` to the package breaks the AOT publish (`PrivateSdkAssemblies ItemGroup is required`). Drop the pin once the SDK's own default is a fixed version.
- **No migration code.** The port imports no older state format. The one schema step it keeps is `orch.py`'s own: `ADDED_COLUMNS` adds the `owners` columns `title`, `cwd` and `title_fixed` to a db created before them, so both open the same files.

## Tests

`dotnet test AgentManager/AgentManager.Orchestrator.Tests` (build with `-warnaserror`):

- `ScenarioTests`, `ClassificationTests` and the area files (`GrantLifecycleTests`, `MessagingTests`, `LaunchTests`, `ProjectTests`, ...) carry `orch_test.py`'s checks with the same fake processes (`OrchHarness`, `FakeEnvironment`: project `MyGame`, `ORCH_UPROJECT=MyGame.uproject`, `ORCH_NO_DAEMON=1`).
- `PyGoldenTests` compares the port with values `orch.py` itself produced: `Goldens/PythonGoldens.cs`, generated by `python AgentManager/AgentManager.Orchestrator.Tests/Goldens/make_goldens.py` from this repository's `orch.py` in a temp state with a fake clock and process table. Regenerate it after any change to `orch.py` and commit the result; it holds only synthetic data.
- `Cli/argparse-help.json` is regenerated the same way by `python AgentManager/tools/orch-parity/make_argparse_help.py`.
- `ClassificationTests.MatchesPythonOnRecordedTraffic` runs only when a local corpus and its Python answers exist (`tools/orch-parity/out`, never committed); it skips otherwise.

## The parity harness

`AgentManager/tools/orch-parity` (its `README.md` says how to run it and what it leaves out) runs both implementations against this repository's `orch.py`. `build_corpus.py` + `classify_parity.py` replay every real Bash, PowerShell and `mcp__unreal*` call from this machine's Claude transcripts and Codex rollouts through `classify_tool` and `orch.exe debug-classify`; `scenario_parity.py` runs scripted multi-agent scenarios through both as real processes (hooked sessions stand in as a `python.exe` copied to `claude.exe`, so both walk the same process tree) and diffs exit codes, output, every `orch.db` table, both feeds and the journal; `--self-test` runs `orch.py` on both sides. Every run uses a temp `ORCH_STATE` (the live `Saved/Orchestration` is refused), `ORCH_NO_DAEMON=1` and `ORCH_NO_EDITOR=1`, inside a kill-on-close job. Output stays in its `out/`, which git ignores because the corpus holds commands from local transcripts. `orch.py`'s `hold on` notifies `for o in set(affected)`, so that inbox order changes between two `orch.py` runs; the harness compares those rows as a set.

## Where it is not faithful

- **The project root** is found from the exe and the working directory (*Shape*), not from the script's own path.
- **`ORCH_DEPLOY_PATTERN`** is compiled as a .NET regex, not a Python one; a pattern that does not compile falls back to the default in both, but a pattern using syntax only one of them knows behaves differently.
- **Uncaught exceptions:** Python prints a real traceback; the exe prints `Traceback (most recent call last):`, `File "orch.exe", in main`, `<Type>: <message>` and exits 1. The `%r` of an exception in the hook-error deny and the daemon's error journal uses Python type names for the port's own errors and `OperationalError(...)` for SQLite, but other .NET exceptions show their .NET name.
- **argparse help and usage** are the 80-column texts; Python re-wraps them for another console width or `COLUMNS`.
- **`hold on`'s notices** go out in first-seen order; Python's order follows its hash seed.
- **Unicode corners:** Python's `.lower()` is full Unicode lowercasing, the port's `ToLowerInvariant` is the simple mapping, and regex `\s`, `\w`, `\b` differ at a few exotic code points.
- **Malformed values** where Python raises mid-way (non-dict JSON in meta or a payload, non-string payload fields, absurd ints) raise at the same points with similar errors, but not always Python's exact exception; the same holds for a `.uproject`, `Build.version` or `LauncherInstalled.dat` with values of the wrong JSON type.
- **Remote execution:** a non-UTF-8 discovery packet kills Python's listener thread; the port ignores the packet.
- **stdio:** the ANSI code page uses .NET's cp1252 table, which maps 0x81, 0x8D, 0x8F, 0x90 and 0x9D where Python's codec raises.
- **`engine_check.py`'s skipped lines** (exit 2) carry .NET's exception message where Python prints its own; the orchestrator never shows those lines.
