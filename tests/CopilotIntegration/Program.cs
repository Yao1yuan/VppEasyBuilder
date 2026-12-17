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
            Check((string?)graph["revision"] == ReviewedBlob.Fingerprint(copy)
                && graph["nodes"]!.Count() == tools.Count && tools.Select(t => (string?)t["id"]).Distinct().Count() == tools.Count,
                "snapshot has one scoped ID per node and the selected file revision");
            input.Close();
            Check(p.WaitForExit(10000) && p.ExitCode == 0, "driver exits cleanly");
        }
        finally
        {
            if (!p.HasExited) { p.Kill(); p.WaitForExit(); }
            foreach (string line in errors.Result.Split('\n').Where(l => l.StartsWith("[Load]"))) Console.WriteLine(line);
        }
    }
    static (string SessionId, string Text, string Events) RunAuthenticatedChat(string cli, string model, string? session, string prompt)
    {
        using (var p = new Process { StartInfo = CopilotCli.StartInfo(cli, CopilotCli.ChatArguments(model, session)) })
        {
            p.Start();
            var output = p.StandardOutput.ReadToEndAsync();
            var errors = p.StandardError.ReadToEndAsync();
            using (var writer = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false))) writer.WriteLine(prompt);
            if (!p.WaitForExit(120000))
            {
                using (var killer = Process.Start(new ProcessStartInfo("taskkill", "/F /T /PID " + p.Id)
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }))
                    killer.WaitForExit(10000);
                throw new TimeoutException("Authenticated Copilot turn timed out");
            }
            var reader = new CopilotStreamReader();
            string text = "";
            reader.TextChanged += value => text = value;
            reader.Log += Console.WriteLine;
            string events = output.Result;
            foreach (var line in events.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                reader.Accept(line);
            Console.WriteLine("Copilot model=" + model + "; exit=" + p.ExitCode + "; text=" + text);
            if (errors.Result.Length > 0) Console.WriteLine(errors.Result);
            Check(p.ExitCode == 0 && reader.Finished && !reader.Failed && reader.SessionId != null, "authenticated turn completes through production JSONL parser");
            var envelopes = events.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(l => l.StartsWith("{")).Select(JObject.Parse).ToArray();
            Check(!envelopes.Any(e => (string?)e["type"] == "tool.execution_complete" && (bool?)e["data"]?["success"] != true), "tool calls report no failures");
            string? actual = envelopes.Where(e => (string?)e["type"] == "assistant.message").Select(e => (string?)e["data"]?["model"]).LastOrDefault(m => m != null);
            if (model == "auto") Console.WriteLine("Copilot auto selected model: " + (actual ?? "(not reported)"));
            else Check(actual == model, "Copilot confirms requested model");
            return (reader.SessionId!, text, events);
        }
    }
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
        string revision = ReviewedBlob.Fingerprint(project);
        string next = ReviewedBlob.Fingerprint(stage);
        var plan = JObject.Parse(@"{kind:'blob_area',tool_name:'Fleck',request:{tool_id:'@root',selected_space:'@',comparison:'gt',minimum_area:50.5},
            before:{area_measures:[]},after:{minimum_area:50.5,high:100.0},affected_bindings:[]}");
        plan["request"]!["revision"] = revision;
        using var change = new ReviewedBlob(project, revision, plan);
        var language = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("de-DE");
            Check(change.Summary().Contains("Fläche > 50,5"), "German decimal comma and strict comparison");
            var german = new CopilotStreamReader();
            string log = "";
            german.Log += s => log += s;
            german.Accept("{type:'tool.execution_complete',data:{toolName:'vpp_snapshot',success:true}}");
            Check(log.Contains("vpp_snapshot: abgeschlossen"), "German UI retains the exact tool ID");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Check(change.Summary().Contains("Area > 50.5"), "English decimal point and strict comparison");
        }
        finally { CultureInfo.CurrentUICulture = language; }
        bool blocked = false;
        try { change.Commit(); } catch (InvalidOperationException) { blocked = true; }
        Check(blocked && File.ReadAllText(project) == "original", "proposal alone cannot commit");
        File.WriteAllText(project, "other editor");
        blocked = false;
        try { ReviewedBlob.Replace(project, revision, stage, next); } catch (IOException) { blocked = true; }
        Check(blocked && File.ReadAllText(project) == "other editor", "a stale review cannot overwrite another editor");
        File.WriteAllText(project, "original");
        var undo = ReviewedBlob.Replace(project, revision, stage, next);
        Check(File.ReadAllText(project) == "trial" && File.ReadAllText(undo.Backup) == "original", "atomic replacement preserves original");
        File.WriteAllText(project, "subsequent edit");
        blocked = false;
        try { undo.Restore(project); } catch (IOException) { blocked = true; }
        Check(blocked && File.ReadAllText(project) == "subsequent edit", "undo rejects stale revisions");
        File.WriteAllText(project, "trial");
        undo.Restore(project);
        Check(ReviewedBlob.Fingerprint(project) == revision, "undo restores original bytes");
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
                "vpp_get_property", "vpp_extract_script", "vpp_plan_change", "kb_search", "kb_open", "kb_resolve", "kb_members" }));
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
                    var first = RunAuthenticatedChat(cli, models[0], null,
                        "Read-only integration check. Remember the token " + marker + ". Call the vpp_list_tools MCP tool exactly once. Do not load, edit, or run any VPP file. Then reply with the token and a short summary of the tool result.");
                    Check(first.Events.Split('\n').Any(line => line.Contains("tool.execution_start") && line.Contains("vpp_list_tools")), "real model invokes VisionPro MCP tool");
                    var resumed = RunAuthenticatedChat(cli, models.Last(), first.SessionId,
                        "Without calling tools, reply with only the exact token I asked you to remember in my previous message.");
                    Check(resumed.SessionId == first.SessionId && resumed.Text.Contains(marker),
                        models.Length > 1 ? "different model resumes same session and preserves context" : "resumed session preserves context");
                }
            }
            string command = CopilotCli.ChatArguments("model-b", "sess_123");
            Check(command.Contains("--model \"model-b\"") && command.Contains("--resume \"sess_123\"") && !command.Contains("--allow-all"), "model switch and explicit resume");
            Check(!CopilotCli.ChatArguments("", null).Contains("--resume"), "reset starts fresh session");
            var reader = new CopilotStreamReader();
            string text = "", log = "";
            reader.TextChanged += s => text = s;
            reader.Log += s => log += s;
            reader.Accept("{type:'session.start',data:{sessionId:'sess_123'}}");
            reader.Accept("{type:'assistant.message_delta',data:{deltaContent:'你好'}}");
            reader.Accept("{type:'assistant.message_delta',data:{deltaContent:'世界'}}");
            Check(text == "你好世界" && reader.SessionId == "sess_123", "text chunks and early session capture");
            reader.Accept("{type:'tool.execution_complete',data:{toolCallId:'t1',success:false}}");
            Check(log.Contains("failed"), "tool failure visible");
            reader.Accept("{type:'assistant.message',data:{content:'你好世界'}}");
            reader.Accept("{type:'assistant.message',data:{content:'完成'}}");
            reader.Accept("{type:'result',sessionId:'sess_123',exitCode:0}");
            Check(reader.Finished && !reader.Failed && text == "你好世界" + Environment.NewLine + "完成", "full messages without duplicate deltas");
            // Recorded order from gpt-6-luna: the answer streams under one ID, an empty reasoning-only
            // message with another ID closes in between, then the full answer arrives.
            var interleaved = new CopilotStreamReader();
            string shown = "";
            interleaved.TextChanged += s => shown = s;
            interleaved.Accept("{type:'assistant.message_start',data:{messageId:'answer',phase:'final_answer'}}");
            interleaved.Accept("{type:'assistant.message_delta',data:{messageId:'answer',deltaContent:'Use '}}");
            interleaved.Accept("{type:'assistant.message_delta',data:{messageId:'answer',deltaContent:'Results'}}");
            interleaved.Accept("{type:'assistant.message',data:{messageId:'reasoning',content:''}}");
            interleaved.Accept("{type:'assistant.message',data:{messageId:'answer',content:'Use Results.'}}");
            interleaved.Accept("{type:'result',exitCode:0}");
            Check(shown == "Use Results.", "an interleaved empty message does not duplicate the answer");
            var error = new CopilotStreamReader();
            error.Accept("{type:'session.error',data:{message:'Not logged in'}}");
            error.Accept("{type:'result',exitCode:0}");
            Check(error.Failed && error.Finished, "completion does not mask a session error");
            var driverError = new CopilotStreamReader();
            driverError.Accept("{type:'session.mcp_servers_loaded',data:{servers:[{name:'vpro-expert',status:'failed',error:'unavailable'}]}}");
            driverError.Accept("{type:'result',exitCode:0}");
            Check(driverError.Failed, "a failed VisionPro connection cannot be reported as success");
            var timeout = new CopilotStreamReader();
            string toolLog = "";
            timeout.Log += line => toolLog += line + Environment.NewLine;
            timeout.Accept("{type:'tool.execution_start',data:{toolCallId:'load',toolName:'vpro-expert-vpp_load_file'}}");
            timeout.Accept("{type:'tool.execution_start',data:{toolCallId:'list',toolName:'vpro-expert-vpp_list_tools'}}");
            timeout.Accept("{type:'tool.execution_complete',data:{toolCallId:'list',success:true}}");
            timeout.Accept("{type:'tool.execution_complete',data:{toolCallId:'load',success:false,error:{message:'MCP error -32001: Request timed out'}}}");
            timeout.Accept("{type:'result',exitCode:0}");
            Check(toolLog.Contains("vpp_list_tools: completed (") && toolLog.Contains("vpp_load_file: failed (")
                && toolLog.Contains("-32001"), "out-of-order tool completions retain names, durations and the driver error");
            Check(timeout.DriverTimedOut && timeout.Failed && timeout.Finished, "CLI success cannot mask a VisionPro timeout");
            var other = new CopilotStreamReader();
            other.Accept("{type:'tool.execution_complete',data:{toolName:'view',success:false,error:{message:'Request timed out'}}}");
            Check(!other.DriverTimedOut, "unrelated timeouts are not attributed to VisionPro");
            reader.Accept("non-json diagnostic");
            Check(log.Contains("non-json diagnostic"), "non-JSON diagnostic is visible");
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
