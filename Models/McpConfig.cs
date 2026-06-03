using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VppEasyBuilder
{
    /// <summary>
    /// Single source of truth for the MCP server identity. The server name here MUST match the
    /// prefix used in the --allowedTools whitelist, otherwise claude silently refuses every tool
    /// call. (This previously drifted in production: .mcp.json registered "vpro-expert" while the
    /// frontend whitelisted "visionpro".) Generating both the registration and the whitelist from
    /// one constant makes that class of bug impossible.
    /// </summary>
    public static class McpConfig
    {
        public const string ServerName = "vpro-expert";

        private static readonly string[] ToolNames =
        {
            "vpp_load_file", "vpp_list_tools", "vpp_get_property", "vpp_set_property",
            "vpp_extract_script", "vpp_inject_script", "vpp_create_script", "vpp_add_tool", "vpp_add_terminal",
            "vpp_add_binding", "vpp_add_item", "vpp_run_tool", "vpp_remove_tool",
            "vpp_remove_binding", "vpp_invoke_method", "kb_search", "kb_open",
        };

        /// <summary>The MCP tools plus the read-only built-ins, formatted for --allowedTools.</summary>
        public static string AllowedTools()
        {
            var mcp = ToolNames.Select(t => $"mcp__{ServerName}__{t}");
            // Read,Glob,Grep: pre-approved so the headless session never dead-ends on a permission
            // prompt the WPF chat cannot answer (e.g. opening an exported record PNG).
            return string.Join(",", mcp.Concat(new[] { "Read", "Glob", "Grep" }));
        }

        // Shell/web tools claude must never use here. The allowlist does not by itself prevent the
        // model from invoking these in -p mode, so they are denied explicitly: the agent should drive
        // VisionPro through the MCP driver and read images via the Read tool, never via a shell.
        private static readonly string[] DenyNames = { "Bash", "PowerShell", "WebFetch", "WebSearch" };

        /// <summary>Tools explicitly denied, formatted for --disallowedTools.</summary>
        public static string DisallowedTools() => string.Join(",", DenyNames);

        /// <summary>
        /// (Re)writes .mcp.json so claude can spawn the driver. Always overwrites: the absolute
        /// driver path is machine-specific and must be regenerated for the current install.
        /// </summary>
        public static void Write(string path, string driverExe)
        {
            var cfg = new JObject
            {
                ["mcpServers"] = new JObject
                {
                    [ServerName] = new JObject
                    {
                        ["type"] = "stdio",
                        ["command"] = driverExe,
                        ["args"] = new JArray(),
                        ["env"] = new JObject(),
                    }
                }
            };
            File.WriteAllText(path, cfg.ToString(Formatting.Indented));
        }
    }
}
