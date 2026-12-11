# Agent Orchestrator

Contains an Agent Manager program, written in .NET 10 Blazor, and an optional UE plugin for agents to use the UE Editor without griefing each other - clobbering binary assets and builds etc.


## Agent Manager

A manager for running many agentic AIs on many subscriptions at once: for example 10 Claude agents on 2 Anthropic subscriptions - and 4 Codex agents on 3 OpenAI subscriptions.

It is designed for Unreal Engine but its fine to use it on anything. A separate orchestration layer lets the agents work together on the editor, on multiple editors and on shared assets without tripping over each other.

The easiest way to set it all up is to clone the repo, open Claude Code or Codex in it and ask it to set everything up for you. `CLAUDE.md` tells it what to do.

## Working with agents

Right-click the canvas and choose **New Claude**, **New Codex**, or **New Neon**. Agent Manager opens a terminal for that agent. Give it tasks and follow up in its CLI just as you would if you had started it yourself.

Each agent runs in its own process. You can close or restart Agent Manager while the terminals stay open and the agents keep working. When you reopen the manager, it picks up the running sessions again.

After a PC restart, open Agent Manager and choose which sessions to restore. It reopens a terminal for each one you select and resumes its saved conversation.

## Master Agent

You can spawn a MASTER AGENT (right click → *New MASTER AGENT*). It manages all the other agents and sorts them out when they get stuck or deadlocked. It's useful for source control management, running subagents for parallel psuedo-user testing (useful for game dev) and keeping the agents working overnight when you go to bed. MASTER AGENT can communicate with other agents

It is also the optimal agent to use for developing Agent Manager itself, if you want to change it or add features. Tailor it to your own workflow

## Orchestrator

The orchestrator is what stops the agents griefing each other. Only one agent at a time gets the editor, a build, PIE, a test run or a workspace sync. Everyone else queues and does other work meanwhile, then gets the lane when it's their turn. Codex and other clients request a turn through the shared CLI. Claude Code can also check each tool call automatically through its optional hooks.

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

1. **Install the shared tools.** Copy `Tools/Orchestrator/` to `<YourProject>/Tools/Orchestrator/`. Codex, Claude Code and terminal users run the same tools from this directory.
   Build the orchestrator into the project: `AgentManager\publish-orch.cmd --install <YourProject>`. Run it again whenever you update the orchestrator; the exe is built on your machine and never committed.
2. **Optional: install the Unreal Editor plugin.** Copy `AgentOrchestratorPlugin/` to `<YourProject>/Plugins/AgentOrchestrator/` and enable it in `<YourProject>.uproject` (it is off by default):
   ```json
   "Plugins": [
       { "Name": "AgentOrchestrator", "Enabled": true }
   ]
   ```
   Build your editor target, or let the editor offer to build the module on its next launch.
3. **Allow Python remote execution**, which `Tools/Orchestrator/tools/ue_python.py` uses to run scripts in the open editor: in `Config/DefaultEngine.ini`,
   ```ini
   [/Script/PythonScriptPlugin.PythonScriptPluginSettings]
   bRemoteExecution=True
   ```
   The editor reads it at startup, so restart it once.
4. **Optional for Claude Code.** To use its bundled skills, copy `.claude/skills/` to the same location in your project. To enable automatic tool-call checks, create `<YourProject>/.claude/settings.local.json` (it is per machine; every machine creates its own):
   ```json
   {
     "hooks": {
       "PreToolUse": [
         { "matcher": "*", "hooks": [ { "type": "command", "command": "Tools/Orchestrator/orch.cmd hook PreToolUse", "timeout": 180 } ] }
       ],
       "PostToolUse": [
         { "matcher": "*", "hooks": [ { "type": "command", "command": "Tools/Orchestrator/orch.cmd hook PostToolUse" } ] }
       ],
       "PostToolUseFailure": [
         { "matcher": "*", "hooks": [ { "type": "command", "command": "Tools/Orchestrator/orch.cmd hook PostToolUseFailure" } ] }
       ],
       "Stop": [
         { "hooks": [ { "type": "command", "command": "Tools/Orchestrator/orch.cmd hook Stop" } ] }
       ],
       "SessionStart": [
         { "hooks": [ { "type": "command", "command": "Tools/Orchestrator/orch.cmd hook SessionStart" } ] }
       ],
       "SessionEnd": [
         { "hooks": [ { "type": "command", "command": "Tools/Orchestrator/orch.cmd hook SessionEnd" } ] }
       ],
       "UserPromptSubmit": [
         { "hooks": [ { "type": "command", "command": "Tools/Orchestrator/orch.cmd hook UserPromptSubmit" } ] }
       ],
       "Notification": [
         { "hooks": [ { "type": "command", "command": "Tools/Orchestrator/orch.cmd hook Notification" } ] }
       ]
     }
   }
   ```
   The paths are relative to the project root, where your sessions start; if they start elsewhere, use `"$CLAUDE_PROJECT_DIR"/Tools/Orchestrator/orch.cmd`. Keep the PreToolUse `timeout` above the orchestrator's `P4_WAIT` (180 s works): that hook can wait out a short holder, and Claude Code's default would kill it mid-wait. Running sessions pick the file up without a restart.
5. **Tell your agents.** In the instructions each client reads (for example, `AGENTS.md` for Codex), point to `Tools/Orchestrator/orchestration.md`. Have agents acquire the lane before editor work, builds, PIE, test runs, or changes to the Perforce workspace, and finish the grant when the work ends.
6. **Check the installation.** From the project root, run `Tools/Orchestrator/orch.cmd status` to see the current holder and queue. If you enabled Claude Code hooks, check `Saved/Orchestration/orch-hook-fields.log` for new events.

**Upgrading from the old layout?** Copy the shared tools to the new location and rerun the install command in step 1. Replace your project's old `.claude/scripts/orch.cmd` with the forwarding script from this repo if existing hooks or an older editor plugin still call it. Update helper paths in your automation, including the engine check. Both launchers then use the same executable and queue.

## Use it

Run these PowerShell commands from your Unreal project root. Codex and other clients without hooks request the lane explicitly, even for a single editor operation. The CLI recognizes a Codex or Claude process that calls it. In a plain terminal or an unrecognized client, set `$env:ORCH_OWNER = 'agent:lighting'` for the job so the CLI and its child helpers share an identity.

```powershell
$orch = '.\Tools\Orchestrator\orch.cmd'
& $orch acquire --kind PIE --purpose "Verify the lighting fix in PIE" --minutes 15 --wait 540
# After GRANTED, run the check and stop PIE. Replace <id> with the printed grant ID.
& $orch finish --id '<id>' --evidence "PIE stopped, no build in flight"
```

An exit code of **0** means the grant is yours. **3** means you are still queued. To wait on that request, run `& $orch acquire --id '<id>' --until-granted`. It exits **0** when granted or **2** if dropped. With Claude Code hooks enabled, a single editor command can acquire the lane automatically or report who holds it.

Use `& $orch msg --to lighting "Ready to review"` and `& $orch inbox lighting --wait 540` to coordinate through a shared channel. To reserve the editor for yourself, run `& $orch hold on` and later `& $orch hold off`, or use **Take editor** and **Resume agents** in the optional editor plugin. [Orchestrator commands and ownership rules](Tools/Orchestrator/orchestration.md)

After a workspace sync, run `python Tools/Orchestrator/tools/engine_check.py` to check the engine version named in your project's `.uproject`. If that version is missing, the check prints `ENGINE CHECK` and tells you which version to install.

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
| `Tools/Orchestrator/` | The orchestrator's entry point (`orch.cmd`, which runs the `orch.exe` that `publish-orch.cmd --install` puts in `orch/bin/`), its rules (`orchestration.md`), its end-to-end test (`tests/orch_exe_test.py`), editor helpers, the engine check and the Perforce sync (`tools/`) |
| `.claude/skills/` | Optional Claude Code skill guides: `agent-manager`, `master-agent`, `orchestration-benchmark`, `ai-bridge`, `all`, `sfx-recorder` |
| `AgentManager/` | The Agent Manager app (.NET, WPF + Blazor), the orchestrator (`AgentManager.Orchestrator`, built as `Orch/orch.exe`) and their tests |
| `ClaudeMods/` | The two Claude Code mods |
| `AgentOrchestratorPlugin/` | The Unreal Editor plugin |
| `CLAUDE.md`, `AGENTS.md` | Guidance for agents working on this repository |

## License

MIT; see [LICENSE](LICENSE).
