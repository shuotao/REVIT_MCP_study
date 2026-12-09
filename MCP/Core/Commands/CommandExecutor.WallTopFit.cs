using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitMCP.Core.Review;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// adjust_wall_tops_to_structure：把牆頂拉到正上方的梁底或樓板底。join_wall_tops 只做幾何接合、
    /// 不改牆高，這支補上「改高度」那一步。
    ///
    /// 做法（使用者 2026-12-04 選定：算高度寫頂部約束＋頂部偏移，2023～2026 同一套）：
    ///   1. 沿牆的位置線取幾個測站，從牆底上方往正上方打射線（ReferenceIntersector，含連結模型），
    ///      找結構構架、樓板與柱；距牆底不到 minHeightMm 的命中略過（避開牆站著的那片樓板）。
    ///      最近的命中是柱＝測站落在柱內（柱把梁切斷，射線只會穿出柱頂），該測站略過、不算「上方沒東西」
    ///      （2026-12-04 TEST.rvt 實測：牆角的 75x60 柱讓每道牆兩端測站落空，被誤判成 partial）。
    ///   2. 各測站的「最近底面」合成一個目標：全部一樣＝uniform；有梁有板＝mixed，取最高（板底），
    ///      梁那一段之後交給 join_wall_tops 切；部分測站上方沒東西＝partial；全沒有＝不動。
    ///   3. 目標寫成頂部約束＋頂部偏移：原本有頂部約束就沿用；沒有就取「不高於目標的最高樓層」。
    /// 之後梁板移動不會自動跟著改，要重跑。已附著（attach）的牆頂不動。
    ///
    /// 測站、合成、樓層選擇是 internal static 純函式，由 tests/RevitMCP.Tests.WallTopFit 覆蓋。
    /// </summary>
    public partial class CommandExecutor
    {
        private const double WallTopRayStartAboveBaseMm = 100.0;

        #region 純函式（tests/RevitMCP.Tests.WallTopFit）

        /// <summary>沿牆長取測站（0..1 的比例）。短牆只打中點；否則兩端內縮、約每 1.5 m 一點，3～9 點。</summary>
        internal static List<double> WallTopStationFractions(double lengthMm)
        {
            if (!(lengthMm > 0))
                throw new ArgumentException("牆長必須大於 0。");
            if (lengthMm < 600)
                return new List<double> { 0.5 };

            double inset = Math.Min(150.0, lengthMm * 0.1) / lengthMm;
            int n = Math.Max(3, Math.Min(9, (int)Math.Round(lengthMm / 1500.0) + 1));
            var result = new List<double>();
            for (int i = 0; i < n; i++)
                result.Add(Math.Round(inset + (1 - 2 * inset) * i / (n - 1), 9));
            return result;
        }

        /// <summary>
        /// 一個測站的射線命中（絕對高程 mm, 種類 beam／floor／column，順序不拘）→ 採用哪一筆。
        /// 只看 [minZMm, maxZMm] 內最低的一筆。回傳 (索引, 種類)：沒有命中＝(-1, "none")；
        /// 最低的是柱＝測站在柱內，回 (該索引, "column")，呼叫端略過此測站。
        /// </summary>
        internal static Tuple<int, string> PickStationHit(List<Tuple<double, string>> hits, double minZMm, double maxZMm)
        {
            if (!(maxZMm > minZMm))
                throw new ArgumentException("需要 minZMm < maxZMm。");

            int best = -1;
            for (int i = 0; i < (hits?.Count ?? 0); i++)
            {
                double z = hits![i].Item1;
                if (z < minZMm || z > maxZMm) continue;
                if (best < 0 || z < hits[best].Item1) best = i;
            }
            return best < 0 ? Tuple.Create(-1, "none") : Tuple.Create(best, hits![best].Item2);
        }

        /// <summary>
        /// 各測站的上方底面高程（mm，null＝上方沒東西）合成一個牆頂目標。
        /// 回傳 (目標 mm 或 null, 狀態)：uniform／mixed／partial／noStructure。目標一律取命中的最高值。
        /// </summary>
        internal static Tuple<double?, string> ResolveWallTopTargetMm(List<double?> undersidesMm, double toleranceMm)
        {
            if (undersidesMm == null || undersidesMm.Count == 0)
                throw new ArgumentException("至少要有一個測站。");

            var hits = undersidesMm.Where(v => v.HasValue).Select(v => v!.Value).ToList();
            if (hits.Count == 0)
                return Tuple.Create<double?, string>(null, "noStructure");

            double max = hits.Max();
            string status = hits.Count < undersidesMm.Count ? "partial"
                          : max - hits.Min() > toleranceMm ? "mixed"
                          : "uniform";
            return Tuple.Create<double?, string>(max, status);
        }

        /// <summary>
        /// 牆頂目標 → (頂部約束樓層高程 或 null＝未連接, 偏移或未連接高度)。
        /// 有既有頂部約束就沿用；否則取「高程不高於目標」的最高樓層；都沒有就改成未連接高度。
        /// </summary>
        internal static Tuple<double?, double> PlanWallTop(double targetMm, double baseMm, double? currentTopLevelMm, List<double> levelElevationsMm)
        {
            if (!(targetMm > baseMm + 1.0))
                throw new ArgumentException($"牆頂目標 {targetMm:0.#} 不高於牆底 {baseMm:0.#}。");

            if (currentTopLevelMm.HasValue)
                return Tuple.Create<double?, double>(currentTopLevelMm.Value, targetMm - currentTopLevelMm.Value);

            var candidates = (levelElevationsMm ?? new List<double>()).Where(z => z <= targetMm + 1e-6).ToList();
            if (candidates.Count == 0)
                return Tuple.Create<double?, double>(null, targetMm - baseMm);

            double level = candidates.Max();
            return Tuple.Create<double?, double>(level, targetMm - level);
        }

        #endregion

        #region 指令

        private object AdjustWallTopsToStructure(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument?.Document ?? throw new InvalidOperationException("沒有開啟中的 Revit 文件。");
            View activeView = _uiApp.ActiveUIDocument.ActiveView;

            bool includeLinks = OptionalBool(parameters?["includeLinks"], true);
            bool dryRun = OptionalBool(parameters?["dryRun"], true);
            double clearanceMm = parameters?["clearanceMm"]?.Value<double>() ?? 0.0;
            double minHeightMm = parameters?["minHeightMm"]?.Value<double>() ?? 1500.0;
            double maxHeightMm = parameters?["maxHeightMm"]?.Value<double>() ?? 8000.0;
            double toleranceMm = parameters?["toleranceMm"]?.Value<double>() ?? 5.0;
            if (!(maxHeightMm > minHeightMm) || minHeightMm < 0)
                throw new ArgumentException("需要 0 ≤ minHeightMm < maxHeightMm。");

            // --- 要處理的牆 ---
            IEnumerable<Wall> walls;
            string scope;
            if (parameters?["wallIds"] is JArray wallIds && wallIds.Count > 0)
            {
                walls = wallIds.Select(t => doc.GetElement(t.Value<IdType>().ToElementId())).OfType<Wall>().ToList();
                scope = $"指定 {wallIds.Count} 道牆";
            }
            else if (parameters?["levelNames"] is JArray levelNames && levelNames.Count > 0)
            {
                var names = new HashSet<string>(levelNames.Select(t => t.ToString()), StringComparer.OrdinalIgnoreCase);
                walls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>()
                    .Where(w => doc.GetElement(w.LevelId) is Level lv && names.Contains(lv.Name)).ToList();
                scope = $"樓層 {string.Join("、", names)}";
            }
            else
            {
                walls = new FilteredElementCollector(doc, activeView.Id).OfClass(typeof(Wall)).Cast<Wall>().ToList();
                scope = $"目前視圖「{activeView.Name}」可見的牆";
            }

            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            var levelZsMm = levels.Select(l => l.Elevation * FeetToMm).ToList();

            View3D rayView = ReviewUtil.EnsureReviewView(doc, ReviewUtil.RayViewName,
                new[] { BuiltInCategory.OST_Floors, BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_StructuralColumns,
                        BuiltInCategory.OST_Columns, BuiltInCategory.OST_RvtLinks });
            var intersector = new ReferenceIntersector(
                new ElementMulticategoryFilter(new List<BuiltInCategory> { BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_Floors,
                                                                           BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns }),
                FindReferenceTarget.Face, rayView)
            { FindReferencesInRevitLinks = includeLinks };

            var rows = new List<WallTopRow>();
            foreach (Wall wall in walls)
                rows.Add(EvaluateWallTop(doc, wall, intersector, levels, levelZsMm, clearanceMm, minHeightMm, maxHeightMm, toleranceMm));

            var toWrite = rows.Where(r => r.Status == "adjust").ToList();
            var failures = new List<object>();
            if (!dryRun && toWrite.Count > 0)
            {
                using (Transaction trans = TransactionHelper.Begin(doc, "牆頂貼齊梁底／板底"))
                {
                    trans.Start();
                    try
                    {
                        foreach (var r in toWrite)
                        {
                            try { WriteWallTop(doc, r, levels); }
                            catch (Exception ex)
                            {
                                r.Status = "failed";
                                r.Note = ex.Message;
                                failures.Add(new { WallId = r.Wall.Id.GetIdValue(), Error = ex.Message });
                            }
                        }
                        TransactionHelper.CommitOrThrow(trans);
                    }
                    catch (Exception ex)
                    {
                        if (trans.GetStatus() == TransactionStatus.Started)
                            trans.RollBack();
                        throw new Exception($"牆頂調整失敗，已回滾：{ex.Message}", ex);
                    }
                }

                // 回讀實際牆頂
                foreach (var r in toWrite.Where(r => r.Status == "adjust"))
                {
                    double actual = WallTopMm(doc, r.Wall);
                    r.ActualTopMm = Math.Round(actual, 1);
                    if (Math.Abs(actual - r.TargetTopMm!.Value) > 1.0)
                    {
                        r.Status = "mismatch";
                        r.Note = $"寫入後牆頂 {actual:0.#} mm，與目標 {r.TargetTopMm:0.#} mm 不同。";
                    }
                    else r.Status = "adjusted";
                }
            }

            int Count(string s) => rows.Count(r => r.Status == s);
            return new
            {
                DryRun = dryRun,
                Scope = scope,
                IncludeLinks = includeLinks,
                ClearanceMm = clearanceMm,
                Summary = new
                {
                    Walls = rows.Count,
                    ToAdjust = dryRun ? Count("adjust") : Count("adjusted"),
                    AlreadyFitted = Count("alreadyFitted"),
                    MixedBeamAndSlab = rows.Count(r => r.Shape == "mixed" && r.TargetTopMm.HasValue),
                    PartialCoverage = rows.Count(r => r.Shape == "partial"),
                    NoStructureAbove = Count("noStructure"),
                    Skipped = Count("skipped"),
                    Failed = Count("failed") + Count("mismatch"),
                },
                Walls = rows.Select(r => new
                {
                    WallId = r.Wall.Id.GetIdValue(),
                    r.Level,
                    r.Status,
                    r.Shape,
                    BaseMm = r.BaseMm.HasValue ? Math.Round(r.BaseMm.Value, 1) : (double?)null,
                    CurrentTopMm = r.CurrentTopMm.HasValue ? Math.Round(r.CurrentTopMm.Value, 1) : (double?)null,
                    TargetTopMm = r.TargetTopMm.HasValue ? Math.Round(r.TargetTopMm.Value, 1) : (double?)null,
                    DeltaMm = r.TargetTopMm.HasValue && r.CurrentTopMm.HasValue ? Math.Round(r.TargetTopMm.Value - r.CurrentTopMm.Value, 1) : (double?)null,
                    r.TopLevel,
                    TopOffsetMm = r.TopOffsetMm.HasValue ? Math.Round(r.TopOffsetMm.Value, 1) : (double?)null,
                    r.ActualTopMm,
                    Hits = r.Hits,
                    r.Note,
                }).ToList(),
                Failures = failures,
                Next = dryRun
                    ? "確認 Walls 的 TargetTopMm 後以 dryRun=false 寫入；mixed 的牆寫入後可再跑 join_wall_tops 讓梁切牆。"
                    : "已寫入（單一交易，可一次復原）。梁板之後移動不會自動跟著，要重跑。",
            };
        }

        private sealed class WallTopRow
        {
            public Wall Wall = null!;
            public string Level = "";
            public string Status = "";
            public string Shape = "";
            public double? BaseMm, CurrentTopMm, TargetTopMm, TopOffsetMm, ActualTopMm;
            public string? TopLevel;
            public double? TopLevelZMm;
            public List<object> Hits = new List<object>();
            public string? Note;
        }

        private static WallTopRow EvaluateWallTop(Document doc, Wall wall, ReferenceIntersector intersector, List<Level> levels, List<double> levelZsMm,
                                                  double clearanceMm, double minHeightMm, double maxHeightMm, double toleranceMm)
        {
            var row = new WallTopRow { Wall = wall, Level = (doc.GetElement(wall.LevelId) as Level)?.Name ?? "" };

            if (wall.WallType?.Kind != WallKind.Basic) { row.Status = "skipped"; row.Note = $"非基本牆（{wall.WallType?.Kind}），不處理。"; return row; }
            if (wall.get_Parameter(BuiltInParameter.WALL_TOP_IS_ATTACHED)?.AsInteger() == 1) { row.Status = "skipped"; row.Note = "牆頂已附著（attach），不改。"; return row; }
            if (!(wall.Location is LocationCurve lc)) { row.Status = "skipped"; row.Note = "牆沒有位置線。"; return row; }

            double baseMm = WallBaseMm(doc, wall);
            row.BaseMm = baseMm;
            row.CurrentTopMm = WallTopMm(doc, wall);

            Curve curve = lc.Curve;
            double lengthMm = curve.Length * FeetToMm;
            double startZ = (baseMm + WallTopRayStartAboveBaseMm) / FeetToMm;
            double minZMm = baseMm + minHeightMm;
            double maxZMm = baseMm + maxHeightMm;

            var undersides = new List<double?>();
            int inColumn = 0;
            foreach (double t in WallTopStationFractions(Math.Max(lengthMm, 1.0)))
            {
                XYZ p = curve.Evaluate(t, true);
                var origin = new XYZ(p.X, p.Y, startZ);
                var found = intersector.Find(origin, XYZ.BasisZ)
                    .Select(h => new { Ctx = h, ZMm = (startZ + h.Proximity) * FeetToMm, Hit = HitElement(doc, h.GetReference()) })
                    .ToList();
                var pick = PickStationHit(found.Select(f => Tuple.Create(f.ZMm, StructureKind(f.Hit))).ToList(), minZMm, maxZMm);
                if (pick.Item1 < 0) { undersides.Add(null); continue; }

                var best = found[pick.Item1];
                bool isColumn = pick.Item2 == "column";
                if (isColumn) inColumn++;
                else undersides.Add(best.ZMm);

                Reference r = best.Ctx.GetReference();
                bool linked = r.LinkedElementId != ElementId.InvalidElementId;
                row.Hits.Add(new
                {
                    Station = Math.Round(t, 3),
                    // 柱：射線從柱內穿出的是柱頂，不是底面，另放 ColumnTopMm 免得被當成牆頂候選。
                    UndersideMm = isColumn ? (double?)null : Math.Round(best.ZMm, 1),
                    ColumnTopMm = isColumn ? Math.Round(best.ZMm, 1) : (double?)null,
                    Kind = pick.Item2,
                    ElementId = (linked ? r.LinkedElementId : r.ElementId).GetIdValue(),
                    Source = linked ? (doc.GetElement(r.ElementId) as RevitLinkInstance)?.Name ?? "連結" : "主模型",
                });
            }

            string columnNote = inColumn > 0 ? $"{inColumn} 個測站落在柱內（柱頂高程不是牆頂目標），已略過。" : "";
            if (undersides.Count == 0)
            {
                row.Status = "skipped";
                row.Shape = "column";
                row.Note = "每個測站都落在柱內，無法判斷牆頂。";
                return row;
            }

            var resolved = ResolveWallTopTargetMm(undersides, toleranceMm);
            row.Shape = resolved.Item2;
            if (!resolved.Item1.HasValue)
            {
                row.Status = "noStructure";
                row.Note = $"牆上方 {minHeightMm:0}～{maxHeightMm:0} mm 內沒有梁或樓板。";
                return row;
            }

            double target = resolved.Item1.Value - clearanceMm;
            row.TargetTopMm = target;
            if (row.Shape == "mixed")
                row.Note = "牆的一部分在梁下：牆頂取板底，梁那一段寫入後可跑 join_wall_tops 讓梁切牆。";
            else if (row.Shape == "partial")
                row.Note = "有測站上方沒有梁板（牆伸出樓板邊？），只依有命中的測站決定。";
            if (columnNote.Length > 0)
                row.Note = row.Note == null ? columnNote : row.Note + columnNote;

            if (row.CurrentTopMm.HasValue && Math.Abs(row.CurrentTopMm.Value - target) <= 1.0)
            {
                row.Status = "alreadyFitted";
                return row;
            }
            if (!(target > baseMm + 1.0))
            {
                row.Status = "skipped";
                row.Note = $"目標牆頂 {target:0.#} 不高於牆底 {baseMm:0.#}。";
                return row;
            }

            ElementId topId = wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE)?.AsElementId() ?? ElementId.InvalidElementId;
            Level? currentTop = topId != ElementId.InvalidElementId ? doc.GetElement(topId) as Level : null;
            var plan = PlanWallTop(target, baseMm, currentTop != null ? currentTop.Elevation * FeetToMm : (double?)null, levelZsMm);
            row.TopLevelZMm = plan.Item1;
            row.TopOffsetMm = plan.Item2;
            row.TopLevel = plan.Item1.HasValue
                ? (currentTop?.Name ?? levels.OrderBy(l => Math.Abs(l.Elevation * FeetToMm - plan.Item1.Value)).First().Name)
                : null;
            row.Status = "adjust";
            return row;
        }

        private static void WriteWallTop(Document doc, WallTopRow r, List<Level> levels)
        {
            Wall wall = r.Wall;
            if (r.TopLevelZMm.HasValue)
            {
                Level level = levels.First(l => l.Name == r.TopLevel);
                Parameter topType = wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE) ?? throw new InvalidOperationException("牆沒有頂部約束參數。");
                if (topType.AsElementId() != level.Id) topType.Set(level.Id);
                Parameter offset = wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET) ?? throw new InvalidOperationException("牆沒有頂部偏移參數。");
                offset.Set(r.TopOffsetMm!.Value / FeetToMm);
            }
            else
            {
                Parameter topType = wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE) ?? throw new InvalidOperationException("牆沒有頂部約束參數。");
                if (topType.AsElementId() != ElementId.InvalidElementId) topType.Set(ElementId.InvalidElementId);
                Parameter height = wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM) ?? throw new InvalidOperationException("牆沒有未連接高度參數。");
                height.Set(r.TopOffsetMm!.Value / FeetToMm);
            }
        }

        /// <summary>射線命中的元素（連結模型裡的就到連結文件取）。</summary>
        private static Element? HitElement(Document doc, Reference r)
        {
            if (r.LinkedElementId == ElementId.InvalidElementId) return doc.GetElement(r.ElementId);
            return (doc.GetElement(r.ElementId) as RevitLinkInstance)?.GetLinkDocument()?.GetElement(r.LinkedElementId);
        }

        /// <summary>命中元素的種類：beam／column／floor（交會器只收這幾類，其他一律當 floor）。</summary>
        private static string StructureKind(Element? hit)
        {
            IdType cat = hit?.Category?.Id.GetIdValue() ?? (IdType)0;
            if (cat == (IdType)BuiltInCategory.OST_StructuralFraming) return "beam";
            if (cat == (IdType)BuiltInCategory.OST_StructuralColumns || cat == (IdType)BuiltInCategory.OST_Columns) return "column";
            return "floor";
        }

        private static double WallBaseMm(Document doc, Wall wall)
        {
            double levelZ = (doc.GetElement(wall.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT)?.AsElementId() ?? wall.LevelId) as Level)?.Elevation ?? 0.0;
            double offset = wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.AsDouble() ?? 0.0;
            return (levelZ + offset) * FeetToMm;
        }

        private static double WallTopMm(Document doc, Wall wall)
        {
            ElementId topId = wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE)?.AsElementId() ?? ElementId.InvalidElementId;
            if (topId != ElementId.InvalidElementId && doc.GetElement(topId) is Level top)
                return (top.Elevation + (wall.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET)?.AsDouble() ?? 0.0)) * FeetToMm;
            return WallBaseMm(doc, wall) + (wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)?.AsDouble() ?? 0.0) * FeetToMm;
        }

        #endregion
    }
}
