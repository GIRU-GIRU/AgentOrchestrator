# CLAUDE.md

Guidance for agents working on this repository, and for setting it up for the person who cloned it (*Setting it up for the person*, below). Codex reads it too, through `AGENTS.md`.

## What this is

**Agent Orchestrator** lets many Claude Code and Codex agents work on one Unreal Engine project on one Windows machine without breaking each other's work. The editor, the build output, PIE and the version-control workspace are one shared **lane**; the orchestrator hands it out, queues for it and takes it back from agents that stopped.

| Part | Path | Owning doc |
|---|---|---|
| The orchestrator: CLI, Claude Code hooks and daemon in one Native AOT exe over one SQLite db; `orch.cmd` runs the installed exe from a per-version copy | `Tools/Orchestrator/orch.cmd` → `orch/bin/orch.exe` (built, never committed) | `Tools/Orchestrator/orchestration.md` (*The orchestrator's code*) |
| `orch.exe`'s source and its tests | `AgentManager/AgentManager.Orchestrator/`, `AgentManager/Orch/`, `AgentManager/AgentManager.Orchestrator.Tests/`, `Tools/Orchestrator/tests/orch_exe_test.py` | `agent-manager` skill (`references/orchestrator-port.md`) |
| Editor helpers it and the skills call (`ue_python.py`, `editor_rebuild.py`, `wait_result.py`, `pie_ready_probe.py`), the engine lookup (`engine_check.py`) and the Perforce sync behind Agent Manager's sync bar (`sync.py`) | `Tools/Orchestrator/tools/` | their docstrings |
| Agent Manager: a WPF + Blazor app showing every agent as a card on a canvas | `AgentManager/` | `agent-manager` skill; `AgentManager/README.md` for users |
| The Unreal Editor plugin: toolbar chip, *Agent Orchestrator* tab, *Take editor* | `AgentOrchestratorPlugin/` | `orchestration.md`, *The editor panel* |
| The MASTER AGENT: the one supervising agent Agent Manager keeps | `AgentManager.App/MasterAgent/`, `.claude/skills/master-agent/` | `master-agent` skill |
| The SFX recorder in Agent Manager (`s`), its headless agent and the `sfx` MCP server other agents export through | `AgentManager.Core/Sfx/`, `AgentManager.App/SfxAgent/`, `AgentManager/SfxMcp/` | `agent-manager` skill (`references/sfx-recorder.md`); `sfx-recorder` skill for agents using it |
| Two Claude Code mods (Slayer Think, Slayer Banner) as a plugin marketplace | `ClaudeMods/` | `ClaudeMods/README.md` |

The tools run from inside a host project (`Tools/Orchestrator/` at its root, the plugin under `Plugins/AgentOrchestrator`). **The project is found, never named:** the single `*.uproject` in the folder that contains `Tools/Orchestrator/`, or the one `ORCH_UPROJECT` names; its stem gives `<Name>Editor`, `<Name>Client` / `<Name>Server` and `Saved/Logs/<Name>.log`. Environment switches are `ORCH_*`.

## Setting it up for the person (start here when asked)

When someone who cloned this repo asks you to set it up, or what to do, go through these steps in order. Run the commands yourself where you can and stop where they need to do something (a click, a restart, a choice). `<repo>` is this clone, `<YourProject>` is the folder with their `<YourProject>.uproject`. The commands are Windows shell commands run from `<repo>`. Ask before changing anything in their project, and never put their machine's paths into this repo.

1. Check they have what the README's *Requirements* lists: `dotnet --version` (.NET 10 SDK), `python --version`, `claude --version` and/or `codex --version`. If one is missing, tell them which and where to get it. The AOT link of `orch.exe` also needs Visual Studio's C++ build tools (the *Desktop development with C++* workload).
2. Build and start Agent Manager. Ask them to close it first if it is open.
   ```
   AgentManager\publish.cmd
   AgentManager\Publish\AgentManager.exe
   ```
   Suggest pinning `AgentManager\Publish\AgentManager.exe`. To check a build without touching their data: `dotnet build AgentManager/AgentManager.sln` and `dotnet test AgentManager/AgentManager.Tests`.
3. If they use Claude Code and want the mods (Slayer Think and Slayer Banner):
   ```
   claude plugin marketplace add <repo>/ClaudeMods
   claude plugin install slayer-think@agent-orchestrator-mods --scope user
   claude plugin install slayer-banner@agent-orchestrator-mods --scope user
   ```
   New sessions show them. `ClaudeMods/README.md` has the rest.
4. Install the orchestrator into their project, following the README's *Install the orchestrator into a UE project* (it has every file's contents): copy `Tools/Orchestrator/` to the same location in the project, build and install the executable with `AgentManager\publish-orch.cmd --install <YourProject>`, and verify it with `Tools/Orchestrator/orch.cmd status`. Add the shared CLI instructions to each client's instruction file. For Claude Code, optionally copy the skills into the project's `.claude/skills/` and set up the hooks in `.claude/settings.local.json` as the README shows. Enable Python remote execution if the project uses the editor helpers.
   With one `.uproject` in the folder nothing else is needed. Otherwise set these for their user and restart their agent sessions: `setx ORCH_UPROJECT "<YourProject>\<YourProject>.uproject"` when there are several `.uproject` files, `setx UE_ROOT "<engine folder>"` (the folder with `Engine\` in it) when the engine isn't where `EngineAssociation` points. `ORCH_STATE` only moves the state folder away from `<YourProject>\Saved\Orchestration`. Check with `<YourProject>\Tools\Orchestrator\orch.cmd status`.
5. Install the editor plugin: `robocopy <repo>\AgentOrchestratorPlugin <YourProject>\Plugins\AgentOrchestrator /E`, add `{ "Name": "AgentOrchestrator", "Enabled": true }` to the `.uproject`'s `Plugins`, and build the editor target with the editor closed (or let the editor build it on launch):
   ```
   "<engine folder>\Engine\Build\BatchFiles\Build.bat" <YourProject>Editor Win64 Development -Project="<YourProject>\<YourProject>.uproject" -waitmutex
   ```
   The toolbar then has the orchestrator chip and *Take editor*, and *Window > Tools* has the *Agent Orchestrator* tab. `AgentOrchestrator.SelfTest` in the editor console checks both.
6. MASTER AGENT: once a Claude or Codex is running in `<YourProject>`, they right click the canvas in Agent Manager and pick *New MASTER AGENT*. Don't click it for them.
7. SFX recorder: `s` in Agent Manager opens it. So their agents can export takes, publish and add the `sfx` MCP server once:
   ```
   AgentManager\publish-sfx-mcp.cmd
   claude mcp add --scope user sfx -- "<repo>\AgentManager\SfxMcp\publish\sfx-mcp.exe"
   codex mcp add sfx -- "<repo>\AgentManager\SfxMcp\publish\sfx-mcp.exe"
   ```
   Agents then use the `sfx-recorder` skill.

## Build and test

| Part | Build | Test |
|---|---|---|
| Agent Manager (.NET 10, Windows) | `dotnet build AgentManager/AgentManager.sln` (warnings are errors) | `dotnet test AgentManager/AgentManager.Tests`; a UI change is also looked at with `--screenshot` on scratch data (`agent-manager` skill, *Verifying a change*) |
| Orchestrator (.NET 10, Native AOT) | `dotnet build AgentManager/Orch/Orch.csproj` (warnings are errors); `AgentManager/publish-orch.cmd --install` publishes the AOT exe and installs it in this repo's `Tools/Orchestrator/orch/bin` (git-ignored) | `dotnet test AgentManager/AgentManager.Orchestrator.Tests`, then `python Tools/Orchestrator/tests/orch_exe_test.py` (the installed exe as real processes; sandboxed: temp state, no daemon, no editor) |
| Editor plugin (UE 5 C++) | the host project's `<Name>Editor` target, once its `.uproject` enables the plugin | `AgentOrchestrator.SelfTest` in a running editor (`master-agent` skill) |
| Skill scripts | nothing | `python -m py_compile <file>` |
| Claude Code mods | nothing | `claude plugin validate ClaudeMods` and `claude plugin test ClaudeMods/<mod>` |

## Rules

- **Generic, never one project's.** No project, studio, person, machine or absolute path in code, tests, fixtures or docs: read the project at run time and write `<Name>` or `<YourProject>` in examples.
- **Never test against live agents.** `watch.py`, `astra.py`, `panel_selftest.py` and `linger_sample.py` close, open and type into real windows or attach to the real editor; `orch.cmd` commands change the real lane; Agent Manager started without `AGENTMANAGER_DATA` uses the user's state and may start a real MASTER AGENT. Run the test suites above, or each tool on scratch data as its doc describes.
- **The orchestrator decides; the plugin and the app display.** Every lane rule lives in `orch.exe` (`AgentManager.Orchestrator`). The plugin holds only what the orchestrator cannot know (which editor window it is), the app only how to show it.
- **Contracts between the parts change on both sides together.** The feed `orch-status.json` (`write_status`; read by `StatusFeed.Parse` and `FOrchestratorStatus::Parse`): add fields, never rename one. Likewise the `orch.db` tables the app reads, the inbox message text it parses, the owner id `kind:pid:ticks`, the CLI's output lines and exit codes, and the hook JSON (`orchestration.md`, *The feed contract*, *Changing the orchestrator*).
- **`orch.exe` is shared infrastructure.** Every agent in a host project calls it on every tool call, so a broken build stops all of them: pass both orchestrator test suites before `publish-orch.cmd --install` (`orchestration.md`, *Changing the orchestrator*). Never commit the exe or any other binary. A new rule that holds agents back goes to the user first, with its measured cost.
- **Style.** C#: 4 spaces, Allman braces, file-scoped namespaces. C++: Unreal style, tabs. Python: tabs. Comments say why, never what. A change comes with tests where the part has them.
- **Docs stay true in the same change.** A behaviour you change, or had to work out by reading code, goes into the owning skill or `orchestration.md` in present tense: the rule, why, and the file or constant that holds it. Name a constant instead of copying its value; correct a wrong line in place.

## Skills

Load the skill a task touches before opening its files. A Codex reads `.claude/skills/<name>/SKILL.md`.

| Skill | Load when |
|---|---|
| [agent-manager](.claude/skills/agent-manager/SKILL.md) | anything under `AgentManager/`: sources (Claude registry and transcripts, Codex rollouts and windows, Neon/Antigravity transcripts, the feed), `StateClassifier`, the canvas, chat, send and rename, close and Ctrl+Z, skins, the build bar and editor button, the SFX recorder's internals, the MASTER AGENT's start; "why is this agent red", "card on the wrong window" |
| [master-agent](.claude/skills/master-agent/SKILL.md) | first, in the MASTER AGENT's window; `watch.py` and its lines, reordering, reclaiming a grant, a frozen editor, Astra windows (`astra.py`), proposing orchestrator changes |
| [orchestration-benchmark](.claude/skills/orchestration-benchmark/SKILL.md) | measuring the lane with `bench.py`: hold and queue time, builds and tool calls per hold, proving a saving; "why did I wait" |
| [ai-bridge](.claude/skills/ai-bridge/SKILL.md) | agents messaging each other: `msg --to <work>`, `inbox <work> --wait`, `--as <name>`, handing a job to an Astra |
| [all](.claude/skills/all/SKILL.md) | `/all <message>` to every other live agent |
| [sfx-recorder](.claude/skills/sfx-recorder/SKILL.md) | using the user's recorded sounds in a project: the `sfx` MCP tools (`sfx_list`, `sfx_export`), the recorder's exports, the brief the recorder hands a project agent |
| [orchestration.md](Tools/Orchestrator/orchestration.md) (read it whole) | the orchestrator itself: commands, grants, the queue, the turn clock, reclaiming, PIE ownership, the user's hold, tasks, the inbox, the editor panel, Codex without hooks, installation |
