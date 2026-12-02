using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace VppEasyBuilder
{
    public static class KiroCli
    {
        public static string? ResolveExecutable(string? configured)
        {
            if (!string.IsNullOrWhiteSpace(configured))
                return File.Exists(configured) ? Path.GetFullPath(configured) : null;
            var paths = new[] { Environment.GetEnvironmentVariable("PATH"),
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) };
            foreach (var dir in paths.SelectMany(p => (p ?? "").Split(';'))
                .Concat(new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin") }))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                var candidate = Path.Combine(dir.Trim().Trim('"'), "kiro-cli.exe");
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }

        // Windows CommandLineToArgvW escaping; no shell is involved.
        public static string Quote(string value)
        {
            var b = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') b.Append('\\', slashes * 2 + 1);
                else b.Append('\\', slashes);
                b.Append(c);
                slashes = 0;
            }
            return b.Append('\\', slashes * 2).Append('"').ToString();
        }

        public static ProcessStartInfo StartInfo(string? path, string arguments)
        {
            var exe = ResolveExecutable(path) ?? throw new FileNotFoundException(
                "Kiro CLI not found. Select kiro-cli.exe in Model settings.");
            return new ProcessStartInfo(exe, arguments)
            {
                WorkingDirectory = AppPaths.Workspace,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
        }

        public static string ChatArguments(string model, string? sessionId)
        {
            string args = "chat --v3 --no-interactive --output-format stream-json --trust-workspace --require-mcp-startup --agent "
                + McpConfig.AgentName + " --trust-tools=" + Quote("read_file,list_directory,grep_search,file_search,@" + McpConfig.ServerName);
            if (!string.IsNullOrWhiteSpace(model)) args += " --model " + Quote(model);
            if (!string.IsNullOrWhiteSpace(sessionId)) args += " --resume-id " + Quote(sessionId!);
            return args;
        }

        public static async Task<IReadOnlyList<string>> ListModelsAsync(string? path)
        {
            AppPaths.EnsureDirectories();
            using (var p = new Process { StartInfo = StartInfo(path, "chat --list-models --format json") })
            {
                p.Start();
                p.StandardInput.Close();
                var stdout = p.StandardOutput.ReadToEndAsync();
                var stderr = p.StandardError.ReadToEndAsync();
                if (!await Task.Run(() => p.WaitForExit(30000)))
                {
                    p.Kill();
                    await Task.WhenAll(stdout, stderr);
                    throw new TimeoutException("Kiro model list timed out. Check your connection and try again.");
                }
                string output = await stdout, error = await stderr;
                if (p.ExitCode != 0) throw new InvalidOperationException(
                    "Kiro could not load models. Run kiro-cli login, then refresh.\n" + error + output);
                return ParseModels(output);
            }
        }

        public static IReadOnlyList<string> ParseModels(string json)
        {
            var root = JToken.Parse(json);
            var models = root as JArray ?? root["models"] as JArray
                ?? root["data"]?["models"] as JArray;
            if (models == null) throw new InvalidOperationException("Unrecognized Kiro model list format.");
            var ids = models.Select(m => m.Type == JTokenType.String ? m.ToString()
                : (string?)(m["id"] ?? m["modelId"] ?? m["model_id"] ?? m["name"]))
                .Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).Distinct().ToArray();
            if (ids.Length == 0) throw new InvalidOperationException("Kiro returned no available models.");
            return ids;
        }
    }
}
