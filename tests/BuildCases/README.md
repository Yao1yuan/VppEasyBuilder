# Build cases

Can a model build a VisionPro application from scratch through the driver's direct-edit
MCP tools? Each case takes a QuickBuild sample from VisionPro 9.6, describes only the goal,
starts from an empty ToolBlock and scores the result on the sample's whole image database.
A build is a real Copilot session in direct-edit mode and uses quota (100–250 tool calls,
3–10 minutes per case on 2026-12-18).

```powershell
python build_case.py <case> --cli <copilot.exe> --driver <Cognex-VisionPro-AGI>\VppDriver\bin\x64\Release\VppDriver.exe [--kb visionpro_all.db] [--model id]
python build_case.py <case> --evaluate <workspace>     # score an earlier build, no model call
```

| Case | Sample | Images | Goal |
|---|---|---|---|
| `pads` | Caliper_Counter_Demo_Job | Caliper_Counter_Demo.idb (5) | count cosmetic pads in a stack |
| `pmblob` | PMAlignFixturingBlobRegionAndResults_Job | pmSample.idb (4) | locate a part, find its three dark features in part space |
| `holes` | Count holes using ToolBlocks_Job_9000 | Fixture_Measurement_Demo.idb (6) | locate a bracket, count small and large holes |

Each run creates a workspace under `%TEMP%\VppBuildCases` with the start project
(`make_start.ps1`: ToolBlock `Task`, one `InputImage` input holding image 0, PNG copies in
`images\`), a `vpp-builder` agent profile (driver skill plus a pre-approval for edits and
runs on this copy), the MCP configuration and the ACP log. `evaluate.ps1` runs `Task` on every
image; `report.txt` and `stats.json` hold calls, failures, model, structure and score.

`cases.json` stores two references per image. `expected` is what the images show; `sample_outputs`
is what the original job reports. They differ for `holes`: the sample counts 4/4/2/3/3/4, the
images show 4/3/2/4/4/3 (one ear outside the image in images 1 and 5, both small holes visible
in 3 and 4). `pads` uses the sample's counts.

First run (GPT-6 Luna via auto, before `vpp_run_series` and the edit-tool fixes):

| Case | Correct | Sample correct | Notes |
|---|---|---|---|
| `pads` | 2/5 | 5/5 (reference) | script counted intensity peaks instead of using Caliper; verified on image 0 only |
| `pmblob` | 4/4 | 4/4 | PMAlign + Fixture + Blob like the sample; largest area 3–5 % below the sample |
| `holes` | 3/6 | 2/6 | PMAlign + Fixture + 2 Blob; rejected a hole near the image edge |
