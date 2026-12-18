# Live cases

Real-model regression cases for the desktop review profile. Every turn is a
real Copilot request and uses quota (the full suite is 7 turns, about 5 minutes).

```powershell
dotnet build ..\..\VppEasyBuilder.csproj -c Debug -p:Platform=x64   # deploys the driver to bin\x64\Debug\net48\driver
dotnet build LiveCases.csproj -c Release
.\bin\Release\net48\LiveCases.exe --cli <copilot.exe> [--case id[,id]] [--model id] [--driver VppDriver.exe] [--kb visionpro_all.db]
```

Each case gets a fresh workspace with the generated agent profile, the MCP
configuration and a copy of the QuickBuild "Count holes using ToolBlocks" sample,
then runs its turns in one long-lived ACP session, as the app does. Without a
`visionpro_all.db` beside the driver, `VPRO_KB_DB` points to `%TEMP%\vprohelp\visionpro_all.db`.

`cases.json` checks facts that do not depend on wording:

| Field | Check |
|---|---|
| `max_project_calls` | `vpp_*` calls in the turn (Help lookups are evidence and not limited here) |
| `max_calls` | all tool calls, default 20 |
| `max_failed` | failed tool calls, default 0 |
| `must_call` / `must_not_call` | tool names without the server prefix |
| `answer_all` | case-insensitive .NET regexes the answer must match |
| `proposal` | `null` for none, or `kind`, `tool_name` and `request` fields; the proposal must also load in `ReviewedProposal` |

Every case also checks that the turn completed and the project file is unchanged.
A report with all calls and answers goes to `bin\Release\net48\reports\`. Models
vary between runs (the account offers `auto` only); treat a single failure as a
prompt to read the report, not as proof of a regression.
