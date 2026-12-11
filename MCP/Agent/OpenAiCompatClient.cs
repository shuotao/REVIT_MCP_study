using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Agent
{
    public class LlmToolCall
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string ArgumentsJson { get; set; } = "{}";
    }

    public class LlmTurnResult
    {
        public string Content { get; set; } = "";
        public List<LlmToolCall> ToolCalls { get; set; } = new List<LlmToolCall>();
        public string FinishReason { get; set; } = "";
    }

    /// <summary>
    /// 通用 OpenAI-Compatible Chat Completions 客戶端（支援 SSE 串流與 Tool Calling）。
    /// 可對接 OpenAI、Gemini OpenAI 相容端點、OpenRouter、LiteLLM、Ollama、LM Studio、vLLM 等。
    /// </summary>
    public class OpenAiCompatClient
    {
        private static readonly HttpClient SharedHttp = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        public async Task<LlmTurnResult> SendChatAsync(
            AgentProviderProfile profile,
            IList<JObject> messages,
            JArray tools,
            Action<string> onContentDelta,
            CancellationToken ct)
        {
            if (profile == null) throw new ArgumentNullException(nameof(profile));
            if (string.IsNullOrWhiteSpace(profile.BaseUrl))
                throw new InvalidOperationException("尚未設定 API Base URL，請先開啟 Agent 設定。");
            if (string.IsNullOrWhiteSpace(profile.Model))
                throw new InvalidOperationException("尚未設定 Model 名稱，請先開啟 Agent 設定。");

            string endpoint = BuildEndpoint(profile.BaseUrl);

            var payload = new JObject
            {
                ["model"] = profile.Model.Trim(),
                ["messages"] = new JArray(messages),
                ["temperature"] = profile.Temperature,
                ["stream"] = true
            };

            if (profile.MaxTokens > 0)
                payload["max_tokens"] = profile.MaxTokens;

            if (tools != null && tools.Count > 0)
            {
                payload["tools"] = tools;
                payload["tool_choice"] = "auto";
            }

            using (var req = new HttpRequestMessage(HttpMethod.Post, endpoint))
            {
                req.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
                string apiKey = profile.ApiKey;
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
                }

                using (var resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode)
                    {
                        string errBody = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (errBody.Length > 800) errBody = errBody.Substring(0, 800) + "…";
                        throw new HttpRequestException($"LLM API 錯誤 ({(int)resp.StatusCode} {resp.ReasonPhrase})：{errBody}");
                    }

                    string mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
                    if (mediaType.IndexOf("text/event-stream", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return await ReadSseStreamAsync(resp, onContentDelta, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        return ParseNonStreamingJson(body, onContentDelta);
                    }
                }
            }
        }

        private static async Task<LlmTurnResult> ReadSseStreamAsync(
            HttpResponseMessage resp,
            Action<string> onContentDelta,
            CancellationToken ct)
        {
            var result = new LlmTurnResult();
            var contentBuilder = new StringBuilder();
            var toolBuilders = new SortedDictionary<int, ToolCallAccumulator>();

            using (var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                while (!ct.IsCancellationRequested)
                {
                    string line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null) break;
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

                    string data = line.Substring(5).Trim();
                    if (string.IsNullOrEmpty(data)) continue;
                    if (data == "[DONE]") break;

                    JObject chunk;
                    try
                    {
                        chunk = JObject.Parse(data);
                    }
                    catch
                    {
                        continue;
                    }

                    var choice = (chunk["choices"] as JArray)?.FirstOrDefault() as JObject;
                    if (choice == null) continue;

                    string finishReason = choice["finish_reason"]?.Value<string>();
                    if (!string.IsNullOrEmpty(finishReason))
                        result.FinishReason = finishReason;

                    var delta = choice["delta"] as JObject;
                    if (delta == null) continue;

                    string textDelta = delta["content"]?.Value<string>();
                    if (!string.IsNullOrEmpty(textDelta))
                    {
                        contentBuilder.Append(textDelta);
                        onContentDelta?.Invoke(textDelta);
                    }

                    var tcDeltas = delta["tool_calls"] as JArray;
                    if (tcDeltas != null)
                    {
                        foreach (JToken item in tcDeltas)
                        {
                            int idx = item["index"]?.Value<int?>() ?? toolBuilders.Count;
                            if (!toolBuilders.TryGetValue(idx, out var acc))
                            {
                                acc = new ToolCallAccumulator();
                                toolBuilders[idx] = acc;
                            }

                            string id = item["id"]?.Value<string>();
                            if (!string.IsNullOrEmpty(id)) acc.Id = id;

                            var fn = item["function"] as JObject;
                            if (fn != null)
                            {
                                string fnName = fn["name"]?.Value<string>();
                                if (!string.IsNullOrEmpty(fnName)) acc.Name.Append(fnName);

                                string fnArgs = fn["arguments"]?.Value<string>();
                                if (!string.IsNullOrEmpty(fnArgs)) acc.Arguments.Append(fnArgs);
                            }
                        }
                    }
                }
            }

            result.Content = contentBuilder.ToString();
            int fallbackSeq = 1;
            foreach (var acc in toolBuilders.Values)
            {
                string name = acc.Name.ToString().Trim();
                if (string.IsNullOrEmpty(name)) continue;

                string args = acc.Arguments.ToString().Trim();
                if (string.IsNullOrEmpty(args)) args = "{}";

                result.ToolCalls.Add(new LlmToolCall
                {
                    Id = string.IsNullOrEmpty(acc.Id) ? $"call_{fallbackSeq++}" : acc.Id,
                    Name = name,
                    ArgumentsJson = args
                });
            }

            return result;
        }

        private static LlmTurnResult ParseNonStreamingJson(string body, Action<string> onContentDelta)
        {
            var result = new LlmTurnResult();
            var root = JObject.Parse(body);
            var choice = (root["choices"] as JArray)?.FirstOrDefault() as JObject;
            if (choice == null) return result;

            result.FinishReason = choice["finish_reason"]?.Value<string>() ?? "";
            var msg = choice["message"] as JObject;
            if (msg == null) return result;

            string content = msg["content"]?.Value<string>() ?? "";
            if (!string.IsNullOrEmpty(content))
            {
                result.Content = content;
                onContentDelta?.Invoke(content);
            }

            var toolCalls = msg["tool_calls"] as JArray;
            if (toolCalls != null)
            {
                int seq = 1;
                foreach (JToken tc in toolCalls)
                {
                    var fn = tc["function"] as JObject;
                    string name = fn?["name"]?.Value<string>() ?? "";
                    if (string.IsNullOrEmpty(name)) continue;

                    string args = fn?["arguments"]?.Value<string>() ?? "{}";
                    result.ToolCalls.Add(new LlmToolCall
                    {
                        Id = tc["id"]?.Value<string>() ?? $"call_{seq++}",
                        Name = name,
                        ArgumentsJson = string.IsNullOrWhiteSpace(args) ? "{}" : args
                    });
                }
            }

            return result;
        }

        private static string BuildEndpoint(string baseUrl)
        {
            string trimmed = baseUrl.Trim().TrimEnd('/');
            if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                return trimmed;
            return trimmed + "/chat/completions";
        }

        private class ToolCallAccumulator
        {
            public string Id { get; set; } = "";
            public StringBuilder Name { get; } = new StringBuilder();
            public StringBuilder Arguments { get; } = new StringBuilder();
        }
    }
}
