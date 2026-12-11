# Dispatching a large brief

How the Master Agent splits a large brief from the user into independent worker windows: the steps, the dispatch rules with what `dispatch.py` enforces, and leaving a channel you joined by mistake. It applies to a Claude and a Codex master alike.

## The steps

Once the user supplies the brief, own the split, the launch and the follow-through in this conversation.

1. Read the whole brief, cross-cutting requirements included. Check current owners with `orch.cmd status` and the task ledger, and overlapping files in your version control. Group requirements that change together into one deliverable. Give each shared file, asset or interface one writer and tell its consumers what they can rely on.
2. Choose the smallest number of workers that can make useful progress in parallel, never more than the cap (rule 1). Combine small related items. Stage a category whose inputs are still being designed. Put every requirement in the parent task, deferred work, dependencies and the final integrated check included.
3. Create a **new standalone interactive session** for each ready category. Give each assignment a unique lower-case hyphenated name (`dispatch.py` refuses anything else). Save its brief at `Saved/Orchestration/briefs/<work>/brief.md`: the user's outcome, constraints, owned files or systems, shared contracts, dependencies and the evidence that will show it is done. Use a Claude worker for a Claude master and a Codex worker for a Codex master by default; honour a requested worker kind.
4. Pick the canvas box by the work being done. Read the current names from `Canvas.Categories[].Name` in `%LOCALAPPDATA%/AgentManager/state.json` (or the folder named by `AGENTMANAGER_DATA`), and reuse the user's boxes under their full names (`dispatch.py` compares the whole name, case aside). With no close fit, use a general box: Agent Manager makes a new box for any other name, which the user does not want. Register your return address with `Tools/Orchestrator/orch.cmd --as master-agent inbox master-agent`. Then, from the project root, once per ready assignment:
   `python Tools/Orchestrator/master-agent/dispatch.py <claude|codex> <work> --title "Job Name" --category "Box name" --effort <low|medium|high|xhigh|max>`
   Pick the effort by rule 7; a Codex gets `max` as `xhigh` (`CODEX_EFFORT`). The new session gets its own window, and its card spawns inside that box.
5. Before reporting that a worker has picked up its brief, verify the PID in the assignment's `launch.json`, its live CLI and card in Agent Manager, its place inside the intended box, and the registration of `agent:work-<work>` in the orchestrator. A retry uses the same assignment name. If a launch stalled, inspect the receipt and the window first; retry from a fresh receipt only once the previous launch has failed and no worker is live. Send later corrections to `agent:work-<work>`; never launch a second window for the same job.
6. Tell the user who owns each category and what must wait. Track the assignments under the parent task, coordinate the shared editor lane, act on worker results and unblock downstream work. Check the combined outcome against the original brief and report what was verified and what still needs a decision.

## Dispatch rules

`dispatch.py` enforces the first three (it prints `REFUSED: ...` and exits 2) and appends the worker rules (`WORKER_RULES`) to each brief itself.

1. **At most `MAX_LIVE_WORKERS` workers alive at once**, counted from the live PIDs in the briefs' `launch.json` receipts. The editor is one serial lane, so past the cap workers spend their time queueing for it. Stage the rest and launch each one as a slot frees. `--over-cap` only on the user's word.
2. **Only the user's existing canvas boxes.** `dispatch.py` refuses an unknown one whenever it can read the state file.
3. **A proper name for every worker**: `--title "Menu Rework"`, the words a person would use for the job, never the assignment slug.
4. **One deliverable per worker, scoped tight.** A worker reports when it is done and stops. A follow-up the user gives it is batched into one change and one build, not a round of patches.
5. **Builds are batched by you, by default.** Workers keep reflected-header edits in a private shadow and place them only on your PLACE NOW (SKILL.md, *The queue*, a combined build). You hold the Build grant, collect every "placed", then build once.
6. **One writer per shared binary asset or system**, named in every brief.
7. **Effort by the job** (`--effort`): tuning and wiring `medium`, a feature `high`, a new system or a cross-file networking or animation job `xhigh`.
8. **What the user asks for is built, not offered again.**
9. **Fewer messages.** Each one makes both sides re-read their whole context. Send one only when the worker cannot go on without it. Address it to the agent (`--to agent:work-<work>`, `--to agent:astra-<work>`, or a Claude's owner id), never to a channel: sending on a channel joins you to it (`ai-bridge`), and then every message the pair trades wakes you. There is no leave command; take yourself off by removing `agent:master-agent` from the `channel_members:<work>` row in `orch.db`'s `meta` table.
