using System;
using System.Diagnostics;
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
        public static string Workspace = Path.Combine(Path.GetTempPath(), "VppKiroTests-" + Guid.NewGuid());
        public static string SettingsFile => Path.Combine(Workspace, "settings.json");
        public static string? SkillFile => null;
        public static void EnsureDirectories() => Directory.CreateDirectory(Workspace);
    }
}

class Program
{
    static int checks;
    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception("FAIL: " + name);
        checks++;
        Console.WriteLine("PASS: " + name);
    }
    static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "echo")
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.Write(JsonConvert.SerializeObject(args.Skip(1)));
            return 0;
        }
        try
        {
            AppPaths.EnsureDirectories();
            string[] tricky = { "", "中文 model", "a\"b", @"C:\path with spaces\", "& calc | > %PATH%" };
            using (var p = Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName,
                "echo " + string.Join(" ", tricky.Select(KiroCli.Quote)))
                { UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8, CreateNoWindow = true }))
            {
                var actual = JArray.Parse(p.StandardOutput.ReadToEnd()).Values<string>().ToArray();
                p.WaitForExit();
                Check(actual.SequenceEqual(tricky), "Windows argument quoting round trip, including Unicode and shell metacharacters");
            }
            Check(KiroCli.ParseModels("{\"models\":[{\"id\":\"model-a\"},{\"id\":\"model-b\"}]}").Count == 2, "model objects");
            Check(KiroCli.ParseModels("[\"auto\",\"model-a\",\"auto\"]").Count == 2, "model strings and deduplication");
            bool invalid = false;
            try { KiroCli.ParseModels("{}"); } catch (InvalidOperationException) { invalid = true; }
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
            settings.Model = "model-b"; settings.Save();
            Check(AppSettings.Load().Model == "model-b", "model selection persists");
            string config = Path.Combine(AppPaths.Workspace, ".kiro", "agents", "vpp-copilot.json");
            McpConfig.Write(config, @"C:\driver folder\VppDriver.exe");
            var agent = JObject.Parse(File.ReadAllText(config));
            Check(agent["mcpServers"]?[McpConfig.ServerName]?["command"]?.ToString() == @"C:\driver folder\VppDriver.exe", "MCP executable preserved");
            Check(!agent["tools"]!.Values<string>().Contains("shell") && agent.Value<bool>("includeMcpJson") == false, "agent tool isolation");
            if (args.Length == 2 && args[0] == "--kiro")
            {
                using (var validation = Process.Start(new ProcessStartInfo(args[1], "agent validate --path " + KiroCli.Quote(config))
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }))
                {
                    var output = validation.StandardOutput.ReadToEndAsync();
                    var errorOutput = validation.StandardError.ReadToEndAsync();
                    if (!validation.WaitForExit(30000)) { validation.Kill(); throw new Exception("Agent validation timed out"); }
                    Console.WriteLine(output.Result + errorOutput.Result);
                    Check(validation.ExitCode == 0, "installed Kiro accepts generated agent config");
                }
            }
            string command = KiroCli.ChatArguments("model-b", "sess_123");
            Check(command.Contains("--model \"model-b\"") && command.Contains("--resume-id \"sess_123\"") && !command.Contains("--trust-all-tools"), "model switch and explicit resume");
            Check(!KiroCli.ChatArguments("", null).Contains("--resume"), "reset starts fresh session");
            var reader = new KiroStreamReader();
            string text = "", log = "";
            reader.TextChanged += s => text = s;
            reader.Log += s => log += s;
            reader.Accept("{\"type\":\"sessionUpdate\",\"data\":{\"sessionId\":\"sess_123\",\"update\":{\"sessionUpdate\":\"agent_message_chunk\",\"content\":{\"type\":\"text\",\"text\":\"你好\"}}}}");
            reader.Accept("{\"type\":\"sessionUpdate\",\"data\":{\"update\":{\"sessionUpdate\":\"agent_message_chunk\",\"content\":{\"type\":\"text\",\"text\":\"世界\"}}}}");
            Check(text == "你好世界" && reader.SessionId == "sess_123", "ACP text chunks and early session capture");
            reader.Accept("{\"type\":\"sessionUpdate\",\"data\":{\"update\":{\"sessionUpdate\":\"tool_call_update\",\"toolCallId\":\"t1\",\"status\":\"failed\"}}}");
            Check(log.Contains("failed"), "tool failure visible");
            reader.Accept("{\"type\":\"runFinished\",\"data\":{\"status\":\"success\",\"finalText\":\"你好世界\"}}");
            Check(reader.Finished && !reader.Failed && text == "你好世界", "completion replaces text without duplication");
            var error = new KiroStreamReader();
            error.Accept("{\"type\":\"runError\",\"data\":{\"sessionId\":null,\"stage\":\"auth\",\"message\":\"Not logged in\"}}");
            Check(error.Failed && error.Finished, "actual CLI authentication error envelope");
            reader.Accept("non-json diagnostic");
            Check(log.Contains("non-json diagnostic"), "non-JSON diagnostic is visible");
            Console.WriteLine($"{checks} checks passed.");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        finally { Directory.Delete(AppPaths.Workspace, true); }
    }
}
