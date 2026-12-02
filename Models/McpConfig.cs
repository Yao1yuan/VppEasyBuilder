using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VppEasyBuilder
{
    public static class McpConfig
    {
        public const string ServerName = "vpro-expert";
        public const string AgentName = "vpp-copilot";

        public static void Write(string path, string driverExe)
        {
            var cfg = new JObject
            {
                ["name"] = AgentName,
                ["description"] = "VisionPro copilot for VppEasyBuilder",
                ["prompt"] = (AppPaths.SkillFile == null ? "You are a VisionPro assistant."
                    : File.ReadAllText(AppPaths.SkillFile)) +
                    "\nUse the VisionPro MCP tools for all VPP changes. When clarification is needed, ask in your response and wait for the next user message.",
                ["tools"] = new JArray("read_file", "list_directory", "grep_search", "file_search", "@" + ServerName),
                ["includeMcpJson"] = false,
                ["includePowers"] = false,
                ["mcpServers"] = new JObject
                {
                    [ServerName] = new JObject
                    {
                        ["command"] = driverExe,
                        ["args"] = new JArray(),
                        ["env"] = new JObject(),
                        ["timeout"] = 60000
                    }
                }
            };
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, cfg.ToString(Formatting.Indented));
        }
    }
}
