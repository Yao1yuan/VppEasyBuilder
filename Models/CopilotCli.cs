using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace VppEasyBuilder
{
    public static class CopilotCli
    {
        public static string? ResolveExecutable(string? configured)
        {
            if (!string.IsNullOrWhiteSpace(configured))
                return File.Exists(configured) && string.Equals(Path.GetExtension(configured), ".exe",
                    StringComparison.OrdinalIgnoreCase) ? Path.GetFullPath(configured) : null;
            var paths = new[] { Environment.GetEnvironmentVariable("PATH"),
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) };
            foreach (var dir in paths.SelectMany(p => (p ?? "").Split(';'))
                .Concat(new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm") })
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                string root = dir.Trim().Trim('"');
                if (root.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathRooted(root)) continue;
                var candidate = Path.Combine(root, "copilot.exe");
                if (File.Exists(candidate)) return candidate;
                // npm installs a .cmd shim. Run its native package directly, never via cmd.exe.
                var github = Path.Combine(root, "node_modules", "@github");
                var native = "copilot-win32-" + RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
                foreach (var packages in new[] { Path.Combine(github, "copilot", "node_modules", "@github"), github })
                {
                    candidate = Path.Combine(packages, native, "copilot.exe");
                    if (File.Exists(candidate)) return candidate;
                }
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
                "GitHub Copilot CLI not found. Select copilot.exe in Model settings.");
            PreventStdinPreamble();
            return new ProcessStartInfo(exe, arguments)
            {
                WorkingDirectory = AppPaths.Workspace,
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
        }

        // .NET Framework creates the child's stdin writer with Console.InputEncoding and flushes it
        // immediately. Under a UTF-8 console (chcp 65001) that writes EF BB BF before the first
        // JSON-RPC line, which the CLI and the driver reject. A BOM-free encoding avoids the preamble.
        private static void PreventStdinPreamble()
        {
            try
            {
                if (Console.InputEncoding.GetPreamble().Length > 0 && Console.InputEncoding.CodePage == 65001)
                    Console.InputEncoding = new UTF8Encoding(false);
            }
            catch (IOException) { } // No console attached (GUI start): the ANSI default has no preamble.
        }

        public static string ChatArguments(string model, string? sessionId)
        {
            // A piped prompt selects non-interactive mode and keeps user text off the command line.
            string args = "--output-format json --stream on --no-color --no-ask-user --disable-builtin-mcps"
                + " --sync-session=off --agent " + McpConfig.AgentName
                + " --additional-mcp-config " + Quote("@" + AppPaths.McpConfigFile)
                + " --allow-tool " + McpConfig.ToolPermissions + " --deny-tool shell write";
            if (!string.IsNullOrWhiteSpace(model)) args += " --model " + Quote(model);
            if (!string.IsNullOrWhiteSpace(sessionId)) args += " --resume " + Quote(sessionId!);
            return args;
        }

        // Copilot exposes the signed-in account's model catalog on ACP session/new.
        public static async Task<IReadOnlyList<string>> ListModelsAsync(string? path)
        {
            AppPaths.EnsureDirectories();
            using (var p = new Process { StartInfo = StartInfo(path, "--acp --disable-builtin-mcps --no-custom-instructions") })
            {
                p.Start();
                var stderr = p.StandardError.ReadToEndAsync();
                var request = ReadCatalogAsync(p);
                try
                {
                    if (await Task.WhenAny(request, Task.Delay(30000)).ConfigureAwait(false) != request)
                        throw new TimeoutException("Copilot model discovery timed out. Check your connection and refresh.");
                    return await request.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidOperationException)
                {
                    string detail = stderr.Status == TaskStatus.RanToCompletion ? stderr.Result : "";
                    throw new InvalidOperationException("Check your GitHub Copilot login (copilot login). " + ex.Message + " " + detail, ex);
                }
                finally
                {
                    // Closing the ACP writer signals EOF. Allow the CLI to shut down its children.
                    if (!p.WaitForExit(1500) && !p.HasExited) p.Kill();
                }
            }
        }

        private static async Task<IReadOnlyList<string>> ReadCatalogAsync(Process p)
        {
            using var input = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
            async Task<JObject> Request(int id, string method, object parameters)
            {
                input.WriteLine(Newtonsoft.Json.JsonConvert.SerializeObject(new { jsonrpc = "2.0", id, method, @params = parameters }));
                while (await p.StandardOutput.ReadLineAsync().ConfigureAwait(false) is string line)
                {
                    var response = JObject.Parse(line);
                    if (response["id"]?.ToString() != id.ToString()) continue;
                    if (response["error"] is JObject error) throw new InvalidOperationException(error.Value<string>("message"));
                    return response["result"] as JObject ?? throw new InvalidDataException("Missing ACP result.");
                }
                throw new IOException("Copilot closed the model connection.");
            }
            await Request(1, "initialize", new { protocolVersion = 1, clientCapabilities = new { } }).ConfigureAwait(false);
            var catalog = await Request(2, "session/new", new { cwd = AppPaths.Workspace, mcpServers = new object[0] }).ConfigureAwait(false);
            return ParseModels(catalog);
        }

        public static IReadOnlyList<string> ParseModels(JObject catalog)
        {
            var models = catalog["models"]?["availableModels"] as JArray;
            var options = (catalog["configOptions"] as JArray)?.OfType<JObject>()
                .FirstOrDefault(o => o.Value<string>("id") == "model")?["options"] as JArray;
            var ids = (models ?? options ?? new JArray()).OfType<JObject>()
                .Select(o => o.Value<string>("modelId") ?? o.Value<string>("value"))
                .Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).Distinct().ToArray();
            if (ids.Length == 0) throw new InvalidOperationException("Copilot returned no available models.");
            return ids;
        }
    }
}
