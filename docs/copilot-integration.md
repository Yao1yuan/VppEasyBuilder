# GitHub Copilot CLI integration

Install GitHub Copilot CLI (tested with 1.0.127) and run `copilot login` as the
Windows user who runs EasyBuilder. For an npm installation in PowerShell,
`copilot.cmd login` works even where PowerShell scripts are disabled. The app
uses the CLI's sign-in; do not put tokens or API keys in the app settings.

Open **Model** to refresh your account's model list, select a model, and save.
The picker uses ACP `initialize` and `session/new`, not an inference request.
You can also enter a model ID manually. An empty selection uses the CLI's
default. The next message passes `--model`; existing conversation context is
retained with `--resume`. Clearing an explicit model resets the conversation so
the previous session model cannot override the CLI default. **Reset Session** also
starts a fresh conversation.

The executable is resolved from the process, user and machine PATH plus
`%USERPROFILE%\.local\bin` and `%APPDATA%\npm`. The app resolves npm's native
platform package directly, without a shell. For an override select `copilot.exe`,
not a `.ps1` or `.cmd` shim.

Settings live in `%LOCALAPPDATA%/VppCopilot/config/settings.json`. On first load,
legacy endpoint, encrypted API-key and Kiro executable fields are removed.
The old provider model is reset. Driver paths are preserved.

## MCP and build

Build `../Cognex-VisionPro-AGI/VppDriver/VppDriver.csproj` first using MSBuild with
`Configuration=Debug` and `Platform=x64`, then:

```powershell
dotnet build VppEasyBuilder.csproj -p:Platform=x64
```

The build copies the driver, `review-tools.json`, `visionpro-expert.md` and its runtime DLLs from the sibling AGI repository.
For other layouts, pass `-p:VppDriverOutputDir=<directory>`. Missing driver builds
produce a warning. Keep the existing licensed `license.key` and knowledge database
beside the deployed driver; these are not committed or overwritten by the build.

The app creates `.github\agents\vpp-copilot.agent.md` and `vpp-mcp.json` under
`%LOCALAPPDATA%\VppCopilot\workspace` before sending a message. The agent profile
uses the desktop template's front matter, the driver's shared expert rules and explicit `vpro-expert/tool` names. The same
operation list drives the MCP server filter and `--allow-tool` permissions.
`--additional-mcp-config` adds this server for the turn, not globally.
File viewing/search is available; direct writes, runs and shell commands are denied.
The driver runs with `--review <selected-vpp> <new-proposal.json>` and only publishes
one proposal per turn. The app reads it after successful CLI completion. Offline
trial approval starts `--stage` separately; its input is the reviewed proposal,
the selected source and a new sibling candidate. Only **Save / Speichern** commits
the verified copy. Opening, watching or refreshing never triggers an acquisition.
Use a trusted working copy; VisionPro may initialize scripts during loading.
Prompts are sent as UTF-8 on stdin. Use only data approved for GitHub Copilot.

The CLI streams JSONL text and tool events. The final `result` carries the
session ID and exit code. Check the MCP status and tool log, not just the reply.
Tool completions are matched by call ID and show elapsed time when a start event
was received. A VisionPro timeout marks the turn as failed even if the CLI exits
successfully. This does not cancel the driver operation or prevent CLI retries.
Stop terminates the child process tree. Model settings and file/session switching
are disabled during a running request.

## Verification

```powershell
dotnet run --project tests\CopilotIntegration\CopilotIntegration.csproj
# Optional local driver check with a trusted sample (no Copilot call):
dotnet run --project tests\CopilotIntegration\CopilotIntegration.csproj -- --load-sample "path\to\sample.vpp"
# Optional, after Copilot login:
dotnet run --project tests\CopilotIntegration\CopilotIntegration.csproj -- --copilot
# Opt-in inference: two small requests using existing account allowance:
dotnet run --project tests\CopilotIntegration\CopilotIntegration.csproj -- --copilot --live
python ../Cognex-VisionPro-AGI/VppDriver/smoke_mcp.py bin/x64/Debug/net48/driver/VppDriver.exe
```

The regression harness covers argument escaping, settings migration, model
selection, tool isolation, session IDs, text chunks, final responses and errors.
With `--copilot`, it lists available models without inference. An optional
`copilot.exe` path may follow `--copilot`. `--live` exposes only `vpp_list_tools`
from the packaged Debug driver, uses synthetic chat content and tests a read-only
MCP call followed by a different-model resume of the same session. It does not
load, modify, or run a VPP project, or change billing/account settings.
`--load-sample` loads a temporary copy with the packaged Debug driver, then
lists tools and checks for a root without running a job. Its 180-second per-request
diagnostic limit is independent of the app's 60-second MCP setting.
The Python MCP test checks initialization, notifications, tool discovery and ping without
changing a VPP file.

For CLI-specific options see `copilot help agents`, `copilot help mcp`,
`copilot help permissions` and `copilot help acp`.
