# Antigravity CLI (agy) transcript fixtures

These are **reconstructions, not recordings**: no `agy` session had been recorded when they were written.
Each line follows the record shape third-party readers quote verbatim (Agent Sessions' guide for agy 1.1.14, the
`whatsmyagentdoing` parser for 1.4.12, `kalindudc/burn` issue 25, the dev.to tutorial's sample lines) and uses only the field
names and `CORTEX_STEP_TYPE_*` / `CORTEX_STEP_STATUS_*` values found in the agy 1.5.29 Windows binary's strings.

Replace them with the tail of a real `~/.gemini/antigravity-cli/brain/<id>/.system_generated/logs/transcript.jsonl` as soon
as one exists, keeping the test's expectation.

- `finished.jsonl`: a prompt, a command, the answer: the turn ended.
- `working.jsonl`: a file read still RUNNING.
- `approval.jsonl`: a command step WAITING (taken to be the approval prompt; unverified).
- `question.jsonl`: an `ask_question` call whose step is still running.
