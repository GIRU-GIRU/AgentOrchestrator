---
name: sfx-recorder
description: "Using sounds the user recorded in Agent Manager's SFX recorder (its `s` panel): where the exports land (`recordings/exports`, `name_NN.wav` mono 48 kHz 24-bit with a JSON beside each), the `sfx` MCP tools `sfx_list` and `sfx_export` and their arguments, registering them, the brief a recorder hand-off writes and what a project agent does with it. Load for \"use a recorded sound\", \"export takes\", \"sfx_list\", \"sfx_export\", \"put the user's recording in the game\", \"Read the brief at ...handoffs\", an `SFX in game:` session."
---

# The SFX recorder's exports, for a project agent

The user records sound effects with their own voice in Agent Manager's SFX recorder (the `s` panel). Each take is split into clips at its silences, filed by **character** and **folder**, and processed by the recorder's own agent into a **voice**: the effect knobs for that character, with numbered versions (v1, v2…) the user rated. This skill is how another agent gets those sounds out and into a project. How the recorder itself works (changing its code): the `agent-manager` skill, `references/sfx-recorder.md`.

## Rules

1. **Export through the `sfx` MCP tools, never a second Agent Manager.** The tools render inside the user's running manager, with no window. Never start Agent Manager yourself to export, and never drive its window. If a tool answers that Agent Manager is not running, tell the user to start it and stop there.
2. **Never touch the recorder's files.** `takes/` holds the raw recordings and their sessions, `voices/` the conversation with its agent; read exports, write nothing in the data folder. A new export is always a new numbered file, never over an earlier one, so asking again is safe.
3. **The exports are finished but not levelled.** They are cropped, processed and peak-normalised to the voice's `peak` knob. Level them against the project's own sounds as the game plays them, in the project's own audio pipeline.
4. **The user's recordings are their own work**, not licensed, downloaded or generated audio, so they may go into the project's tracked source audio.
5. **Only the user can judge a voice, by ear.** Nothing you measure proves it sounds right; end by asking the user to listen.

## Where the files are

- The manager's data folder: `AGENTMANAGER_DATA` if set, else `%LOCALAPPDATA%/AgentManager`. Its recordings are in `recordings/` there.
- **Exports:** `recordings/exports/<name>_NN.wav`, mono, 48 kHz, 24-bit, numbered `_01`, `_02`… at the next free number. Beside each is `<name>_NN.json`: the take and clip it came from, what the user told the recorder's agent up to the version used, the knobs, the pitch offset of a variation, the seed and the peak. Read it to know which take, clip and version a file is.
- **Hand-off briefs:** `recordings/handoffs/<stamp>-<where>.md`, one per "put it in the game" (below).
- The exporter: `AgentManager/AgentManager.Core/Sfx/SfxExporter.cs`; the file writer: `RecordingsStore.Export`.

## The tools

`sfx-mcp.exe` speaks MCP over stdio and passes each call to the running manager over a named pipe only this Windows user can open (`AgentManager.Sfx.<user>`; `AGENTMANAGER_SFX_PIPE` moves both ends, for tests). The schema is in `AgentManager/AgentManager.Core/Sfx/SfxMcp.cs`.

- **`sfx_list`** (no arguments): each character's voice (its versions, what the user said for each and which they liked, and the version its knobs are on now), and every take by character and folder with its id, name, length and clip count. Call it before `sfx_export`.
- **`sfx_export`** renders takes into WAV files and returns their paths. Arguments, all optional, but name some takes:
  - `takes`: take ids from `sfx_list` (`take-YYYYMMDD-HHMMSS`); or
  - `character`: every take of that character (any case), with `folder` for only one of its folders;
  - `version`: a version N of the takes' character's voice; leave it out for each take's character's voice as last set;
  - `variations`: files per clip, each at a slightly different pitch, so a sound does not repeat in game (default 1, at most `SfxVariations.MAX_COUNT`);
  - `name`: the file name stem (default each take's folder, else its character);
  - `clips`: clip numbers from 1 (default all).
- **Refusals** come back as the tool's error text: a `version` for takes of two characters (a version names one voice: export one character at a time, or leave `version` out); a version that does not exist (it names the range); a voice with no versions yet; Agent Manager not running.

## Registering the tools

Publish once with `AgentManager/publish-sfx-mcp.cmd` (to `AgentManager/SfxMcp/publish/`), then register for the user's own Claude Code and Codex, at user scope, never in a project's shared `.mcp.json`:

```
claude mcp add --scope user sfx -- "<repo>\AgentManager\SfxMcp\publish\sfx-mcp.exe"
codex mcp add sfx -- "<repo>\AgentManager\SfxMcp\publish\sfx-mcp.exe"
```

A running agent holds `sfx-mcp.exe` open, so it is republished only when its code changes and no session uses the tools. A session started before registering needs a restart (or `/mcp`) to see the tools.

## A hand-off from the recorder

When the user tells the recorder's agent to export and "put it in the game as …", the recorder exports, writes a brief into `recordings/handoffs/`, and starts a Claude in the orchestrator's project named `SFX in game: <where>` whose first prompt is only `Read the brief at <path> and do what it asks.` The brief's text is `SfxGameHandoff.Brief` (`AgentManager/AgentManager.Core/Sfx/SfxGameHandoff.cs`): the user's words, where it goes in their words, the take with its character and folder, and the files. If that is you:

1. **Load the project's audio skill or docs first**, if it has them, and do it the way this project adds audio.
2. **Find the sound the user means** (the event, cue or asset). If it is not clear which, or none exists yet (a new one needs code or a Blueprint to play it), ask the user before you make anything.
3. **Several files are usually takes of one sound** for the event to pick between; ask if they look like different sounds. For more files (other takes, a whole folder or character, another version of the voice, more variations), call `sfx_list` and `sfx_export`.
4. **Replace the existing sound's audio in place** where the project allows it, so everything that plays it keeps working.
5. **Level against the game's own sounds** as the game plays them: the recorder's peak is not the game's level.
6. **Rebuild whatever the audio middleware needs** only while no PIE runs, check out what you change, and **submit nothing**.
7. **End with `orch.cmd task test`** naming what to listen for and where, and tell the user the same: nobody has heard it in game until they have.

The brief stays in `recordings/handoffs/` as the record of the ask.
