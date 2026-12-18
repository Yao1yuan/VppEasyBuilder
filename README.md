# VisionPro Copilot (VppEasyBuilder)

[Deutsch](OVERVIEW.de.md) · [English overview](OVERVIEW.md) · [中文版](README.zh-CN.md)

Inspect saved Cognex VisionPro projects in German or English. The desktop agent can propose one reviewed change: a Blob minimum-area filter, a Blob hard threshold, a PMAlign accept threshold or a Caliper contrast threshold. Only the desktop can approve the offline trial and save its results. Other edits are guidance-only in this profile. Use trusted projects: embedded scripts may initialize during deserialization.

> Positioning: not a "no-code wizard" for operators, but an accelerator for engineers who already know VisionPro — removing the repetitive clicking in QuickBuild, the hunting for property paths, and hand-written boilerplate scripts.

The system consists of two sibling repositories:

| Repository | Role | Stack |
|---|---|---|
| `VppEasyBuilder` (this repo) | Desktop frontend: hosts the VisionPro editor, chat panel, result-image browser, and drives GitHub Copilot CLI | WPF + WinForms interop, .NET Framework 4.8, x64 |
| `Cognex-VisionPro-AGI` | MCP driver `VppDriver.exe` exposing the VisionPro object model and the knowledge base as MCP tools; knowledge-base build script | C# console app (.NET 4.8, x64) + SQLite FTS5; Python build script |

---

## Contents

1. [Features](#1-features)
2. [Architecture](#2-architecture)
3. [Lifecycle of a Request](#3-lifecycle-of-a-request)
4. [Technical Implementation](#4-technical-implementation)
5. [Repository Layout](#5-repository-layout)
6. [Build and Deployment](#6-build-and-deployment)
7. [Testing](#7-testing)
8. [Known Limitations](#8-known-limitations)
9. [Roadmap](#9-roadmap)

---

## 1. Features

- **Reviewed Blob changes** — “at least 50.5” / “mindestens 50,5” includes the boundary; “greater than” / “größer als” excludes it. Measurements use the selected coordinate space.
- **Zero-hallucination policy** — the system prompt requires every property path to be inspected with `vpp_get_property` first, and every C# API symbol to be found in the knowledge base before it may be used.
- **Script inspection** — distinguish default execution from script-driven execution. Script editing is not available to the desktop agent.
- **Visual feedback** — walks the run-record tree, renders result images **with graphic overlays** (blob boundaries, calipers, …) and exports them as PNG for a multimodal model to look at directly.
- **Offline knowledge base** — exact SDK symbol lookup and SQLite FTS5 with German/English terminology.
- **Hot reload** — opening and reloading never issue a run. Unsaved editor changes block automatic replacement.
- **Switchable models** — select an available GitHub Copilot model and keep the conversation across model switches.
- **VisionPro version tolerance** — `Cognex.*` assemblies are bound at runtime to whatever version is installed on the target machine, and never loaded twice.

---

## 2. Architecture

```
┌────────────────────────── VppEasyBuilder.exe (WPF, .NET 4.8 x64) ──────────────────────────┐
│                                                                                            │
│  ┌────────────────────────┐   ┌──────────────────────────┐   ┌────────────────────────┐    │
│  │ VisionPro editor host  │   │ Copilot chat panel       │   │ Record Browser         │    │
│  │ CogJobManagerEdit /    │   │ Markdown rendering,      │   │ run-record tree ->     │    │
│  │ CogToolBlockEditV2     │   │ tool status, stop, reset │   │ annotated PNG export   │    │
│  └────────────────────────┘   └──────────────────────────┘   └────────────────────────┘    │
│              ▲                              │                             │                │
│              │ FileSystemWatcher            │ ACP over stdio              │ PNG path       │
│              │                              ▼                             ▼                │
│   CognexAssemblyResolver        CopilotSession / CopilotTurn (ACP)                        │
└──────────────┬──────────────────────────────┬──────────────────────────────────────────────┘
               │                              │ child process (no shell)
               │                              ▼
               │           ┌──────────────────────────────────────┐
               │           │ copilot --acp (one per conversation) │   <- LLM inference (cloud)
               │           │ agent: vpp-copilot (generated)       │
               │           └──────────────────────────────────────┘
               │                              │ MCP over stdio (JSON-RPC 2.0 / JSONL)
               │                              ▼
               │           ┌──────────────────────────────────────┐
               │           │ VppDriver.exe (MCP server)           │
               │           │ ├ inspection + reviewed proposals    │
               │           │ └ kb_search / kb_members / kb_resolve│
               │           └──────────────────────────────────────┘
               │                      │                   │
               │  CogSerializer R/W   │                   │ read-only queries
               │                      ▼                   ▼
               └───────────────── test.vpp         visionpro_all.db
```

**Key design decisions**

- **Separate processes.** Copilot starts the driver with `--review <project> <proposal.json>`. An explicit desktop action starts a separate `--stage` worker. Only the desktop replaces the project.
- **One process per conversation.** The app keeps one `copilot --acp` process and session open. Copilot starts the driver once per session, so the `.vpp` is loaded on the first operation and reused by later messages. Resetting, opening another VPP, saving, undoing or an external change ends the session and its driver.
- **Tool access.** Three file readers and the eleven operations in `review-tools.json` are allowed. Both sides reject direct editing and running in review mode.

---

## 3. Lifecycle of a Request

Example: *"Set the Blob tool's minimum area to 50."*

1. **Send** — the user presses Enter. `BtnGenerateRun_Click` checks the Copilot CLI and driver paths. If no session is open, `GetSessionAsync` regenerates the agent configuration (`EnsureMcpConfig`) and starts one.
2. **Add context** — `RunCopilotCommand` prefixes the prompt with the absolute path of the current VPP:
   ```
   [Context] Current VPP file: C:\...\test.vpp

   [User request] Set the Blob tool's minimum area to 50
   ```
3. **Start the session (first message only)** — `CopilotSession.StartAsync` launches the CLI directly via `ProcessStartInfo` (no shell), then sends ACP `initialize` and `session/new`. It fails if the session does not report `agent = vpp-copilot`:
   ```
   copilot --acp --disable-builtin-mcps --no-ask-user --sync-session=off --agent vpp-copilot
        --additional-mcp-config "@<path-to-vpp-mcp.json>"
        --allow-tool <per-operation rules> --deny-tool shell write [--model <id>]
   ```
   Every message is an ACP `session/prompt` on this session. A model change is applied with `session/set_config_option`.
4. **MCP handshake** — Copilot starts `VppDriver.exe` for the session and runs `initialize` and `tools/list`. The driver stays alive until the session ends. The CLI does not report a driver that fails to start; the first tool call then fails.
5. **Tool calls** (typical sequence):
   - `vpp_load_file(file_path)` → deserialize and build the tool index
   - `vpp_snapshot()` → get scoped IDs, revision, terminals, bindings and selected space
   - `vpp_inspect(tool_id)` → segmentation, measures, connectivity, input image and bindings in one call; `kb_resolve` / `kb_open` on the returned `help_id` → verify area semantics
   - `vpp_plan_change` → submit `revision`, `tool_id`, `selected_space`, `comparison: "gte"` and `minimum_area: 50`. The proposal targets `RunTimeMeasures`. `ConnectivityMinPixels` governs cleanup, not area filtering.
6. **Streaming** — `CopilotTurn` handles ACP `session/update`: `agent_message_chunk` (grouped by `messageId`), `tool_call` and `tool_call_update`. The `session/prompt` reply carries the stop reason. Permission requests are refused; the allowed operations never ask.
7. **Review** — select **Run offline trial**. Compare counts, areas or scores and the recorded frame. **Save** checks both fingerprints, replaces the file with a backup, and reloads once. **Undo** checks for intervening edits. Cancel or reset discards an unsaved trial.

---

## 4. Technical Implementation

### 4.1 Frontend (VppEasyBuilder)

#### Startup sequence

`OnWindowLoaded` defers heavy work until the window is visible, so the UI does not freeze on a blank frame:

1. **Preload all Cognex assemblies on a background thread** (`EnsureCognexEditorsLoaded`, ~85 on the dev machine). This must happen before any VPP is deserialized: `CogSerializer` **silently drops** tools whose defining assembly is not yet loaded — the tool, its parameters and images simply vanish.
2. **Pre-warm the display subsystem on the UI thread** (`CognexDisplayPrewarmer`). Cognex display controls are COM-based and their grey-colormap initialization can fail on a cold first start.
3. **Load the VPP** (`LoadVppFile`). If the file does not exist, a `CogJobManager` with one empty job is created and saved.
4. **Start the file watcher** (`SetupFileWatcher`).

#### VisionPro version tolerance (`Models/CognexAssemblyResolver.cs`)

An `AppDomain.AssemblyResolve` handler is registered on the first line of `App.OnStartup`, before any Cognex type is touched:

- **Only fires when normal binding fails** — e.g. the exe was compiled against 71.0.0.0 but the machine has a different version installed.
- **Reuses an already-loaded assembly with the same simple name first**, so each Cognex assembly exists exactly once per process. This eliminates type-identity errors such as *"`CogJobManager` cannot be converted to `CogJobManager`"*.
- **Otherwise loads the installed file regardless of version.** The install root is resolved in order: `VPRO_ROOT` environment variable → registry `HKLM\SOFTWARE\Cognex\VisionPro\VPROINSTDIR` → `Program Files\Cognex\VisionPro`.
- Includes a re-entrancy guard so a failing load cannot recurse.
- After startup, diagnostics are printed to the chat log: VisionPro install location, version substitutions, stray Cognex DLLs next to the exe, and duplicate-loaded assemblies.

#### Editor host

`UpdateDisplay` uses reflection to find a `<TypeName>EditV2` or `<TypeName>Edit` control for the root object type and embeds it via `WindowsFormsHost`. If none exists, it falls back to a `CogToolBlockEditV2` showing the first job's ToolBlock. When the root type is unchanged, only `Subject` is reassigned instead of rebuilding the control; repeatedly re-creating the COM display surface causes `ClearImage8GreyColorMap → 0x80004005`.

#### Result images (Record Browser)

- **Collection** (`Models/RecordImageCollector.cs`): calls `CreateLastRunRecord()` on each tool, recursively walks `SubRecords`, and collects nodes whose `Content is ICogImage`; the path is the dotted `RecordKey` chain. The whole `ICogRecord` is kept, not just the bare image.
- **Rendering** (`Models/RecordImageRenderer.cs`): the raw image and its overlay graphics are stored separately in the record tree, and `ICogImage.ToBitmap()` returns only the raw pixels. The renderer therefore feeds the record into an off-screen `CogRecordDisplay` and calls `CreateContentBitmap(CogDisplayContentBitmapConstants.Image, …)` to obtain the annotated composite, falling back to the raw image on failure.
- **Sending to the agent**: PNGs are exported to `%LOCALAPPDATA%\VppCopilot\workspace\.vpp_exports` inside Copilot's working directory for non-interactive viewing.
- **Run policy**: loading and **Refresh** only read existing records/images. Offline trials use isolated copies of the changed tool (Blob, PMAlign or Caliper) on its saved image, not the root job or a camera. Trial records are identified by run ID.

#### Miscellaneous

- `Models/MarkdownRenderer.cs` renders assistant Markdown into a WPF `FlowDocument`.
- `App.xaml.cs` catches unhandled exceptions from WinForms, the WPF dispatcher and the AppDomain, writes them to `%LOCALAPPDATA%\VppCopilot\logs\error.log`, and keeps COM errors from Cognex controls from crashing the app.
- The native title bar is themed dark via `DwmSetWindowAttribute` to match the UI.

### 4.2 GitHub Copilot CLI Integration

| Component | Description |
|---|---|
| `Models/CopilotCli.cs` | Finds `copilot.exe` including npm packages, quotes Windows arguments and lists models via ACP `session/new` |
| `Models/McpConfig.cs` | Generates the agent profile and local MCP configuration with the same operation list |
| `Models/CopilotSession.cs` | Long-lived ACP connection: start, prompt, cancel, model switch, refuses permission requests |
| `Models/CopilotTurn.cs` | Turns ACP updates of one prompt into chat text and tool log lines; detects driver timeouts |
| `Models/AppSettings.cs` / `SettingsWindow` | Persists CLI path, driver path and model in `%LOCALAPPDATA%\VppCopilot\config\settings.json` |

**Sessions** — one ACP session per conversation, held in memory. Resetting, opening another VPP, saving or undoing a change, an external change to the file, changing the CLI or driver path, clearing an explicit model, a driver timeout or restarting the app ends the session and its driver. A change during a running turn takes effect when the turn ends.

**Stop** — sends ACP `session/cancel`. If the turn has not ended after 10 s, the app ends the CLI and driver process tree. While a request is running, the settings, reset and open-file buttons are disabled.

### 4.3 MCP Driver (VppDriver)

#### Protocol

- JSON-RPC 2.0 over stdio, one message per line (JSONL), UTF-8. stdout is reserved for MCP messages; all logging goes to stderr (`Console.Out` is redirected to `Console.Error` at startup).
- Supports `initialize` (protocol version `2024-11-05`), `tools/list`, `tools/call`, `ping`.
- Unknown methods return `-32601 Method not found` so clients can fall back from unsupported protocol probes.

#### Driver operations

The table includes standalone operations. `--review` exposes only load, list, snapshot, property read, script extraction, proposal and the three KB tools.

| Category | Tool | Purpose |
|---|---|---|
| Load & browse | `vpp_load_file` | Deserialize a `.vpp` and build the tool index |
| | `vpp_list_tools` | List all tools as `{ key, type, is_root, original_name }` |
| | `vpp_snapshot` | Revision-scoped hierarchy, connections, script hosts, Blob settings and versions |
| | `vpp_inspect` | One tool's key settings with paths, Help IDs and documented mode dependencies (`depends_on`/`active`); no run |
| | `vpp_plan_change` | Propose a Blob area minimum (`gte`/`gt`), Blob `HardFixedThreshold`, PMAlign `AcceptThreshold` or Caliper `ContrastThreshold`; rejected when inactive in the current mode or bound |
| Properties | `vpp_get_property` | Read a value or dump an object's structure (`path="."` = the object itself) |
| | `vpp_set_property` | Write a value (enum parsing and type conversion handled) |
| | `vpp_invoke_method` | Invoke a method on a tool or sub-object |
| Structure | `vpp_add_tool` | Create a standard tool and add it to a container |
| | `vpp_add_terminal` | Add an input/output terminal to a ToolBlock |
| | `vpp_add_binding` | Create a data binding `[SourceObj, SourcePath, DestObj, DestPath]` |
| | `vpp_add_item` | Add a generic item to a collection |
| | `vpp_remove_tool` / `vpp_remove_binding` | Remove a tool or binding |
| Scripting | `vpp_create_script` | Create the official *Advanced* script template |
| | `vpp_extract_script` | Read script source and compilation status |
| | `vpp_inject_script` | Inject source, compile, return the compiler result |
| Execution | `vpp_run_tool` | Standalone only; non-Blob targets require explicit `confirm_external`. Distinguish completed `Reject` from `Error` and timeout. |
| Knowledge base | `kb_search` | Full-text search, optionally filtered by `walkthrough` or `api` |
| | `kb_open` | Open a full chunk by id |
| | `kb_resolve` | Find exact Help IDs or `Type.Member` entries; open a specific overload before use |

#### Tool index

`ProjectGraph` walks `CogJobManager` → `CogJob` → `VisionTool` → `CogToolGroup` / `CogToolBlock` → `Tools`. IDs are valid for one file revision:

- The root object additionally gets the alias **`<ROOT>`** — many `.vpp` root ToolBlocks have an empty name.
- Unique names remain usable. For unnamed or duplicate names use the scoped ID from the snapshot.
- When a tool is not found, the error message lists up to 12 available keys, so the agent can pick the right one on the next call instead of guessing.

#### Property paths

`TryResolveProperty` supports dotted paths with collection indexers; property names are case-insensitive:

```
RunParams.SegmentationParams.Mode
VisionTool.Tools[0].RunParams
Results.Blobs[2].Area
[0]                      ← index into the object itself when it is a collection
```

`vpp_get_property` returns simple values (primitives, enums, strings, decimals) directly. For complex objects it returns a *Property | Type | Value* table:

- Collections are shown as `[Count=n]`, other complex objects as `<TypeName>`.
- `*Changed` event properties, `Tag` and `Parent` are skipped.
- Only `RunParams`, `Operator` and `Operators` are expanded one more level; other sub-objects require a follow-up call with a longer path.
- Property lists are cached per type, so repeated dumps avoid re-reflection.

#### Persistence

Standalone clients retain direct edits with revision checks. The review worker serializes a candidate beside the project, reloads it, checks the graph and runs only the isolated Blob. A successful trial is not a production acceptance test.

#### Script injection and compilation

VisionPro's `CreateNewScript` seeds only a fixed set of base references and does **not** add per-tool assemblies such as `Cognex.VisionPro.Blob`, `Caliper` or `PMAlign`. A fresh script using `CogBlobTool` therefore fails with *"are you missing an assembly reference?"*. The driver replicates what the GUI script editor does:

1. If the host has no script yet, call `CreateNewScript(ScriptCSharp)`.
2. `EnsureFullReferences`: add every `Cognex.VisionPro*.dll` from `%VPRO_ROOT%\ReferencedAssemblies` to the reference list, in exactly the form the GUI generates, plus `System.Core` for LINQ. Additive and idempotent — existing references are never removed.
3. Assign `Source`, re-assign the `Script` property to trigger its setter, then invoke `ScriptRefreshRequested` and `CompileScript` / `BuildScript` / `Compile` via reflection to cover the internal compile entry points of different VisionPro versions.
4. Check the compilation result and return any `error CS...` messages verbatim.

#### Process lifecycle

The driver releases the old project before loading another and on exit. A failed load leaves no active project. A shut-down JobManager is never saved.

### 4.4 Offline Knowledge Base

#### Build (`Cognex-VisionPro-AGI/vpro_doc/build_kb_all.py`)

1. Decompile `VisionPro.Documentation.chm` to HTML with `hh.exe -decompile`. The paths must not contain spaces, otherwise zero files are extracted.
2. Pass the mixed directory containing the `.hhc`, `.hhk` and HTML folders. Help metadata determines page type; no manual split is needed.
3. Parse in parallel (BeautifulSoup + lxml):
   - Walkthroughs: strip TOC and noise, chunk by `OH_regiontitle` sections.
   - API pages: extract title, summary, assembly, syntax (`#snippetGroup_Syntax`), member tables, exceptions and *See Also*.
4. Insert into SQLite, build an FTS5 external-content index, then run `rebuild` and `optimize`.

```powershell
python build_kb_all.py --docs_dir "<path to VisionPro.Documentation>" --db_path visionpro_all.db
```

> The default is `visionpro_all.db`. Legacy `--walk_dir` / `--api_dir` inputs still work. Rebuild old databases for `kb_resolve`. A failed build leaves the previous index untouched.

#### Schema

```sql
CREATE TABLE chunks (
    id INTEGER PRIMARY KEY,
    doc_type TEXT NOT NULL,        -- 'walkthrough' | 'api'
    doc_title TEXT NOT NULL,
    section_title TEXT,
    breadcrumbs TEXT,
    source_path TEXT NOT NULL,
    anchor TEXT,
    help_id TEXT,
    content TEXT NOT NULL
);
CREATE VIRTUAL TABLE chunks_fts USING fts5(
    doc_type, doc_title, section_title, content,
    content='chunks', content_rowid='id'
);
```

`kb_meta` records the documentation version; `api_symbols` maps Help IDs and names to API rows.

#### Query strategy (`KnowledgeBase`)

FTS5 treats a bare multi-word query as an implicit AND, so a long natural-language query almost never matches. The driver therefore:

1. Normalizes Unicode, maps terms such as `Flächenfilter` via `search_terms.json` (fallback only; agents are told to query in English) and quotes each token.
2. Tries all terms (AND), then any term (OR), always preserving `doc_type` and the optional `namespace` scope for API pages. `kb_resolve` never falls back to a concept search.
3. Ranks by `bm25` and builds a `snippet()` of the `content` column with `[ ]` highlighting. Each result carries its `help_id`.

`kb_members(type)` reads the Help IDs below `T:<type>` and returns the declared members with C# signatures and summaries, so the agent walks types (`CogBlobTool` → `CogBlob` → `CogBlobMeasure`) instead of guessing keywords. `Cognex-VisionPro-AGI/vpro_doc/kb_eval.json` with `tests/KbEval` measures retrieval on 36 tasks.

Database location: the `VPRO_KB_DB` environment variable if set, otherwise `visionpro_all.db` next to the driver.

### 4.5 System Prompt (`assets/skills/visionpro-expert/skill.md`)

This file holds only the Copilot agent header (name, tool list placeholder, `strict-tools-list`). The rules come from the driver's `visionpro-expert.md` (source: `Cognex-VisionPro-AGI/.claude/skills/visionpro-expert/skill.md`); edit them there. Before each request the app writes `vpp-copilot.agent.md` = header + review-mode note + driver rules. Core rules:

- **Tool scope**: only the reviewed `vpp_*`, `kb_*` and three read-only file tools; no shell, no direct file edits.
- **Languages**: German and English first; follow the engineer's language; decimal comma in German, decimal point in English; SDK names and paths verbatim.
- **Workflow by request**: image only → `view` once, no project load; how-to → walkthrough KB with `source_path`/`anchor`; API → `kb_members` from the selected tool type, or `kb_search` scoped to its namespace, then `kb_open`; queries in English; never a walkthrough as API evidence.
- **Inspection**: `vpp_snapshot` IDs and revision, `<ROOT>` for the root, no guessed tool names or property paths.
- **Blob area review**: distinguish `gte`/`gt`, never round, `ConnectivityMinPixels` is not an area filter; one `vpp_plan_change` per turn, and a proposal is never reported as applied.
- **Results**: report measurements, not assumptions; `Reject` is a completed inspection, not an error.

---

## 5. Repository Layout

```
VppEasyBuilder/
├── App.xaml(.cs)                  Global exception handling; registers the assembly resolver first
├── MainWindow.xaml(.cs)           Main UI: editor host, chat, Record Browser, file watcher, CLI driver
├── SettingsWindow.xaml(.cs)       Copilot path, driver path, model selection
├── Models/
│   ├── AppPaths.cs                Single source of truth for all paths (install dir, %LOCALAPPDATA% data)
│   ├── AppSettings.cs             Settings persistence and legacy migration
│   ├── CognexAssemblyResolver.cs  VisionPro version tolerance, startup diagnostics
│   ├── CognexDisplayPrewarmer.cs  COM display pre-warming
│   ├── CopilotCli.cs              CLI discovery, argument escaping, model list
│   ├── CopilotSession.cs          Long-lived ACP session
│   ├── CopilotTurn.cs             ACP update parser for one prompt
│   ├── McpConfig.cs               Generates the vpp-copilot agent configuration
│   ├── MarkdownRenderer.cs        Chat Markdown rendering
│   ├── RecordImageCollector.cs    Run-record tree traversal
│   └── RecordImageRenderer.cs     Off-screen rendering with graphic overlays
├── assets/skills/visionpro-expert/skill.md   Copilot agent header (rules come from the driver)
├── docs/copilot-integration.md    Copilot integration and setup
├── tests/CopilotIntegration/      Integration regression harness
├── tests/LiveCases/               Real-model regression cases (uses quota)
├── test.vpp                       Sample project
└── VppEasyBuilder.csproj          Copies the driver after build; warns about stray Cognex DLLs

Cognex-VisionPro-AGI/
├── VppDriver/
│   ├── Program.cs                 Entry point, MCP loop and tool dispatch
│   ├── McpTools.cs                Tool schemas for tools/list
│   ├── PropertyAccess.cs          Property paths, values, type resolution, get/set
│   ├── ProjectEditing.cs          Direct edits (tools, terminals, bindings, methods)
│   ├── ScriptSupport.cs           Script extract, inject, compile, template
│   ├── ProjectGraph.cs            Scoped IDs, bindings and terminals
│   ├── ToolInspector.cs           vpp_inspect: key settings with Help IDs
│   ├── ReviewedChange.cs          Proposal and isolated staging
│   ├── ReviewedSetting.cs         Reviewed change kinds
│   ├── BlobArea.cs, RunReport.cs  Blob area kind and run evidence
│   ├── KnowledgeBase.cs           Strict search and symbol resolution
│   └── VppDriver.csproj           Legacy csproj + packages.config
├── vpro_doc/
│   ├── build_kb_all.py            Knowledge-base build script
│   └── mcp_vpro_walkthrough.py    Earlier Python KB MCP server (the driver's query logic was ported from it)
└── VppProject/test.vpp            Sample project
```

---

## 6. Build and Deployment

### Prerequisites

| Component | Requirement |
|---|---|
| OS | Windows 10/11 x64 |
| VisionPro | Installed and licensed; developed against 9.6 (assembly version 71.0.0.0) |
| .NET | .NET Framework 4.8 runtime; building requires .NET SDK 8 and the .NET Framework 4.8 reference assemblies |
| GitHub Copilot CLI | Install and sign in via `copilot login` (tested with 1.0.128) |
| Python (optional) | Only for rebuilding the knowledge base: Python 3.12 + `beautifulsoup4` + `lxml` |

### Build

Both repositories must sit side by side — the frontend finds the driver via the relative path `..\Cognex-VisionPro-AGI`. **Build the driver first, then the frontend.**

```powershell
$dn   = "<path to dotnet.exe>"
$refs = "<build\ dir of Microsoft.NETFramework.ReferenceAssemblies.net48>"   # needed if no .NET 4.8 Developer Pack is installed

# 1) Driver (legacy csproj, built with msbuild)
& $dn msbuild Cognex-VisionPro-AGI\VppDriver\VppDriver.csproj `
    -p:Configuration=Debug -p:Platform=x64 "-p:TargetFrameworkRootPath=$refs"

# 2) Frontend (SDK-style csproj); copies the driver into the output's driver\ folder
& $dn build "<frontend-folder>\VppEasyBuilder.csproj" -c Debug -p:Platform=x64
```

For other layouts, pass `-p:VppDriverOutputDir=<dir>`.

### Package

`build.ps1` builds the driver and the app (Release x64), runs the offline tests,
stages the app without `Cognex*.dll`, `license.key`, `.pdb` or `.bak`, adds the
knowledge base and the readme from `packaging/README-package.txt` (build commits
and contact filled in), checks required files and writes
`dist\VisionProCopilot-copilot-<date>-<commit>.zip` with `/` separators:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -DriverRepo <Cognex-VisionPro-AGI> -Contact "Name <mail>"
```

It refuses uncommitted changes unless `-AllowDirty`; `-SkipTests` skips the tests,
`-KnowledgeBase` selects the database (default: beside the driver build, then
`%TEMP%\vprohelp\visionpro_all.db`).

### Deployment layout

```
<InstallDir>\
├── VppEasyBuilder.exe (+ dependency DLLs)
├── assets\skills\visionpro-expert\skill.md
└── driver\
    ├── VppDriver.exe (+ dependency DLLs, e_sqlite3.dll)
    ├── review-tools.json
    ├── visionpro-expert.md
    └── visionpro_all.db      ← knowledge base, deployed separately
```

**Important**

- **Never place any `Cognex*.dll` in the install directory or in `driver\`.** The app uses the VisionPro installed on the target machine; an extra copy gets loaded alongside it and causes type-conversion errors. The build emits a warning if Cognex DLLs are found in the output directory.
- `visionpro_all.db` is never generated or overwritten by the build and must not be committed.

### Runtime data (`%LOCALAPPDATA%\VppCopilot\`)

| Path | Contents |
|---|---|
| `config\settings.json` | User settings |
| `workspace\` | GitHub Copilot CLI working directory |
| `workspace\.github\agents\vpp-copilot.agent.md`, `workspace\vpp-mcp.json` | Agent profile and driver configuration, regenerated before each new session |
| `workspace\.vpp_exports\` | Result images exported for the agent |
| `logs\error.log` | Unhandled-exception log |

---

## 7. Testing

```powershell
# Frontend regression harness: argument escaping, settings migration, model selection,
# tool isolation, ACP arguments, ACP update parsing
dotnet run --project tests\CopilotIntegration\CopilotIntegration.csproj

# With a signed-in CLI: list available models (no inference)
dotnet run --project tests\CopilotIntegration\CopilotIntegration.csproj -- --copilot

# Live inference (uses a small amount of quota): two read-only MCP calls in one session.
# Checks context, that both use the same driver process and that closing ends it.
# --sample <vpp> selects the project (default: QuickBuild "Count holes" sample).
dotnet run --project tests\CopilotIntegration\CopilotIntegration.csproj -- --copilot --live

# Driver: review kinds, vpp_inspect, property paths, KB queries; no customer project or job is run
dotnet run --project ../Cognex-VisionPro-AGI/tests/BlobArea/BlobArea.csproj

# Real-model regression cases (uses quota, see tests/LiveCases/README.md)
tests\LiveCases\bin\Release\net48\LiveCases.exe --cli <copilot.exe>
```

Knowledge-base compatibility was verified with the driver's own SQLite build (3.50.4): tables were created with the build script's exact DDL, and the driver's exact queries were tested for AND, OR, `doc_type` filtering, NULL columns and `kb_open` — all passed.

---

## 8. Known Limitations

| Limitation | Details |
|---|---|
| Windows only | VisionPro itself is Windows-only |
| Reviewed edits | One proposal per turn, four kinds (`blob_area`, `blob_threshold`, `pmalign_accept`, `caliper_contrast`). Undo is available for the last save in this open project; backups stay beside the file. |
| Sessions not persisted | The session lives in memory only; restarting the app starts a new session and loads the project again |
| Whole-word KB matching | Searching `caliper` does not match content that only contains `CogCaliperTool` |
| KB terminology | Agents query in English and translate German or Chinese themselves; `search_terms.json` is only a fallback. |
| Images require a run | Run records are in-memory state, not stored in the `.vpp`; a freshly loaded project must be run once |
| Internal use only | The driver has no license check; distribute only within the team |
| Data leaves the machine | Prompts, VPP structure and exported images can reach the cloud model via GitHub Copilot; obtain information-security approval before using company data |

---

## 9. Roadmap

| Stage | Status | Scope |
|---|---|---|
| A UI redesign | ✅ Done | Replaced the 7-step wizard with a chat-centric Copilot layout |
| B Record Browser | ✅ Done | Run-record image browsing, annotated rendering, send to AI |
| C Quick actions | ⚠️ Partial | Enter-to-send and Shift+Enter newline implemented; the quick-action buttons listed in `STATUS.md` (Explain, Check Bindings) are not present in the current UI |
| D Hot reload | 🚧 Partial | File watching with 300 ms debounce and automatic reload implemented; the `STATUS.md` goal of non-blocking refresh is not yet met (reload currently runs on the UI thread) |
| — Version tolerance | ✅ Done | Cognex assemblies bound at runtime to the locally installed version |
| — Offline knowledge base | Versioned | Rebuild the mixed help index to enable exact API lookup |

**Next steps**

- Persist sessions per VPP; per-VPP notes file as long-term memory
- Extend reviewed changes to further settings
- Better retrieval: camel-case identifier splitting, hybrid vector search
- Experiment logging and a batch evaluation harness (groundwork for the thesis experiments)
