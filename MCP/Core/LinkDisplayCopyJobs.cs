using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using RevitMCP.Models;

namespace RevitMCP.Core
{
    /// <summary>Interaction state is independent of any individual tool-call timeout.</summary>
    internal static class LinkDisplayCopyJobs
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, Job> Jobs = new Dictionary<string, Job>();

        internal sealed class Job
        {
            internal string Id = Guid.NewGuid().ToString("N");
            internal Document Document;
            internal object ConnectionToken;
            internal string DocumentName;
            internal string Status = "awaiting_input";
            internal string Message = "視窗已在 Revit 開啟，請完成選擇。";
            internal DateTime Updated = DateTime.UtcNow;
            internal JObject Selection;
            internal JObject Result;
            internal Action Changed;
            internal Action Reveal;
        }

        private static Job Find(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || !Jobs.TryGetValue(id, out Job job))
                throw new ArgumentException("找不到工作，請使用 open 回傳的 requestId。");
            return job;
        }

        private static JObject Snapshot(Job job)
        {
            var result = new JObject
            {
                ["requestId"] = job.Id,
                ["status"] = job.Status,
                ["documentName"] = job.DocumentName,
                ["message"] = job.Message
            };
            if (job.Selection != null) result["selection"] = job.Selection.DeepClone();
            if (job.Result != null) result["result"] = job.Result.DeepClone();
            if (!IsTerminal(job.Status))
                result["nextAction"] = "MCP Server 正在背景等待與處理此工作。請告知使用者在 Revit 完成選擇，確認後會自動執行，結果顯示在 Revit。需要在聊天讀取結果時，再以 action=status 和同一 requestId 查詢。";
            return result;
        }

        private static bool IsTerminal(string status)
        {
            return status == "completed" || status == "failed" || status == "cancelled";
        }

        private static void Change(Job job, string status, string message)
        {
            job.Status = status;
            job.Message = message;
            job.Updated = DateTime.UtcNow;
            job.Changed?.Invoke(); // UI subscribes using Dispatcher.BeginInvoke only.
        }

        internal static JObject Get(string id)
        {
            lock (Gate) return Snapshot(Find(id));
        }

        internal static JObject RevealActive(object connectionToken)
        {
            Action reveal;
            JObject snapshot;
            lock (Gate)
            {
                Job active = Jobs.Values.FirstOrDefault(j => !IsTerminal(j.Status));
                if (active == null) return null;
                if (!ReferenceEquals(active.ConnectionToken, connectionToken))
                    throw new InvalidOperationException("此工作屬於另一個 MCP 連線，請先結束原有工作。");
                reveal = active.Reveal;
                snapshot = Snapshot(active);
            }
            // WPF activation must run outside the state lock. Status queries never call this.
            reveal?.Invoke();
            return snapshot;
        }

        internal static JObject Cancel(string id, string reason)
        {
            lock (Gate)
            {
                Job job = Find(id);
                if (job.Status == "running")
                    return Snapshot(job);
                if (!IsTerminal(job.Status)) Change(job, "cancelled", reason);
                return Snapshot(job);
            }
        }

        internal static void CancelPending(string reason, object connectionToken)
        {
            lock (Gate)
            {
                foreach (Job job in Jobs.Values)
                {
                    if (!ReferenceEquals(job.ConnectionToken, connectionToken)) continue;
                    if (job.Status == "awaiting_input" || job.Status == "ready" || job.Status == "queued")
                        Change(job, "cancelled", reason);
                }
            }
        }

        internal static void DocumentClosing(Document document)
        {
            lock (Gate)
            {
                foreach (Job job in Jobs.Values.Where(j => j.Document != null && j.Document.Equals(document)))
                {
                    if (!IsTerminal(job.Status)) Change(job, "cancelled", "來源文件已關閉，工作已取消。");
                }
            }
        }

        internal static void Submit(string id, JObject selection)
        {
            lock (Gate)
            {
                Job job = Find(id);
                if (job.Status != "awaiting_input") throw new InvalidOperationException("工作已提交或已結束。");
                job.Selection = (JObject)selection.DeepClone();
                Change(job, "ready", "選項已確認，等待 MCP 自動啟動複製。");
            }
        }

        internal static JObject Queue(string id, object connectionToken)
        {
            lock (Gate)
            {
                Job job = Find(id);
                if (!ReferenceEquals(job.ConnectionToken, connectionToken))
                    throw new InvalidOperationException("此工作屬於另一個 MCP 連線，請重新開啟工具。");
                if (job.Status != "ready") return Snapshot(job);
                Change(job, "queued", "MCP 已下達複製命令，等待 Revit 執行。");
                ExternalEventManager.Instance.ExecuteCommand(app => Run(app, job));
                return Snapshot(job);
            }
        }

        private static void Run(UIApplication app, Job job)
        {
            if (Application.SocketService?.IsCurrentConnection(job.ConnectionToken) != true)
            {
                Cancel(job.Id, "發起工作的 MCP 連線已中斷，工作已取消。");
                return;
            }
            lock (Gate)
            {
                if (job.Status != "queued") return;
                Change(job, "running", "正在複製連結顯示設定。");
            }
            try
            {
#if REVIT2024_OR_GREATER
                LinkDisplayCopyService.RequireDocument(app, job.Document);
                JObject result = LinkDisplayCopyService.Copy(job.Document, job.Selection);
                lock (Gate)
                {
                    job.Result = result;
                    Change(job, "completed", result.Value<string>("message"));
                }
#else
                throw new NotSupportedException("複製連結顯示設定需要 Revit 2024 以上。");
#endif
            }
            catch (Exception ex)
            {
                Logger.Error("複製連結顯示設定失敗", ex);
                lock (Gate) Change(job, "failed", ex.Message);
            }
        }

        internal static object Handle(UIApplication app, JObject parameters, object connectionToken)
        {
            switch (parameters.Value<string>("action") ?? "open")
            {
                case "status": return Get(parameters.Value<string>("requestId"));
                case "cancel": return Cancel(parameters.Value<string>("requestId"),
                    parameters.Value<string>("reason") ?? "使用者已取消工作。");
                case "open": return Open(app, connectionToken);
                default: throw new ArgumentException("action 必須為 open、status 或 cancel。");
            }
        }

        private static object Open(UIApplication app, object connectionToken)
        {
#if REVIT2024_OR_GREATER
            var socket = Application.SocketService;
            if (socket == null || !socket.IsCurrentConnection(connectionToken))
                throw new InvalidOperationException("發起工作的 MCP 連線已中斷，請重新開啟工具。");
            JObject existing = RevealActive(connectionToken);
            if (existing != null) return existing;
            Document document = app.ActiveUIDocument?.Document;
            if (document == null || document.IsFamilyDocument)
                throw new InvalidOperationException("請先開啟 Revit 專案文件。");
            var choices = LinkDisplayCopyService.ReadViews(document);
            if (choices.Count == 0) throw new InvalidOperationException("找不到支援連結圖形的來源視圖或樣板。");
            Job job;
            lock (Gate)
            {
                // Only completed interactions expire. An open form has no input deadline.
                foreach (string key in Jobs.Where(p => IsTerminal(p.Value.Status) &&
                    p.Value.Changed == null && p.Value.Updated < DateTime.UtcNow.AddDays(-1)).Select(p => p.Key).ToList())
                    Jobs.Remove(key);
                job = new Job { Document = document, DocumentName = document.Title, ConnectionToken = connectionToken };
                Jobs.Add(job.Id, job);
            }
            try
            {
                var window = new UI.LinkDisplayCopyWindow(job, choices);
                new System.Windows.Interop.WindowInteropHelper(window).Owner = app.MainWindowHandle;
                window.ShowAndActivate();
                if (!socket.IsCurrentConnection(connectionToken))
                    Cancel(job.Id, "發起工作的 MCP 連線已中斷，工作已取消。");
                return Get(job.Id);
            }
            catch (Exception ex)
            {
                lock (Gate) Change(job, "failed", ex.Message);
                throw;
            }
#else
            throw new NotSupportedException("複製連結顯示設定需要 Revit 2024 以上。");
#endif
        }

        /// <summary>Status/cancel never enter the Revit API queue, even while a transaction is running.</summary>
        internal static bool TryHandleControl(RevitCommandRequest request, out RevitCommandResponse response)
        {
            response = null;
            bool execute = string.Equals(request.CommandName, "execute_link_display_copy", StringComparison.OrdinalIgnoreCase);
            if (!execute && !string.Equals(request.CommandName, "copy_link_display_settings", StringComparison.OrdinalIgnoreCase))
                return false;
            var parameters = request.Parameters as JObject ?? new JObject();
            string action = parameters.Value<string>("action");
            if (!execute && action != "status" && action != "cancel") return false;
            response = new RevitCommandResponse { RequestId = request.RequestId };
            try
            {
                if (execute) response.Data = Queue(parameters.Value<string>("requestId"), request.ConnectionToken);
                else response.Data = action == "status" ? Get(parameters.Value<string>("requestId")) :
                    Cancel(parameters.Value<string>("requestId"), parameters.Value<string>("reason") ?? "使用者已取消工作。");
                response.Success = true;
            }
            catch (Exception ex) { response.Error = ex.Message; }
            return true;
        }
    }
}
