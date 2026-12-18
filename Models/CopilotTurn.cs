using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace VppEasyBuilder
{
    /// <summary>ACP session/update payloads of one prompt, turned into chat text and tool log lines.</summary>
    public sealed class CopilotTurn
    {
        // Chunks carry a messageId. Text is grouped per message, never by arrival position,
        // so a short message between chunks of another one cannot interleave or duplicate.
        private sealed class Message { public string? Id; public readonly StringBuilder Text = new(); }
        private readonly List<Message> _messages = new();
        private readonly Dictionary<string, (string Name, Stopwatch Timer)> _calls = new();
        private readonly object _lock = new();
        public bool DriverTimedOut { get; private set; }
        public bool Finished { get; private set; }
        public bool Failed { get; private set; }
        public bool Cancelled { get; private set; }
        public event Action<string>? TextChanged;
        public event Action<string>? Log;
        private readonly List<string> _models = new();
        private bool _auto;

        /// <summary>
        /// Models that answered in this turn, from assistant.usage, e.g. "MAI Code 2 Flash (auto)".
        /// Empty if the CLI reported none.
        /// </summary>
        public string Models
        {
            get { lock (_lock) return _models.Count == 0 ? "" : string.Join(", ", _models) + (_auto ? " (auto)" : ""); }
        }

        public void AcceptEvent(string type, JObject data)
        {
            if (type != "assistant.usage") return;
            string? name = data.Value<string>("modelDisplayName") ?? data.Value<string>("model");
            if (string.IsNullOrWhiteSpace(name)) return;
            lock (_lock)
            {
                if (!_models.Contains(name!)) _models.Add(name!);
                _auto |= data["isAuto"]?.Type == JTokenType.Boolean && (bool)data["isAuto"]!;
            }
        }

        public void Accept(JObject update)
        {
            lock (_lock)
            {
                switch (update.Value<string>("sessionUpdate"))
                {
                    case "agent_message_chunk":
                        string? text = update["content"]?.Value<string>("type") == "text" ? update["content"]!.Value<string>("text") : null;
                        if (string.IsNullOrEmpty(text)) return;
                        Find(update.Value<string>("messageId")).Text.Append(text);
                        TextChanged?.Invoke(Render());
                        break;
                    case "tool_call":
                        string? id = update.Value<string>("toolCallId");
                        string name = update.Value<string>("title") ?? "Unknown tool";
                        if (string.IsNullOrEmpty(id) || _calls.ContainsKey(id!)) return;
                        _calls[id!] = (name, Stopwatch.StartNew());
                        Log?.Invoke("[Tool] " + name);
                        // A call may be reported already finished.
                        if (IsFinal(update)) Complete(update);
                        break;
                    case "tool_call_update":
                        if (IsFinal(update)) Complete(update);
                        break;
                }
            }
        }

        /// <summary>Records the ACP stop reason once session/prompt has answered.</summary>
        public void Finish(string stopReason)
        {
            lock (_lock)
            {
                Finished = true;
                Cancelled = stopReason == "cancelled";
                if (stopReason == "end_turn" || Cancelled) return;
                Failed = true;
                if (!DriverTimedOut) Log?.Invoke("[Copilot Error] " + UiText.Pick("Turn ended early: ", "Anfrage vorzeitig beendet: ") + stopReason);
            }
        }

        private static bool IsFinal(JObject update)
        {
            string? status = update.Value<string>("status");
            return status == "completed" || status == "failed";
        }

        private Message Find(string? id)
        {
            var message = string.IsNullOrEmpty(id) ? _messages.LastOrDefault(m => m.Id == null) : _messages.FirstOrDefault(m => m.Id == id);
            if (message == null)
            {
                message = new Message { Id = string.IsNullOrEmpty(id) ? null : id };
                _messages.Add(message);
            }
            return message;
        }

        private string Render() => string.Join(Environment.NewLine,
            _messages.Where(m => m.Text.Length > 0).Select(m => m.Text.ToString()));

        private void Complete(JObject update)
        {
            string id = update.Value<string>("toolCallId") ?? "";
            string name = update.Value<string>("title") ?? id;
            string duration = "";
            if (_calls.TryGetValue(id, out var call))
            {
                name = call.Name;
                duration = $" ({call.Timer.Elapsed.TotalSeconds:F1}s)";
                _calls.Remove(id);
            }
            if (update.Value<string>("status") == "completed")
            {
                Log?.Invoke($"[Tool] {name}: {UiText.Pick("completed", "abgeschlossen")}{duration}");
                return;
            }
            string message = update["rawOutput"]?.Type == JTokenType.Object ? update["rawOutput"]!.Value<string>("message") ?? "" : "";
            if (message.Length == 0)
                message = string.Join(" ", (update["content"] as JArray ?? new JArray()).OfType<JObject>()
                    .Select(c => c["content"]?.Value<string>("text")).Where(t => !string.IsNullOrEmpty(t)));
            if (message.Length == 0) message = UiText.Pick("No error details.", "Keine Fehlerdetails.");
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
