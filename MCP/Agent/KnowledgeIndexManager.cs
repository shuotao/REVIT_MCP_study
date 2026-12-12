using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Agent
{
    public class KnowledgeEntry
    {
        public string Type { get; set; } = ""; // "skill" or "domain"
        public string Id { get; set; } = "";   // e.g. "walking-egress-review" or "references/building-code-tw"
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string Tags { get; set; } = "";
        public string FilePath { get; set; } = "";
    }

    /// <summary>
    /// 專案 Domain SOP (domain/*.md) 與 Skills (.claude/skills/*/SKILL.md) 的隨需載入索引管理器。
    /// 僅在啟動時掃描 frontmatter 建立輕量索引，LLM 需要時再透過 search_knowledge / read_knowledge 按需讀取全文。
    /// </summary>
    public class KnowledgeIndexManager
    {
        public const string MetaSearchKnowledge = "search_knowledge";
        public const string MetaReadKnowledge = "read_knowledge";
        public const string MetaSaveSkill = "save_skill";
        private const int MaxReadChars = 16000;

        public static readonly string UserSkillsRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RevitMCP",
            "user-skills");

        private static readonly Regex SafeSkillIdPattern = new Regex(@"^[a-zA-Z0-9][a-zA-Z0-9\-_]{0,63}$", RegexOptions.Compiled);

        private readonly List<KnowledgeEntry> _entries = new List<KnowledgeEntry>();
        private readonly Dictionary<string, KnowledgeEntry> _byKey = new Dictionary<string, KnowledgeEntry>(StringComparer.OrdinalIgnoreCase);

        public int SkillCount { get; private set; }
        public int DomainCount { get; private set; }
        public string ProjectRoot { get; private set; } = "";

        public void Reload() => LoadFromProjectRoot(ProjectRoot);

        public void LoadFromProjectRoot(string projectRoot)
        {
            _entries.Clear();
            _byKey.Clear();
            SkillCount = 0;
            DomainCount = 0;
            ProjectRoot = projectRoot ?? "";

            // 1. 掃描專案 .claude/skills/*/SKILL.md
            if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
            {
                string skillsRoot = Path.Combine(projectRoot, ".claude", "skills");
                ScanSkillsDirectory(skillsRoot);
            }

            // 2. 掃描個人自建 %APPDATA%\RevitMCP\user-skills\*\SKILL.md（同名時覆蓋專案版）
            ScanSkillsDirectory(UserSkillsRoot);

            SkillCount = _entries.Count(e => e.Type == "skill");

            // 3. 掃描 domain/*.md（排除 README.md）與 domain/references/*.md
            if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
            {
                string domainRoot = Path.Combine(projectRoot, "domain");
                if (Directory.Exists(domainRoot))
                {
                    foreach (string file in Directory.GetFiles(domainRoot, "*.md", SearchOption.TopDirectoryOnly))
                    {
                        string fileName = Path.GetFileName(file);
                        if (string.Equals(fileName, "README.md", StringComparison.OrdinalIgnoreCase)) continue;

                        string id = Path.GetFileNameWithoutExtension(file);
                        var entry = ParseEntry("domain", id, file);
                        if (entry != null)
                        {
                            AddOrReplaceEntry(entry);
                        }
                    }

                    string refsRoot = Path.Combine(domainRoot, "references");
                    if (Directory.Exists(refsRoot))
                    {
                        foreach (string file in Directory.GetFiles(refsRoot, "*.md", SearchOption.TopDirectoryOnly))
                        {
                            string id = "references/" + Path.GetFileNameWithoutExtension(file);
                            var entry = ParseEntry("domain", id, file);
                            if (entry != null)
                            {
                                AddOrReplaceEntry(entry);
                            }
                        }
                    }
                }
            }

            DomainCount = _entries.Count(e => e.Type == "domain");
        }

        private void ScanSkillsDirectory(string rootDir)
        {
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
                return;

            foreach (string dir in Directory.GetDirectories(rootDir))
            {
                string skillFile = Path.Combine(dir, "SKILL.md");
                if (!File.Exists(skillFile)) continue;

                string folderId = Path.GetFileName(dir);
                var entry = ParseEntry("skill", folderId, skillFile);
                if (entry != null)
                    AddOrReplaceEntry(entry);
            }
        }

        public bool IsKnowledgeMetaTool(string name)
        {
            return string.Equals(name, MetaSearchKnowledge, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, MetaReadKnowledge, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, MetaSaveSkill, StringComparison.OrdinalIgnoreCase);
        }

        public bool IsWriteKnowledgeTool(string name)
        {
            return string.Equals(name, MetaSaveSkill, StringComparison.OrdinalIgnoreCase);
        }

        public bool TryFindSkill(string skillId, out KnowledgeEntry entry)
        {
            return _byKey.TryGetValue("skill:" + (skillId ?? "").Trim(), out entry);
        }

        public IEnumerable<JObject> GetMetaToolDefinitions()
        {
            yield return new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = MetaSearchKnowledge,
                    ["description"] = $"搜尋專案內建的 BIM 工作流 Skill（{SkillCount} 支）與 Domain SOP／法規／Revit API 踩坑文件（{DomainCount} 份）。遇到法規檢核、算量、出圖、標註、批次修改等任務時請優先搜尋。",
                    ["parameters"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["query"] = new JObject
                            {
                                ["type"] = "string",
                                ["description"] = "中英文搜尋關鍵字（例：'避難 步行距離'、'輕隔間 算量'、'樓梯 標註'、'排煙'、'egress'、'wall'）"
                            },
                            ["type"] = new JObject
                            {
                                ["type"] = "string",
                                ["enum"] = new JArray("all", "skill", "domain"),
                                ["description"] = "限定類型：all（預設）、skill（完整工作流）或 domain（方法論與踩坑規格）"
                            },
                            ["limit"] = new JObject
                            {
                                ["type"] = "integer",
                                ["description"] = "最多回傳筆數（預設 10，上限 20）"
                            }
                        }
                    }
                }
            };

            yield return new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = MetaReadKnowledge,
                    ["description"] = "讀取指定 Skill 或 Domain 文件的完整 Markdown 內容（前置條件、工具呼叫順序、法規／API 注意事項）。",
                    ["parameters"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["type"] = new JObject
                            {
                                ["type"] = "string",
                                ["enum"] = new JArray("skill", "domain"),
                                ["description"] = "文件類型：skill 或 domain"
                            },
                            ["id"] = new JObject
                            {
                                ["type"] = "string",
                                ["description"] = "由 search_knowledge 取得的 id（例如 'walking-egress-review' 或 'references/building-code-tw'）"
                            }
                        },
                        ["required"] = new JArray("type", "id")
                    }
                }
            };

            yield return new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = MetaSaveSkill,
                    ["description"] = "建立或更新個人自訂 Skill（存於本機 %APPDATA%\\RevitMCP\\user-skills\\<id>\\SKILL.md），存完立刻生效，可用 /<id> 或 search_knowledge 呼叫。",
                    ["parameters"] = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["id"] = new JObject
                            {
                                ["type"] = "string",
                                ["description"] = "Skill 識別碼（限英數字與連字號，例：my-wall-check）"
                            },
                            ["description"] = new JObject
                            {
                                ["type"] = "string",
                                ["description"] = "簡短說明與觸發關鍵字（用於搜尋比對）"
                            },
                            ["content"] = new JObject
                            {
                                ["type"] = "string",
                                ["description"] = "Skill 的完整 Markdown 操作步驟、前置條件與建議工具清單"
                            }
                        },
                        ["required"] = new JArray("id", "description", "content")
                    }
                }
            };
        }

        public string ExecuteMetaTool(string name, JObject args)
        {
            args = args ?? new JObject();

            if (string.Equals(name, MetaSearchKnowledge, StringComparison.OrdinalIgnoreCase))
            {
                string query = args["query"]?.Value<string>() ?? "";
                string type = args["type"]?.Value<string>() ?? "all";
                int limit = args["limit"]?.Value<int?>() ?? 10;
                limit = Math.Max(1, Math.Min(20, limit));

                var matches = Search(query, type, limit);
                var arr = new JArray(matches.Select(e => new JObject
                {
                    ["type"] = e.Type,
                    ["id"] = e.Id,
                    ["name"] = e.Name,
                    ["description"] = Truncate(e.Description, 200)
                }));

                return new JObject
                {
                    ["query"] = query,
                    ["totalIndexed"] = new JObject { ["skills"] = SkillCount, ["domains"] = DomainCount },
                    ["matched"] = arr.Count,
                    ["items"] = arr,
                    ["hint"] = "請用 read_knowledge(type, id) 讀取相關 Skill 或 Domain 的詳細步驟與限制。"
                }.ToString(Formatting.Indented);
            }

            if (string.Equals(name, MetaReadKnowledge, StringComparison.OrdinalIgnoreCase))
            {
                string type = (args["type"]?.Value<string>() ?? "").Trim().ToLowerInvariant();
                string id = (args["id"]?.Value<string>() ?? "").Trim();
                if (id.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                    id = id.Substring(0, id.Length - 3);

                KnowledgeEntry entry = null;
                if (!string.IsNullOrEmpty(type))
                    _byKey.TryGetValue(type + ":" + id, out entry);

                if (entry == null)
                {
                    // 寬鬆匹配：只給 id 時自動找 skill 或 domain
                    _byKey.TryGetValue("skill:" + id, out entry);
                    if (entry == null) _byKey.TryGetValue("domain:" + id, out entry);
                }

                if (entry == null || !File.Exists(entry.FilePath))
                {
                    return new JObject
                    {
                        ["error"] = $"找不到 {type}:{id}，請先用 search_knowledge 確認正確 id。"
                    }.ToString(Formatting.Indented);
                }

                string content = File.ReadAllText(entry.FilePath, Encoding.UTF8);
                bool truncated = false;
                if (content.Length > MaxReadChars)
                {
                    content = content.Substring(0, MaxReadChars) + $"\n\n…（全文共 {content.Length} 字元，已截斷）";
                    truncated = true;
                }

                return new JObject
                {
                    ["type"] = entry.Type,
                    ["id"] = entry.Id,
                    ["name"] = entry.Name,
                    ["truncated"] = truncated,
                    ["content"] = content
                }.ToString(Formatting.Indented);
            }

            if (string.Equals(name, MetaSaveSkill, StringComparison.OrdinalIgnoreCase))
            {
                string id = (args["id"]?.Value<string>() ?? "").Trim();
                string description = (args["description"]?.Value<string>() ?? "").Trim();
                string bodyContent = (args["content"]?.Value<string>() ?? "").Trim();

                if (!SafeSkillIdPattern.IsMatch(id))
                {
                    return new JObject
                    {
                        ["error"] = "無效的 skill id（僅允許英文字母、數字、-、_，且長度 1~64 字元）。"
                    }.ToString(Formatting.Indented);
                }
                if (string.IsNullOrWhiteSpace(bodyContent))
                {
                    return new JObject { ["error"] = "Skill 內容不可為空。" }.ToString(Formatting.Indented);
                }

                string skillDir = Path.Combine(UserSkillsRoot, id);
                Directory.CreateDirectory(skillDir);
                string skillPath = Path.Combine(skillDir, "SKILL.md");
                bool existed = File.Exists(skillPath);

                string safeDesc = description.Replace("\r", " ").Replace("\n", " ").Replace("\"", "'");
                string markdown = bodyContent.StartsWith("---", StringComparison.Ordinal)
                    ? bodyContent
                    : $"---\nname: {id}\ndescription: \"{safeDesc}\"\n---\n\n{bodyContent}\n";

                File.WriteAllText(skillPath, markdown, new UTF8Encoding(false));
                Reload();

                return new JObject
                {
                    ["status"] = existed ? "updated" : "created",
                    ["id"] = id,
                    ["path"] = skillPath,
                    ["slashCommand"] = "/" + id,
                    ["totalSkills"] = SkillCount,
                    ["message"] = $"已{(existed ? "更新" : "建立")}個人 Skill「{id}」，現在可直接輸入 /{id} 或搜尋使用。"
                }.ToString(Formatting.Indented);
            }

            return new JObject { ["error"] = $"未知的知識工具：{name}" }.ToString();
        }

        private List<KnowledgeEntry> Search(string query, string typeFilter, int limit)
        {
            IEnumerable<KnowledgeEntry> pool = _entries;
            if (string.Equals(typeFilter, "skill", StringComparison.OrdinalIgnoreCase))
                pool = pool.Where(e => e.Type == "skill");
            else if (string.Equals(typeFilter, "domain", StringComparison.OrdinalIgnoreCase))
                pool = pool.Where(e => e.Type == "domain");

            string[] tokens = (query ?? "")
                .Split(new[] { ' ', '\t', ',', '、', '/', '_', '-' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToArray();

            if (tokens.Length == 0)
                return pool.OrderBy(e => e.Type).ThenBy(e => e.Id).Take(limit).ToList();

            var scored = new List<Tuple<KnowledgeEntry, int>>();
            string qTrim = (query ?? "").Trim();

            foreach (var e in pool)
            {
                int score = 0;
                string idL = e.Id.ToLowerInvariant();
                string nameL = e.Name.ToLowerInvariant();
                string descL = e.Description.ToLowerInvariant();
                string tagsL = e.Tags.ToLowerInvariant();

                if (string.Equals(e.Id, qTrim, StringComparison.OrdinalIgnoreCase))
                    score += 100;

                foreach (string tok in tokens)
                {
                    string t = tok.ToLowerInvariant();
                    if (idL.Contains(t)) score += 22;
                    if (nameL.Contains(t)) score += 18;
                    if (tagsL.Contains(t)) score += 14;
                    if (descL.Contains(t)) score += 8;
                }

                if (score > 0)
                    scored.Add(Tuple.Create(e, score));
            }

            return scored
                .OrderByDescending(x => x.Item2)
                .ThenBy(x => x.Item1.Type)
                .ThenBy(x => x.Item1.Id, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .Select(x => x.Item1)
                .ToList();
        }

        private void AddOrReplaceEntry(KnowledgeEntry entry)
        {
            string key = entry.Type + ":" + entry.Id;
            if (_byKey.TryGetValue(key, out var old))
                _entries.Remove(old);
            _entries.Add(entry);
            _byKey[key] = entry;
        }

        private static KnowledgeEntry ParseEntry(string type, string id, string filePath)
        {
            try
            {
                // 只讀前 35 行解析 YAML frontmatter 與第一個標題，速度極快
                var headLines = new List<string>(40);
                using (var reader = new StreamReader(filePath, Encoding.UTF8))
                {
                    for (int i = 0; i < 40; i++)
                    {
                        string line = reader.ReadLine();
                        if (line == null) break;
                        headLines.Add(line);
                    }
                }

                string name = id;
                string desc = "";
                string tags = "";

                int idx = 0;
                if (headLines.Count > 0 && headLines[0].Trim() == "---")
                {
                    idx = 1;
                    while (idx < headLines.Count && headLines[idx].Trim() != "---")
                    {
                        string l = headLines[idx].Trim();
                        if (l.StartsWith("name:", StringComparison.OrdinalIgnoreCase))
                            name = Unquote(l.Substring(5));
                        else if (l.StartsWith("description:", StringComparison.OrdinalIgnoreCase))
                            desc = Unquote(l.Substring(12));
                        else if (l.StartsWith("tags:", StringComparison.OrdinalIgnoreCase))
                            tags = l.Substring(5).Trim();
                        idx++;
                    }
                    idx++; // skip closing ---
                }

                // 若無 frontmatter description，改抓第一個標題或首段文字
                if (string.IsNullOrWhiteSpace(desc))
                {
                    var fallback = new StringBuilder();
                    for (; idx < headLines.Count; idx++)
                    {
                        string t = headLines[idx].Trim();
                        if (string.IsNullOrEmpty(t) || t.StartsWith("---")) continue;
                        if (t.StartsWith("#")) t = t.TrimStart('#').Trim();
                        if (fallback.Length > 0) fallback.Append(" ");
                        fallback.Append(t);
                        if (fallback.Length >= 180) break;
                    }
                    desc = fallback.ToString();
                }

                return new KnowledgeEntry
                {
                    Type = type,
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(name) ? id : name,
                    Description = desc ?? "",
                    Tags = tags ?? "",
                    FilePath = filePath
                };
            }
            catch
            {
                return null;
            }
        }

        private static string Unquote(string raw)
        {
            string s = (raw ?? "").Trim();
            if (s.Length >= 2 && ((s[0] == '"' && s[s.Length - 1] == '"') || (s[0] == '\'' && s[s.Length - 1] == '\'')))
                s = s.Substring(1, s.Length - 2);
            return s.Trim();
        }

        private static string Truncate(string text, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            string clean = Regex.Replace(text, @"\s+", " ").Trim();
            return clean.Length <= maxLen ? clean : clean.Substring(0, maxLen) + "…";
        }
    }
}
