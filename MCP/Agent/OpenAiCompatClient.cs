using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCP.Telemetry;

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
        public int? PromptTokens { get; set; }
        public int? CompletionTokens { get; set; }
        public int? TotalTokens { get; set; }
    }

    public class LlmModelInfo
    {
        public string Id { get; set; } = "";
        public string OwnedBy { get; set; } = "";
        public int? ContextWindow { get; set; }
        public int? MaxOutputTokens { get; set; }

        public string SummaryLabel
        {
            get
            {
                var parts = new List<string>();
                if (ContextWindow.HasValue)
                    parts.Add($"上下文 {AgentProviderProfile.FormatTokens(ContextWindow.Value)}");
                if (MaxOutputTokens.HasValue)
                    parts.Add($"輸出上限 {AgentProviderProfile.FormatTokens(MaxOutputTokens.Value)}");
                if (!string.IsNullOrWhiteSpace(OwnedBy))
                    parts.Add(OwnedBy);
                return parts.Count > 0 ? string.Join(" · ", parts) : "端點未提供上下文資訊";
            }
        }

        public override string ToString()
        {
            return ContextWindow.HasValue
                ? $"{Id}  [{AgentProviderProfile.FormatTokens(ContextWindow.Value)} ctx]"
                : Id;
        }
    }

    public class ModelDiscoveryResult
    {
        public string Endpoint { get; set; } = "";
        public List<LlmModelInfo> Models { get; set; } = new List<LlmModelInfo>();
        public int ModelsWithContextCount => Models.Count(m => m.ContextWindow.HasValue);
    }

    /// <summary>
    /// 通用 OpenAI-Compatible Chat Completions 客戶端（支援 SSE 串流、Tool Calling 與 /models 探測）。
    /// 可對接任何 OpenAI 相容端點（雲端 API、中轉閘道、本機推論引擎等）。
    /// </summary>
    public class OpenAiCompatClient
    {
        private static readonly HttpClient SharedHttp = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        /// <summary>
        /// 測試 API 連線並透過 GET /models 抓取可用模型與上下文視窗資訊。
        /// </summary>
        public async Task<ModelDiscoveryResult> FetchModelsAsync(
            string baseUrl,
            string apiKey,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new InvalidOperationException("請先輸入 API Base URL。");

            string endpoint = BuildModelsEndpoint(baseUrl);
            using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token))
            using (var req = new HttpRequestMessage(HttpMethod.Get, endpoint))
            {
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
                }

                using (var resp = await SharedHttp.SendAsync(req, linkedCts.Token).ConfigureAwait(false))
                {
                    string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        if (body.Length > 500) body = body.Substring(0, 500) + "…";
                        throw new HttpRequestException($"連線失敗 ({(int)resp.StatusCode} {resp.ReasonPhrase})：{body}");
                    }

                    var result = new ModelDiscoveryResult { Endpoint = endpoint };
                    JToken root = JToken.Parse(body);
                    JArray arr = root as JArray
                        ?? root["data"] as JArray
                        ?? root["models"] as JArray;

                    if (arr != null)
                    {
                        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (JToken item in arr)
                        {
                            var obj = item as JObject;
                            if (obj == null) continue;

                            string id = obj["id"]?.Value<string>() ?? obj["name"]?.Value<string>();
                            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;

                            result.Models.Add(new LlmModelInfo
                            {
                                Id = id,
                                OwnedBy = obj["owned_by"]?.Value<string>() ?? "",
                                ContextWindow = TryExtractContextWindow(obj),
                                MaxOutputTokens = TryExtractMaxOutputTokens(obj)
                            });
                        }
                    }

                    result.Models = result.Models
                        .OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    return result;
                }
            }
        }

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

            Activity activity = RevitMcpTelemetry.StartAgentActivity("llm.chat", ActivityKind.Client);
            if (activity != null)
            {
                activity.SetTag("gen_ai.system", "openai-compatible");
                activity.SetTag("gen_ai.operation.name", "chat");
                activity.SetTag("gen_ai.request.model", profile.Model);
                activity.SetTag("gen_ai.request.stream", true);
                activity.SetTag("gen_ai.request.temperature", profile.Temperature);
                if (profile.MaxTokens > 0)
                    activity.SetTag("gen_ai.request.max_tokens", profile.MaxTokens);
                if (tools != null)
                    activity.SetTag("revit_mcp.tool_definitions.count", tools.Count);
                if (Uri.TryCreate(profile.BaseUrl, UriKind.Absolute, out Uri endpointUri))
                {
                    activity.SetTag("server.address", endpointUri.Host);
                    if (!endpointUri.IsDefaultPort)
                        activity.SetTag("server.port", endpointUri.Port);
                }
            }

            try
            {
                try
                {
                    LlmTurnResult result = await SendChatCoreAsync(profile, messages, tools, onContentDelta, includeStreamOptions: true, activity, ct).ConfigureAwait(false);
                    AnnotateLlmResult(activity, result);
                    return result;
                }
                catch (HttpRequestException ex) when (ex.Message.IndexOf("stream_options", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // 部分 OpenAI 相容端點不支援 stream_options，自動降級重試
                    activity?.AddEvent(new ActivityEvent("retry_without_stream_options"));
                    activity?.SetTag("revit_mcp.llm.retry", true);
                    LlmTurnResult result = await SendChatCoreAsync(profile, messages, tools, onContentDelta, includeStreamOptions: false, activity, ct).ConfigureAwait(false);
                    AnnotateLlmResult(activity, result);
                    return result;
                }
            }
            catch (OperationCanceledException ex)
            {
                if (activity != null)
                {
                    activity.SetTag("error.type", ex.GetType().FullName);
                    activity.SetTag("revit_mcp.llm.cancelled", true);
                    activity.SetStatus(ActivityStatusCode.Error, "cancelled");
                }
                throw;
            }
            catch (Exception ex)
            {
                RevitMcpTelemetry.MarkError(activity, ex);
                throw;
            }
            finally
            {
                activity?.Dispose();
            }
        }

        private static void AnnotateLlmResult(Activity? activity, LlmTurnResult? result)
        {
            if (activity == null || result == null) return;
            try
            {
                if (!string.IsNullOrWhiteSpace(result.FinishReason))
                    activity.SetTag("gen_ai.response.finish_reasons", result.FinishReason);
                if (result.PromptTokens.HasValue)
                    activity.SetTag("gen_ai.usage.input_tokens", result.PromptTokens.Value);
                if (result.CompletionTokens.HasValue)
                    activity.SetTag("gen_ai.usage.output_tokens", result.CompletionTokens.Value);
                if (result.TotalTokens.HasValue)
                    activity.SetTag("gen_ai.usage.total_tokens", result.TotalTokens.Value);
                activity.SetStatus(ActivityStatusCode.Ok);
            }
            catch
            {
                // Telemetry must never affect the LLM call flow.
            }
        }

        private async Task<LlmTurnResult> SendChatCoreAsync(
            AgentProviderProfile profile,
            IList<JObject> messages,
            JArray tools,
            Action<string> onContentDelta,
            bool includeStreamOptions,
            Activity? activity,
            CancellationToken ct)
        {
            string endpoint = BuildEndpoint(profile.BaseUrl);

            var payload = new JObject
            {
                ["model"] = profile.Model.Trim(),
                ["messages"] = new JArray(messages),
                ["temperature"] = profile.Temperature,
                ["stream"] = true
            };

            if (includeStreamOptions)
            {
                payload["stream_options"] = new JObject { ["include_usage"] = true };
            }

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
                    activity?.SetTag("http.response.status_code", (int)resp.StatusCode);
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

                    var usage = chunk["usage"] as JObject;
                    if (usage != null)
                    {
                        int? pt = TryPositiveInt(usage["prompt_tokens"]);
                        int? ctTok = TryPositiveInt(usage["completion_tokens"]);
                        int? tt = TryPositiveInt(usage["total_tokens"]);
                        if (pt.HasValue) result.PromptTokens = pt;
                        if (ctTok.HasValue) result.CompletionTokens = ctTok;
                        if (tt.HasValue) result.TotalTokens = tt;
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
            var usage = root["usage"] as JObject;
            if (usage != null)
            {
                result.PromptTokens = TryPositiveInt(usage["prompt_tokens"]);
                result.CompletionTokens = TryPositiveInt(usage["completion_tokens"]);
                result.TotalTokens = TryPositiveInt(usage["total_tokens"]);
            }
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

        /// <summary>
        /// 當 /models 清單未附帶上下文長度時，嘗試透過 GET /models/{id} 或 Ollama POST /api/show 補抓單一模型的上下文視窗。
        /// 抓不到時回傳 null（由呼叫端退回預設 128k）。
        /// </summary>
        public async Task<int?> TryFetchModelContextAsync(
            string baseUrl,
            string apiKey,
            string modelId,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(modelId))
                return null;

            using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(6)))
            using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token))
            {
                // 1. 嘗試 GET {base}/models/{modelId}
                try
                {
                    string singleUrl = BuildModelsEndpoint(baseUrl) + "/" + Uri.EscapeDataString(modelId.Trim());
                    using (var req = new HttpRequestMessage(HttpMethod.Get, singleUrl))
                    {
                        if (!string.IsNullOrWhiteSpace(apiKey))
                            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

                        using (var resp = await SharedHttp.SendAsync(req, linkedCts.Token).ConfigureAwait(false))
                        {
                            if (resp.IsSuccessStatusCode)
                            {
                                string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                                if (JToken.Parse(body) is JObject obj)
                                {
                                    int? ctx = TryExtractContextWindow(obj);
                                    if (ctx.HasValue) return ctx;
                                }
                            }
                        }
                    }
                }
                catch { }

                // 2. 嘗試 Ollama 原生 POST {origin}/api/show
                try
                {
                    if (Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out Uri uri))
                    {
                        string showUrl = $"{uri.Scheme}://{uri.Authority}/api/show";
                        var payload = new JObject { ["name"] = modelId.Trim() };
                        using (var req = new HttpRequestMessage(HttpMethod.Post, showUrl))
                        {
                            req.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
                            using (var resp = await SharedHttp.SendAsync(req, linkedCts.Token).ConfigureAwait(false))
                            {
                                if (resp.IsSuccessStatusCode)
                                {
                                    string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                                    if (JToken.Parse(body) is JObject obj && obj["model_info"] is JObject info)
                                    {
                                        foreach (var prop in info.Properties())
                                        {
                                            if (prop.Name.EndsWith(".context_length", StringComparison.OrdinalIgnoreCase) ||
                                                string.Equals(prop.Name, "context_length", StringComparison.OrdinalIgnoreCase))
                                            {
                                                int? ctx = TryPositiveInt(prop.Value);
                                                if (ctx.HasValue) return ctx;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }
            }

            return null;
        }

        private static string BuildEndpoint(string baseUrl)
        {
            string trimmed = baseUrl.Trim().TrimEnd('/');
            if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                return trimmed;
            return trimmed + "/chat/completions";
        }

        private static string BuildModelsEndpoint(string baseUrl)
        {
            string trimmed = baseUrl.Trim().TrimEnd('/');
            if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(0, trimmed.Length - "/chat/completions".Length).TrimEnd('/');
            if (trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
                return trimmed;
            return trimmed + "/models";
        }

        private static int? TryExtractContextWindow(JObject obj)
        {
            int? direct = TryPositiveInt(obj["context_length"])
                ?? TryPositiveInt(obj["max_model_len"])
                ?? TryPositiveInt(obj["context_window"])
                ?? TryPositiveInt(obj["input_token_limit"])
                ?? TryPositiveInt(obj["inputTokenLimit"])
                ?? TryPositiveInt(obj["max_context_length"])
                ?? TryPositiveInt(obj["max_input_tokens"])
                ?? TryPositiveInt(obj["n_ctx"]);
            if (direct.HasValue) return direct;

            return TryPositiveInt(obj["top_provider"]?["context_length"])
                ?? TryPositiveInt(obj["limits"]?["context"])
                ?? TryPositiveInt(obj["architecture"]?["context_length"])
                ?? TryPositiveInt(obj["meta"]?["n_ctx_train"]);
        }

        private static int? TryExtractMaxOutputTokens(JObject obj)
        {
            return TryPositiveInt(obj["max_completion_tokens"])
                ?? TryPositiveInt(obj["max_output_tokens"])
                ?? TryPositiveInt(obj["output_token_limit"])
                ?? TryPositiveInt(obj["outputTokenLimit"])
                ?? TryPositiveInt(obj["top_provider"]?["max_completion_tokens"])
                ?? TryPositiveInt(obj["limits"]?["output"]);
        }

        private static int? TryPositiveInt(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            if (token.Type == JTokenType.Integer)
            {
                int v = token.Value<int>();
                return v > 0 ? v : (int?)null;
            }
            if (int.TryParse(token.ToString(), out int parsed) && parsed > 0)
                return parsed;
            return null;
        }

        private class ToolCallAccumulator
        {
            public string Id { get; set; } = "";
            public StringBuilder Name { get; } = new StringBuilder();
            public StringBuilder Arguments { get; } = new StringBuilder();
        }
    }
}
