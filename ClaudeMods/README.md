# Claude Code mods

Two mods for Claude Code's terminal. Agent Manager's Medieval Retro skin takes its colours from them. This folder is a plugin marketplace called `agent-orchestrator-mods`.

| Mod | What it does |
|---|---|
| `slayer-think` (Slayer Think) | Swaps the thinking line under the prompt for a medieval one: a gold cross, a word for what Claude is doing (PONDERING, FORGING, SCRIBING...) that decodes from runes, a sword with a glint, the effort level and the turn's time. In a narrow window you get the normal line. |
| `slayer-banner` (Slayer Banner) | Swaps the welcome screen's mascot for a horned helmet. The version, model, plan and folder lines stay. |

## Install

With this repo cloned to `<repo>`:

```
claude plugin marketplace add <repo>/ClaudeMods
claude plugin install slayer-think@agent-orchestrator-mods --scope user
claude plugin install slayer-banner@agent-orchestrator-mods --scope user
```

Or inside Claude Code: `/plugin marketplace add <repo>/ClaudeMods`, then `/plugin install slayer-think@agent-orchestrator-mods` and `/plugin install slayer-banner@agent-orchestrator-mods`. Open sessions pick them up with `/reload-plugins`, the banner shows on the next new session.

To remove one: `claude plugin uninstall slayer-think@agent-orchestrator-mods` (or `slayer-banner@...`).

## Changing a mod

Claude Code reads the mods straight from this folder, so `/reload-plugins` picks up an edit. Check it with:

```
claude plugin validate <repo>/ClaudeMods
claude plugin test <repo>/ClaudeMods/slayer-think
claude plugin test <repo>/ClaudeMods/slayer-banner
```

The thinking line is drawn in `slayer-think/hooks/hud.ts`. The helmet is the `SPRITE` rows in `slayer-banner/hooks/register.tsx`, keep it symmetric.
