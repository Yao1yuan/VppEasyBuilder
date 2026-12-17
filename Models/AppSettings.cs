using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VppEasyBuilder
{
    public sealed class AppSettings
    {
        public string Model { get; set; } = "";
        public string DriverPath { get; set; } = "";
        public string CopilotPath { get; set; } = "";
        public string? LoadWarning { get; private set; }

        public static AppSettings Load()
        {
            if (!File.Exists(AppPaths.SettingsFile)) return new AppSettings();
            JObject o;
            try { o = JObject.Parse(File.ReadAllText(AppPaths.SettingsFile)); }
            catch (System.Exception ex) when (ex is JsonException || ex is IOException || ex is System.UnauthorizedAccessException)
            {
                return new AppSettings { LoadWarning = "Could not load settings: " + ex.Message };
            }
            bool legacy = o["ApiKeyEncrypted"] != null || o["BaseUrl"] != null || o["KiroPath"] != null;
            var settings = new AppSettings
            {
                Model = legacy ? "" : o.Value<string>("Model") ?? "",
                DriverPath = o.Value<string>("DriverPath") ?? "",
                CopilotPath = o.Value<string>("CopilotPath") ?? ""
            };
            if (legacy)
            {
                // Remove old credentials and incompatible provider model IDs without blocking startup.
                try { settings.Save(); }
                catch (System.Exception ex) when (ex is IOException || ex is System.UnauthorizedAccessException)
                {
                    settings.LoadWarning = "Old provider settings could not be removed from disk: " + ex.Message;
                }
            }
            return settings;
        }

        public void Save()
        {
            AppPaths.EnsureDirectories();
            var o = new JObject
            {
                ["Model"] = Model, ["DriverPath"] = DriverPath, ["CopilotPath"] = CopilotPath
            };
            File.WriteAllText(AppPaths.SettingsFile, o.ToString(Formatting.Indented));
        }
    }
}
