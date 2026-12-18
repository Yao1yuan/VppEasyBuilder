using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VppEasyBuilder;

namespace VppEasyBuilder
{
    // Each case gets its own workspace, so no case sees another case's profile, proposal or copy.
    public static class AppPaths
    {
        public static string Workspace = "";
        public static string SkillFile => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "skill.md");
        public static string McpConfigFile => Path.Combine(Workspace, "vpp-mcp.json");
        public static void EnsureDirectories() => Directory.CreateDirectory(Workspace);
    }
}

/// <summary>
/// Real-model regression cases (tests/LiveCases/cases.json). Every turn uses quota.
/// Usage: LiveCases.exe [--cli copilot.exe] [--driver VppDriver.exe] [--case id[,id]] [--kb visionpro_all.db] [--model id]
/// </summary>
internal static class Program
{
    private static readonly StringBuilder Report = new();
    private static int failures;

    private static void Line(string text)
    {
        Console.WriteLine(text);
        Report.AppendLine(text);
    }

    private static string? Option(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        string here = AppDomain.CurrentDomain.BaseDirectory;
        string repo = Path.GetFullPath(Path.Combine(here, "..", "..", "..", "..", ".."));
        string cli = CopilotCli.ResolveExecutable(Option(args, "--cli")) ?? throw new FileNotFoundException("copilot.exe; pass --cli");
        string driver = Path.GetFullPath(Option(args, "--driver") ?? Path.Combine(repo, "bin", "x64", "Debug", "net48", "driver", "VppDriver.exe"));
        if (!File.Exists(driver)) throw new FileNotFoundException("Build the app first or pass --driver.", driver);
        // The driver reads VPRO_KB_DB when no database sits beside it; the CLI passes its environment on.
        string? kb = Option(args, "--kb") ?? (File.Exists(Path.Combine(Path.GetDirectoryName(driver)!, "visionpro_all.db")) ? null
            : Path.Combine(Path.GetTempPath(), "vprohelp", "visionpro_all.db"));
        if (kb != null && File.Exists(kb)) Environment.SetEnvironmentVariable("VPRO_KB_DB", kb);
        string model = Option(args, "--model") ?? "";
        var only = Option(args, "--case")?.Split(',');

        var suite = JObject.Parse(File.ReadAllText(Path.Combine(here, "cases.json")));
        string sample = (string)suite["sample"]!;
        if (!File.Exists(sample)) throw new FileNotFoundException("Sample project", sample);
        Line($"LiveCases {DateTime.Now:yyyy-MM-dd HH:mm} · CLI {cli} · driver {driver} · KB {Environment.GetEnvironmentVariable("VPRO_KB_DB") ?? "beside driver"}");

        foreach (JObject testCase in suite["cases"]!.Children<JObject>())
        {
            string id = (string)testCase["id"]!;
            if (only != null && !only.Contains(id)) continue;
            try { RunCase(testCase, cli, driver, sample, model); }
            catch (Exception ex) { failures++; Line($"FAIL {id}: {ex.GetType().Name}: {ex.Message}"); }
        }

        string reportDir = Directory.CreateDirectory(Path.Combine(here, "reports")).FullName;
        string file = Path.Combine(reportDir, $"report-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        File.WriteAllText(file, Report.ToString(), new UTF8Encoding(false));
        Console.WriteLine($"{(failures == 0 ? "ALL PASSED" : failures + " FAILED")} · report: {file}");
        return failures == 0 ? 0 : 1;
    }

    private static void RunCase(JObject testCase, string cli, string driver, string sample, string model)
    {
        string id = (string)testCase["id"]!;
        AppPaths.Workspace = Path.Combine(Path.GetTempPath(), "VppLiveCases", id + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
        AppPaths.EnsureDirectories();
        string copy = Path.Combine(AppPaths.Workspace, "Projekt", Path.GetFileName(sample));
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(sample, copy);
        string revision = ReviewedProposal.Fingerprint(copy);
        string proposal = Path.Combine(AppPaths.Workspace, "proposal.json");
        McpConfig.Write(AppPaths.McpConfigFile, driver, copy, proposal);
        Line($"=== {id} ({testCase["origin"]})");
        using var session = CopilotSession.StartAsync(cli, model, copy, proposal).GetAwaiter().GetResult();
        int number = 0;
        foreach (JObject turn in testCase["turns"]!.Children<JObject>())
            RunTurn(session, id, ++number, turn, copy, proposal);
        Check(ReviewedProposal.Fingerprint(copy) == revision, $"{id}: project file unchanged");
        session.Dispose();
        try { Directory.Delete(AppPaths.Workspace, true); } catch (IOException) { } // VisionPro may still hold a file briefly.
    }

    private static void RunTurn(CopilotSession session, string id, int number, JObject spec, string copy, string proposalFile)
    {
        string prompt = (string)spec["prompt"]!;
        var calls = new List<(string Name, string Input)>();
        var failed = new List<string>();
        var turn = new CopilotTurn();
        string answer = "";
        turn.TextChanged += s => answer = s;
        turn.Log += line => { if (line.StartsWith("[Error]")) failed.Add(line); };
        void OnUpdate(JObject u)
        {
            if ((string?)u["sessionUpdate"] == "tool_call")
                calls.Add((((string?)u["title"] ?? "").Replace(McpConfig.ServerName + "-", ""), u["rawInput"]?.ToString(Formatting.None) ?? ""));
            turn.Accept(u);
        }
        session.Update += OnUpdate;
        session.Event += turn.AcceptEvent;
        var watch = Stopwatch.StartNew();
        try
        {
            var reply = session.PromptAsync($"[Context] Current VPP file: {copy}\n\n[User request] {prompt}");
            if (!reply.Wait(300000)) throw new TimeoutException("Turn did not finish within 5 minutes.");
            turn.Finish(reply.Result);
        }
        finally
        {
            session.Update -= OnUpdate;
            session.Event -= turn.AcceptEvent;
        }

        string tag = $"{id}#{number}";
        Line($"--- {tag}: {watch.Elapsed.TotalSeconds:F0} s, {calls.Count} calls, {failed.Count} failed, model {turn.Models}");
        Line("Q: " + prompt);
        foreach (var call in calls) Line($"  {call.Name} {call.Input}");
        foreach (var error in failed) Line("  " + error);
        Line("A: " + answer.Trim());

        Check(turn.Finished && !turn.Failed, $"{tag}: turn completed");
        int maxCalls = (int?)spec["max_calls"] ?? 20;
        Check(calls.Count <= maxCalls, $"{tag}: at most {maxCalls} tool calls in total ({calls.Count})");
        if (spec["max_project_calls"] != null)
        {
            int project = calls.Count(c => c.Name.StartsWith("vpp_", StringComparison.Ordinal));
            Check(project <= (int)spec["max_project_calls"]!, $"{tag}: at most {spec["max_project_calls"]} project calls ({project})");
        }
        int maxFailed = (int?)spec["max_failed"] ?? 0;
        Check(failed.Count <= maxFailed, $"{tag}: at most {maxFailed} failed tool calls ({failed.Count})");
        foreach (string? name in spec["must_call"]?.Values<string>() ?? Enumerable.Empty<string>())
            Check(calls.Any(c => c.Name == name), $"{tag}: calls {name}");
        foreach (string? name in spec["must_not_call"]?.Values<string>() ?? Enumerable.Empty<string>())
            Check(calls.All(c => c.Name != name), $"{tag}: does not call {name}");
        foreach (string? pattern in spec["answer_all"]?.Values<string>() ?? Enumerable.Empty<string>())
            Check(Regex.IsMatch(answer, pattern!, RegexOptions.IgnoreCase), $"{tag}: answer matches /{pattern}/");

        JObject? published = File.Exists(proposalFile) ? JObject.Parse(File.ReadAllText(proposalFile)) : null;
        File.Delete(proposalFile); // As the app does after every turn.
        if (spec.ContainsKey("proposal"))
        {
            if (spec["proposal"]!.Type == JTokenType.Null) Check(published == null, $"{tag}: no proposal published");
            else
            {
                var expected = (JObject)spec["proposal"]!;
                Check(published != null, $"{tag}: one proposal published");
                Check((string?)published!["kind"] == (string?)expected["kind"] && (string?)published["tool_name"] == (string?)expected["tool_name"],
                    $"{tag}: proposal is {expected["kind"]} on {expected["tool_name"]} ({published["kind"]} on {published["tool_name"]})");
                foreach (var field in ((JObject)expected["request"]!).Properties())
                    Check(JToken.DeepEquals(Normalize(published["request"]?[field.Name]), Normalize(field.Value)),
                        $"{tag}: proposal {field.Name} = {field.Value.ToString(Formatting.None)} ({published["request"]?[field.Name]?.ToString(Formatting.None)})");
                // The proposal must also be accepted by the app's review class.
                using var review = new ReviewedProposal(copy, ReviewedProposal.Fingerprint(copy), published);
                Line("  summary: " + review.Summary().Replace("\n", " | "));
            }
        }
    }

    // 800 and 800.0 are the same proposal.
    private static JToken? Normalize(JToken? value) =>
        value?.Type == JTokenType.Integer ? new JValue((double)value) : value;

    private static void Check(bool ok, string name)
    {
        if (!ok) failures++;
        Line((ok ? "PASS " : "FAIL ") + name);
    }
}
