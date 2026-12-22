using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Newtonsoft.Json.Linq;

#nullable disable

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// 室裝審查 A2 裝修後平面圖：
    /// create_partition_wall_review（隔間牆尺寸標記、數量計算）、
    /// tag_doors_windows_in_view（門窗標籤）、
    /// create_door_window_brief_schedules（D/W/DW 簡表）、
    /// create_scope_wall_legend（裝修範圍、隔間牆圖例表格）。
    /// </summary>
    public partial class CommandExecutor
    {
        #region 共用

        private const string A2_DEFAULT_STRIP = @"__Wall(Cut|Custom|Gray).*$";

        private static List<string> A2StrList(JToken t, params string[] defaults)
            => (t as JArray)?.Select(x => x.Value<string>()).Where(s => !string.IsNullOrEmpty(s)).ToList() ?? defaults.ToList();

        private static string A2NormalizeTypeName(string name, string stripRegex)
        {
            if (string.IsNullOrEmpty(name)) return name;
            if (string.IsNullOrEmpty(stripRegex)) return name;
            try { return Regex.Replace(name, stripRegex, "").Trim(); } catch { return name; }
        }

        private static bool A2KeywordMatch(string s, List<string> include, List<string> exclude)
        {
            s = s ?? "";
            if (exclude != null && exclude.Any(k => s.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0)) return false;
            if (include == null || include.Count == 0) return true;
            return include.Any(k => s.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static Phase A2ViewPhase(Document doc, View view)
            => doc.GetElement(view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId() ?? ElementId.InvalidElementId) as Phase;

        /// <summary>視圖階段、視圖樓層中 `室裝申請範圍`=Yes 的房間多邊形（Finish 邊界）。</summary>
        private static List<IrRoomPoly> A2ApplicationRoomPolys(Document doc, ViewPlan vp, string roomParam, out List<Room> rooms)
        {
            Phase ph = A2ViewPhase(doc, vp);
            rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                .Cast<Room>().Where(r => r.Area > 0 && r.LevelId == vp.GenLevel.Id && (ph == null || IrRoomPhaseId(r) == ph.Id) && IrYesNo(r, roomParam)).ToList();
            return rooms.Select(IrRoomPolygon).Where(p => p != null).ToList();
        }

        private static bool A2InAnyPoly(double xm, double ym, List<IrRoomPoly> polys)
            => polys.Any(p => xm >= p.MinX && xm <= p.MaxX && ym >= p.MinY && ym <= p.MaxY && InteriorAreaDecomposer.PointInPolygons(xm, ym, p.P));

        /// <summary>取得或建立 Lines 子類別線型（只在缺少時建立，不修改既有線型）。</summary>
        internal static GraphicsStyle IrEnsureLineStyle(Document doc, string name, Color color, int weight, List<string> warnings)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            Category lines = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
            foreach (Category sub in lines.SubCategories)
                if (sub.Name == name) return sub.GetGraphicsStyle(GraphicsStyleType.Projection);
            try
            {
                Category created = doc.Settings.Categories.NewSubcategory(lines, name);
                created.LineColor = color;
                created.SetLineWeight(weight, GraphicsStyleType.Projection);
                warnings?.Add($"已建立線型「{name}」（RGB {color.Red},{color.Green},{color.Blue}，線寬 {weight}）");
                return created.GetGraphicsStyle(GraphicsStyleType.Projection);
            }
            catch (Exception ex)
            {
                warnings?.Add($"無法建立線型「{name}」：{ex.Message}");
                return null;
            }
        }

        private static string A2WallTypeDescription(WallType wt, string normalizedName)
        {
            string d = wt?.get_Parameter(BuiltInParameter.ALL_MODEL_DESCRIPTION)?.AsString();
            return string.IsNullOrWhiteSpace(d) ? normalizedName : d.Trim();
        }

        #endregion

        #region create_partition_wall_review

        private object CreatePartitionWallReview(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            View view = ResolveViewOrActive(doc, parameters);
            if (!(view is ViewPlan vp) || vp.GenLevel == null) throw new Exception("請指定裝修後樓層平面視圖（ViewPlan）");
            Level level = vp.GenLevel;
            Phase phase = A2ViewPhase(doc, view);

            var include = A2StrList(parameters["includeTypeKeywords"]); // 預設：規劃（視圖）階段建立的所有 Type
            var exclude = A2StrList(parameters["excludeTypeKeywords"]);
            var excludeNames = new HashSet<string>(A2StrList(parameters["excludeTypeNames"]), StringComparer.Ordinal);
            var singleKw = A2StrList(parameters["singleSidedKeywords"], "單面", "面層", "吸音");
            string strip = parameters["typeNameStripRegex"]?.Value<string>() ?? A2_DEFAULT_STRIP;
            bool newOnly = parameters["newOnly"]?.Value<bool>() ?? true;
            bool restrict = parameters["restrictToApplicationRooms"]?.Value<bool>() ?? true;
            string roomParam = parameters["roomParameterName"]?.Value<string>() ?? "室裝申請範圍";
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            bool drawDims = parameters["drawDimensions"]?.Value<bool>() ?? true;
            bool place = parameters["placeTextNote"]?.Value<bool>() ?? true;
            bool clearExisting = parameters["clearExisting"]?.Value<bool>() ?? true;
            double offPaperMm = parameters["dimensionOffsetMm"]?.Value<double>() ?? 4;
            string dimTypeName = parameters["dimensionTypeName"]?.Value<string>();
            string marker = parameters["marker"]?.Value<string>() ?? "室裝_隔間牆尺寸";
            // 淨長模式（預設）：每道牆直接標自身兩端端面，計算式用淨長，不建任何參照線。
            // 參照線只要被隱藏（HideElements 或 V/G 關閉類別），參照它的尺寸就一併消失（實測），故不再建線。
            string lengthMode = (parameters["lengthMode"]?.Value<string>() ?? "net").Trim().ToLowerInvariant();
            bool netMode = lengthMode != "center";
            string refStyleName = parameters["referenceLineStyleName"]?.Value<string>();
            bool hideRefStyle = parameters["hideReferenceLineStyle"]?.Value<bool>() ?? false;
            var noNetEndWalls = new List<IdType>();
            bool useWallFaces = parameters["useWallEndFaces"]?.Value<bool>() ?? true;
            int faceDimCount = 0, lineDimCount = 0;
            var lineDimWalls = new List<IdType>();
            string refHiddenIn = null;
            string groupName = parameters["groupName"]?.Value<string>() ?? $"{level.Name}_隔間牆數量計算";
            string titlePrefix = parameters["titlePrefix"]?.Value<string>() ?? level.Name;

            List<IrRoomPoly> appPolys = restrict ? A2ApplicationRoomPolys(doc, vp, roomParam, out _) : null;
            if (restrict && appPolys.Count == 0) warnings.Add($"視圖階段中沒有 `{roomParam}`=Yes 的房間，未套用申請範圍篩選");

            var walls = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Wall)).Cast<Wall>()
                .Where(w => w.LevelId == level.Id && w.WallType.Kind != WallKind.Curtain).ToList();

            var picked = new List<(Wall W, string TypeKey, WallType WT, Curve C, double LenM, double HM, bool Single, bool Infill)>();
            var zeroSolidWalls = new List<IdType>();
            var infillWalls = new List<object>();
            var skippedTypes = new Dictionary<string, int>();
            // 只計 Wall Type 功能在此清單者（預設 Interior；空陣列＝不篩選），與圖例一致
            var pwFuncList = parameters["wallFunctions"] == null ? new List<string> { "Interior" } : A2StrList(parameters["wallFunctions"]);
            var pwFuncSet = new HashSet<string>(pwFuncList, StringComparer.OrdinalIgnoreCase);
            var functionExcluded = new Dictionary<string, int>();
            foreach (var w in walls)
            {
                string norm = A2NormalizeTypeName(w.WallType.Name, strip);
                if (!A2KeywordMatch(norm, include, exclude) || excludeNames.Contains(norm)) { skippedTypes[norm] = (skippedTypes.TryGetValue(norm, out var c0) ? c0 : 0) + 1; continue; }
                if (newOnly && phase != null && w.CreatedPhaseId != phase.Id) continue;
                if (pwFuncSet.Count > 0) { bool fok; try { fok = pwFuncSet.Contains(w.WallType.Function.ToString()); } catch { fok = false; } if (!fok) { functionExcluded[norm] = (functionExcluded.TryGetValue(norm, out var fc) ? fc : 0) + 1; continue; } }
                if (!(w.Location is LocationCurve lc)) continue;
                Curve c = lc.Curve;
                // 實體：體積 0 的牆（被其他元素完全切除）不列入；門窗封閉牆（Revit 自動 infill，無底部約束參數，
                // 定位線沿用原牆整段）改以實體範圍取長度、高度
                var si = A2WallSolidInfo(w, c as Line);
                if (si.VolumeFt3 < 1e-6) { zeroSolidWalls.Add(w.Id.GetIdValue()); continue; }
                // get_Parameter 對 infill 仍回傳物件，需以 Parameters 集合判斷（infill 無底部約束、長度、階段參數）
                bool infill = !w.Parameters.Cast<Parameter>().Any(pp => pp.Definition is InternalDefinition idf && idf.BuiltInParameter == BuiltInParameter.WALL_BASE_CONSTRAINT);
                if (restrict && appPolys.Count > 0)
                {
                    XYZ mid = infill && si.Mid != null ? si.Mid : c.Evaluate(0.5, true);
                    XYZ d = c.ComputeDerivatives(0.5, true).BasisX.Normalize();
                    XYZ n = new XYZ(-d.Y, d.X, 0);
                    double off = w.Width / 2 + 0.15 * IR_M_TO_FT;
                    XYZ a = mid + n * off, b = mid - n * off;
                    if (!A2InAnyPoly(a.X * 0.3048, a.Y * 0.3048, appPolys) && !A2InAnyPoly(b.X * 0.3048, b.Y * 0.3048, appPolys)) continue;
                }
                double lenM = InteriorAreaDecomposer.R2(c.Length * 0.3048);
                if (netMode)
                {
                    if (c is Line cl && A2TryWallNetEnds(w, cl, infill, out _, out _, out double netFt, out _))
                        lenM = InteriorAreaDecomposer.R2(netFt * 0.3048);
                    else noNetEndWalls.Add(w.Id.GetIdValue());
                }
                else if (infill && si.LenFt > 0) lenM = InteriorAreaDecomposer.R2(si.LenFt * 0.3048);
                double hFt = infill ? si.MaxZ - si.MinZ : (w.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)?.AsDouble() ?? 0);
                double hM = InteriorAreaDecomposer.R2(hFt * 0.3048);
                bool single = singleKw.Any(k => norm.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0);
                if (infill) infillWalls.Add(new { WallId = w.Id.GetIdValue(), LengthM = lenM, HeightM = hM });
                picked.Add((w, norm, w.WallType, c, lenM, hM, single, infill));
            }

            // 門窗開口：牆上（Host=該牆）且在視圖階段存在（新建/既有）的門窗，以寬*高扣除（雙面牆扣 *2）
            bool deductOpenings = parameters["deductOpenings"]?.Value<bool>() ?? true;
            string openingSize = parameters["openingSize"]?.ToString() ?? "nominal";
            var openingsByWall = new Dictionary<IdType, List<(IdType Id, string Mark, double WM, double HM)>>();
            if (deductOpenings && picked.Count > 0)
            {
                var pickedIds = new HashSet<IdType>(picked.Select(p => p.W.Id.GetIdValue()));
                var hmByWall = picked.ToDictionary(p => p.W.Id.GetIdValue(), p => (p.LenM, p.HM));
                var fis = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
                    .Where(fi => fi.Category != null && (fi.Category.Id.GetIdValue() == (IdType)(int)BuiltInCategory.OST_Doors || fi.Category.Id.GetIdValue() == (IdType)(int)BuiltInCategory.OST_Windows));
                foreach (var fi in fis)
                {
                    if (!(fi.Host is Wall hw)) continue;
                    IdType hid = hw.Id.GetIdValue();
                    if (!pickedIds.Contains(hid)) continue;
                    if (phase != null)
                    {
                        var st = fi.GetPhaseStatus(phase.Id);
                        if (st != ElementOnPhaseStatus.New && st != ElementOnPhaseStatus.Existing && st != ElementOnPhaseStatus.Temporary) continue;
                    }
                    var (wFt, hFt2) = A2OpeningSize(fi, openingSize == "rough");
                    if (wFt <= 0 || hFt2 <= 0) { warnings.Add($"門窗 {fi.Id.GetIdValue()} 讀不到寬高，未扣除"); continue; }
                    var wh = hmByWall[hid];
                    double wm = Math.Min(InteriorAreaDecomposer.R2(wFt * 0.3048), wh.LenM);
                    double hm = Math.Min(InteriorAreaDecomposer.R2(hFt2 * 0.3048), wh.HM);
                    string mark = fi.Symbol?.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK)?.AsString() ?? "";
                    if (!openingsByWall.TryGetValue(hid, out var lst)) openingsByWall[hid] = lst = new List<(IdType, string, double, double)>();
                    lst.Add((fi.Id.GetIdValue(), mark, wm, hm));
                }
            }

            // 計算式：同 Type 依高度分列
            var lines = new List<string> { $"{titlePrefix} 隔間牆數量計算：".Trim() };
            var typeResults = new List<object>();
            double grand = 0;
            foreach (var tg in picked.GroupBy(p => p.TypeKey).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                string desc = A2WallTypeDescription(tg.First().WT, tg.Key);
                lines.Add($"{desc}：");
                double typeTotal = 0, typeDeduct = 0;
                foreach (var hg in tg.GroupBy(p => p.HM).OrderBy(g => g.Key))
                {
                    var terms = hg.Select(p => p.LenM).ToList();
                    double sumLen = InteriorAreaDecomposer.R2(terms.Sum());
                    // 同列牆上的門窗直接寫進算式：牆長*高-(門寬*門高*樘數+…)
                    var ops = hg.SelectMany(p => openingsByWall.TryGetValue(p.W.Id.GetIdValue(), out var l) ? l : new List<(IdType Id, string Mark, double WM, double HM)>()).ToList();
                    string oexpr = "";
                    double oarea = 0;
                    if (ops.Count > 0)
                    {
                        var og = ops.GroupBy(o => (o.WM, o.HM)).OrderByDescending(g => g.Key.WM).ThenByDescending(g => g.Key.HM).ToList();
                        var oterms = og.Select(g => $"{InteriorAreaDecomposer.Fmt(g.Key.WM)}*{InteriorAreaDecomposer.Fmt(g.Key.HM)}" + (g.Count() > 1 ? $"*{g.Count()}" : "")).ToList();
                        oarea = og.Sum(g => g.Key.WM * g.Key.HM * g.Count());
                        oexpr = "-" + (oterms.Count == 1 ? oterms[0] : "(" + string.Join("+", oterms) + ")");
                        typeDeduct += oarea;
                    }
                    double area = InteriorAreaDecomposer.R2(sumLen * hg.Key - oarea);
                    bool single = hg.First().Single;
                    double result = single ? area : InteriorAreaDecomposer.R2(area * 2);
                    string lenExpr = terms.Count == 1 ? InteriorAreaDecomposer.Fmt(terms[0]) : "(" + string.Join("+", terms.Select(InteriorAreaDecomposer.Fmt)) + ")";
                    lines.Add(single
                        ? $"{lenExpr}*{InteriorAreaDecomposer.Fmt(hg.Key)}{oexpr}={InteriorAreaDecomposer.Fmt(area)}㎡"
                        : $"{lenExpr}*{InteriorAreaDecomposer.Fmt(hg.Key)}{oexpr}={InteriorAreaDecomposer.Fmt(area)}㎡*2={InteriorAreaDecomposer.Fmt(result)}㎡");
                    typeTotal += result;
                }
                typeTotal = InteriorAreaDecomposer.R2(typeTotal);
                lines.Add($"合計：{InteriorAreaDecomposer.Fmt(typeTotal)}㎡");
                grand += typeTotal;
                typeResults.Add(new
                {
                    Type = tg.Key,
                    Description = desc,
                    WallCount = tg.Count(),
                    SingleSided = tg.First().Single,
                    TotalM2 = typeTotal,
                    OpeningDeductM2 = InteriorAreaDecomposer.R2(tg.First().Single ? typeDeduct : typeDeduct * 2),
                    Walls = tg.Select(p => new { WallId = p.W.Id.GetIdValue(), LengthM = p.LenM, HeightM = p.HM,
                        Openings = openingsByWall.TryGetValue(p.W.Id.GetIdValue(), out var l2) ? l2.Select(o => new { o.Id, o.Mark, WidthM = o.WM, HeightM = o.HM }).ToList<object>() : new List<object>() }).ToList()
                });
            }
            if (picked.Count == 0) warnings.Add("找不到符合條件的隔間牆（檢查 includeTypeKeywords／newOnly／申請範圍）");
            if (zeroSolidWalls.Count > 0) warnings.Add($"{zeroSolidWalls.Count} 道牆沒有實體（體積 0），未列入計算，請在 Revit 檢查：{string.Join(",", zeroSolidWalls)}");
            if (noNetEndWalls.Count > 0) warnings.Add($"{noNetEndWalls.Count} 道牆找不到兩端端面（弧牆或斜接），未標尺寸，計算式用牆心長度：{string.Join(",", noNetEndWalls)}");

            int dimCount = 0; IdType? groupId = null; int deleted = 0; int flipped = 0; IdType? alignedTo = null;
            bool relocateWalk = parameters["relocateWalkingText"]?.Value<bool>() ?? true;
            bool deleteDupWalk = parameters["deleteDuplicateWalkingText"]?.Value<bool>() ?? false;
            bool walkMoved = false, walkDupsDeleted = false;
            var walkNotesAll = A2FindReviewNotes(doc, view, "步行距離檢討：");
            var walkNoteIds = walkNotesAll.Select(t => t.Id.GetIdValue()).ToList();  // 先取 ID：重複文字刪除後不可再讀元素
            var walkDups = walkNoteIds.Skip(1).ToList();
            if (!dryRun && picked.Count > 0)
            {
                using (var trans = TransactionHelper.Begin(doc, "隔間牆尺寸標記、數量計算"))
                {
                    trans.Start();
                    if (clearExisting)
                    {
                        // 詳圖線沒有 Comments 參數（標記寫不進去），且 <Invisible lines> 不被視圖篩選收到：
                        // 以「本視圖擁有、不可見線型、兩端點與本層任一道牆定位線端點重合（1mm）」辨識本工具畫的參照線
                        var old = A2FindWallReferenceLines(doc, view, level, marker, refStyleName ?? A2_REF_LINE_STYLE);
                        old.AddRange(A2FindWallFaceDimensions(doc, view, level));
                        var oldGt = new FilteredElementCollector(doc).OfClass(typeof(GroupType)).Where(g => g.Name == groupName).Select(g => g.Id).ToList();
                        if (old.Count + oldGt.Count > 0) { doc.Delete(old.Concat(oldGt).ToList()); deleted = old.Count; }
                    }
                    DimensionType dimType = null;
                    if (!string.IsNullOrWhiteSpace(dimTypeName))
                    {
                        dimType = new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>()
                            .Where(t => t.StyleType == DimensionStyleType.Linear)
                            .FirstOrDefault(t => t.Name == dimTypeName) ?? new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>()
                            .FirstOrDefault(t => t.Name.IndexOf(dimTypeName, StringComparison.OrdinalIgnoreCase) >= 0);
                        if (dimType == null) warnings.Add($"找不到標註類型「{dimTypeName}」，使用預設");
                    }
                    GraphicsStyle invisible = TryFindExistingInvisibleLineStyle(doc);
                    // 參照線須完全看不到：<Invisible lines> 在畫面仍顯示灰色虛線（實測），且該類別不能在 V/G 關閉；
                    // 改用專用線型子類別，在本視圖（或其樣板）V/G 關閉該子類別（不用 HideElements：會連帶隱藏尺寸）
                    GraphicsStyle refStyle = drawDims && !netMode && !string.IsNullOrWhiteSpace(refStyleName) ? IrEnsureLineStyle(doc, refStyleName, new Color(128, 128, 128), 1, warnings) : null;
                    var hideRefIds = new List<ElementId>();
                    double offFt = offPaperMm / 304.8 * view.Scale;
                    bool outward = parameters["dimensionOutward"]?.Value<bool>() ?? true;
                    if (drawDims)
                    {
                        foreach (var p in picked)
                        {
                            if (!(p.C is Line ln)) { warnings.Add($"牆 {p.W.Id.GetIdValue()} 為弧牆，未自動標註"); continue; }
                            try
                            {
                                XYZ a = new XYZ(ln.GetEndPoint(0).X, ln.GetEndPoint(0).Y, 0), b = new XYZ(ln.GetEndPoint(1).X, ln.GetEndPoint(1).Y, 0);
                                if (netMode)
                                {
                                    if (!A2TryWallNetEnds(p.W, ln, p.Infill, out Reference na, out Reference nb, out _, out var ends)) continue; // 已列入 NoNetEndWallIds
                                    XYZ ea = new XYZ(ends.A.X, ends.A.Y, 0), eb = new XYZ(ends.B.X, ends.B.Y, 0);
                                    var nrefs = new ReferenceArray(); nrefs.Append(na); nrefs.Append(nb);
                                    XYZ ndir = (eb - ea).Normalize(); XYZ nn = new XYZ(-ndir.Y, ndir.X, 0);
                                    if (outward && A2DimSideScore(doc, phase, level, appPolys, ea, eb, nn, p.W.Width) > A2DimSideScore(doc, phase, level, appPolys, ea, eb, -nn, p.W.Width)) { nn = -nn; flipped++; }
                                    double no = p.W.Width / 2 + offFt;
                                    Line ndl = Line.CreateBound(ea + nn * no, eb + nn * no);
                                    Dimension ndim = dimType != null ? doc.Create.NewDimension(view, ndl, nrefs, dimType) : doc.Create.NewDimension(view, ndl, nrefs);
                                    if (ndim != null) { dimCount++; faceDimCount++; SetMarker(ndim, $"{marker}; WallId={p.W.Id.GetIdValue()}"); }
                                    continue;
                                }
                                // 牆心模式：兩端端面皆落在定位線端點（1mm）時直接標牆端面，不建參照線
                                if (useWallFaces && A2TryWallEndFaceRefs(p.W, a, b, out Reference ra, out Reference rb))
                                {
                                    var frefs = new ReferenceArray(); frefs.Append(ra); frefs.Append(rb);
                                    XYZ fdir = (b - a).Normalize(); XYZ fn = new XYZ(-fdir.Y, fdir.X, 0);
                                    if (outward && A2DimSideScore(doc, phase, level, appPolys, a, b, fn, p.W.Width) > A2DimSideScore(doc, phase, level, appPolys, a, b, -fn, p.W.Width)) { fn = -fn; flipped++; }
                                    double fo = p.W.Width / 2 + offFt;
                                    Line fdl = Line.CreateBound(a + fn * fo, b + fn * fo);
                                    Dimension fdim = dimType != null ? doc.Create.NewDimension(view, fdl, frefs, dimType) : doc.Create.NewDimension(view, fdl, frefs);
                                    if (fdim != null) { dimCount++; faceDimCount++; SetMarker(fdim, $"{marker}; WallId={p.W.Id.GetIdValue()}"); continue; }
                                }
                                lineDimCount++; lineDimWalls.Add(p.W.Id.GetIdValue());
                                DetailCurve dc = doc.Create.NewDetailCurve(view, Line.CreateBound(a, b));
                                // 參照線須隱藏：優先設為 <Invisible lines>（由此曲線可用線型中找），否則在本視圖隱藏
                                bool styled = false;
                                if (refStyle != null) { try { dc.LineStyle = refStyle; styled = dc.LineStyle?.Id == refStyle.Id; } catch { } }
                                if (!styled && !A2SetInvisibleLineStyle(dc, invisible)) hideRefIds.Add(dc.Id);
                                SetMarker(dc, $"{marker}; WallId={p.W.Id.GetIdValue()}");
                                var refs = new ReferenceArray();
                                refs.Append(dc.GeometryCurve.GetEndPointReference(0));
                                refs.Append(dc.GeometryCurve.GetEndPointReference(1));
                                XYZ dir = (b - a).Normalize(); XYZ n = new XYZ(-dir.Y, dir.X, 0);
                                if (outward && A2DimSideScore(doc, phase, level, appPolys, a, b, n, p.W.Width) > A2DimSideScore(doc, phase, level, appPolys, a, b, -n, p.W.Width)) { n = -n; flipped++; }
                                double o = p.W.Width / 2 + offFt;
                                Line dl = Line.CreateBound(a + n * o, b + n * o);
                                Dimension dim = dimType != null ? doc.Create.NewDimension(view, dl, refs, dimType) : doc.Create.NewDimension(view, dl, refs);
                                if (dim != null) dimCount++;
                            }
                            catch (Exception ex) { warnings.Add($"牆 {p.W.Id.GetIdValue()} 標註失敗：{ex.Message}"); }
                        }
                        if (refStyle != null && hideRefStyle) refHiddenIn = A2HideCategoryInView(doc, view, refStyle.GraphicsStyleCategory, warnings);
                        if (hideRefIds.Count > 0)
                        {
                            // 不可用 HideElements：參照線被隱藏時，參照它的尺寸也一併隱藏（實測）
                            warnings.Add($"找不到不可見線型，{hideRefIds.Count} 條參照線仍可見，請手動改為 <Invisible lines>：{string.Join(",", hideRefIds.Select(i => i.GetIdValue()))}");
                        }
                    }
                    if (place)
                    {
                        var type = ResolveTextNoteType(doc, parameters["textNoteTypeId"]?.Value<IdType>(), parameters["textNoteTypeName"]?.Value<string>(), warnings);
                        double tx, ty;
                        if (parameters["textX"] != null && parameters["textY"] != null)
                        { tx = parameters["textX"].Value<double>() / 1000.0; ty = parameters["textY"].Value<double>() / 1000.0; }
                        else
                        {
                            // 圖的右側：本層所有牆的最右緣 + 紙面 10mm，頂端對齊
                            var ext = A2PlanExtentM(doc, level, view);
                            tx = ext.MaxX + 10 * view.Scale / 1000.0;
                            ty = ext.MaxY;
                            // 與步行距離檢討文字靠左對齊，放在其下方
                            TextNote walk = A2FindReviewNote(doc, view, "步行距離檢討：");
                            if (walk != null)
                            {
                                if (relocateWalk)
                                {
                                    // 既有步行距離文字搬到圖的右側（頂端對齊）
                                    XYZ dst = new XYZ(tx / 0.3048, ty / 0.3048, walk.Coord.Z);
                                    XYZ mv = new XYZ(dst.X - walk.Coord.X, dst.Y - walk.Coord.Y, 0);
                                    if (mv.GetLength() > 1e-6) { ElementTransformUtils.MoveElement(doc, walk.Id, mv); walkMoved = true; }
                                    if (deleteDupWalk && walkDups.Count > 0) { doc.Delete(walkDups.Select(i => new ElementId(i)).ToList()); walkDupsDeleted = true; }
                                    doc.Regenerate();
                                }
                                var bb = walk.get_BoundingBox(view);
                                tx = walk.Coord.X * 0.3048;
                                ty = (bb != null ? bb.Min.Y * 0.3048 : walk.Coord.Y * 0.3048) - 5 * view.Scale / 1000.0;
                                alignedTo = walk.Id.GetIdValue();
                            }
                        }
                        // 長算式依紙面寬度換行，避免超出圖框
                        double wrapMm = parameters["textWrapWidthMm"]?.Value<double>() ?? 100;
                        if (wrapMm > 0)
                        {
                            double hMm = (type.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 2.0 / 304.8) * 304.8;
                            double charMm = IrMeasureCharWidthMm(doc, view, type.Id, hMm);
                            lines = lines.SelectMany(l => IrAreaDetailLayout.WrapFormula(l, wrapMm / charMm)).ToList();
                        }
                        var note = IrCreateText(doc, view, M2Ft(tx, ty), string.Join("\r", lines), type.Id);
                        Autodesk.Revit.DB.Group g = doc.Create.NewGroup(new List<ElementId> { note.Id });
                        try { g.GroupType.Name = groupName; } catch { warnings.Add($"Group 名稱「{groupName}」已存在"); }
                        groupId = g.Id.GetIdValue();
                    }
                    trans.Commit();
                }
            }

            return new
            {
                ViewId = view.Id.GetIdValue(),
                ViewName = view.Name,
                DryRun = dryRun,
                Phase = phase?.Name,
                WallCount = picked.Count,
                GrandTotalM2 = InteriorAreaDecomposer.R2(grand),
                Types = typeResults,
                SkippedTypesByKeyword = skippedTypes.OrderByDescending(k => k.Value).Select(k => $"{k.Key} ×{k.Value}").ToList(),
                ReviewText = string.Join("\n", lines),
                DimensionCount = dimCount,
                WallFaceDimensionCount = dryRun ? (int?)null : faceDimCount,
                ReferenceLineDimensionCount = dryRun ? (int?)null : lineDimCount,
                ReferenceLineWallIds = dryRun ? null : lineDimWalls,
                DeletedOldDetailLines = deleted,
                DimensionsFlippedOutward = dryRun ? (int?)null : flipped,
                OldReferenceLinesToDelete = dryRun && clearExisting ? A2FindWallReferenceLines(doc, view, level, marker, refStyleName ?? A2_REF_LINE_STYLE).Count : (int?)null,
                LengthMode = netMode ? "net" : "center",
                NoNetEndWallIds = noNetEndWalls,
                ZeroSolidWallIds = zeroSolidWalls,
                WallFunctions = pwFuncList,
                FunctionExcludedTypes = functionExcluded.Select(kv => $"{kv.Key} ×{kv.Value}").ToList(),
                InfillWalls = infillWalls,
                ReferenceLineStyle = drawDims && !netMode ? (refStyleName ?? "<Invisible lines>") : null,
                ReferenceLineStyleHiddenIn = refHiddenIn,
                GroupId = groupId,
                TextAlignedToNoteId = alignedTo,
                WalkingNoteIds = walkNoteIds,
                DuplicateWalkingNoteIds = walkDups,
                WalkingTextMoved = walkMoved,
                DuplicateWalkingNotesDeleted = walkDupsDeleted,
                Warnings = warnings
            };
        }

        /// <summary>本層所有牆（含外牆）的平面範圍（m），作為「圖的右側」文字定位基準。</summary>
        internal static (double MaxX, double MaxY) A2PlanExtentM(Document doc, Level level, View view = null)
        {
            double mx = double.MinValue, my = double.MinValue;
            // 視圖有裁切框時以裁切框為「圖」的範圍（裁切框外的附屬建物不算）
            if (view != null && view.CropBoxActive && view.CropBox != null)
            {
                var cb = view.CropBox; var t = cb.Transform;
                foreach (var x in new[] { cb.Min.X, cb.Max.X })
                    foreach (var y in new[] { cb.Min.Y, cb.Max.Y })
                    {
                        XYZ w = t.OfPoint(new XYZ(x, y, 0));
                        mx = Math.Max(mx, w.X); my = Math.Max(my, w.Y);
                    }
                return (mx * 0.3048, my * 0.3048);
            }
            foreach (var w in new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().Where(w => w.LevelId == level.Id))
            {
                var bb = w.get_BoundingBox(null);
                if (bb == null) continue;
                mx = Math.Max(mx, bb.Max.X); my = Math.Max(my, bb.Max.Y);
            }
            return (mx * 0.3048, my * 0.3048);
        }

        /// <summary>本視圖中以「&lt;樓層&gt; &lt;titleSuffix&gt;」開頭的檢討文字（多份取最新）。</summary>
        private static TextNote A2FindReviewNote(Document doc, View view, string titleSuffix)
            => A2FindReviewNotes(doc, view, titleSuffix).FirstOrDefault();

        /// <summary>同上，全部（新到舊）。</summary>
        private static List<TextNote> A2FindReviewNotes(Document doc, View view, string titleSuffix)
        {
            return new FilteredElementCollector(doc, view.Id).OfClass(typeof(TextNote)).Cast<TextNote>()
                .Where(t => { string first = (t.Text ?? "").Split('\r', '\n')[0].Trim(); return first.EndsWith(titleSuffix, StringComparison.Ordinal); })
                .OrderByDescending(t => t.Id.GetIdValue()).ToList();
        }

        /// <summary>把隔間牆數量計算 Group 移到步行距離文字下方、靠左對齊。</summary>
        private static IdType? A2StackPartitionBelow(Document doc, View view, TextNote walk, string groupName)
        {
            var g = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Autodesk.Revit.DB.Group)).Cast<Autodesk.Revit.DB.Group>()
                .FirstOrDefault(x => x.GroupType?.Name == groupName);
            if (g == null || walk == null) return null;
            var note = g.GetMemberIds().Select(doc.GetElement).OfType<TextNote>().FirstOrDefault();
            if (note == null) return null;
            doc.Regenerate();
            var bb = walk.get_BoundingBox(view);
            double gap = 5.0 / 304.8 * view.Scale;
            XYZ target = new XYZ(walk.Coord.X, (bb != null ? bb.Min.Y : walk.Coord.Y) - gap, note.Coord.Z);
            XYZ delta = new XYZ(target.X - note.Coord.X, target.Y - note.Coord.Y, 0);
            if (delta.GetLength() > 1e-6) ElementTransformUtils.MoveElement(doc, g.Id, delta);
            return g.Id.GetIdValue();
        }

        #endregion

        #region tag_doors_windows_in_view

        private object TagDoorsWindowsInView(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            View view = ResolveViewOrActive(doc, parameters);
            if (!(view is ViewPlan vp) || vp.GenLevel == null) throw new Exception("請指定樓層平面視圖（ViewPlan）");
            Phase phase = A2ViewPhase(doc, view);
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            bool skipTagged = parameters["skipTagged"]?.Value<bool>() ?? true;
            bool restrict = parameters["restrictToApplicationRooms"]?.Value<bool>() ?? true;
            string roomParam = parameters["roomParameterName"]?.Value<string>() ?? "室裝申請範圍";
            double offPaperMm = parameters["offsetMm"]?.Value<double>() ?? 5;
            var prefixes = A2StrList(parameters["validPrefixes"], "DW", "D", "W");
            var cats = A2StrList(parameters["categories"], "Doors", "Windows");

            var targets = new List<(BuiltInCategory Cat, BuiltInCategory TagCat, string TagName)>();
            if (cats.Any(c => c.Equals("Doors", StringComparison.OrdinalIgnoreCase))) targets.Add((BuiltInCategory.OST_Doors, BuiltInCategory.OST_DoorTags, parameters["doorTagTypeName"]?.Value<string>()));
            if (cats.Any(c => c.Equals("Windows", StringComparison.OrdinalIgnoreCase))) targets.Add((BuiltInCategory.OST_Windows, BuiltInCategory.OST_WindowTags, parameters["windowTagTypeName"]?.Value<string>()));

            var tagged = new HashSet<ElementId>();
            if (skipTagged)
                foreach (IndependentTag t in new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)))
                    foreach (var id in t.GetTaggedLocalElementIds()) tagged.Add(id);

            var appRoomIds = new HashSet<ElementId>();
            if (restrict) { A2ApplicationRoomPolys(doc, vp, roomParam, out var rs); foreach (var r in rs) appRoomIds.Add(r.Id); }

            var plan = new List<(FamilyInstance FI, ElementId TagType, XYZ Pt, string Mark)>();
            var report = new List<object>();
            var badMarks = new List<string>();
            int alreadyTagged = 0, outOfScope = 0;
            foreach (var tg in targets)
            {
                var tagTypes = new FilteredElementCollector(doc).OfCategory(tg.TagCat).WhereElementIsElementType().Cast<FamilySymbol>().ToList();
                FamilySymbol tagType = null;
                if (!string.IsNullOrWhiteSpace(tg.TagName))
                    tagType = tagTypes.FirstOrDefault(s => $"{s.FamilyName}: {s.Name}" == tg.TagName || s.Name == tg.TagName)
                           ?? tagTypes.FirstOrDefault(s => $"{s.FamilyName}: {s.Name}".IndexOf(tg.TagName, StringComparison.OrdinalIgnoreCase) >= 0);
                if (tagType == null)
                {
                    ElementId def = doc.GetDefaultFamilyTypeId(new ElementId(tg.TagCat));
                    tagType = (def != null && def != ElementId.InvalidElementId ? doc.GetElement(def) as FamilySymbol : null) ?? tagTypes.FirstOrDefault();
                }
                if (tagType == null) { warnings.Add($"專案中沒有 {tg.TagCat} 標籤族群，請先載入"); continue; }

                int count = 0;
                foreach (FamilyInstance fi in new FilteredElementCollector(doc, view.Id).OfCategory(tg.Cat).WhereElementIsNotElementType().OfType<FamilyInstance>())
                {
                    string mark = doc.GetElement(fi.GetTypeId())?.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK)?.AsString() ?? "";
                    if (string.IsNullOrWhiteSpace(mark) || !prefixes.Any(p => Regex.IsMatch(mark, "^" + Regex.Escape(p) + @"\d")))
                        badMarks.Add($"{fi.Id.GetIdValue()} {fi.Symbol?.FamilyName}: {fi.Symbol?.Name} → Type Mark「{mark}」");
                    if (tagged.Contains(fi.Id)) { alreadyTagged++; continue; }
                    if (restrict && appRoomIds.Count > 0 && phase != null)
                    {
                        Room fr = null, to = null;
                        try { fr = fi.get_FromRoom(phase); } catch { }
                        try { to = fi.get_ToRoom(phase); } catch { }
                        if (!(fr != null && appRoomIds.Contains(fr.Id)) && !(to != null && appRoomIds.Contains(to.Id))) { outOfScope++; continue; }
                    }
                    if (!(fi.Location is LocationPoint lp)) continue;
                    XYZ f = fi.FacingOrientation; f = new XYZ(f.X, f.Y, 0);
                    f = f.IsZeroLength() ? XYZ.BasisY : f.Normalize();
                    double hw = (fi.Host as Wall)?.Width ?? 0.5;
                    XYZ pt = new XYZ(lp.Point.X, lp.Point.Y, 0) - f * (hw / 2 + offPaperMm / 304.8 * view.Scale);
                    plan.Add((fi, tagType.Id, pt, mark));
                    count++;
                }
                report.Add(new { Category = tg.Cat.ToString(), TagType = $"{tagType.FamilyName}: {tagType.Name}", ToTag = count });
            }

            int created = 0;
            if (!dryRun && plan.Count > 0)
            {
                using (var trans = TransactionHelper.Begin(doc, "門窗標籤"))
                {
                    trans.Start();
                    foreach (var p in plan)
                    {
                        try
                        {
                            var sym = doc.GetElement(p.TagType) as FamilySymbol;
                            if (sym != null && !sym.IsActive) sym.Activate();
                            IndependentTag.Create(doc, p.TagType, view.Id, new Reference(p.FI), false, TagOrientation.Horizontal, p.Pt);
                            created++;
                        }
                        catch (Exception ex) { warnings.Add($"{p.FI.Id.GetIdValue()} 標籤失敗：{ex.Message}"); }
                    }
                    trans.Commit();
                }
            }

            return new
            {
                ViewId = view.Id.GetIdValue(),
                ViewName = view.Name,
                DryRun = dryRun,
                Categories = report,
                ToTagCount = plan.Count,
                CreatedCount = created,
                AlreadyTagged = alreadyTagged,
                OutOfApplicationScope = outOfScope,
                Marks = plan.GroupBy(p => p.Mark).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} ×{g.Count()}").ToList(),
                InvalidTypeMarks = badMarks.Distinct().Take(50).ToList(),
                Warnings = warnings
            };
        }

        #endregion

        #region create_door_window_brief_schedules

        private static SchedulableField A2FindField(ScheduleDefinition def, Document doc, BuiltInParameter bip, params string[] names)
        {
            var fields = def.GetSchedulableFields();
            var byId = fields.FirstOrDefault(f => f.ParameterId != null && f.ParameterId.GetIdValue() == (IdType)(int)bip);
            if (byId != null) return byId;
            return fields.FirstOrDefault(f => names.Contains(f.GetName(doc)));
        }

        private object CreateDoorWindowBriefSchedules(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            string levelName = parameters["levelName"]?.Value<string>() ?? throw new Exception("請提供 levelName");
            Level level = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => l.Name == levelName)
                          ?? throw new Exception($"找不到樓層 {levelName}");
            Phase phase = null;
            string phaseName = parameters["phaseName"]?.Value<string>();
            if (!string.IsNullOrWhiteSpace(phaseName)) phase = IrFindPhase(doc, phaseName);
            var prefixes = A2StrList(parameters["prefixes"], "D", "W", "DW");
            string descParam = parameters["descriptionParameterName"]?.Value<string>();
            string namePattern = parameters["namePattern"]?.Value<string>() ?? "{level}_門窗簡表_{prefix}";
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            bool replaceExisting = parameters["replaceExisting"]?.Value<bool>() ?? true;
            string h1 = parameters["markHeading"]?.Value<string>() ?? "編號";
            string h2 = parameters["descriptionHeading"]?.Value<string>() ?? "說明";

            // 以「最長前綴優先」判斷每樘的前綴（DW 先於 D）
            var ordered = prefixes.OrderByDescending(p => p.Length).ToList();
            Func<string, string> prefixOf = m => ordered.FirstOrDefault(p => Regex.IsMatch(m ?? "", "^" + Regex.Escape(p) + @"\d"));

            var plan = new List<(BuiltInCategory Cat, string Prefix, List<string> Marks)>();
            var missingDesc = new List<string>();
            foreach (var cat in new[] { BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows })
            {
                var inst = new FilteredElementCollector(doc).OfCategory(cat).WhereElementIsNotElementType().OfType<FamilyInstance>()
                    .Where(fi => fi.LevelId == level.Id && (phase == null || fi.GetPhaseStatus(phase.Id) == ElementOnPhaseStatus.New || fi.GetPhaseStatus(phase.Id) == ElementOnPhaseStatus.Existing)).ToList();
                foreach (var g in inst.GroupBy(fi => doc.GetElement(fi.GetTypeId())?.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK)?.AsString() ?? "")
                                       .GroupBy(g => prefixOf(g.Key)).Where(pg => pg.Key != null))
                {
                    plan.Add((cat, g.Key, g.Select(x => x.Key).OrderBy(k => k, StringComparer.Ordinal).ToList()));
                    foreach (var mg in g)
                    {
                        Element t = doc.GetElement(mg.First().GetTypeId());
                        string d = string.IsNullOrWhiteSpace(descParam) ? t?.get_Parameter(BuiltInParameter.ALL_MODEL_DESCRIPTION)?.AsString() : t?.LookupParameter(descParam)?.AsString();
                        if (string.IsNullOrWhiteSpace(d)) missingDesc.Add($"{mg.Key}（{(t as FamilySymbol)?.FamilyName}: {t?.Name}）");
                    }
                }
            }
            plan = plan.OrderBy(p => prefixes.IndexOf(p.Prefix)).ThenBy(p => p.Cat.ToString()).ToList();
            bool multiCat(string pre) => plan.Count(x => x.Prefix == pre) > 1;

            var created = new List<object>();
            if (!dryRun && plan.Count > 0)
            {
                using (var trans = TransactionHelper.Begin(doc, "門窗簡表"))
                {
                    trans.Start();
                    foreach (var p in plan)
                    {
                        string name = namePattern.Replace("{level}", level.Name).Replace("{prefix}", p.Prefix) + (multiCat(p.Prefix) ? (p.Cat == BuiltInCategory.OST_Doors ? "_門" : "_窗") : "");
                        var exist = new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>().FirstOrDefault(v => v.Name == name);
                        if (exist != null)
                        {
                            if (replaceExisting) doc.Delete(exist.Id);
                            else { warnings.Add($"明細表「{name}」已存在，略過"); continue; }
                        }
                        ViewSchedule vs = ViewSchedule.CreateSchedule(doc, new ElementId(p.Cat));
                        vs.Name = name;
                        if (phase != null) vs.get_Parameter(BuiltInParameter.VIEW_PHASE)?.Set(phase.Id);
                        var def = vs.Definition;
                        def.IsItemized = false;
                        var fMark = A2FindField(def, doc, BuiltInParameter.ALL_MODEL_TYPE_MARK, "Type Mark", "類型標記");
                        var fDesc = string.IsNullOrWhiteSpace(descParam)
                            ? A2FindField(def, doc, BuiltInParameter.ALL_MODEL_DESCRIPTION, "Description", "描述")
                            : def.GetSchedulableFields().FirstOrDefault(f => f.GetName(doc) == descParam);
                        var fLevel = A2FindField(def, doc, BuiltInParameter.FAMILY_LEVEL_PARAM, "Level", "樓層");
                        if (fMark == null) throw new Exception("明細表找不到 Type Mark 欄位");
                        var sfMark = def.AddField(fMark); sfMark.ColumnHeading = h1;
                        if (fDesc != null) { var sfDesc = def.AddField(fDesc); sfDesc.ColumnHeading = h2; }
                        else warnings.Add($"{name}：找不到說明欄位「{descParam ?? "Description"}」");
                        def.AddFilter(new ScheduleFilter(sfMark.FieldId, ScheduleFilterType.BeginsWith, p.Prefix));
                        foreach (var longer in prefixes.Where(x => x.Length > p.Prefix.Length && x.StartsWith(p.Prefix)))
                            def.AddFilter(new ScheduleFilter(sfMark.FieldId, ScheduleFilterType.NotBeginsWith, longer));
                        if (fLevel != null)
                        {
                            var sfLevel = def.AddField(fLevel); sfLevel.IsHidden = true;
                            def.AddFilter(new ScheduleFilter(sfLevel.FieldId, ScheduleFilterType.Equal, level.Id));
                        }
                        else warnings.Add($"{name}：找不到 Level 欄位，未依樓層篩選");
                        def.AddSortGroupField(new ScheduleSortGroupField(sfMark.FieldId, ScheduleSortOrder.Ascending));
                        created.Add(new { ScheduleId = vs.Id.GetIdValue(), Name = name, Category = p.Cat.ToString(), p.Prefix, p.Marks });
                    }
                    trans.Commit();
                }
            }

            return new
            {
                Level = level.Name,
                Phase = phase?.Name,
                DryRun = dryRun,
                Planned = plan.Select(p => new { Category = p.Cat.ToString(), p.Prefix, p.Marks }).ToList(),
                Created = created,
                MissingDescription = missingDesc.Distinct().ToList(),
                Warnings = warnings
            };
        }

        /// <summary>尺寸放置側評分（越小越好）：無房間 0 ＜ 非申請房間 1 ＜ 申請房間 2；同分時面積大者（走廊、大廳）較小。</summary>
        private double A2DimSideScore(Document doc, Phase phase, Level level, List<IrRoomPoly> appPolys, XYZ a, XYZ b, XYZ n, double wallWidth)
        {
            XYZ mid = (a + b) / 2 + n * (wallWidth / 2 + 0.3 * IR_M_TO_FT);
            XYZ q = new XYZ(mid.X, mid.Y, level.Elevation + 1.0 * IR_M_TO_FT);
            Room r = phase != null ? doc.GetRoomAtPoint(q, phase) : doc.GetRoomAtPoint(q);
            if (r == null) return 0;
            bool app = appPolys != null && A2InAnyPoly(mid.X * 0.3048, mid.Y * 0.3048, appPolys);
            double areaM2 = r.Area * 0.09290304;
            return (app ? 2 : 1) + 1.0 / (1.0 + areaM2);
        }

        /// <summary>本工具在牆定位線上畫的不可見參照線（含舊版未成功寫入標記者）：須被本視圖尺寸參照、非填充區域邊界、端點與牆定位線重合。</summary>
        private List<ElementId> A2FindWallReferenceLines(Document doc, View view, Level level, string marker, string refStyleName = A2_REF_LINE_STYLE)
        {
            const double tol = 1.0 / 304.8;
            var segs = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>()
                .Where(w => w.LevelId == level.Id && w.Location is LocationCurve)
                .Select(w => ((LocationCurve)w.Location).Curve).OfType<Line>()
                .Select(l => (A: new XYZ(l.GetEndPoint(0).X, l.GetEndPoint(0).Y, 0), B: new XYZ(l.GetEndPoint(1).X, l.GetEndPoint(1).Y, 0))).ToList();
            GraphicsStyle invisible = TryFindExistingInvisibleLineStyle(doc);
            // 只刪被本視圖尺寸參照的線（本工具的參照線必有尺寸）；填充區域等草圖邊界線一律排除
            var dimRefs = new HashSet<ElementId>();
            foreach (var d in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
                foreach (Reference r in d.References) if (r != null) dimRefs.Add(r.ElementId);
            var sketchCurves = new HashSet<ElementId>();
            foreach (var fr in new FilteredElementCollector(doc, view.Id).OfClass(typeof(FilledRegion)))
                foreach (var id in fr.GetDependentElements(new ElementClassFilter(typeof(CurveElement)))) sketchCurves.Add(id);
            var result = new List<ElementId>();
            foreach (var ce in new FilteredElementCollector(doc).OfClass(typeof(CurveElement)).Cast<CurveElement>().Where(e => e.OwnerViewId == view.Id))
            {
                if (sketchCurves.Contains(ce.Id) || !dimRefs.Contains(ce.Id)) continue;
                if (HasMarker(ce, marker)) { result.Add(ce.Id); continue; }
                if (!(ce is DetailCurve) || !(ce.GeometryCurve is Line ln)) continue;
                // 本工具的參照線：不可見線型，或舊版退回的 <Thin Lines>（找不到不可見線型時）
                var ls = ce.LineStyle as GraphicsStyle;
                bool refStyled = ls?.GraphicsStyleCategory?.Name == refStyleName;
                if (!refStyled && invisible != null && ls?.Id != invisible.Id && !A2IsThinLinesStyle(ls)) continue;
                XYZ a = new XYZ(ln.GetEndPoint(0).X, ln.GetEndPoint(0).Y, 0), b = new XYZ(ln.GetEndPoint(1).X, ln.GetEndPoint(1).Y, 0);
                if (segs.Any(sg => (sg.A.DistanceTo(a) < tol && sg.B.DistanceTo(b) < tol) || (sg.A.DistanceTo(b) < tol && sg.B.DistanceTo(a) < tol)))
                    result.Add(ce.Id);
            }
            return result;
        }

        #endregion

        /// <summary>把詳圖線設為不可見線型：先用傳入樣式，再從該曲線的可用線型中找 OST_InvisibleLines。成功回傳 true。</summary>
        private static bool A2SetInvisibleLineStyle(CurveElement ce, GraphicsStyle invisible)
        {
            var invId = new ElementId(BuiltInCategory.OST_InvisibleLines);
            if (invisible != null)
            {
                try { ce.LineStyle = invisible; if (ce.LineStyle?.Id == invisible.Id) return true; } catch { }
            }
            // 曲線可用線型 ＋ 全文件 GraphicsStyle（實測：GetLineStyleIds 與類別查找皆找不到，
            // 但 <Invisible lines>（17792）存在且可經「線型」參數設定）
            var cands = new List<GraphicsStyle>();
            try { cands.AddRange(ce.GetLineStyleIds().Select(id => ce.Document.GetElement(id)).OfType<GraphicsStyle>()); } catch { }
            try { cands.AddRange(new FilteredElementCollector(ce.Document).OfClass(typeof(GraphicsStyle)).Cast<GraphicsStyle>()); } catch { }
            foreach (var gs in cands)
            {
                Category cat = null;
                try { cat = gs.GraphicsStyleCategory; } catch { }
                string nm = gs.Name ?? "";
                bool isInv = (cat != null && (cat.Id == invId || cat.Name.IndexOf("Invisible", StringComparison.OrdinalIgnoreCase) >= 0 || cat.Name.Contains("不可見")))
                             || nm.IndexOf("Invisible", StringComparison.OrdinalIgnoreCase) >= 0 || nm.Contains("不可見");
                if (!isInv || gs.GraphicsStyleType != GraphicsStyleType.Projection && cat == null) continue;
                try { ce.LineStyle = gs; if (ce.LineStyle?.Id == gs.Id) return true; } catch { }
                try
                {
                    var prm = ce.get_Parameter(BuiltInParameter.BUILDING_CURVE_GSTYLE);
                    if (prm != null && !prm.IsReadOnly && prm.Set(gs.Id) && ce.LineStyle?.Id == gs.Id) return true;
                }
                catch { }
            }
            return false;
        }

        internal const string A2_REF_LINE_STYLE = "室裝_標註參照線";

        /// <summary>牆兩端端面（平面、法向與牆方向平行、平面距定位線端點 1mm 內、且端點投影落在該面上）的參照。</summary>
        private static bool A2TryWallEndFaceRefs(Wall w, XYZ a, XYZ b, out Reference ra, out Reference rb)
        {
            ra = rb = null;
            const double tol = 1.0 / 304.8;
            XYZ dir = (b - a).Normalize();
            var opt = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
            GeometryElement ge;
            try { ge = w.get_Geometry(opt); } catch { return false; }
            if (ge == null) return false;
            foreach (var go in ge)
            {
                if (!(go is Solid so) || so.Faces.Size == 0) continue;
                foreach (Face f in so.Faces)
                {
                    if (!(f is PlanarFace pf) || pf.Reference == null) continue;
                    if (Math.Abs(pf.FaceNormal.DotProduct(dir)) < 0.9999) continue;
                    foreach (var (pt, isA) in new[] { (a, true), (b, false) })
                    {
                        if (isA ? ra != null : rb != null) continue;
                        double planeDist = Math.Abs((pt - pf.Origin).DotProduct(pf.FaceNormal));
                        if (planeDist > tol) continue;
                        // 端點（取面中段高度）需落在面內，避免取到別處同平面的面
                        BoundingBoxUV bb = pf.GetBoundingBox();
                        double zMid = pf.Evaluate((bb.Min + bb.Max) / 2).Z;
                        var ir = pf.Project(new XYZ(pt.X, pt.Y, zMid));
                        if (ir == null || ir.Distance > tol) continue;
                        if (isA) ra = pf.Reference; else rb = pf.Reference;
                    }
                }
            }
            return ra != null && rb != null;
        }

        /// <summary>門窗寬高（ft）：nominal = 寬度/高度（門窗表），rough = 粗開口（無則退回 nominal）；先 Instance 再 Type。</summary>
        private static (double W, double H) A2OpeningSize(FamilyInstance fi, bool rough)
        {
            double Get(params BuiltInParameter[] bips)
            {
                foreach (var b in bips)
                {
                    foreach (Element e in new Element[] { fi, fi.Symbol })
                    {
                        var pr = e?.get_Parameter(b);
                        if (pr != null && pr.StorageType == StorageType.Double && pr.AsDouble() > 1e-6) return pr.AsDouble();
                    }
                }
                return 0;
            }
            double w = 0, h = 0;
            if (rough) { w = Get(BuiltInParameter.FAMILY_ROUGH_WIDTH_PARAM); h = Get(BuiltInParameter.FAMILY_ROUGH_HEIGHT_PARAM); }
            if (w <= 0) w = Get(BuiltInParameter.DOOR_WIDTH, BuiltInParameter.WINDOW_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM, BuiltInParameter.FURNITURE_WIDTH);
            if (h <= 0) h = Get(BuiltInParameter.DOOR_HEIGHT, BuiltInParameter.WINDOW_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM, BuiltInParameter.GENERIC_HEIGHT);
            return (w, h);
        }

        /// <summary>牆實體：總體積、Z 範圍、沿定位線方向的長度範圍與中點（平面）。</summary>
        private static (double VolumeFt3, double MinZ, double MaxZ, double LenFt, XYZ Mid) A2WallSolidInfo(Wall w, Line ln)
        {
            double vol = 0, minZ = double.MaxValue, maxZ = double.MinValue, tMin = double.MaxValue, tMax = double.MinValue;
            XYZ a = ln != null ? new XYZ(ln.GetEndPoint(0).X, ln.GetEndPoint(0).Y, 0) : null;
            XYZ dir = ln != null ? (new XYZ(ln.GetEndPoint(1).X, ln.GetEndPoint(1).Y, 0) - a).Normalize() : null;
            GeometryElement ge = null;
            try { ge = w.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine }); } catch { }
            if (ge != null)
                foreach (var go in ge)
                {
                    if (!(go is Solid so) || so.Volume <= 0) continue;
                    vol += so.Volume;
                    foreach (Edge e in so.Edges)
                        foreach (XYZ pt in e.Tessellate())
                        {
                            minZ = Math.Min(minZ, pt.Z); maxZ = Math.Max(maxZ, pt.Z);
                            if (dir != null) { double t = (new XYZ(pt.X, pt.Y, 0) - a).DotProduct(dir); tMin = Math.Min(tMin, t); tMax = Math.Max(tMax, t); }
                        }
                }
            if (vol <= 0) return (0, 0, 0, 0, null);
            XYZ mid = dir != null ? a + dir * ((tMin + tMax) / 2) : null;
            return (vol, minZ, maxZ, dir != null ? tMax - tMin : 0, mid);
        }

        /// <summary>
        /// 淨長端面：牆自身實體中與牆方向垂直、且跨過牆心線（取面中段高度投影 1mm 內）的平面；
        /// a 端取外法向朝 -dir 的最小位置，b 端取外法向朝 +dir 的最大位置（門窗洞口側面法向相反，不會被選到）。
        /// 須落在定位線端點 1.0m 內（防止斜接無端面時誤取洞口）。
        /// </summary>
        private static bool A2TryWallNetEnds(Wall w, Line ln, bool anyPosition, out Reference ra, out Reference rb, out double netFt, out (XYZ A, XYZ B) ends)
        {
            ra = rb = null; netFt = 0; ends = (null, null);
            const double tol = 1.0 / 304.8, guard = 1000.0 / 304.8;
            XYZ a = new XYZ(ln.GetEndPoint(0).X, ln.GetEndPoint(0).Y, 0), b = new XYZ(ln.GetEndPoint(1).X, ln.GetEndPoint(1).Y, 0);
            XYZ dir = (b - a).Normalize(); double L = a.DistanceTo(b);
            GeometryElement ge;
            try { ge = w.get_Geometry(new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine }); } catch { return false; }
            if (ge == null) return false;
            double tA = double.MaxValue, tB = double.MinValue;
            foreach (var go in ge)
            {
                if (!(go is Solid so) || so.Faces.Size == 0) continue;
                foreach (Face f in so.Faces)
                {
                    if (!(f is PlanarFace pf) || pf.Reference == null) continue;
                    double nd = pf.FaceNormal.DotProduct(dir);
                    if (Math.Abs(nd) < 0.9999) continue;
                    double t = (new XYZ(pf.Origin.X, pf.Origin.Y, 0) - a).DotProduct(dir);
                    BoundingBoxUV bb = pf.GetBoundingBox();
                    double zMid = pf.Evaluate((bb.Min + bb.Max) / 2).Z;
                    XYZ onLine = a + dir * t;
                    var ir = pf.Project(new XYZ(onLine.X, onLine.Y, zMid));
                    if (ir == null || ir.Distance > tol) continue;
                    if (nd < 0 && t < tA) { tA = t; ra = pf.Reference; }
                    if (nd > 0 && t > tB) { tB = t; rb = pf.Reference; }
                }
            }
            if (ra == null || rb == null || tB - tA < tol) return false;
            if (!anyPosition && (Math.Abs(tA) > guard || Math.Abs(tB - L) > guard)) return false;
            netFt = tB - tA;
            ends = (a + dir * tA, a + dir * tB);
            return true;
        }

        /// <summary>本工具直接標在牆端面的舊尺寸：兩參照同屬本層一道牆的面、尺寸線與牆平行。</summary>
        private static List<ElementId> A2FindWallFaceDimensions(Document doc, View view, Level level)
        {
            var result = new List<ElementId>();
            foreach (var d in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                if (d.References == null || d.References.Size != 2) continue;
                Reference r0 = d.References.get_Item(0), r1 = d.References.get_Item(1);
                if (r0 == null || r1 == null || r0.ElementId != r1.ElementId) continue;
                if (r0.ElementReferenceType != ElementReferenceType.REFERENCE_TYPE_SURFACE || r1.ElementReferenceType != ElementReferenceType.REFERENCE_TYPE_SURFACE) continue;
                if (!(doc.GetElement(r0.ElementId) is Wall w) || w.LevelId != level.Id || !(w.Location is LocationCurve lc) || !(lc.Curve is Line wl)) continue;
                if (!(d.Curve is Line dl)) continue;
                if (Math.Abs(dl.Direction.DotProduct(wl.Direction)) < 0.9999) continue;
                result.Add(d.Id);
            }
            return result;
        }

        /// <summary>在視圖 V/G 關閉類別；V/G 由樣板控制時改關樣板。回傳 "View"／"Template:名稱"／null。</summary>
        internal static string A2HideCategoryInView(Document doc, View view, Category cat, List<string> warnings)
        {
            if (cat == null) return null;
            View target = view;
            if (view.ViewTemplateId != ElementId.InvalidElementId && doc.GetElement(view.ViewTemplateId) is View tpl)
            {
                var nonCtrl = new HashSet<ElementId>(tpl.GetNonControlledTemplateParameterIds());
                var vgIds = new[] { BuiltInParameter.VIS_GRAPHICS_MODEL, BuiltInParameter.VIS_GRAPHICS_ANNOTATION }.Select(b => new ElementId(b));
                if (vgIds.Any(i => !nonCtrl.Contains(i))) target = tpl;
            }
            try
            {
                if (!target.CanCategoryBeHidden(cat.Id)) { warnings.Add($"類別「{cat.Name}」無法在「{target.Name}」關閉"); return null; }
                if (!target.GetCategoryHidden(cat.Id)) target.SetCategoryHidden(cat.Id, true);
                return target.Id == view.Id ? "View" : $"Template:{target.Name}";
            }
            catch (Exception ex) { warnings.Add($"關閉類別「{cat.Name}」失敗（{target.Name}）：{ex.Message}"); return null; }
        }

        private static bool A2IsThinLinesStyle(GraphicsStyle gs)
        {
            var cat = gs?.GraphicsStyleCategory;
            return cat != null && (cat.Id == new ElementId(BuiltInCategory.OST_CurvesThinLines) || cat.Name == "<Thin Lines>" || cat.Name == "<細線>");
        }

        #region create_scope_wall_legend

        private object CreateScopeWallLegend(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            View plan = ResolveViewOrActive(doc, parameters);
            if (!(plan is ViewPlan vp) || vp.GenLevel == null) throw new Exception("請指定裝修後樓層平面視圖（ViewPlan）");
            Phase phase = A2ViewPhase(doc, plan);
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            string legendName = parameters["legendName"]?.Value<string>() ?? $"室裝審查_圖例_隔間牆_{A2LegendZoneLevel(plan, parameters["zoneName"]?.Value<string>(), warnings)}";
            string seedName = parameters["seedLegendName"]?.Value<string>();
            var include = A2StrList(parameters["includeTypeKeywords"]); // 預設：規劃（視圖）階段建立的所有 Type
            var excludeNames = new HashSet<string>(A2StrList(parameters["excludeTypeNames"]), StringComparer.Ordinal);
            var exclude = A2StrList(parameters["excludeTypeKeywords"]);
            string strip = parameters["typeNameStripRegex"]?.Value<string>() ?? A2_DEFAULT_STRIP;
            string inName = parameters["applicationRegionTypeName"]?.Value<string>() ?? "室裝_申請範圍";
            string outName = parameters["nonApplicationRegionTypeName"]?.Value<string>() ?? "室裝_非申請範圍";
            string inText = parameters["applicationText"]?.Value<string>() ?? "本案申請範圍";
            string outText = parameters["nonApplicationText"]?.Value<string>() ?? "非本案申請範圍";
            double colW1 = parameters["symbolColumnMm"]?.Value<double>() ?? 30;
            double colW2 = parameters["textColumnMm"]?.Value<double>() ?? 110;
            double rowH = parameters["rowHeightMm"]?.Value<double>() ?? 12;
            int scale = parameters["scale"]?.Value<int>() ?? plan.Scale;

            // 列：申請範圍 → 非申請範圍 → 既有隔間牆（一列）→ 新設牆（每 Type 一列）
            var rows = new List<(string Kind, ElementId TypeId, string Text)>();
            var frTypes = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().ToList();
            var frIn = frTypes.FirstOrDefault(t => t.Name == inName);
            var frOut = frTypes.FirstOrDefault(t => t.Name == outName);
            if (frIn != null) rows.Add(("Region", frIn.Id, inText)); else warnings.Add($"找不到 Filled Region Type「{inName}」");
            if (frOut != null) rows.Add(("Region", frOut.Id, outText)); else warnings.Add($"找不到 Filled Region Type「{outName}」");

            string existingText = parameters["existingWallText"]?.Value<string>() ?? "既有隔間牆";
            int[] grayRgb = A2Rgb(parameters["existingWallColor"], new[] { 160, 160, 160 });
            bool allowDup = parameters["allowDuplicateCutPatterns"]?.Value<bool>() ?? false;
            double thinMm = parameters["thinWidthMm"]?.Value<double>() ?? 50;
            bool bgOverride = parameters["overrideNewWallBackground"]?.Value<bool>() ?? true;
            int[] bgRgb = A2Rgb(parameters["newWallBackgroundColor"], new[] { 255, 128, 0 });
            // 新設牆只列 Wall Type「功能」在此清單內者（WallFunction 名稱，預設 Interior；空陣列＝不篩選）
            var funcList = parameters["newWallFunctions"] == null ? new List<string> { "Interior" } : A2StrList(parameters["newWallFunctions"]);
            var funcSet = new HashSet<string>(funcList, StringComparer.OrdinalIgnoreCase);
            Func<WallType, bool> funcOk = t =>
            {
                if (funcSet.Count == 0) return true;
                try { return funcSet.Contains(t.Function.ToString()); } catch { return false; }
            };
            var wallsAll = new FilteredElementCollector(doc, plan.Id).OfClass(typeof(Wall)).Cast<Wall>()
                .Where(w => w.LevelId == vp.GenLevel.Id && w.WallType.Kind != WallKind.Curtain).ToList();
            // 體積 0（被完全切除、圖面看不到）的牆不列入圖例，與隔間牆數量計算一致
            var zeroVolumeWalls = wallsAll.Where(w => A2WallSolidInfo(w, (w.Location as LocationCurve)?.Curve as Line).VolumeFt3 < 1e-6).Select(w => w.Id.GetIdValue()).ToList();
            var zeroSet = new HashSet<IdType>(zeroVolumeWalls);
            var walls = wallsAll.Where(w => !zeroSet.Contains(w.Id.GetIdValue())).ToList();
            // 既有牆：不分 Type，合併為一列「既有隔間牆」，圖塊以視圖覆寫為灰色實心
            var existingWalls = walls.Where(w => phase == null || w.CreatedPhaseId != phase.Id).ToList();
            var wallRows = new List<(string Kind, ElementId TypeId, string Text)>();
            if (existingWalls.Count > 0)
            {
                WallType ewt = existingWalls.Where(w => w.WallType.Kind == WallKind.Basic)
                    .GroupBy(w => w.WallType.Id).OrderByDescending(g => g.Count()).Select(g => g.First().WallType).FirstOrDefault()
                    ?? existingWalls[0].WallType;
                wallRows.Add(("ExistingWall", ewt.Id, existingText));
            }
            // 新設牆：每個 Type 一列（Type 名含 includeTypeKeywords）
            var newGroups = walls.Where(w => phase != null && w.CreatedPhaseId == phase.Id)
                .Select(w => new { W = w, Norm = A2NormalizeTypeName(w.WallType.Name, strip) })
                .Where(x => A2KeywordMatch(x.Norm, include, exclude))
                .GroupBy(x => x.Norm)
                .OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
            // 新設 Type 清單（供 Agent 判斷薄型完成面/立板並以 excludeTypeNames 排除）
            var newTypeInfo = newGroups.Select(g =>
            {
                WallType t = g.GroupBy(x => x.W.WallType.Id).OrderByDescending(x => x.Count()).First().First().W.WallType;
                CompoundStructure cs = t.GetCompoundStructure();
                string layers = cs == null ? "" : string.Join(" / ", Enumerable.Range(0, cs.LayerCount).Select(i =>
                    $"{cs.GetLayerFunction(i)} {Math.Round(cs.GetLayerWidth(i) * 304.8, 1)}mm {(doc.GetElement(cs.GetMaterialId(i)) as Material)?.Name ?? "<依品類>"}"));
                double wmm = Math.Round(t.Width * 304.8, 1);
                return new
                {
                    TypeName = g.Key,
                    WidthMm = wmm,
                    WallCount = g.Count(),
                    Function = t.get_Parameter(BuiltInParameter.FUNCTION_PARAM)?.AsValueString(),
                    FunctionEnum = A2WallFunctionName(t),
                    Description = t.get_Parameter(BuiltInParameter.ALL_MODEL_DESCRIPTION)?.AsString(),
                    Layers = layers,
                    ThinCandidate = wmm <= thinMm,
                    Excluded = excludeNames.Contains(g.Key),
                    // 同名（去後綴）各變體 Type 任一不符功能即整組排除
                    FunctionExcluded = !g.All(x => funcOk(x.W.WallType))
                };
            }).ToList();
            var funcExcludedNames = new HashSet<string>(newTypeInfo.Where(x => x.FunctionExcluded).Select(x => x.TypeName), StringComparer.Ordinal);
            var funcMixed = newGroups.Where(g => g.Any(x => funcOk(x.W.WallType)) && !g.All(x => funcOk(x.W.WallType))).Select(g => g.Key).ToList();
            foreach (var m in funcMixed) warnings.Add($"新設牆 Type「{m}」各變體（__WallCut 等）功能不一致，已整組排除，請確認");
            var funcExcludedWallIds = newGroups.Where(g => funcExcludedNames.Contains(g.Key) && !excludeNames.Contains(g.Key))
                .SelectMany(g => g.Select(x => x.W.Id)).ToList();
            newGroups = newGroups.Where(g => !excludeNames.Contains(g.Key) && !funcExcludedNames.Contains(g.Key)).ToList();
            var newWallIds = newGroups.SelectMany(g => g.Select(x => x.W.Id)).ToList();
            var cutCheck = new List<object>();
            var sigOwners = new Dictionary<string, List<string>>();
            var unset = new List<string>();
            var inconsistent = new List<string>();
            foreach (var g in newGroups)
            {
                // 說明取未經後綴的原 Type；圖塊取平面實際使用最多的 Type（圖樣與平面一致）
                WallType descType = g.Select(x => x.W.WallType).FirstOrDefault(t => t.Name == g.Key) ?? g.First().W.WallType;
                WallType swatchType = g.GroupBy(x => x.W.WallType.Id).OrderByDescending(x => x.Count()).First().First().W.WallType;
                string d = A2WallTypeDescription(descType, g.Key);
                wallRows.Add(("Wall", swatchType.Id, d.StartsWith("新設") || d.StartsWith("原有") || d.StartsWith("既有") ? d : "新設" + d));
                var sigs = g.Select(x => x.W.WallType).GroupBy(t => t.Id).Select(t => A2WallCutSignature(doc, t.First())).ToList();
                var sig = sigs[0];
                if (sigs.Select(x => x.Key).Distinct().Count() > 1) inconsistent.Add(g.Key);
                if (sig.Key == null) unset.Add(g.Key);
                else
                {
                    if (!sigOwners.TryGetValue(sig.Key, out var owners)) sigOwners[sig.Key] = owners = new List<string>();
                    owners.Add(g.Key);
                }
                cutCheck.Add(new { TypeName = g.Key, SwatchTypeId = swatchType.Id.GetIdValue(), CutForeground = sig.Label });
            }
            var duplicates = sigOwners.Where(kv => kv.Value.Count > 1).Select(kv => kv.Value).ToList();
            bool cutOk = duplicates.Count == 0 && unset.Count == 0 && inconsistent.Count == 0;
            if (!cutOk)
            {
                foreach (var dup in duplicates) warnings.Add($"新設牆 Type 剖切前景圖樣型式相同：{string.Join("、", dup)}（同型式不同間距/密度/顏色仍視為相同，每個新設 Type 須不同型式）");
                foreach (var u in unset) warnings.Add($"新設牆 Type「{u}」主體層未設定剖切前景圖樣");
                foreach (var u in inconsistent) warnings.Add($"新設牆 Type「{u}」平面中的同名 Type 剖切前景不一致");
                warnings.Add("請使用者自行設定，或經同意後以 set_wall_type_cut_patterns（patternMode=Hatch 或 Custom 的 cutForeground）設定各 Type 剖切前景圖樣");
            }
            rows.AddRange(wallRows);
            bool blocked = !dryRun && !cutOk && !allowDup;
            if (blocked) warnings.Add("剖切前景圖樣檢查未通過，未建立圖例（確認無誤可傳 allowDuplicateCutPatterns:true 強制建立）");

            IdType? legendId = null; int componentCount = 0; int clearedBg = 0;
            if (!dryRun && !blocked && rows.Count > 0)
            {
                var legends = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => v.ViewType == ViewType.Legend && !v.IsTemplate).ToList();
                if (legends.Count == 0) throw new Exception("專案中沒有任何 Legend 視圖可複製（Revit API 無法憑空建立 Legend）");
                // 圖塊來源：任一既有 Legend Component
                Element seedComp = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_LegendComponents).WhereElementIsNotElementType().FirstOrDefault();
                if (seedComp == null && wallRows.Count > 0) warnings.Add("專案中沒有任何 Legend Component，牆圖塊需人工放置（Legend Component）");

                using (var trans = TransactionHelper.Begin(doc, "裝修範圍、隔間牆圖例"))
                {
                    trans.Start();
                    View legend = legends.FirstOrDefault(v => v.Name == legendName);
                    if (legend != null)
                    {
                        var own = A2LegendContentIds(doc, legend);
                        if (own.Count > 0) doc.Delete(own);
                    }
                    else
                    {
                        View seed = (!string.IsNullOrWhiteSpace(seedName) ? legends.FirstOrDefault(v => v.Name == seedName) : null)
                                    ?? legends.OrderBy(v => new FilteredElementCollector(doc, v.Id).WhereElementIsNotElementType().GetElementCount()).First();
                        legend = doc.GetElement(seed.Duplicate(ViewDuplicateOption.Duplicate)) as View;
                        legend.Name = legendName;
                        // ViewDuplicateOption.Duplicate 不複製內容；不可刪除視圖自有的內部元素（會使視圖失效）
                    }
                    try { legend.Scale = scale; } catch { }
                    // 粗略(Coarse)不顯示材料剖切圖樣 → 沿用平面視圖詳細程度（至少 Medium）
                    try { legend.DetailLevel = plan.DetailLevel == ViewDetailLevel.Coarse ? ViewDetailLevel.Medium : plan.DetailLevel; } catch { }
                    double k = legend.Scale / 304.8; // 紙面 mm → ft
                    double w1 = colW1 * k, w2 = colW2 * k, h = rowH * k;
                    int n = rows.Count + 1;
                    var type = ResolveTextNoteType(doc, parameters["textNoteTypeId"]?.Value<IdType>(), parameters["textNoteTypeName"]?.Value<string>(), warnings);
                    Action<XYZ, XYZ> line = (a, b) => doc.Create.NewDetailCurve(legend, Line.CreateBound(a, b));
                    // 表格線
                    for (int i = 0; i <= n; i++) line(new XYZ(0, -i * h, 0), new XYZ(w1 + w2, -i * h, 0));
                    foreach (double x in new[] { 0, w1, w1 + w2 }) line(new XYZ(x, 0, 0), new XYZ(x, -n * h, 0));
                    IrCreateText(doc, legend, new XYZ(w1 / 2, -h / 2, 0), "圖例", type.Id, 0, HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);
                    IrCreateText(doc, legend, new XYZ(w1 + w2 / 2, -h / 2, 0), "說　明", type.Id, 0, HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);

                    for (int i = 0; i < rows.Count; i++)
                    {
                        var r = rows[i];
                        double yc = -(i + 1.5) * h;
                        double sw = w1 * 0.7, sh = h * 0.5;
                        if (r.Kind == "Region")
                        {
                            var loop = CurveLoop.Create(new List<Curve>
                            {
                                Line.CreateBound(new XYZ((w1 - sw) / 2, yc - sh / 2, 0), new XYZ((w1 + sw) / 2, yc - sh / 2, 0)),
                                Line.CreateBound(new XYZ((w1 + sw) / 2, yc - sh / 2, 0), new XYZ((w1 + sw) / 2, yc + sh / 2, 0)),
                                Line.CreateBound(new XYZ((w1 + sw) / 2, yc + sh / 2, 0), new XYZ((w1 - sw) / 2, yc + sh / 2, 0)),
                                Line.CreateBound(new XYZ((w1 - sw) / 2, yc + sh / 2, 0), new XYZ((w1 - sw) / 2, yc - sh / 2, 0))
                            });
                            FilledRegion.Create(doc, r.TypeId, legend.Id, new List<CurveLoop> { loop });
                        }
                        else if (seedComp != null)
                        {
                            try
                            {
                                var ids = ElementTransformUtils.CopyElements(doc.GetElement(seedComp.OwnerViewId) as View, new List<ElementId> { seedComp.Id }, legend, Transform.Identity, new CopyPasteOptions());
                                Element comp = doc.GetElement(ids.First());
                                comp.get_Parameter(BuiltInParameter.LEGEND_COMPONENT)?.Set(r.TypeId);
                                A2SetLegendPlanView(comp);
                                comp.get_Parameter(BuiltInParameter.LEGEND_COMPONENT_LENGTH)?.Set(sw);
                                doc.Regenerate();
                                var bb = comp.get_BoundingBox(legend);
                                if (bb != null)
                                {
                                    XYZ c = (bb.Min + bb.Max) / 2;
                                    ElementTransformUtils.MoveElement(doc, comp.Id, new XYZ(w1 / 2 - c.X, yc - c.Y, 0));
                                }
                                if (r.Kind == "ExistingWall") A2OverrideSolidGray(doc, legend, comp.Id, grayRgb);
                                else if (bgOverride) A2OverrideCutBackgroundSolid(doc, legend, comp.Id, bgRgb);
                                componentCount++;
                            }
                            catch (Exception ex) { warnings.Add($"牆圖塊「{r.Text}」建立失敗：{ex.Message}"); }
                        }
                        IrCreateText(doc, legend, new XYZ(w1 + 2 * k, yc, 0), r.Text, type.Id, 0, HorizontalTextAlignment.Left, VerticalTextAlignment.Middle);
                    }
                    // 新設牆剖切背景：平面視圖 Override by Element 實心填滿（不改 Type／材料）
                    if (bgOverride) foreach (var wid in newWallIds) A2OverrideCutBackgroundSolid(doc, plan, wid, bgRgb);
                    // 功能不符（非 Interior）而不列圖例的新設牆：清除先前加上的同色剖切背景覆寫，平面與圖例一致
                    foreach (var wid in funcExcludedWallIds) if (A2ClearCutBackgroundIfColor(plan, wid, bgRgb)) clearedBg++;
                    legendId = legend.Id.GetIdValue();
                    trans.Commit();
                }
            }

            return new
            {
                PlanViewId = plan.Id.GetIdValue(),
                LegendName = legendName,
                LegendId = legendId,
                DryRun = dryRun,
                Blocked = blocked,
                CutPatternCheckPassed = cutOk,
                CutPatternCheck = cutCheck,
                DuplicateCutPatterns = duplicates,
                ExistingWallCount = existingWalls.Count,
                ZeroVolumeWallIds = zeroVolumeWalls,
                NewWallTypes = newTypeInfo,
                NewWallBackgroundOverride = bgOverride ? $"RGB({bgRgb[0]},{bgRgb[1]},{bgRgb[2]})" : null,
                NewWallOverrideCount = !dryRun && !blocked && bgOverride ? newWallIds.Count : 0,
                NewWallFunctions = funcList,
                FunctionExcludedTypes = funcExcludedNames.ToList(),
                FunctionExcludedWallCount = funcExcludedWallIds.Count,
                FunctionExcludedBackgroundCleared = clearedBg,
                Rows = rows.Select(r => new { r.Kind, TypeId = r.TypeId.GetIdValue(), TypeName = doc.GetElement(r.TypeId)?.Name, r.Text }).ToList(),
                WallComponentCount = componentCount,
                Warnings = warnings
            };
        }

        /// <summary>新設牆 Type 主體層（結構→核心→最厚）材料的剖切前景圖樣「型式」簽章（忽略間距/密度/顏色）；未設定時 Key=null。</summary>
        private static (string Key, string Label) A2WallCutSignature(Document doc, WallType wt)
        {
            CompoundStructure cs = wt.GetCompoundStructure();
            if (cs == null) return (null, "（非基本牆，無法檢查）");
            Material catMat = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Walls)?.Material;
            var layers = SelectWallCutPrincipalLayers(cs, out _);
            var parts = new List<string>(); var labels = new List<string>();
            foreach (int i in layers)
            {
                ElementId mid = cs.GetMaterialId(i);
                Material m = mid == ElementId.InvalidElementId ? catMat : doc.GetElement(mid) as Material;
                if (m == null || m.CutForegroundPatternId == ElementId.InvalidElementId) return (null, "（未設定）");
                Color c = m.CutForegroundPatternColor;
                string rgb = c != null && c.IsValid ? $"{c.Red},{c.Green},{c.Blue}" : "-";
                var fpe = doc.GetElement(m.CutForegroundPatternId) as FillPatternElement;
                string form = WallCutFormKey(fpe?.GetFillPattern());
                if (form == null) return (null, "（未設定）");
                // 只比圖樣型式（線角度＋實線/虛線）；同型式不同間距/密度/顏色視為相同
                parts.Add(form);
                labels.Add($"{fpe?.Name} RGB({rgb}) [型式 {form}]");
            }
            if (parts.Count == 0) return (null, "（無主體層）");
            return (string.Join(";", parts.Distinct()), string.Join("；", labels.Distinct()));
        }

        /// <summary>
        /// Legend 名稱後綴＝區域＋樓層：取來源視圖名稱開頭「<區域><樓層>」（例「宿舍1FL_規劃平面圖_裝修後」→宿舍1FL、「餐廳B1FL平面圖_裝修後」→餐廳B1FL），
        /// 樓層統一寫成 xFL（餐廳2F→餐廳2FL）；名稱無區域時用 zoneName，否則只有樓層並警告。
        /// </summary>
        internal static string A2LegendZoneLevel(View view, string zoneName, List<string> warnings)
        {
            string name = view?.Name ?? "";
            string levelName = (view as ViewPlan)?.GenLevel?.Name ?? "";
            string zone = null, lvl = null;
            var m = Regex.Match(name, @"^(?<zone>[^_\s\-\d]*?)(?<lvl>B?\d+)\s*F(L)?", RegexOptions.IgnoreCase);
            if (!m.Success) m = Regex.Match(levelName, @"^(?<zone>[^_\s\-\d]*?)(?<lvl>B?\d+)\s*F(L)?", RegexOptions.IgnoreCase);
            if (m.Success) { zone = m.Groups["zone"].Value.Trim(); lvl = m.Groups["lvl"].Value.ToUpperInvariant() + "FL"; }
            else lvl = levelName;
            if (!string.IsNullOrWhiteSpace(zoneName)) zone = zoneName.Trim();
            if (string.IsNullOrEmpty(zone))
                warnings?.Add($"視圖「{name}」名稱沒有區域（例：宿舍、餐廳），Legend 後綴只有樓層「{lvl}」；請以 zoneName 指定區域");
            return (zone ?? "") + lvl;
        }

        private static string A2WallFunctionName(WallType t)
        {
            try { return t.Function.ToString(); } catch { return null; }
        }

        /// <summary>若元素在此視圖的剖切背景覆寫為指定顏色，清除該覆寫（保留其他覆寫）；有清除回傳 true。</summary>
        private static bool A2ClearCutBackgroundIfColor(View view, ElementId id, int[] rgb)
        {
            var ogs = view.GetElementOverrides(id);
            if (ogs == null || ogs.CutBackgroundPatternId == ElementId.InvalidElementId) return false;
            Color c = ogs.CutBackgroundPatternColor;
            if (c == null || !c.IsValid || c.Red != rgb[0] || c.Green != rgb[1] || c.Blue != rgb[2]) return false;
            ogs.SetCutBackgroundPatternId(ElementId.InvalidElementId);
            ogs.SetCutBackgroundPatternColor(Color.InvalidColorValue);
            view.SetElementOverrides(id, ogs);
            return true;
        }

        private static int[] A2Rgb(JToken t, int[] def)
        {
            if (t is JArray a && a.Count == 3) return a.Select(x => Math.Max(0, Math.Min(255, x.Value<int>()))).ToArray();
            return def;
        }

        /// <summary>在視圖中覆寫元素的剖切背景為實心填滿（保留該元素其他既有覆寫；不改 Type／材料）。</summary>
        private static void A2OverrideCutBackgroundSolid(Document doc, View view, ElementId id, int[] rgb)
        {
            var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                .FirstOrDefault(fp => fp.GetFillPattern().IsSolidFill);
            if (solid == null) return;
            var ogs = view.GetElementOverrides(id) ?? new OverrideGraphicSettings();
            ogs.SetCutBackgroundPatternId(solid.Id);
            ogs.SetCutBackgroundPatternColor(new Color((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]));
            ogs.SetCutBackgroundPatternVisible(true);
            view.SetElementOverrides(id, ogs);
        }

        /// <summary>只在 Legend 視圖覆寫此圖塊為實心灰（不修改任何 Type／材料／填充圖樣）。</summary>
        private static void A2OverrideSolidGray(Document doc, View legend, ElementId id, int[] rgb)
        {
            var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                .FirstOrDefault(fp => fp.GetFillPattern().IsSolidFill);
            if (solid == null) return;
            var col = new Color((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]);
            var ogs = new OverrideGraphicSettings();
            ogs.SetCutForegroundPatternId(solid.Id); ogs.SetCutForegroundPatternColor(col);
            ogs.SetSurfaceForegroundPatternId(solid.Id); ogs.SetSurfaceForegroundPatternColor(col);
            legend.SetElementOverrides(id, ogs);
        }

        /// <summary>Legend 中可清除的繪製內容（線、文字、填充、尺寸、圖例元件、標籤、註解符號），不含視圖內部元素。</summary>
        private static List<ElementId> A2LegendContentIds(Document doc, View legend)
        {
            var cats = new HashSet<long>
            {
                (long)BuiltInCategory.OST_LegendComponents, (long)BuiltInCategory.OST_GenericAnnotation,
                (long)BuiltInCategory.OST_DetailComponents, (long)BuiltInCategory.OST_TextNotes,
                (long)BuiltInCategory.OST_Lines, (long)BuiltInCategory.OST_Dimensions
            };
            return new FilteredElementCollector(doc, legend.Id).WhereElementIsNotElementType()
                .Where(e => e.OwnerViewId == legend.Id && e.Category != null &&
                            (e is CurveElement || e is TextNote || e is FilledRegion || e is Dimension || cats.Contains((long)e.Category.Id.GetIdValue())))
                .Select(e => e.Id).ToList();
        }

        /// <summary>Legend Component 的視圖方向設為平面（值因版本/語系不同，逐一嘗試並以顯示字串確認）。</summary>
        private static void A2SetLegendPlanView(Element comp)
        {
            Parameter p = comp.get_Parameter(BuiltInParameter.LEGEND_COMPONENT_VIEW);
            if (p == null || p.IsReadOnly) return;
            foreach (int v in new[] { -8, -7, -9, -6, -10, -5, -11, -4, -12, -3, -2, -1 })
            {
                try
                {
                    if (!p.Set(v)) continue;
                    string s = p.AsValueString() ?? "";
                    if (s.IndexOf("Plan", StringComparison.OrdinalIgnoreCase) >= 0 || s.Contains("平面")) return;
                }
                catch { }
            }
            try { p.Set(-8); } catch { }
        }

        #endregion
    }
}
