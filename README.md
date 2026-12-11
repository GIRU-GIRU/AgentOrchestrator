# Agent Orchestrator

Contains an Agent Manager program, written in .NET 10 Blazor, and an optional UE plugin for agents to use the UE Editor without griefing each other - clobbering binary assets and builds etc.


## Agent Manager

A manager for running many agentic AIs on many subscriptions at once: for example 10 Claude agents on 2 Anthropic subscriptions - and 4 Codex agents on 3 OpenAI subscriptions.

It is designed for Unreal Engine but its fine to use it on anything. A separate orchestration layer lets the agents work together on the editor, on multiple editors and on shared assets without tripping over each other.

The easiest way to set it all up is to clone the repo, open Claude Code or Codex in it and ask it to set everything up for you. `CLAUDE.md` tells it what to do.

## Master Agent

You can spawn a MASTER AGENT (right click → *New MASTER AGENT*). It manages all the other agents and sorts them out when they get stuck or deadlocked. It's useful for source control management, running subagents for parallel psuedo-user testing (useful for game dev) and keeping the agents working overnight when you go to bed. MASTER AGENT can communicate with other agents

It is also the optimal agent to use for developing Agent Manager itself, if you want to change it or add features. Tailor it to your own workflow

## Orchestrator

The orchestrator is what stops the agents griefing each other. Only one agent at a time gets the editor, a build, PIE, a test run or a workspace sync. Everyone else queues and does other work meanwhile, then gets the lane when it's their turn. Hooks on every tool call do the gating, so an agent that tries to build while someone else is in PIE just gets told to wait.

It also reclaims the lane from an agent that went quiet, stops PIE that nobody owns, and lets agents message each other through an inbox. MASTER AGENT runs the queue: he can reorder it, take a grant back off a sleeping agent, and clear a frozen editor.


## Unreal Editor plugin (optional)

The plugin adds a status indicator to the Level Editor toolbar. It tells you at a glance whether the editor is free, even while agents are working. Click the indicator, or open **Window → Tools → Agent Orchestrator**, to see who holds the editor, which editor windows are running Play In Editor (PIE), and who is waiting. The agent list also shows which sessions are working or need your input.

![Unreal Editor toolbar showing “Editor free” above the Agent Orchestrator panel, with the Take editor button, editor queue, and agent list.](docs/images/unreal-editor-plugin.png)

Click **Take editor** when you want to work in the editor yourself. Agents pause at their next editor, build, PIE, test, or workspace sync operation. If you also want to end the current agent’s play session, select **Stop the agent’s PIE when I take the editor**. Click **Resume agents** in the toolbar when you’re finished.

The orchestrator can manage the queue without the plugin. To add the toolbar and panel, follow step 2 of [Install the orchestrator into a UE project](#install-the-orchestrator-into-a-ue-project).

## Architecture

.NET Blazor, fully vibe coded. I've not bothered to read the code: it works on my machine and I use it all day 🥸

## Bindings

| Input | Does |
|---|---|
| Right click → *New MASTER AGENT* | New Master Agent (max one, he pins to top-right) |
| Right click → *New Claude* / *New Codex* / *New Neon* | New agent |
| Right click → *New category* | Group agents in a box, keeps record of some stats |
| Right click on agent | Agent Context Menu |
| `C` | Toggle agent chat on the right side. The agents will talk to each other |
| `A` | `/all`: message every agent, but i usually do this through MASTER AGENT |
| `B` | Toggle usage stats |
| `T` | Notes |
| `S` | Brings up SFX studio, you can do voice acting here and have your LLM manage your DSP processing through prompts. |
| `Space` | Recentre |
| `/` | Search agents |
| Left click / `Enter` | Bring up the agent's window |
| Arrows | Select an agent |
| `Z` | Details of the selected agent |
| `M` | Mark it read / unread |
| `F2` | Rename it |
| `R` | Resume a closed agent |
| `P` | Pin it |
| `Del` | Hide it, or close all the picked ones |
| `Shift` + drag / `Shift` + click | Pick several agents |
| `Ctrl` + `Z` / `Ctrl` + `Y` | Undo / redo what you last did on the canvas |
| `Ctrl` + left click | Close an agent showing the big ✕ (its process is no longer detected) |
| `Esc` | Close whatever's open |

In the SFX studio: `R` record, `Space` play with the effects, `O` play the raw take, `L` loop, `1`-`9` pick a clip, `Del` delete it, `Ctrl` + `Z` / `Y` undo / redo.

The account button in the top bar switches your Claude or Codex login, and *Add account* signs another one in. When the one in use hits its limit it switches to one with usage left by itself and nudges the agents that got stopped so they carry on.

If you use Perforce, a bar comes up at the top when an editor opens while your workspace is behind the depot, and the editor button asks before it launches one. *SYNC* hands the sync to MASTER AGENT, who runs it through the orchestrator so it doesn't pull files out from under an agent's build.



## Skins

The *skin* button in the header changes the look. Medieval Retro is the default now, Standard is the old plain look.

In Medieval Retro the window and taskbar icon turn into the horned helmet too.


## Voice Acting Studio

`S` opens a recorder for making sound effects with your own voice. Record some takes, tell its agent how they should sound ("raspy", "ghostly", "more demonic") and it tweaks the effects. Then export the WAVs, or (preferred method) tell the agent within the studio how to export it for a hands-off experience. You can just use any agent to do this as well - they can export takes too through the `sfx` MCP server, setup is in `AgentManager/README.md`.


## Claude Code mods

`ClaudeMods/` has two mods for Claude Code: Slayer Think, a medieval thinking line with a sword, and Slayer Banner, a horned helmet on the welcome screen. The Medieval Retro skin uses their colours.

```
claude plugin marketplace add <repo>/ClaudeMods
claude plugin install slayer-think@agent-orchestrator-mods --scope user
claude plugin install slayer-banner@agent-orchestrator-mods --scope user
```



# Technical

As a human you might not care about the below, but it's useful context for your agent if they're setting up the Agent Orchestrator

## Requirements

- Windows 10 or 11 (the tools use Win32 APIs, Windows Terminal and the WebView2 runtime that comes with Windows 11)
- Python 3, on `PATH` as `python`
- Unreal Engine 5, with the *Python Editor Script Plugin* enabled in your project
- Claude Code and/or the Codex CLI
- The .NET 10 SDK, to build Agent Manager and the orchestrator
- Visual Studio's C++ build tools (the *Desktop development with C++* workload), which the orchestrator's native build links with
- Perforce is optional: the orchestrator also gates `p4 sync`, `revert` and friends when you use it

## Install the orchestrator into a UE project

Your project root is the folder that holds `<YourProject>.uproject`. The orchestrator finds the project as the single `*.uproject` there (set `ORCH_UPROJECT` to choose one), and names everything after it: the editor target `<YourProject>Editor`, the editor log `Saved/Logs/<YourProject>.log`. It finds the engine from the project's `EngineAssociation`; set `UE_ROOT` to the engine folder to override that.

1. **Copy the scripts and skills.** Copy this repository's `.claude/scripts/` and `.claude/skills/` into `<YourProject>/.claude/`.
   Then build the orchestrator into it: `AgentManager\publish-orch.cmd --install <YourProject>`. Run it again whenever you update the orchestrator; the exe is built on your machine and never committed.
2. **Optional: install the Unreal Editor plugin.** Copy `AgentOrchestratorPlugin/` to `<YourProject>/Plugins/AgentOrchestrator/` and enable it in `<YourProject>.uproject` (it is off by default):
   ```json
   "Plugins": [
       { "Name": "AgentOrchestrator", "Enabled": true }
   ]
   ```
   Build your editor target, or let the editor offer to build the module on its next launch.
3. **Allow Python remote execution**, which `.claude/scripts/tools/ue_python.py` uses to run scripts in the open editor: in `Config/DefaultEngine.ini`,
   ```ini
   [/Script/PythonScriptPlugin.PythonScriptPluginSettings]
   bRemoteExecution=True
   ```
   The editor reads it at startup, so restart it once.
4. **Add the hooks.** Create `<YourProject>/.claude/settings.local.json` (it is per machine; every machine creates its own):
   ```json
   {
     "hooks": {
       "PreToolUse": [
         { "matcher": "*", "hooks": [ { "type": "command", "command": ".claude/scripts/orch.cmd hook PreToolUse", "timeout": 180 } ] }
       ],
       "PostToolUse": [
         { "matcher": "*", "hooks": [ { "type": "command", "command": ".claude/scripts/orch.cmd hook PostToolUse" } ] }
       ],
       "PostToolUseFailure": [
         { "matcher": "*", "hooks": [ { "type": "command", "command": ".claude/scripts/orch.cmd hook PostToolUseFailure" } ] }
       ],
       "Stop": [
         { "hooks": [ { "type": "command", "command": ".claude/scripts/orch.cmd hook Stop" } ] }
       ],
       "SessionStart": [
         { "hooks": [ { "type": "command", "command": ".claude/scripts/orch.cmd hook SessionStart" } ] }
       ],
       "SessionEnd": [
         { "hooks": [ { "type": "command", "command": ".claude/scripts/orch.cmd hook SessionEnd" } ] }
       ],
       "UserPromptSubmit": [
         { "hooks": [ { "type": "command", "command": ".claude/scripts/orch.cmd hook UserPromptSubmit" } ] }
       ],
       "Notification": [
         { "hooks": [ { "type": "command", "command": ".claude/scripts/orch.cmd hook Notification" } ] }
       ]
     }
   }
   ```
   The paths are relative to the project root, where your sessions start; if they start elsewhere, use `"$CLAUDE_PROJECT_DIR"/.claude/scripts/orch.cmd`. Keep the PreToolUse `timeout` above the orchestrator's `P4_WAIT` (180 s works): that hook can wait out a short holder, and Claude Code's default would kill it mid-wait. Running sessions pick the file up without a restart. Until it exists only explicit `acquire` / `finish` works, and nothing gates a lone editor command or reclaims a stopped agent's grant.
5. **Tell your agents.** Add a line to your project's `CLAUDE.md` (and `AGENTS.md` for Codex) saying that the editor, builds, PIE, test processes and workspace-changing p4 go through `.claude/scripts/orch.cmd`, with the rules in `.claude/scripts/orchestration.md`.
6. **Check it.** `.claude/scripts/orch.cmd status` shows the lane, the queue and the agents; new lines in `Saved/Orchestration/orch-hook-fields.log` mean the hooks are live. A harmless probe of the gate is `python -c "print('Build.bat')"`: it is classified as a build, and if wrongly allowed it only prints.

Codex runs no Claude hooks, so a Codex agent calls `acquire` before editor work and `finish` after it; `orchestration.md`, *Codex and other clients without Claude hooks*, has the rest.

## Use it

An agent that needs the editor for several steps takes the lane, does the whole job, and gives it back:

```
.claude/scripts/orch.cmd acquire --kind PIE --purpose "lighting fix: verify in PIE" --minutes 15 --wait 540
.claude/scripts/orch.cmd finish --id <id> --evidence "PIE stopped, no build in flight"
```

`acquire` exits 0 when granted and 3 when queued (then `acquire --id <id> --until-granted` waits in the background and exits 0 granted or 2 dropped). A single editor command just runs when the lane is free and is refused, naming the holder, when it is not. Agents message each other through the same tool (`orch.cmd msg --to <work> "..."`, `orch.cmd inbox <work> --wait 540`). You take the editor back with *Take editor* in the editor, or `orch.cmd hold on` in your own terminal, and give it back with *Resume agents* / `orch.cmd hold off`. Everything else is in [`.claude/scripts/orchestration.md`](.claude/scripts/orchestration.md).

`python .claude/scripts/tools/engine_check.py` checks this machine has the engine your `.uproject`'s `EngineAssociation` asks for (found through `UE_ROOT`, the Epic Launcher's `LauncherInstalled.dat` or the registry). Run it after a sync: when a teammate has moved the project to a new engine it prints `ENGINE CHECK`, and nothing builds until you install that version. The orchestrator also puts that warning in each new session's brief.

## Build and run Agent Manager

```
cd AgentManager
dotnet build AgentManager.sln
dotnet test AgentManager.Tests
dotnet run --project AgentManager.App
```

`publish.cmd` publishes a Release build to `AgentManager/Publish/AgentManager.exe`, which is the copy to pin or put a shortcut to (close the app before republishing). It finds an orchestrator from the working folders of the agents it sees, so it needs no setup; `AgentManager/README.md` explains every card, key and panel, and where each fact comes from. Its own state, log and a live JSON snapshot of the grid are in `%LOCALAPPDATA%\AgentManager`.

## Repository layout

| Path | What it is |
|---|---|
| `.claude/scripts/` | The orchestrator's entry point (`orch.cmd`, which runs the `orch.exe` that `publish-orch.cmd --install` puts in `orch/bin/`), its rules (`orchestration.md`), its end-to-end test (`tests/orch_exe_test.py`), editor helpers, the engine check and the Perforce sync (`tools/`) |
| `.claude/skills/` | Claude Code skills: `agent-manager`, `master-agent`, `orchestration-benchmark` (measuring lane time with `bench.py`), `ai-bridge`, `all`, `sfx-recorder` |
| `AgentManager/` | The Agent Manager app (.NET, WPF + Blazor), the orchestrator (`AgentManager.Orchestrator`, built as `Orch/orch.exe`) and their tests |
| `ClaudeMods/` | The two Claude Code mods |
| `AgentOrchestratorPlugin/` | The Unreal Editor plugin |
| `CLAUDE.md`, `AGENTS.md` | Guidance for agents working on this repository |

## License

MIT; see [LICENSE](LICENSE).
