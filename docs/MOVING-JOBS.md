# Moving a job to a server

`/send` moves a half-finished job from your computer to a server you control. The project
folder and the conversation are copied over SSH, and the work carries on there with your
computer off. The copy on your computer is not changed.

```
/send asha@office-server     first time
/send                        afterwards: same server again
```

Then, from any computer:

```
ssh -t asha@office-server openmono jobs              list your jobs
ssh -t asha@office-server openmono jobs open <id>    open one (Ctrl+B, then D leaves it running)
```

If the current turn is still running, press Ctrl+C first; `/send` runs between turns.

## What happens on the server

The job continues straight away and **pauses whenever it needs your approval**, exactly as it
would on your computer. It waits until you open it and answer. A plan that was waiting for
your decision keeps waiting. After a server restart jobs are listed as `closed`; opening one
resumes the conversation where it stopped, without starting work by itself.

## What is copied

| Copied | Not copied |
|---|---|
| Uncommitted changes and new files | Files ignored by git: `.env`, `node_modules`, build output |
| The git history (`.git`) | Settings, API keys, backends, git profiles |
| The conversation, checkpoints, archive and saved tool outputs | Running programs, the pairing with the host daemon |

A folder that is not the root of a git repository is copied whole. A git worktree is refused,
because its history is stored in another folder.

The job uses the **server's** default model, not the one it used on your computer. If the
server sends requests through a filter, moved jobs go through it too. The conversation can
contain confidential code, so only send to a server you trust with it.

A job can be sent once. Sending it again is refused, so newer work on the server is never
overwritten. There is no command to bring a job back; use git for that.

## Setting up the server

The server must run Linux (or WSL 2 with an SSH server) and have `tmux`, `jq`, `git` and Docker.

1. Create one account per person: `sudo adduser asha`. Jobs live in that account's
   `~/openmono-jobs`, which other accounts cannot read.
2. As that person, install OpenMono (`openmono setup --agent`) and set the model:
   `openmono config set llm.endpoint <url>`.
3. Let them sign in without a password, which `/send` needs. On their computer:
   `ssh-keygen -t ed25519`, then add the contents of `~/.ssh/id_ed25519.pub` to
   `~/.ssh/authorized_keys` on the server.
4. Run `ssh asha@office-server` once from their computer to accept the server's key.

**Docker and privacy between accounts.** Anyone in the `docker` group can read every file on
the server, including other people's jobs. If that matters, give each account
[rootless Docker](https://docs.docker.com/engine/security/rootless/) instead of adding it to
that group.

## Limits

- `/send` is a terminal command; the VS Code extension does not offer it.
- Text files checked out on Windows keep their Windows line endings. Shell scripts need
  `*.sh text eol=lf` in `.gitattributes` to run on Linux.
