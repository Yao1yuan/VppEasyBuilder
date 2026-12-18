using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VppEasyBuilder;

namespace VppEasyBuilder
{
    // Test-only paths keep migration and config tests away from the user's saved settings.
    public static class AppPaths
    {
        public static string Workspace = Path.Combine(Path.GetTempPath(), "Vpp Copilot Tests-" + Guid.NewGuid());
        public static string SettingsFile => Path.Combine(Workspace, "settings.json");
        public static string SkillFile => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "skill.md");
        public static string McpConfigFile => Path.Combine(Workspace, "vpp-mcp.json");
        public static void EnsureDirectories() => Directory.CreateDirectory(Workspace);
    }
}

class Program
{
    static int checks;
    static void CheckLoad(string sample)
    {
        string driver = Path.GetFullPath(Path.Combine("bin", "x64", "Debug", "net48", "driver", "VppDriver.exe"));
        string copy = Path.Combine(AppPaths.Workspace, "sample.vpp");
        File.Copy(sample, copy);
        using var p = new Process { StartInfo = CopilotCli.StartInfo(driver, "") };
        p.Start();
        var errors = p.StandardError.ReadToEndAsync();
        try
        {
            using var input = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
            JObject Request(int id, string method, object parameters)
            {
                var watch = Stopwatch.StartNew();
                input.WriteLine(JsonConvert.SerializeObject(new { jsonrpc = "2.0", id, method, @params = parameters }));
                var response = p.StandardOutput.ReadLineAsync();
                if (!response.Wait(180000)) throw new TimeoutException($"No reply for {method} (id={id})");
                var message = JObject.Parse(response.Result ?? throw new EndOfStreamException());
                Check((int?)message["id"] == id && message["error"] == null && (bool?)message["result"]?["isError"] != true,
                    $"{method} id={id} returned in {watch.Elapsed.TotalSeconds:F1}s");
                return (JObject)message["result"]!;
            }
            Request(1, "initialize", new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "load-test", version = "1" } });
            input.WriteLine("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
            Request(2, "tools/call", new { name = "vpp_load_file", arguments = new { file_path = copy } });
            var list = Request(3, "tools/call", new { name = "vpp_list_tools", arguments = new { } });
            var tools = JArray.Parse((string)list["content"]![0]!["text"]!);
            Check(tools.Any(t => (bool?)t["is_root"] == true), "loaded project has a root");
            var snapshot = Request(4, "tools/call", new { name = "vpp_snapshot", arguments = new { } });
            var graph = JObject.Parse((string)snapshot["content"]![0]!["text"]!);
            Check((string?)graph["revision"] == ReviewedProposal.Fingerprint(copy)
                && graph["nodes"]!.Count() == tools.Count && tools.Select(t => (string?)t["id"]).Distinct().Count() == tools.Count,
                "snapshot has one scoped ID per node and the selected file revision");
            var pm = graph["nodes"]!.FirstOrDefault(n => ((string?)n["type"])?.EndsWith(".CogPMAlignTool") == true);
            if (pm != null)
            {
                // The real driver plans and stages a PMAlign threshold through the app's review class.
                var planned = Request(5, "tools/call", new { name = "vpp_plan_change", arguments = new { revision = (string?)graph["revision"], tool_id = (string?)pm["id"], kind = "pmalign_accept", value = 0.7 } });
                var proposal = JObject.Parse((string)planned["content"]![0]!["text"]!);
                using var review = new ReviewedProposal(copy, (string)graph["revision"]!, proposal);
                Console.WriteLine(review.Summary());
                review.StageAsync(driver).GetAwaiter().GetResult();
                string results = review.Results();
                Console.WriteLine(results);
                Check(review.Staged && results.Contains("matches, score") && File.Exists(review.EvidenceFile())
                    && ReviewedProposal.Fingerprint(copy) == (string?)graph["revision"],
                    "real driver stages a PMAlign accept threshold; the app reads the trial and the original is unchanged");
            }
            input.Close();
            Check(p.WaitForExit(10000) && p.ExitCode == 0, "driver exits cleanly");
        }
        finally
        {
            if (!p.HasExited) { p.Kill(); p.WaitForExit(); }
            foreach (string line in errors.Result.Split('\n').Where(l => l.StartsWith("[Load]"))) Console.WriteLine(line);
        }
    }
    // One prompt on a long-lived session through the production ACP client and turn reader.
    static (string Text, string Log) RunTurn(CopilotSession session, string prompt)
    {
        var turn = new CopilotTurn();
        string text = "", log = "";
        turn.TextChanged += value => text = value;
        turn.Log += line => { log += line + Environment.NewLine; Console.WriteLine(line); };
        session.Update += turn.Accept;
        session.Event += turn.AcceptEvent;
        try
        {
            var reply = session.PromptAsync(prompt);
            if (!reply.Wait(240000)) throw new TimeoutException("Authenticated Copilot turn timed out");
            turn.Finish(reply.Result);
        }
        finally
        {
            session.Update -= turn.Accept;
            session.Event -= turn.AcceptEvent;
        }
        Console.WriteLine("Copilot model=" + session.Model + "; answered by " + turn.Models + "; text=" + text);
        Check(turn.Finished && !turn.Failed && !log.Contains("[Error]"), "authenticated turn completes through production ACP reader without tool failures");
        Check(turn.Models.Length > 0, "the answering model is reported");
        return (text, log);
    }
    static int[] DriverIds() => Process.GetProcessesByName("VppDriver").Select(p => p.Id).OrderBy(i => i).ToArray();
    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception("FAIL: " + name);
        checks++;
        Console.WriteLine("PASS: " + name);
    }

    static void CheckReview()
    {
        string project = Path.Combine(AppPaths.Workspace, "Prüfung.vpp");
        string stage = Path.Combine(AppPaths.Workspace, "candidate.vpp");
        File.WriteAllText(project, "original");
        File.WriteAllText(stage, "trial");
        string revision = ReviewedProposal.Fingerprint(project);
        string next = ReviewedProposal.Fingerprint(stage);
        var plan = JObject.Parse(@"{kind:'blob_area',tool_name:'Fleck',request:{tool_id:'@root',selected_space:'@',comparison:'gt',minimum_area:50.5},
            before:{area_measures:[]},after:{minimum_area:50.5,high:100.0},affected_bindings:[]}");
        plan["request"]!["revision"] = revision;
        using var change = new ReviewedProposal(project, revision, plan);
        var language = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("de-DE");
            Check(change.Summary().Contains("Fläche > 50,5"), "German decimal comma and strict comparison");
            var german = new CopilotTurn();
            string log = "";
            german.Log += s => log += s;
            german.Accept(JObject.Parse("{sessionUpdate:'tool_call_update',toolCallId:'x',title:'vpp_snapshot',status:'completed'}"));
            Check(log.Contains("vpp_snapshot: abgeschlossen"), "German UI retains the exact tool ID");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Check(change.Summary().Contains("Area > 50.5"), "English decimal point and strict comparison");
        }
        finally { CultureInfo.CurrentUICulture = language; }
        var setting = JObject.Parse(@"{kind:'pmalign_accept',tool_name:'Finder',request:{tool_id:'@root:t0',kind:'pmalign_accept',value:0.7},
            before:{path:'RunParams.AcceptThreshold',value:0.5,context:{run_algorithm:'BestTrained',coarse_accept_enabled:false}},
            after:{path:'RunParams.AcceptThreshold',value:0.7},affected_bindings:[{destination_id:'@root:t1',destination_path:'RunParams.UnfixturedFromFixturedTransform'}]}");
        setting["request"]!["revision"] = revision;
        using (var accept = new ReviewedProposal(project, revision, setting))
        {
            var ui = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("de-DE");
                string text = accept.Summary();
                Check(text.Contains("RunParams.AcceptThreshold: 0,5 → 0,7") && text.Contains("run_algorithm: BestTrained")
                    && text.Contains("@root:t1.RunParams.UnfixturedFromFixturedTransform") && accept.TrialScope.Contains("PMAlign"),
                    "setting proposal summary shows path, old and new value, conditions and downstream bindings");
            }
            finally { CultureInfo.CurrentUICulture = ui; }
        }
        var mismatch = (JObject)setting.DeepClone();
        mismatch["after"]!["path"] = "RunParams.ContrastThreshold";
        bool refused = false;
        try { new ReviewedProposal(project, revision, mismatch).Dispose(); } catch (InvalidDataException) { refused = true; }
        Check(refused, "a proposal whose new value targets another setting is rejected");
        bool blocked = false;
        try { change.Commit(); } catch (InvalidOperationException) { blocked = true; }
        Check(blocked && File.ReadAllText(project) == "original", "proposal alone cannot commit");
        File.WriteAllText(project, "other editor");
        blocked = false;
        try { ReviewedProposal.Replace(project, revision, stage, next); } catch (IOException) { blocked = true; }
        Check(blocked && File.ReadAllText(project) == "other editor", "a stale review cannot overwrite another editor");
        File.WriteAllText(project, "original");
        var undo = ReviewedProposal.Replace(project, revision, stage, next);
        Check(File.ReadAllText(project) == "trial" && File.ReadAllText(undo.Backup) == "original", "atomic replacement preserves original");
        File.WriteAllText(project, "subsequent edit");
        blocked = false;
        try { undo.Restore(project); } catch (IOException) { blocked = true; }
        Check(blocked && File.ReadAllText(project) == "subsequent edit", "undo rejects stale revisions");
        File.WriteAllText(project, "trial");
        undo.Restore(project);
        Check(ReviewedProposal.Fingerprint(project) == revision, "undo restores original bytes");
    }
    static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "echo")
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.Write(JsonConvert.SerializeObject(args.Skip(1)));
            return 0;
        }
        if (args.FirstOrDefault() == "stdin-bytes")
        {
            using var raw = new MemoryStream();
            Console.OpenStandardInput().CopyTo(raw);
            Console.Write(BitConverter.ToString(raw.ToArray().Take(3).ToArray()));
            return 0;
        }
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            AppPaths.EnsureDirectories();
            if (args.FirstOrDefault() == "--load-sample")
            {
                CheckLoad(args[1]);
                return 0;
            }
            string[] tricky = { "", "中文 model", "a\"b", @"C:\path with spaces\", "& calc | > %PATH%" };
            using (var p = Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName,
                "echo " + string.Join(" ", tricky.Select(CopilotCli.Quote)))
                { UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8, CreateNoWindow = true }))
            {
                var actual = JArray.Parse(p.StandardOutput.ReadToEnd()).Values<string>().ToArray();
                p.WaitForExit();
                Check(actual.SequenceEqual(tricky), "Windows argument quoting round trip, including Unicode and shell metacharacters");
            }
            using (var p = new Process { StartInfo = CopilotCli.StartInfo(Process.GetCurrentProcess().MainModule.FileName, "stdin-bytes") })
            {
                p.Start();
                using (var writer = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false))) writer.Write("{}\n");
                string first = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                Check(first == "7B-7D-0A", $"child stdin starts with the first JSON byte, no UTF-8 BOM (console code page {Console.InputEncoding.CodePage}, got {first})");
            }
            Check(CopilotCli.ParseModels(JObject.Parse("{models:{availableModels:[{modelId:'a'},{modelId:'a'},{modelId:'b'}]}}")).SequenceEqual(new[] {"a","b"}), "ACP catalog and deduplication");
            Check(CopilotCli.ParseModels(JObject.Parse("{configOptions:[{id:'model',options:[{value:'auto'}]}]}")).Single() == "auto", "ACP config options");
            bool invalid = false;
            try { CopilotCli.ParseModels(new JObject()); } catch (InvalidOperationException) { invalid = true; }
            Check(invalid, "unknown model schema fails explicitly");
            File.WriteAllText(AppPaths.SettingsFile, "{\"BaseUrl\":\"old\",\"ApiKeyEncrypted\":\"secret\",\"Model\":\"old-provider-model\",\"DriverPath\":\"driver.exe\"}");
            var settings = AppSettings.Load();
            Check(settings.Model == "" && settings.DriverPath == "driver.exe", "legacy settings migration");
            Check(!File.ReadAllText(AppPaths.SettingsFile).Contains("secret") && !File.ReadAllText(AppPaths.SettingsFile).Contains("BaseUrl"), "legacy credential fields removed");
            using (var locked = new FileStream(AppPaths.SettingsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(AppSettings.Load().LoadWarning != null, "locked settings do not prevent startup");
            File.WriteAllText(AppPaths.SettingsFile, "{\"BaseUrl\":\"old\",\"DriverPath\":\"preserved.exe\"}");
            File.SetAttributes(AppPaths.SettingsFile, FileAttributes.ReadOnly);
            try
            {
                var readOnly = AppSettings.Load();
                Check(readOnly.DriverPath == "preserved.exe" && readOnly.LoadWarning != null, "read-only migration preserves settings and reports warning");
            }
            finally { File.SetAttributes(AppPaths.SettingsFile, FileAttributes.Normal); }
            File.WriteAllText(AppPaths.SettingsFile, "{\"KiroPath\":\"kiro-cli.exe\",\"Model\":\"old\",\"DriverPath\":\"driver.exe\"}");
            settings = AppSettings.Load();
            Check(settings.Model == "" && settings.CopilotPath == "" && settings.DriverPath == "driver.exe"
                && !File.ReadAllText(AppPaths.SettingsFile).Contains("KiroPath"), "migrate Kiro without its model or executable");
            settings.Model = "model-b"; settings.Save();
            Check(AppSettings.Load().Model == "model-b", "model selection persists");
            CheckReview();
            string config = AppPaths.McpConfigFile;
            string driverDir = Directory.CreateDirectory(Path.Combine(AppPaths.Workspace, "driver folder")).FullName;
            string testDriver = Path.Combine(driverDir, "VppDriver.exe");
            string testProject = Path.Combine(AppPaths.Workspace, "sample.vpp");
            string proposal = Path.Combine(AppPaths.Workspace, "proposal.json");
            string manifest = Path.Combine(driverDir, "review-tools.json");
            File.WriteAllText(Path.Combine(driverDir, "visionpro-expert.md"), "---\nname: test\n---\nShared review rules");
            File.WriteAllText(manifest, "[\"vpp_invoke_method\"]");
            bool rejected = false;
            try { McpConfig.Write(config, testDriver, testProject, proposal); } catch (InvalidDataException) { rejected = true; }
            Check(rejected, "never grant direct method invocation in review mode");
            File.WriteAllText(manifest, JsonConvert.SerializeObject(new[] { "vpp_load_file", "vpp_list_tools", "vpp_snapshot",
                "vpp_inspect", "vpp_get_property", "vpp_extract_script", "vpp_plan_change", "kb_search", "kb_open", "kb_resolve", "kb_members" }));
            McpConfig.Write(config, testDriver, testProject, proposal);
            var agent = JObject.Parse(File.ReadAllText(config));
            Check(agent["mcpServers"]?[McpConfig.ServerName]?["command"]?.ToString() == testDriver, "MCP executable preserved");
            Check(agent["mcpServers"]![McpConfig.ServerName]!["args"]!.Values<string>().SequenceEqual(new[] { "--review", testProject, proposal }),
                "driver is pinned to this project and a proposal file");
            string profile = Path.Combine(AppPaths.Workspace, ".github", "agents", McpConfig.AgentName + ".agent.md");
            Check(File.ReadAllText(profile).Contains("Shared review rules") && !McpConfig.ToolPermissions.Contains("vpp_set_property"),
                "host profile uses the driver skill without raw write permissions");
            string header = string.Join("\n", File.ReadLines(profile).Skip(1).TakeWhile(l => l != "---"));
            var exposed = JArray.Parse(header.Split('\n').Single(l => l.StartsWith("tools: ")).Substring(7)).Values<string>();
            var registered = agent["mcpServers"]![McpConfig.ServerName]!["tools"]!.Values<string>();
            Check(!registered.Contains("*") && exposed.SequenceEqual(new[] {"view", "glob", "grep"}
                .Concat(registered.Select(t => McpConfig.ServerName + "/" + t))) && header.Contains("strict-tools-list: true"), "profile is restricted to file readers and known VisionPro operations");
            if (args.Length >= 1 && args[0] == "--copilot")
            {
                string cli = CopilotCli.ResolveExecutable(args.Skip(1).FirstOrDefault(a => a.EndsWith(".exe"))) ?? throw new FileNotFoundException("copilot.exe");
                var liveModels = CopilotCli.ListModelsAsync(cli).GetAwaiter().GetResult();
                Check(liveModels.Count > 0, "real model list uses production parser");
                int ask = Array.IndexOf(args, "--ask");
                if (ask >= 0 && ask + 1 < args.Length)
                {
                    // One real question with the shipped profile and full tool list on a copy of a
                    // sample project, the same prompt prefix as the app. Read-only review mode.
                    string driver = Path.GetFullPath(Path.Combine("bin", "x64", "Debug", "net48", "driver", "VppDriver.exe"));
                    int sampleArg = Array.IndexOf(args, "--sample");
                    string sample = sampleArg >= 0 && sampleArg + 1 < args.Length ? args[sampleArg + 1]
                        : @"C:\Program Files\Cognex\VisionPro\Samples\QuickBuild\Count holes using ToolBlocks_Job_9000.vpp";
                    string copy = Path.Combine(AppPaths.Workspace, Path.GetFileName(sample));
                    File.Copy(sample, copy, true);
                    McpConfig.Write(config, driver, copy, proposal);
                    using var session = CopilotSession.StartAsync(cli, "", copy, proposal, Console.WriteLine).GetAwaiter().GetResult();
                    var calls = new System.Collections.Generic.List<string>();
                    var turn = new CopilotTurn();
                    string answer = "";
                    turn.TextChanged += s => answer = s;
                    turn.Log += line => { if (line.StartsWith("[Error]")) Console.WriteLine("   " + line); };
                    session.Update += u =>
                    {
                        if ((string?)u["sessionUpdate"] == "tool_call")
                            calls.Add(u["title"] + " " + (u["rawInput"]?.ToString(Formatting.None) ?? ""));
                        turn.Accept(u);
                    };
                    session.Event += turn.AcceptEvent;
                    var watch = Stopwatch.StartNew();
                    turn.Finish(session.PromptAsync($"[Context] Current VPP file: {copy}\n\n[User request] {args[ask + 1]}").GetAwaiter().GetResult());
                    Console.WriteLine($"=== {watch.Elapsed.TotalSeconds:F0} s, {calls.Count} tool calls, failed={turn.Failed}, model {turn.Models}");
                    foreach (string call in calls) Console.WriteLine("  " + call);
                    Console.WriteLine("=== answer\n" + answer);
                    return turn.Failed ? 1 : 0;
                }
                if (args.Contains("--live"))
                {
                    // --models a,b picks the models (e.g. ones the account has quota for). Otherwise use
                    // the first two named models; an account that only offers "auto" resumes with auto.
                    int pick = Array.IndexOf(args, "--models");
                    string[] models = pick >= 0 && pick + 1 < args.Length
                        ? args[pick + 1].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                        : liveModels.Where(m => m != "auto").Take(2).DefaultIfEmpty("auto").ToArray();
                    Check(models.All(liveModels.Contains), "requested models are offered by this account");
                    string driver = Path.GetFullPath(Path.Combine("bin", "x64", "Debug", "net48", "driver", "VppDriver.exe"));
                    Check(File.Exists(driver), "bundled MCP driver exists for authenticated test");
                    McpConfig.Write(config, driver, testProject, proposal);
                    // Keep the integration check read-only even if the model requests other tools.
                    var readOnlyConfig = JObject.Parse(File.ReadAllText(config));
                    readOnlyConfig["mcpServers"]![McpConfig.ServerName]!["tools"] = new JArray("vpp_list_tools");
                    File.WriteAllText(config, readOnlyConfig.ToString());
                    // Exercise the shipped tool policy without submitting project instructions or a VPP.
                    File.WriteAllText(profile, "---\n" + header + "\n---\nUse only vpp_list_tools for the read-only check. Never load a file.");
                    string marker = "VPP-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    // The review driver loads its pinned project on the first operation.
                    int sampleArg = Array.IndexOf(args, "--sample");
                    string sample = sampleArg >= 0 && sampleArg + 1 < args.Length ? args[sampleArg + 1]
                        : @"C:\Program Files\Cognex\VisionPro\Samples\QuickBuild\Count holes using ToolBlocks_Job_9000.vpp";
                    File.Copy(sample, testProject, true);
                    var before = DriverIds();
                    using (var session = CopilotSession.StartAsync(cli, models[0], testProject, proposal, Console.WriteLine).GetAwaiter().GetResult())
                    {
                        var first = RunTurn(session, "Read-only integration check. Remember the token " + marker + ". Call the vpp_list_tools MCP tool exactly once. Do not load, edit, or run any VPP file. Then reply with the token and a short summary of the tool result.");
                        Check(first.Log.Contains("vpp_list_tools: completed"), "real model invokes VisionPro MCP tool");
                        var running = DriverIds().Except(before).ToArray();
                        Check(running.Length == 1, "the session runs one VisionPro driver");
                        if (models.Length > 1) session.SetModelAsync(models.Last()).GetAwaiter().GetResult();
                        var second = RunTurn(session, "Call vpp_list_tools exactly once more, then reply with only the exact token I asked you to remember in my previous message.");
                        Check(second.Text.Contains(marker), models.Length > 1 ? "different model continues the same session" : "second message keeps the session context");
                        Check(second.Log.Contains("vpp_list_tools: completed") && DriverIds().Except(before).SequenceEqual(running),
                            "second message reuses the same driver process");
                    }
                    System.Threading.Thread.Sleep(1000);
                    Check(!DriverIds().Except(before).Any(), "closing the session ends its driver");
                }
            }
            string command = CopilotSession.Arguments("model-b");
            Check(command.StartsWith("--acp ") && command.Contains("--model \"model-b\"") && command.Contains("--agent " + McpConfig.AgentName)
                && command.Contains("--deny-tool shell write") && !command.Contains("--allow-all") && !command.Contains("--resume"),
                "long-lived ACP session keeps the review tool policy");
            Check(!CopilotSession.Arguments("").Contains("--model"), "CLI default model");
            // Shapes recorded from Copilot CLI 1.0.128 in ACP mode.
            var reader = new CopilotTurn();
            string text = "", log = "";
            reader.TextChanged += s => text = s;
            reader.Log += s => log += s + Environment.NewLine;
            reader.Accept(JObject.Parse("{sessionUpdate:'agent_message_chunk',messageId:'m1',content:{type:'text',text:'你好'}}"));
            reader.Accept(JObject.Parse("{sessionUpdate:'agent_message_chunk',messageId:'m1',content:{type:'text',text:'世界'}}"));
            Check(text == "你好世界", "text chunks of one message join");
            reader.Accept(JObject.Parse("{sessionUpdate:'agent_thought_chunk',content:{type:'text',text:'thinking'}}"));
            reader.Accept(JObject.Parse("{sessionUpdate:'agent_message_chunk',messageId:'m2',content:{type:'text',text:'完成'}}"));
            reader.Accept(JObject.Parse("{sessionUpdate:'agent_message_chunk',messageId:'m1',content:{type:'text',text:'!'}}"));
            Check(text == "你好世界!" + Environment.NewLine + "完成", "chunks are grouped by message ID; reasoning is hidden");
            reader.Finish("end_turn");
            Check(reader.Finished && !reader.Failed && !reader.Cancelled, "end_turn completes the turn");
            var cancelled = new CopilotTurn();
            cancelled.Finish("cancelled");
            Check(cancelled.Cancelled && !cancelled.Failed, "a stopped turn is not reported as failure");
            var refused = new CopilotTurn();
            string refusal = "";
            refused.Log += s => refusal += s;
            refused.Finish("max_turn_requests");
            Check(refused.Failed && refusal.Contains("max_turn_requests"), "an early stop reason is visible and fails the turn");
            var timeout = new CopilotTurn();
            string toolLog = "";
            timeout.Log += line => toolLog += line + Environment.NewLine;
            timeout.Accept(JObject.Parse("{sessionUpdate:'tool_call',toolCallId:'load',title:'vpro-expert-vpp_load_file',kind:'read',status:'pending',rawInput:{}}"));
            timeout.Accept(JObject.Parse("{sessionUpdate:'tool_call',toolCallId:'list',title:'vpro-expert-vpp_list_tools',kind:'read',status:'pending',rawInput:{}}"));
            timeout.Accept(JObject.Parse("{sessionUpdate:'tool_call_update',toolCallId:'list',status:'in_progress'}"));
            timeout.Accept(JObject.Parse("{sessionUpdate:'tool_call_update',toolCallId:'list',status:'completed',content:[{type:'content',content:{type:'text',text:'[]'}}]}"));
            timeout.Accept(JObject.Parse("{sessionUpdate:'tool_call_update',toolCallId:'load',status:'failed',rawOutput:{message:\"MCP server 'vpro-expert': MCP error -32001: Request timed out\",code:'failure'}}"));
            timeout.Finish("end_turn");
            Check(toolLog.Contains("vpp_list_tools: completed (") && toolLog.Contains("vpp_load_file: failed (")
                && toolLog.Contains("-32001"), "out-of-order tool completions retain names, durations and the driver error");
            Check(timeout.DriverTimedOut && timeout.Failed && timeout.Finished, "end_turn cannot mask a VisionPro timeout");
            var failure = new CopilotTurn();
            string failureLog = "";
            failure.Log += s => failureLog += s;
            failure.Accept(JObject.Parse("{sessionUpdate:'tool_call',toolCallId:'p',title:'vpro-expert-vpp_get_property',status:'pending'}"));
            failure.Accept(JObject.Parse("{sessionUpdate:'tool_call_update',toolCallId:'p',status:'failed',rawOutput:{message:\"MCP server 'vpro-expert': Tool 'x' not found.\",code:'failure'}}"));
            Check(failureLog.Contains("vpp_get_property: failed") && failureLog.Contains("Tool 'x' not found") && !failure.DriverTimedOut,
                "tool failure shows the driver message");
            var other = new CopilotTurn();
            other.Accept(JObject.Parse("{sessionUpdate:'tool_call_update',toolCallId:'v',title:'view',status:'failed',rawOutput:{message:'Request timed out'}}"));
            Check(!other.DriverTimedOut, "unrelated timeouts are not attributed to VisionPro");
            // Recorded from CLI 1.0.128: assistant.usage names the model chosen by "auto".
            var usage = new CopilotTurn();
            Check(usage.Models == "", "no model is shown before assistant.usage");
            usage.AcceptEvent("assistant.turn_start", JObject.Parse("{turnId:'0'}"));
            usage.AcceptEvent("assistant.usage", JObject.Parse("{model:'mai-code-2-flash',modelDisplayName:'MAI Code 2 Flash',isAuto:true,inputTokens:7166}"));
            usage.AcceptEvent("assistant.usage", JObject.Parse("{model:'mai-code-2-flash',modelDisplayName:'MAI Code 2 Flash',isAuto:true}"));
            usage.AcceptEvent("assistant.usage", JObject.Parse("{model:'gpt-6-luna',isAuto:true}"));
            Check(usage.Models == "MAI Code 2 Flash, gpt-6-luna (auto)", "models of a turn are listed once each, with auto marked: " + usage.Models);
            var fixedModel = new CopilotTurn();
            fixedModel.AcceptEvent("assistant.usage", JObject.Parse("{model:'gpt-6-luna',modelDisplayName:'GPT-6 Luna',isAuto:false}"));
            Check(fixedModel.Models == "GPT-6 Luna", "an explicitly selected model is not marked auto");
            Console.WriteLine($"{checks} checks passed.");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        finally { DeleteWorkspace(); }
    }

    // VisionPro may hold the driver's working directory briefly after the driver exits.
    static void DeleteWorkspace()
    {
        for (int attempt = 1; ; attempt++)
        {
            try { Directory.Delete(AppPaths.Workspace, true); return; }
            catch (IOException) when (attempt < 10) { System.Threading.Thread.Sleep(500); }
            catch (IOException e) { Console.Error.WriteLine("Warning: test workspace not removed: " + e.Message); return; }
        }
    }
}
