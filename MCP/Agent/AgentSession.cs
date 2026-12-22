using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCP.Telemetry;

namespace RevitMCP.Agent
{
    public class ContextUsageSnapshot
    {
        public int UsedTokens { get; set; }
        public int ContextLimit { get; set; }
        public bool IsEstimatedLimit { get; set; }
        public bool IsExactUsage { get; set; }
        public double Ratio => ContextLimit > 0 ? (double)UsedTokens / ContextLimit : 0;
    }

    public interface IAgentUiCallbacks
    {
        void OnAssistantTurnStart();
        void OnAssistantTextDelta(string delta);
        void OnAssistantTurnEnd();
        void OnToolCallStarted(string callId, string toolName, string argumentsJson, bool isMetaTool, McpToolInfo toolInfo);
        void OnToolCallCompleted(string callId, string toolName, string resultText, bool isError);
        Task<bool> RequestToolApprovalAsync(string toolName, string argumentsJson, McpToolInfo toolInfo, CancellationToken ct);
        void OnToolsCountChanged(int loadedCount, int totalCount);
        void OnContextUsageChanged(ContextUsageSnapshot snapshot);
        void OnContextCompacted(int beforeTokens, int afterTokens, bool isAuto);
    }

    /// <summary>
    /// 管理單一對話工作階段的訊息歷史、上下文 Token 統計、自動／手動壓縮與多輪 Tool Calling 迴圈。
    /// </summary>
    public class AgentSession
    {
        private const int MaxToolResultChars = 24000;
        public const int DefaultContextWindow = 128000;
        public const double AutoCompactThreshold = 0.80;

        private readonly McpStdioClient _mcpClient;
        private readonly OnDemandToolManager _toolManager;
        private readonly OpenAiCompatClient _llmClient;
        private readonly List<JObject> _messages = new List<JObject>();

        // 記錄最近一次 API 回傳的實際 token 數與當時訊息數，後續新增訊息用估算補差值
        private int? _lastApiTotalTokens;
        private int _lastApiMessageCount;

        public AgentSession(McpStdioClient mcpClient, OnDemandToolManager toolManager, OpenAiCompatClient llmClient)
        {
            _mcpClient = mcpClient ?? throw new ArgumentNullException(nameof(mcpClient));
            _toolManager = toolManager ?? throw new ArgumentNullException(nameof(toolManager));
            _llmClient = llmClient ?? throw new ArgumentNullException(nameof(llmClient));
            Reset();
        }

        public int MessageCount => _messages.Count;

        public void Reset()
        {
            _messages.Clear();
            _toolManager.ClearLoadedTools();
            _lastApiTotalTokens = null;
            _lastApiMessageCount = 0;
            _messages.Add(new JObject
            {
                ["role"] = "system",
                ["content"] = BuildSystemPrompt()
            });
        }

        public List<JObject> ExportMessages()
        {
            return _messages.Select(m => (JObject)m.DeepClone()).ToList();
        }

        public void ImportMessages(IList<JObject> messages)
        {
            _messages.Clear();
            _lastApiTotalTokens = null;
            _lastApiMessageCount = 0;

            bool hasSystem = messages != null && messages.Count > 0 &&
                string.Equals(messages[0]["role"]?.Value<string>(), "system", StringComparison.OrdinalIgnoreCase);

            if (!hasSystem)
            {
                _messages.Add(new JObject
                {
                    ["role"] = "system",
                    ["content"] = BuildSystemPrompt()
                });
            }

            if (messages != null)
            {
                foreach (var m in messages)
                {
                    if (m != null)
                        _messages.Add((JObject)m.DeepClone());
                }
            }
        }

        public ContextUsageSnapshot GetContextUsage(AgentProviderProfile profile)
        {
            int limit = (profile?.ContextWindow.HasValue == true && profile.ContextWindow.Value > 0)
                ? profile.ContextWindow.Value
                : DefaultContextWindow;
            bool isEstLimit = !(profile?.ContextWindow.HasValue == true && profile.ContextWindow.Value > 0);

            int used;
            bool isExact;
            if (_lastApiTotalTokens.HasValue && _lastApiMessageCount <= _messages.Count)
            {
                int deltaEst = 0;
                for (int i = _lastApiMessageCount; i < _messages.Count; i++)
                    deltaEst += EstimateMessageTokens(_messages[i]);
                used = _lastApiTotalTokens.Value + deltaEst;
                isExact = (deltaEst == 0);
            }
            else
            {
                used = EstimateTotalTokens(_messages, _toolManager.GetActiveOpenAiTools());
                isExact = false;
            }

            return new ContextUsageSnapshot
            {
                UsedTokens = used,
                ContextLimit = limit,
                IsEstimatedLimit = isEstLimit,
                IsExactUsage = isExact
            };
        }

        public async Task<bool> CompactManualAsync(
            AgentProviderProfile profile,
            IAgentUiCallbacks ui,
            CancellationToken ct)
        {
            if (_messages.Count <= 3)
                return false;

            return await CompactCoreAsync(profile, ui, isAuto: false, ct).ConfigureAwait(false);
        }

        public async Task RunUserTurnAsync(
            string userMessage,
            AgentProviderProfile profile,
            Func<bool> isYoloEnabled,
            IAgentUiCallbacks ui,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(userMessage)) return;

            Activity activity = RevitMcpTelemetry.StartAgentActivity("agent.turn");
            if (activity != null)
            {
                activity.SetTag("agent.profile", profile?.Name ?? "");
                activity.SetTag("gen_ai.request.model", profile?.Model ?? "");
                activity.SetTag("agent.yolo_mode", isYoloEnabled != null && isYoloEnabled());
                activity.SetTag("agent.message_count_before", _messages.Count);
            }

            long promptTokens = 0;
            long completionTokens = 0;
            long totalTokens = 0;
            bool hasPromptTokens = false;
            bool hasCompletionTokens = false;
            bool hasTotalTokens = false;
            int llmCalls = 0;
            int toolCallCount = 0;
            bool autoCompacted = false;
            string outcome = "completed";

            try
            {
            string effectiveMessage = ExpandSlashSkillHint(userMessage);
            _messages.Add(new JObject
            {
                ["role"] = "user",
                ["content"] = effectiveMessage
            });

            ui.OnContextUsageChanged(GetContextUsage(profile));

            while (true)
            {
                ct.ThrowIfCancellationRequested();

                // 檢查是否達自動壓縮門檻 (80%)
                var preSnap = GetContextUsage(profile);
                if (preSnap.Ratio >= AutoCompactThreshold && _messages.Count >= 5)
                {
                    autoCompacted = true;
                    await CompactCoreAsync(profile, ui, isAuto: true, ct).ConfigureAwait(false);
                }

                JArray activeTools = _toolManager.GetActiveOpenAiTools();
                ui.OnToolsCountChanged(_toolManager.LoadedToolCount, _toolManager.TotalToolCount);

                bool startedBubble = false;
                LlmTurnResult turn = await _llmClient.SendChatAsync(
                    profile,
                    _messages,
                    activeTools,
                    delta =>
                    {
                        if (!startedBubble)
                        {
                            startedBubble = true;
                            ui.OnAssistantTurnStart();
                        }
                        ui.OnAssistantTextDelta(delta);
                    },
                    ct).ConfigureAwait(false);

                llmCalls++;
                if (turn.PromptTokens.HasValue) { promptTokens += turn.PromptTokens.Value; hasPromptTokens = true; }
                if (turn.CompletionTokens.HasValue) { completionTokens += turn.CompletionTokens.Value; hasCompletionTokens = true; }
                if (turn.TotalTokens.HasValue) { totalTokens += turn.TotalTokens.Value; hasTotalTokens = true; }

                if (startedBubble)
                    ui.OnAssistantTurnEnd();

                // 紀錄 assistant message
                var assistantMsg = new JObject
                {
                    ["role"] = "assistant",
                    ["content"] = string.IsNullOrEmpty(turn.Content) ? null : (JToken)turn.Content
                };

                if (turn.ToolCalls.Count > 0)
                {
                    var tcArray = new JArray();
                    foreach (var tc in turn.ToolCalls)
                    {
                        tcArray.Add(new JObject
                        {
                            ["id"] = tc.Id,
                            ["type"] = "function",
                            ["function"] = new JObject
                            {
                                ["name"] = tc.Name,
                                ["arguments"] = tc.ArgumentsJson
                            }
                        });
                    }
                    assistantMsg["tool_calls"] = tcArray;
                }

                _messages.Add(assistantMsg);

                // 更新實際 API token 用量
                if (turn.TotalTokens.HasValue)
                {
                    _lastApiTotalTokens = turn.TotalTokens.Value;
                    _lastApiMessageCount = _messages.Count;
                }
                else if (turn.PromptTokens.HasValue)
                {
                    _lastApiTotalTokens = turn.PromptTokens.Value + (turn.CompletionTokens ?? EstimateMessageTokens(assistantMsg));
                    _lastApiMessageCount = _messages.Count;
                }
                ui.OnContextUsageChanged(GetContextUsage(profile));

                // 沒有任何工具呼叫 → 對話完成
                if (turn.ToolCalls.Count == 0)
                    return;

                // 逐一執行 tool_calls
                foreach (var tc in turn.ToolCalls)
                {
                    ct.ThrowIfCancellationRequested();
                    toolCallCount++;

                    bool argsValid = TryParseArgs(tc.ArgumentsJson, out JObject parsedArgs, out string parseError);
                    bool isMeta = _toolManager.IsMetaTool(tc.Name);
                    _toolManager.TryGetTool(tc.Name, out var toolInfo);
                    bool isWrite = isMeta
                        ? _toolManager.IsWriteMetaTool(tc.Name)
                        : (toolInfo != null && !toolInfo.ReadOnlyHint);

                    using Activity toolActivity = RevitMcpTelemetry.StartAgentActivity("mcp.tool_call", ActivityKind.Client);
                    if (toolActivity != null)
                    {
                        toolActivity.SetTag("mcp.tool.name", tc.Name);
                        toolActivity.SetTag("mcp.tool.is_meta", isMeta);
                        toolActivity.SetTag("mcp.tool.is_write", isWrite);
                        toolActivity.SetTag("mcp.tool.access_mode", isMeta ? "meta" : (toolInfo?.AccessModeLabel ?? "unknown"));
                        toolActivity.SetTag("mcp.tool.arguments_chars", tc.ArgumentsJson != null ? tc.ArgumentsJson.Length : 0);
                        toolActivity.SetTag("mcp.tool.approval", "not_required");
                    }

                    ui.OnToolCallStarted(tc.Id, tc.Name, tc.ArgumentsJson, isMeta, toolInfo);

                    string toolOutput;
                    bool isError = false;

                    try
                    {
                        if (!argsValid)
                        {
                            isError = true;
                            toolActivity?.SetTag("mcp.tool.invalid_arguments", true);
                            toolOutput = new JObject
                            {
                                ["error"] = $"工具參數 JSON 格式無效：{parseError}。請檢查參數格式後重試。",
                                ["rawArguments"] = tc.ArgumentsJson ?? ""
                            }.ToString(Formatting.Indented);
                        }
                        else if (isMeta)
                        {
                            if (isWrite)
                            {
                                bool yolo = isYoloEnabled != null && isYoloEnabled();
                                if (!yolo)
                                {
                                    var writeInfo = new McpToolInfo { Name = tc.Name, ReadOnlyHint = false, DestructiveHint = false };
                                    Stopwatch approvalWatch = Stopwatch.StartNew();
                                    bool approved = await ui.RequestToolApprovalAsync(tc.Name, tc.ArgumentsJson, writeInfo, ct).ConfigureAwait(false);
                                    approvalWatch.Stop();
                                    if (toolActivity != null)
                                    {
                                        toolActivity.SetTag("mcp.tool.approval_wait_ms", approvalWatch.ElapsedMilliseconds);
                                        toolActivity.SetTag("mcp.tool.approval", approved ? "allowed" : "denied");
                                    }
                                    if (!approved)
                                    {
                                        toolOutput = new JObject
                                        {
                                            ["rejectedByUser"] = true,
                                            ["message"] = "使用者拒絕建立／更新此 Skill。"
                                        }.ToString(Formatting.Indented);
                                        isError = true;
                                        if (toolActivity != null)
                                        {
                                            toolActivity.SetTag("mcp.tool.is_error", true);
                                            toolActivity.SetTag("mcp.tool.result_chars", toolOutput.Length);
                                            toolActivity.SetStatus(ActivityStatusCode.Error, "approval denied");
                                        }
                                        ui.OnToolCallCompleted(tc.Id, tc.Name, toolOutput, true);
                                        AppendToolMessage(tc.Id, toolOutput);
                                        continue;
                                    }
                                }
                                else
                                {
                                    toolActivity?.SetTag("mcp.tool.approval", "yolo");
                                }
                            }

                            toolOutput = _toolManager.ExecuteMetaTool(tc.Name, parsedArgs);
                            ui.OnToolsCountChanged(_toolManager.LoadedToolCount, _toolManager.TotalToolCount);
                        }
                        else
                        {
                            bool yolo = isYoloEnabled != null && isYoloEnabled();
                            if (!yolo)
                            {
                                Stopwatch approvalWatch = Stopwatch.StartNew();
                                bool approved = await ui.RequestToolApprovalAsync(tc.Name, tc.ArgumentsJson, toolInfo, ct).ConfigureAwait(false);
                                approvalWatch.Stop();
                                if (toolActivity != null)
                                {
                                    toolActivity.SetTag("mcp.tool.approval_wait_ms", approvalWatch.ElapsedMilliseconds);
                                    toolActivity.SetTag("mcp.tool.approval", approved ? "allowed" : "denied");
                                }
                                if (!approved)
                                {
                                    toolOutput = new JObject
                                    {
                                        ["rejectedByUser"] = true,
                                        ["message"] = "使用者拒絕執行此工具。請停止該操作或詢問使用者替代做法。"
                                    }.ToString(Formatting.Indented);
                                    isError = true;
                                    if (toolActivity != null)
                                    {
                                        toolActivity.SetTag("mcp.tool.is_error", true);
                                        toolActivity.SetTag("mcp.tool.result_chars", toolOutput.Length);
                                        toolActivity.SetStatus(ActivityStatusCode.Error, "approval denied");
                                    }
                                    ui.OnToolCallCompleted(tc.Id, tc.Name, toolOutput, true);
                                    AppendToolMessage(tc.Id, toolOutput);
                                    continue;
                                }
                            }
                            else
                            {
                                toolActivity?.SetTag("mcp.tool.approval", "yolo");
                            }

                            _toolManager.TouchLoadedTool(tc.Name);
                            McpToolCallResult callResult = await _mcpClient.CallToolAsync(tc.Name, parsedArgs, ct).ConfigureAwait(false);
                            toolOutput = callResult.Content ?? "";
                            isError = callResult.IsError;
                        }
                    }
                    catch (OperationCanceledException ex)
                    {
                        if (toolActivity != null)
                        {
                            toolActivity.SetTag("error.type", ex.GetType().FullName);
                            toolActivity.SetTag("revit_mcp.tool.cancelled", true);
                            toolActivity.SetStatus(ActivityStatusCode.Error, "cancelled");
                        }
                        throw;
                    }
                    catch (Exception ex)
                    {
                        isError = true;
                        toolOutput = new JObject { ["error"] = ex.Message }.ToString(Formatting.Indented);
                        RevitMcpTelemetry.MarkError(toolActivity, ex);
                    }

                    int rawOutputLength = toolOutput != null ? toolOutput.Length : 0;
                    bool truncated = rawOutputLength > MaxToolResultChars;
                    if (truncated)
                    {
                        toolOutput = toolOutput.Substring(0, MaxToolResultChars)
                            + $"\n\n[輸出過長已截斷，原長度 {rawOutputLength} 字元]";
                    }

                    if (toolActivity != null)
                    {
                        toolActivity.SetTag("mcp.tool.result_chars", rawOutputLength);
                        toolActivity.SetTag("mcp.tool.truncated", truncated);
                        toolActivity.SetTag("mcp.tool.is_error", isError);
                        if (isError)
                            toolActivity.SetStatus(ActivityStatusCode.Error, "tool returned error");
                        else
                            toolActivity.SetStatus(ActivityStatusCode.Ok);
                    }

                    ui.OnToolCallCompleted(tc.Id, tc.Name, toolOutput, isError);
                    AppendToolMessage(tc.Id, toolOutput);
                    ui.OnContextUsageChanged(GetContextUsage(profile));
                }
            }
            }
            catch (OperationCanceledException)
            {
                outcome = "cancelled";
                throw;
            }
            catch (Exception ex)
            {
                outcome = "error";
                RevitMcpTelemetry.MarkError(activity, ex);
                throw;
            }
            finally
            {
                if (activity != null)
                {
                    activity.SetTag("agent.message_count_after", _messages.Count);
                    activity.SetTag("agent.llm.calls", llmCalls);
                    activity.SetTag("agent.tool_call_count", toolCallCount);
                    activity.SetTag("agent.auto_compacted", autoCompacted);
                    if (hasPromptTokens) activity.SetTag("gen_ai.usage.input_tokens", promptTokens);
                    if (hasCompletionTokens) activity.SetTag("gen_ai.usage.output_tokens", completionTokens);
                    if (hasTotalTokens) activity.SetTag("gen_ai.usage.total_tokens", totalTokens);
                    activity.SetTag("agent.turn.outcome", outcome);
                    if (outcome == "completed")
                        activity.SetStatus(ActivityStatusCode.Ok);
                    else if (outcome == "cancelled")
                        activity.SetStatus(ActivityStatusCode.Error, "cancelled");
                    activity.Dispose();
                }
            }
        }

        private async Task<bool> CompactCoreAsync(
            AgentProviderProfile profile,
            IAgentUiCallbacks ui,
            bool isAuto,
            CancellationToken ct)
        {
            if (_messages.Count <= 3) return false;

            int beforeTokens = GetContextUsage(profile).UsedTokens;
            JObject systemMsg = _messages[0];

            // 找到保留尾端的起點：從最後一則 user 訊息開始保留（避免把 assistant.tool_calls 與 tool 結果拆散）
            int tailStart = -1;
            for (int i = _messages.Count - 1; i >= 1; i--)
            {
                if (string.Equals(_messages[i]["role"]?.Value<string>(), "user", StringComparison.OrdinalIgnoreCase))
                {
                    tailStart = i;
                    break;
                }
            }

            if (tailStart <= 1)
            {
                // 沒有足夠的歷史可壓縮
                return false;
            }

            var toSummarize = _messages.GetRange(1, tailStart - 1);
            var tailMessages = _messages.GetRange(tailStart, _messages.Count - tailStart);

            string transcript = BuildCompactionTranscript(toSummarize);
            string summaryText;

            try
            {
                var compactPrompt = new List<JObject>
                {
                    new JObject
                    {
                        ["role"] = "system",
                        ["content"] = "你是精準的對話壓縮助手。請將以下 Revit BIM 工作對話濃縮成條列式繁體中文摘要，保留：\n" +
                                      "1. 使用者的核心目標與限制條件\n" +
                                      "2. 已查詢確認的模型事實（ElementId、樓層、視圖、房間、數量、尺寸等精確數值）\n" +
                                      "3. 已執行完成的修改動作\n" +
                                      "4. 尚未完成的後續步驟\n" +
                                      "請精簡扼要，不要重複原始 JSON。"
                    },
                    new JObject
                    {
                        ["role"] = "user",
                        ["content"] = transcript
                    }
                };

                var summaryTurn = await _llmClient.SendChatAsync(profile, compactPrompt, null, null, ct).ConfigureAwait(false);
                summaryText = string.IsNullOrWhiteSpace(summaryTurn.Content)
                    ? "（先前對話已濃縮，請依目前上下文繼續。）"
                    : summaryTurn.Content.Trim();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 若呼叫摘要 API 失敗，改以純文字截斷摘要作為安全退路，避免上下文爆掉無法繼續
                summaryText = "（自動摘要 API 暫時無法回應，已保留最近對話並略過較早細節。）";
            }

            _messages.Clear();
            _messages.Add(systemMsg);
            _messages.Add(new JObject
            {
                ["role"] = "user",
                ["content"] = "[先前對話壓縮摘要]\n" + summaryText
            });
            _messages.Add(new JObject
            {
                ["role"] = "assistant",
                ["content"] = "已接收先前對話摘要，我會接續目前進度協助您。"
            });
            _messages.AddRange(tailMessages);

            _lastApiTotalTokens = null;
            _lastApiMessageCount = 0;

            var afterSnap = GetContextUsage(profile);
            ui.OnContextCompacted(beforeTokens, afterSnap.UsedTokens, isAuto);
            ui.OnContextUsageChanged(afterSnap);
            return true;
        }

        private static string BuildCompactionTranscript(List<JObject> messages)
        {
            var sb = new StringBuilder();
            foreach (var msg in messages)
            {
                string role = msg["role"]?.Value<string>() ?? "unknown";
                string content = msg["content"]?.Value<string>() ?? "";

                if (content.Length > 1800)
                    content = content.Substring(0, 1800) + "…[截斷]";

                if (role == "assistant" && msg["tool_calls"] is JArray tcs && tcs.Count > 0)
                {
                    string names = string.Join(", ", tcs.Select(t => t["function"]?["name"]?.Value<string>() ?? ""));
                    sb.AppendLine($"[assistant] {content} (呼叫工具: {names})");
                }
                else
                {
                    sb.AppendLine($"[{role}] {content}");
                }

                if (sb.Length > 32000)
                {
                    sb.AppendLine("…[更早紀錄省略]");
                    break;
                }
            }
            return sb.ToString();
        }

        private void AppendToolMessage(string toolCallId, string content)
        {
            _messages.Add(new JObject
            {
                ["role"] = "tool",
                ["tool_call_id"] = toolCallId,
                ["content"] = content ?? ""
            });
        }

        private static int EstimateTotalTokens(IList<JObject> messages, JArray activeTools)
        {
            int total = 0;
            foreach (var m in messages)
                total += EstimateMessageTokens(m);
            if (activeTools != null && activeTools.Count > 0)
                total += EstimateTextTokens(activeTools.ToString(Formatting.None));
            return total;
        }

        private static int EstimateMessageTokens(JObject msg)
        {
            if (msg == null) return 0;
            return 6 + EstimateTextTokens(msg.ToString(Formatting.None));
        }

        private static int EstimateTextTokens(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            double tokens = 0;
            foreach (char c in text)
            {
                // CJK 字元約 1.5 token，ASCII/英數約 0.28 token
                tokens += (c >= 0x2E80) ? 1.5 : 0.28;
            }
            return (int)Math.Ceiling(tokens);
        }

        private static bool TryParseArgs(string json, out JObject parsed, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(json))
            {
                parsed = new JObject();
                return true;
            }
            try
            {
                parsed = JObject.Parse(json);
                return true;
            }
            catch (Exception ex)
            {
                parsed = new JObject();
                error = ex.Message;
                return false;
            }
        }

        private string ExpandSlashSkillHint(string userMessage)
        {
            var knowledge = _toolManager.Knowledge;
            if (knowledge == null) return userMessage;

            string trimmed = userMessage.Trim();
            if (!trimmed.StartsWith("/", StringComparison.Ordinal) || trimmed.Length < 2)
                return userMessage;

            int spaceIdx = trimmed.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
            string skillId = spaceIdx > 0 ? trimmed.Substring(1, spaceIdx - 1) : trimmed.Substring(1);
            if (knowledge.TryFindSkill(skillId, out var entry))
            {
                return userMessage + $"\n\n[系統提示：使用者呼叫了技能 /{entry.Id}，請先用 read_knowledge(type=\"skill\", id=\"{entry.Id}\") 讀取完整流程並依序執行。]";
            }

            return userMessage;
        }

        private static string BuildSystemPrompt()
        {
            return
                "你是內建於 Autodesk Revit 的 BIM AI 助手，透過標準 MCP 工具查詢與操作目前開啟的 Revit 模型。\n" +
                "重要規則：\n" +
                "1. 本環境採「隨需載入」：\n" +
                "   - 知識庫（search_knowledge / read_knowledge / save_skill）：內含專案與個人 BIM 工作流 Skills 與 Domain SOP（法規檢核、算量、出圖、標註、防排煙、避難步行距離、API 踩坑注意事項）。遇到專業工作流或複雜任務時，請先用 search_knowledge 查找並用 read_knowledge 閱讀 SOP；若使用者要將流程存成自訂 Skill，可用 save_skill 建立並立即生效。\n" +
                "   - 工具索引（list_tool_categories / search_tools / load_tools）：要操作 Revit 時，先用 search_tools 找工具，再用 load_tools 載入（回傳會附帶完整參數 Schema），載入後即可直接呼叫。\n" +
                "2. 不要猜測未載入的工具名稱或參數格式；若搜尋不到，可改換關鍵字或呼叫 list_tool_categories。\n" +
                "3. 資料誠實：回答中的所有 ElementId、名稱、樓層、數量、面積、尺寸皆須來自工具實際回傳，不可憑空捏造。\n" +
                "4. 請優先以繁體中文簡潔回覆使用者，並清楚說明已執行的操作與結果。";
        }
    }
}
