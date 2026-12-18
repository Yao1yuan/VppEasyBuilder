# GitHub Copilot CLI integration

Install GitHub Copilot CLI (tested with 1.0.128) and run `copilot login` as the
Windows user who runs EasyBuilder. For an npm installation in PowerShell,
`copilot.cmd login` works even where PowerShell scripts are disabled. The app
uses the CLI's sign-in; do not put tokens or API keys in the app settings.

Open **Model** to refresh your account's model list, select a model, and save.
The picker uses ACP `initialize` and `session/new`, not an inference request.
You can also enter a model ID manually. An empty selection uses the CLI's
default. The next message switches the open session with ACP
`session/set_config_option`, so the conversation context is kept. Clearing an
explicit model resets the conversation so the previous session model cannot
override the CLI default. **Reset Session** also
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
produce a warning. Keep the knowledge database beside the deployed driver; it is
not committed or overwritten by the build.

The app creates `.github\agents\vpp-copilot.agent.md` and `vpp-mcp.json` under
`%LOCALAPPDATA%\VppCopilot\workspace` before starting a session. The agent profile
uses the desktop template's front matter, the driver's shared expert rules and explicit `vpro-expert/tool` names. The same
operation list drives the MCP server filter and `--allow-tool` permissions.
`--additional-mcp-config` adds this server for the CLI process, not globally.
File viewing/search is available; direct writes, runs and shell commands are denied.
The driver runs with `--review <selected-vpp> <proposal.json>` for the whole session
and only publishes one proposal per turn. The app reads and deletes it after each
successful turn. Offline
trial approval starts `--stage` separately; its input is the reviewed proposal,
the selected source and a new sibling candidate. Only **Save / Speichern** commits
the verified copy. Opening, watching or refreshing never triggers an acquisition.
Use a trusted working copy; VisionPro may initialize scripts during loading.
Prompts are sent as UTF-8 ACP messages on stdin. Use only data approved for GitHub Copilot.

## Long-lived session

The app runs one `copilot --acp` process per conversation (`Models/CopilotSession.cs`).
`session/new` must report `agent = vpp-copilot`, otherwise the session is refused.
Copilot starts the driver once for the session, so the project is loaded on the
first VisionPro operation and later messages reuse it. Every message is a
`session/prompt`. Permission requests are refused; the allowed operations never ask.
Resetting, opening another VPP, saving, undoing, an external file change, a driver
timeout or closing the app ends the CLI, which ends the driver. A change during a
running turn takes effect when the turn ends. The CLI does not report a driver that
fails to start; the first VisionPro tool call then fails in the tool log.

`Models/CopilotTurn.cs` reads ACP `session/update` for one prompt: `agent_message_chunk`
(grouped by `messageId`), `tool_call` and `tool_call_update`. The `session/prompt`
reply carries the stop reason. Check the tool log, not just the reply.
The app subscribes to the Copilot `assistant.usage` event at `initialize` and shows
the answering model after each turn (e.g. `Model: MAI Code 2 Flash (auto)`), since
`auto` does not reveal it otherwise.
Tool completions are matched by call ID and show elapsed time when a start event
was received. A VisionPro timeout marks the turn as failed even if the CLI exits
successfully, and the session is replaced before the next message. Stop sends
`session/cancel`; if the turn has not ended after 10 s, the app ends the CLI and
driver process tree. Model settings and file/session switching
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
dotnet run --project ../Cognex-VisionPro-AGI/tests/BlobArea/BlobArea.csproj
```

The regression harness covers argument escaping, settings migration, model
selection, tool isolation, ACP arguments, ACP text chunks, stop reasons and tool errors.
With `--copilot`, it lists available models without inference. An optional
`copilot.exe` path may follow `--copilot`. `--live` exposes only `vpp_list_tools`
from the packaged Debug driver on a temporary copy of a sample project (`--sample <vpp>`,
default: the QuickBuild "Count holes" sample). It sends two messages in one session and
checks the context, that both use the same driver process and that closing the session
ends it. With `--models a,b` the second message runs on the second model. It does not
modify or run a VPP project, or change billing/account settings.
`--load-sample` loads a temporary copy with the packaged Debug driver, lists tools and
checks for a root without running a job. If the project has a PMAlign tool, it also
plans `pmalign_accept` 0.7 and stages it through `ReviewedProposal` on an offline copy.
Its 180-second per-request diagnostic limit is independent of the app's 60-second MCP setting.
The driver tests (`tests/BlobArea`) cover the review kinds, `vpp_inspect`, property paths
and knowledge-base queries on synthetic projects and the QuickBuild sample.
`tests/LiveCases` runs real-model regression cases; see its README.

For CLI-specific options see `copilot help agents`, `copilot help mcp`,
`copilot help permissions` and `copilot help acp`.
