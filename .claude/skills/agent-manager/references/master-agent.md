MASTER AGENT as the manager keeps him: starting him (a Claude, a Codex or a Neon), adopting a running one, the one-only rule, closed versus restarted, his watcher for a Codex or a Neon, his card, window and chat rows, and the app icon made from his chip. His job (dispatching the queue, Astras, `/all`) is the `master-agent` skill; his dock on the canvas is in [canvas.md](canvas.md).

## Who he is

The one agent the manager keeps for the user to talk to about the orchestrator and the agents, a Claude, a Codex or a Neon: the empty-space menu has *New MASTER AGENT* three times, with the Claude mark, the OpenAI mark and the Neon sparkle (nothing switches him by itself, the user picks). His name everywhere is **MASTER AGENT** (`MasterAgent.NAME`). The rules are pure, in `AgentManager.Core/MasterAgent.cs` (`MasterAgentTests.cs`); the state is `StoreData.MasterAgent` (`MasterAgentState`, whose `Kind` defaults to Claude, so a state file from before the choice is a Claude), and `AgentHub.SettleMasterAgent` runs them each tick. His role is `AgentManager.App/MasterAgent/master-agent-prompt.md`, shipped beside the exe, which sends him to the `master-agent` skill.

## Starting a Claude

He always runs at `MasterAgent.EFFORT`, on a fresh start and on every resume: `--effort` for a Claude or a Neon, `-c model_reasoning_effort=` for a Codex. It is a flag, never a typed `/effort`, which would change the saved default every other agent starts with. A Claude gets the role with `--append-system-prompt-file`, a session id the manager chooses (`--session-id`) and `-n MASTER_AGENT` (`SESSION_NAME`). `-n` carries the name without a space, because it passes through Windows Terminal and cmd and an escaped quote reaches Claude as two arguments.

## Starting a Codex

A Codex takes no session id and no system-prompt flag, and opens no thread until its first prompt. So the manager writes `MasterAgent/start-codex.cmd` in its data folder (a prompt with spaces does not survive Windows Terminal and cmd on one command line) running `codex -c "developer_instructions=..."` (the role for the whole window, `/new` included; not TOML, so Codex takes it as a string) with a first prompt starting `MasterAgent.CODEX_START_MARK`. Until his thread appears `SessionId` is null and `StartingAt` holds the start (`Next` checks a start in progress before a missing session, and `CanStartNew` counts it as him), and `RunningSession` adopts the live Codex thread whose first prompt has the mark and whose first event is after the ask (`IsMarkedStart`); only his own kind is ever adopted, by id, mark or name. He is docked once adopted (`DockAdoptedMasterAgent`), since his window had a plain card first. A restart resumes him with `codex resume -c ... <thread>` from the same script. Only `/rename MASTER AGENT` is typed (`CODEX_STARTUP_COMMANDS`): Codex has no `/color`.

## Starting a Neon

The Antigravity CLI is a Codex in this respect: no session id, no system-prompt flag, no conversation until the first prompt. The manager writes `MasterAgent/start-neon.cmd` (`MasterAgent.NeonFreshScript`): `agy --effort medium -i "<CODEX_START_MARK> read <prompt> and follow it."`, `-i` keeping the window open after that first prompt. `RunningSession` adopts the live Neon conversation whose first prompt has the mark (`IsMarkedStart`, shared with Codex), never a *New Neon* empty-window card (it would vanish when the conversation is written). The mark is read from the window's command line as well as the conversation (`AntigravityWindows.InitialPromptOf`), because agy may record an `-i` prompt nowhere else when its turn is refused. A restart resumes him with `agy --conversation=<id> --effort medium` (`NeonResumeScript`), only while the conversation is still known (`AntigravitySource.HasConversation`). `/rename MASTER AGENT` is typed as for a Codex, and he gets the watcher below. Tested on fixtures; a Neon MASTER AGENT running a whole turn has not been seen.

## His watcher, when he is a Codex or a Neon

A Codex or a Neon is not woken by a background shell ending, so the manager runs `Tools/Orchestrator/master-agent/watch.py` for him (`CodexMasterWatch`, hidden, from the project folder, without agent session variables), restarts it whenever it exits (a minute later after a failure), keeps each output in `MasterAgent/wake-*.txt` for a day, and types one line, `CodexMasterWatch.WAKE_PREFIX` plus the newest first line and the files, through `PromptTyping.TypeIfEmpty` (an empty box, read back before Enter) once he is at his prompt (`IsAtPrompt`). It runs only where the manager may start him (`MayStartItself`); with a Claude master or none it runs nothing. Its log lines are under the `master` area. Mail to `agent:master-agent` reaches either kind through the watcher's `MAIL` line (`master-agent` skill).

## Started when the manager opens

If `IsWanted` and he is not running, the manager starts him in the orchestrator's project folder (`AgentHub.ProjectOf`, `StateDir/../..`), so he has its hooks and skills; a start waits for an orchestrator to attach rather than starting him in the home folder. `MasterAgent.MayStartItself` keeps a `--screenshot` run or an `AGENTMANAGER_DATA` scratch folder from opening a real window (`AGENTMANAGER_MASTER_AGENT=1` lets a scratch run do it). That covers only the manager's own start: a probe never clicks the enabled menu items, which open a real Claude or Codex. A scratch data folder alone still reads the real `~/.claude` and adopts the real one by name, so a check with no Master Agent also points `CLAUDE_CONFIG_DIR` and `CODEX_HOME` at empty folders.

## Closed means gone

His process gone in the same Windows logon is the user closing him, by *Close window* or the terminal's X, even with the manager shut: `IsWanted` goes false and no ✕ is left (`Decorate` never shows a closed Master Agent). Only the menu's **New MASTER AGENT** brings him back, in a fresh session. He is missing for `GONE_CONFIRM` before that counts, since a registry file read mid-write drops a session for one scan.

## A restart is not closing him

Gone with `LogonAt` earlier than the current logon: `claude --resume`, or fresh when he had no transcript or the resume never appears. `SessionRestore.IsRestorable` leaves him out, so the Restore panel never runs him twice.

## Only one

The menu's *New MASTER AGENT* is greyed out and does nothing unless there is none (`MasterAgent.CanStartNew`, `AgentHub.CanStartMasterAgent`, `.menu-item:disabled`). He counts as gone only once `MasterAgent.Next` has said so (`IsWanted` false) or he never had a session, so running, starting, coming back after a restart and missing for one scan all keep it shut, and so does the time before the first scan. The item never raises him; his card does, and a card hidden with *Hide until it acts* stays hidden until he next acts. `AgentHub.StartNewMasterAgent` re-checks the rule and sets `StartingAt` under one store lock, so a stale or double click cannot start two, and the manager's own start stands aside if the menu got there first (`MasterAgent.IsStarting`, within `STARTING_WINDOW`). A live session of his kind under any of his names is adopted instead of starting another. `/clear` or `/resume` in his window keeps him the Master Agent (`MasterAgent.HandOn`, in `AgentHub.Continue`). A start that never appears gives up (`IsWanted` false) rather than opening a window every minute.

## The menu

First in the empty-space menu, as three items, each ending in its kind's mark (Claude, Codex, Neon), above a line and *New Claude* / *New Codex* / *New Neon*. They are greyed out together, since there is one of him whatever he is, and the Neon one also while `agy` is not installed (`Launcher.IsInstalled`).

## On the card

A normal-size card in the UI's flat line style: a neon blue electric border (`master-glow`, `master-line`, and `master-arc` displaced by the SVG filter `master-electric`, whose noise seed `stepElectric` in `fx.js` steps on the `LOOP_STEP_MS` timer) and a flat chip in his title row whose pins light in turn (`MasterChip.razor`, `master-cpu`), over his real state colours: the state still shows in the card's own border, the corner and the badge. Oversized, framed or 3D treatments clash with the clean flat UI; keep him the size of any card. `MasterIcon.razor` is the small version, for the menu and the chat. Always titled `MasterAgent.NAME`, pinned (docked) when a fresh one is created. The Codex look (square, title bar) gives way to his own surface on his card (`.card.master-card[data-kind]`), and far out his chip stands beside his kind's mark. Send to all (`SendPanel`, `Only` null) leaves him out.

## The Sync buttons prompt him

Every Sync button types its prompt into his window (`SyncHandOff`, `AgentHub.AskMasterAgentToSync`): `[Agent Manager, the user pressed SYNC] sync with p4`, or `... SYNC + LAUNCH] sync with p4, then launch the editor`, through `PromptTyping.TypeIfEmpty` (an empty box, read back before Enter) or his inbox when he has no console. A dialog or unsent text in his box leaves it unsent and the bar says MASTER AGENT CAN'T TAKE IT NOW; with none running it says NO MASTER AGENT TO SYNC. Which sync and how is his (the `master-agent` skill); the manager runs none ([sources.md](sources.md), *Builds and syncs*).

## His window

His window is yellow and titled MASTER AGENT. Claude Code has no flag for the colour and `-n` cannot carry the space, so the hub types `MasterAgent.STARTUP_COMMANDS` into his console (`TypeStartupCommand`, through `PromptTyping.TypeIfEmpty`), one per tick, each once per session (`TypedStartupCommands`, by text, so a renamed command is outstanding again), however old the session. **At his prompt** means alive, no dialog, not working and `IsProcessBusy` false: the registry stays busy while a background subagent runs even with his turn over, and keys typed then would queue as a message, so a session with subagents out gets them once it goes idle. They go only into an empty box, which must read back as the command before Enter and again after the pause before it: his window comes up as the user starts typing in it, and typing over a half-typed message would splice the command into it. Text in his box holds them back until it is empty. A refused command (no console, text in the box) retries after `STARTUP_RETRY` and logs once per reason (`StartupCommandFailed`). A `--screenshot` or scratch run never types: `MayStartItself` returns first.

## In the chat

What he says is a neon row with the chip (`master-said`), what he hears a faint outline (`master-heard`), and the MASTER AGENT chip shows only those (`ChatPanel`, `MasterAgentKey`, `ChatView.ShowsOnlyMasterAgent`): the filter ends when he goes, since his chip does too and a filter left on would blank the chat for good. How rows merge is in [chat.md](chat.md).

## The app icon is his chip

`AgentManager.App/AgentManager.ico` (the exe's `ApplicationIcon` and the window's `Icon`) is drawn from `MasterChip.razor`'s shapes and the `.master-*` colours in `app.css`: change the chip first, then redraw the icon to match. Small sizes need a simpler chip, since the full chip's half-pixel pins smear into a grey ring there. Windows caches a pinned taskbar icon, and `ie4uinit.exe -show` does not refresh it: re-save the pinned shortcut (same target and `IconLocation`), then `SHChangeNotify(SHCNE_ASSOCCHANGED)`.
