using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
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
    /// 面積計算檢核（唯讀）：面積平面上的每個 Area 自動切塊、列式、對帳，並核對既有計算式參數。
    /// 方法定義於 domain/permit-floor-area-formula.md 第 10 節；切塊與列式的純運算在 AreaDecomposer.cs。
    ///
    /// 本檔不開 Transaction。切塊只存在於回傳值，不會畫進模型。
    /// </summary>
    public partial class CommandExecutor
    {
        /// <summary>Revit 回報面積與邊界圍出面積的容許差（m²）。兩者都未取位，差異不該來自捨入。</summary>
        private const double AreaBoundaryToleranceM2 = 0.01;

        private object CheckAreaCalculation(JObject parameters)
        {
            AreaCalculationRequest request = ReadAreaCalculationRequest(parameters);
            List<Area> targets = request.Targets, hidden = request.Hidden;
            int lengthDecimals = request.LengthDecimals;
            bool includePieces = parameters["includePieces"]?.Value<bool?>() ?? false;
            List<string> groupBy = ReadNameArray(parameters, "groupByParameters");
            foreach (string name in groupBy)
                if (targets.All(a => a.LookupParameter(name) == null))
                    throw new Exception($"所有 Area 都沒有名為「{name}」的參數，請確認名稱。");

            // 1. 逐一切塊、列式、對帳
            var results = new List<object>();
            var problemAreas = new List<object>();
            var groups = new Dictionary<string, AreaGroupTotal>();
            decimal total = 0;
            double revitTotal = 0;
            int pieceCount = 0, calculated = 0, failed = 0;
            foreach (Area area in targets)
            {
                AreaCheckOutcome outcome = request.Check(area);
                revitTotal += outcome.RevitAreaM2;
                if (outcome.Formula != null)
                {
                    calculated++;
                    pieceCount += outcome.Pieces.Count;
                    total += outcome.Formula.TotalM2;
                }
                string key = string.Join(" / ", groupBy.Select(n => AreaParameterText(area, n)));
                AreaGroupTotal group;
                if (!groups.TryGetValue(key, out group)) groups[key] = group = new AreaGroupTotal();
                group.Count++;
                group.RevitAreaM2 += outcome.RevitAreaM2;
                if (outcome.Formula != null) group.FormulaTotalM2 += outcome.Formula.TotalM2;
                else group.Missing++;

                IdType id = area.Id.GetIdValue();
                results.Add(new
                {
                    ElementId = id,
                    Number = area.Number,
                    Name = outcome.Name,
                    Group = groupBy.Count > 0 ? key : null,
                    Formula = outcome.Formula?.Text,
                    PieceCount = outcome.Pieces.Count,
                    FormulaAreaM2 = outcome.Formula?.TotalM2,
                    RevitAreaM2 = Math.Round(outcome.RevitAreaM2, 4),
                    DeltaM2 = outcome.Formula == null ? (double?)null : Math.Round((double)outcome.Formula.TotalM2 - outcome.RevitAreaM2, 4),
                    RoundingAllowanceM2 = outcome.Formula == null ? (decimal?)null : Math.Round(outcome.Formula.RoundingAllowanceM2, 4),
                    MaxSnapMm = outcome.MaxSnapMm > 0.001 ? Math.Round(outcome.MaxSnapMm, 3) : (double?)null,
                    Passed = outcome.Errors.Count == 0,
                    Pieces = includePieces
                        ? outcome.Pieces.Select((p, i) => new
                        {
                            Index = i + 1,
                            p.Shape,
                            Subtract = p.Subtract ? true : (bool?)null,
                            AngleDeg = p.IsSegment ? Math.Round(p.AngleDeg, 6) : (double?)null,
                            DimensionsM = p.DimensionsMm.Select(d => AreaDecomposer.RoundLengthM(d, lengthDecimals)).ToArray(),
                            AreaM2 = outcome.Formula.TermsM2[i],
                            VerticesMm = p.Vertices.Select(v => new[] { Math.Round(v[0], 2), Math.Round(v[1], 2) }).ToArray()
                        }).ToArray()
                        : null
                });
                if (outcome.Errors.Count > 0) failed++;
                if (outcome.Errors.Count > 0 || outcome.Warnings.Count > 0)
                    problemAreas.Add(new { ElementId = id, Name = outcome.Name, Errors = outcome.Errors, Warnings = outcome.Warnings });
            }

            // 2. 既有計算式
            List<ExistingFormulaCheck> existing = request.FormulaParameter == null ? null : CheckExistingFormulas(request);
            int badFormulas = existing == null ? 0 : existing.Count(e => e.Status != "current");

            // 3. 彙整
            Func<Area, object> brief = a => new { ElementId = a.Id.GetIdValue(), a.Number, Name = AreaDisplayName(a) };

            bool complete = request.WholeView && hidden.Count == 0;
            bool passed = failed == 0 && complete && badFormulas == 0;
            string message = $"檢核 {targets.Count} 個 Area：{calculated} 個完成列式（共 {pieceCount} 塊），{failed} 個有錯誤。"
                             + (existing != null ? $"既有計算式 {existing.Count} 條，{badFormulas} 條需要更新或確認。" : "")
                             + (calculated < targets.Count ? "合計不含未能列式的 Area。" : "")
                             + (hidden.Count > 0 ? $"同樓層另有 {hidden.Count} 個 Area 不在此視圖中。" : "")
                             + (!request.WholeView ? "只檢核指定的 Area，不代表整層通過。" : "")
                             + "未修改模型。";

            return new
            {
                Passed = passed,
                Message = message,
                ViewId = request.View.Id.GetIdValue(),
                ViewName = request.View.Name,
                AreaScheme = request.AreaPlan.AreaScheme?.Name,
                Level = request.AreaPlan.GenLevel?.Name,
                AreaCount = targets.Count,
                CalculatedCount = calculated,
                FailedCount = failed,
                TotalIsComplete = calculated == targets.Count && complete,
                FormulaTotalM2 = total,
                RevitTotalM2 = Math.Round(revitTotal, 4),
                Rule = $"邊長取 {lengthDecimals} 位、每塊面積取 {request.AreaDecimals} 位後加總（四捨五入）",
                CutStyle = request.CutStyle,
                ExistingFormulaSummary = existing?.GroupBy(e => e.Status).ToDictionary(g => g.Key, g => g.Count()),
                ExistingFormulas = existing,
                Groups = groupBy.Count == 0 ? null : groups.Select(g => new
                {
                    Group = g.Key,
                    g.Value.Count,
                    g.Value.FormulaTotalM2,
                    RevitAreaM2 = Math.Round(g.Value.RevitAreaM2, 4),
                    MissingFormulaCount = g.Value.Missing
                }).ToList(),
                Problems = problemAreas,
                NotInView = hidden.Select(brief).ToList(),
                UnplacedInSchemeCount = request.Unplaced.Count,
                UnplacedInScheme = request.Unplaced.Take(5).Select(brief).ToList(),
                Areas = results
            };
        }

        private AreaCalculationRequest ReadAreaCalculationRequest(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            IdType? viewIdParam = parameters["viewId"]?.Value<IdType?>();
            View view = viewIdParam.HasValue ? doc.GetElement(viewIdParam.Value.ToElementId()) as View : doc.ActiveView;
            if (view == null)
                throw new Exception(viewIdParam.HasValue ? $"找不到視圖 ID: {viewIdParam.Value}" : "取不到作用中的視圖。");
            ViewPlan areaPlan = view as ViewPlan;
            if (areaPlan == null || view.ViewType != ViewType.AreaPlan)
                throw new Exception($"面積計算檢核只能用在面積平面（Area Plan），「{view.Name}」是 {view.ViewType}。");
            // 隔離中的視圖會讓收集器漏掉 Area 與標籤：結果不是「沒有 Area」就是只算到一部分
            if (view.IsTemporaryHideIsolateActive())
                throw new Exception($"視圖「{view.Name}」正在暫時隱藏/隔離，看不到全部的 Area。請先按視圖控制列的眼鏡圖示，選「重置暫時隱藏/隔離」（快捷鍵 HR），再執行一次。");

            int lengthDecimals = parameters["lengthDecimals"]?.Value<int?>() ?? 3;
            int areaDecimals = parameters["areaDecimals"]?.Value<int?>() ?? 2;
            double snapToleranceMm = parameters["snapToleranceMm"]?.Value<double?>() ?? 1.0;
            double narrowPieceMm = parameters["narrowPieceMm"]?.Value<double?>() ?? 50.0;
            string formulaParameter = parameters["formulaParameter"]?.Value<string>();
            string cutStyle = (parameters["cutStyle"]?.Value<string>() ?? "horizontal").Trim().ToLowerInvariant();
            if (cutStyle != "horizontal" && cutStyle != "vertical" && cutStyle != "trapezoid" && cutStyle != "fewest")
                throw new Exception($"cutStyle 只接受 horizontal / vertical / trapezoid / fewest，收到 '{cutStyle}'。");
            if (lengthDecimals < 0 || lengthDecimals > 6 || areaDecimals < 0 || areaDecimals > 6)
                throw new Exception("lengthDecimals 與 areaDecimals 必須介於 0 到 6。");
            if (snapToleranceMm < 0 || snapToleranceMm > 5)
                throw new Exception("snapToleranceMm 必須介於 0 到 5：更大的值會改變實際面積，應該回去修正邊界線。");

            List<string> formulaScope = ReadNameArray(parameters, "formulaScopeParameters");
            if (formulaScope.Count > 0 && string.IsNullOrWhiteSpace(formulaParameter))
                throw new Exception("給了 formulaScopeParameters 就必須同時指定 formulaParameter。");

            var boundaryOptions = new SpatialElementBoundaryOptions
            {
                SpatialElementBoundaryLocation = ParseBoundaryLocation(parameters["boundaryLocation"]?.Value<string>())
            };

            // 收集：檢核範圍是這個視圖看得到的 Area；同一面積計畫、同一樓層卻不在視圖裡的另外列出
            ElementId schemeId = areaPlan.AreaScheme?.Id ?? ElementId.InvalidElementId;
            ElementId levelId = areaPlan.GenLevel?.Id ?? ElementId.InvalidElementId;
            List<Area> inView = new FilteredElementCollector(doc, view.Id)
                .OfCategory(BuiltInCategory.OST_Areas).WhereElementIsNotElementType().OfType<Area>().ToList();
            List<Area> inScheme = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_Areas).WhereElementIsNotElementType().OfType<Area>()
                .Where(a => a.AreaScheme != null && a.AreaScheme.Id == schemeId).ToList();

            List<IdType> requestedIds = ReadIdArray(parameters, "areaIds");
            List<Area> targets = inView;
            if (requestedIds != null)
            {
                targets = new List<Area>();
                foreach (IdType id in requestedIds)
                {
                    Area area = inView.FirstOrDefault(a => a.Id.GetIdValue() == id);
                    if (area == null) throw new Exception($"ElementId {id} 不是視圖「{view.Name}」中的 Area。");
                    targets.Add(area);
                }
            }
            if (targets.Count == 0)
                throw new Exception($"視圖「{view.Name}」中沒有 Area，沒有東西可以檢核。");

            foreach (string name in formulaScope.Concat(string.IsNullOrWhiteSpace(formulaParameter) ? new string[0] : new[] { formulaParameter }))
                if (targets.All(a => a.LookupParameter(name) == null))
                    throw new Exception($"所有 Area 都沒有名為「{name}」的參數，請確認名稱。");

            if (requestedIds == null) targets = OrderAreasForReading(targets);

            // 沒進入檢核的 Area 一律列出，避免「沒看到」被當成「沒問題」
            var visible = new HashSet<IdType>(inView.Select(a => a.Id.GetIdValue()));
            List<Area> unplaced = inScheme.Where(a => a.Location == null).ToList();
            List<Area> hidden = inScheme
                .Where(a => a.Location != null && a.LevelId == levelId && !visible.Contains(a.Id.GetIdValue())).ToList();

            var outcomes = new Dictionary<IdType, AreaCheckOutcome>();
            Func<Area, AreaCheckOutcome> check = a =>
            {
                AreaCheckOutcome known;
                if (!outcomes.TryGetValue(a.Id.GetIdValue(), out known))
                    outcomes[a.Id.GetIdValue()] = known =
                        CheckOneArea(a, boundaryOptions, snapToleranceMm, narrowPieceMm, lengthDecimals, areaDecimals, cutStyle);
                return known;
            };

            return new AreaCalculationRequest
            {
                Doc = doc,
                View = view,
                AreaPlan = areaPlan,
                FormulaParameter = string.IsNullOrWhiteSpace(formulaParameter) ? null : formulaParameter,
                FormulaScope = formulaScope,
                CutStyle = cutStyle,
                LengthDecimals = lengthDecimals,
                AreaDecimals = areaDecimals,
                BoundaryOptions = boundaryOptions,
                WholeView = requestedIds == null,
                InView = inView,
                Targets = targets,
                Hidden = hidden,
                Unplaced = unplaced,
                Check = check
            };
        }

        /// <summary>
        /// 既有計算式：同一條算式可能涵蓋多個 Area（例如一戶的所有陽台合寫），以涵蓋範圍為單位核對。
        /// 範圍內的 Area 一律從整張視圖收齊；只拿 areaIds 指定的去比，少掉的部分會被誤判成過期。
        /// </summary>
        private static List<ExistingFormulaCheck> CheckExistingFormulas(AreaCalculationRequest request)
        {
            ILookup<string, Area> scopes = request.InView.ToLookup(request.ScopeOf);
            return request.Targets.Select(request.ScopeOf).Distinct()
                .Select(scope => CheckExistingFormula(scopes[scope].ToList(), request.Check, request.FormulaParameter,
                    request.FormulaScope.Count == 0 ? AreaDisplayName(scopes[scope].First()) : scope,
                    request.BoundaryOptions, request.LengthDecimals, request.AreaDecimals))
                .ToList();
        }

        /// <summary>檢核與寫回共用的輸入：設定值、收集到的 Area，以及每個 Area 只算一次的檢核。</summary>
        private sealed class AreaCalculationRequest
        {
            public Document Doc;
            public View View;
            public ViewPlan AreaPlan;
            public string FormulaParameter, CutStyle;
            public List<string> FormulaScope;
            public int LengthDecimals, AreaDecimals;
            public SpatialElementBoundaryOptions BoundaryOptions;
            /// <summary>false＝使用者只指定了部分 Area。</summary>
            public bool WholeView;
            /// <summary>Hidden＝同面積計畫、同樓層，卻不在視圖中。</summary>
            public List<Area> InView, Targets, Hidden, Unplaced;
            public Func<Area, AreaCheckOutcome> Check;

            public string ScopeOf(Area area) => FormulaScope.Count == 0
                ? area.Id.GetIdValue().ToString()
                : string.Join(" / ", FormulaScope.Select(n => AreaParameterText(area, n)));
        }

        private sealed class AreaGroupTotal
        {
            public int Count, Missing;
            public decimal FormulaTotalM2;
            public double RevitAreaM2;
        }

        private sealed class AreaCheckOutcome
        {
            public string Name;
            public double RevitAreaM2, MaxSnapMm;
            public List<AreaDecomposer.Piece> Pieces = new List<AreaDecomposer.Piece>();
            public AreaDecomposer.FormulaResult Formula;
            public List<string> Errors = new List<string>(), Warnings = new List<string>();
        }

        /// <summary>一條既有計算式的核對結果。欄位名稱直接成為回傳 JSON 的鍵。</summary>
        private sealed class ExistingFormulaCheck
        {
            public string Scope, Status, Detail, ExistingFormula;
            public List<IdType> AreaIds;
            public decimal? StatedM2;
            public double RevitAreaM2;
            public double? DeltaM2;
            /// <summary>算式中有、但目前圖上量不到的長度（m）。</summary>
            public List<decimal> LengthsNotOnPlan;
            /// <summary>依目前邊界重新列出的整條算式；範圍內有 Area 無法列式時為 null。</summary>
            public string ProposedFormula;
        }

        private static List<string> ReadNameArray(JObject parameters, string key)
        {
            JToken token = parameters[key];
            if (token == null || token.Type == JTokenType.Null) return new List<string>();
            if (token.Type != JTokenType.Array) throw new Exception($"{key} 必須是參數名稱的陣列。");
            return token.Values<string>().ToList();
        }

        private static AreaCheckOutcome CheckOneArea(Area area, SpatialElementBoundaryOptions options, double snapMm, double narrowPieceMm,
            int lengthDecimals, int areaDecimals, string cutStyle)
        {
            var outcome = new AreaCheckOutcome
            {
                Name = AreaDisplayName(area),
                RevitAreaM2 = area.Area * FeetToMm * FeetToMm / 1e6
            };

            AreaDecomposer.Boundary boundary = ReadAreaBoundary(area, options, outcome.Errors);
            if (boundary == null) return outcome;

            double boundaryM2 = boundary.NetAreaM2;
            if (Math.Abs(boundaryM2 - outcome.RevitAreaM2) > AreaBoundaryToleranceM2)
                outcome.Errors.Add($"邊界圍出 {boundaryM2:F4} m²，與 Revit 面積 {outcome.RevitAreaM2:F4} m² 不符；請檢查 boundaryLocation 或面積規則。");

            AreaDecomposer.Decomposition split = AreaDecomposer.Decompose(boundary, snapMm, cutStyle);
            if (split.Error != null)
            {
                outcome.Errors.Add(split.Error);
                return outcome;
            }
            outcome.Pieces = split.Pieces;
            outcome.MaxSnapMm = split.MaxSnapMm;
            outcome.Formula = AreaDecomposer.BuildFormula(split.Pieces, lengthDecimals, areaDecimals);

            // 列式合計與 Revit 面積只允許「捨入」與「座標整理」兩種來源的差異，兩者的上限都算得出來
            double allowance = (double)outcome.Formula.RoundingAllowanceM2 + boundary.LengthMm * split.MaxSnapMm / 1e6;
            double delta = Math.Abs((double)outcome.Formula.TotalM2 - outcome.RevitAreaM2);
            if (delta > allowance)
                outcome.Errors.Add($"列式合計 {outcome.Formula.TotalM2} m² 與 Revit 面積相差 {delta:F4} m²，超過捨入可解釋的 {allowance:F4} m²。");

            double? narrowest = AreaDecomposer.NarrowestMm(split.Pieces);
            if (narrowest < narrowPieceMm)
                outcome.Warnings.Add($"有寬度僅 {narrowest:F1} mm 的{(cutStyle == "trapezoid" ? "窄塊或斜邊" : "窄塊")}，可能是邊界線沒對齊。");
            return outcome;
        }

        private static ExistingFormulaCheck CheckExistingFormula(List<Area> areas, Func<Area, AreaCheckOutcome> check, string parameterName,
            string scope, SpatialElementBoundaryOptions options, int lengthDecimals, int areaDecimals)
        {
            List<AreaCheckOutcome> outcomes = areas.Select(check).ToList();
            List<string> texts = areas.Select(a => a.LookupParameter(parameterName)?.AsString()?.Trim() ?? "").Distinct().ToList();
            var result = new ExistingFormulaCheck
            {
                Scope = scope,
                AreaIds = areas.Select(a => a.Id.GetIdValue()).ToList(),
                ExistingFormula = string.Join(" | ", texts),
                RevitAreaM2 = Math.Round(outcomes.Sum(o => o.RevitAreaM2), 4)
            };
            if (outcomes.All(o => o.Formula != null))
                result.ProposedFormula = AreaDecomposer.BuildFormula(outcomes.SelectMany(o => o.Pieces), lengthDecimals, areaDecimals).Text;

            if (texts.Count > 1)
            {
                result.Status = "conflicting";
                result.Detail = "同一範圍內的 Area 寫了不同的計算式。";
                return result;
            }
            AreaDecomposer.ParsedFormula parsed = AreaDecomposer.ParseFormula(texts[0], lengthDecimals, areaDecimals);
            if (parsed.Status != "ok")
            {
                result.Status = parsed.Status;
                result.Detail = parsed.Status == "empty" ? "計算式是空的。" : "計算式格式無法解析，未核對。";
                return result;
            }
            result.StatedM2 = parsed.StatedTotalM2;
            result.DeltaM2 = Math.Round((double)parsed.StatedTotalM2 - result.RevitAreaM2, 4);
            if (parsed.StatedTotalM2 != parsed.RecomputedTotalM2)
            {
                result.Status = "inconsistent";
                result.Detail = $"各項重算為 {parsed.RecomputedTotalM2}，與它寫的合計不同。";
                return result;
            }

            // 合計相符不代表尺寸相符：長度改了幾公分，合計可能仍在捨入範圍內
            var measurable = new List<double>();
            bool allBoundariesRead = true;
            foreach (Area area in areas)
            {
                AreaDecomposer.Boundary boundary = ReadAreaBoundary(area, options, new List<string>());
                if (boundary == null) allBoundariesRead = false;
                else measurable.AddRange(AreaDecomposer.MeasurableLengths(boundary.Chords));
            }
            measurable.AddRange(outcomes.SelectMany(o => o.Pieces).SelectMany(p => p.DimensionsMm));
            if (allBoundariesRead)
                result.LengthsNotOnPlan = AreaDecomposer.UnmeasurableLengths(parsed.LengthsM, measurable, lengthDecimals);

            if (Math.Abs((double)parsed.StatedTotalM2 - outcomes.Sum(o => o.RevitAreaM2)) > (double)parsed.RoundingAllowanceM2)
            {
                result.Status = "stale";
                result.Detail = "合計與目前 Revit 面積不符：可能已過期，或這條算式原本是多個 Area 合寫。";
            }
            else if (!allBoundariesRead)
            {
                result.Status = "unverified";
                result.Detail = "合計相符，但有 Area 讀不到邊界，尺寸未核對。";
            }
            else if (result.LengthsNotOnPlan.Count > 0)
            {
                result.Status = "lengths-changed";
                result.Detail = "合計相符，但有長度在目前圖上量不到。";
            }
            else
            {
                result.Status = "current";
            }
            return result;
        }

        /// <summary>讀出所有邊界環（mm）。取不到、未封閉或含圓弧以外的曲線時記錄原因並回傳 null。</summary>
        private static AreaDecomposer.Boundary ReadAreaBoundary(Area area, SpatialElementBoundaryOptions options, List<string> errors)
        {
            IList<IList<BoundarySegment>> segments = area.GetBoundarySegments(options);
            if (area.Area <= 0 || segments == null || segments.Count == 0)
            {
                errors.Add("區域未封閉、重複放置或取不到邊界線。");
                return null;
            }
            Func<XYZ, double[]> mm = p => new[] { p.X * FeetToMm, p.Y * FeetToMm };
            var boundary = new AreaDecomposer.Boundary();
            foreach (IList<BoundarySegment> loop in segments)
            {
                var edges = new List<AreaDecomposer.Edge>();
                foreach (BoundarySegment segment in loop)
                {
                    Curve curve = segment.GetCurve();
                    Arc arc = curve as Arc;
                    if (arc != null)
                    {
                        // Normal 朝下的弧在平面上是順時針
                        double sweep = (arc.IsBound ? arc.Length / arc.Radius : 2 * Math.PI) * (arc.Normal.Z < 0 ? -1 : 1);
                        double[] start = mm(arc.IsBound ? arc.GetEndPoint(0) : arc.Center + arc.XDirection * arc.Radius);
                        edges.Add(new AreaDecomposer.Edge { Start = start, End = arc.IsBound ? mm(arc.GetEndPoint(1)) : start, Center = mm(arc.Center), Sweep = sweep });
                    }
                    else if (curve is Line)
                    {
                        edges.Add(new AreaDecomposer.Edge { Start = mm(curve.GetEndPoint(0)), End = mm(curve.GetEndPoint(1)) });
                    }
                    else
                    {
                        errors.Add("邊界含橢圓或雲形線，只支援直線與圓弧，需人工處理。");
                        return null;
                    }
                }
                boundary.Loops.Add(edges);
            }
            return boundary.Normalized();
        }

        /// <summary>由上到下、由左到右；取不到位置的排最後，不丟掉。</summary>
        private static List<Area> OrderAreasForReading(List<Area> areas)
        {
            var points = new List<RoomOrderPoint>();
            var byId = new Dictionary<string, Area>();
            var withoutPosition = new List<Area>();
            foreach (Area area in areas)
            {
                double x, y;
                if (!TryGetSpatialCenterMm(area, out x, out y)) { withoutPosition.Add(area); continue; }
                string key = area.Id.GetIdValue().ToString();
                byId[key] = area;
                points.Add(new RoomOrderPoint { Id = key, X = x, Y = y });
            }
            return OrderRoomsTopDownLeftRight(points, 3000).Select(p => byId[p.Id]).Concat(withoutPosition).ToList();
        }

        private static string AreaDisplayName(Area area) =>
            area.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? ((Element)area).Name;

        private const string BlankParameterText = "（空白）";

        private static string AreaParameterText(Area area, string name)
        {
            Parameter parameter = area.LookupParameter(name);
            string text = parameter == null ? null
                : parameter.StorageType == StorageType.String ? parameter.AsString() : parameter.AsValueString();
            return string.IsNullOrWhiteSpace(text) ? BlankParameterText : text;
        }
    }
}
