using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using ClosedXML.Excel;
using Newtonsoft.Json.Linq;

// Revit 2025+ ElementId: int → long
#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// 面積計畫批次工具（proposal #173，實驗性，未經 Revit 實機驗證）。方法定義：domain/area-scheme-management.md。
    ///   get_area_plans_status（唯讀）、place_areas_from_rooms、renumber_areas、create_area_boundaries_from_rooms、
    ///   copy_areas_to_area_plan、delete_areas（破壞性）、export_area_list（唯讀，只寫新的 .xlsx）。
    /// 純邏輯（編號折疊、自然排序、分排、重編號計畫、種子點、邊界線鍵、重複保留規則、代號字母）在 AreaPlanLogic。
    /// 計數一律以相異 ElementId 為準；同方案同樓層的多張面積平面看到的是同一批 Area，不相加。
    /// </summary>
    public partial class CommandExecutor
    {
        #region 面積計畫工具（#173）共用

        private static double ApM2(double ft2) => UnitUtils.ConvertFromInternalUnits(ft2, UnitTypeId.SquareMeters);
        private static double ApM(double ft) => UnitUtils.ConvertFromInternalUnits(ft, UnitTypeId.Meters);
        private static double ApMm(double ft) => UnitUtils.ConvertFromInternalUnits(ft, UnitTypeId.Millimeters);
        private static double ApFt(double mm) => UnitUtils.ConvertToInternalUnits(mm, UnitTypeId.Millimeters);
        private static long ApId(ElementId id) => (long)id.GetIdValue();
        private static ElementId ApEid(long v) => ((IdType)v).ToElementId();

        /// <summary>「同區域多個面積」的 Revit 失敗定義 GUID。用方法取（不放 static 欄位），避免 API 不符時拖垮共用靜態建構子。</summary>
        private static Guid ApRedundantAreaGuid() => BuiltInFailures.RoomFailures.RoomsInSameRegionAreas.Guid;

        private sealed class ApWarn
        {
            public Guid Guid;
            public string Text;
            public List<long> Ids = new List<long>();
        }

        /// <summary>記錄交易中的失敗訊息（GUID、文字、元素）並吞掉警告；錯誤不處理，讓 Commit 回 RolledBack。</summary>
        private sealed class ApFailureRecorder : IFailuresPreprocessor
        {
            public readonly List<ApWarn> Warnings = new List<ApWarn>();
            public readonly List<string> Errors = new List<string>();

            public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
            {
                foreach (FailureMessageAccessor m in accessor.GetFailureMessages())
                {
                    var w = new ApWarn { Text = SafeText(m) };
                    try { w.Guid = m.GetFailureDefinitionId().Guid; } catch { }
                    try { w.Ids = m.GetFailingElementIds().Select(i => (long)i.GetIdValue()).ToList(); } catch { }
                    if (m.GetSeverity() == FailureSeverity.Warning)
                    {
                        Warnings.Add(w);
                        accessor.DeleteWarning(m);
                    }
                    else
                    {
                        Errors.Add(w.Text);
                    }
                }
                return FailureProcessingResult.Continue;
            }

            private static string SafeText(FailureMessageAccessor m)
            {
                try { return m.GetDescriptionText(); } catch { return ""; }
            }
        }

        private static Transaction ApTransaction(Document doc, string name, ApFailureRecorder recorder)
        {
            var t = new Transaction(doc, name);
            FailureHandlingOptions o = t.GetFailureHandlingOptions();
            o.SetFailuresPreprocessor(recorder);
            o.SetClearAfterRollback(true);
            t.SetFailureHandlingOptions(o);
            return t;
        }

        private static List<ApWarn> ApReadDocWarnings(Document doc)
        {
            var list = new List<ApWarn>();
            foreach (FailureMessage m in doc.GetWarnings())
            {
                var w = new ApWarn();
                try { w.Guid = m.GetFailureDefinitionId().Guid; } catch { }
                try { w.Text = m.GetDescriptionText(); } catch { w.Text = ""; }
                try { w.Ids = m.GetFailingElements().Select(i => (long)i.GetIdValue()).ToList(); } catch { }
                list.Add(w);
            }
            return list;
        }

        private static List<AreaScheme> ApSchemes(Document doc) =>
            new FilteredElementCollector(doc).OfClass(typeof(AreaScheme)).Cast<AreaScheme>().OrderBy(s => s.Name, StringComparer.Ordinal).ToList();

        private static List<ViewPlan> ApAreaPlans(Document doc) =>
            new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                .Where(v => !v.IsTemplate && v.ViewType == ViewType.AreaPlan).ToList();

        private static List<Area> ApAllAreas(Document doc) =>
            new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Areas).WhereElementIsNotElementType().OfType<Area>().ToList();

        private static ElementId ApSchemeIdOf(Area a)
        {
            try { return a.AreaScheme?.Id ?? ElementId.InvalidElementId; } catch { return ElementId.InvalidElementId; }
        }

        private static ElementId ApPlanSchemeId(ViewPlan v)
        {
            try { return v.AreaScheme?.Id ?? ElementId.InvalidElementId; } catch { return ElementId.InvalidElementId; }
        }

        private static bool ApIsPlaced(SpatialElement s) => s.Location != null;

        private static string ApName(SpatialElement s)
        {
            string n = null;
            try { n = s.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(); } catch { }
            if (n == null) { try { n = ((Element)s).Name; } catch { } }
            return n ?? "";
        }

        private static string ApNumber(SpatialElement s)
        {
            try { return s.Number ?? ""; } catch { return s.get_Parameter(BuiltInParameter.ROOM_NUMBER)?.AsString() ?? ""; }
        }

        private static string ApLevelName(Document doc, ElementId levelId)
        {
            if (levelId == null || levelId == ElementId.InvalidElementId) return "";
            return (doc.GetElement(levelId) as Level)?.Name ?? "";
        }

        private static double ApLevelElevation(Document doc, ElementId levelId)
        {
            if (levelId == null || levelId == ElementId.InvalidElementId) return double.MaxValue;
            return (doc.GetElement(levelId) as Level)?.Elevation ?? double.MaxValue;
        }

        private static AreaScheme ApResolveScheme(Document doc, JObject p, bool required)
        {
            IdType? sid = p["areaSchemeId"]?.Value<IdType?>();
            string sname = p["areaSchemeName"]?.Value<string>();
            var schemes = ApSchemes(doc);
            if (sid.HasValue)
            {
                var s = doc.GetElement(sid.Value.ToElementId()) as AreaScheme;
                if (s == null) throw new Exception($"areaSchemeId {sid.Value} 不是面積方案（AreaScheme）。可用方案：{string.Join(", ", schemes.Select(x => $"{x.Name}({x.Id.GetIdValue()})"))}");
                return s;
            }
            if (!string.IsNullOrWhiteSpace(sname))
            {
                var s = schemes.FirstOrDefault(x => x.Name == sname)
                        ?? schemes.FirstOrDefault(x => string.Equals(x.Name, sname, StringComparison.OrdinalIgnoreCase));
                if (s == null) throw new Exception($"找不到面積方案「{sname}」。可用方案：{string.Join(", ", schemes.Select(x => x.Name))}");
                return s;
            }
            if (required) throw new Exception("請提供 areaPlanViewId，或 areaSchemeId／areaSchemeName。");
            return null;
        }

        private static Level ApResolveLevel(Document doc, JObject p)
        {
            IdType? lid = p["levelId"]?.Value<IdType?>();
            string lname = p["levelName"]?.Value<string>();
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            if (lid.HasValue)
            {
                var l = doc.GetElement(lid.Value.ToElementId()) as Level;
                if (l == null) throw new Exception($"levelId {lid.Value} 不是樓層。");
                return l;
            }
            if (!string.IsNullOrWhiteSpace(lname))
            {
                var exact = levels.Where(x => x.Name == lname).ToList();
                if (exact.Count == 0) exact = levels.Where(x => string.Equals(x.Name, lname, StringComparison.OrdinalIgnoreCase)).ToList();
                if (exact.Count == 1) return exact[0];
                if (exact.Count > 1) throw new Exception($"樓層名稱「{lname}」對應多個樓層，請改用 levelId。");
                throw new Exception($"找不到樓層「{lname}」（只接受完全相同的名稱）。可用樓層：{string.Join(", ", levels.OrderBy(x => x.Elevation).Select(x => x.Name))}");
            }
            throw new Exception("使用 areaSchemeId／areaSchemeName 時必須同時提供 levelId 或 levelName。");
        }

        /// <summary>解析單一面積平面：areaPlanViewId 優先；否則方案＋樓層，找該方案該樓層的面積平面（多張時取 ElementId 最小者並回報）。</summary>
        private static ViewPlan ApResolveSinglePlan(Document doc, JObject p, List<string> notes)
        {
            IdType? vid = p["areaPlanViewId"]?.Value<IdType?>();
            if (vid.HasValue)
            {
                var v = doc.GetElement(vid.Value.ToElementId()) as ViewPlan;
                if (v == null || v.ViewType != ViewType.AreaPlan || v.IsTemplate)
                    throw new Exception($"areaPlanViewId {vid.Value} 不是面積平面（Area Plan）。");
                if (v.GenLevel == null) throw new Exception($"面積平面「{v.Name}」沒有關聯樓層。");
                return v;
            }
            AreaScheme scheme = ApResolveScheme(doc, p, true);
            Level level = ApResolveLevel(doc, p);
            var plans = ApAreaPlans(doc)
                .Where(v => ApPlanSchemeId(v) == scheme.Id && v.GenLevel != null && v.GenLevel.Id == level.Id)
                .OrderBy(v => ApId(v.Id)).ToList();
            if (plans.Count == 0)
                throw new Exception($"面積方案「{scheme.Name}」在樓層「{level.Name}」沒有面積平面。請先在 Revit 建立該面積平面（本工具不代為建立）。");
            if (plans.Count > 1)
                notes?.Add($"方案「{scheme.Name}」樓層「{level.Name}」有 {plans.Count} 張面積平面（看到的是同一批 Area），使用 ElementId 最小者「{plans[0].Name}」。");
            return plans[0];
        }

        /// <summary>空間元素的邊界迴圈（mm，曲線經 Tessellate 成折線，供點在多邊形內判斷）。</summary>
        private static List<IList<double[]>> ApLoopsMm(SpatialElement s, SpatialElementBoundaryLocation location)
        {
            var result = new List<IList<double[]>>();
            IList<IList<BoundarySegment>> loops;
            try
            {
                loops = s.GetBoundarySegments(new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = location });
            }
            catch { return result; }
            if (loops == null) return result;
            foreach (var loop in loops)
            {
                var pts = new List<double[]>();
                foreach (BoundarySegment seg in loop)
                {
                    Curve c = seg.GetCurve();
                    if (c == null) continue;
                    IList<XYZ> tess = c.Tessellate();
                    for (int i = 0; i < tess.Count - 1; i++)
                        pts.Add(new[] { ApMm(tess[i].X), ApMm(tess[i].Y) });
                }
                if (pts.Count >= 3) result.Add(pts);
            }
            return result;
        }

        private static double[] ApLocationMm(SpatialElement s)
        {
            var lp = s.Location as LocationPoint;
            return lp == null ? null : new[] { ApMm(lp.Point.X), ApMm(lp.Point.Y) };
        }

        /// <summary>曲線沿長度一半的點（直線與圓弧的正規化參數與長度成比例；其他曲線以折線累積長度求）。</summary>
        private static XYZ ApCurveMid(Curve c)
        {
            if (c is Line || c is Arc) return c.Evaluate(0.5, true);
            IList<XYZ> pts = c.Tessellate();
            double total = 0;
            for (int i = 0; i + 1 < pts.Count; i++) total += pts[i].DistanceTo(pts[i + 1]);
            double half = total / 2.0, acc = 0;
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                double d = pts[i].DistanceTo(pts[i + 1]);
                if (acc + d >= half && d > 0)
                {
                    double t = (half - acc) / d;
                    return pts[i] + (pts[i + 1] - pts[i]) * t;
                }
                acc += d;
            }
            return c.Evaluate(0.5, true);
        }

        private static string ApCurveKey(Curve c)
        {
            XYZ a = c.GetEndPoint(0), b = c.GetEndPoint(1), m = ApCurveMid(c);
            return AreaPlanLogic.SegmentKey(new[] { ApMm(a.X), ApMm(a.Y) }, new[] { ApMm(m.X), ApMm(m.Y) }, new[] { ApMm(b.X), ApMm(b.Y) }, 1.0);
        }

        /// <summary>視圖中既有面積邊界線（OST_AreaSchemeLines）的幾何鍵。</summary>
        private static HashSet<string> ApExistingLineKeys(Document doc, View view)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (CurveElement ce in new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_AreaSchemeLines)
                         .WhereElementIsNotElementType().OfType<CurveElement>())
            {
                Curve c = ce.GeometryCurve;
                if (c != null) keys.Add(ApCurveKey(c));
            }
            return keys;
        }

        private static SketchPlane ApSketchPlane(Document doc, ViewPlan plan)
        {
            SketchPlane sp = plan.SketchPlane;
            if (sp != null) return sp;
            return SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, plan.GenLevel.Elevation)));
        }

        /// <summary>以 Z 平移把曲線移到草圖平面高度（不用端點重建，弧仍為弧）。</summary>
        private static Curve ApToZ(Curve c, double z)
        {
            double dz = z - c.GetEndPoint(0).Z;
            if (Math.Abs(dz) < 1e-9) return c;
            return c.CreateTransformed(Transform.CreateTranslation(new XYZ(0, 0, dz)));
        }

        /// <summary>Area 狀態：Unplaced &gt; NotEnclosed &gt; Redundant &gt; OtherWarning &gt; Ok。</summary>
        private static string ApStatus(Area a, HashSet<long> redundantIds, Dictionary<long, List<ApWarn>> warnsById)
        {
            if (!ApIsPlaced(a)) return "Unplaced";
            if (a.Area <= 0) return "NotEnclosed";
            long id = ApId(a.Id);
            if (redundantIds.Contains(id)) return "Redundant";
            if (warnsById.ContainsKey(id)) return "OtherWarning";
            return "Ok";
        }

        private static void ApIndexWarnings(List<ApWarn> warnings, out HashSet<long> redundantIds, out Dictionary<long, List<ApWarn>> warnsById, out List<List<long>> redundantGroups)
        {
            Guid rg = ApRedundantAreaGuid();
            redundantIds = new HashSet<long>();
            warnsById = new Dictionary<long, List<ApWarn>>();
            redundantGroups = new List<List<long>>();
            foreach (var w in warnings)
            {
                if (w.Guid == rg)
                {
                    redundantGroups.Add(w.Ids.Distinct().ToList());
                    foreach (long id in w.Ids) redundantIds.Add(id);
                }
                foreach (long id in w.Ids)
                {
                    List<ApWarn> l;
                    if (!warnsById.TryGetValue(id, out l)) warnsById[id] = l = new List<ApWarn>();
                    l.Add(w);
                }
            }
        }

        /// <summary>輸出 .xlsx 路徑檢查：絕對路徑、.xlsx、資料夾存在、檔案不存在（既有檔一律拒絕，不覆寫）。</summary>
        private static string ApCheckNewXlsx(string path)
        {
            string err = AreaPlanLogic.ValidateXlsxPathShape(path);
            if (err != null) return err;
            if (File.Exists(path)) return $"檔案已存在，拒絕覆寫：{path}";
            string dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return $"資料夾不存在：{dir}";
            return null;
        }

        private sealed class ApSheet
        {
            public string Name;
            public List<string> Headers = new List<string>();
            public List<object[]> Rows = new List<object[]>();
        }

        /// <summary>寫新的 .xlsx（呼叫前已檢查路徑）。只寫外部檔，不碰模型。</summary>
        private static void ApWriteWorkbook(string path, List<ApSheet> sheets)
        {
            string err = ApCheckNewXlsx(path);
            if (err != null) throw new Exception(err);
            using (var wb = new XLWorkbook())
            {
                var used = new List<string>();
                foreach (var s in sheets)
                {
                    var ws = wb.Worksheets.Add(AreaPlanLogic.SafeSheetName(s.Name, used));
                    for (int c = 0; c < s.Headers.Count; c++)
                    {
                        ws.Cell(1, c + 1).Value = s.Headers[c];
                        ws.Cell(1, c + 1).Style.Font.SetBold();
                    }
                    int r = 2;
                    foreach (var row in s.Rows)
                    {
                        for (int c = 0; c < row.Length; c++)
                        {
                            object v = row[c];
                            var cell = ws.Cell(r, c + 1);
                            if (v == null) continue;
                            if (v is double d) cell.Value = d;
                            else if (v is int i) cell.Value = i;
                            else if (v is long l) cell.Value = (double)l;
                            else if (v is bool b) cell.Value = b;
                            else cell.Value = Convert.ToString(v, CultureInfo.InvariantCulture);
                        }
                        r++;
                    }
                    ws.SheetView.FreezeRows(1);
                    ws.Columns().AdjustToContents();
                }
                if (sheets.Count == 0) wb.Worksheets.Add("Empty");
                wb.SaveAs(path);
            }
        }

        private static List<string> ApReadStringArray(JObject p, string key)
        {
            JToken raw = p[key];
            if (raw == null || raw.Type == JTokenType.Null) return null;
            var arr = raw as JArray;
            if (arr == null) throw new Exception($"參數 {key} 必須是字串陣列。");
            return arr.Select(t => t.Value<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        }

        private static object ApParamValue(Parameter prm)
        {
            if (prm == null || !prm.HasValue) return null;
            switch (prm.StorageType)
            {
                case StorageType.String: return prm.AsString();
                case StorageType.Integer: return prm.AsInteger();
                case StorageType.Double: return prm.AsDouble();
                case StorageType.ElementId: return ApId(prm.AsElementId());
                default: return null;
            }
        }

        private static string ApParamText(Element e, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            Parameter prm = e.LookupParameter(name);
            if (prm == null) return null;
            if (prm.StorageType == StorageType.String) return prm.AsString() ?? "";
            return prm.AsValueString() ?? Convert.ToString(ApParamValue(prm), CultureInfo.InvariantCulture) ?? "";
        }

        private static bool ApSetParamValue(Parameter prm, object value)
        {
            if (prm == null || prm.IsReadOnly) return false;
            if (value == null) return true;
            switch (prm.StorageType)
            {
                case StorageType.String: return prm.Set(Convert.ToString(value, CultureInfo.InvariantCulture));
                case StorageType.Integer: return prm.Set(Convert.ToInt32(value, CultureInfo.InvariantCulture));
                case StorageType.Double: return prm.Set(Convert.ToDouble(value, CultureInfo.InvariantCulture));
                case StorageType.ElementId: return prm.Set(ApEid(Convert.ToInt64(value, CultureInfo.InvariantCulture)));
                default: return false;
            }
        }

        // ───── 放置（試放與實際寫入共用） ─────

        private sealed class ApPlaceItem
        {
            public string Key;            // 回報用（房間 Id 或來源 Area Id）
            public double[] SeedMm;
            public string Number;         // null = 不寫；"" = 清空
            public string Name;           // null = 不寫；"" = 清空
            public Dictionary<string, object> Extra = new Dictionary<string, object>();
            // 結果
            public bool Failed;
            public string Note;
            public bool Enclosed;
            public bool Redundant;
            public double AreaM2;
            public long? AreaId;
            public long? TagId;
        }

        private sealed class ApPlaceOutcome
        {
            public bool TransactionCommitted;
            public string Failure;
            public int LinesCreated;
            public List<long> LineIds = new List<long>();
            public List<string> Errors = new List<string>();
        }

        /// <summary>
        /// 在 TransactionGroup 內以單一 Transaction 畫線＋放 Area＋寫資料＋標籤，提交後量測（面積、是否觸發「同區域多個面積」警告）。
        /// keep=false（試放）：每筆失敗只記在該筆，最後整組 RollBack（finally 保證）。
        /// keep=true（寫入）：任一筆失敗、未圍出、多餘、交易未提交 → 整組 RollBack 並回報；全部通過才 Assimilate。
        /// </summary>
        private static ApPlaceOutcome ApExecutePlacement(Document doc, ViewPlan plan, List<Curve> curves, List<ApPlaceItem> items, bool addTags, bool keep, string name)
        {
            var outcome = new ApPlaceOutcome();
            foreach (var it in items) { it.Failed = false; it.Note = null; it.Enclosed = false; it.Redundant = false; it.AreaM2 = 0; it.AreaId = null; it.TagId = null; }
            var created = new Dictionary<ApPlaceItem, Area>();
            var recorder = new ApFailureRecorder();

            using (var tg = new TransactionGroup(doc, name))
            {
                tg.Start();
                bool finished = false;
                try
                {
                    using (Transaction t = ApTransaction(doc, name, recorder))
                    {
                        t.Start();
                        if (curves.Count > 0)
                        {
                            SketchPlane sp = ApSketchPlane(doc, plan);
                            double z = sp.GetPlane().Origin.Z;
                            foreach (Curve c in curves)
                            {
                                ModelCurve mc = doc.Create.NewAreaBoundaryLine(sp, ApToZ(c, z), plan);
                                outcome.LineIds.Add(ApId(mc.Id));
                            }
                            outcome.LinesCreated = outcome.LineIds.Count;
                            doc.Regenerate();
                        }
                        foreach (var it in items)
                        {
                            try
                            {
                                var uv = new UV(ApFt(it.SeedMm[0]), ApFt(it.SeedMm[1]));
                                Area area = doc.Create.NewArea(plan, uv);
                                created[it] = area;
                                if (it.Number != null)
                                {
                                    Parameter p = area.get_Parameter(BuiltInParameter.ROOM_NUMBER);
                                    if (p == null || !p.Set(it.Number)) throw new Exception($"編號「{it.Number}」寫入被拒。");
                                }
                                if (it.Name != null)
                                {
                                    Parameter p = area.get_Parameter(BuiltInParameter.ROOM_NAME);
                                    if (p == null || !p.Set(it.Name)) throw new Exception($"名稱「{it.Name}」寫入被拒。");
                                }
                                foreach (var kv in it.Extra)
                                {
                                    if (!ApSetParamValue(area.LookupParameter(kv.Key), kv.Value))
                                        throw new Exception($"參數「{kv.Key}」在目標 Area 不存在、唯讀或寫入被拒。");
                                }
                                if (addTags)
                                {
                                    AreaTag tag = doc.Create.NewAreaTag(plan, area, uv);
                                    if (tag == null) throw new Exception("面積標籤建立失敗。");
                                    it.TagId = ApId(tag.Id);
                                }
                            }
                            catch (Exception ex)
                            {
                                if (keep) throw new Exception($"{it.Key}：{ex.Message}", ex);
                                it.Failed = true;
                                it.Note = ex.Message;
                            }
                        }
                        doc.Regenerate();
                        TransactionStatus st = t.Commit();
                        outcome.TransactionCommitted = st == TransactionStatus.Committed;
                        outcome.Errors.AddRange(recorder.Errors);
                        if (!outcome.TransactionCommitted)
                            outcome.Failure = $"交易未提交（狀態 {st}）：{string.Join("；", recorder.Errors.DefaultIfEmpty("Revit 回報錯誤"))}";
                    }

                    if (outcome.TransactionCommitted)
                    {
                        Guid rg = ApRedundantAreaGuid();
                        var order = items.Select((it, i) => new { it, i }).ToDictionary(x => x.it, x => x.i);
                        var newIds = new Dictionary<long, ApPlaceItem>();
                        foreach (var kv in created)
                        {
                            if (!kv.Value.IsValidObject) { kv.Key.Failed = true; kv.Key.Note = "放置後元素已不存在。"; continue; }
                            kv.Key.AreaId = ApId(kv.Value.Id);
                            newIds[kv.Key.AreaId.Value] = kv.Key;
                            kv.Key.AreaM2 = Math.Round(ApM2(kv.Value.Area), 4);
                            kv.Key.Enclosed = kv.Value.Area > 0;
                            if (!kv.Key.Enclosed && !kv.Key.Failed) kv.Key.Note = "未圍出面積（面積 0）。";
                        }
                        foreach (var w in recorder.Warnings.Where(w => w.Guid == rg))
                        {
                            var involved = w.Ids.Where(newIds.ContainsKey).Select(id => newIds[id]).OrderBy(x => order[x]).ToList();
                            if (involved.Count == 0) continue;
                            bool hasExisting = w.Ids.Any(id => !newIds.ContainsKey(id));
                            // 與既有 Area 同區域 → 本批全部多餘；只有本批互撞 → 保留第一個，其餘多餘
                            foreach (var x in hasExisting ? involved : involved.Skip(1))
                            {
                                x.Redundant = true;
                                if (!x.Failed) x.Note = hasExisting ? "與既有 Area 位於同一區域（Revit 同區域多個面積警告）。" : "與本次先放置的 Area 位於同一區域（Revit 同區域多個面積警告）。";
                            }
                        }
                    }

                    if (!keep)
                    {
                        tg.RollBack();
                        finished = true;
                    }
                    else
                    {
                        var bad = items.Where(i => i.Failed || !i.Enclosed || i.Redundant).ToList();
                        if (!outcome.TransactionCommitted || bad.Count > 0)
                        {
                            tg.RollBack();
                            finished = true;
                            if (outcome.Failure == null)
                                outcome.Failure = $"{bad.Count} 筆未通過（未圍出或多餘），整批已回滾：" + string.Join("；", bad.Take(10).Select(b => $"{b.Key} {b.Note}"));
                            foreach (var it in items) { it.AreaId = null; it.TagId = null; }
                            outcome.LineIds.Clear();
                            outcome.LinesCreated = 0;
                        }
                        else
                        {
                            TransactionStatus gs = tg.Assimilate();
                            finished = true;
                            if (gs != TransactionStatus.Committed)
                            {
                                outcome.Failure = $"交易群組未提交（狀態 {gs}），Revit 已回滾。";
                                foreach (var it in items) { it.AreaId = null; it.TagId = null; }
                                outcome.LineIds.Clear();
                                outcome.LinesCreated = 0;
                            }
                        }
                    }
                }
                catch (Exception ex) when (!keep)
                {
                    // 試放：任何未預期的例外（例如邊界線建立被拒）只回報，不中斷預覽
                    outcome.Failure = $"試放失敗：{ex.Message}";
                    outcome.TransactionCommitted = false;
                }
                finally
                {
                    if (!finished && tg.HasStarted() && !tg.HasEnded()) tg.RollBack();
                }
            }
            return outcome;
        }

        #endregion

        #region get_area_plans_status（唯讀）

        private object GetAreaPlansStatus(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string schemeName = parameters["areaSchemeName"]?.Value<string>();
            bool details = parameters["includeAreaDetails"]?.Value<bool?>() ?? false;

            var schemes = ApSchemes(doc);
            if (!string.IsNullOrWhiteSpace(schemeName))
            {
                var match = schemes.Where(s => s.Name == schemeName).ToList();
                if (match.Count == 0) match = schemes.Where(s => string.Equals(s.Name, schemeName, StringComparison.OrdinalIgnoreCase)).ToList();
                if (match.Count == 0) throw new Exception($"找不到面積方案「{schemeName}」。可用方案：{string.Join(", ", schemes.Select(s => s.Name))}");
                schemes = match;
            }

            List<ApWarn> warnings = ApReadDocWarnings(doc);
            HashSet<long> redundantIds; Dictionary<long, List<ApWarn>> warnsById; List<List<long>> groups;
            ApIndexWarnings(warnings, out redundantIds, out warnsById, out groups);

            var allAreas = ApAllAreas(doc);
            var plans = ApAreaPlans(doc);
            var result = new List<object>();
            foreach (AreaScheme scheme in schemes)
            {
                var areas = allAreas.Where(a => ApSchemeIdOf(a) == scheme.Id).GroupBy(a => ApId(a.Id)).Select(g => g.First()).ToList();
                var statuses = areas.ToDictionary(a => ApId(a.Id), a => ApStatus(a, redundantIds, warnsById));
                var schemePlans = plans.Where(v => ApPlanSchemeId(v) == scheme.Id).OrderBy(v => ApLevelElevation(doc, v.GenLevel?.Id)).ThenBy(v => v.Name).ToList();
                bool gross = false;
                try { gross = scheme.IsGrossBuildingArea; } catch { }

                result.Add(new
                {
                    SchemeId = ApId(scheme.Id),
                    SchemeName = scheme.Name,
                    IsGrossBuildingArea = gross,
                    DistinctAreas = areas.Count,
                    StatusCounts = new
                    {
                        Unplaced = statuses.Values.Count(s => s == "Unplaced"),
                        NotEnclosed = statuses.Values.Count(s => s == "NotEnclosed"),
                        Redundant = statuses.Values.Count(s => s == "Redundant"),
                        OtherWarning = statuses.Values.Count(s => s == "OtherWarning"),
                        Ok = statuses.Values.Count(s => s == "Ok")
                    },
                    Levels = areas.GroupBy(a => a.LevelId == null ? -1L : ApId(a.LevelId))
                        .OrderBy(g => ApLevelElevation(doc, g.First().LevelId))
                        .Select(g => new
                        {
                            LevelId = g.Key,
                            LevelName = ApLevelName(doc, g.First().LevelId),
                            DistinctAreas = g.Count(),
                            PlacedAreaM2 = Math.Round(g.Where(a => ApIsPlaced(a) && a.Area > 0).Sum(a => ApM2(a.Area)), 4)
                        }).ToList(),
                    Plans = schemePlans.Select(v => new
                    {
                        ViewId = ApId(v.Id),
                        ViewName = v.Name,
                        LevelId = v.GenLevel == null ? (long?)null : ApId(v.GenLevel.Id),
                        LevelName = v.GenLevel?.Name,
                        // 同方案同樓層的每張平面看到同一批 Area：此數字只代表「這張平面看到的」，不可跨平面相加
                        AreasSeenInThisPlan = v.GenLevel == null ? 0 : areas.Count(a => a.LevelId == v.GenLevel.Id)
                    }).ToList(),
                    NonOkAreas = details
                        ? areas.Where(a => statuses[ApId(a.Id)] != "Ok").OrderBy(a => ApLevelElevation(doc, a.LevelId)).ThenBy(a => ApNumber(a), Comparer<string>.Create(AreaPlanLogic.NaturalCompare))
                            .Select(a =>
                            {
                                List<ApWarn> ws;
                                warnsById.TryGetValue(ApId(a.Id), out ws);
                                return (object)new
                                {
                                    ElementId = ApId(a.Id),
                                    Number = ApNumber(a),
                                    Name = ApName(a),
                                    LevelName = ApLevelName(doc, a.LevelId),
                                    Status = statuses[ApId(a.Id)],
                                    AreaM2 = Math.Round(ApM2(a.Area), 4),
                                    Warnings = (ws ?? new List<ApWarn>()).Select(w => new { FailureGuid = w.Guid.ToString(), Text = w.Text, ElementIds = w.Ids }).ToList()
                                };
                            }).ToList()
                        : null
                });
            }

            return new
            {
                Schemes = result,
                Note = "DistinctAreas 為相異 ElementId 數；同方案同樓層的多張面積平面看到同一批 Area，AreasSeenInThisPlan 不可相加。Redundant 以 Revit 失敗定義 GUID（RoomsInSameRegionAreas）判定，不比對警告文字。",
                RedundantFailureGuid = ApRedundantAreaGuid().ToString()
            };
        }

        #endregion

        #region place_areas_from_rooms

        private object PlaceAreasFromRooms(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var notes = new List<string>();
            ViewPlan plan = ApResolveSinglePlan(doc, parameters, notes);
            AreaScheme scheme = plan.AreaScheme;
            Level level = plan.GenLevel;

            string numberSource = (parameters["numberSource"]?.Value<string>() ?? "room").Trim().ToLowerInvariant();
            string nameSource = (parameters["nameSource"]?.Value<string>() ?? "room").Trim().ToLowerInvariant();
            string seqPrefix = parameters["sequencePrefix"]?.Value<string>() ?? "";
            int seqStart = parameters["sequenceStart"]?.Value<int?>() ?? 1;
            int seqDigits = parameters["sequenceDigits"]?.Value<int?>() ?? 0;
            string fixedName = parameters["fixedName"]?.Value<string>();
            bool addTags = parameters["addTags"]?.Value<bool?>() ?? true;
            bool dryRun = parameters["dryRun"]?.Value<bool?>() ?? true;
            if (numberSource != "room" && numberSource != "sequence" && numberSource != "none")
                throw new Exception($"numberSource 只接受 room / sequence / none，收到 '{numberSource}'。");
            if (nameSource != "room" && nameSource != "fixed" && nameSource != "none")
                throw new Exception($"nameSource 只接受 room / fixed / none，收到 '{nameSource}'。");
            if (nameSource == "fixed" && string.IsNullOrEmpty(fixedName))
                throw new Exception("nameSource=fixed 時必須提供 fixedName。");
            if (seqDigits < 0 || seqDigits > 10) throw new Exception("sequenceDigits 必須介於 0 到 10。");

            // 房間
            var levelRooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                .OfType<Room>().Where(r => r.LevelId == level.Id).ToList();
            List<IdType> roomIds = ReadIdArray(parameters, "roomIds");
            List<Room> rooms;
            if (roomIds != null)
            {
                rooms = new List<Room>();
                foreach (IdType rid in roomIds)
                {
                    var r = doc.GetElement(rid.ToElementId()) as Room;
                    if (r == null) throw new Exception($"roomIds 中的 {rid} 不是房間。");
                    if (r.LevelId != level.Id) throw new Exception($"房間 {rid} 不在面積平面的樓層「{level.Name}」上。");
                    rooms.Add(r);
                }
            }
            else rooms = levelRooms;

            // 既有 Area（本方案本樓層，已放置且有面積）
            var schemeAreas = ApAllAreas(doc).Where(a => ApSchemeIdOf(a) == scheme.Id).ToList();
            var existingLoops = schemeAreas.Where(a => a.LevelId == level.Id && ApIsPlaced(a) && a.Area > 0)
                .Select(a => new { Id = ApId(a.Id), Loops = ApLoopsMm(a, SpatialElementBoundaryLocation.Finish) }).ToList();
            var existingNumbers = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var a in schemeAreas)
            {
                string f = AreaPlanLogic.FoldNumber(ApNumber(a));
                if (f.Length > 0 && !existingNumbers.ContainsKey(f)) existingNumbers[f] = ApId(a.Id);
            }

            var skipped = new List<object>();
            var candidates = new List<ApPlaceItem>();
            var roomOf = new Dictionary<ApPlaceItem, Room>();
            var seedSource = new Dictionary<ApPlaceItem, string>();
            foreach (Room r in rooms.OrderBy(x => ApId(x.Id)))
            {
                long rid = ApId(r.Id);
                if (!ApIsPlaced(r)) { skipped.Add(new { RoomId = rid, Number = r.Number, Reason = "房間未放置。" }); continue; }
                if (r.Area <= 0) { skipped.Add(new { RoomId = rid, Number = r.Number, Reason = "房間未封閉（面積 0）。" }); continue; }
                var loops = ApLoopsMm(r, SpatialElementBoundaryLocation.Finish);
                string src;
                double[] seed = AreaPlanLogic.ChooseSeed(ApLocationMm(r), loops, out src);
                if (seed == null) { skipped.Add(new { RoomId = rid, Number = r.Number, Reason = "找不到房間內部的種子點（讀不到邊界）。" }); continue; }
                var cover = existingLoops.FirstOrDefault(e => AreaPlanLogic.PointInLoops(seed[0], seed[1], e.Loops));
                if (cover != null) { skipped.Add(new { RoomId = rid, Number = r.Number, Reason = $"種子點已在既有 Area {cover.Id} 內（重跑為 no-op）。" }); continue; }
                var item = new ApPlaceItem { Key = "Room " + rid.ToString(CultureInfo.InvariantCulture), SeedMm = seed };
                candidates.Add(item);
                roomOf[item] = r;
                seedSource[item] = src;
            }

            // 編號與名稱
            if (numberSource == "sequence")
            {
                var ordered = AreaPlanLogic.OrderByPosition(candidates.Select((c, i) => new AreaPlanLogic.OrderItem
                { Id = i.ToString(CultureInfo.InvariantCulture), HasPosition = true, X = c.SeedMm[0], Y = c.SeedMm[1] }), false, 1000.0);
                long n = seqStart;
                foreach (var o in ordered)
                    candidates[int.Parse(o.Id, CultureInfo.InvariantCulture)].Number = AreaPlanLogic.FormatNumber(seqPrefix, level.Name, n++, seqDigits);
            }
            foreach (var c in candidates)
            {
                Room r = roomOf[c];
                if (numberSource == "room") c.Number = r.Number ?? "";
                else if (numberSource == "none") c.Number = "";
                c.Name = nameSource == "room" ? ApName(r) : nameSource == "fixed" ? fixedName : "";
            }

            // 編號衝突：與既有 Area（同方案）或本批互相
            var blocked = new List<object>();
            var batchNumbers = new Dictionary<string, string>(StringComparer.Ordinal);
            var toTry = new List<ApPlaceItem>();
            foreach (var c in candidates)
            {
                string f = AreaPlanLogic.FoldNumber(c.Number);
                long holder;
                string other;
                if (f.Length > 0 && existingNumbers.TryGetValue(f, out holder))
                    blocked.Add(new { c.Key, c.Number, Reason = $"編號與既有 Area {holder}（同方案）重複，不自動改號。" });
                else if (f.Length > 0 && batchNumbers.TryGetValue(f, out other))
                    blocked.Add(new { c.Key, c.Number, Reason = $"編號與本次 {other} 重複，不自動改號。" });
                else
                {
                    if (f.Length > 0) batchNumbers[f] = c.Key;
                    toTry.Add(c);
                }
            }

            // 試放（必定回滾）
            ApPlaceOutcome trial = toTry.Count > 0
                ? ApExecutePlacement(doc, plan, new List<Curve>(), toTry, addTags, false, "試放面積（回滾）")
                : new ApPlaceOutcome { TransactionCommitted = true };
            var trialOk = toTry.Where(i => !i.Failed && i.Enclosed && !i.Redundant).ToList();
            var trialBad = toTry.Where(i => !(!i.Failed && i.Enclosed && !i.Redundant)).ToList();
            int redundantCount = toTry.Count(i => i.Redundant);
            if (toTry.Count >= 2 && redundantCount * 2 >= toTry.Count)
                notes.Add($"試放時 {redundantCount}/{toTry.Count} 個種子落在同一區域：可能選錯面積方案（例如只量外輪廓的方案），請確認方案。");
            bool gross = false;
            try { gross = scheme.IsGrossBuildingArea; } catch { }
            if (gross) notes.Add("此方案為總建築面積（Gross Building Area），一個樓層通常只有一個外輪廓區域，逐房間放置多半會被判為多餘。");

            Func<ApPlaceItem, object> describe = i => new
            {
                i.Key,
                RoomNumber = roomOf[i].Number,
                SeedMm = new { X = Math.Round(i.SeedMm[0], 1), Y = Math.Round(i.SeedMm[1], 1) },
                SeedSource = seedSource[i],
                AreaNumber = i.Number,
                AreaName = i.Name,
                TrialAreaM2 = i.AreaM2,
                TrialEnclosed = i.Enclosed,
                TrialRedundant = i.Redundant,
                Note = i.Note
            };

            var preview = new
            {
                Plan = new { ViewId = ApId(plan.Id), ViewName = plan.Name, SchemeName = scheme.Name, LevelName = level.Name },
                RoomsConsidered = rooms.Count,
                WillPlace = trialOk.Select(describe).ToList(),
                TrialRejected = trialBad.Select(describe).ToList(),
                Blocked = blocked,
                Skipped = skipped,
                TrialError = trial.Failure,
                Notes = notes
            };

            if (dryRun)
                return new { DryRun = true, Preview = preview, Message = $"預覽：將放置 {trialOk.Count} 個 Area；試放未通過 {trialBad.Count}、編號衝突擋下 {blocked.Count}、略過 {skipped.Count}。尚未寫入。" };

            if (trial.Failure != null)
                throw new Exception($"試放交易失敗，未寫入：{trial.Failure}");
            if (numberSource == "sequence" && (blocked.Count > 0 || trialBad.Count > 0))
                throw new Exception($"numberSource=sequence 時有 {blocked.Count + trialBad.Count} 筆被擋，寫入會造成斷號，拒絕執行（domain §4.2 第 5 點）。請先處理預覽中的 Blocked／TrialRejected。");
            if (trialOk.Count == 0)
                return new { DryRun = false, Written = false, Preview = preview, Message = "沒有可放置的 Area（全部略過或被擋），模型未變更。" };

            ApPlaceOutcome real = ApExecutePlacement(doc, plan, new List<Curve>(), trialOk, addTags, true, "依房間放置面積");
            if (real.Failure != null)
                throw new Exception($"寫入失敗，已整批回滾：{real.Failure}");

            return new
            {
                DryRun = false,
                Written = true,
                Placed = trialOk.Select(i => new { i.Key, i.AreaId, i.TagId, Number = i.Number, Name = i.Name, i.AreaM2 }).ToList(),
                Preview = preview,
                Message = $"已放置 {trialOk.Count} 個 Area（單一交易群組已提交）；略過 {skipped.Count}、擋下 {blocked.Count + trialBad.Count}。"
            };
        }

        #endregion

        #region renumber_areas

        private object RenumberAreas(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var notes = new List<string>();
            AreaScheme scheme;
            HashSet<ElementId> levelFilter = null;
            IdType? vid = parameters["areaPlanViewId"]?.Value<IdType?>();
            string scopeText;
            if (vid.HasValue)
            {
                ViewPlan plan = ApResolveSinglePlan(doc, parameters, notes);
                scheme = plan.AreaScheme;
                levelFilter = new HashSet<ElementId> { plan.GenLevel.Id };
                scopeText = $"面積平面「{plan.Name}」（方案 {scheme.Name}／樓層 {plan.GenLevel.Name}）";
            }
            else
            {
                scheme = ApResolveScheme(doc, parameters, true);
                List<IdType> lids = ReadIdArray(parameters, "levelIds");
                if (lids != null)
                {
                    levelFilter = new HashSet<ElementId>();
                    foreach (IdType l in lids)
                    {
                        if (!(doc.GetElement(l.ToElementId()) is Level)) throw new Exception($"levelIds 中的 {l} 不是樓層。");
                        levelFilter.Add(l.ToElementId());
                    }
                }
                scopeText = $"方案「{scheme.Name}」" + (levelFilter == null ? "（全部樓層）" : $"（{levelFilter.Count} 個樓層）");
            }

            string sortBy = (parameters["sortBy"]?.Value<string>() ?? "position").Trim().ToLowerInvariant();
            string positionOrder = (parameters["positionOrder"]?.Value<string>() ?? "rows").Trim().ToLowerInvariant();
            if (positionOrder != "rows" && positionOrder != "columns") throw new Exception($"positionOrder 只接受 rows / columns，收到 '{positionOrder}'。");
            double tol = parameters["rowToleranceMm"]?.Value<double?>() ?? 1000.0;
            if (tol < 0) throw new Exception("rowToleranceMm 不可為負。");
            bool restart = parameters["restartPerLevel"]?.Value<bool?>() ?? true;
            string prefix = parameters["prefix"]?.Value<string>() ?? "";
            int start = parameters["start"]?.Value<int?>() ?? 1;
            int digits = parameters["digits"]?.Value<int?>() ?? 0;
            bool dryRun = parameters["dryRun"]?.Value<bool?>() ?? true;
            if (digits < 0 || digits > 10) throw new Exception("digits 必須介於 0 到 10。");

            var schemeAreas = ApAllAreas(doc).Where(a => ApSchemeIdOf(a) == scheme.Id).ToList();
            var inScope = schemeAreas.Where(a => levelFilter == null || (a.LevelId != null && levelFilter.Contains(a.LevelId))).ToList();
            var inScopeIds = new HashSet<long>(inScope.Select(a => ApId(a.Id)));
            var outside = schemeAreas.Where(a => !inScopeIds.Contains(ApId(a.Id))).Select(ApNumber).ToList();
            if (inScope.Count == 0) throw new Exception($"{scopeText} 沒有任何 Area。");

            var byLevel = inScope.GroupBy(a => a.LevelId ?? ElementId.InvalidElementId)
                .OrderBy(g => ApLevelElevation(doc, g.Key)).ToList();
            var entries = new List<AreaPlanLogic.RenumberEntry>();
            var meta = new Dictionary<string, Area>();
            long counter = start;
            foreach (var g in byLevel)
            {
                if (restart) counter = start;
                string levelName = ApLevelName(doc, g.Key);
                var items = g.Select(a =>
                {
                    double[] loc = ApLocationMm(a);
                    return new AreaPlanLogic.OrderItem
                    {
                        Id = ApId(a.Id).ToString(CultureInfo.InvariantCulture),
                        HasPosition = ApIsPlaced(a) && loc != null,
                        X = loc?[0] ?? 0,
                        Y = loc?[1] ?? 0,
                        Number = ApNumber(a),
                        Name = ApName(a),
                        Area = a.Area
                    };
                });
                foreach (var o in AreaPlanLogic.Order(items, sortBy, positionOrder == "columns", tol))
                {
                    Area a = g.First(x => ApId(x.Id).ToString(CultureInfo.InvariantCulture) == o.Id);
                    meta[o.Id] = a;
                    entries.Add(new AreaPlanLogic.RenumberEntry { Id = o.Id, OldNumber = o.Number, NewNumber = AreaPlanLogic.FormatNumber(prefix, levelName, counter++, digits) });
                }
            }

            AreaPlanLogic.RenumberPlan rp = AreaPlanLogic.PlanRenumber(entries, outside);
            var unplaced = entries.Where(e => !ApIsPlaced(meta[e.Id])).Select(e => new { ElementId = e.Id, e.OldNumber, e.NewNumber, LevelName = ApLevelName(doc, meta[e.Id].LevelId) }).ToList();
            object changes = rp.Changes.Select(e => new { ElementId = e.Id, LevelName = ApLevelName(doc, meta[e.Id].LevelId), Name = ApName(meta[e.Id]), e.OldNumber, e.NewNumber, Placed = ApIsPlaced(meta[e.Id]) }).ToList();

            if (dryRun || rp.Conflicts.Count > 0)
            {
                if (!dryRun)
                    throw new Exception($"有 {rp.Conflicts.Count} 個衝突，拒絕執行（未變更模型）：{string.Join("；", rp.Conflicts.Take(10))}");
                return new
                {
                    DryRun = true,
                    Scope = scopeText,
                    Changes = changes,
                    UnchangedCount = rp.Unchanged.Count,
                    UnplacedAreas = unplaced,
                    Conflicts = rp.Conflicts,
                    NeedsTwoPhase = rp.NeedsTwoPhase,
                    Notes = notes,
                    Message = $"預覽：{rp.Changes.Count} 個 Area 將改號、{rp.Unchanged.Count} 個不變、{unplaced.Count} 個未放置（附在最後）、{rp.Conflicts.Count} 個衝突。" + (rp.Conflicts.Count > 0 ? "有衝突時無法寫入。" : "")
                };
            }

            if (rp.Changes.Count == 0)
                return new { DryRun = false, Written = false, Scope = scopeText, Message = "所有編號已是目標值，模型未變更。" };

            var recorder = new ApFailureRecorder();
            using (Transaction t = ApTransaction(doc, "面積重編號", recorder))
            {
                t.Start();
                try
                {
                    if (rp.NeedsTwoPhase)
                    {
                        for (int i = 0; i < rp.Changes.Count; i++)
                            ApSetNumberOrThrow(meta[rp.Changes[i].Id], rp.TempNumbers[i]);
                    }
                    foreach (var e in rp.Changes)
                        ApSetNumberOrThrow(meta[e.Id], e.NewNumber);
                    TransactionStatus st = t.Commit();
                    if (st != TransactionStatus.Committed)
                        throw new Exception($"交易未提交（狀態 {st}）：{string.Join("；", recorder.Errors)}");
                }
                catch (Exception ex)
                {
                    if (t.GetStatus() == TransactionStatus.Started) t.RollBack();
                    throw new Exception($"重編號失敗，已整批回滾：{ex.Message}", ex);
                }
            }

            return new
            {
                DryRun = false,
                Written = true,
                Scope = scopeText,
                Changes = changes,
                UnchangedCount = rp.Unchanged.Count,
                UnplacedAreas = unplaced,
                UsedTwoPhase = rp.NeedsTwoPhase,
                Notes = notes,
                Message = $"已重編 {rp.Changes.Count} 個 Area（單一交易已提交" + (rp.NeedsTwoPhase ? "，含互換故走兩階段" : "") + "）。"
            };
        }

        private static void ApSetNumberOrThrow(Area a, string number)
        {
            Parameter p = a.get_Parameter(BuiltInParameter.ROOM_NUMBER);
            if (p == null || p.IsReadOnly || !p.Set(number))
                throw new Exception($"Area {ApId(a.Id)} 編號「{number}」寫入被拒。");
        }

        #endregion

        #region create_area_boundaries_from_rooms

        private object CreateAreaBoundariesFromRooms(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var notes = new List<string>();
            ViewPlan plan = ApResolveSinglePlan(doc, parameters, notes);
            Level level = plan.GenLevel;
            SpatialElementBoundaryLocation loc = ParseBoundaryLocation(parameters["boundaryLocation"]?.Value<string>() ?? "finish");
            bool dryRun = parameters["dryRun"]?.Value<bool?>() ?? true;

            List<IdType> roomIds = ReadIdArray(parameters, "roomIds");
            List<Room> rooms;
            if (roomIds != null)
            {
                rooms = new List<Room>();
                foreach (IdType rid in roomIds)
                {
                    var r = doc.GetElement(rid.ToElementId()) as Room;
                    if (r == null) throw new Exception($"roomIds 中的 {rid} 不是房間。");
                    if (r.LevelId != level.Id) throw new Exception($"房間 {rid} 不在面積平面的樓層「{level.Name}」上。");
                    rooms.Add(r);
                }
            }
            else
            {
                rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                    .OfType<Room>().Where(r => r.LevelId == level.Id).ToList();
            }

            HashSet<string> existing = ApExistingLineKeys(doc, plan);
            var batch = new HashSet<string>(StringComparer.Ordinal);
            var toCreate = new List<Curve>();
            var perRoom = new List<object>();
            int skippedExisting = 0, skippedBatchDup = 0, skippedRooms = 0, tooShort = 0;
            double shortTol = doc.Application.ShortCurveTolerance;

            foreach (Room r in rooms.OrderBy(x => ApId(x.Id)))
            {
                long rid = ApId(r.Id);
                if (!ApIsPlaced(r) || r.Area <= 0)
                {
                    skippedRooms++;
                    perRoom.Add(new { RoomId = rid, Number = r.Number, Reason = ApIsPlaced(r) ? "房間未封閉（面積 0）。" : "房間未放置。" });
                    continue;
                }
                IList<IList<BoundarySegment>> loops = r.GetBoundarySegments(new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = loc });
                int add = 0, ex = 0, dup = 0, sh = 0;
                foreach (var loop in loops ?? new List<IList<BoundarySegment>>())
                {
                    foreach (BoundarySegment seg in loop)
                    {
                        Curve c = seg.GetCurve();
                        if (c == null) continue;
                        if (c.Length < shortTol) { sh++; continue; }
                        string key = ApCurveKey(c);
                        if (existing.Contains(key)) { ex++; continue; }
                        if (!batch.Add(key)) { dup++; continue; }
                        toCreate.Add(c);
                        add++;
                    }
                }
                skippedExisting += ex; skippedBatchDup += dup; tooShort += sh;
                perRoom.Add(new { RoomId = rid, Number = r.Number, Name = ApName(r), ToCreate = add, SkippedExisting = ex, SkippedDuplicateInBatch = dup, SkippedTooShort = sh, Loops = loops?.Count ?? 0 });
            }

            var summary = new { ToCreate = toCreate.Count, SkippedExisting = skippedExisting, SkippedDuplicateInBatch = skippedBatchDup, SkippedTooShort = tooShort, SkippedRooms = skippedRooms, Rooms = rooms.Count };
            var planInfo = new { ViewId = ApId(plan.Id), ViewName = plan.Name, SchemeName = plan.AreaScheme?.Name, LevelName = level.Name, BoundaryLocation = loc.ToString() };

            if (dryRun)
                return new { DryRun = true, Plan = planInfo, Summary = summary, Rooms = perRoom, Notes = notes, Message = $"預覽：將建立 {toCreate.Count} 條面積邊界線；與視圖既有線相同 {skippedExisting}、本批重複 {skippedBatchDup}、過短 {tooShort}。不刪除既有線。尚未寫入。" };
            if (toCreate.Count == 0)
                return new { DryRun = false, Written = false, Plan = planInfo, Summary = summary, Rooms = perRoom, Message = "沒有需要建立的邊界線（重跑為 no-op），模型未變更。" };

            var created = new List<long>();
            var recorder = new ApFailureRecorder();
            using (Transaction t = ApTransaction(doc, "依房間建立面積邊界線", recorder))
            {
                t.Start();
                try
                {
                    SketchPlane sp = ApSketchPlane(doc, plan);
                    double z = sp.GetPlane().Origin.Z;
                    foreach (Curve c in toCreate)
                        created.Add(ApId(doc.Create.NewAreaBoundaryLine(sp, ApToZ(c, z), plan).Id));
                    TransactionStatus st = t.Commit();
                    if (st != TransactionStatus.Committed)
                        throw new Exception($"交易未提交（狀態 {st}）：{string.Join("；", recorder.Errors)}");
                }
                catch (Exception ex)
                {
                    if (t.GetStatus() == TransactionStatus.Started) t.RollBack();
                    throw new Exception($"建立邊界線失敗，已整批回滾：{ex.Message}", ex);
                }
            }

            return new { DryRun = false, Written = true, Plan = planInfo, Summary = summary, CreatedLineIds = created, Rooms = perRoom, Notes = notes, Message = $"已建立 {created.Count} 條面積邊界線（單一交易已提交）。" };
        }

        #endregion

        #region copy_areas_to_area_plan

        private object CopyAreasToAreaPlan(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            IdType? sid = parameters["sourceViewId"]?.Value<IdType?>();
            IdType? tid = parameters["targetViewId"]?.Value<IdType?>();
            if (!sid.HasValue || !tid.HasValue) throw new Exception("sourceViewId 與 targetViewId 皆為必填。");
            var src = doc.GetElement(sid.Value.ToElementId()) as ViewPlan;
            var dst = doc.GetElement(tid.Value.ToElementId()) as ViewPlan;
            if (src == null || src.ViewType != ViewType.AreaPlan || src.IsTemplate) throw new Exception($"sourceViewId {sid.Value} 不是面積平面。");
            if (dst == null || dst.ViewType != ViewType.AreaPlan || dst.IsTemplate) throw new Exception($"targetViewId {tid.Value} 不是面積平面。");
            if (src.GenLevel == null || dst.GenLevel == null || src.GenLevel.Id != dst.GenLevel.Id)
                throw new Exception($"來源與目標必須是同一樓層（來源：{src.GenLevel?.Name}，目標：{dst.GenLevel?.Name}）。不同樓層需要 Z 移動，悄悄畫在錯誤高度比拒絕更糟。");
            ElementId srcScheme = ApPlanSchemeId(src), dstScheme = ApPlanSchemeId(dst);
            if (srcScheme == dstScheme) throw new Exception("來源與目標是同一個面積方案；同方案的面積平面看到的是同一批 Area，不需要複製。");

            string copy = (parameters["copy"]?.Value<string>() ?? "both").Trim().ToLowerInvariant();
            if (copy != "both" && copy != "lines" && copy != "areas") throw new Exception($"copy 只接受 both / lines / areas，收到 '{copy}'。");
            List<string> extraNames = ApReadStringArray(parameters, "extraParameterNames") ?? new List<string>();
            bool addTags = parameters["addTags"]?.Value<bool?>() ?? true;
            bool dryRun = parameters["dryRun"]?.Value<bool?>() ?? true;
            Level level = src.GenLevel;

            // 線
            var lineCurves = new List<Curve>();
            int linesExisting = 0, linesSourceDup = 0, linesUnreadable = 0;
            if (copy != "areas")
            {
                HashSet<string> targetKeys = ApExistingLineKeys(doc, dst);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (CurveElement ce in new FilteredElementCollector(doc, src.Id).OfCategory(BuiltInCategory.OST_AreaSchemeLines)
                             .WhereElementIsNotElementType().OfType<CurveElement>().OrderBy(x => ApId(x.Id)))
                {
                    Curve c = ce.GeometryCurve;
                    if (c == null) { linesUnreadable++; continue; }
                    string key = ApCurveKey(c);
                    if (!seen.Add(key)) { linesSourceDup++; continue; }
                    if (targetKeys.Contains(key)) { linesExisting++; continue; }
                    lineCurves.Add(c);
                }
            }

            // 面積
            var items = new List<ApPlaceItem>();
            var skipped = new List<object>();
            var blocked = new List<object>();
            var missingSourceParams = new List<string>();
            var allAreas = ApAllAreas(doc);
            if (copy != "lines")
            {
                var targetAreas = allAreas.Where(a => ApSchemeIdOf(a) == dstScheme).ToList();
                var targetLoops = targetAreas.Where(a => a.LevelId == level.Id && ApIsPlaced(a) && a.Area > 0)
                    .Select(a => new { Id = ApId(a.Id), Loops = ApLoopsMm(a, SpatialElementBoundaryLocation.Finish) }).ToList();
                var targetNumbers = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var a in targetAreas)
                {
                    string f = AreaPlanLogic.FoldNumber(ApNumber(a));
                    if (f.Length > 0 && !targetNumbers.ContainsKey(f)) targetNumbers[f] = ApId(a.Id);
                }
                var batchNumbers = new HashSet<string>(StringComparer.Ordinal);
                foreach (Area a in allAreas.Where(x => ApSchemeIdOf(x) == srcScheme && x.LevelId == level.Id).OrderBy(x => ApId(x.Id)))
                {
                    long aid = ApId(a.Id);
                    string num = ApNumber(a);
                    if (!ApIsPlaced(a)) { skipped.Add(new { SourceAreaId = aid, Number = num, Reason = "來源面積未放置。" }); continue; }
                    if (a.Area <= 0) { skipped.Add(new { SourceAreaId = aid, Number = num, Reason = "來源面積未封閉（面積 0）。" }); continue; }
                    var loops = ApLoopsMm(a, SpatialElementBoundaryLocation.Finish);
                    if (loops.Count == 0) { skipped.Add(new { SourceAreaId = aid, Number = num, Reason = "讀不到來源邊界線幾何。" }); continue; }
                    string seedSrc;
                    double[] seed = AreaPlanLogic.ChooseSeed(ApLocationMm(a), loops, out seedSrc);
                    if (seed == null) { skipped.Add(new { SourceAreaId = aid, Number = num, Reason = "找不到來源面積內部的種子點。" }); continue; }
                    var cover = targetLoops.FirstOrDefault(t => AreaPlanLogic.PointInLoops(seed[0], seed[1], t.Loops));
                    if (cover != null) { skipped.Add(new { SourceAreaId = aid, Number = num, Reason = $"目標同區域已有 Area {cover.Id}（重跑為 no-op）。" }); continue; }
                    string f = AreaPlanLogic.FoldNumber(num);
                    long holder;
                    if (f.Length > 0 && targetNumbers.TryGetValue(f, out holder)) { blocked.Add(new { SourceAreaId = aid, Number = num, Reason = $"編號與目標方案 Area {holder} 重複。" }); continue; }
                    if (f.Length > 0 && !batchNumbers.Add(f)) { blocked.Add(new { SourceAreaId = aid, Number = num, Reason = "來源方案內有重複編號，複製後會在目標重複。" }); continue; }
                    var item = new ApPlaceItem { Key = "Area " + aid.ToString(CultureInfo.InvariantCulture), SeedMm = seed, Number = num, Name = ApName(a) };
                    foreach (string pn in extraNames)
                    {
                        Parameter sp = a.LookupParameter(pn);
                        if (sp == null) { missingSourceParams.Add($"Area {aid}：來源沒有參數「{pn}」，該參數不複製"); continue; }
                        item.Extra[pn] = ApParamValue(sp);
                    }
                    items.Add(item);
                }
            }

            // 試放：畫線＋放面積＋量測後回滾
            ApPlaceOutcome trial = (lineCurves.Count > 0 || items.Count > 0)
                ? ApExecutePlacement(doc, dst, lineCurves, items, addTags, false, "試複製面積（回滾）")
                : new ApPlaceOutcome { TransactionCommitted = true };
            var ok = items.Where(i => !i.Failed && i.Enclosed && !i.Redundant).ToList();
            var bad = items.Where(i => !(!i.Failed && i.Enclosed && !i.Redundant)).ToList();

            var preview = new
            {
                Source = new { ViewId = ApId(src.Id), ViewName = src.Name, SchemeName = src.AreaScheme?.Name },
                Target = new { ViewId = ApId(dst.Id), ViewName = dst.Name, SchemeName = dst.AreaScheme?.Name },
                LevelName = level.Name,
                Lines = new { ToCreate = lineCurves.Count, SkippedExistingInTarget = linesExisting, SkippedDuplicateInSource = linesSourceDup, Unreadable = linesUnreadable },
                Areas = new
                {
                    ToCreate = ok.Count,
                    TrialRejected = bad.Select(i => new { i.Key, i.Number, Reason = i.Failed ? i.Note : (i.Redundant ? i.Note : "複製後仍未圍出面積。") }).ToList(),
                    Blocked = blocked,
                    Skipped = skipped,
                    WillCreate = ok.Select(i => new { i.Key, i.Number, i.Name, TrialAreaM2 = i.AreaM2 }).ToList()
                },
                MissingSourceParameters = missingSourceParams,
                TrialError = trial.Failure
            };

            if (dryRun)
                return new { DryRun = true, Preview = preview, Message = $"預覽：將建立 {lineCurves.Count} 條線、{ok.Count} 個 Area；試放未通過 {bad.Count}、擋下 {blocked.Count}、略過 {skipped.Count}。尚未寫入。" };
            if (trial.Failure != null) throw new Exception($"試放交易失敗，未寫入：{trial.Failure}");
            if (lineCurves.Count == 0 && ok.Count == 0)
                return new { DryRun = false, Written = false, Preview = preview, Message = "沒有需要複製的線或 Area（重跑為 no-op），模型未變更。" };

            ApPlaceOutcome real = ApExecutePlacement(doc, dst, lineCurves, ok, addTags, true, "複製面積到其他面積方案");
            if (real.Failure != null) throw new Exception($"寫入失敗，已整批回滾：{real.Failure}");
            return new
            {
                DryRun = false,
                Written = true,
                LinesCreated = real.LinesCreated,
                AreasCreated = ok.Select(i => new { i.Key, i.AreaId, i.TagId, i.Number, i.AreaM2 }).ToList(),
                Preview = preview,
                Message = $"已複製 {real.LinesCreated} 條線、{ok.Count} 個 Area 到「{dst.Name}」（單一交易群組已提交）。"
            };
        }

        #endregion

        #region delete_areas（破壞性）

        private object DeleteAreas(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string mode = (parameters["mode"]?.Value<string>() ?? "").Trim().ToLowerInvariant();
            bool dryRun = parameters["dryRun"]?.Value<bool?>() ?? true;
            string backupPath = parameters["backupPath"]?.Value<string>();
            if (mode != "duplicates" && mode != "all") throw new Exception("mode 為必填，只接受 duplicates / all。");

            var allAreas = ApAllAreas(doc);
            var areaById = allAreas.GroupBy(a => ApId(a.Id)).ToDictionary(g => g.Key, g => g.First());
            var deleteAreaIds = new SortedSet<long>();
            var deleteLineIds = new SortedSet<long>();
            var groupsOut = new List<object>();
            var perView = new List<object>();

            if (mode == "duplicates")
            {
                string schemeName = parameters["areaSchemeName"]?.Value<string>();
                AreaScheme scheme = null;
                if (!string.IsNullOrWhiteSpace(schemeName)) scheme = ApResolveScheme(doc, new JObject { ["areaSchemeName"] = schemeName }, true);
                HashSet<long> rIds; Dictionary<long, List<ApWarn>> wById; List<List<long>> groups;
                ApIndexWarnings(ApReadDocWarnings(doc), out rIds, out wById, out groups);
                var areaGroups = groups.Select(g => g.Where(areaById.ContainsKey).ToList()).Where(g => g.Count >= 2).ToList();
                foreach (var comp in AreaPlanLogic.MergeGroups(areaGroups))
                {
                    if (scheme != null && !comp.All(id => ApSchemeIdOf(areaById[id]) == scheme.Id)) continue;
                    var members = comp.Select(id => new AreaPlanLogic.DuplicateMember
                    {
                        Id = id,
                        HasData = AreaPlanLogic.FoldNumber(ApNumber(areaById[id])).Length > 0 || !string.IsNullOrWhiteSpace(ApName(areaById[id]))
                    }).ToList();
                    var d = AreaPlanLogic.DecideDuplicateGroup(members);
                    foreach (long id in d.DeleteIds) deleteAreaIds.Add(id);
                    groupsOut.Add(new
                    {
                        Members = comp.Select(id => new { ElementId = id, Number = ApNumber(areaById[id]), Name = ApName(areaById[id]), SchemeName = areaById[id].AreaScheme?.Name, LevelName = ApLevelName(doc, areaById[id].LevelId) }).ToList(),
                        d.KeepId,
                        d.DeleteIds,
                        d.Reason
                    });
                }
            }
            else
            {
                List<IdType> vids = ReadIdArray(parameters, "areaPlanViewIds");
                if (vids == null) throw new Exception("mode=all 時 areaPlanViewIds 為必填。");
                bool delAreas = parameters["deleteAreas"]?.Value<bool?>() ?? true;
                bool delLines = parameters["deleteBoundaryLines"]?.Value<bool?>() ?? false;
                if (!delAreas && !delLines) throw new Exception("deleteAreas 與 deleteBoundaryLines 皆為 false，沒有要刪除的東西。");
                foreach (IdType v in vids)
                {
                    var plan = doc.GetElement(v.ToElementId()) as ViewPlan;
                    if (plan == null || plan.ViewType != ViewType.AreaPlan || plan.IsTemplate || plan.GenLevel == null)
                        throw new Exception($"areaPlanViewIds 中的 {v} 不是面積平面。");
                    ElementId sch = ApPlanSchemeId(plan);
                    var seenAreas = allAreas.Where(a => ApSchemeIdOf(a) == sch && a.LevelId == plan.GenLevel.Id).Select(a => ApId(a.Id)).ToList();
                    var seenLines = new FilteredElementCollector(doc, plan.Id).OfCategory(BuiltInCategory.OST_AreaSchemeLines)
                        .WhereElementIsNotElementType().ToElementIds().Select(ApId).ToList();
                    if (delAreas) foreach (long id in seenAreas) deleteAreaIds.Add(id);
                    if (delLines) foreach (long id in seenLines) deleteLineIds.Add(id);
                    perView.Add(new { ViewId = (long)v, ViewName = plan.Name, AreasSeenInThisView = delAreas ? seenAreas.Count : 0, LinesSeenInThisView = delLines ? seenLines.Count : 0 });
                }
            }

            int withData = deleteAreaIds.Count(id => AreaPlanLogic.FoldNumber(ApNumber(areaById[id])).Length > 0 || !string.IsNullOrWhiteSpace(ApName(areaById[id])));
            var areaDetails = deleteAreaIds.Select(id => new { ElementId = id, Number = ApNumber(areaById[id]), Name = ApName(areaById[id]), SchemeName = areaById[id].AreaScheme?.Name, LevelName = ApLevelName(doc, areaById[id].LevelId), AreaM2 = Math.Round(ApM2(areaById[id].Area), 4) }).ToList();
            string backupProblem = deleteAreaIds.Count > 0 ? (string.IsNullOrWhiteSpace(backupPath) ? "實際刪除 Area 前必須提供 backupPath（新的 .xlsx）。" : ApCheckNewXlsx(backupPath)) : null;

            var preview = new
            {
                Mode = mode,
                DistinctAreasToDelete = deleteAreaIds.Count,
                AreasWithNumberOrName = withData,
                DistinctBoundaryLinesToDelete = deleteLineIds.Count,
                Areas = areaDetails,
                Groups = mode == "duplicates" ? groupsOut : null,
                PerView = mode == "all" ? perView : null,
                BackupPath = backupPath,
                BackupProblem = backupProblem
            };

            if (dryRun)
                return new { DryRun = true, Preview = preview, Message = $"預覽：將刪除 {deleteAreaIds.Count} 個 Area（相異 ElementId；其中 {withData} 個帶編號或名稱）與 {deleteLineIds.Count} 條邊界線。" + (backupProblem != null ? $" 注意：{backupProblem}" : "") + " 尚未刪除。" };
            if (deleteAreaIds.Count == 0 && deleteLineIds.Count == 0)
                return new { DryRun = false, Written = false, Preview = preview, Message = "沒有要刪除的元素，模型未變更。" };
            if (backupProblem != null) throw new Exception($"未刪除任何元素：{backupProblem}");

            // 先寫備份；備份失敗則什麼都不刪
            if (deleteAreaIds.Count > 0)
            {
                try { ApWriteWorkbook(backupPath, new List<ApSheet> { ApBackupSheet(doc, deleteAreaIds.Select(id => areaById[id]).ToList()) }); }
                catch (Exception ex) { throw new Exception($"備份寫入失敗，未刪除任何元素：{ex.Message}", ex); }
            }

            int deletedAreas = 0, deletedLines = 0, alreadyGone = 0;
            var recorder = new ApFailureRecorder();
            using (Transaction t = ApTransaction(doc, "刪除面積", recorder))
            {
                t.Start();
                try
                {
                    // 順序固定：先面積後線；已不存在的 id 視為完成（刪 Area 可能連帶刪掉其他元素）
                    foreach (long id in deleteAreaIds)
                    {
                        ElementId eid = ApEid(id);
                        if (doc.GetElement(eid) == null) { alreadyGone++; continue; }
                        doc.Delete(eid);
                        deletedAreas++;
                    }
                    foreach (long id in deleteLineIds)
                    {
                        ElementId eid = ApEid(id);
                        if (doc.GetElement(eid) == null) { alreadyGone++; continue; }
                        doc.Delete(eid);
                        deletedLines++;
                    }
                    TransactionStatus st = t.Commit();
                    if (st != TransactionStatus.Committed)
                        throw new Exception($"交易未提交（狀態 {st}）：{string.Join("；", recorder.Errors)}");
                }
                catch (Exception ex)
                {
                    if (t.GetStatus() == TransactionStatus.Started) t.RollBack();
                    throw new Exception($"刪除失敗，已整批回滾（備份檔已寫出：{backupPath}）：{ex.Message}", ex);
                }
            }

            return new
            {
                DryRun = false,
                Written = true,
                DeletedAreas = deletedAreas,
                DeletedBoundaryLines = deletedLines,
                AlreadyGone = alreadyGone,
                BackupPath = deleteAreaIds.Count > 0 ? backupPath : null,
                Preview = preview,
                Message = $"已刪除 {deletedAreas} 個 Area、{deletedLines} 條邊界線（單一交易已提交）；{alreadyGone} 個在刪除時已不存在。" + (deleteAreaIds.Count > 0 ? $" 備份：{backupPath}" : "")
            };
        }

        /// <summary>刪除前備份：每個 Area 一列，固定欄位＋該 Area 所有有值參數的顯示文字。</summary>
        private static ApSheet ApBackupSheet(Document doc, List<Area> areas)
        {
            var sheet = new ApSheet { Name = "刪除前備份" };
            sheet.Headers.AddRange(new[] { "ElementId", "面積方案", "樓層", "編號", "名稱", "面積(m²)", "周長(m)", "面積類型", "已放置" });
            var paramNames = new SortedSet<string>(StringComparer.Ordinal);
            var values = new List<Dictionary<string, string>>();
            foreach (Area a in areas)
            {
                var dict = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (Parameter p in a.Parameters)
                {
                    if (p?.Definition == null || !p.HasValue) continue;
                    string v = p.StorageType == StorageType.String ? p.AsString() : p.AsValueString();
                    if (v == null) continue;
                    string n = p.Definition.Name;
                    if (!dict.ContainsKey(n)) { dict[n] = v; paramNames.Add(n); }
                }
                values.Add(dict);
            }
            sheet.Headers.AddRange(paramNames.Select(n => "參數:" + n));
            for (int i = 0; i < areas.Count; i++)
            {
                Area a = areas[i];
                var row = new List<object>
                {
                    ApId(a.Id), a.AreaScheme?.Name ?? "", ApLevelName(doc, a.LevelId), ApNumber(a), ApName(a),
                    Math.Round(ApM2(a.Area), 4), Math.Round(ApM(a.Perimeter), 4),
                    a.get_Parameter(BuiltInParameter.AREA_TYPE)?.AsValueString() ?? "", ApIsPlaced(a)
                };
                foreach (string n in paramNames) { string v; row.Add(values[i].TryGetValue(n, out v) ? v : null); }
                sheet.Rows.Add(row.ToArray());
            }
            return sheet;
        }

        #endregion

        #region export_area_list（唯讀；只寫新的 .xlsx）

        private static readonly string[] ApAllColumns = { "Level", "Number", "Name", "AreaM2", "PerimeterM", "AreaType", "Status", "Warnings", "ElementId", "Building", "Unit", "Category" };

        private sealed class ApRecord
        {
            public long Id;
            public string Scheme;
            public string Level;
            public double LevelElevation;
            public string Number;
            public string Name;
            public double AreaM2;
            public double PerimeterM;
            public string AreaType;
            public string Status;
            public string Warnings;
            public string Building;
            public string Unit;
            public string Category;
            public Area Element;
        }

        private object ExportAreaList(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            List<string> schemeNames = ApReadStringArray(parameters, "areaSchemeNames");
            string outputPath = parameters["outputPath"]?.Value<string>();
            List<string> columns = ApReadStringArray(parameters, "columns");
            bool includeRecords = parameters["includeRecords"]?.Value<bool?>() ?? true;
            bool includeFormulas = parameters["includeFormulas"]?.Value<bool?>() ?? false;
            string buildingParam = parameters["buildingParameterName"]?.Value<string>();
            string unitParam = parameters["unitParameterName"]?.Value<string>();
            string categoryParam = parameters["categoryParameterName"]?.Value<string>();
            int decimals = parameters["decimals"]?.Value<int?>() ?? 2;
            double angleTol = parameters["angleToleranceDeg"]?.Value<double?>() ?? 1.0;
            double areaTol = parameters["areaToleranceM2"]?.Value<double?>() ?? 0.05;
            if (decimals < 0 || decimals > 6) throw new Exception("decimals 必須介於 0 到 6。");
            if (areaTol <= 0) throw new Exception("areaToleranceM2 必須大於 0（permit-floor-area-formula.md：不接受 0）。");

            var letterOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
            if (parameters["categoryLetters"] is JObject cl)
                foreach (var kv in cl) letterOverrides[kv.Key] = kv.Value?.Value<string>();

            if (columns == null || columns.Count == 0)
            {
                columns = ApAllColumns.Where(c =>
                    (c != "Building" || !string.IsNullOrWhiteSpace(buildingParam)) &&
                    (c != "Unit" || !string.IsNullOrWhiteSpace(unitParam)) &&
                    (c != "Category" || !string.IsNullOrWhiteSpace(categoryParam))).ToList();
            }
            else
            {
                var unknown = columns.Where(c => !ApAllColumns.Contains(c)).ToList();
                if (unknown.Count > 0) throw new Exception($"未知欄位：{string.Join(", ", unknown)}。可用：{string.Join(", ", ApAllColumns)}");
            }

            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                string err = ApCheckNewXlsx(outputPath);
                if (err != null) throw new Exception(err);
            }

            var schemes = ApSchemes(doc);
            if (schemeNames != null)
            {
                var missing = schemeNames.Where(n => !schemes.Any(s => s.Name == n)).ToList();
                if (missing.Count > 0) throw new Exception($"找不到面積方案：{string.Join(", ", missing)}。可用：{string.Join(", ", schemes.Select(s => s.Name))}");
                schemes = schemes.Where(s => schemeNames.Contains(s.Name)).ToList();
            }

            HashSet<long> rIds; Dictionary<long, List<ApWarn>> wById; List<List<long>> groups;
            ApIndexWarnings(ApReadDocWarnings(doc), out rIds, out wById, out groups);
            var allAreas = ApAllAreas(doc);

            // 單一批紀錄：各方案分頁與彙總都由它計算
            var records = new List<ApRecord>();
            foreach (AreaScheme s in schemes)
            {
                foreach (Area a in allAreas.Where(x => ApSchemeIdOf(x) == s.Id).GroupBy(x => ApId(x.Id)).Select(g => g.First()))
                {
                    List<ApWarn> ws;
                    wById.TryGetValue(ApId(a.Id), out ws);
                    records.Add(new ApRecord
                    {
                        Id = ApId(a.Id),
                        Scheme = s.Name,
                        Level = ApLevelName(doc, a.LevelId),
                        LevelElevation = ApLevelElevation(doc, a.LevelId),
                        Number = ApNumber(a),
                        Name = ApName(a),
                        AreaM2 = Math.Round(ApM2(a.Area), decimals),
                        PerimeterM = Math.Round(ApM(a.Perimeter), decimals),
                        AreaType = a.get_Parameter(BuiltInParameter.AREA_TYPE)?.AsValueString() ?? "",
                        Status = ApStatus(a, rIds, wById),
                        Warnings = ws == null ? "" : string.Join(" | ", ws.Select(w => w.Text).Distinct()),
                        Building = ApParamText(a, buildingParam),
                        Unit = ApParamText(a, unitParam),
                        Category = ApParamText(a, categoryParam),
                        Element = a
                    });
                }
            }
            var cmp = Comparer<string>.Create(AreaPlanLogic.NaturalCompare);
            records = records.OrderBy(r => r.Scheme, StringComparer.Ordinal).ThenBy(r => r.LevelElevation).ThenBy(r => r.Number, cmp).ThenBy(r => r.Id).ToList();

            var summary = records.GroupBy(r => new { r.Scheme, r.Level, r.LevelElevation })
                .OrderBy(g => g.Key.Scheme, StringComparer.Ordinal).ThenBy(g => g.Key.LevelElevation)
                .Select(g => new
                {
                    SchemeName = g.Key.Scheme,
                    LevelName = g.Key.Level,
                    DistinctAreas = g.Count(),
                    PlacedAreas = g.Count(r => r.Status != "Unplaced"),
                    TotalAreaM2 = Math.Round(g.Sum(r => r.AreaM2), decimals)
                }).ToList();

            // 列式：沿用 create_floor_area_formula 的同一套規則（TryGetOuterLoopPoints／SimplifyPolygon／ClassifyPolygon／BuildFormulaTerm）
            List<object> formulaRows = null;
            ApSheet formulaSheet = null;
            if (includeFormulas)
            {
                var boundaryOptions = new SpatialElementBoundaryOptions
                {
                    SpatialElementBoundaryLocation = ParseBoundaryLocation(parameters["boundaryLocation"]?.Value<string>() ?? "center")
                };
                formulaRows = new List<object>();
                formulaSheet = new ApSheet { Name = "列式" };
                formulaSheet.Headers.AddRange(new[] { "面積方案", "樓層", "棟別", "戶別", "分類", "代號", "ElementId", "編號", "名稱", "形狀", "算式", "算式面積(m²)", "幾何面積(m²)", "差(m²)", "容差內", "Revit 面積(m²)", "無法列式原因" });
                foreach (var schemeGroup in records.Where(r => r.Status != "Unplaced" && r.Element.Area > 0).GroupBy(r => r.Scheme))
                {
                    var list = schemeGroup.ToList();
                    var letters = AreaPlanLogic.AssignCategoryLetters(list.Select(r => r.Category ?? ""), letterOverrides);
                    var codes = AreaPlanLogic.AssignFormulaCodes(list.Select(r => new AreaPlanLogic.FormulaGroupItem
                    { Id = r.Id.ToString(CultureInfo.InvariantCulture), Unit = r.Unit ?? "", Category = r.Category ?? "" }).ToList(), letters);
                    var byId = list.ToDictionary(r => r.Id.ToString(CultureInfo.InvariantCulture));
                    foreach (var kv in codes)
                    {
                        ApRecord r = byId[kv.Key];
                        List<double[]> raw; int inner; string reason;
                        string shape = "undecomposed", expression = null;
                        double? formulaArea = null, geomArea = null, delta = null;
                        bool? within = null;
                        if (!TryGetOuterLoopPoints(r.Element, boundaryOptions, out raw, out inner, out reason)) { }
                        else if (inner > 0) reason = $"邊界含 {inner} 個內環，不產生算式（同 create_floor_area_formula）。";
                        else
                        {
                            List<double[]> simplified = SimplifyPolygon(raw, 1.0, 1.0);
                            AreaFormulaShape fs = ClassifyPolygon(simplified, angleTol);
                            if (fs.Shape == "undecomposed") reason = fs.Reason;
                            else
                            {
                                double fa;
                                BuildFormulaTerm(fs.Shape, fs.DimensionsM, decimals, out expression, out fa);
                                double ga = PolygonAreaM2(simplified);
                                shape = fs.Shape;
                                formulaArea = fa;
                                geomArea = Math.Round(ga, 4);
                                delta = Math.Round(Math.Abs(fa - ga), 4);
                                within = Math.Abs(fa - ga) <= areaTol;
                                reason = null;
                            }
                        }
                        formulaRows.Add(new { SchemeName = r.Scheme, LevelName = r.Level, r.Building, r.Unit, r.Category, Code = kv.Value, ElementId = r.Id, r.Number, r.Name, Shape = shape, Expression = expression, FormulaAreaM2 = formulaArea, GeometricAreaM2 = geomArea, DeltaM2 = delta, WithinTolerance = within, RevitAreaM2 = r.AreaM2, UndecomposedReason = reason });
                        formulaSheet.Rows.Add(new object[] { r.Scheme, r.Level, r.Building, r.Unit, r.Category, kv.Value, r.Id, r.Number, r.Name, shape, expression, formulaArea, geomArea, delta, within, r.AreaM2, reason });
                    }
                }
            }

            string written = null;
            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                var sheets = new List<ApSheet>();
                var sumSheet = new ApSheet { Name = "彙總" };
                sumSheet.Headers.AddRange(new[] { "面積方案", "樓層", "Area 數（相異 ElementId）", "已放置數", "面積合計(m²)" });
                foreach (var s in summary) sumSheet.Rows.Add(new object[] { s.SchemeName, s.LevelName, s.DistinctAreas, s.PlacedAreas, s.TotalAreaM2 });
                sheets.Add(sumSheet);
                foreach (var g in records.GroupBy(r => r.Scheme))
                {
                    var sh = new ApSheet { Name = g.Key };
                    sh.Headers.AddRange(columns.Select(ApColumnHeader));
                    foreach (var r in g) sh.Rows.Add(columns.Select(c => ApColumnValue(r, c)).ToArray());
                    sheets.Add(sh);
                }
                if (formulaSheet != null) sheets.Add(formulaSheet);
                ApWriteWorkbook(outputPath, sheets);
                written = outputPath;
            }

            return new
            {
                Summary = summary,
                Totals = summary.GroupBy(s => s.SchemeName).Select(g => new { SchemeName = g.Key, DistinctAreas = g.Sum(x => x.DistinctAreas), TotalAreaM2 = Math.Round(g.Sum(x => x.TotalAreaM2), decimals) }).ToList(),
                Columns = columns,
                Records = includeRecords ? records.Select(r => ApRecordJson(r, columns)).ToList() : null,
                FormulaRows = formulaRows,
                OutputPath = written,
                Note = "面積 m²、周長 m 由 Revit 內部單位以 UnitUtils 換算。彙總與各方案分頁出自同一批紀錄，計數為相異 ElementId。唯讀：不開交易，只寫新的 .xlsx。"
            };
        }

        private static Dictionary<string, object> ApRecordJson(ApRecord r, List<string> columns)
        {
            var d = new Dictionary<string, object> { ["SchemeName"] = r.Scheme };
            foreach (string c in columns) d[c] = ApColumnValue(r, c);
            return d;
        }

        private static string ApColumnHeader(string c)
        {
            switch (c)
            {
                case "Level": return "樓層";
                case "Number": return "編號";
                case "Name": return "名稱";
                case "AreaM2": return "面積(m²)";
                case "PerimeterM": return "周長(m)";
                case "AreaType": return "面積類型";
                case "Status": return "狀態";
                case "Warnings": return "Revit 警告";
                case "ElementId": return "ElementId";
                case "Building": return "棟別";
                case "Unit": return "戶別";
                case "Category": return "分類";
                default: return c;
            }
        }

        private static object ApColumnValue(ApRecord r, string c)
        {
            switch (c)
            {
                case "Level": return r.Level;
                case "Number": return r.Number;
                case "Name": return r.Name;
                case "AreaM2": return r.AreaM2;
                case "PerimeterM": return r.PerimeterM;
                case "AreaType": return r.AreaType;
                case "Status": return r.Status;
                case "Warnings": return r.Warnings;
                case "ElementId": return r.Id;
                case "Building": return r.Building;
                case "Unit": return r.Unit;
                case "Category": return r.Category;
                default: return null;
            }
        }

        #endregion
    }
}
