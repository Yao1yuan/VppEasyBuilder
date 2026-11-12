# VppEasyBuilder — VisionPro Copilot

**An AI copilot for Cognex VisionPro.** Open a `.vpp`, then inspect, debug, build and tune the vision pipeline by chatting with an AI agent. You don't have to click through QuickBuild menus, hunt for property pages or write ToolBlock scripts by hand.

It's built for vision engineers who already know VisionPro and want a much faster development loop.

```
┌──────────────────────┐  stdio   ┌──────────────────┐  MCP   ┌──────────────────┐  SDK   ┌──────────────┐
│    VppEasyBuilder    │ ───────▶ │  claude -p       │ ─────▶ │  VppDriver.exe   │ ─────▶ │  .vpp file   │
│ (WPF UI + VPP host)  │ ◀─────── │  (agent runtime) │ ◀───── │  (MCP server)    │ ◀───── │  (VisionPro) │
└──────────────────────┘ stream-  └──────────────────┘        └──────────────────┘        └──────────────┘
          ▲               json                                                                    │
          └──────────────────────── file watcher reloads the .vpp after the agent saves ──────────┘
```

This repo is the **desktop frontend**. The MCP backend (`VppDriver`) and the offline VisionPro knowledge base are in the companion repo **[Cognex-VisionPro-AGI](https://github.com/Yao1yuan/Cognex-VisionPro-AGI)**.

---

## Features

- **Embedded VisionPro editor.** The `.vpp` (ToolGroup, ToolBlock or a full QuickBuild `CogJobManager` project) is shown in the native Cognex editor inside the app window.
- **Chat-centric copilot panel.** It works like Cursor or GitHub Copilot: requests go to a headless `claude -p` session, and the reply streams back live with Markdown rendering, tool-call traces and an elapsed timer.
- **Context-aware.** The agent always knows which `.vpp` is loaded. Each conversation continues with `--resume`. **🧹 Reset** starts a new session.
- **Live hot-reload.** When the agent saves changes through the MCP driver, a file watcher reloads the `.vpp` in the editor.
- **Record Browser (multimodal).** The app walks the `ICogRecord` run-record tree and lists every image record. It renders the image **with its graphic overlays** (blob boundaries, caliper edges, fixtures, …) and exports a PNG. **📤 Send to AI** passes that PNG to the agent so it sees what VisionPro sees.
- **Zero-hallucination agent skill.** A bundled system prompt (`assets/skills/visionpro-expert/skill.md`) requires the agent to check property paths with `vpp_get_property` and API symbols in the offline KB (`kb_search` / `kb_open`) before using them. It also has to stop for your approval before any destructive change.
- **Locked-down tool surface.** Only the VisionPro MCP tools plus `Read`/`Glob`/`Grep` are allowed. `Bash`, `PowerShell`, `WebFetch` and `WebSearch` are explicitly denied.
- **Flexible AI backend.** You can use your Claude subscription, an Anthropic API key, or any Anthropic-compatible endpoint (see [AI backend](#ai-backend)).

### MCP tools available to the agent

| Area | Tools |
|---|---|
| File & discovery | `vpp_load_file`, `vpp_list_tools` |
| Inspection | `vpp_get_property`, `vpp_extract_script` |
| Modification | `vpp_set_property`, `vpp_inject_script`, `vpp_create_script` |
| Construction | `vpp_add_tool`, `vpp_add_terminal`, `vpp_add_binding`, `vpp_add_item` |
| Execution | `vpp_run_tool`, `vpp_invoke_method` |
| Cleanup | `vpp_remove_tool`, `vpp_remove_binding` |
| Offline knowledge base | `kb_search`, `kb_open` |

The server name and the `--allowedTools` whitelist are both generated from `Models/McpConfig.cs`, so they cannot drift apart.

---

## Requirements

| Item | Requirement |
|---|---|
| OS | Windows 10 / 11, x64 |
| Runtime | .NET Framework 4.8 |
| Cognex VisionPro | Installed at `C:\Program Files\Cognex\VisionPro`, with a valid license / dongle |
| AI runtime | [Claude Code CLI](https://docs.claude.com/en/docs/claude-code) (`claude`) on `PATH` |
| MCP driver | `VppDriver.exe` from [Cognex-VisionPro-AGI](https://github.com/Yao1yuan/Cognex-VisionPro-AGI) |
| Build | Visual Studio 2022 or the .NET SDK (SDK-style project targeting `net48`) |

---

## Build

```powershell
git clone https://github.com/Yao1yuan/VppEasyBuilder.git
cd VppEasyBuilder
dotnet build -c Debug -p:Platform=x64
```

- The Cognex assemblies are referenced from `C:\Program Files\Cognex\VisionPro\ReferencedAssemblies\` and are not copied to the output. VisionPro must be installed on the build machine.
- **Bundling the driver:** if the driver repo is checked out as a sibling folder `..\VppDriver` and has been built for the same configuration/platform, a post-build step copies `VppDriver.exe` into `bin\...\driver\`. Otherwise, point the app at the driver in **Settings → Driver path**.
- The agent skill `assets/skills/visionpro-expert/skill.md` is copied next to the exe automatically. Without it the agent runs with no VisionPro system prompt.

Expected folder layout for a full local build:

```
VisionPro_Automation_Suite/
├── VppEasyBuilder/   ← this repo
└── VppDriver/        ← MCP driver (Cognex-VisionPro-AGI)
```

---

## Usage

1. Install the Claude Code CLI and sign in (`claude login`), or configure an API backend (see below).
2. Launch `VppEasyBuilder.exe`.
3. Click **📂 Open VPP…** and pick a `.vpp` file.
4. Type a request in the copilot panel and press **Enter**, or click **Send 🚀**. For example:
   - *"Explain what this pipeline does."*
   - *"Check the data bindings in StripDefectBlock."*
   - *"Add a CogCaliperTool to StripDefectBlock and bind its InputImage to the BlobTool's output image."*
5. To let the agent see an image: run the job in the editor, click **🔄 Refresh** in the Record Browser, pick a record, then click **📤 Send to AI**.

> Run records only exist **after a tool has run**. A freshly loaded `.vpp` shows "no image records" until something runs, either in the editor or through `vpp_run_tool`.

Only one instance runs at a time, so two windows never watch and reload the same `.vpp`.

---

## AI backend

The app starts `claude -p --output-format=stream-json` with the workspace `%LOCALAPPDATA%\VppCopilot\workspace` as the working directory. There are two modes:

| Mode | How it authenticates |
|---|---|
| **Native Claude subscription** | Uses your `claude login` session. All `ANTHROPIC_*` environment variables are removed from the child process, so nothing is billed to an API key. |
| **BYOK (bring your own key)** | **⚙ Settings** sets the Base URL, API key and model. They are passed as `ANTHROPIC_BASE_URL` / `ANTHROPIC_API_KEY` / `ANTHROPIC_MODEL`. Leave Base URL empty for the official Anthropic API. You can also point it at any Anthropic-compatible gateway, such as the native endpoints of Kimi, DeepSeek or GLM, or a [claude-code-router](https://github.com/musistudio/claude-code-router) bridge for OpenAI-style models. **Test Connection** checks the endpoint. |

The mode is currently chosen at compile time by `NativeClaudeTestMode` in `MainWindow.xaml.cs` (`true` = subscription, `false` = BYOK).

The API key is **never stored in plain text**. It is encrypted with Windows DPAPI for the current user.

---

## Runtime data

All writable data lives under `%LOCALAPPDATA%\VppCopilot\`, so the app also runs from `Program Files` as a standard user:

| Path | Contents |
|---|---|
| `config\settings.json` | BYOK settings (API key DPAPI-encrypted) |
| `workspace\` | Working directory of the `claude` session |
| `workspace\.mcp.json` | Generated MCP server registration (rewritten on every start) |
| `workspace\.vpp_exports\` | Record PNGs exported for the agent |

---

## Project layout

```
VppEasyBuilder/
├── App.xaml(.cs)                 # Startup, single-instance guard
├── MainWindow.xaml(.cs)          # VisionPro host, copilot chat, claude process bridge
├── SettingsWindow.xaml(.cs)      # BYOK settings dialog
├── Models/
│   ├── AppPaths.cs               # All filesystem locations (install dir, %LOCALAPPDATA%)
│   ├── AppSettings.cs            # Settings persistence + DPAPI encryption
│   ├── McpConfig.cs              # MCP server name, tool whitelist/denylist, .mcp.json writer
│   ├── ApiConnectionTester.cs    # "Test Connection" probe
│   ├── CognexDisplayPrewarmer.cs # Warms up Cognex display controls at startup
│   ├── MarkdownRenderer.cs       # Renders agent replies in the chat panel
│   ├── RecordImageCollector.cs   # Walks the ICogRecord tree for image records
│   └── RecordImageRenderer.cs    # Image + graphic overlay rendering to PNG
├── assets/skills/visionpro-expert/skill.md   # Agent system prompt
└── STATUS.md                     # Development status & roadmap
```

See [STATUS.md](STATUS.md) for development progress and the roadmap.

---

## Disclaimer

This is an independent project. It is not affiliated with or endorsed by Cognex Corporation. *Cognex* and *VisionPro* are trademarks of Cognex Corporation. Using VisionPro requires a valid Cognex license.
