using System;
using System.Text;
using Newtonsoft.Json.Linq;

namespace VppEasyBuilder
{
    /// <summary>Kiro V3 JSONL envelopes containing ACP session updates.</summary>
    public sealed class KiroStreamReader
    {
        private readonly StringBuilder _text = new StringBuilder();
        public string? SessionId { get; private set; }
        public bool Finished { get; private set; }
        public bool Failed { get; private set; }
        public event Action<string>? TextChanged;
        public event Action<string>? Log;

        public void Accept(string line)
        {
            JObject envelope;
            try { envelope = JObject.Parse(line); }
            catch (Newtonsoft.Json.JsonException) { Log?.Invoke("[Kiro] " + line); return; }
            var data = envelope["data"] as JObject;
            if (data == null) return;
            string? id = data.Value<string>("sessionId");
            if (!string.IsNullOrEmpty(id)) SessionId = id;
            switch (envelope.Value<string>("type"))
            {
                case "sessionUpdate":
                    var update = data["update"] as JObject;
                    if (update == null) return;
                    switch (update.Value<string>("sessionUpdate"))
                    {
                        case "agent_message_chunk":
                            if (update["content"]?["type"]?.ToString() == "text")
                            {
                                _text.Append(update["content"]?["text"]?.ToString());
                                TextChanged?.Invoke(_text.ToString());
                            }
                            break;
                        case "tool_call":
                            Log?.Invoke("[Tool] " + (update.Value<string>("title") ?? update.Value<string>("toolCallId")));
                            break;
                        case "tool_call_update":
                            string? status = update.Value<string>("status");
                            if (status == "completed" || status == "failed")
                                Log?.Invoke("[Tool] " + update.Value<string>("toolCallId") + ": " + status
                                    + (status == "failed" ? " " + update["content"]?.ToString() : ""));
                            break;
                    }
                    break;
                case "runFinished":
                    Finished = true;
                    Failed = data.Value<string>("status") is "error" or "failed";
                    var final = data.Value<string>("finalText");
                    if (!string.IsNullOrEmpty(final) && data.Value<bool?>("finalTextTruncated") != true)
                        TextChanged?.Invoke(final!);
                    if (Failed) Log?.Invoke("[Kiro Error] " + data.ToString(Newtonsoft.Json.Formatting.None));
                    break;
                case "runError":
                    Finished = true;
                    Failed = true;
                    Log?.Invoke("[Kiro Error] " + data.Value<string>("message"));
                    break;
            }
        }
    }
}
