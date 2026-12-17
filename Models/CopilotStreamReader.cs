using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Newtonsoft.Json.Linq;

namespace VppEasyBuilder
{
    /// <summary>GitHub Copilot CLI JSONL events for one prompt.</summary>
    public sealed class CopilotStreamReader
    {
        private readonly StringBuilder _text = new StringBuilder();
        private readonly Dictionary<string, (string Name, Stopwatch Timer)> _calls = new();
        private int _messageStart;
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
                    _text.Append(data["deltaContent"]?.ToString());
                    TextChanged?.Invoke(_text.ToString());
                    break;
                case "assistant.message":
                    // This is the full message, not another delta. There can be several per turn.
                    string? content = data["content"]?.ToString();
                    if (!string.IsNullOrEmpty(content))
                    {
                        _text.Length = _messageStart;
                        _text.Append(content);
                        TextChanged?.Invoke(_text.ToString());
                    }
                    if (_text.Length > _messageStart) _text.AppendLine();
                    _messageStart = _text.Length;
                    break;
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
