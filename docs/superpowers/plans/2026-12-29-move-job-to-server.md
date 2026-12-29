# Move a Job to a Server Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** One command moves a half-finished OpenMono job from a PC to an office server, where it carries on and pauses for approvals.

**Architecture:** `/send` packs the session and project into a tar stream and pipes it over `ssh` to `openmono receive`, which unpacks it into a private folder and starts the agent in a detached tmux session. The agent opens the session with `--resume <id> --moved-from <dir>`.

**Tech Stack:** C# / .NET 10 (`System.Formats.Tar`), bash, OpenSSH, tmux, jq, xUnit.

**Spec:** `docs/superpowers/specs/2026-12-29-move-job-to-server-design.md`

**State on 2026-12-29:** a first version of Tasks 1 to 5 was written on branch `claude/project-thread-9ry616` before this plan. Ticked steps are done. It was tried between two Linux accounts over real SSH, with a stand-in for Docker and for the AI model: the files and conversation arrived, the work carried on, and it stopped at a permission prompt. The full suite has 7 failures, the same 7 as without the change. It has not run on Windows, with the real Docker agent, or with a real model.

## Global Constraints

- Settings, keys, backends and git-ignored files are never packed.
- The sender's folder is never changed.
- Nothing is kept on the server unless the whole package arrived.
- No new package dependencies.
- Run `dotnet` from outside the repository if the installed SDK is older than `global.json` asks for.

## Review Focus

1. Ctrl+C during the copy: the session stays usable and the server keeps nothing. (Task 2)
2. A file that cannot be read: the move stops and names the file. (Task 1)
3. A file that grows while it is copied, such as a log: the package stays valid. (Task 1)
4. A turn stopped halfway through a tool call, then sent: the server's first request is valid. (Task 4)
5. Windows: `/send` works from PowerShell, and git on the server shows only the real changes. (Task 6)

---

### Task 1: Pack a job

**Files:** `src/OpenMono.Cli/Session/JobPackage.cs`, `src/OpenMono.Tests/Session/JobPackageTests.cs`

**Interfaces:**
- Produces: `JobPackage.CollectAsync(string root, CancellationToken) -> Task<FileSet>`
- Produces: `JobPackage.WriteAsync(Stream, SessionState, AppConfig, string root, FileSet, CancellationToken) -> Task<Summary>`
- Produces: tar entries `files/`, `sessions/`, `artifacts/`, then `manifest.json` last, with keys `version` (1), `session_id`, `project`, `source_dir`, `autocrlf`

- [x] **Step 1:** Tests for uncommitted, new, ignored and deleted files, git history, non-git folders, worktrees, and machine-specific fields being cleared
- [x] **Step 2:** Implementation; tests pass
- [ ] **Step 3:** Add `Write_NamesTheFileItCannotRead`: a listed file that no longer exists throws `IOException` whose message contains `gone.txt`
- [ ] **Step 4:** Add `Write_StaysValid_WhenAFileGrowsDuringTheCopy`: append to `log.txt` from the output stream's `WriteAsync`; `TarReader` must still reach `manifest.json`
- [ ] **Step 5:** Run both, and fix `WriteFileAsync` if either fails, by copying only the length measured at open
  Run: `dotnet test src/OpenMono.Tests --filter FullyQualifiedName~JobPackage`. Expected: 11 passed
- [ ] **Step 6:** Commit: `feat: pack a session and its project for another machine`

### Task 2: The `/send` command

**Files:** `src/OpenMono.Cli/Commands/SendCommand.cs`, registration in `src/OpenMono.Cli/Program.cs`; create `src/OpenMono.Tests/Commands/SendCommandTests.cs`

**Interfaces:**
- Consumes: Task 1
- Produces: `SendCommand(string sshProgram = "ssh")`; runs `ssh -T -o BatchMode=yes -o ConnectTimeout=15 <target> "bash -lc 'openmono receive'"`

- [x] **Step 1:** Implementation, tried by hand for success, failed sign-in and a job already on the server
- [ ] **Step 2:** Tests using a small script as `sshProgram` (skipped on Windows):
  - `Send_RejectsATargetThatSshWouldReadAsAnOption`: `-oProxyCommand=x` never starts ssh
  - `Send_WithoutMessages_SendsNothing`
  - `Send_RemembersTheServer_OnlyAfterSuccess`: exit 0 writes `send-target`; exit 1 does not
  - `Send_ShowsTheServersReason_WhenItRefuses`: stderr `already on the server` reaches `WriteError`
  - `Send_Cancelled_EndsSsh_WithoutAManifest`: cancel during the copy; the bytes received contain no `manifest.json` entry and the ssh process has exited
- [ ] **Step 3:** Run: `dotnet test src/OpenMono.Tests --filter FullyQualifiedName~SendCommand`. Expected: 5 passed
- [ ] **Step 4:** Commit: `feat: /send moves a job to a server over SSH`

### Task 3: Receive and open jobs on the server

**Files:** `scripts/lib/jobs.sh`, `openmono`, `tests/scripts/test-jobs-receive.sh`, `src/OpenMono.Tests/Scripts/JobsReceiveScriptTests.cs`

**Interfaces:**
- Consumes: the tar layout from Task 1
- Produces: `openmono receive`, `openmono jobs [list | open <id>]`; folders `~/openmono-jobs/<project>-<id>`

- [x] **Step 1:** Script tests for refusal, privacy, quoting, cut-off packages and duplicates
- [x] **Step 2:** Implementation; `bash tests/scripts/test-jobs-receive.sh` prints `pass=16 fail=0`
- [ ] **Step 3:** Commit: `feat: receive moved jobs and run them in tmux`

### Task 4: Carry the work on

**Files:** `src/OpenMono.Cli/Session/MovedJob.cs`, `src/OpenMono.Cli/Program.cs`, `src/OpenMono.Tests/Session/JobPackageTests.cs`

**Interfaces:**
- Produces: options `--resume <id>` and `--moved-from <dir>`; `MovedJob.Continuation(SessionState, string sourceDir, string workingDirectory) -> string?`

- [x] **Step 1:** Test that a pending plan is never answered for the user
- [x] **Step 2:** Implementation; seen working in the two-account trial
- [ ] **Step 3:** Add `PackedSession_StoppedDuringAToolCall_ResumesValid`: a session ending in an unanswered tool call is packed, loaded and passed to `SessionReattach.Apply`; every tool call then has a tool result
- [ ] **Step 4:** Run the `JobPackage` filter. Expected: 12 passed
- [ ] **Step 5:** Commit: `feat: carry a moved session on at start`

### Task 5: Guide

**Files:** `docs/MOVING-JOBS.md`, `CHANGELOG.md`, `docs/SETUP.md`

- [x] **Step 1:** Draft the guide and changelog entry
- [ ] **Step 2:** Add a `/send` row under `/resume [id]` in the `docs/SETUP.md` command table, linking to the guide
- [ ] **Step 3:** Commit: `docs: moving a job to a server`

### Task 6: Prove it on the real machines

**Needs from Paras:** the server's operating system and memory, and permission to install on it.

- [ ] **Step 1:** Run the full suite. Expected: only the 7 known failures. Open the pull request
- [ ] **Step 2:** On the server, set up one test account as `docs/MOVING-JOBS.md` describes
- [ ] **Step 3:** From a Windows PC, `/send` a small test project with one changed file. Expected: `git status` on the server lists only that file
- [ ] **Step 4:** Turn the PC off, wait, then open the job. Expected: it moved on, or is waiting at a permission prompt
- [ ] **Step 5:** From a second account, try to read the first account's job folder. Expected: permission denied
- [ ] **Step 6:** Correct the guide wherever the real setup differed
