using System;
using System.Collections.Generic;
using System.IO;

namespace VppEasyBuilder
{
    /// <summary>
    /// Central resolver for every filesystem location the app touches. Nothing is hardcoded to a
    /// developer machine: binaries are found relative to the install directory (next to the exe),
    /// and all writable runtime data lives under %LOCALAPPDATA%\VppCopilot so a standard user can
    /// run from Program Files without hitting write-permission failures.
    /// </summary>
    public static class AppPaths
    {
        public const string ProductName = "VppCopilot";

        /// <summary>Directory containing VppEasyBuilder.exe (the install root).</summary>
        public static string InstallDir =>
            AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);

        /// <summary>Per-user writable root: %LOCALAPPDATA%\VppCopilot.</summary>
        public static string DataRoot =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ProductName);

        /// <summary>Kiro CLI runs with this as its working directory.</summary>
        public static string Workspace => Path.Combine(DataRoot, "workspace");

        /// <summary>
        /// Record PNG exports. Must live under the Kiro working directory (Workspace) so the non-interactive
        /// Kiro CLI session can Read them without an impossible permission prompt.
        /// </summary>
        public static string Exports => Path.Combine(Workspace, ".vpp_exports");

        public static string ConfigDir => Path.Combine(DataRoot, "config");
        public static string SettingsFile => Path.Combine(ConfigDir, "settings.json");

        /// <summary>Generated MCP server registration embedded in the generated Kiro agent.</summary>
        public static string McpConfigFile => Path.Combine(Workspace, ".kiro", "agents", McpConfig.AgentName + ".json");

        /// <summary>
        /// Resolves the MCP driver executable. Honors an explicit override first, then probes the
        /// conventional install layouts. Returns null if none exist.
        /// </summary>
        public static string? ResolveDriverExe(string? overridePath)
        {
            foreach (var c in DriverCandidates(overridePath))
                if (!string.IsNullOrWhiteSpace(c) && File.Exists(c)) return c;
            return null;
        }

        private static IEnumerable<string?> DriverCandidates(string? overridePath)
        {
            yield return overridePath;
            yield return Path.Combine(InstallDir, "driver", "VppDriver.exe");
            yield return Path.Combine(InstallDir, "VppDriver.exe");
        }

        /// <summary>
        /// Bundled system-prompt skill shipped next to the app (assets\skills\...). Returns null if
        /// absent so the caller can degrade gracefully instead of failing.
        /// </summary>
        public static string? SkillFile
        {
            get
            {
                string p = Path.Combine(InstallDir, "assets", "skills", "visionpro-expert", "skill.md");
                return File.Exists(p) ? p : null;
            }
        }

        /// <summary>Creates the writable runtime folders. Safe to call repeatedly.</summary>
        public static void EnsureDirectories()
        {
            Directory.CreateDirectory(Workspace);
            Directory.CreateDirectory(Exports);
            Directory.CreateDirectory(ConfigDir);
        }
    }
}
