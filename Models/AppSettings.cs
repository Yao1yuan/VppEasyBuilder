using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VppEasyBuilder
{
    /// <summary>
    /// BYOK (bring-your-own-key) provider settings. The API key is never written in clear text: it
    /// is encrypted at rest with DPAPI (scoped to the current Windows user) and only decrypted in
    /// memory when launching the AI process.
    ///
    /// <para><see cref="BaseUrl"/> empty => Anthropic official endpoint. Set it to any
    /// Anthropic-compatible gateway — native endpoints of Kimi / DeepSeek / GLM, or a
    /// claude-code-router bridge fronting an OpenAI-style model.</para>
    /// </summary>
    public sealed class AppSettings
    {
        public string BaseUrl { get; set; } = "";
        public string ApiKey { get; set; } = "";   // plaintext, in memory only
        public string Model { get; set; } = "";
        public string DriverPath { get; set; } = "";

        public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);

        public static AppSettings Load()
        {
            try
            {
                if (!File.Exists(AppPaths.SettingsFile)) return new AppSettings();
                JObject o = JObject.Parse(File.ReadAllText(AppPaths.SettingsFile));
                return new AppSettings
                {
                    BaseUrl = o.Value<string>("BaseUrl") ?? "",
                    Model = o.Value<string>("Model") ?? "",
                    DriverPath = o.Value<string>("DriverPath") ?? "",
                    ApiKey = Unprotect(o.Value<string>("ApiKeyEncrypted")),
                };
            }
            catch
            {
                return new AppSettings();
            }
        }

        public void Save()
        {
            AppPaths.EnsureDirectories();
            var o = new JObject
            {
                ["BaseUrl"] = BaseUrl ?? "",
                ["Model"] = Model ?? "",
                ["DriverPath"] = DriverPath ?? "",
                ["ApiKeyEncrypted"] = Protect(ApiKey),
            };
            File.WriteAllText(AppPaths.SettingsFile, o.ToString(Formatting.Indented));
        }

        private static string Protect(string? plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            byte[] blob = ProtectedData.Protect(
                Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(blob);
        }

        private static string Unprotect(string? enc)
        {
            if (string.IsNullOrEmpty(enc)) return "";
            try
            {
                byte[] blob = ProtectedData.Unprotect(
                    Convert.FromBase64String(enc), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(blob);
            }
            catch
            {
                return "";  // key from a different user/machine, or corrupt — treat as unset
            }
        }
    }
}
