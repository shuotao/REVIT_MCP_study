#if REVIT2024_OR_GREATER
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    internal sealed class LinkDisplayChoice : INotifyPropertyChanged
    {
        public long Id { get; set; }
        public string Name { get; set; }
        public string Kind { get; set; }
        public string ViewType { get; set; }
        public string Group { get; set; }
        public string Mode { get; set; }
        public string Loaded { get; set; }
        public string Support { get; set; }
        public bool CanSelect { get; set; } = true;
        public bool TemplateControlsLinks { get; set; }
        private bool _selected;
        public bool Selected
        {
            get => _selected;
            set { _selected = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected))); }
        }
        public event PropertyChangedEventHandler PropertyChanged;
    }

    internal static class LinkDisplayCopyService
    {
        private static readonly ElementId LinksParameter = new ElementId(BuiltInParameter.VIS_GRAPHICS_RVT_LINKS);

        internal static void RequireDocument(UIApplication app, Document document)
        {
            if (document == null || !document.IsValidObject) throw new InvalidOperationException("來源文件已關閉。");
            if (!document.Equals(app.ActiveUIDocument?.Document))
                throw new InvalidOperationException("請切回開啟工具時的文件，再繼續操作。");
            if (document.IsReadOnly) throw new InvalidOperationException("文件目前為唯讀，請結束目前操作後重試。");
        }

        private static ElementId Id(long value) => new ElementId(checked((IdType)value));

        private static bool Supports(View view, ElementId probe)
        {
            try
            {
                if (view == null || !view.IsValidObject ||
                    (!view.IsTemplate && !view.IsViewValidForTemplateCreation()) ||
                    !view.GetTemplateParameterIds().Contains(LinksParameter)) return false;
                using (var settings = view.GetLinkOverrides(probe)) return true;
            }
            catch { return false; }
        }

        private static bool TemplateControlsLinks(Document document, View view)
        {
            if (view.IsTemplate || view.ViewTemplateId == ElementId.InvalidElementId) return false;
            var template = document.GetElement(view.ViewTemplateId) as View;
            return template != null && template.GetTemplateParameterIds().Contains(LinksParameter) &&
                !template.GetNonControlledTemplateParameterIds().Contains(LinksParameter);
        }

        private static string Group(ViewType type)
        {
            switch (type)
            {
                case ViewType.AreaPlan: return "面積平面";
                case ViewType.CeilingPlan: return "天花平面";
                case ViewType.EngineeringPlan: return "結構平面";
                case ViewType.FloorPlan: return "平面";
                case ViewType.Elevation: return "立面";
                case ViewType.Detail:
                case ViewType.Section: return "剖面／詳圖";
                case ViewType.ThreeD: return "3D";
                case ViewType.DraftingView: return "製圖";
                case ViewType.Legend: return "圖例";
                default: return "其他";
            }
        }

        internal static List<LinkDisplayChoice> ReadViews(Document document)
        {
            var links = new FilteredElementCollector(document).OfClass(typeof(RevitLinkType)).ToElementIds();
            if (links.Count == 0) throw new InvalidOperationException("目前文件沒有 Revit 連結。");
            ElementId probe = links.First();
            return new FilteredElementCollector(document).OfClass(typeof(View)).Cast<View>()
                .Where(v => Supports(v, probe))
                .Select(v => new LinkDisplayChoice
                {
                    Id = v.Id.GetIdValue(), Name = v.Name,
                    Kind = v.IsTemplate ? "視圖樣板" : "視圖",
                    Group = Group(v.ViewType), ViewType = v.ViewType.ToString(),
                    TemplateControlsLinks = TemplateControlsLinks(document, v)
                }).OrderBy(v => v.Kind).ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        internal static List<LinkDisplayChoice> ReadLinks(Document document, long sourceId)
        {
            var source = document.GetElement(Id(sourceId)) as View;
            if (source == null) throw new InvalidOperationException("來源視圖已不存在，請重新選擇。");
            var choices = new List<LinkDisplayChoice>();
            foreach (RevitLinkType link in new FilteredElementCollector(document).OfClass(typeof(RevitLinkType)))
            {
                var row = new LinkDisplayChoice { Id = link.Id.GetIdValue(), Name = link.Name, Kind = "連結類型" };
                try
                {
                    using (var settings = source.GetLinkOverrides(link.Id))
                    {
                        string mode = settings?.LinkVisibilityType.ToString() ?? "ByHostView";
                        row.Mode = mode == "ByHostView" ? "依主檔視圖" : mode == "ByLinkView" ? "依連結視圖" : "自訂";
#if !REVIT2025_OR_GREATER
                        row.CanSelect = mode != "Custom";
#endif
                        row.Support = !row.CanSelect ? "2024 不支援單獨複製" :
                            mode == "Custom" ? "限 API 支援範圍" : "支援";
                    }
                    row.Loaded = RevitLinkType.IsLoaded(document, link.Id) ? "已載入" : "未載入";
                }
                catch (Exception ex)
                {
                    row.CanSelect = false;
                    row.Support = "讀取失敗，" + ex.Message;
                }
                choices.Add(row);
            }
            return choices.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        private static void IsolateLinks(View template)
        {
            template.SetNonControlledTemplateParameterIds(template.GetTemplateParameterIds()
                .Where(id => id != LinksParameter).ToList());
        }

        private sealed class CopyFailures : IFailuresPreprocessor
        {
            internal readonly List<string> Messages = new List<string>();
            public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
            {
                bool error = false;
                foreach (FailureMessageAccessor failure in accessor.GetFailureMessages())
                {
                    Messages.Add(failure.GetDescriptionText());
                    if (failure.GetSeverity() == FailureSeverity.Warning) accessor.DeleteWarning(failure);
                    else error = true;
                }
                return error ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
            }
        }

        internal static JObject Copy(Document document, JObject selection)
        {
            long sourceId = selection.Value<long>("sourceId");
            bool all = selection.Value<string>("mode") == "all";
            var source = document.GetElement(Id(sourceId)) as View;
            var linkIds = selection["linkTypeIds"].Values<long>().Select(Id).ToList();
            var allLinkIds = new FilteredElementCollector(document).OfClass(typeof(RevitLinkType)).ToElementIds();
            if (allLinkIds.Count == 0 || !Supports(source, allLinkIds.First()))
                throw new InvalidOperationException("來源視圖或連結狀態已變更，請重新開啟工具。");
            var targets = selection["targetIds"].Values<long>().Distinct().ToList();
            if (targets.Count == 0 || (!all && linkIds.Count == 0))
                throw new InvalidOperationException("尚未選擇目標或連結類型。");

            var copied = new JArray();
            var failed = new JArray();
            var settings = new Dictionary<ElementId, RevitLinkGraphicsSettings>();
            var failures = new CopyFailures();
            try
            {
                if (!all)
                {
                    foreach (ElementId linkId in linkIds)
                    {
                        if (!(document.GetElement(linkId) is RevitLinkType))
                            throw new InvalidOperationException("選取的連結類型已不存在，請重新開啟工具。");
                        var value = source.GetLinkOverrides(linkId) ?? new RevitLinkGraphicsSettings();
                        settings.Add(linkId, value);
#if !REVIT2025_OR_GREATER
                        if (value.LinkVisibilityType == LinkVisibility.Custom)
                            throw new InvalidOperationException("Revit 2024 的自訂設定請使用全部複製。");
#endif
                    }
                }
                using (var transaction = new Transaction(document, "複製連結顯示設定"))
                {
                    if (transaction.Start() != TransactionStatus.Started)
                        throw new InvalidOperationException("無法啟動複製交易。");
                    var options = transaction.GetFailureHandlingOptions();
                    options.SetFailuresPreprocessor(failures);
                    options.SetClearAfterRollback(true);
                    transaction.SetFailureHandlingOptions(options);
                    View transfer = null;
                    IList<ElementId> originalNonControlled = null;
                    if (all)
                    {
                        transfer = source.IsTemplate ? source : source.CreateViewTemplate();
                        if (source.IsTemplate) originalNonControlled = source.GetNonControlledTemplateParameterIds().ToList();
                        IsolateLinks(transfer);
                    }
                    foreach (long targetId in targets)
                    {
                        var target = document.GetElement(Id(targetId)) as View;
                        string name = target?.Name ?? targetId.ToString();
                        using (var sub = new SubTransaction(document))
                        {
                            sub.Start();
                            try
                            {
                                if (targetId == sourceId || !Supports(target, allLinkIds.First()) ||
                                    TemplateControlsLinks(document, target))
                                    throw new InvalidOperationException("目標已失效或其連結圖形受視圖樣板控制。");
                                if (all) target.ApplyViewTemplateParameters(transfer);
                                else
                                {
                                    foreach (var setting in settings) target.SetLinkOverrides(setting.Key, setting.Value);
                                }
                                if (sub.Commit() != TransactionStatus.Committed)
                                    throw new InvalidOperationException("目標交易未提交。");
                                copied.Add(new JObject { ["id"] = targetId, ["name"] = name });
                            }
                            catch (Exception ex)
                            {
                                if (sub.GetStatus() == TransactionStatus.Started) sub.RollBack();
                                failed.Add(new JObject { ["id"] = targetId, ["name"] = name, ["error"] = ex.Message });
                            }
                        }
                    }
                    if (originalNonControlled != null) source.SetNonControlledTemplateParameterIds(originalNonControlled);
                    if (all && !source.IsTemplate) document.Delete(transfer.Id);
                    if (transaction.Commit() != TransactionStatus.Committed)
                        throw new InvalidOperationException("複製交易已回滾。" + string.Join("、", failures.Messages));
                }
                return new JObject
                {
                    ["sourceId"] = sourceId, ["sourceName"] = source.Name,
                    ["mode"] = all ? "all" : "selected", ["copied"] = copied, ["failed"] = failed,
                    ["copiedCount"] = copied.Count, ["failedCount"] = failed.Count,
                    ["warnings"] = new JArray(failures.Messages),
                    ["note"] = all ? "已套用全部 Revit 連結顯示設定。" :
                        "指定類型僅轉移 API 支援設定，範圍不含實例覆寫、半色調、底圖、類別覆寫及篩選器覆寫。",
                    ["message"] = $"已複製至 {copied.Count} 個目標，{failed.Count} 個目標失敗並回滾。"
                };
            }
            finally
            {
                foreach (var value in settings.Values) value.Dispose();
            }
        }
    }
}
#endif
