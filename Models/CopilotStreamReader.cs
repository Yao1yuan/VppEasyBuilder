using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace VppEasyBuilder
{
    /// <summary>GitHub Copilot CLI JSONL events for one prompt.</summary>
    public sealed class CopilotStreamReader
    {
        // One entry per assistant message, in arrival order. Deltas and the final message share a
        // messageId; an empty message (reasoning or tool request) may arrive while another
        // message is still streaming, so text is never attributed by position alone.
        private sealed class Message { public string? Id; public readonly StringBuilder Text = new(); public bool Closed; }
        private readonly List<Message> _messages = new();
        private readonly Dictionary<string, (string Name, Stopwatch Timer)> _calls = new();
        public bool DriverTimedOut { get; private set; }
        public string? SessionId { get; private set; }
        public bool Finished { get; private set; }
        public bool Failed { get; private set; }
        public event Action<string>? TextChanged;
        public event Action<string>? Log;

        public void Accept(string line)
        {
            JObject envelope;
            try { envelope = JObject.Parse(line); }
            catch (Newtonsoft.Json.JsonException) { Log?.Invoke("[Copilot] " + line); return; }
            string type = envelope["type"]?.ToString() ?? "";
            var data = envelope["data"] as JObject ?? new JObject();
            switch (type)
            {
                case "session.start":
                case "session.resume":
                    SessionId = data["sessionId"]?.ToString() ?? SessionId;
                    break;
                case "session.mcp_servers_loaded":
                    if (data["servers"] is JArray servers)
                    {
                        foreach (var server in servers.Children<JObject>())
                        {
                            if (server["name"]?.ToString() != McpConfig.ServerName) continue;
                            Log?.Invoke("[System] VisionPro MCP: " + (server["status"]?.ToString() == "pending"
                                ? UiText.Pick("starting…", "Start…") : server["status"]?.ToString()));
                            if (server["status"]?.ToString() == "failed")
                            {
                                Failed = true;
                                Log?.Invoke("[Copilot Error] " + UiText.Pick("VisionPro driver unavailable: ", "VisionPro-Treiber nicht verfügbar: ") + server["error"]);
                            }
                        }
                    }
                    break;
                case "assistant.message_delta":
                    Find(data["messageId"]?.ToString()).Text.Append(data["deltaContent"]?.ToString());
                    TextChanged?.Invoke(Render());
                    break;
                case "assistant.message":
                    {
                        // The full message replaces its own deltas. There can be several per turn.
                        var message = Find(data["messageId"]?.ToString());
                        string? content = data["content"]?.ToString();
                        if (!string.IsNullOrEmpty(content))
                        {
                            message.Text.Clear().Append(content);
                            TextChanged?.Invoke(Render());
                        }
                        message.Closed = true;
                        break;
                    }
                case "tool.execution_start":
                    string? id = data["toolCallId"]?.ToString();
                    string name = data["toolName"]?.ToString() ?? "Unknown tool";
                    if (!string.IsNullOrEmpty(id)) _calls[id!] = (name, Stopwatch.StartNew());
                    Log?.Invoke("[Tool] " + name);
                    break;
                case "tool.execution_complete":
                    CompleteCall(data);
                    break;
                case "session.error":
                    Failed = true;
                    Log?.Invoke("[Copilot Error] " + (data["message"] ?? data["errorType"]));
                    break;
                case "result":
                    SessionId = envelope["sessionId"]?.ToString() ?? SessionId;
                    Finished = true;
                    Failed |= envelope["exitCode"]?.ToString() != "0";
                    if (Failed && !DriverTimedOut) Log?.Invoke("[Copilot Error] " + (envelope["error"]?.ToString() ?? UiText.Pick("Turn failed.", "Anfrage fehlgeschlagen.")));
                    break;
            }
        }

        private Message Find(string? id)
        {
            var message = string.IsNullOrEmpty(id)
                ? _messages.LastOrDefault(m => m.Id == null && !m.Closed)
                : _messages.FirstOrDefault(m => m.Id == id);
            if (message == null)
            {
                message = new Message { Id = string.IsNullOrEmpty(id) ? null : id };
                _messages.Add(message);
            }
            return message;
        }

        private string Render() => string.Join(Environment.NewLine,
            _messages.Where(m => m.Text.Length > 0).Select(m => m.Text.ToString()));

        private void CompleteCall(JObject data)
        {
            string id = data["toolCallId"]?.ToString() ?? "";
            string name = data["toolName"]?.ToString() ?? id;
            string duration = "";
            if (_calls.TryGetValue(id, out var call))
            {
                name = call.Name;
                duration = $" ({call.Timer.Elapsed.TotalSeconds:F1}s)";
                _calls.Remove(id);
            }
            if (data["success"]?.Type == JTokenType.Boolean && (bool)data["success"]!)
            {
                Log?.Invoke($"[Tool] {name}: {UiText.Pick("completed", "abgeschlossen")}{duration}");
                return;
            }
            string message = data["error"] is JObject error && error["message"] != null
                ? error["message"]!.ToString() : data["error"]?.ToString() ?? UiText.Pick("No error details.", "Keine Fehlerdetails.");
            Log?.Invoke($"[Error] {name}: {UiText.Pick("failed", "fehlgeschlagen")}{duration} — {message}");
            if ((name.StartsWith(McpConfig.ServerName + "-", StringComparison.Ordinal)
                    || message.Contains("'" + McpConfig.ServerName + "'"))
                && (message.Contains("-32001") || message.IndexOf("request timed out", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                DriverTimedOut = Failed = true;
                Log?.Invoke("[System Error] " + UiText.Pick(
                    "VisionPro did not reply in time. The last operation may still be running. Check the project before retrying.",
                    "Zeitüberschreitung bei VisionPro. Der letzte Vorgang läuft möglicherweise noch. Prüfen Sie das Projekt vor einem erneuten Versuch."));
            }
        }
    }
}
