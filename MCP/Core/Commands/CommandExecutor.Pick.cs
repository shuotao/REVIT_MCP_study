using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core
{
    /// <summary>
    /// 互動點選命令：pick_points / pick_elements。
    ///
    /// 這兩個命令會在 ExternalEvent 裡呼叫 Selection.PickPoint / PickObject(s)，
    /// 也就是「停在 Revit UI 執行緒上等使用者點」。等待期間 ExternalEventManager 佇列裡
    /// 排在後面的 MCP 命令都要等它結束；Node 端給這兩個命令 300 秒逾時
    /// （revit-tools.ts 的 INTERACTIVE_COMMANDS）。逾時後 Revit 仍停在點選狀態，
    /// 之後點的結果沒有人收——所以 description 要 AI 先提醒使用者切到 Revit。
    ///
    /// 只讀：不開 Transaction、不改選取集。QA 9-3 會檢查 readOnlyHint=true 的 handler 沒有 Commit。
    ///
    /// 參數解析、視圖可否點選、結果狀態判定、單位換算、品類名稱解析抽成 internal static 純函式，
    /// 由 tests/RevitMCP.Tests.PickTools 覆蓋；真正等使用者點的部分只能在 Revit 內手動驗證。
    /// </summary>
    public partial class CommandExecutor
    {
        #region 純函式（tests/RevitMCP.Tests.PickTools）

        /// <summary>pick_points 單次最多點數；與 TS schema 的 count.maximum 一致。</summary>
        internal const int PickPointsMaxCount = 100;

        /// <summary>
        /// 解析 count：省略或 null = 0（一直點到 ESC，最多 PickPointsMaxCount 點）；
        /// 否則必須是 1..PickPointsMaxCount 的整數。
        /// </summary>
        internal static int ResolvePickPointCount(JToken? countToken)
        {
            if (countToken == null || countToken.Type == JTokenType.Null) return 0;
            if (countToken.Type != JTokenType.Integer)
                throw new ArgumentException($"count 必須是整數（收到 {countToken.Type}）。省略 count 代表一直點到按 ESC。");

            long value = countToken.Value<long>();
            if (value < 1 || value > PickPointsMaxCount)
                throw new ArgumentException($"count 必須介於 1 到 {PickPointsMaxCount}（收到 {value}）。省略 count 代表一直點到按 ESC。");
            return (int)value;
        }

        /// <summary>解析 pick_elements 的 mode：省略 = single。</summary>
        internal static bool ResolvePickMultiple(JToken? modeToken)
        {
            if (modeToken == null || modeToken.Type == JTokenType.Null) return false;
            string mode = modeToken.ToString().Trim();
            if (string.Equals(mode, "single", StringComparison.OrdinalIgnoreCase)) return false;
            if (string.Equals(mode, "multiple", StringComparison.OrdinalIgnoreCase)) return true;
            throw new ArgumentException($"mode 只能是 single 或 multiple（收到 \"{mode}\"）。");
        }

        /// <summary>
        /// 作用視圖能不能點點。可以回 null，不行回給使用者看的原因。
        /// PickPoint 需要工作平面：平面、剖面、立面、詳圖、製圖視圖都有；3D 要先設工作平面。
        /// </summary>
        internal static string? PickPointViewProblem(ViewType viewType, bool hasSketchPlane)
        {
            switch (viewType)
            {
                case ViewType.ThreeD:
                    return hasSketchPlane
                        ? null
                        : "目前是 3D 視圖且沒有設定工作平面，無法點點。請切到平面／剖面／立面視圖，或先在 3D 視圖設定工作平面。";
                case ViewType.Schedule:
                case ViewType.ColumnSchedule:
                case ViewType.PanelSchedule:
                case ViewType.Report:
                case ViewType.ProjectBrowser:
                case ViewType.SystemBrowser:
                case ViewType.Internal:
                case ViewType.Undefined:
                case ViewType.CostReport:
                case ViewType.LoadsReport:
#if REVIT2027_OR_GREATER
                // Revit 2027 改正拼字 PresureLossReport → PressureLossReport，並新增 SystemsAnalysisReport
                case ViewType.PressureLossReport:
                case ViewType.SystemsAnalysisReport:
#else
                case ViewType.PresureLossReport:
#endif
                    return $"目前作用視圖類型是 {viewType}，無法在上面點點。請切到平面、剖面或立面視圖。";
                default:
                    return null;
            }
        }

        /// <summary>
        /// 點選結果狀態。requested=0 代表「點到 ESC 為止」，此時 ESC 是正常結束。
        /// </summary>
        internal static string PickSessionStatus(int requested, int picked, bool cancelled)
        {
            if (picked == 0 && (cancelled || requested > 0)) return "cancelled";
            if (requested == 0) return "complete";
            if (picked >= requested) return "complete";
            return picked == 0 ? "cancelled" : "partial";
        }

        /// <summary>英尺 → 公釐，四捨五入到小數 2 位。</summary>
        internal static double FeetToMmRounded(double feet)
        {
            return Math.Round(feet * 304.8, 2);
        }

        /// <summary>
        /// "OST_Walls" / "Walls" / "walls" → BuiltInCategory.OST_Walls。
        /// 中文等在地化名稱不在這裡解析（要對照文件的品類清單），回 null。
        /// 純數字字串（"-2000011"）會被補成 "OST_-2000011"，Enum.TryParse 解析不了，所以不會被當成合法值。
        /// </summary>
        internal static BuiltInCategory? TryParseBuiltInCategory(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            string trimmed = name.Trim();

            string candidate = trimmed.StartsWith("OST_", StringComparison.OrdinalIgnoreCase) ? trimmed : "OST_" + trimmed;
            if (Enum.TryParse(candidate, true, out BuiltInCategory bic) && Enum.IsDefined(typeof(BuiltInCategory), bic))
                return bic;
            return null;
        }

        #endregion

        #region pick_points

        private object PickPoints(JObject parameters)
        {
            UIDocument uiDoc = _uiApp.ActiveUIDocument ?? throw new InvalidOperationException("沒有開啟中的 Revit 文件。");
            View view = uiDoc.ActiveView ?? throw new InvalidOperationException("沒有作用中的視圖。");

            int requested = ResolvePickPointCount(parameters?["count"]);
            JToken? snapToken = parameters?["snap"];
            bool snap = snapToken == null || snapToken.Type != JTokenType.Boolean || (bool)snapToken;
            string prompt = parameters?["prompt"]?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(prompt)) prompt = "請點選位置";

            string? problem = PickPointViewProblem(view.ViewType, view.SketchPlane != null);
            if (problem != null) throw new InvalidOperationException(problem);

            ObjectSnapTypes snapTypes = snap
                ? ObjectSnapTypes.Endpoints | ObjectSnapTypes.Midpoints | ObjectSnapTypes.Intersections
                  | ObjectSnapTypes.Centers | ObjectSnapTypes.Perpendicular | ObjectSnapTypes.Nearest
                  | ObjectSnapTypes.WorkPlaneGrid | ObjectSnapTypes.Quadrants | ObjectSnapTypes.Tangents
                  | ObjectSnapTypes.Points
                : ObjectSnapTypes.None;

            BringRevitToFront();

            var points = new JArray();
            bool cancelled = false;
            int limit = requested > 0 ? requested : PickPointsMaxCount;

            for (int i = 1; i <= limit; i++)
            {
                string status = requested > 0
                    ? $"{prompt}：第 {i}/{requested} 點（ESC 取消）"
                    : $"{prompt}：第 {i} 點（ESC 結束）";
                try
                {
                    XYZ p = uiDoc.Selection.PickPoint(snapTypes, status);
                    points.Add(new JObject
                    {
                        ["Index"] = i,
                        ["X"] = FeetToMmRounded(p.X),
                        ["Y"] = FeetToMmRounded(p.Y),
                        ["Z"] = FeetToMmRounded(p.Z),
                    });
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    cancelled = true;
                    break;
                }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
                {
                    throw new InvalidOperationException($"無法在目前視圖點點：{ex.Message}");
                }
            }

            string sessionStatus = PickSessionStatus(requested, points.Count, cancelled);
            return new
            {
                Status = sessionStatus,
                Requested = requested > 0 ? (int?)requested : null,
                PickedCount = points.Count,
                Units = "mm",
                CoordinateSystem = "Revit 內部座標（與其他 MCP 工具的 mm 座標相同）",
                View = new
                {
                    Id = view.Id.GetIdValue(),
                    Name = view.Name,
                    ViewType = view.ViewType.ToString(),
                    Level = view.GenLevel?.Name,
                },
                Points = points,
                Note = PickNote(sessionStatus),
            };
        }

        #endregion

        #region pick_elements

        private object PickElements(JObject parameters)
        {
            UIDocument uiDoc = _uiApp.ActiveUIDocument ?? throw new InvalidOperationException("沒有開啟中的 Revit 文件。");
            Document doc = uiDoc.Document;

            bool multiple = ResolvePickMultiple(parameters?["mode"]);
            string prompt = parameters?["prompt"]?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(prompt))
                prompt = multiple ? "請選取元件，完成後按選項列的「完成」（ESC 取消）" : "請點選一個元件（ESC 取消）";

            var categoryNames = (parameters?["categories"] as JArray)?
                .Select(t => t?.ToString() ?? "")
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList() ?? new List<string>();
            HashSet<ElementId> allowedCategoryIds = ResolveCategoryIds(doc, categoryNames);

            ISelectionFilter filter = new CategorySelectionFilter(allowedCategoryIds);

            BringRevitToFront();

            var references = new List<Reference>();
            bool cancelled = false;
            try
            {
                if (multiple)
                    references.AddRange(uiDoc.Selection.PickObjects(ObjectType.Element, filter, prompt));
                else
                    references.Add(uiDoc.Selection.PickObject(ObjectType.Element, filter, prompt));
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                cancelled = true;
            }

            var elements = new JArray();
            foreach (Reference r in references)
            {
                Element e = doc.GetElement(r);
                if (e == null) continue;

                var item = new JObject
                {
                    ["Id"] = e.Id.GetIdValue(),
                    ["Name"] = e.Name,
                    ["Category"] = e.Category?.Name ?? "Unknown",
                };

                Element type = doc.GetElement(e.GetTypeId());
                if (type is ElementType et)
                {
                    item["FamilyName"] = et.FamilyName;
                    item["TypeName"] = et.Name;
                }

                if (e.LevelId != null && e.LevelId != ElementId.InvalidElementId)
                    item["Level"] = (doc.GetElement(e.LevelId) as Level)?.Name;

                if (r.GlobalPoint != null)
                {
                    item["PickPoint"] = new JObject
                    {
                        ["X"] = FeetToMmRounded(r.GlobalPoint.X),
                        ["Y"] = FeetToMmRounded(r.GlobalPoint.Y),
                        ["Z"] = FeetToMmRounded(r.GlobalPoint.Z),
                    };
                }

                elements.Add(item);
            }

            string sessionStatus = PickSessionStatus(multiple ? 0 : 1, elements.Count, cancelled);
            return new
            {
                Status = sessionStatus,
                Mode = multiple ? "multiple" : "single",
                CategoryFilter = categoryNames,
                PickedCount = elements.Count,
                Units = "mm",
                Elements = elements,
                Note = PickNote(sessionStatus),
            };
        }

        /// <summary>
        /// 品類名稱 → ElementId 集合。先試 BuiltInCategory（OST_Walls / Walls），
        /// 再對照文件品類清單的在地化名稱（牆）。有任何解析不到就整批報錯，不要靜默放寬篩選。
        /// </summary>
        private static HashSet<ElementId> ResolveCategoryIds(Document doc, List<string> names)
        {
            var ids = new HashSet<ElementId>();
            var unresolved = new List<string>();

            foreach (string name in names)
            {
                BuiltInCategory? bic = TryParseBuiltInCategory(name);
                Category? cat = null;
                if (bic.HasValue)
                {
                    try { cat = Category.GetCategory(doc, bic.Value); } catch { cat = null; }
                }
                if (cat == null)
                {
                    cat = doc.Settings.Categories.Cast<Category>()
                        .FirstOrDefault(c => string.Equals(c.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
                }

                if (cat == null) unresolved.Add(name);
                else ids.Add(cat.Id);
            }

            if (unresolved.Count > 0)
                throw new ArgumentException($"找不到這些品類：{string.Join("、", unresolved)}。可用 list_categories 查詢專案內的品類名稱，或用 OST_ 開頭的內建名稱（例如 OST_Walls）。");

            return ids;
        }

        /// <summary>只允許指定品類；集合為空 = 不限品類。</summary>
        private sealed class CategorySelectionFilter : ISelectionFilter
        {
            private readonly HashSet<ElementId> _allowed;

            public CategorySelectionFilter(HashSet<ElementId> allowed)
            {
                _allowed = allowed ?? new HashSet<ElementId>();
            }

            public bool AllowElement(Element elem)
            {
                if (elem == null) return false;
                if (_allowed.Count == 0) return true;
                return elem.Category != null && _allowed.Contains(elem.Category.Id);
            }

            public bool AllowReference(Reference reference, XYZ position) => true;
        }

        #endregion

        #region 共用

        private static string? PickNote(string status)
        {
            switch (status)
            {
                case "cancelled": return "使用者按了 ESC，沒有點選任何東西。";
                case "partial": return "使用者在點完指定數量前按了 ESC，只回傳已點的部分。";
                default: return null;
            }
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        /// <summary>
        /// 盡量把 Revit 視窗帶到前景，使用者不必自己切。Windows 可能拒絕背景程式搶前景
        /// （只會閃工作列），失敗不影響點選本身，所以吞掉例外。
        /// </summary>
        private void BringRevitToFront()
        {
            try
            {
                IntPtr handle = _uiApp.MainWindowHandle;
                if (handle != IntPtr.Zero) SetForegroundWindow(handle);
            }
            catch (Exception ex)
            {
                Logger.Info($"[Pick] 無法把 Revit 帶到前景：{ex.Message}");
            }
        }

        #endregion
    }
}
