using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VppEasyBuilder
{
    public static class McpConfig
    {
        public const string ServerName = "vpro-expert";
        public const string AgentName = "vpp-copilot";
        // Only expose the driver operations supported by this frontend, not future MCP additions.
        private static readonly string[] Supported =
        {
            "vpp_load_file", "vpp_list_tools", "vpp_snapshot", "vpp_inspect", "vpp_get_property",
            "vpp_extract_script", "vpp_plan_change", "kb_search", "kb_open", "kb_resolve", "kb_members"
        };

        public static string ToolPermissions { get; private set; } = "";

        public static void Write(string path, string driverExe, string project, string proposal)
        {
            var skill = AppPaths.SkillFile ?? throw new FileNotFoundException(
                @"Missing assets\skills\visionpro-expert\skill.md. Restore the bundled Copilot agent.");
            string driverDir = Path.GetDirectoryName(Path.GetFullPath(driverExe))!;
            string manifest = Path.Combine(driverDir, "review-tools.json");
            string common = Path.Combine(driverDir, "visionpro-expert.md");
            if (!File.Exists(manifest) || !File.Exists(common))
                throw new InvalidDataException(UiText.Pick(
                    "Install the review-enabled driver with review-tools.json and visionpro-expert.md.",
                    "Installieren Sie den Treiber mit Freigabefunktion, review-tools.json und visionpro-expert.md."));
            var registered = JsonConvert.DeserializeObject<string[]>(File.ReadAllText(manifest));
            if (registered == null || registered.Length != Supported.Length ||
                Supported.Except(registered, StringComparer.Ordinal).Any())
                throw new InvalidDataException(UiText.Pick("Incompatible review-tool manifest.", "Inkompatible Liste der Prüfwerkzeuge."));
            string agents = Path.Combine(AppPaths.Workspace, ".github", "agents");
            Directory.CreateDirectory(agents);
            var tools = new[] { "view", "glob", "grep" }.Concat(registered.Select(op => ServerName + "/" + op));
            // Keep the installed host template intact. The review profile needs
            // its Copilot-specific header, not its legacy direct-edit workflow.
            var host = File.ReadAllLines(skill);
            int headerEnd = Array.IndexOf(host, "---", 1);
            if (headerEnd < 1 || host[0] != "---" || !host.Take(headerEnd).Contains("tools: {{COPILOT_TOOLS}}"))
                throw new InvalidDataException("Outdated VisionPro agent profile. Restore the bundled skill.md.");
            var rules = File.ReadAllLines(common);
            int end = Array.IndexOf(rules, "---", 1);
            if (end <= 0 || rules[0] != "---" || end + 1 >= rules.Length)
                throw new InvalidDataException("Invalid VisionPro skill header.");
            string profile = string.Join("\n", host.Take(headerEnd + 1))
                .Replace("{{COPILOT_TOOLS}}", JsonConvert.SerializeObject(tools))
                + "\n\nDesktop review mode. Default reply language: " + (UiText.German ? "German" : "English")
                + ". Follow the user's language. Only inspection and one vpp_plan_change proposal per turn (blob_area, blob_threshold, pmalign_accept, caliper_contrast) are available."
                + " Never claim a proposal was saved. For any other change explain the steps only.\n"
                + string.Join("\n", rules.Skip(end + 1));
            File.WriteAllText(Path.Combine(agents, AgentName + ".agent.md"), profile);
            var cfg = new JObject
            {
                ["mcpServers"] = new JObject
                {
                    [ServerName] = new JObject
                    {
                        ["type"] = "local",
                        ["tools"] = new JArray(registered),
                        ["command"] = driverExe,
                        ["args"] = new JArray("--review", Path.GetFullPath(project), Path.GetFullPath(proposal)),
                        ["env"] = new JObject(),
                        ["timeout"] = 60000
                    }
                }
            };
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, cfg.ToString(Formatting.Indented));
            ToolPermissions = string.Join(" ", registered.Select(op => $"{ServerName}({op})"));
        }
    }
}
