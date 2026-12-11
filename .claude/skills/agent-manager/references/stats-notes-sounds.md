The header stats (the pie and *tokens used*), their reset and history and what the lane slice does not measure; the notes sidebar (`t`) and its saving rules; the sounds; and a Blazor trap that closes the app.

## The header stats, their reset and history

The pie and *tokens used* count from the last reset, not over whole sessions (`Stats.cs`, `StoreData.Stats`, `StatsTests.cs`). A session's own figures only ever grow, so a reset is a baseline per agent: `Latest` keeps each agent's last figures even after its card leaves the canvas, so closing a card does not take its time out of the period. *Reset stats* (the `stats` button, `StatsPanel.razor`) closes the running stretch into `History` with nothing lost, and the panel shows each stretch's share on the lane and its change against the one before. The ledger changes every tick and rebuilds from the transcripts, so it is written every `STATS_SAVE_EVERY`. This is the Master Agent's before-and-after: compare stretches, not moments.

- **The lane slice does not measure the queue:** lane time comes from an `acquire` tool call's start and end, a `--until-granted` waiter in the background returns within a second, and after the turn ends `cursor` is null, so that wait counts as nothing and the slice falls whatever the queue does. Measure the queue with `bench.py` (`orchestration-benchmark` skill), which reads grants.
- **An older session counts only from when it is first seen after a reset**, by the transcript's first event (`AgentSnapshot.FirstEventAt`): `StartedAt` is the process, so a resumed session would otherwise dump its whole life into the stretch.
- A reset within `RESET_GUARD` of the last is ignored (a double click made a near-empty stretch and a duplicate `@key`, which Blazor throws on).
- `Stats.Prune`, run by `ManagerStore.Prune`, forgets agents with no mark that add nothing to the stretch, or the ledger grows for ever; one still adding stays until the next reset.

## Notes

Notes (`NotesPanel.razor`, `Core/Notes/NotesStore.cs`) are `.md` files in the data folder's `notes/`; never write them directly from the UI: `Stage` takes every keystroke, a timer writes through a temp file, `.history/` keeps snapshots, deletes go to `.trash/`. Notes save at once and back themselves up, so no change may skip the snapshot or the trash.

## Sounds

Sounds are synthesised with Web Audio in `fx.sound` (no audio files). Autoplay takes no browser argument: the arguments are set once, in `App.xaml.cs` (`BROWSER_ARGUMENTS`), the same for every copy, because a host whose arguments differ from a browser process already running on its data folder fails to start with `0x8007139F`. Audio unlocks on the first click or key press instead.

## A duplicate `@key` closes the app

If the manager closes itself and its log says `Attempting to return wrong pooled instance`, look for a duplicate `@key` among siblings inside a keyed element: Blazor 9 swaps the real error for this one. Key on an identity, never a timestamp (`PromptLine.Number`).
