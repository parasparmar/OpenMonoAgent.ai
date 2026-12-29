# OpenMono in Visual Studio: stage 1 design

**Status:** the shared-panel approach is recommended and not yet approved by Paras.
**Overview for all four stages:** https://claude.ai/artifact/URNcNd9eqE9XJek3z22LHQ

## Intent

Ten people in one office use full Visual Studio, and VS Code must be supported later. A developer should be able to finish a real fix with OpenMono without leaving Visual Studio.

## Goals

- A dockable OpenMono panel in Visual Studio 2022 (17.14) and Visual Studio 2026 (18.x), x64.
- Opening the panel starts OpenMono for the open solution.
- Chat with live replies, approval prompts, Plan and Build modes, stop, past sessions and model choice.
- The selected code can be attached to a question.
- Each change can be compared side by side. The newest change can be undone without losing later hand edits.
- Edits keep a file's encoding and line endings.
- All screens live in one web panel that a VS Code extension can reuse unchanged.

## Not in this stage

- Building, testing or reading errors through Visual Studio (stage 2).
- The VS Code extension (stage 3), and the office filter and rollout (stage 4).
- Git push from inside the agent, host mode, image attachments and trusting project settings. The panel states when one of these is needed.

## Must never happen

- The agent's access token reaches the web panel, a log or a command line.
- Undo overwrites work the developer did after the agent's change without asking.
- The panel claims to hide `#region proprietary` code. The office server filter does that, and it is separate work.

## Approaches

1. **Shared web panel in a thin editor host (recommended).** One set of screens. Each editor supplies only file, window and Docker access.
2. **A native Visual Studio panel, with the original extension for VS Code.** Less to build for VS Code, but two different experiences and no control over one of them.
3. **Visual Studio's Copilot chat.** Ruled out because requests would bypass the office filter.

## How it works

```
panel (TypeScript, in WebView2)
  │  JSON messages: request / reply / event
editor host (C#, in Visual Studio)
  ├─ adds the token, calls the agent on 127.0.0.1, streams replies back
  ├─ starts and stops the agent's Docker container
  └─ saves files, reads the selection, opens files and comparisons
OpenMono agent (existing /api/v1 HTTP API, in Docker)
```

- **The panel owns behaviour.** It decides which API calls to make and how to show the results.
- **The host owns access.** It allows only the API routes the panel needs. The panel never sees the token or the port.
- **The agent works on the workspace folder,** mounted at `/workspace`. That folder is the Git root containing the solution, or the solution's folder when there is no Git root. A drive root or the user's profile folder is refused.
- **One container per workspace.** A second Visual Studio window on the same workspace attaches to it. Only the window that started it stops it.
- **Before each message, open unsaved files in the workspace are saved,** because the agent reads from disk.
- **"Allow for this session" covers every later use of that tool,** because the agent stores the permission by tool name. The button names the tool so this is clear.
- **Undo is newest-first,** because the agent only undoes the latest applied change.

## Agent change needed first

`FileEdit` and `FileWrite` read files as UTF-8 and write them back as UTF-8 without a byte-order mark. This causes three problems for Windows projects. A quick test on the current code confirmed the first and third; the second comes from reading the code:

- Non-ASCII characters in Windows-1252 files are replaced and lost.
- Byte-order marks are removed.
- A multi-line edit fails on files with Windows line endings, because `FileRead` shows lines without them and `FileEdit` then searches for `\n`.

This is fixed before the extension is used on real code.

## Left to the builder

Visual details within Visual Studio's theme colours, internal class layout and wording not fixed in the plan.
