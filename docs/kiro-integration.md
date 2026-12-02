# Kiro CLI integration

The copilot uses native Windows Kiro CLI V3 instead of Claude Code. Tested with
Kiro CLI 3.8.1. Install Kiro CLI and run `kiro-cli login` as the same Windows user
who runs EasyBuilder. The app uses that CLI's authentication; it has no API-key,
endpoint, or HTTP connection-test UI.

Open **Model** to refresh the models available to your Kiro account, select one,
and save. You can also enter a model ID manually. An empty selection uses Kiro's
default. The next message passes `--model`; existing conversation context is
retained with `--resume-id`. Clearing an explicit model resets the conversation so
the previous session model cannot override the CLI default. **Reset Session** also
starts a fresh conversation.

The executable is resolved from the process, user and machine PATH plus
`%USERPROFILE%/.local/bin`, so an already-running app can find a recently installed
CLI. An explicit path can be set in Model settings. On the development machine
the CLI was found through the user PATH at `D:/kiro/kiro-cli.exe`.

Settings live in `%LOCALAPPDATA%/VppCopilot/config/settings.json`. On first load,
old API endpoint and encrypted API-key fields are removed; the old provider model
is reset because provider IDs need not match Kiro IDs. Driver paths are preserved.
No credentials are read from the previous provider configuration or sent to Kiro.

## MCP and build

Build `../Cognex-VisionPro-AGI/VppDriver/VppDriver.csproj` first using MSBuild with
`Configuration=Debug` and `Platform=x64`, then:

```powershell
dotnet build VppEasyBuilder.csproj -p:Platform=x64
```

The build copies the driver and its runtime DLLs from the sibling AGI repository.
For other layouts, pass `-p:VppDriverOutputDir=<directory>`. Missing driver builds
produce a warning. Keep the existing licensed `license.key` and knowledge database
beside the deployed driver; these are not committed or overwritten by the build.

The generated agent is
`%LOCALAPPDATA%/VppCopilot/workspace/.kiro/agents/vpp-copilot.json`.
It embeds the expert prompt and driver registration, disables inherited MCP/powers,
and exposes only read/search and `@vpro-expert` tools. Kiro starts with
`--require-mcp-startup` so missing MCP startup cannot silently degrade the assistant.
No shell is used to launch the CLI. Prompts are sent as UTF-8 on stdin.

V3 `sessionUpdate` events display assistant text and tool status; `runFinished` and
`runError` distinguish success from authentication, tool startup, and other errors.
Stop terminates the child process tree. Model settings and file/session switching
are disabled during a running request.

## Verification

```powershell
dotnet run --project tests/KiroIntegration/KiroIntegration.csproj
# Optional, after Kiro login:
dotnet run --project tests/KiroIntegration/KiroIntegration.csproj -- --kiro D:/kiro/kiro-cli.exe
python ../Cognex-VisionPro-AGI/VppDriver/smoke_mcp.py bin/x64/Debug/net48/driver/VppDriver.exe
```

The regression harness covers argument escaping, settings migration, model
selection, tool isolation, session IDs, text chunks, final responses and errors.
With `--kiro`, it also validates the generated agent with the installed CLI.
The MCP test checks initialization, notifications, tool discovery and ping without
changing a VPP file.

Development-machine limitations: Kiro reported `Not logged in`, so authenticated
model discovery and a real model-driven VPP edit require login before final manual
acceptance. The CLI's `agent validate` command also requires login and could not
validate the agent on this machine. Desktop automation was denied access to EasyBuilder, so the settings
window was compiled but not visually inspected through desktop automation.

References: [Kiro headless mode](https://kiro.dev/docs/cli/headless/),
[CLI commands](https://kiro.dev/docs/reference/cli-commands/),
[agent configuration](https://kiro.dev/docs/custom-agents/configuration-reference/).
