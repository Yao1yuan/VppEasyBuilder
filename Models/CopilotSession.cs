using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VppEasyBuilder
{
    /// <summary>
    /// One long-lived Copilot CLI process in ACP mode with one chat session. The CLI starts the
    /// VisionPro driver for the session and keeps it, so the project is loaded once per session
    /// instead of once per message. Disposing ends the CLI, which ends the driver.
    /// </summary>
    public sealed class CopilotSession : IDisposable
    {
        private readonly Process _process;
        private readonly StreamWriter _input;
        private readonly object _writeLock = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JObject>> _pending = new();
        private readonly TaskCompletionSource<bool> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _nextId;
        private int _disposed;

        public string SessionId { get; private set; } = "";
        public string Model { get; private set; }
        /// <summary>The project and proposal file the driver of this session is pinned to.</summary>
        public string Project { get; }
        public string ProposalFile { get; }
        /// <summary>ACP session/update payloads of this session, raised on a background thread.</summary>
        public event Action<JObject>? Update;
        /// <summary>Copilot runtime events this client subscribed to (type, data), e.g. assistant.usage.</summary>
        public event Action<string, JObject>? Event;
        public event Action<string>? Log;
        public bool HasExited => _exited.Task.IsCompleted;

        // Same policy as the former one-shot chat: only the registered VisionPro operations run
        // without asking, shell and file writes are denied, and any other permission request is refused.
        public static string Arguments(string model)
        {
            string args = "--acp --disable-builtin-mcps --no-ask-user --sync-session=off --agent " + McpConfig.AgentName
                + " --additional-mcp-config " + CopilotCli.Quote("@" + AppPaths.McpConfigFile)
                + " --allow-tool " + McpConfig.ToolPermissions + " --deny-tool shell write";
            if (!string.IsNullOrWhiteSpace(model)) args += " --model " + CopilotCli.Quote(model);
            return args;
        }

        private CopilotSession(Process process, string model, string project, string proposal)
        {
            _process = process;
            Model = model;
            Project = project;
            ProposalFile = proposal;
            _input = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
        }

        /// <summary>Starts the CLI and opens a session. The MCP config must already be written.</summary>
        public static async Task<CopilotSession> StartAsync(string? cliPath, string model, string project, string proposal, Action<string>? log = null)
        {
            var process = new Process { StartInfo = CopilotCli.StartInfo(cliPath, Arguments(model)) };
            process.Start();
            var session = new CopilotSession(process, model, project, proposal);
            if (log != null) session.Log += log;
            _ = Task.Run(session.ReadOutputAsync);
            _ = Task.Run(session.ReadErrorsAsync);
            try
            {
                var startup = session.OpenAsync();
                if (await Task.WhenAny(startup, Task.Delay(60000)).ConfigureAwait(false) != startup)
                    throw new TimeoutException("Copilot did not open a session within 60 s. Check your connection and login (copilot login).");
                await startup.ConfigureAwait(false);
                return session;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }

        private async Task OpenAsync()
        {
            await RequestAsync("initialize", new
            {
                protocolVersion = 1,
                // assistant.usage names the model that answered, which "auto" does not reveal otherwise.
                clientCapabilities = new JObject { ["_meta"] = new JObject { ["github.com/copilot"] = new JObject
                {
                    ["interactive"] = false, ["events"] = new JArray("assistant.usage")
                } } }
            }).ConfigureAwait(false);
            var created = await RequestAsync("session/new", new { cwd = AppPaths.Workspace, mcpServers = new object[0] }).ConfigureAwait(false);
            SessionId = created.Value<string>("sessionId") ?? throw new InvalidDataException("Copilot returned no session ID.");
            // Without the profile the model would run with the CLI's default tools and instructions.
            string? agent = (created["configOptions"] as JArray)?.OfType<JObject>()
                .FirstOrDefault(o => o.Value<string>("id") == "agent")?.Value<string>("currentValue");
            if (agent != McpConfig.AgentName)
                throw new InvalidOperationException($"Copilot did not load the {McpConfig.AgentName} agent (active: '{agent}').");
        }

        /// <summary>Sends one user message and waits until the turn ends. Returns the ACP stop reason.</summary>
        public async Task<string> PromptAsync(string text)
        {
            var result = await RequestAsync("session/prompt", new
            {
                sessionId = SessionId,
                prompt = new[] { new { type = "text", text } }
            }).ConfigureAwait(false);
            return result.Value<string>("stopReason") ?? "";
        }

        public Task SetModelAsync(string model)
        {
            Model = model;
            return RequestAsync("session/set_config_option", new { sessionId = SessionId, configId = "model", value = model });
        }

        /// <summary>Asks the agent to stop the running turn; the outstanding prompt then ends with "cancelled".</summary>
        public void Cancel()
        {
            try { Send(new { jsonrpc = "2.0", method = "session/cancel", @params = new { sessionId = SessionId } }); }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException) { }
        }

        private async Task<JObject> RequestAsync(string method, object parameters)
        {
            int id = Interlocked.Increment(ref _nextId);
            var reply = new TaskCompletionSource<JObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = reply;
            if (HasExited) Fail(id);
            try { Send(new { jsonrpc = "2.0", id, method, @params = parameters }); }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException)
            {
                _pending.TryRemove(id, out _);
                throw new IOException("Copilot CLI exited.", ex);
            }
            return await reply.Task.ConfigureAwait(false);
        }

        private void Send(object message)
        {
            string line = JsonConvert.SerializeObject(message, Formatting.None);
            lock (_writeLock) _input.WriteLine(line);
        }

        private void Fail(int id)
        {
            if (_pending.TryRemove(id, out var reply))
                reply.TrySetException(new IOException("Copilot CLI exited."));
        }

        private async Task ReadOutputAsync()
        {
            try
            {
                while (await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is string line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    JObject message;
                    try { message = JObject.Parse(line); }
                    catch (JsonException) { Log?.Invoke("[Copilot] " + line); continue; }
                    try { Dispatch(message); }
                    catch (Exception ex) { Log?.Invoke("[Warning] Copilot message: " + ex.Message); }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException) { }
            finally
            {
                _exited.TrySetResult(true);
                foreach (int id in _pending.Keys.ToArray()) Fail(id);
            }
        }

        private async Task ReadErrorsAsync()
        {
            try
            {
                while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) is string line)
                    if (!string.IsNullOrWhiteSpace(line)) Log?.Invoke("[stderr] " + line);
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException) { }
        }

        private void Dispatch(JObject message)
        {
            string? method = message.Value<string>("method");
            var id = message["id"];
            if (method == null)
            {
                if (id == null || id.Type != JTokenType.Integer || !_pending.TryRemove((int)id, out var reply)) return;
                if (message["error"] is JObject error)
                    reply.TrySetException(new InvalidOperationException(error.Value<string>("message") ?? error.ToString(Formatting.None)));
                else reply.TrySetResult(message["result"] as JObject ?? new JObject());
                return;
            }
            var parameters = message["params"] as JObject ?? new JObject();
            if (method == "session/update")
            {
                if (parameters.Value<string>("sessionId") == SessionId && parameters["update"] is JObject update) Update?.Invoke(update);
                return;
            }
            if (method == "github.com/copilot/sessionEvent")
            {
                if (parameters.Value<string>("sessionId") == SessionId && parameters["data"] is JObject data)
                    Event?.Invoke(parameters.Value<string>("type") ?? "", data);
                return;
            }
            if (id == null) return; // Other notifications are not used.
            if (method == "session/request_permission")
            {
                // Allowed operations never ask. Anything that asks is outside the review policy.
                var reject = (parameters["options"] as JArray)?.OfType<JObject>()
                    .FirstOrDefault(o => o.Value<string>("kind") == "reject_once");
                Log?.Invoke("[System] " + UiText.Pick("Blocked tool: ", "Werkzeug blockiert: ")
                    + (parameters["toolCall"]?["title"]?.ToString() ?? "?"));
                object outcome = reject != null
                    ? new { outcome = "selected", optionId = reject.Value<string>("optionId") }
                    : (object)new { outcome = "cancelled" };
                Send(new { jsonrpc = "2.0", id, result = new { outcome } });
                return;
            }
            Send(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Not supported by VisionPro Copilot." } });
        }

        /// <summary>Closes stdin so the CLI ends its session and driver; kills the tree if it does not exit.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _input.Dispose(); } catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException) { }
            try
            {
                if (!_process.WaitForExit(3000)) KillTree(_process.Id);
            }
            catch (InvalidOperationException) { }
            _process.Dispose();
        }

        private static void KillTree(int pid)
        {
            using var killer = Process.Start(new ProcessStartInfo("taskkill", $"/F /T /PID {pid}")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            });
            killer?.WaitForExit(5000);
        }
    }
}
