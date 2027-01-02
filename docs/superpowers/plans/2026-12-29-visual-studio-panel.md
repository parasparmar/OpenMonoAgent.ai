# OpenMono Panel for Visual Studio Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A Visual Studio extension in which a developer can chat with OpenMono, approve its actions, compare and undo its changes, and finish a real fix.

**Architecture:** A TypeScript panel holds all screens and behaviour and runs in WebView2. A thin C# host gives it an allowlisted path to the agent's existing `/api/v1` API, starts the agent in Docker, and performs editor actions. Host logic that does not need Visual Studio lives in a separate library that is tested on Linux.

**Tech Stack:** TypeScript, Preact, Vite, Vitest, Playwright; C# (.NET 10 agent, netstandard2.0 host library, net472 extension), VSSDK, WebView2, Newtonsoft.Json; GitHub Actions on Windows.

**Spec:** `docs/superpowers/specs/2026-12-29-visual-studio-panel-design.md`

**Scope:** Stage 1 of 4. Stages 2 to 4 each get their own plan.

## Global Constraints

- Visual Studio 2022 17.14 and Visual Studio 2026 18.x, x64 only: `InstallationTarget Version="[17.14,19.0)"`.
- Every agent call goes to `http://127.0.0.1:<port>`. Every POST sends `Content-Type: application/json`.
- The token never enters the panel, a log line, an exception message or a command line.
- Model, tool and file text is untrusted. It reaches the page as text, or as Markdown cleaned by DOMPurify.
- The panel imports nothing editor-specific. Only `HostBridge` touches `window.chrome.webview`.
- New code lives under `editors/`. It must not change how `OpenMono.sln` builds.
- Paths shown to people are relative to the workspace. Copy uses "OpenMono", never "ACP".
- Pin exact package versions and commit lockfiles.
- Licence: AGPL-3.0, as in the repository.

## Review Focus

1. **A file hand-edited after the agent changed it, then Undo.** The panel warns and changes nothing until confirmed (Task 6).
2. **An old Windows-1252 or CRLF file.** An edit keeps every untouched byte (Task 1).
3. **Docker Desktop missing or stopped, or the agent image not installed.** The panel says which one and what to do, with a Retry button (Tasks 5 and 8).
4. **The agent stops in the middle of a reply.** The partial reply stays, the panel says the connection was lost, and it accepts input again after a restart (Tasks 4 and 5).
5. **A reply or file name containing HTML or a script.** It is shown as text and nothing runs (Task 5).

## File Structure

```
.gitattributes                              keep shell scripts LF on Windows checkouts
src/OpenMono.Core/Utils/TextFile.cs         read and write text without losing encoding
editors/Directory.Build.props               stops the root net10 settings applying here
editors/panel/                              shared web panel
  src/bridge.ts                             messages between panel and host
  src/agentApi.ts                           typed calls to the agent
  src/state.ts                              reducer: agent events to screen state
  src/controller.ts                         user actions to API and editor calls
  src/markdown.ts                           safe Markdown
  src/ui/*.tsx                              screens
  dev/host.ts, dev/modelServer.ts           test host and scripted model
  e2e/panel.spec.ts                         browser tests against a real agent
editors/host/OpenMono.EditorHost/           C# host library, no Visual Studio types
editors/host/OpenMono.EditorHost.Tests/     net10.0 tests
editors/visual-studio/OpenMono.VisualStudio/  the extension
editors/visual-studio/Install-OpenMonoAgent.ps1
.github/workflows/visual-studio.yml
```

## The Host Contract

Tasks 3 to 9 all use this contract. Panel to host: `{id: number, method, params}`. Host to panel: `{id, ok: true, result}`, `{id, ok: false, error: {code, message}}`, or an event `{event, data}`.

| Method | Params | Result |
| --- | --- | --- |
| `host.ready` | none | `{editor: "visual-studio" \| "vscode" \| "dev", version: string}`, then the current `agent.state` and `editor.theme` events |
| `agent.start` | none | `null`; progress arrives as `agent.state` |
| `api.request` | `{method, path, body?}` | `{status: number, body: unknown}` |
| `api.stream` | `{path, body, streamId: string}` | `{status, body?}` once the stream closes |
| `editor.prepareTurn` | none | `Selection \| null`, after saving open files |
| `editor.openFile` | `{path, line?}` | `null` |
| `editor.compare` | `{path, before, after}` | `null` |
| `editor.fileMatches` | `{path, expected: string \| null}` | `{matches: boolean}`; `null` means "the file should not exist" |
| `editor.openLink` | `{url}` | `null`; `http` and `https` only |

| Event | Data |
| --- | --- |
| `agent.state` | `{state: "noWorkspace" \| "starting" \| "ready" \| "failed", reason?: FailReason, detail?: string, workspaceId?: string}` |
| `api.sse` | `{streamId, name, data}` |
| `editor.selection` | `{path, startLine, endLine} \| null` |
| `editor.theme` | `{kind: "light" \| "dark" \| "highContrast", vars: Record<string, string>}` |

`FailReason` is `"dockerMissing" | "dockerStopped" | "imageMissing" | "settingsMissing" | "unsafeWorkspace" | "startTimeout" | "exited"`.
`Selection` is `{path, startLine, endLine, text, language}`. Every `path` sent to the host may be a container path (`/workspace/...`) or workspace-relative; every path the host sends is workspace-relative with `/`.

Allowed agent routes, all others refused with code `route_not_allowed`:

- `GET` `/api/v1/discovery`, `/api/v1/sessions`, `/api/v1/sessions/{id}`, `/api/v1/sessions/{id}/messages`, `/api/v1/sessions/{id}/diffs`, `/api/v1/sessions/{id}/diffs/{callId}`, `/api/v1/models?session={id}`
- `POST` `/api/v1/sessions`, `/api/v1/sessions/{id}/turn`, `/api/v1/sessions/{id}/diffs/undo`, `/api/v1/sessions/{id}/backend`

---

### Task 1: Agent edits keep encoding and line endings

**Files:**
- Create: `src/OpenMono.Core/Utils/TextFile.cs`
- Modify: `src/OpenMono.Cli/Tools/FileEditTool.cs:73-116`, `src/OpenMono.Cli/Tools/FileWriteTool.cs:46-55`, `src/OpenMono.Cli/Tools/ApplyPatchTool.cs`, `src/OpenMono.Core/Session/SessionDiffStager.cs:131,153`
- Test: `src/OpenMono.Tests/Utils/TextFileTests.cs`, `src/OpenMono.Tests/Tools/FileEditToolTests.cs`, `FileWriteToolTests.cs`, `ApplyPatchToolTests.cs`, `src/OpenMono.Tests/Session/SessionDiffStagerEncodingTests.cs`

**Interfaces:**
- Produces: `static class TextFile` in `OpenMono.Utils`:
  - `record TextFormat(Encoding Encoding, bool HasBom, string NewLine)`
  - `(string Text, TextFormat Format) Read(string path)`
  - `void Write(string path, string text, TextFormat format)`
  - `void WriteLike(string path, string text)`: uses the existing file's format; UTF-8 without a BOM when there is no file
  - `string ToNewLine(string text, string newLine)`

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void Windows1252_RoundTripsEveryByte()
{
    var bytes = Enumerable.Range(1, 255).Select(i => (byte)i).ToArray();
    File.WriteAllBytes(_path, bytes);
    var (text, format) = TextFile.Read(_path);
    TextFile.Write(_path, text, format);
    File.ReadAllBytes(_path).Should().Equal(bytes);
}

[Fact] public void Utf8Bom_IsKept()
{
    File.WriteAllBytes(_path, [0xEF, 0xBB, 0xBF, (byte)'a']);
    TextFile.WriteLike(_path, "b");
    File.ReadAllBytes(_path).Should().Equal(0xEF, 0xBB, 0xBF, (byte)'b');
}

[Fact] public void Write_RefusesCharactersTheFileCannotHold()
{
    File.WriteAllBytes(_path, [0x63, 0x61, 0x66, 0xE9]); // "café" in Windows-1252
    var act = () => TextFile.WriteLike(_path, "₹100");
    act.Should().Throw<EncoderFallbackException>();
    File.ReadAllBytes(_path).Should().Equal(0x63, 0x61, 0x66, 0xE9);
}
```

In `FileEditToolTests`:

```csharp
[Fact] public async Task MultiLineEdit_OnCrlfFile_KeepsCrlf()
// file "a\r\nb\r\nc\r\n", old_string "a\nb", new_string "a\nx" => bytes of "a\r\nx\r\nc\r\n"
[Fact] public async Task Edit_OnWindows1252File_KeepsOtherBytes()
// file bytes: "// caf\xE9\r\nint a = 1;\r\n", edit "a = 1" -> "a = 2" => only that digit changes
[Fact] public async Task Edit_WithUnsupportedCharacter_ReturnsErrorAndLeavesFile()
// result.IsError is true, result text contains "encoding", file bytes unchanged
```

Add `FileWriteTool` overwrite, `ApplyPatchTool`, `Undo()` and `Redo()` tests. Each starts from the same Windows-1252 CRLF file and asserts that the encoding and CRLF endings survive. The `ApplyPatchTool` test also asserts that the recorded `After` text equals `TextFile.Read(path).Text`.

- [ ] **Step 2: Run them and see them fail**

Run: `dotnet test src/OpenMono.Tests --filter "FullyQualifiedName~TextFile|FullyQualifiedName~FileEdit|FullyQualifiedName~FileWrite|FullyQualifiedName~ApplyPatch|FullyQualifiedName~SessionDiffStagerEncoding"`
Expected: build error for `TextFile`; after adding empty members, assertion failures.

- [ ] **Step 3: Implement `TextFile`**

Detection order: UTF-8, UTF-16 LE and UTF-16 BE byte-order marks; strict UTF-8 (`throwOnInvalidBytes: true`); otherwise Windows-1252 from `CodePagesEncodingProvider`, with exception fallback on encode. `NewLine` is `"\r\n"` when more than half the line breaks are CRLF, else `"\n"`. `Write` encodes to bytes first, then writes, so a failed encode leaves the file alone.

- [ ] **Step 4: Use it in the tools and undo**

`FileEditTool` converts `old_string` and `new_string` with `ToNewLine` before matching. If that finds nothing, it tries the original strings, so files with mixed endings still work. `ApplyPatchTool` records the exact text before and after in the diff history; today it records lines joined with `\n`, which would make every undo look like a hand edit. An `EncoderFallbackException` becomes `ToolResult.Error("The new text has characters this file's encoding (<name>) cannot hold. Nothing was written.")`.

- [ ] **Step 5: Run the filter from Step 2, then the full suite once**

Expected: the filtered tests pass. The full suite shows no failures beyond those present on `main`; record the `main` failures before Step 1.

- [ ] **Step 6: Commit:** `fix: keep file encoding and line endings when the agent edits`

---

### Task 2: An empty extension that builds and loads

This comes early because a Visual Studio extension cannot be built on Linux, so it is the least proven part.

**Files:**
- Create: `editors/Directory.Build.props`, `editors/visual-studio/OpenMono.VisualStudio/{OpenMono.VisualStudio.csproj,source.extension.vsixmanifest,OpenMonoPackage.cs,OpenMonoPackage.vsct,ChatToolWindow.cs}`, `.github/workflows/visual-studio.yml`

**Interfaces:**
- Produces: `OpenMonoPackage : AsyncPackage`, `ChatToolWindow : ToolWindowPane`, menu command **View > OpenMono**, workflow artifact `OpenMono.VisualStudio.vsix`.

- [ ] **Step 1: Create the project**

SDK-style, `net472`, `UseWPF`, `Microsoft.VisualStudio.SDK` 17.14.40265 with `ExcludeAssets="runtime"`, `Microsoft.VSSDK.BuildTools` 18.5.38461, and the properties `VSSDKBuildToolsAutoSetup`, `GeneratePkgDefFile` and `VsixDeployOnDebug`. These follow [Microsoft's SDK-style post](https://devblogs.microsoft.com/visualstudio/sdk-style-support-for-extension-projects/). The window shows the text "OpenMono". `editors/Directory.Build.props` sets only `Nullable`, `LangVersion` 14 and `TreatWarningsAsErrors`.

- [ ] **Step 2: Add the workflow**

It runs on pull requests that touch `editors/**` and on manual start. Job `extension` on a Windows runner with the Visual Studio extension workload runs `msbuild editors/visual-studio/OpenMono.VisualStudio -restore -p:Configuration=Release` and uploads the VSIX. Permissions: `contents: read`.

- [ ] **Step 3: Check the build**

Expected: the job is green and the artifact contains a `.vsix`. GitHub turns Actions off on new forks, so Paras may need to enable them in the repository's Actions tab first.

- [ ] **Step 4: Check that it loads**

On an office PC, install the VSIX in Visual Studio 2022 17.14 and in 2026, whichever are present. Expected: **View > OpenMono** opens a dockable window. If one version is not available, record it as untested.

- [ ] **Step 5: Commit:** `feat: add empty Visual Studio extension and build`

**Stop point:** if Step 3 or 4 cannot be made to work, stop and report before starting Task 3.

---

### Task 3: Panel bridge and agent calls

**Files:**
- Create: `editors/panel/{package.json,tsconfig.json,vite.config.ts,index.html}`, `src/bridge.ts`, `src/agentApi.ts`
- Test: `editors/panel/src/bridge.test.ts`, `agentApi.test.ts`

**Interfaces:**
- Produces:

```ts
interface Transport { post(msg: unknown): void; onMessage(cb: (msg: unknown) => void): void }
class HostBridge {
  constructor(transport: Transport)
  call<M extends Method>(method: M, params: Params[M]): Promise<Result[M]>   // rejects with HostError {code, message}
  on<E extends HostEvent>(event: E, cb: (data: EventData[E]) => void): () => void
}
type TurnBody =
  | { message: string }
  | { permission: { id: string; decision: "allow" | "deny"; scope: "once" | "session" } }
  | { playbookPermission: { id: string; decision: "allow" | "deny" } }
  | { toggle_mode: { id: string; decision: "approve" | "deny" } }
  | { user_input: { id: string; value: string } }
  | { plan_decision: { id: string; decision: "auto" | "gated" | "keep" } }
class AgentApi {
  constructor(bridge: HostBridge)
  createSession(): Promise<{ session_id: string; model: string }>
  getSession(id: string): Promise<SessionInfo>
  listSessions(): Promise<SessionDigest[]>
  messages(id: string): Promise<HistoryMessage[]>
  diffs(id: string): Promise<DiffInfo[]>
  diff(id: string, callId: string): Promise<DiffContent>
  undo(id: string): Promise<{ ok: boolean; file_path: string }>
  models(id: string): Promise<ModelRow[]>
  setModel(id: string, backend: string, model: string | null): Promise<void>
  setMode(id: string, mode: "plan" | "build"): Promise<{ mode: "plan" | "build"; queued?: boolean }>
  abort(id: string): Promise<void>
  turn(id: string, body: TurnBody, onEvent: (name: string, data: any) => void): Promise<void>
}
```

Response field names match `src/OpenMono.Cli/Acp/AcpEndpoints.cs`. `setMode` and `abort` use `api.request` on the turn route; `turn` uses `api.stream`.

- [ ] **Step 1: Write the failing tests**

```ts
test("replies resolve the matching call even out of order")
test("a failed reply rejects with its code")
test("turn delivers only its own streamId events, in order")
test("status 409 rejects with code session_busy")
test("setModel rejects with code no_api_key when the 200 body has ok:false")
test("ids are URL-encoded in paths")   // diff("a/b", "c?d") => /api/v1/sessions/a%2Fb/diffs/c%3Fd
```

- [ ] **Step 2: Run `npm test` in `editors/panel`.** Expected: FAIL, modules not found.
- [ ] **Step 3: Implement both classes.**
- [ ] **Step 4: Run `npm test` and `npx tsc --noEmit`.** Expected: PASS, no type errors.
- [ ] **Step 5: Commit:** `feat(panel): add host bridge and agent client`

---

### Task 4: Screen state and actions

**Files:**
- Create: `editors/panel/src/state.ts`, `src/controller.ts`
- Test: `editors/panel/src/state.test.ts`, `controller.test.ts`

**Interfaces:**
- Consumes: `HostBridge`, `AgentApi`, `TurnBody` (Task 3).
- Produces:

```ts
type Item =
  | { kind: "user"; text: string }
  | { kind: "assistant"; text: string; thinking: string }
  | { kind: "tool"; id: string; name: string; summary: string; status: "running" | "ok" | "failed"; preview?: string }
  | { kind: "notice"; tone: "info" | "warning" | "error"; text: string }
type Pending =
  | { kind: "permission"; id: string; tool: string; summary: string; dangerous: boolean; elevated: boolean }
  | { kind: "playbook"; id: string; name: string; steps: string[] }
  | { kind: "toggleMode"; id: string; reason: string }
  | { kind: "question"; id: string; question: string }
  | { kind: "plan"; id: string; plan: string }
interface PanelState {
  agent: EventData["agent.state"]; sessionId: string | null; mode: "plan" | "build"; modeQueued: boolean
  model: string | null; turn: "idle" | "running" | "waiting"; items: Item[]; pending: Pending | null
  selection: EventData["editor.selection"]; diffs: DiffInfo[]; usage: { used: number; window: number } | null
}
function reduce(state: PanelState, action: Action): PanelState
class Controller {
  constructor(bridge: HostBridge, api: AgentApi, dispatch: (a: Action) => void, getState: () => PanelState)
  start(): Promise<void>
  send(text: string, attachSelection: boolean): Promise<void>
  reply(body: TurnBody): Promise<void>
  stop(): Promise<void>
  setMode(mode: "plan" | "build"): Promise<void>
  newSession(): Promise<void>
  openSession(id: string): Promise<void>
}
```

- [ ] **Step 1: Write the failing reducer tests**

```ts
test("text_delta joins one assistant item until a tool starts")
test("tool_end sets ok or failed on the matching id")
test("permission_request sets pending and turn becomes waiting")
test("a stream that closes without done while pending stays waiting")
test("a stream that closes without done and with nothing pending adds 'Connection to OpenMono was lost.' and becomes idle")
test("an error event adds an error notice and becomes idle")
test("mode_changed after done still updates the mode")
test("unknown events change nothing")
test("compaction, checkpoint and output_truncated each add one info notice")
```

- [ ] **Step 2: Write the failing controller tests** with a fake bridge

```ts
test("send calls editor.prepareTurn before the turn")
test("an attached selection is appended after the message")
// "Fix this\n\nSelected in src/A.cs, lines 3-5:\n```csharp\n<text>\n```"; the fence is longer than any run of backticks in the text
test("a second send while running is ignored")
test("a new session keeps the agent's default, Plan mode")
test("after each turn the diffs are refreshed")
test("openSession shows its messages and mode")
test("secret_request or an elevated permission is refused automatically with a notice")
// notice: "This step needs a password or host access, which the panel does not support yet."
// secret_request replies {secret: {id}}; an elevated permission replies deny
```

Add `{ secret: { id: string } }` to `TurnBody` for the last test.

- [ ] **Step 3: Run `npm test`.** Expected: FAIL.
- [ ] **Step 4: Implement `reduce` and `Controller`.** The last session id per workspace is kept in `localStorage` under `openmono.session.<workspaceId>`; if the agent returns 404 for it, start a new session.
- [ ] **Step 5: Run `npm test`.** Expected: PASS.
- [ ] **Step 6: Commit:** `feat(panel): add session state and actions`

---

### Task 5: Panel screens

**Files:**
- Create: `editors/panel/src/markdown.ts`, `src/main.tsx`, `src/theme.css`, `src/ui/{App,Transcript,PendingCard,Composer,Header,AgentStatus}.tsx`
- Test: `editors/panel/src/markdown.test.ts`, `src/ui/ui.test.tsx`

**Interfaces:**
- Consumes: `PanelState`, `Controller` (Task 4).
- Produces: `renderMarkdown(src: string): string`; `App({ state, controller })`; build output `editors/panel/dist/` with relative asset paths and no inline scripts.

- [ ] **Step 1: Write the failing tests**

```ts
test.each([
  "<img src=x onerror=alert(1)>", "<script>alert(1)</script>",
  "[x](javascript:alert(1))", "<svg onload=alert(1)>", "![x](https://evil.example/t.png)",
])("unsafe Markdown produces no live element: %s")   // no script, img, svg or on* attribute; no javascript: href
test("a tool summary containing <b> is shown as text")
test("links call editor.openLink and do not navigate")
test("the permission card offers 'Allow once', 'Allow Bash for this session' and 'Deny'")
test("a dangerous permission shows 'This command can change or delete data.'")
test("the plan card offers 'Approve and edit', 'Approve, ask before each edit' and 'Keep planning'")
test("Enter sends, Shift+Enter adds a line, and Escape does nothing")
test("Stop replaces Send while running")
test("each failed agent state shows its message and a Retry button")
test("focus moves to a new pending card and returns to the composer after a reply")
```

Exact messages for failed states:

| Reason | Text |
| --- | --- |
| `dockerMissing` | Docker Desktop is not installed on this PC. Install it, then retry. |
| `dockerStopped` | Docker Desktop is not running. Start it, then retry. |
| `imageMissing` | OpenMono is not installed on this PC. Run Install-OpenMonoAgent.ps1, then retry. |
| `settingsMissing` | OpenMono has no AI model set up. Run Install-OpenMonoAgent.ps1, then retry. |
| `unsafeWorkspace` | Open a solution inside its own project folder. OpenMono does not run on a whole drive or your user folder. |
| `startTimeout` | OpenMono did not start within 60 seconds. |
| `exited` | OpenMono stopped unexpectedly. |

- [ ] **Step 2: Run `npm test`.** Expected: FAIL.
- [ ] **Step 3: Implement.** `markdown-it` with `html: false`, then DOMPurify; images are removed so a reply cannot make a web request. CSP in `index.html`: `default-src 'none'; script-src 'self'; style-src 'self'; font-src 'self'; img-src 'self' data:`. Colours come only from the `editor.theme` variables, with fallbacks for the test host. The transcript is an `aria-live="polite"` region.
- [ ] **Step 4: Run `npm test` and `npm run build`.** Expected: PASS, and `dist/index.html` exists.
- [ ] **Step 5: Commit:** `feat(panel): add chat screens`

---

### Task 6: Changes, sessions and models

**Files:**
- Create: `editors/panel/src/ui/{Changes,SessionList,ModelPicker}.tsx`
- Modify: `editors/panel/src/controller.ts`
- Test: `editors/panel/src/changes.test.tsx`

**Interfaces:**
- Consumes: `AgentApi.diffs/diff/undo/listSessions/models/setModel`, `editor.compare`, `editor.fileMatches`.
- Produces on `Controller`: `compare(callId: string): Promise<void>`, `undoNewest(force: boolean): Promise<"undone" | "conflict" | "nothing">`, `setModel(backend: string, model: string | null): Promise<void>`.

- [ ] **Step 1: Write the failing tests**

```ts
test("only the newest applied change has an Undo button")
test("undo asks the host whether the file still matches the agent's version")
// calls editor.fileMatches {path, expected: diff.after} before POST /diffs/undo
test("a mismatch returns conflict and does not call undo")
test("undo with force calls undo without checking")
test("undo is disabled while a turn is running")
test("compare sends before and after, and an empty before for a new file")
test("offline models are shown but cannot be chosen")
test("sessions are listed newest first with title and local time")
```

Conflict text: "You changed this file after OpenMono did. Undoing will discard your changes too." Buttons: "Undo anyway", "Keep my changes".

- [ ] **Step 2: Run `npm test`.** Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run `npm test`.** Expected: PASS.
- [ ] **Step 5: Commit:** `feat(panel): add compare, undo, sessions and models`

---

### Task 7: Panel tests against a real agent

**Files:**
- Create: `editors/panel/dev/host.ts`, `dev/modelServer.ts`, `e2e/panel.spec.ts`, `playwright.config.ts`
- Modify: `.github/workflows/visual-studio.yml` (job `panel` on Ubuntu: unit tests, build and browser tests)

**Interfaces:**
- Consumes: the Host Contract and `dist/`.
- Produces: `npm run dev:host -- --workspace <dir> --agent <path to openmono>`; `startModelServer(script: ModelStep[]): Promise<{ url: string; requests: unknown[]; close(): Promise<void> }>` where `ModelStep` is `{ text: string } | { tool: string; args: object } | { hang: true }`.

The test host implements the contract over a WebSocket and runs the agent as a normal process with `--acp-only`, its own home folder and a temporary Git workspace. The model server speaks the OpenAI streaming format that `OpenAiCompatClient` expects.

- [ ] **Step 1: Write the failing browser tests**

```ts
test("ask, approve an edit, see the file change on disk, compare, undo, file restored")
test("deny an edit: the file is unchanged and the agent continues")
test("hand-edit after the agent's change, undo: warning shown, file unchanged, then 'Undo anyway' restores it")
test("Stop ends a hanging reply and the next message works")
test("kill the agent mid-reply: partial text stays, 'Connection to OpenMono was lost.' appears, Retry recovers")
test("reload the page: the same session and messages return")
test("Plan mode: the plan card appears and approving it switches to Build")
```

- [ ] **Step 2: Run `npm run e2e -- --trace off`.** Expected: FAIL, no test host.
- [ ] **Step 3: Implement the test host and model server.** Fix any panel fault the tests expose in the task that owns it.
- [ ] **Step 4: Run it again.** Expected: 7 passed.
- [ ] **Step 5: Commit:** `test(panel): run the panel against a real agent`

---

### Task 8: C# host library

**Files:**
- Create in `editors/host/OpenMono.EditorHost/`: `WorkspaceMap.cs`, `AgentHttp.cs`, `SseParser.cs`, `AgentContainer.cs`, `IProcessRunner.cs`, `RpcHost.cs`, `IEditorServices.cs`, `TextCompare.cs`
- Test: `editors/host/OpenMono.EditorHost.Tests/*Tests.cs`

**Interfaces:**
- Consumes: the Host Contract.
- Produces (netstandard2.0, Newtonsoft.Json 13.0.3, namespace `OpenMono.EditorHost`):

```csharp
public sealed class WorkspaceMap {
    public static string FindRoot(string solutionPath);        // Git root, else the solution's folder
    public static bool IsSafeRoot(string root);                // false for a drive root, a share root or the user profile
    public WorkspaceMap(string hostRoot);
    public string Id { get; }                                  // first 12 hex digits of SHA-256 of the lower-case root
    public string ToHost(string path);                         // throws UnauthorizedAccessException outside the root
    public string ToRelative(string hostPath);
}
public interface IProcessRunner {
    Task<ProcessResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct);
}
public sealed class AgentContainer {
    public AgentContainer(IProcessRunner runner, WorkspaceMap map, string userProfile, Func<int> pickFreePort, HttpMessageHandler http);
    public event Action<AgentState> StateChanged;
    public Task<AgentEndpoint?> StartAsync(CancellationToken ct);   // null after a failure; StateChanged has the reason
    public Task StopAsync();                                        // stops only a container this instance started
}
public sealed class AgentEndpoint { public Uri BaseUri { get; } public string TokenFile { get; } }
public sealed class AgentHttp {
    public AgentHttp(HttpMessageHandler handler, AgentEndpoint endpoint);
    public static bool IsAllowed(string method, string pathAndQuery);
    public Task<ApiReply> SendAsync(string method, string path, JToken? body, CancellationToken ct);
    public Task<ApiReply> StreamAsync(string path, JToken body, Func<string, JToken, Task> onEvent, CancellationToken ct);
}
public interface IEditorServices {
    Task<Selection?> PrepareTurnAsync(string workspaceRoot);
    Task OpenFileAsync(string hostPath, int? line);
    Task CompareAsync(string relativePath, string before, string after);
    Task OpenLinkAsync(Uri url);
}
public sealed class RpcHost {
    public RpcHost(IEditorServices editor, Action<string> postJson, EditorInfo info);
    public Task HandleAsync(string json);
    public void Raise(string eventName, object? data);
    public Task SetWorkspaceAsync(string? solutionPath);
}
```

The container is started with an argument list, never one joined command string:

```
docker run -d --rm --name openmono-vs-<Id> --label openmono.workspace=<Id>
  -v <root>:/workspace
  -v <profile>\.openmono:/home/agent/.openmono
  -v <profile>\.openmono-config:/home/agent/.openmono-config:ro
  -v <profile>\.local\state\openmono\acp\port-<port>:/run/openmono/acp
  -p 127.0.0.1:<port>:7475 --add-host host.docker.internal:host-gateway
  -e HOME=/home/agent -e OPENMONO_DATA_DIR=/home/agent/.openmono
  -e OPENMONO_ACP_ONLY=1 -e OPENMONO_IN_CONTAINER=1 -e OPENMONO_SETTINGS_READONLY=1
  -e OPENMONO_ACP_TOKEN_DIR=/run/openmono/acp -e HOST_ACP_PORT=<port> -e HOST_WORKSPACE_PATH=<root>
  openmono-agent:latest
```

- [ ] **Step 1: Write the failing tests**

```csharp
// WorkspaceMap
ToHost_RejectsPathsOutsideTheRoot           // "/workspace/../x", "C:\\Windows\\win.ini", "..\\x"
IsSafeRoot_IsFalseForDriveShareAndProfile
FindRoot_PrefersGitRootAboveTheSolution     // .git as a folder, and as a file (worktree)
// SseParser
Parses_EventsSplitAcrossReads_AndMultiByteCharacters
Joins_MultipleDataLines
// AgentHttp
IsAllowed_AcceptsEveryListedRoute_AndRefusesOthers   // POST /api/v1/backends, DELETE a session, "/api/v1/sessions/../backends", "//evil"
Token_IsReadAgainAfterA401_AndNeverAppearsInExceptions
Post_SendsJsonContentType
// AgentContainer
Start_UsesExactlyTheArgumentsAbove          // root with a space and an ampersand stays one argument
Start_AttachesToARunningContainerWithTheSameLabel
Stop_LeavesAnAttachedContainerRunning
Failure_Maps_DockerMissing_DockerStopped_ImageMissing_SettingsMissing_StartTimeout
Exit_DuringASession_RaisesExited
// TextCompare
Matches_IgnoresByteOrderMark_ButNotHandEdits
Matches_ReadsWindows1252
// RpcHost
UnknownMethod_RepliesWithUnknownMethod
EditorException_RepliesWithInternalError_WithoutAStackTrace
OpenLink_RefusesNonHttpSchemes
```

- [ ] **Step 2: Run `dotnet test editors/host/OpenMono.EditorHost.Tests`.** Expected: FAIL. Tests that need Windows path rules are written against `WorkspaceMap` string handling, so they also run on Linux.
- [ ] **Step 3: Implement.** Failure mapping: the process cannot start, `dockerMissing`; `docker info` fails, `dockerStopped`; `docker image inspect` fails, `imageMissing`; no `.openmono-config\settings.json`, `settingsMissing`; no successful `/api/v1/discovery` in 60 seconds, `startTimeout`. While ready, `docker inspect` every 5 seconds detects `exited`. `fileMatches` uses `TextCompare` on the mapped path.
- [ ] **Step 4: Run the tests.** Expected: PASS. Add the command to the `panel` workflow job.
- [ ] **Step 5: Commit:** `feat: add editor host library`

---

### Task 9: Connect the panel to Visual Studio

**Files:**
- Create in `editors/visual-studio/OpenMono.VisualStudio/`: `PanelControl.xaml(.cs)`, `VisualStudioEditorServices.cs`, `ThemeColors.cs`, `SolutionWatcher.cs`
- Modify: `ChatToolWindow.cs`, `OpenMonoPackage.cs`, `OpenMono.VisualStudio.csproj` (references the host library, `Microsoft.Web.WebView2` 1.0.4443.33, and includes `editors/panel/dist` in the VSIX), the workflow (builds the panel first)

**Interfaces:**
- Consumes: `RpcHost`, `IEditorServices` (Task 8), `dist/` (Task 5).

- [ ] **Step 1: Host the page**

WebView2 user data goes in `%LOCALAPPDATA%\OpenMono\WebView2`. The page is served from `https://openmono.panel/` with `SetVirtualHostNameToFolderMapping(..., Deny)`. Block all other navigation, new windows, downloads and permission requests. Turn off dev tools in Release builds. Accept `WebMessageReceived` only when `Source` starts with `https://openmono.panel/`. If the WebView2 runtime is missing, show native text with Microsoft's download link.

- [ ] **Step 2: Implement the editor services**

`PrepareTurnAsync` saves dirty documents under the workspace root through the Running Document Table, then returns the active selection. `CompareAsync` writes two read-only files under `%TEMP%\OpenMono\<Id>` and opens them with `IVsDifferenceService.OpenComparisonWindow2`, labelled "Before OpenMono" and "After OpenMono". `OpenFileAsync` uses `VsShellUtilities.OpenDocument`. All Visual Studio calls switch to the main thread first.

- [ ] **Step 3: Follow Visual Studio**

`SolutionWatcher` calls `SetWorkspaceAsync` when a solution or folder opens or closes. The agent starts when the panel is first shown, not when Visual Studio starts. `ThemeColors` sends `EnvironmentColors` values and again on `VSColorTheme.ThemeChanged`. Closing the solution or Visual Studio stops a container this window started and deletes the temporary comparison files. The package is not auto-loaded.

- [ ] **Step 4: Build in the workflow**

Expected: the `extension` job is green, and a check step confirms the VSIX contains `panel/index.html`, `OpenMono.EditorHost.dll` and `Microsoft.Web.WebView2.Wpf.dll`.

- [ ] **Step 5: Commit:** `feat: connect the OpenMono panel to Visual Studio`

---

### Task 10: Windows setup and trial on an office PC

**Files:**
- Create: `.gitattributes`, `editors/visual-studio/Install-OpenMonoAgent.ps1`, `editors/visual-studio/README.md`
- Modify: `README.md` (one line linking the guide), `CHANGELOG.md`

**Interfaces:**
- Produces: `Install-OpenMonoAgent.ps1 -Endpoint <url> [-Model <name>] [-ApiKey <SecureString>]`

- [ ] **Step 1: Keep shell scripts usable from a Windows checkout**

`.gitattributes`: `*.sh text eol=lf`, `openmono text eol=lf`, `docker/** text eol=lf`. Check with `git ls-files --eol docker/entrypoint.sh`; expected `w/lf`.

- [ ] **Step 2: Write the setup script**

It checks Docker, builds `openmono-agent:latest` from `docker/Dockerfile.agent`, and creates `.openmono` and `.openmono-config`. It writes `settings.json` (`llm.endpoint`, `llm.model`, `llm.api_key`) and an empty `trusted-workspaces.json` only when absent, readable only by the current user. It rewrites `localhost` in the endpoint to `host.docker.internal`. The key is prompted for, never taken as plain text on the command line. A second run changes no existing settings.

- [ ] **Step 3: Check the script in the workflow**

A Windows job runs PSScriptAnalyzer and runs the script with a stub `docker.exe` twice. Expected: no findings, and the second run leaves `settings.json` byte-for-byte unchanged.

- [ ] **Step 4: Write the guide**

It covers installing, first use, what each approval means, and removal. It says plainly: "OpenMono does not hide `#region proprietary` code yet. Use it only on code that may go to your AI provider." It lists what stage 1 does not do.

- [ ] **Step 5: Trial on one office PC, with a project that may go to the cloud**

Record pass or fail for each, in Visual Studio 2022 and 2026 where available:

1. Install, open a solution, open the panel; it becomes ready.
2. Ask for a small fix with code selected; approve it; Visual Studio shows the changed file.
3. Compare opens the side-by-side view. Undo restores the file.
4. Edit the file by hand after a change, then Undo; the warning appears.
5. Edit a CRLF file saved with a byte-order mark; `git diff` shows only the intended lines.
6. Switch between light and dark themes; the panel follows.
7. Use the panel with the keyboard only.
8. Stop Docker, reopen the panel; the right message appears, and Retry works after Docker starts.
9. Close Visual Studio; `docker ps` shows no `openmono-vs-` container.

- [ ] **Step 6: Commit:** `docs: add Visual Studio setup and guide`

---

## What Paras needs to do during the build

- **Task 2:** enable GitHub Actions on the fork if they are off, and install a test extension on one PC.
- **Task 10:** try the nine checks on one PC with Docker Desktop, using a project that may go to the cloud.

Everything else runs in the build environment without an office PC.
