using System;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace VppEasyBuilder
{
    public enum TestOutcome { Success, AuthFailed, ModelInvalid, BadRequest, Unreachable, OtherError }

    public sealed class ApiTestResult
    {
        public TestOutcome Outcome { get; }
        public string Message { get; }
        public bool Ok => Outcome == TestOutcome.Success;

        public ApiTestResult(TestOutcome outcome, string message)
        {
            Outcome = outcome;
            Message = message ?? "";
        }
    }

    /// <summary>
    /// Sends one tiny <c>/v1/messages</c> request with the BYOK credentials and classifies the
    /// result by HTTP status, so the Settings dialog can tell the user exactly which part is wrong
    /// (network unreachable vs. key rejected vs. bad model name) instead of a vague failure.
    /// This tests the same wire protocol the claude CLI uses (Anthropic Messages + x-api-key),
    /// so a green result here means the agent will be able to connect too.
    /// </summary>
    public static class ApiConnectionTester
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };

        public static async Task<ApiTestResult> TestAsync(string baseUrl, string apiKey, string model)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                return new ApiTestResult(TestOutcome.AuthFailed, "No API key entered.");

            string root = string.IsNullOrWhiteSpace(baseUrl)
                ? "https://api.anthropic.com"
                : baseUrl.Trim().TrimEnd('/');
            string url = root + "/v1/messages";

            bool modelDefaulted = string.IsNullOrWhiteSpace(model);
            string useModel = modelDefaulted ? "claude-sonnet-4-6" : model.Trim();

            var payload = new JObject
            {
                ["model"] = useModel,
                ["max_tokens"] = 1,
                ["messages"] = new JArray { new JObject { ["role"] = "user", ["content"] = "ping" } }
            };

            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Post, url))
                {
                    req.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                    req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                    req.Content = new StringContent(payload.ToString(), Encoding.UTF8, "application/json");

                    using (var resp = await Http.SendAsync(req).ConfigureAwait(false))
                    {
                        int code = (int)resp.StatusCode;
                        string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);

                        if (resp.IsSuccessStatusCode)
                        {
                            string note = modelDefaulted ? " (tested with default model 'claude-sonnet-4-6')" : "";
                            return new ApiTestResult(TestOutcome.Success,
                                $"Connected — endpoint reachable, key accepted, model '{useModel}' OK (HTTP {code}).{note}");
                        }

                        string detail = ExtractMessage(text);

                        if (code == 401 || code == 403)
                            return new ApiTestResult(TestOutcome.AuthFailed,
                                $"API key rejected (HTTP {code}). {detail}");

                        if (code == 400 || code == 404)
                        {
                            bool modelish = detail.IndexOf("model", StringComparison.OrdinalIgnoreCase) >= 0;
                            return new ApiTestResult(
                                modelish ? TestOutcome.ModelInvalid : TestOutcome.BadRequest,
                                $"Endpoint reachable and key accepted, but request rejected (HTTP {code}). {detail}");
                        }

                        return new ApiTestResult(TestOutcome.OtherError, $"HTTP {code}. {detail}");
                    }
                }
            }
            catch (TaskCanceledException)
            {
                return new ApiTestResult(TestOutcome.Unreachable,
                    "Timed out reaching the endpoint. Check the Base URL and your network.");
            }
            catch (HttpRequestException ex)
            {
                return new ApiTestResult(TestOutcome.Unreachable, $"Cannot reach endpoint: {Innermost(ex)}");
            }
            catch (Exception ex)
            {
                return new ApiTestResult(TestOutcome.OtherError, ex.Message);
            }
        }

        /// <summary>Pulls the human-readable error string from an Anthropic-style error body.</summary>
        private static string ExtractMessage(string responseBody)
        {
            if (string.IsNullOrWhiteSpace(responseBody)) return "";
            try
            {
                var j = JObject.Parse(responseBody);
                string msg = j["error"]?["message"]?.ToString();
                if (!string.IsNullOrEmpty(msg)) return msg;
            }
            catch { /* not JSON — fall through to raw snippet */ }
            return responseBody.Length > 200 ? responseBody.Substring(0, 200) + "…" : responseBody;
        }

        private static string Innermost(Exception ex)
        {
            while (ex.InnerException != null) ex = ex.InnerException;
            return ex.Message;
        }
    }
}
