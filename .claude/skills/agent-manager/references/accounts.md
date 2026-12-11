Switching the Claude and the OpenAI (Codex) account from the top-bar button: what each login is, what a switch must replace and lock, what moves running agents and what does not, *Add account* for each, sign-in results, and how to test any of it without a real login. What happens when usage runs out is [usage.md](usage.md).

Contents: Claude: one login per machine · Claude: Add account · Claude: testing a sign-in · OpenAI: the login · OpenAI: what a switch moves · OpenAI: Add account and sign-in results · OpenAI: testing · Google (Neon): not built

The top-bar button names the account in use and switches it. Saved logins are DPAPI-protected (`*.account` under `%LOCALAPPDATA%/AgentManager/accounts`), so they only open for this Windows user on this machine. Never print one or copy it anywhere else. A token used from a second place can invalidate the live copy, so never test with a copy of a real login: fake tokens in scratch folders, and `claude auth status` to see what Claude reads.

## Claude: one login per machine

(`AgentManager.Core/Accounts/ClaudeAccounts.cs`, `ClaudeAccountsTests.cs`.)

- **A switch moves every Claude.** The login is `claudeAiOauth` in `~/.claude/.credentials.json` plus `oauthAccount` in `~/.claude.json`. A running Claude compares the credentials file's time and reloads when it changes (read in the CLI's own code, its `lastCredentialsMtimeMs` check), so no restart is needed. Codex has its own login.
- **Replace those two keys and nothing else.** `mcpOAuth` in the same file holds the MCP servers' logins, and `.claude.json` holds everything else Claude remembers. An unreadable file refuses the switch, because writing a default over it would wipe that.
- **Save the account being left, from the live file, at the moment of the switch.** Refresh tokens rotate, so the live copy is the only good one, and an older saved copy may no longer work.
- **Hold Claude's refresh lock for the switch** (the folder `.oauth_refresh.lock` in the config folder). A refresh in flight would otherwise write the old account's tokens over the new ones. Taken by renaming a folder into place, since creating a folder that already exists succeeds. It counts as abandoned after the same age the CLI uses.

Per-agent accounts would need a separate `CLAUDE_CONFIG_DIR` per window, with the shared folders linked in. Not built.

## Claude: Add account

- **It signs in under its own `CLAUDE_CONFIG_DIR`** (`accounts/login-*`), so nothing changes until the user switches. The manager saves the result and deletes the plain-text folder; a folder Claude still holds is retried, and reported once.
- **It runs the interactive `claude`, never `claude auth login`.** The CLI's `auth login` reads stdin with readline and no output, on a console left in `ENABLE_WINDOW_INPUT | ENABLE_VIRTUAL_TERMINAL_INPUT` (no echo, no line input, read with a process on the same console): a paste shows nothing, there is no prompt after the first, and any line without `code#state` prints "Invalid code", a bare Enter included. So a user cannot tell a paste that arrived from one that did not. A long paste is not the problem: under `cmd /c` on a pseudo console 20,000 characters arrive as one line and `code#state` passes at any length tried. The interactive sign-in has the same `#` rule, with bracketed paste, the text visible and a retry. A fresh config folder goes straight there: theme (Enter), login method (Enter), then the prompt, which is why the toast says press Enter twice.
- **The URL printed in the window is the manual one** (`redirect_uri` on `platform.claude.com`, ends on a page with a code). Only the URL the CLI hands the browser itself (`rundll32 url,OpenURL`, or `BROWSER`) returns to `http://localhost:<port>/callback`, on a listener bound to `127.0.0.1`, and finishes with no paste. Anyone who opens the printed link, in another browser or profile to reach the other account, gets the paste route.
- **A finished sign-in's Claude is ended, not left running**: a Claude left in that folder would one day refresh, which rotates the token and kills the copy just saved. `Launcher.EndWhatScriptRuns` finds the `cmd.exe` by the script's path on its command line and ends only that shell's children (`ProcessTable.Children`: a process started before the shell is an earlier holder of its pid's child, since Windows reuses a dead parent's number, and is never ended); the window is never addressed, because one terminal process hosts every agent's window (a close by process can lose the user's draft). The script's `& exit /b 0` then closes its window.
- **A script outlives its folder by one pass** (`DeleteFinishedScripts`): cmd rereads the batch file when what it ran ends, and with the file gone it prints "The batch file cannot be found", exit code 1, and Windows Terminal keeps the window open.

## Claude: testing a sign-in without one

`BROWSER` in the environment replaces `rundll32` (a `.cmd` that records its argument works), so nothing opens. Under a pseudo console, with `STARTF_USESTDHANDLES` and null handles or a child takes the parent's redirected stdio, the sign-in can be driven to the prompt; a fake code is refused by the real server, which proves it passed the prompt. `CLAUDE_CODE_CUSTOM_OAUTH_URL` takes only an allowlist, so a whole sign-in cannot be faked.

## OpenAI: the login

(`AgentManager.Core/Accounts/CodexAccounts.cs`, `CodexAccountsTests.cs`; the second group in the same menu.)

- **The login is the whole of `auth.json` in `CODEX_HOME`** (`auth_mode`, `OPENAI_API_KEY`, `tokens`, `last_refresh`; the default `cli_auth_credentials_store` is `file`). A saved login is that file's exact bytes, so an unknown key travels with its account, and a switch replaces that one file and nothing else.
- **Hold Codex's `auth.lock`** for a switch, the same call Codex makes (`LockFileEx` over the whole file; `FileStream.Lock(0, long.MaxValue)` overlaps it). Measured: with it held, `codex login` waits.
- **Save the account being left, from the live file, at the moment of the switch**, as for Claude. A live file the manager cannot name (bad JSON, a login form it does not know) refuses the switch, because it could not be saved to come back to.
- **Who it is comes from the token claims**: `email` and `https://api.openai.com/auth` (`chatgpt_user_id`, `chatgpt_plan_type`) in `id_token`, read and never verified. The file name is a hash of user and workspace, because the name is the one thing not protected; two users in one workspace are two accounts. An API-key login is kept under a hash of the key and shows as "API key".

## OpenAI: what a switch moves

- **A process keeps the login it loaded, so every Codex switch restarts the daemon.** Measured with fake tokens on a scratch daemon: whatever `auth.json` then says, a running process gets no notification and never rereads it, and a window that connects to a running daemon after the switch gets the daemon's old login too; only `codex app-server daemon restart` moves it. So the menu's pick goes through `AccountGuard.SwitchCodexByHand`, the same move as a switch on a limit (login, then the restart, then the Astras it may cost are looked after; [usage.md](usage.md)): replacing only the file would leave every new Astra on the old account. A restart aborts a running turn, which starts again by itself. `DaemonStillOn` names who the daemon holds, by the daemon's start time recorded at the switch (`stale-daemon.txt`: a start time and a hash), and a restart or a switch back clears it; it is left set only when the restart fails.
- **A process left behind cannot overwrite the new login**, by the binary's own messages ("Skipping auth reload due to account id mismatch", "Skipping token refresh because auth changed after guarded reload"), and its token then fails with "you have since logged out or signed in to another account". Read in the binary, not run: the fake backend never reached that path.

## OpenAI: Add account and sign-in results

- **Add account runs `codex login` under its own `CODEX_HOME`** (`accounts/codex/login-*`). The browser returns to `127.0.0.1:1455`, so nothing is pasted, and the process exits by itself. `auth.openai.com` takes the browser's session and the URL has no `prompt` to force a choice, so the wrong account means logging out on that page first. The daemon does not hold 1455, and with the port taken `codex login` moves to another and still opens the browser, so **holding the port is not a way to test this without a browser** (it opens one on the user's desktop); `codex login --device-auth` opens none and prints a code.
- **Every sign-in ends in a toast and a log line** (`TakeFinishedLogins` returns `SignInResult`; `NotifySignIn` in `Main.razor` shows it for `LONG_TOAST_MS`, long because the user is in a browser when it ends). `Added`; `AlreadySaved`, a login under an id already in the store, which otherwise looks exactly like a new one; `Unreadable`; `WindowClosed`, read from the script's shell having gone (`Launcher.IsScriptRunning`) after a grace for the shell to start. A folder is deleted when its sign-in ends, so what is left in `accounts/` is a window still open. Two accounts can only share an id if they are the same user in the same workspace.
- **A sign-in that seems lost: look before calling it broken.** A Codex sign-in shows in the log as a `codex processes:` window for as long as it runs, and `accounts/codex/*.account` holds the result.

## OpenAI: testing

`CODEX_REFRESH_TOKEN_URL_OVERRIDE` and `chatgpt_base_url` in the scratch `config.toml` point the tokens and backend at a local server; without them a fake token gets a real 401 and is dropped at once. `getAuthStatus` with `includeToken` reads what a process holds with no network; `account/read` needs workspace discovery. A daemon's scratch `CODEX_HOME` must be short (its socket path has a limit of about 108 characters) and outside `%TEMP%`, and `app-server daemon start` also leaves a `pid-update-loop` process that `daemon stop` does not end: stop it by pid after checking its path is the scratch one. `app-server proxy` takes WebSocket frames, not JSON lines.

## Google (Neon): not built

A Neon's login is not switched. What the agy 1.5.29 binary shows (its strings): it keeps its Google OAuth token in Windows Credential Manager as generic credentials (go-keyring and `wincred`), with a file fallback; `agy login` (`--no-browser`, `--status`: exit 0 signed in, 1 not) and `agy logout` exist. A switcher in the Claude and OpenAI shape would save and move those credentials, which the rule against testing with a copy of a real login forbids, and no scratch copy exists while the login lives in the keyring. So it waits on: where agy reads a file-based token from (a folder a scratch run can point at), what the credential's target name and shape are, and whether a running window keeps the old login after a switch; then the user's yes on moving keyring credentials.
