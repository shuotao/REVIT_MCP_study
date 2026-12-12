using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RevitMCP.Core;

namespace RevitMCP.Agent
{
    public class ConversationSummary
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string DocumentKey { get; set; } = "";
        public string DocumentName { get; set; } = "";
        public DateTime CreatedAtUtc { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
        public int TurnCount { get; set; }
    }

    public class ConversationRecord
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string DocumentKey { get; set; } = "";
        public string DocumentName { get; set; } = "";
        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
        public List<JObject> Messages { get; set; } = new List<JObject>();
        public List<string> LoadedTools { get; set; } = new List<string>();
    }

    /// <summary>
    /// 內建 AI Agent 對話紀錄持久化儲存（%APPDATA%\RevitMCP\conversations\<id>.json）。
    /// </summary>
    public static class ConversationStore
    {
        public static readonly string ConversationsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RevitMCP",
            "conversations");

        private static readonly Regex SafeIdPattern = new Regex(@"^[a-zA-Z0-9\-_]{1,64}$", RegexOptions.Compiled);

        public static string CreateNewId()
        {
            return DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
        }

        public static string DeriveTitleFromMessages(IList<JObject> messages)
        {
            if (messages != null)
            {
                foreach (var msg in messages)
                {
                    if (!string.Equals(msg["role"]?.Value<string>(), "user", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string content = msg["content"]?.Value<string>() ?? "";
                    if (content.StartsWith("[先前對話壓縮摘要]", StringComparison.Ordinal))
                        continue;

                    // 去除系統附加的 slash skill 提示
                    int hintIdx = content.IndexOf("\n\n[系統提示：", StringComparison.Ordinal);
                    if (hintIdx > 0) content = content.Substring(0, hintIdx);

                    string clean = Regex.Replace(content, @"\s+", " ").Trim();
                    if (!string.IsNullOrEmpty(clean))
                        return clean.Length <= 32 ? clean : clean.Substring(0, 32) + "…";
                }
            }
            return "新對話";
        }

        public static void Save(ConversationRecord record)
        {
            if (record == null || string.IsNullOrWhiteSpace(record.Id) || !SafeIdPattern.IsMatch(record.Id))
                return;

            try
            {
                if (!Directory.Exists(ConversationsDir))
                    Directory.CreateDirectory(ConversationsDir);

                record.UpdatedAtUtc = DateTime.UtcNow;
                if (string.IsNullOrWhiteSpace(record.Title))
                    record.Title = DeriveTitleFromMessages(record.Messages);

                string path = GetPath(record.Id);
                string json = JsonConvert.SerializeObject(record, Formatting.Indented);
                File.WriteAllText(path, json, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Logger.Error($"儲存對話紀錄失敗 ({record.Id}): {ex.Message}");
            }
        }

        public static ConversationRecord Load(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || !SafeIdPattern.IsMatch(id))
                return null;

            string path = GetPath(id);
            if (!File.Exists(path)) return null;

            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                return JsonConvert.DeserializeObject<ConversationRecord>(json);
            }
            catch (Exception ex)
            {
                Logger.Error($"讀取對話紀錄失敗 ({id}): {ex.Message}");
                return null;
            }
        }

        public static List<ConversationSummary> ListSummaries(string documentKeyFilter = null)
        {
            var list = new List<ConversationSummary>();
            if (!Directory.Exists(ConversationsDir))
                return list;

            bool hasFilter = !string.IsNullOrEmpty(documentKeyFilter);

            foreach (string file in Directory.GetFiles(ConversationsDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    string json = File.ReadAllText(file, Encoding.UTF8);
                    var rec = JsonConvert.DeserializeObject<ConversationRecord>(json);
                    if (rec == null || string.IsNullOrWhiteSpace(rec.Id)) continue;

                    if (hasFilter && !string.Equals(rec.DocumentKey ?? "", documentKeyFilter, StringComparison.OrdinalIgnoreCase))
                        continue;

                    int userTurns = rec.Messages?.Count(m =>
                        string.Equals(m["role"]?.Value<string>(), "user", StringComparison.OrdinalIgnoreCase)
                        && !(m["content"]?.Value<string>() ?? "").StartsWith("[先前對話壓縮摘要]", StringComparison.Ordinal)) ?? 0;

                    list.Add(new ConversationSummary
                    {
                        Id = rec.Id,
                        Title = string.IsNullOrWhiteSpace(rec.Title) ? DeriveTitleFromMessages(rec.Messages) : rec.Title,
                        DocumentKey = rec.DocumentKey ?? "",
                        DocumentName = rec.DocumentName ?? "",
                        CreatedAtUtc = rec.CreatedAtUtc,
                        UpdatedAtUtc = rec.UpdatedAtUtc,
                        TurnCount = userTurns
                    });
                }
                catch { }
            }

            return list.OrderByDescending(s => s.UpdatedAtUtc).ToList();
        }

        public static ConversationRecord GetLatestForDocument(string documentKey)
        {
            if (string.IsNullOrWhiteSpace(documentKey))
                return null;

            var latest = ListSummaries(documentKey).FirstOrDefault();
            return latest != null ? Load(latest.Id) : null;
        }

        public static bool RebindDocument(string id, string newDocumentKey, string newDocumentName)
        {
            var rec = Load(id);
            if (rec == null) return false;
            rec.DocumentKey = newDocumentKey ?? "";
            rec.DocumentName = newDocumentName ?? "";
            Save(rec);
            return true;
        }

        public static bool Rename(string id, string newTitle)
        {
            if (string.IsNullOrWhiteSpace(newTitle)) return false;
            var rec = Load(id);
            if (rec == null) return false;
            rec.Title = newTitle.Trim();
            Save(rec);
            return true;
        }

        public static bool Delete(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || !SafeIdPattern.IsMatch(id))
                return false;

            string path = GetPath(id);
            if (!File.Exists(path)) return false;
            try
            {
                File.Delete(path);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error($"刪除對話紀錄失敗 ({id}): {ex.Message}");
                return false;
            }
        }

        private static string GetPath(string id) => Path.Combine(ConversationsDir, id + ".json");
    }
}
