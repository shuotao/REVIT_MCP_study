using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCP.Core;

namespace RevitMCP.Agent
{
    public class McpToolInfo
    {
        public string Name { get; set; } = "";
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public JObject InputSchema { get; set; } = new JObject();
        public bool ReadOnlyHint { get; set; }
        public bool DestructiveHint { get; set; }

        public string AccessModeLabel
        {
            get
            {
                if (DestructiveHint) return "destructive";
                if (ReadOnlyHint) return "read-only";
                return "write";
            }
        }
    }

    public class McpToolCallResult
    {
        public bool IsError { get; set; }
        public string Content { get; set; } = "";
    }

    /// <summary>
    /// 標準 MCP (Model Context Protocol) JSON-RPC 2.0 over stdio 客戶端。
    /// 直接啟動並對接專案的 Node.js MCP-Server，完全複用所有已註冊工具與驗證邏輯。
    /// </summary>
    public class McpStdioClient : IDisposable
    {
        private Process _process;
        private StreamWriter _stdin;
        private CancellationTokenSource _readLoopCts;
        private int _nextId;
        private readonly object _writeLock = new object();
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JToken>> _pending
            = new ConcurrentDictionary<int, TaskCompletionSource<JToken>>();

        public bool IsConnected => _process != null && !_process.HasExited;
        public IReadOnlyList<McpToolInfo> Tools { get; private set; } = Array.Empty<McpToolInfo>();

        public event Action<string> StatusLog;
        public event Action Disconnected;

        public async Task<IReadOnlyList<McpToolInfo>> ConnectAsync(
            string nodePath,
            string mcpServerScriptPath,
            int revitPort,
            CancellationToken ct = default)
        {
            Disconnect();

            if (string.IsNullOrWhiteSpace(mcpServerScriptPath) || !File.Exists(mcpServerScriptPath))
            {
                throw new FileNotFoundException(
                    $"找不到 MCP Server 腳本：{mcpServerScriptPath}。請確認已執行 MCP-Server 的 npm run build，或在設定中指定正確路徑。");
            }

            string nodeExe = string.IsNullOrWhiteSpace(nodePath) ? "node" : nodePath.Trim();

            var psi = new ProcessStartInfo
            {
                FileName = nodeExe,
                Arguments = $"\"{mcpServerScriptPath}\"",
                WorkingDirectory = Path.GetDirectoryName(mcpServerScriptPath) ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            psi.EnvironmentVariables["REVIT_MCP_PORT"] = revitPort.ToString();
            psi.EnvironmentVariables["MCP_PROFILE"] = "full";

            _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _process.Exited += OnProcessExited;

            if (!_process.Start())
            {
                throw new InvalidOperationException($"無法啟動 Node.js 行程：{nodeExe}");
            }

            // 必須使用無 BOM 的 UTF-8，否則 Node 端的 JSON-RPC 解析會失敗
            _stdin = new StreamWriter(_process.StandardInput.BaseStream, new UTF8Encoding(false))
            {
                AutoFlush = true,
                NewLine = "\n"
            };

            _readLoopCts = new CancellationTokenSource();
            _ = Task.Run(() => ReadStdoutLoopAsync(_process.StandardOutput, _readLoopCts.Token));
            _ = Task.Run(() => ReadStderrLoopAsync(_process.StandardError, _readLoopCts.Token));

            // 1. MCP initialize handshake
            var initParams = new JObject
            {
                ["protocolVersion"] = "2024-11-05",
                ["capabilities"] = new JObject(),
                ["clientInfo"] = new JObject
                {
                    ["name"] = "revit-builtin-agent",
                    ["version"] = "1.0.0"
                }
            };

            await SendRequestAsync("initialize", initParams, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);

            // 2. notifications/initialized
            SendNotification("notifications/initialized", new JObject());

            // 3. tools/list
            JToken toolsResp = await SendRequestAsync("tools/list", new JObject(), TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            Tools = ParseTools(toolsResp);
            StatusLog?.Invoke($"已連上 MCP Server，共發現 {Tools.Count} 支工具");

            return Tools;
        }

        public async Task<McpToolCallResult> CallToolAsync(
            string toolName,
            JObject arguments,
            CancellationToken ct = default)
        {
            if (!IsConnected)
                throw new InvalidOperationException("尚未連上 MCP Server。");

            var callParams = new JObject
            {
                ["name"] = toolName,
                ["arguments"] = arguments ?? new JObject()
            };

            JToken result = await SendRequestAsync("tools/call", callParams, TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);

            bool isError = result?["isError"]?.Value<bool>() ?? false;
            var sb = new StringBuilder();
            var contentArray = result?["content"] as JArray;
            if (contentArray != null)
            {
                foreach (JToken item in contentArray)
                {
                    string type = item["type"]?.Value<string>() ?? "";
                    if (type == "text")
                    {
                        if (sb.Length > 0) sb.AppendLine();
                        sb.Append(item["text"]?.Value<string>() ?? "");
                    }
                    else if (type == "image")
                    {
                        string mime = item["mimeType"]?.Value<string>() ?? "image/png";
                        int len = item["data"]?.Value<string>()?.Length ?? 0;
                        if (sb.Length > 0) sb.AppendLine();
                        sb.Append($"[回傳圖片: {mime}, base64 長度 {len}]");
                    }
                    else
                    {
                        if (sb.Length > 0) sb.AppendLine();
                        sb.Append(item.ToString(Formatting.None));
                    }
                }
            }
            else if (result != null)
            {
                sb.Append(result.ToString(Formatting.Indented));
            }

            return new McpToolCallResult
            {
                IsError = isError,
                Content = sb.ToString()
            };
        }

        private async Task<JToken> SendRequestAsync(string method, JObject parameters, TimeSpan timeout, CancellationToken ct)
        {
            if (!IsConnected)
                throw new InvalidOperationException("MCP Server 行程未運行。");

            int id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<JToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;

            var req = new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters ?? new JObject()
            };

            try
            {
                WriteLine(req.ToString(Formatting.None));
            }
            catch
            {
                _pending.TryRemove(id, out _);
                throw;
            }

            using (var timeoutCts = new CancellationTokenSource(timeout))
            using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token))
            using (linkedCts.Token.Register(() =>
            {
                if (_pending.TryRemove(id, out var removed))
                {
                    if (ct.IsCancellationRequested)
                        removed.TrySetCanceled(ct);
                    else
                        removed.TrySetException(new TimeoutException($"MCP 請求 '{method}' 逾時（{timeout.TotalSeconds:0} 秒）。"));
                }
            }))
            {
                return await tcs.Task.ConfigureAwait(false);
            }
        }

        private void SendNotification(string method, JObject parameters)
        {
            var note = new JObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = method,
                ["params"] = parameters ?? new JObject()
            };
            WriteLine(note.ToString(Formatting.None));
        }

        private void WriteLine(string jsonLine)
        {
            lock (_writeLock)
            {
                if (_stdin == null)
                    throw new InvalidOperationException("MCP Server stdin 尚未初始化。");
                _stdin.WriteLine(jsonLine);
            }
        }

        private async Task ReadStdoutLoopAsync(StreamReader reader, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    string line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    JObject msg;
                    try
                    {
                        msg = JObject.Parse(line);
                    }
                    catch
                    {
                        continue;
                    }

                    JToken idToken = msg["id"];
                    if (idToken != null && idToken.Type == JTokenType.Integer)
                    {
                        int id = idToken.Value<int>();
                        if (_pending.TryRemove(id, out var tcs))
                        {
                            JToken err = msg["error"];
                            if (err != null && err.Type != JTokenType.Null)
                            {
                                string errMsg = err["message"]?.Value<string>() ?? err.ToString(Formatting.None);
                                tcs.TrySetException(new Exception($"MCP 錯誤：{errMsg}"));
                            }
                            else
                            {
                                tcs.TrySetResult(msg["result"]);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                    Logger.Error($"MCP stdout 讀取迴圈中止: {ex.Message}");
            }
            finally
            {
                FailAllPending(new IOException("MCP Server 連線已中斷。"));
            }
        }

        private async Task ReadStderrLoopAsync(StreamReader reader, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    string line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null) break;
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        Logger.Info($"[MCP-Stdio] {line}");
                    }
                }
            }
            catch { }
        }

        private void OnProcessExited(object sender, EventArgs e)
        {
            FailAllPending(new IOException("MCP Server 行程已結束。"));
            Disconnected?.Invoke();
        }

        private void FailAllPending(Exception ex)
        {
            foreach (var kv in _pending)
            {
                if (_pending.TryRemove(kv.Key, out var tcs))
                    tcs.TrySetException(ex);
            }
        }

        private static IReadOnlyList<McpToolInfo> ParseTools(JToken toolsResponse)
        {
            var list = new List<McpToolInfo>();
            var arr = toolsResponse?["tools"] as JArray;
            if (arr == null) return list;

            foreach (JToken token in arr)
            {
                string name = token["name"]?.Value<string>();
                if (string.IsNullOrWhiteSpace(name)) continue;

                var annotations = token["annotations"] as JObject;
                list.Add(new McpToolInfo
                {
                    Name = name,
                    Title = annotations?["title"]?.Value<string>() ?? token["title"]?.Value<string>() ?? "",
                    Description = token["description"]?.Value<string>() ?? "",
                    InputSchema = token["inputSchema"] as JObject ?? new JObject { ["type"] = "object", ["properties"] = new JObject() },
                    ReadOnlyHint = annotations?["readOnlyHint"]?.Value<bool>() ?? false,
                    DestructiveHint = annotations?["destructiveHint"]?.Value<bool>() ?? false
                });
            }

            return list;
        }

        public void Disconnect()
        {
            try { _readLoopCts?.Cancel(); } catch { }
            try { _readLoopCts?.Dispose(); } catch { }
            _readLoopCts = null;

            lock (_writeLock)
            {
                try { _stdin?.Close(); } catch { }
                try { _stdin?.Dispose(); } catch { }
                _stdin = null;
            }

            var proc = _process;
            _process = null;
            if (proc != null)
            {
                try
                {
                    proc.Exited -= OnProcessExited;
                    if (!proc.HasExited)
                    {
                        if (!proc.WaitForExit(1500))
                        {
                            proc.Kill();
                        }
                    }
                }
                catch { }
                finally
                {
                    try { proc.Dispose(); } catch { }
                }
            }

            FailAllPending(new OperationCanceledException("MCP 連線已關閉。"));
        }

        public void Dispose() => Disconnect();
    }
}
