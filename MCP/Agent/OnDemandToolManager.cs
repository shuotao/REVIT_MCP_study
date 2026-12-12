using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Agent
{
    /// <summary>
    /// 隨需載入工具管理器：
    /// 保留全部 MCP 工具的輕量索引，只對 LLM 暴露 3 支 Meta-Tools（list_tool_categories / search_tools / load_tools）
    /// 與目前已動態掛載的工具 Schema，避免 262 支工具同時塞爆 Context。
    /// </summary>
    public class OnDemandToolManager
    {
        public const string MetaListCategories = "list_tool_categories";
        public const string MetaSearchTools = "search_tools";
        public const string MetaLoadTools = "load_tools";

        private readonly Dictionary<string, McpToolInfo> _allTools = new Dictionary<string, McpToolInfo>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _toolCategories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<string> _loadedOrder = new LinkedList<string>();
        private readonly HashSet<string> _loadedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly KnowledgeIndexManager _knowledge;
        private int _maxLoadedTools;

        public OnDemandToolManager(int maxLoadedTools = 20, KnowledgeIndexManager knowledge = null)
        {
            _maxLoadedTools = Math.Max(3, maxLoadedTools);
            _knowledge = knowledge;
        }

        public KnowledgeIndexManager Knowledge => _knowledge;

        public int TotalToolCount => _allTools.Count;
        public int LoadedToolCount => _loadedSet.Count;
        public IReadOnlyCollection<string> LoadedToolNames => _loadedSet;

        public void SetMaxLoadedTools(int max)
        {
            _maxLoadedTools = Math.Max(3, max);
            TrimToLimit();
        }

        public void LoadCatalog(IEnumerable<McpToolInfo> tools)
        {
            _allTools.Clear();
            _toolCategories.Clear();
            _loadedOrder.Clear();
            _loadedSet.Clear();

            if (tools == null) return;
            foreach (var tool in tools)
            {
                if (string.IsNullOrWhiteSpace(tool?.Name)) continue;
                _allTools[tool.Name] = tool;
                _toolCategories[tool.Name] = InferCategory(tool.Name);
            }
        }

        public void ClearLoadedTools()
        {
            _loadedOrder.Clear();
            _loadedSet.Clear();
        }

        public bool IsMetaTool(string name)
        {
            return string.Equals(name, MetaListCategories, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, MetaSearchTools, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, MetaLoadTools, StringComparison.OrdinalIgnoreCase)
                || (_knowledge != null && _knowledge.IsKnowledgeMetaTool(name));
        }

        public bool IsWriteMetaTool(string name)
        {
            return _knowledge != null && _knowledge.IsWriteKnowledgeTool(name);
        }

        public void RestoreLoadedTools(IEnumerable<string> names)
        {
            ClearLoadedTools();
            if (names == null) return;
            foreach (string n in names)
            {
                if (!string.IsNullOrWhiteSpace(n) && _allTools.TryGetValue(n, out var info))
                    AddOrTouchLoaded(info.Name);
            }
            TrimToLimit();
        }

        public bool TryGetTool(string name, out McpToolInfo info)
        {
            return _allTools.TryGetValue(name, out info);
        }

        public void TouchLoadedTool(string name)
        {
            if (!_loadedSet.Contains(name)) return;
            var node = _loadedOrder.Find(name);
            if (node != null)
            {
                _loadedOrder.Remove(node);
                _loadedOrder.AddLast(node);
            }
        }

        /// <summary>
        /// 執行內建 Meta-Tool，回傳精簡 JSON 字串給 LLM。
        /// </summary>
        public string ExecuteMetaTool(string name, JObject args)
        {
            args = args ?? new JObject();

            if (_knowledge != null && _knowledge.IsKnowledgeMetaTool(name))
            {
                return _knowledge.ExecuteMetaTool(name, args);
            }

            if (string.Equals(name, MetaListCategories, StringComparison.OrdinalIgnoreCase))
            {
                var groups = _allTools.Values
                    .GroupBy(t => _toolCategories[t.Name])
                    .OrderByDescending(g => g.Count())
                    .Select(g => new JObject
                    {
                        ["category"] = g.Key,
                        ["count"] = g.Count(),
                        ["samples"] = new JArray(g.Take(5).Select(t => t.Name))
                    });

                return new JObject
                {
                    ["totalTools"] = _allTools.Count,
                    ["loadedTools"] = _loadedSet.Count,
                    ["categories"] = new JArray(groups)
                }.ToString(Formatting.Indented);
            }

            if (string.Equals(name, MetaSearchTools, StringComparison.OrdinalIgnoreCase))
            {
                string query = args["query"]?.Value<string>() ?? "";
                string category = args["category"]?.Value<string>() ?? "";
                int limit = args["limit"]?.Value<int?>() ?? 15;
                limit = Math.Max(1, Math.Min(30, limit));

                var matches = SearchTools(query, category, limit);
                var arr = new JArray(matches.Select(t => new JObject
                {
                    ["name"] = t.Name,
                    ["title"] = t.Title,
                    ["category"] = _toolCategories[t.Name],
                    ["mode"] = t.AccessModeLabel,
                    ["loaded"] = _loadedSet.Contains(t.Name),
                    ["summary"] = Truncate(t.Description, 140)
                }));

                return new JObject
                {
                    ["query"] = query,
                    ["matched"] = arr.Count,
                    ["tools"] = arr,
                    ["hint"] = "請用 load_tools 載入需要的工具名稱，載入後即可直接呼叫。"
                }.ToString(Formatting.Indented);
            }

            if (string.Equals(name, MetaLoadTools, StringComparison.OrdinalIgnoreCase))
            {
                var namesToken = args["names"] as JArray;
                var loaded = new List<string>();
                var notFound = new List<string>();
                var loadedSchemas = new JObject();

                if (namesToken != null)
                {
                    foreach (var item in namesToken)
                    {
                        string toolName = item?.Value<string>()?.Trim();
                        if (string.IsNullOrWhiteSpace(toolName)) continue;

                        if (_allTools.TryGetValue(toolName, out var info))
                        {
                            AddOrTouchLoaded(info.Name);
                            loaded.Add(info.Name);
                            loadedSchemas[info.Name] = new JObject
                            {
                                ["description"] = string.IsNullOrWhiteSpace(info.Description) ? info.Title : info.Description,
                                ["mode"] = info.AccessModeLabel,
                                ["inputSchema"] = SanitizeSchema(info.InputSchema)
                            };
                        }
                        else
                        {
                            notFound.Add(toolName);
                        }
                    }
                }

                TrimToLimit();

                return new JObject
                {
                    ["loaded"] = new JArray(loaded),
                    ["notFound"] = new JArray(notFound),
                    ["schemas"] = loadedSchemas,
                    ["activeLoadedCount"] = _loadedSet.Count,
                    ["maxLoadedTools"] = _maxLoadedTools,
                    ["activeTools"] = new JArray(_loadedOrder)
                }.ToString(Formatting.Indented);
            }

            return new JObject { ["error"] = $"未知的 meta-tool：{name}" }.ToString();
        }

        /// <summary>
        /// 產生目前要送給 OpenAI-compatible API 的 tools 陣列（3 支 Meta-Tools + 目前已載入的 MCP 工具）。
        /// </summary>
        public JArray GetActiveOpenAiTools()
        {
            var result = new JArray
            {
                BuildFunctionTool(
                    MetaListCategories,
                    "列出所有可用的 Revit MCP 工具分類、數量與範例工具名稱。不知道要搜尋什麼關鍵字時先呼叫此工具。",
                    new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject()
                    }),
                BuildFunctionTool(
                    MetaSearchTools,
                    "依中英文關鍵字或分類搜尋可用的 Revit MCP 工具，回傳名稱、簡介與讀寫標記。找到後請用 load_tools 載入再呼叫。",
                    new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["query"] = new JObject
                            {
                                ["type"] = "string",
                                ["description"] = "搜尋關鍵字（支援中英文、空格分隔多關鍵字，例如 'wall create'、'房間'、'sheet'、'level'）"
                            },
                            ["category"] = new JObject
                            {
                                ["type"] = "string",
                                ["description"] = "選填，限定搜尋特定分類（可用 list_tool_categories 取得）"
                            },
                            ["limit"] = new JObject
                            {
                                ["type"] = "integer",
                                ["description"] = "最多回傳筆數（預設 15，上限 30）"
                            }
                        }
                    }),
                BuildFunctionTool(
                    MetaLoadTools,
                    "將指定名稱的 Revit MCP 工具完整參數 Schema 載入到目前對話中，載入後下一輪即可直接呼叫該工具。",
                    new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["names"] = new JObject
                            {
                                ["type"] = "array",
                                ["items"] = new JObject { ["type"] = "string" },
                                ["description"] = "要載入的 MCP 工具名稱陣列（一次建議載入 1~8 支）"
                            }
                        },
                        ["required"] = new JArray("names")
                    })
            };

            if (_knowledge != null)
            {
                foreach (var kTool in _knowledge.GetMetaToolDefinitions())
                    result.Add(kTool);
            }

            foreach (string toolName in _loadedOrder)
            {
                if (_allTools.TryGetValue(toolName, out var info))
                {
                    result.Add(BuildFunctionTool(
                        info.Name,
                        string.IsNullOrWhiteSpace(info.Description) ? info.Title : info.Description,
                        SanitizeSchema(info.InputSchema)));
                }
            }

            return result;
        }

        private List<McpToolInfo> SearchTools(string query, string category, int limit)
        {
            IEnumerable<McpToolInfo> candidates = _allTools.Values;

            if (!string.IsNullOrWhiteSpace(category))
            {
                string catTrim = category.Trim();
                candidates = candidates.Where(t =>
                    string.Equals(_toolCategories[t.Name], catTrim, StringComparison.OrdinalIgnoreCase)
                    || _toolCategories[t.Name].IndexOf(catTrim, StringComparison.OrdinalIgnoreCase) >= 0);
            }

            string[] tokens = (query ?? "")
                .Split(new[] { ' ', '\t', ',', '、', '/', '_' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToArray();

            if (tokens.Length == 0)
            {
                return candidates.OrderBy(t => t.Name).Take(limit).ToList();
            }

            var scored = new List<Tuple<McpToolInfo, int>>();
            foreach (var tool in candidates)
            {
                int score = 0;
                string nameLower = tool.Name.ToLowerInvariant();
                string titleLower = (tool.Title ?? "").ToLowerInvariant();
                string descLower = (tool.Description ?? "").ToLowerInvariant();
                string catLower = _toolCategories[tool.Name].ToLowerInvariant();

                if (string.Equals(tool.Name, query.Trim(), StringComparison.OrdinalIgnoreCase))
                    score += 100;

                foreach (string tok in tokens)
                {
                    string t = tok.ToLowerInvariant();
                    if (nameLower.Contains(t)) score += 20;
                    if (titleLower.Contains(t)) score += 12;
                    if (catLower.Contains(t)) score += 8;
                    if (descLower.Contains(t)) score += 5;
                }

                if (score > 0)
                    scored.Add(Tuple.Create(tool, score));
            }

            return scored
                .OrderByDescending(x => x.Item2)
                .ThenBy(x => x.Item1.Name, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .Select(x => x.Item1)
                .ToList();
        }

        private void AddOrTouchLoaded(string canonicalName)
        {
            if (_loadedSet.Contains(canonicalName))
            {
                TouchLoadedTool(canonicalName);
                return;
            }
            _loadedSet.Add(canonicalName);
            _loadedOrder.AddLast(canonicalName);
        }

        private void TrimToLimit()
        {
            while (_loadedOrder.Count > _maxLoadedTools)
            {
                string oldest = _loadedOrder.First.Value;
                _loadedOrder.RemoveFirst();
                _loadedSet.Remove(oldest);
            }
        }

        private static JObject BuildFunctionTool(string name, string description, JObject parameters)
        {
            return new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = name,
                    ["description"] = description ?? "",
                    ["parameters"] = parameters
                }
            };
        }

        private static JObject SanitizeSchema(JObject raw)
        {
            var copy = raw != null ? (JObject)raw.DeepClone() : new JObject();
            if (copy["type"] == null)
                copy["type"] = "object";
            if (copy["properties"] == null && string.Equals(copy["type"]?.Value<string>(), "object", StringComparison.OrdinalIgnoreCase))
                copy["properties"] = new JObject();

            // 移除部分 OpenAI-compatible 端點不接受的頂層 $schema，並遞迴補齊缺 items 的 array 定義
            copy.Remove("$schema");
            FixNestedSchemas(copy);
            return copy;
        }

        private static void FixNestedSchemas(JToken token)
        {
            if (token is JObject obj)
            {
                string type = obj["type"]?.Value<string>();
                if (string.Equals(type, "array", StringComparison.OrdinalIgnoreCase) && obj["items"] == null)
                {
                    obj["items"] = new JObject { ["type"] = "string" };
                }
                foreach (var prop in obj.Properties())
                {
                    FixNestedSchemas(prop.Value);
                }
            }
            else if (token is JArray arr)
            {
                foreach (var item in arr)
                    FixNestedSchemas(item);
            }
        }

        private static string Truncate(string text, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            string clean = text.Replace("\r", " ").Replace("\n", " ").Trim();
            return clean.Length <= maxLen ? clean : clean.Substring(0, maxLen) + "…";
        }

        private static string InferCategory(string toolName)
        {
            string n = toolName.ToLowerInvariant();
            if (n.StartsWith("rfa_")) return "rfa-family";
            if (n.Contains("camera") || n.Contains("keyplan") || n.Contains("key_plan")) return "camera";
            if (n.Contains("wall")) return "wall";
            if (n.Contains("room") || n.Contains("finish")) return "room";
            if (n.Contains("door") || n.Contains("window") || n.Contains("opening")) return "door-window";
            if (n.Contains("sheet") || n.Contains("viewport") || n.Contains("titleblock")) return "sheet-layout";
            if (n.Contains("view") || n.Contains("crop") || n.Contains("template") || n.Contains("filter")) return "view";
            if (n.Contains("level") || n.Contains("grid")) return "level-grid";
            if (n.Contains("beam") || n.Contains("column") || n.Contains("framing") || n.Contains("slab") || n.Contains("floor") || n.Contains("ifc") || n.Contains("struct")) return "structure";
            if (n.Contains("dwg") || n.Contains("cad")) return "cad-dwg";
            if (n.Contains("egress") || n.Contains("smoke") || n.Contains("fire")) return "code-safety";
            if (n.Contains("schedule") || n.Contains("area") || n.Contains("takeoff") || n.Contains("scaffold")) return "schedule-takeoff";
            if (n.Contains("dimension") || n.Contains("tag") || n.Contains("stair") || n.Contains("text") || n.Contains("detail")) return "annotation";
            if (n.Contains("material") || n.Contains("color") || n.Contains("override") || n.Contains("clash")) return "graphics-review";
            if (n.Contains("mep") || n.Contains("duct") || n.Contains("pipe") || n.Contains("conduit") || n.Contains("cable")) return "mep";
            if (n.Contains("param") || n.Contains("element") || n.Contains("select") || n.Contains("family")) return "element-query";
            return "general";
        }
    }
}
