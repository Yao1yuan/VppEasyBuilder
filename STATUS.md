# VppEasyBuilder — Development Status

AI-driven Copilot for the Cognex VisionPro MCP server. WPF + .NET 4.8 + x64.

## Product Pivot: VisionPro Copilot
We have pivoted the product positioning from a "No-Code 7-Step Wizard for operators" to an "Accelerator/Copilot for Vision Engineers". 
The goal is to provide a 10x development experience for professionals who understand VisionPro but want to bypass tedious UI clicking, property searching, and manual script writing.

## Recent work (committed)

### v0.2.1 — Pivot to Copilot Architecture (Current)
- Ripped out the 7-step wizard and static workspace.
- Adopted a compact, chat-centric interface (similar to Cursor/GitHub Copilot).
- Focus on context awareness: AI always knows the currently loaded VPP.
- Added quick action macros and Enter-to-send support for chat input.

### GitHub Copilot CLI integration
- Keeps one `copilot.exe --acp` process and session per conversation. The driver and the loaded project stay alive between messages. See [Copilot integration](docs/copilot-integration.md).
- Streams events in real time (`[AI]`, `[Tool] Calling X...`, `[Tool] OK`, `[Final]`)
- UTF-8 stdin/stdout so Chinese prompts and outputs don't corrupt
- Project changes, save, undo, reset and driver timeouts start a new session
- The custom agent and CLI permissions enumerate the supported VisionPro MCP operations. Shell and direct file writes are denied.

## MVP roadmap (Copilot Approach)

| Stage | Status | Notes |
|---|---|---|
| **A** UI Redesign | done | Removed wizard, implemented chat-focused side-panel UI. |
| **B** Record Browser | done | Walk the ICogRecord run-record tree of the loaded VPP, list every ICogImage node in a dropdown. Select → preview thumbnail + export PNG to %TEMP%\VppEasyBuilder + inject record path & PNG path into the AI prompt. (Replaces the dropped "auto-detect selected tool block" idea.) |
| **C** Quick Actions | done | Added macro buttons for common tasks (Explain, Check Bindings). |
| **D** Hot-Reload Integration | todo | Ensure changes made by MCP driver immediately refresh the VisionPro display without blocking UI. |

### Record Browser — implementation notes
- `Models/RecordImageCollector.cs`: read-only recursive walk. `ICogTool.CreateLastRunRecord()` → `ICogRecord`; recurse `.SubRecords`, collect nodes whose `.Content is ICogImage`; path = dotted `.RecordKey` chain. The DTO keeps the **ICogRecord** (not just the bare image) so graphics can be composited.
- `Models/RecordImageRenderer.cs`: renders **image + graphic annotations** (blob boundaries, calipers, fixtures…) by feeding the record to a headless off-screen `CogRecordDisplay` and calling `CreateContentBitmap(CogDisplayContentBitmapConstants.Image, …)`. Falls back to raw `ICogImage.ToBitmap()` if the display render fails. Reason: the raw image and its overlay graphics are stored separately in the record tree; `ToBitmap()` alone omits the annotations.
- API symbols verified against offline KB **and** by reflecting the actual DLLs (zero-hallucination): `CreateLastRunRecord`, `ICogRecord.{RecordKey,Content,SubRecords,Annotation}`, `ICogImage.ToBitmap()`, `Cognex.VisionPro.CogRecordDisplay` (base `CogDisplay`) `.Record`/`.Fit(bool)`, `CogDisplay.CreateContentBitmap(...)`, `CogDisplayContentBitmapConstants.Image`.
- **Caveat:** last-run records only exist *after a tool runs*. Run inside the embedded editor (or via the MCP `vpp_run_tool`) then hit 🔄 Refresh. A freshly loaded VPP shows "no image records" until something runs.

## Key files

| File | What |
|---|---|
| `MainWindow.xaml` | Copilot-style layout (VisionPro Host left, Copilot Panel right). |
| `MainWindow.xaml.cs` | VPP loading, CLI bridge, JSON parsing, UI state management. |

## Companion repo

Backend MCP driver lives in [Cognex-VisionPro-AGI](https://github.com/Yao1yuan/Cognex-VisionPro-AGI) — this repo (`VppEasyBuilder`) is the frontend that drives it.