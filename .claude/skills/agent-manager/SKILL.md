---
name: agent-manager
description: "Agent Manager (`AgentManager/`), the WPF + Blazor canvas of every Claude Code, Codex and Neon (Antigravity CLI, `agy`) agent on this machine: card states and colours, raise, close, resume, Ctrl+Z, the chat monitor and its who-is-this popup, AI-bridge strips and traces, lanes and the build and sync bar, the editor button, account switching and usage (B), MASTER AGENT's start, watcher and dock, skins, stats, notes, the SFX recorder's internals and its export pipe, --screenshot checks. Load before changing anything under `AgentManager/`; \"why is this agent red / finished / paused\", \"card on the wrong window\", \"the canvas lags\", \"agent grid\", \"intercept agent messages\"."
---

# Agent Manager

What the app shows, building, running, keys, the log and `live.json`: `AgentManager/README.md`. This skill is for changing the code. Paths are under `AgentManager/`; `Core/` and `App/` are `AgentManager.Core/` and `AgentManager.App/`. Neighbours: MASTER AGENT's job, `watch.py`, `dispatch.py` and Astra windows are the `master-agent` skill; channels are `ai-bridge`; `/all` is `all`; the orchestrator is `Tools/Orchestrator/orchestration.md`; agents using the SFX recorder's exports read `sfx-recorder`.

## Skins

The header's *skin* button switches the whole window's look live, with no restart, and the pick is saved (`ManagerSettings.Skin`). **Medieval Retro is the default** (`Skins.DEFAULT`): a new install, or a state file with no or an unknown skin, starts in it. It is a retro terminal crossed with the medieval, in colours sampled from a Claude Code window running the Slayer Banner and Slayer Think mods (`ClaudeMods/`): gold and iron chrome on near-black, Cinzel for names and headings, the banner's horned helmet on the boot screen, and a working card's sword line with its activity word. **Standard** (id `default`) is the plain look. A card's state keeps its colour in every skin; only red and yellow take the skin's sampled red and amber. The window, title-bar and taskbar icon follow the skin (the banner's horned helmet in Medieval Retro, the MASTER AGENT chip in Standard), and so do the user's desktop shortcut and taskbar pin. How skins are built, the rules that keep Standard untouched, and adding one: [references/canvas.md](references/canvas.md), *Skins*.

## Map

| Concern | Where |
|---|---|
| Poll loop and every action | `Core/AgentHub.cs` (`Tick`, `Decorate`, `Number`, `PlaceNewCards`) |
| Claude registry, transcripts, subagents | `Core/Claude/` (`ClaudeRegistry.cs`, `ClaudeSource`, `ClaudeLines`) |
| Codex rollouts, the daemon, windows | `Core/Codex/` (`CodexSource`, `CodexLines`, `CodexWindows`) |
| Neon (Antigravity CLI) transcripts and windows | `Core/Antigravity/` (`AntigravitySource`, `AntigravityLines`, `AntigravityWindows`), fixtures in `AgentManager.Tests/Fixtures/Antigravity` |
| Turns and tools, both kinds | `Core/Transcripts/` (`SessionTracker`, `ActivityRules`, `Questions`, `BridgeRules`) |
| Card state | `Core/StateClassifier.cs` |
| Orchestrator feed and `orch.db` | `Core/Orchestration/` (`OrchestratorReader`; `StatusFeed.Parse`, `InboxParser` in `OrchestratorData.cs`; `LaneMetrics`; `OrchestratorBriefs`) |
| Build and sync bar, editor button, the sync question | `LaneWatch`, `UbtLog`, `LaneProgressRules`, `DepotSync`, `SyncHandOff` in `Core/Orchestration/`, `LaneProgressPanel.razor`, `SyncReminderBar.razor`, `SyncLaunchPrompt.razor`; `EditorLaunch` |
| Chat monitor, name popup | `Core/Chat/` (`ChatLog`, `ChatView`, `SessionOrigins`), `ClaudeOrigins`, `CodexOrigins`, `ChatPanel.razor` |
| Canvas | rules `Core/CanvasLayout.cs`, state `Core/State/CanvasState.cs`, selection `Core/CardSelection.cs`, view and drags `App/wwwroot/js/canvas.js` |
| Bridge strip and traces | `BridgeRules`, `BridgeStrip.razor`, drawing `App/wwwroot/js/bridges.js` |
| Master Agent | `Core/MasterAgent.cs`, `Core/CodexMasterWatch.cs`, role `App/MasterAgent/master-agent-prompt.md` |
| Close, X, Ctrl+Z | `CardClose`, `GridUndo`, `AgentHub.CloseAgent` / `SettleClose` / `IsHidden` / `DeleteCategory` |
| Send, rename, typing | `Delivery.Plan`, `AgentRename` + `Composer`, `Core/Windows/ConsoleInput.cs`, `PromptTyping` |
| Accounts and usage (B) | `Core/Accounts/` (`ClaudeAccounts`, `CodexAccounts`, `AccountGuard`, `AccountRules`, `LimitRecovery`, `UsageBoard`, `UsageFetch`, `UsageLines`), `UsagePanel.razor`, the account menu in `Main.razor` |
| Restore, stats, notes | `SessionRestore` + `RestorePanel.razor`; `Stats.cs` + `StatsPanel.razor`; `Core/Notes/NotesStore.cs` |
| Skins | `Core/State/Skins.cs`, `wwwroot/css/skin-medieval-retro.css`, `fx.setSkin`; the icon: `App/SkinIcon.cs`, `Core/Windows/ShortcutIcons.cs`, `App/Icons/`, `tools/icon/make_skin_icon.py` |
| SFX recorder | `SfxPanel.razor`, `wwwroot/js/sfx*.js`, `Core/Sfx/`, `SfxMcp/` |
| Saved state | `Core/State/ManagerStore.cs` (`StoreData`, `AgentMark`, `ManagerSettings`) |
| The orchestrator (`orch.exe`) | `AgentManager.Orchestrator/` (library), `Orch/` (the AOT exe), `AgentManager.Orchestrator.Tests/`, `publish-orch.cmd` (`--install`), `Tools/Orchestrator/tests/orch_exe_test.py` |
| Log, `live.json`; Windows APIs | `Core/Diagnostics/` (`AppLog`, `HubJournal`); `Core/Windows/` |
| Page | `App/Components/Main.razor` (keys `HandleKey`, card menu `MenuFor`), `AgentCard.razor`, `Ascii.cs`, `wwwroot/css/app.css`, `wwwroot/js/fx.js` |

Tests: `AgentManager.Tests`, a file per area; `StateTests.cs` also holds the chat log and orchestrator cases, `TranscriptTests.cs` the line parsers and `BridgeRules`.

## References

| Topic | File | Read before |
|---|---|---|
| Claude's registry and transcripts, where agent messages are read, reasoning effort, Codex rollouts and the daemon, empty Codex windows, Neon (Antigravity) transcripts and windows, the orchestrator feed and `orch.db`, the build bar and the editor button, card titles, a card following its window across `/clear` | [references/sources.md](references/sources.md) | changing any source, liveness or titles; a message missing from the chat |
| Which window a Codex thread is in | [references/codex-windows.md](references/codex-windows.md) | changing `CodexSource` or `CodexWindows`; a Codex card raising, sending to or closing the wrong window |
| How a card becomes red, turquoise, yellow, orange, purple, green, paused, finished or idle | [references/state-rules.md](references/state-rules.md) | touching `StateClassifier`, `Questions`, or a "wrong colour" report |
| Placement, input, selection and the group drag, the dock, boxes, subagent tabs, far zoom, crispness, cost at rest, Claude and Codex looks, the launch animation, skins | [references/canvas.md](references/canvas.md) | any canvas, card-look, CSS animation, skin or performance change |
| *Close window*, *Close N windows*, a closed Astra, the double-click X, ctrl+click, Ctrl+Z and redo, a raise that seems to do nothing | [references/cards-and-windows.md](references/cards-and-windows.md) | changing how cards leave or come back |
| MASTER AGENT: start, adoption, one only, closed vs restarted, his watcher, card, window, chat rows, the app icon | [references/master-agent.md](references/master-agent.md) | anything about him in the manager |
| The bridge strip, when a channel shows, bridge posts in the chat, peers, the trace between cards | [references/bridges.md](references/bridges.md) | touching `BridgeRules`, `BridgeStrip.razor`, `bridges.js` |
| Chat row merging, the who-is-this popup, encrypted Codex messages | [references/chat.md](references/chat.md) | touching the chat monitor |
| New agents, Send, Rename (F2), Restore after a restart | [references/send-rename-restore.md](references/send-rename-restore.md) | anything that types into an agent or starts one |
| Header stats and their reset, notes, sounds | [references/stats-notes-sounds.md](references/stats-notes-sounds.md) | touching `Stats.cs`, `NotesStore`, `fx.sound` |
| The SFX recorder (`s`): capture, takes and clips, the SFX agent, the effect chain, export, the `sfx` export service, the game hand-off | [references/sfx-recorder.md](references/sfx-recorder.md) | touching `SfxPanel.razor`, `sfx.js`, `Core/Sfx`, `SfxMcp`, the agent's skill |
| Switching the Claude and OpenAI accounts, *Add account*, sign-in results, testing without a real login | [references/accounts.md](references/accounts.md) | touching `ClaudeAccounts`, `CodexAccounts` or a sign-in |
| Limits each CLI records, fetched usage, `AccountGuard`'s rules, Codex after a move, agents stopped on the limit, the usage panel (B) | [references/usage.md](references/usage.md) | touching `AccountGuard`, `AccountRules`, `LimitRecovery`, `UsageBoard` |
| The orchestrator's code: shape, the contracts it keeps, how it is installed (the run copy, the daemon's handover), changing it, its tests and frozen goldens, where it is not faithful to the Python original | [references/orchestrator-port.md](references/orchestrator-port.md) | touching `AgentManager.Orchestrator`, `Orch`, `publish-orch.cmd` or `orch.cmd` |
| `--screenshot`, scratch data, Neon cards from a scratch agy folder, fake agents, a real CLI with no window, measuring canvas work | [references/testing.md](references/testing.md) | testing anything |

## Read-only contract

- Never write, lock or hold open a transcript, a registry file, a rollout or `orch.db`, not even to test whether one is in use: agents append while the manager reads. Open files with `JsonlTail.OpenShared`, SQLite with `Mode=ReadOnly`, and ask who holds a file through `FileHolders` (Restart Manager), never by trying an exclusive open.
- It writes only its data folder (`AGENTMANAGER_DATA`, else `%LOCALAPPDATA%/AgentManager`), plus exactly these: the login of the account the user clicks ([references/accounts.md](references/accounts.md)), what `AccountGuard` does when usage runs out, the renewal of a saved Claude login's expired token to fetch its usage (a usage fetch itself is a read; [references/usage.md](references/usage.md)), and, in the user's own copy only, the icon field of their Agent Manager shortcuts (the desktop one and the taskbar pin, those whose target is the running exe) when the skin changes (`ShortcutIcons.Point`; [references/canvas.md](references/canvas.md), *Skins*).
- It acts on agents only for the user (raise, close, resume, new windows, Send, Rename, Restore), for MASTER AGENT (start, startup commands, a Codex or Neon master's watcher), for the SFX recorder (its own headless agent, kept off the grid; and, in the user's own copy only, on the user's typed words, a game agent started in the project with a brief), and through the `sfx` export pipe, which renders into `recordings/exports` and writes nothing else ([references/sfx-recorder.md](references/sfx-recorder.md)).
- Its orchestrator commands are Send's inbox fallback (`orch.cmd --as user msg` to a Claude with no console) and the header's editor button (`EditorLaunch`: an `Editor` grant in the user's name, `editor_rebuild.py --relaunch-only`, then `finish`; [references/sources.md](references/sources.md)). It has no hold button and runs no other orchestrator command.
- **p4 only through `Tools/Orchestrator/tools/sync.py`, and never a sync.** The read-only `--check` runs when the user clicks the editor button and, in the user's own copy only, when an editor appears that the manager did not open and once a minute while a failed sync's red bar shows (it goes when nothing is behind). Every Sync button (the reminder's SYNC, the editor prompt's SYNC + LAUNCH) types `[Agent Manager, the user pressed SYNC] sync with p4` (or `... SYNC + LAUNCH] sync with p4, then launch the editor`) into MASTER AGENT's window, only into an empty box (`PromptTyping.TypeIfEmpty`), or his inbox with no console (`SyncHandOff`, `AgentHub.AskMasterAgentToSync`); with no live master the bar or prompt says so in its one line and nothing syncs. A project with no `sync.py` (no Perforce) never shows the bar or the question: `DepotSync.Check` reads it as nothing behind.
- **Saved logins are DPAPI-protected and stay where they are** (`*.account` under the data folder's `accounts/`): never print one or copy it anywhere else, and never test with a copy of a real login, because a token used from a second place can invalidate the live copy. Test with fake tokens in scratch folders ([references/accounts.md](references/accounts.md)).
- All console attaching goes through `ConsoleInput.Attached` (its `GATE`): a process has one console at a time, so two threads would detach each other.
- `Launcher.ForgetAgentSession` drops the `CLAUDE*` / `CODEX*` variables a parent agent set, or a Claude the manager resumes thinks it is a child and stops saving its transcript. Start the user's copy from Explorer or a shortcut, not an agent shell.
- **Log events, not ticks:** `AppLog` writes one line per event (a state change, a message, a lane change, a user action and its result, an error once), found by `HubJournal` diffing snapshots. What an agent debugging the app would need belongs in the log or `live.json`. `AppLog` stays silent until `Configure`, so tests never write the real log. The log is shared by every running copy: each write seeks to the end first, and a `--screenshot` run tags its lines.

## Formats it does not own

Another program writes each of these: change a parser only against a real sample, and a contract only with the other side.

- **Claude registry** `<claude dir>/sessions/<pid>.json`: alive while that pid runs with that `procStart`. `status` stays `busy` after `end_turn` while a background subagent runs, so `IsWorking` is busy and not `SessionTracker.HasTurnEndedForNow`; `IsProcessBusy` keeps the raw value for deciding when typing is safe.
- **Claude transcripts** `<claude dir>/projects/<folder>/<sessionId>.jsonl`, subagents in `<sessionId>/subagents/agent-<id>.jsonl` + `.meta.json`. Sidechain lines are skipped in the main transcript only.
- **Claude messages:** the sender has the `SendMessage` call; a receiver has a `queue-operation` / `enqueue` line holding `<cross-session-message>` or `<agent-message>` (a hand-back). Read the enqueue: a message that arrives mid-turn never becomes a `user` line.
- **Codex rollouts** `<codex dir>/sessions/YYYY/MM/DD/rollout-*.jsonl`: time comes from `item_completed` timings, not line gaps (`HasItemTimings`); `request_user_input` blocks (red), `request_user_input_async` does not (yellow); `parent_thread_id` marks a subagent; review threads are ignored. Recency is the newest event read (`CodexSource.LastWrite`), never the file time, which the daemon keeps stale.
- **Feed** `<project>/Saved/Orchestration/orch-status.json`, written by `write_status` in `orch.exe`, read by `StatusFeed.Parse` and the editor plugin: add fields, never rename one.
- **`orch.db`:** `inbox` (text from `cmd_msg` / `notify`, parsed by `InboxParser`), `grants` (`LaneMetrics`), `owners`, `tasks`, `meta` keys `channel_members:<work>`.
- **Mirrors of the orchestrator's rules:** `OrchestratorReader.Conflicts` = `conflicts`; `ActivityRules.UsesEditor` = `RX_EDITOR_RPC` + `mcp__unreal*`; card titles = `refresh_titles`; `BridgeRules.AstraJoinLine` matches `join_prompt` in `astra.py`; the lane activity the build bar reads = `grant_activity`.
- **Layout:** the project is `StateDir/../..` (`AgentHub.ProjectOf`), where Send's fallback runs `Tools/Orchestrator/orch.cmd`. An orchestrator is found from an agent's folder, `ORCH_STATE` or `OrchestratorDirs`.
- **Codex windows:** the app-server daemon holds every rollout and Codex records no thread-to-window link, so the window is inferred, and a wrong one sends Raise, Send and Close to someone else. Read [references/codex-windows.md](references/codex-windows.md) before changing `CodexSource` or `CodexWindows`.

## State rules

`StateClassifier.Classify` (`StateTests.cs`); the order of `AgentState` in `Model/Enums.cs` is the attention order. The whole ladder and where each fact comes from: [references/state-rules.md](references/state-rules.md).

- **A card answers one question, who has the agent's next move**, from ranked evidence: the first rule that answers decides, nothing stacks, and facts (a dialog, the queue, a filed task, a bridge partner) rank above the agent's words.
- **A false finished is worse than a false red:** red must mean "waiting on you", and a wrong red clears with `m`. That rule never lets prose overrule a fact.
- **Red:** a dialog (`PendingQuestion`, `WaitingFor`); the newest task blocked on the user; a turn ended on a question (`Questions.Find`); a last message leaving the next step to the user (`Questions.FindRequest`); a turn over with a local server up (`ActivityRules.IsServer`). **Turquoise:** a task the agent filed with `task test`.
- **The transcript ends the turn.** `TurnResumed` reopens it on a main-thread `api-request`, an assistant line or a `ClaudeLines.WAKE_PREFIXES` line; a system reminder, a local command (`/rename`) or `!` input keeps the agent at its prompt.
- **Paused:** turn over and someone other than the user has the next move (a bridge partner, its own listener, an open task from its last `OPEN_TASK_TURNS` prompts); the card names who. **Finished:** turn over, nothing running, nothing asked, no recent open task. A server is not work.
- **Purple:** `LaneInfo.HoldsLane` or a current tool that `UsesEditor`. **Orange:** queued or paused by the user's hold; the status names `QueuedBehind`. **Yellow:** working with an unread question. **Green:** a turn or subagent running. Never prompted is idle.
- A wrong card is first a missing fact or a fact ranked too low; add a `StateClassifierTests` case from the real transcript lines before touching `Questions`.

## Card identity

- **A card is a window.** `/clear` or `/resume` starts a new session in the same process; `TakeReplacements` → `AgentHub.Continue` moves the number, pin, canvas spot and order slot to it, and marks the old one dismissed with number 0. Only while the manager runs.
- `IsHidden`: dismissed only until a newer event; a handed-on session still alive was handed on by mistake and shows again; `ClosedWithNoWindow` holds until a window shows the thread.
- **Titles:** Claude: a registry name with `nameSource` `user`, else `custom-title` / `agent-name`, else `ai-title`, else the first prompt; never the derived registry name. Codex: `thread_name` from `session_index.jsonl`; an Astra is `BridgeRules.AstraTitle`.
- **A closed Astra leaves no card** (`LeavesNoClosedCard`, in `Decorate`): skipped, not dismissed, so the thread running again gets its card back; dropped from `GridUndo` too.
- **Reasoning effort** shows on every card only as a record says it ran ([references/sources.md](references/sources.md), *Reasoning effort*).

## Close and Ctrl+Z

- `Main.BeginClose` marks the card at once and runs `AgentHub.CloseAgent` off the UI thread. `ClosingAt` animates it until `SettleClose`: gone → dismissed; alive after `CLOSE_WAIT` → refused, back to normal.
- `WindowRaiser.Close` ends the process itself when it finds no window. A card with no pid is only taken off the grid (`CloseCardWithNoWindow`).
- `CardClose.CanOffer` (finished, alive, not closing) gates the double-click X; Ctrl+click never closes the Master Agent. `Main.ClickFinished` holds an offering card's raise for `DOUBLE_CLICK_WAIT`, or the raised window takes the second click.
- *Close N windows* on a Shift selection closes each card exactly as its own *Close window* would, leaves out MASTER AGENT, and is one undo step per card.
- `GridUndo` holds every hand edit of the canvas (a card removed or closed, a box made, deleted, moved, resized, renamed or recoloured, a drag, a group drag, a pin) as an `UndoStep` that gives back its own inverse, with a redo list (Ctrl+Y, Ctrl+Shift+Z). It changes marks and layout only and never starts or closes anything. Details: [references/cards-and-windows.md](references/cards-and-windows.md).

## Master Agent

Rules `MasterAgent.cs` (`MasterAgentTests`), state `StoreData.MasterAgent`, run by `AgentHub.SettleMasterAgent`. His job: the `master-agent` skill. Everything else: [references/master-agent.md](references/master-agent.md).

- **Only one.** `CanStartNew` stays false until `Next` says he is gone; `StartNewMasterAgent` checks and sets `StartingAt` under one store lock. `RunningSession` adopts a live session of his kind by id, start mark or name (`NAME`, `SESSION_NAME`) instead of starting another, so rename refuses those names (`IsReservedName`).
- **Closed means gone:** missing for `GONE_CONFIRM` in the same Windows logon sets `IsWanted` false and leaves no ✕. An earlier logon resumes him; `SessionRestore.IsRestorable` leaves him out of the restore panel.
- **Starting:** always at `MasterAgent.EFFORT`, as a flag. Claude via `FreshCommand` (`-n SESSION_NAME`: a space does not survive Windows Terminal and cmd). Codex has no session id or system-prompt flag and opens no thread until its first prompt, so `start-codex.cmd` (`CodexFreshScript`) opens with `CODEX_START_MARK` and `IsMarkedStart` adopts that thread. A Neon is the same: `start-neon.cmd` (`NeonFreshScript`) opens agy with the mark as its `-i` prompt, and `IsMarkedStart` adopts that conversation, never a *New Neon* empty-window card.
- **Typing into his window:** startup commands (`StartupCommandsFor`) one per tick, once per session, only at his prompt (`NextStartupCommand`: `IsProcessBusy` false, no dialog) and only into an empty box (`PromptTyping.TypeIfEmpty`), since keys typed while a background subagent runs queue as a message. A Codex or Neon master's watcher (`CodexMasterWatch`, running `watch.py`) wakes him with a `WAKE_PREFIX` line the same way.
- **`MayStartItself`** is false for `--screenshot` and for an `AGENTMANAGER_DATA` run (unless `AGENTMANAGER_MASTER_AGENT=1`); it gates the automatic start, the typing and the watcher, not the menu item. A scratch data folder still reads the real `~/.claude` and adopts the real one by name: point `CLAUDE_CONFIG_DIR` and `CODEX_HOME` at empty folders too.
- **Dock:** pinned means docked (`CanvasLayout.IsDocked`), rendered in `#canvas-dock` outside `#canvas-world` so pan and zoom never move it; `LiftDocked` parks his spot in `CanvasState.Parked`, `TakeParked` restores it.
- He and every new agent start in the orchestrator's project (`AgentHub.DefaultFolder`): a session started elsewhere gets none of its hooks or skills.

## Canvas and page

Detail: [references/canvas.md](references/canvas.md).

- **A card never moves by itself:** only a drag, a spawn or the user's own Ctrl+Z or redo writes a position (`PlaceNewCards`, `SpotForNewCard`, spawn spots kept for `SPAWN_SPOT_WAIT`; dispatch boxes, the SFX box and a bridge partner's box for spawns). Render reads positions from `Hub.Board()`, never the snapshot, or a tick computed before a drop paints the card back.
- **Style ownership:** .NET renders `left`, `top` and `z-index`. A drag never touches layout while it lasts: the card (or a box and the cards it carries, `.canvas-carried`) is its own layer and moves by `style.translate`, written once per frame (`scheduleDrag`); `left` / `top` are written once, on drop (`commit`; `undo` on Esc). Blazor rewrites a card's whole style attribute, so `fx.flip` calls `canvas.reapply` and `bridges.reflow`. Never render a style on `#canvas` or `#canvas-world`: their transform is the view.
- `.scr` and `.num` text belongs to `fx.js`; Blazor renders only `data-text`. `--z` lives on one stylesheet rule (`zoomRule` in `canvas.js`).
- **At rest it costs nothing:** `fx.stepLoops` steps every infinite CSS animation from a timer, reading every animation before writing any, and skips while the page is hidden; a minimized window hides its WebView. Never put a SMIL `<animate>` on a filter.
- **Frames are uncapped** (`App.xaml.cs` `BROWSER_ARGUMENTS`, `--disable-frame-rate-limit`), so anything on `requestAnimationFrame` runs as fast as the machine can: a cosmetic loop runs on a timer (`fx.nextTextFrame`).
- **An entry animation fills `backwards`,** never `both` or `forwards`, or it holds `opacity`, `transform` and `filter` above every rule.
- **The host stays quiet:** `ProcessTable.Capture` reads one process at a time, never `CreateToolhelp32Snapshot`, which walks every thread on the machine.
- **Skins** live in their own `skin-<id>.css` under `html[data-skin="<id>"]`, so the plain *Standard* look is untouched by construction; Medieval Retro is the default (`Skins.DEFAULT`); a state keeps its colour in every skin.
- Keep `Microsoft.AspNetCore.Components.WebView.Wpf` on 9.x (`Directory.Packages.props` says why). WebView2 browser arguments are set once, in `App.xaml.cs`, the same for every copy: a host whose arguments differ from a browser process already running on its data folder fails to start (`0x8007139F`), so a scratch run gets its own `WEBVIEW2_USER_DATA_FOLDER`.
- `AgentManager.ico` is drawn from `MasterChip.razor`: change both together.

## Chat, bridges, send, rename, restore, stats, notes

- **Chat:** `ChatLog` merges the sender's and receivers' records of a message by text within `MERGE_WINDOW`, same sender only (`IsSameSender`); a broadcast is one row ([references/chat.md](references/chat.md)).
- **Bridges:** a card shows a channel only while `BridgeRules.IsLive`; a mailbox is never a bridge; `BridgeRules.Links` picks the traces and `bridges.js` only draws ([references/bridges.md](references/bridges.md)).
- **Send** types into the agent's own console (`ConsoleInput.Type`), never the desktop; **Rename** never sets a title, it types `/rename`; **Restore** never runs an agent twice ([references/send-rename-restore.md](references/send-rename-restore.md)).
- **Stats** are per-agent baselines from the last reset; **notes** go through `NotesStore.Stage`, which keeps snapshots and a trash ([references/stats-notes-sounds.md](references/stats-notes-sounds.md)).

## SFX recorder

The `s` panel records from the user's microphone, its own headless Claude sets the effect knobs from the user's words, and exports go to `recordings/exports`. Other agents export through the `sfx` MCP tools, which the running manager serves on a named pipe. Internals: [references/sfx-recorder.md](references/sfx-recorder.md); how an agent uses the exports: the `sfx-recorder` skill.

## Verifying a change

1. `dotnet test AgentManager.Tests`; the rules are pure functions, so add the case there.
2. **UI:** `AgentManager.exe --screenshot out.png [--delay ms] [--size WxH] [--eval js] [--eval-seconds n]` writes `out.png`, `out.window.png` and the script's result as `out.txt` (a returned promise is awaited). Look at the image before reporting. Always on a scratch `AGENTMANAGER_DATA`.
3. **Fake agents** for anything that clicks a card; **a scratch CLI on a pseudo console** for anything typed into one.
4. **A click that "does nothing"** may have worked: `WindowRaiser.Raise` raises a window where it is, perhaps on another monitor.
5. **A running manager:** README, *Logs and live state*. A copy in `Publish/` lacks a change until `publish.cmd` runs again.

Recipes for each: [references/testing.md](references/testing.md).

## Symptoms

| Symptom | Usual cause | Read |
|---|---|---|
| "it says finished but he's waiting on me" / red when nothing is asked | a fact missing or ranked too low (an answer not counted, a partner's unread post, a wait never filed with `task block --on`, a monitor or listener not counted); only then `Questions.FindRequest` | [state-rules.md](references/state-rules.md) |
| A card flips between two Codex agents, Raise or Close hits the wrong window, "no process id known" | a thread placed on the wrong window, or the daemon taken for a window | [codex-windows.md](references/codex-windows.md) |
| A new Codex window has no card | an empty-window card not given (`FindEmptyWindows`) | [sources.md](references/sources.md) |
| A closed card that cannot be closed, or a ✕ left behind | the remembered window, `ClosedWithNoWindow`, `LeavesNoClosedCard` | [cards-and-windows.md](references/cards-and-windows.md) |
| The canvas lags, or the manager uses CPU at rest | an unstepped looping animation, a SMIL `<animate>` on a filter, a layer left on after a gesture | [canvas.md](references/canvas.md) |
| The manager closed itself; its log says `Attempting to return wrong pooled instance` | a duplicate `@key` among siblings: Blazor 9 swaps the real error for this one. Key on an identity, never a timestamp | [stats-notes-sounds.md](references/stats-notes-sounds.md) |
| A second MASTER AGENT, or his window not yellow and named | the one-only rule; startup commands waiting for his prompt and an empty box | [master-agent.md](references/master-agent.md) |
| A bridge row that never clears, or bridges that make no sense | `BridgeRules.IsLive`, the peer mapping, a mailbox taken for a bridge | [bridges.md](references/bridges.md) |
| A message missing from the chat, or one row per receiver | the receiver's enqueue line not read, records not merged by text and sender | [sources.md](references/sources.md), [chat.md](references/chat.md) |
| A probe renumbered the user's cards | it read the real `state.json` mid-write | [testing.md](references/testing.md) |
| "I'm out but it's half used", an account stuck out | refusal versus figures by stored time, `IsRefusalOvertaken`, credits refusals | [usage.md](references/usage.md) |
| "Invalid code" in *Add account*, a sign-in that seems lost | `claude auth login`'s silent prompt; look at the log and `accounts/` first | [accounts.md](references/accounts.md) |
| An agent's export "did nothing" | the manager is not running, or the agent opened a second one | [sfx-recorder.md](references/sfx-recorder.md) |
