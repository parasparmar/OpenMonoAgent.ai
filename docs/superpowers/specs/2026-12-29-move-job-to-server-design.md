# Move a half-finished job to a server: design

**Status:** draft for Paras's review. The approach was chosen by Claude, not yet by Paras.

## Intent

Someone in a 10-person office starts a job on their own (probably Windows) PC and wants to
hand it to an office server on demand, so it carries on with the PC off.

## Behaviour

- In the terminal, `/send user@server` moves the current job. Later, `/send` alone reuses the server.
- The project folder (uncommitted work and git history included) and the conversation are copied. The PC's copy is untouched.
- The job continues at once on the server and pauses whenever it needs approval.
- `openmono jobs` on the server lists jobs; `openmono jobs open <id>` opens one.
- Files ignored by git, settings and keys are never copied. The job uses the server's own model, so any filter there applies.
- A failed or interrupted move leaves nothing on the server. A job already there is never overwritten.
- Each person has their own account on the server; their jobs are private to it.

## Not included

Bringing a job back, a VS Code button, a server that runs Windows without WSL, and installing the server.

## Approaches

| Approach | Trade-off |
|---|---|
| **Direct copy over SSH (recommended)** | One step, nothing extra to run, stays in the office. Each person needs a passwordless SSH login. |
| Through a shared git repository | Familiar, but unfinished work must be committed, and the conversation would sit in the repository. |
| A job service with a web page | Nicest to use, but a new always-on service to build and secure. |

## Constraints

- The server runs Linux or WSL 2, with `tmux`, `jq`, `git` and Docker.
- Members of the server's `docker` group can read every account's files; rootless Docker per account avoids that.

## Open

- The server's operating system and memory are unknown.
- Pausing for approvals was the coordinator's pick on Paras's behalf. Alternatives: wait for a login, or never ask.
