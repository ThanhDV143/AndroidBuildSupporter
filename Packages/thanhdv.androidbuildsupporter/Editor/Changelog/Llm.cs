using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace ThanhDV.AndroidBuildSupporter
{
    /// <summary>An OpenAI-compatible chat completions API: base URL and model shared by the team, key per machine.</summary>
    internal static class Llm
    {
        /// <summary>Overrides the saved key when set, for build machines.</summary>
        public const string KeyVariable = "ABS_LLM_API_KEY";

        private const int TimeoutSeconds = 180;

        [Serializable]
        private sealed class Message
        {
            public string role;
            public string content;
        }

        [Serializable]
        private sealed class Request
        {
            public string model;
            /// <summary>No temperature: newer models reject any but their default.</summary>
            public Message[] messages;
        }

        [Serializable]
        private sealed class Response
        {
            public Choice[] choices;
        }

        [Serializable]
        private sealed class Choice
        {
            public Message message;
        }

        [Serializable]
        private sealed class ModelList
        {
            public ModelInfo[] data;
        }

        [Serializable]
        private sealed class ModelInfo
        {
            public string id;
        }

        public static string ApiKey
        {
            get
            {
                string variable = Environment.GetEnvironmentVariable(KeyVariable);
                return !string.IsNullOrWhiteSpace(variable) ? variable.Trim() : (LocalSettings.instance.llmApiKey ?? "").Trim();
            }
        }

        public static bool KeyFromEnvironment => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(KeyVariable));

        private static string Model => (BuildSupporterSettings.instance.llmModel ?? "").Trim();

        /// <summary>
        /// The base URL without a trailing /chat/completions, or null when it is not https: the key is only sent
        /// encrypted, except to this computer (a local model server).
        /// </summary>
        private static string BaseUrl
        {
            get
            {
                string url = (BuildSupporterSettings.instance.llmBaseUrl ?? "").Trim().TrimEnd('/');
                if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri)) return null;
                if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) return null;
                const string chat = "/chat/completions";
                return url.EndsWith(chat, StringComparison.OrdinalIgnoreCase) ? url.Substring(0, url.Length - chat.Length) : url;
            }
        }

        public static string Endpoint => BaseUrl == null ? null : BaseUrl + "/chat/completions";

        public static bool IsConfigured => ConfigError == null;

        /// <summary>Null when the AI can be called, otherwise what is missing.</summary>
        public static string ConfigError =>
            string.IsNullOrWhiteSpace(BuildSupporterSettings.instance.llmBaseUrl) ? "Enter the base URL." :
            Endpoint == null ? "The base URL must start with https:// (http:// only for localhost)." :
            Model.Length == 0 ? "Enter the model." :
            ApiKey.Length == 0 ? "Enter the API key." : null;

        /// <returns>The model's answer.</returns>
        public static async Task<string> CompleteAsync(string system, string user)
        {
            string error = ConfigError;
            if (error != null) throw new InvalidOperationException("AI writer: " + error);

            var body = new Request
            {
                model = Model,
                messages = new[] { new Message { role = "system", content = system }, new Message { role = "user", content = user } }
            };
            using (UnityWebRequest request = Http.Json(Endpoint, "POST", JsonUtility.ToJson(body), ApiKey))
            {
                request.timeout = TimeoutSeconds;
                await Http.SendAsync(request);
                Response response = JsonUtility.FromJson<Response>(request.downloadHandler.text);
                string content = response?.choices?.FirstOrDefault()?.message?.content;
                if (string.IsNullOrWhiteSpace(content)) throw new InvalidOperationException("The AI answered without text.");
                return content;
            }
        }

        /// <summary>The models the key can use, from GET {base URL}/models, sorted by name.</summary>
        /// <returns>The model ids, or why they could not be read (not every server lists its models).</returns>
        public static async Task<(List<string> models, string error)> ModelsAsync()
        {
            if (BaseUrl == null) return (null, "Enter a valid base URL first.");
            if (ApiKey.Length == 0) return (null, "Enter the API key first.");
            try
            {
                using (UnityWebRequest request = Http.Get(BaseUrl + "/models", ApiKey))
                {
                    request.timeout = 30;
                    await Http.SendAsync(request);
                    ModelList list = JsonUtility.FromJson<ModelList>(request.downloadHandler.text);
                    List<string> models = (list?.data ?? new ModelInfo[0])
                        .Select(m => m?.id?.Trim())
                        .Where(id => !string.IsNullOrEmpty(id))
                        .Distinct()
                        .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    return models.Count > 0 ? (models, null) : (null, "The server listed no models. Type the model name instead.");
                }
            }
            catch (Exception e)
            {
                return (null, "Could not list the models, so type the name instead: " + e.Message);
            }
        }

        /// <returns>Null when the API answers, otherwise why not.</returns>
        public static async Task<string> TestAsync()
        {
            try
            {
                await CompleteAsync("Reply with the single word OK.", "Test");
                return null;
            }
            catch (Exception e)
            {
                return e.Message;
            }
        }

        /// <summary>The JSON object of an answer, without the reasoning or code fence some models put around it.</summary>
        public static string JsonPart(string answer)
        {
            int thinking = answer.LastIndexOf("</think>", StringComparison.Ordinal);
            if (thinking >= 0) answer = answer.Substring(thinking + 8);
            int start = answer.IndexOf('{');
            int end = answer.LastIndexOf('}');
            return start >= 0 && end > start ? answer.Substring(start, end - start + 1) : null;
        }
    }
}
