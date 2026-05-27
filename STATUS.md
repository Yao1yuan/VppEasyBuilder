# VppEasyBuilder — Development Status

AI-driven frontend for the Cognex VisionPro MCP server. WPF + .NET 4.8 + x64.

## Recent work (committed)

### v0.2 — 3-pane EasyBuild-style UI + QuickBuild support
- Restructured `MainWindow` into 3 columns: Wizard / Workspace / AI panel
- 7-step wizard (`New Project` → `Image Library` → `Define Inspection` → `AI Generate` → `Auto-Validate` → `Tune` → `Deploy`) with Prev/Next nav and progress indicator
- VPP root no longer hard-coded to `CogToolBlock` — supports any of `CogJobManager` / `CogJob` / `CogToolBlock`
- Default new project = `CogJobManager + 1 empty CogJob`
- Editor control auto-selected via reflection (`{TypeName}EditV2`); graceful fallback to ToolBlock view
- Added `Cognex.VisionPro.QuickBuild.Core` / `Cognex.VisionPro.QuickBuild.Controls` references

### v0.1 — AI streaming integration
- Spawns `claude -p` (or `ccr code -p`) via stdio with `--output-format=stream-json --verbose`
- Streams events in real time (`[AI]`, `[Tool] Calling X...`, `[Tool] OK`, `[Final]`)
- DispatcherTimer shows elapsed seconds on Generate button
- UTF-8 stdin/stdout so Chinese prompts and outputs don't corrupt
- Session resume via `--resume <session_id>` to preserve context across requests
- Auto-injects current VPP file path into prompt context
- Open VPP picker + FileSystemWatcher hot-reload
- Reset Session button to start fresh conversations
- `--allowedTools` whitelists all 16 visionpro MCP tools (no prompt approval needed)

## MVP roadmap

| Stage | Status | Notes |
|---|---|---|
| **A** 3-pane layout + wizard skeleton | done | v0.2 |
| **B** Image Library (drag-drop, OK/NG buckets, thumbnails) | todo | Step 2 workspace |
| **C** ROI overlay editor (draw rect on image, feed coords to prompt) | todo | Step 3 workspace |
| **D** Auto-Validate executor (batch run, confusion matrix) | todo | Step 5 workspace, uses `vpp_run_tool` in a loop |
| **E** Mis-judgment feedback loop (mark wrong → re-prompt AI to tune) | todo | Step 6 workspace |
| **F** Project export/import (`.vpa` zip with vpp + images + meta) | todo | Step 7 workspace |

## Key files

| File | What |
|---|---|
| `MainWindow.xaml` | 3-column layout, wizard ListBox, toolbar, AI panel |
| `MainWindow.xaml.cs` | `WizardStep` model, `LoadVppFile`, `UpdateDisplay` (reflection-based editor), `RunCcrCommand` (CLI bridge), `HandleStreamEvent` (JSON parser), `FindFirstToolBlock` |
| `VppEasyBuilder.csproj` | Net48 x64, Cognex SDK refs (Core/Display/QuickBuild.*), Newtonsoft.Json |

## Build / Run

1. Requires Cognex VisionPro SDK installed at default location (`C:\Program Files\Cognex\VisionPro\`)
2. Requires `claude` CLI (or `ccr code`) on PATH for AI integration
3. `dotnet build` or open the `.sln` in Visual Studio and F5
4. First run with no `test.vpp` will auto-create a `CogJobManager + CogJob` skeleton

## Companion repo

Backend MCP driver lives in [Cognex-VisionPro-AGI](https://github.com/Yao1yuan/Cognex-VisionPro-AGI) — this repo (`VppEasyBuilder`) is the frontend that drives it.
