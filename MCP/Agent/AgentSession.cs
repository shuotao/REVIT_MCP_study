using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Agent
{
    public interface IAgentUiCallbacks
    {
        void OnAssistantTurnStart();
        void OnAssistantTextDelta(string delta);
        void OnAssistantTurnEnd();
        void OnToolCallStarted(string callId, string toolName, string argumentsJson, bool isMetaTool, McpToolInfo toolInfo);
        void OnToolCallCompleted(string callId, string toolName, string resultText, bool isError);
        Task<bool> RequestToolApprovalAsync(string toolName, string argumentsJson, McpToolInfo toolInfo, CancellationToken ct);
        void OnToolsCountChanged(int loadedCount, int totalCount);
    }

    /// <summary>
    /// 管理單一對話工作階段的訊息歷史與多輪 Tool Calling 迴圈。
    /// </summary>
    public class AgentSession
    {
        private const int MaxToolResultChars = 24000;

        private readonly McpStdioClient _mcpClient;
        private readonly OnDemandToolManager _toolManager;
        private readonly OpenAiCompatClient _llmClient;
        private readonly List<JObject> _messages = new List<JObject>();

        public AgentSession(McpStdioClient mcpClient, OnDemandToolManager toolManager, OpenAiCompatClient llmClient)
        {
            _mcpClient = mcpClient ?? throw new ArgumentNullException(nameof(mcpClient));
            _toolManager = toolManager ?? throw new ArgumentNullException(nameof(toolManager));
            _llmClient = llmClient ?? throw new ArgumentNullException(nameof(llmClient));
            Reset();
        }

        public void Reset()
        {
            _messages.Clear();
            _toolManager.ClearLoadedTools();
            _messages.Add(new JObject
            {
                ["role"] = "system",
                ["content"] = BuildSystemPrompt()
            });
        }

        public async Task RunUserTurnAsync(
            string userMessage,
            AgentProviderProfile profile,
            AgentPermissionMode permissionMode,
            int maxSteps,
            IAgentUiCallbacks ui,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(userMessage)) return;

            _messages.Add(new JObject
            {
                ["role"] = "user",
                ["content"] = userMessage
            });

            int steps = Math.Max(1, maxSteps);
            for (int step = 0; step < steps; step++)
            {
                ct.ThrowIfCancellationRequested();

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

                // 沒有任何工具呼叫 → 對話完成
                if (turn.ToolCalls.Count == 0)
                    return;

                // 逐一執行 tool_calls
                foreach (var tc in turn.ToolCalls)
                {
                    ct.ThrowIfCancellationRequested();

                    JObject parsedArgs = TryParseArgs(tc.ArgumentsJson);
                    bool isMeta = _toolManager.IsMetaTool(tc.Name);
                    _toolManager.TryGetTool(tc.Name, out var toolInfo);

                    ui.OnToolCallStarted(tc.Id, tc.Name, tc.ArgumentsJson, isMeta, toolInfo);

                    string toolOutput;
                    bool isError = false;

                    try
                    {
                        if (isMeta)
                        {
                            toolOutput = _toolManager.ExecuteMetaTool(tc.Name, parsedArgs);
                            ui.OnToolsCountChanged(_toolManager.LoadedToolCount, _toolManager.TotalToolCount);
                        }
                        else
                        {
                            bool needsApproval = ShouldRequestApproval(permissionMode, toolInfo);
                            if (needsApproval)
                            {
                                bool approved = await ui.RequestToolApprovalAsync(tc.Name, tc.ArgumentsJson, toolInfo, ct).ConfigureAwait(false);
                                if (!approved)
                                {
                                    toolOutput = new JObject
                                    {
                                        ["rejectedByUser"] = true,
                                        ["message"] = "使用者拒絕執行此工具。請停止該操作或詢問使用者替代做法。"
                                    }.ToString(Formatting.Indented);
                                    isError = true;
                                    ui.OnToolCallCompleted(tc.Id, tc.Name, toolOutput, true);
                                    AppendToolMessage(tc.Id, toolOutput);
                                    continue;
                                }
                            }

                            _toolManager.TouchLoadedTool(tc.Name);
                            McpToolCallResult callResult = await _mcpClient.CallToolAsync(tc.Name, parsedArgs, ct).ConfigureAwait(false);
                            toolOutput = callResult.Content ?? "";
                            isError = callResult.IsError;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        isError = true;
                        toolOutput = new JObject { ["error"] = ex.Message }.ToString(Formatting.Indented);
                    }

                    if (toolOutput.Length > MaxToolResultChars)
                    {
                        toolOutput = toolOutput.Substring(0, MaxToolResultChars)
                            + $"\n\n[輸出過長已截斷，原長度 {toolOutput.Length} 字元]";
                    }

                    ui.OnToolCallCompleted(tc.Id, tc.Name, toolOutput, isError);
                    AppendToolMessage(tc.Id, toolOutput);
                }
            }

            // 達到最大步數上限
            ui.OnAssistantTurnStart();
            ui.OnAssistantTextDelta($"（已達單次對話最大工具呼叫步數上限 {steps} 步，請輸入指令繼續。）");
            ui.OnAssistantTurnEnd();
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

        private static bool ShouldRequestApproval(AgentPermissionMode mode, McpToolInfo info)
        {
            switch (mode)
            {
                case AgentPermissionMode.AutoAll:
                    return false;
                case AgentPermissionMode.ConfirmAll:
                    return true;
                case AgentPermissionMode.ReadAutoWriteConfirm:
                default:
                    // 若無標記或非唯讀或具破壞性，一律要求確認
                    if (info == null) return true;
                    return !info.ReadOnlyHint || info.DestructiveHint;
            }
        }

        private static JObject TryParseArgs(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new JObject();
            try
            {
                return JObject.Parse(json);
            }
            catch
            {
                return new JObject();
            }
        }

        private static string BuildSystemPrompt()
        {
            return
                "你是內建於 Autodesk Revit 的 BIM AI 助手，透過標準 MCP 工具查詢與操作目前開啟的 Revit 模型。\n" +
                "重要規則：\n" +
                "1. 本環境採「隨需載入工具」：初始僅提供 list_tool_categories、search_tools、load_tools 三支搜尋/載入工具。\n" +
                "   要查詢或修改 Revit 模型時，請先用 search_tools（中英文關鍵字皆可）找到合適工具，再用 load_tools 載入，載入後即可直接呼叫。\n" +
                "2. 不要猜測未載入的工具名稱或參數格式；若搜尋不到，可改換關鍵字或呼叫 list_tool_categories。\n" +
                "3. 資料誠實：回答中的所有 ElementId、名稱、樓層、數量、面積、尺寸皆須來自工具實際回傳，不可憑空捏造。\n" +
                "4. 請優先以繁體中文簡潔回覆使用者，並清楚說明已執行的操作與結果。";
        }
    }
}
