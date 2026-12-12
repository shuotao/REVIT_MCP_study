using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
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
    /// 把計算式的切塊畫到面積平面上：Area 內部的切線（詳圖線）與每一塊的編號（文字），編號等於計算式的第幾項。
    /// 只會更換本工具自己畫的元素（以 Extensible Storage 標記），不碰手畫的詳圖。
    /// 方法定義於 domain/permit-floor-area-formula.md 第 10.7 節；幾何與擺放的純運算在 AreaPieceLayout.cs。
    /// </summary>
    public partial class CommandExecutor
    {
        private const string AreaPieceLineStyle = "面積切塊線";
        private const string AreaPieceTextType = "面積切塊編號";
        private const double AreaPieceTextSizeMm = 2.0;
        private const double AreaPieceLeaderOffsetMm = 0.5;
        /// <summary>切塊的短邊達文字高度的幾倍，別塊的引線編號才可以放進來。</summary>
        private const double AreaPieceRoomyHeights = 8.0;
        // 固定 GUID：Schema 一旦寫進模型就不能改定義，要改欄位必須換新的 GUID
        private static readonly Guid AreaPieceSchemaGuid = new Guid("b61f3f0c-8f0e-4c8b-9d0a-5a3d7c1e2f46");

        /// <summary>
        /// 尺寸文字的概略範圍（mm）。尺寸元素的外框包含整條尺寸線，拿來避讓會把整張圖佔滿，所以只取文字。
        /// </summary>
        private static List<AreaPieceLayout.Box> DimensionTextBoxes(Document doc, View view)
        {
            var boxes = new List<AreaPieceLayout.Box>();
            Action<XYZ, string, Line, double> add = (at, text, line, height) =>
            {
                if (at == null || string.IsNullOrEmpty(text) || line == null) return;
                // TextPosition 是文字的拖曳點，不保證在正中央，垂直方向留寬一點
                double width = height * (0.7 * text.Length + 0.6), depth = height * 2.4;
                double cos = Math.Abs(line.Direction.X), sin = Math.Abs(line.Direction.Y);
                boxes.Add(AreaPieceLayout.Box.Around(at.X * FeetToMm, at.Y * FeetToMm, width * cos + depth * sin, width * sin + depth * cos));
            };
            foreach (Dimension d in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Dimension)).Cast<Dimension>())
            {
                try
                {
                    double? size = d.DimensionType?.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() * FeetToMm;
                    double height = (size ?? AreaPieceTextSizeMm) * Math.Max(view.Scale, 1);
                    var line = d.Curve as Line;
                    if (d.NumberOfSegments > 1)
                        foreach (DimensionSegment s in d.Segments) add(s.TextPosition, s.ValueString, line, height);
                    else add(d.TextPosition, d.ValueString, line, height);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // 有些尺寸（例如標高點）沒有文字位置；少避開一個文字不影響計算
                }
            }
            return boxes;
        }

        private object UpdateAreaCutLines(JObject parameters)
        {
            bool dryRun = parameters["dryRun"]?.Value<bool?>() ?? true;
            bool includeGeometry = parameters["includeGeometry"]?.Value<bool?>() ?? false;
            bool overwriteUnrecognized = parameters["overwriteUnrecognized"]?.Value<bool?>() ?? false;
            bool updateFormulas = parameters["updateFormulas"]?.Value<bool?>() ?? false;
            bool redrawAll = parameters["redrawAll"]?.Value<bool?>() ?? false;
            bool dimensions = parameters["dimensions"]?.Value<bool?>() ?? false;
            // 數字怎麼標：text＝純數字文字貼在邊旁（預設，畫面最乾淨）；dimension＝Revit 尺寸（值跟著模型、可讀回稽核）
            string dimensionStyle = (parameters["dimensionStyle"]?.Value<string>() ?? "text").Trim().ToLowerInvariant();
            if (dimensionStyle != "text" && dimensionStyle != "dimension" && dimensionStyle != "component") throw new Exception("dimensionStyle 只能是 text、dimension 或 component。");
            bool textNumbers = dimensions && dimensionStyle != "dimension"; // 不建 Revit 尺寸，數字用文字或族群元件
            bool componentNumbers = dimensions && dimensionStyle == "component";
            string expectedPlanId = parameters["planId"]?.Value<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(parameters["formulaParameter"]?.Value<string>()))
                throw new Exception("必須指定 formulaParameter（存放計算式的 Area 文字參數）：圖上的編號要對應它的第幾項。");
            if (!dryRun && string.IsNullOrEmpty(expectedPlanId))
                throw new Exception("dryRun=false 時必須帶 planId：先以 dryRun=true 預覽，確認後把回傳的 PlanId 帶回來。");

            AreaCalculationRequest request = ReadAreaCalculationRequest(parameters);
            Document doc = request.Doc;
            View view = request.View;
            if (request.AreaPlan.GenLevel == null) throw new Exception($"視圖「{view.Name}」沒有所屬樓層，無法決定放置高度。");
            string numberParameter = parameters["numberParameter"]?.Value<string>()?.Trim();
            if (numberParameter == "") numberParameter = null;
            if (numberParameter == request.FormulaParameter)
                throw new Exception("numberParameter 不能和 formulaParameter 是同一個參數。");
            string totalParameter = parameters["totalParameter"]?.Value<string>()?.Trim();
            if (totalParameter == "") totalParameter = null;
            if (totalParameter != null && !updateFormulas)
                throw new Exception("totalParameter 只在 updateFormulas=true 時有作用：數值合計必須和計算式一起更新。");
            if (totalParameter != null && (totalParameter == request.FormulaParameter || totalParameter == numberParameter))
                throw new Exception("totalParameter 不能和 formulaParameter 或 numberParameter 是同一個參數。");
            foreach (string name in new[] { numberParameter, totalParameter }.Where(n => n != null))
                if (request.Targets.All(a => a.LookupParameter(name) == null))
                    throw new Exception($"所有 Area 都沒有名為「{name}」的參數，請確認名稱。");

            string lineStyleName = parameters["lineStyleName"]?.Value<string>()?.Trim();
            string textTypeName = parameters["textTypeName"]?.Value<string>()?.Trim();
            bool customLine = !string.IsNullOrEmpty(lineStyleName), customText = !string.IsNullOrEmpty(textTypeName);
            if (!customLine) lineStyleName = AreaPieceLineStyle;
            if (!customText) textTypeName = AreaPieceTextType;
            Category lineStyle = FindLineStyle(doc, lineStyleName);
            if (customLine && lineStyle == null)
                throw new Exception($"找不到線型「{lineStyleName}」。省略 lineStyleName 會自動建立「{AreaPieceLineStyle}」。");
            TextNoteType textType = customText ? ResolveTextNoteType(doc, textTypeName) : FindTextNoteType(doc, textTypeName);
            FamilySymbol componentAbove = null, componentBelow = null;
            string componentFallbackNote = null;
            if (componentNumbers)
            {
                string cFamily = parameters["componentFamily"]?.Value<string>()?.Trim(), cAbove = parameters["componentType"]?.Value<string>()?.Trim(),
                       cBelow = parameters["componentTypeBelow"]?.Value<string>()?.Trim();
                try
                {
                    componentAbove = FindDetailComponentSymbol(doc, string.IsNullOrEmpty(cFamily) ? AreaComponentFamily : cFamily, string.IsNullOrEmpty(cAbove) ? AreaComponentTypeAbove : cAbove);
                    componentBelow = FindDetailComponentSymbol(doc, string.IsNullOrEmpty(cFamily) ? AreaComponentFamily : cFamily, string.IsNullOrEmpty(cBelow) ? AreaComponentTypeBelow : cBelow);
                }
                catch (Exception ex)
                {
                    // 沒有可用的族群就退回純文字數字，不中斷整個流程
                    componentAbove = componentBelow = null;
                    componentNumbers = false;
                    dimensionStyle = "text";
                    componentFallbackNote = "dimensionStyle=component 無法使用，已改用 text：" + ex.Message;
                }
            }

            // 1. 圖上現有的：從整個文件找，不用視圖收集器。類別被隱藏時視圖收集器會漏掉，接著就重複畫一份
            ILookup<string, AreaPieceElement> drawn = ReadDrawnAreaPieces(doc, view.Id);

            // 2. 逐條計算式決定
            double tolerance = Math.Max(parameters["snapToleranceMm"]?.Value<double?>() ?? 1.0, 1.0) + 0.5;
            var redraw = new List<AreaPieceDrawing>();
            var planLines = new List<AreaPieceLayout.Segment>();
            var writes = new List<AreaParameterWrite>();
            var items = new List<object>();
            var counts = new Dictionary<string, int>();
            var formulaWrites = new List<AreaParameterWrite>();
            // 字母依整張視圖編，與這次處理哪些 Area 無關；共用的弓形由第一個處理到的 Area 標，另一個只在算式裡引用
            Dictionary<AreaDecomposer.Piece, string> letters = AreaPieceLayout.SegmentLetters(request.InView.SelectMany(a => request.Check(a).Pieces), request.LengthDecimals);
            var labelled = new HashSet<string>();
            var seenDimensions = new List<AreaDimensionPlan.SeenDimension>(); // 共用的弧／邊只標一次
            var dimensionNotes = new List<string>();
            foreach (AreaFormulaDecision decision in DecideAreaFormulas(request, totalParameter, overwriteUnrecognized, true))
            {
                ExistingFormulaCheck formula = decision.Formula;
                List<Area> areas = decision.Areas;
                List<string> reasons = decision.Reasons;
                if (!updateFormulas && formula.ProposedFormula != null
                    && !AreaDecomposer.SameTerms(formula.ExistingFormula, formula.ProposedFormula, request.LengthDecimals, request.AreaDecimals))
                    reasons.Add($"「{request.FormulaParameter}」與目前的切塊不一致，編號會對不上；請改用 updateFormulas=true 一併更新。");
                string numberText = formula.ProposedFormula == null ? null
                    : AreaPieceLayout.NumberFormula(areas.SelectMany(a => request.Check(a).Pieces).ToList(), letters, formula.ProposedFormula);
                bool unrecognized = false;
                if (numberParameter != null)
                    foreach (Area area in areas)
                    {
                        IList<Parameter> matches = area.GetParameters(numberParameter);
                        if (matches.Count != 1 || matches[0].StorageType != StorageType.String || matches[0].IsReadOnly)
                            reasons.Add($"Area {area.Id.GetIdValue()} 的「{numberParameter}」不存在、同名重複、不是文字或唯讀。");
                        else if (!AreaPieceLayout.IsNumberFormula(matches[0].AsString())) unrecognized = true;
                    }
                foreach (AreaPieceElement old in areas.SelectMany(a => drawn[a.UniqueId]))
                    if (IsBorrowedByOthers(doc, old.Element))
                        reasons.Add($"圖上既有的切線或編號 {old.Element.Id.GetIdValue()} 目前被其他人借出。");

                string action;
                int lineCount = 0;
                string oldNumbers = numberParameter == null ? null
                    : string.Join(" | ", areas.Select(a => a.LookupParameter(numberParameter)?.AsString()).Distinct());
                if (reasons.Count > 0) action = AreaFormulaPlan.Blocked;
                else if (updateFormulas && decision.Action == AreaFormulaPlan.NeedsConfirmation)
                {
                    action = AreaFormulaPlan.NeedsConfirmation;
                    reasons.Add($"「{request.FormulaParameter}」：{formula.Detail ?? formula.Status}。確認後帶 overwriteUnrecognized=true。");
                }
                else if (unrecognized && !overwriteUnrecognized)
                {
                    action = AreaFormulaPlan.NeedsConfirmation;
                    reasons.Add($"「{numberParameter}」的既有內容不是編號算式，可能是人寫的；確認後帶 overwriteUnrecognized=true。");
                }
                else
                {
                    int number = 1;
                    // 列式、切線、編號同進退：整個範圍都能處理才寫入列式
                    if (updateFormulas) formulaWrites.AddRange(decision.Writes);
                    bool changed = updateFormulas && decision.Writes.Count > 0;
                    foreach (Area area in areas)
                    {
                        List<AreaDecomposer.Piece> pieces = request.Check(area).Pieces;
                        List<string> names = AreaPieceLayout.Names(pieces, number, letters)
                            .Select((name, i) => !pieces[i].IsSegment || labelled.Add(letters[pieces[i]]) ? name : null).ToList();
                        List<AreaPieceLayout.Segment> sharedChords = pieces.Where((p, i) => names[i] == null).Select(AreaPieceLayout.Chord).ToList();
                        var drawing = new AreaPieceDrawing
                        {
                            Area = area,
                            Names = names,
                            Pieces = pieces,
                            Labels = new AreaPieceLayout.Label[pieces.Count],
                            Fingerprint = AreaPieceLayout.Fingerprint(pieces, number, names) + (dimensions ? (componentNumbers ? "+cmp" : textNumbers ? "+txt" : "+dim") : ""),
                            TextNumbers = textNumbers, ComponentAbove = componentAbove, ComponentBelow = componentBelow,
                            Lines = AreaPieceLayout.CutLines(ReadAreaBoundary(area, request.BoundaryOptions, new List<string>()), pieces, tolerance)
                                .Where(l => !sharedChords.Any(c => AreaPieceLayout.SameLine(l, c, tolerance))).ToList()
                        };
                        number += pieces.Count(p => !p.IsSegment);
                        lineCount += drawing.Lines.Count;
                        planLines.AddRange(drawing.Lines);
                        // 尺寸要先規劃：輔助線是「這份」的一部分，比對圖上是否已畫成時要算進去
                        var planNotes = new List<string>();
                        if (dimensions) drawing.Dimensions = AreaDimensionPlan.DropSeen(
                            PlanAreaDimensions(pieces, request.LengthDecimals, view.Scale, AreaDisplayName(area), planNotes, dimensionStyle), seenDimensions);
                        if (redrawAll || !drawing.IsDrawn(drawn[area.UniqueId].ToList()))
                        {
                            dimensionNotes.AddRange(planNotes);
                            redraw.Add(drawing);
                            changed = true;
                        }
                        string oldText = numberParameter == null ? null : area.LookupParameter(numberParameter).AsString();
                        if (numberParameter != null && oldText != numberText)
                        {
                            writes.Add(new AreaParameterWrite { Area = area, Parameter = numberParameter, OldText = oldText, NewText = numberText });
                            changed = true;
                        }
                    }
                    action = changed ? AreaFormulaPlan.Write : AreaFormulaPlan.Keep;
                }
                int n;
                counts.TryGetValue(action, out n);
                counts[action] = n + 1;
                items.Add(new
                {
                    formula.Scope,
                    Action = action,
                    formula.AreaIds,
                    PieceCount = areas.Sum(a => request.Check(a).Pieces.Count),
                    CutLineCount = lineCount,
                    Formula = formula.ExistingFormula,
                    NewFormula = updateFormulas ? formula.ProposedFormula : null,
                    OldNumberFormula = oldNumbers,
                    NewNumberFormula = numberParameter == null ? null : numberText,
                    Reasons = reasons.Count > 0 ? reasons : null
                });
            }

            // 3. 要移除的：重畫的 Area 的舊元素，以及所屬 Area 已不在此視圖的殘留（只處理部分 Area 時不清殘留）
            var inView = new HashSet<string>(request.InView.Select(a => a.UniqueId));
            List<AreaPieceElement> orphans = request.WholeView
                ? drawn.Where(g => !inView.Contains(g.Key)).SelectMany(g => g).Where(o => !IsBorrowedByOthers(doc, o.Element)).ToList()
                : new List<AreaPieceElement>();
            List<AreaPieceElement> remove = redraw.SelectMany(d => drawn[d.Area.UniqueId]).Concat(orphans).ToList();

            // 4. 安排編號位置：避開面積標籤、尺寸文字、既有文字與沿用的編號；引線編號不落進別的小塊
            double? typeSizeMm = textType?.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() * FeetToMm;
            double textHeightMm = (typeSizeMm ?? AreaPieceTextSizeMm) * Math.Max(view.Scale, 1);
            // 引線與文字之間有文字類型設定的空隙，水平段要比空隙長一個字高才看得見
            double leaderOffsetMm = textType?.get_Parameter(BuiltInParameter.LEADER_OFFSET_SHEET)?.AsDouble() * FeetToMm ?? AreaPieceLeaderOffsetMm;
            double shoulderMm = leaderOffsetMm * Math.Max(view.Scale, 1) + textHeightMm;
            var removedIds = new HashSet<ElementId>(remove.Select(r => r.Element.Id));
            Func<IEnumerable<Element>, List<AreaPieceLayout.Box>> boxes = elements => elements
                .Where(e => !removedIds.Contains(e.Id)).Select(e => e.get_BoundingBox(view)).Where(b => b != null)
                .Select(b => new AreaPieceLayout.Box { X0 = b.Min.X * FeetToMm, Y0 = b.Min.Y * FeetToMm, X1 = b.Max.X * FeetToMm, Y1 = b.Max.Y * FeetToMm })
                .ToList();
            var zones = new List<AreaPieceLayout.Zone>();
            foreach (Area area in request.InView)
            {
                List<List<double[]>> loops = ReadAreaBoundary(area, request.BoundaryOptions, new List<string>())?.Outline;
                if (loops != null)
                    planLines.AddRange(loops.SelectMany(l => l.Select((p, i) => new AreaPieceLayout.Segment { Start = p, End = l[(i + 1) % l.Count] })));
                List<AreaDecomposer.Piece> pieces = request.Check(area).Pieces;
                if (pieces != null && pieces.Count > 0)
                    zones.AddRange(pieces.Select(p => new AreaPieceLayout.Zone { Owner = area.UniqueId, Loop = p.Vertices, Roomy = p.NarrowMm >= AreaPieceRoomyHeights * textHeightMm }));
                else if (loops != null)
                    zones.AddRange(loops.Select(l => new AreaPieceLayout.Zone { Owner = area.UniqueId, Loop = l }));
            }
            var slots = redraw.SelectMany(d => Enumerable.Range(0, d.Pieces.Count).Where(i => d.Names[i] != null).Select(i =>
            {
                string text = d.Names[i];
                return new
                {
                    Drawing = d, Index = i, Text = text,
                    Request = new AreaPieceLayout.LabelRequest { Owner = d.Area.UniqueId, Text = text, Piece = d.Pieces[i], Width = textHeightMm * (0.65 * text.Length + 0.3), Height = textHeightMm * 1.4, Shoulder = shoulderMm }
                };
            })).ToList();
            // 這次要建的尺寸：文字與尺寸線也要讓編號避開
            var newDimensions = redraw.SelectMany(d => d.Dimensions).ToList();
            if (componentNumbers) AreaDimensionPlan.AssignSides(newDimensions, AreaDimensionDefaultTextMm * view.Scale);
            double dimTextMm = ((doc.GetElement(doc.GetDefaultElementTypeId(ElementTypeGroup.LinearDimensionType)) as DimensionType)
                                    ?.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() * FeetToMm ?? AreaDimensionDefaultTextMm) * Math.Max(view.Scale, 1);
            planLines.AddRange(newDimensions.Where(p => p.LineStart != null).Select(p => new AreaPieceLayout.Segment { Start = p.LineStart, End = p.LineEnd }));
            AreaPieceLayout.PlaceAll(slots.Select(s => s.Request).ToList(),
                boxes(new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_AreaTags).WhereElementIsNotElementType().ToElements())
                    .Concat(DimensionTextBoxes(doc, view)).Concat(DimensionTextBoxes(newDimensions, dimTextMm)).ToList(),
                boxes(new FilteredElementCollector(doc, view.Id).OfClass(typeof(TextNote)).ToElements()), planLines, zones);
            foreach (var slot in slots) slot.Drawing.Labels[slot.Index] = slot.Request.Result;

            // 5. 代碼涵蓋要刪、要畫、要寫的全部內容
            int numberWriteCount = writes.Count;
            writes = formulaWrites.Concat(writes).ToList();
            string planId = AreaFormulaPlan.Id(
                new[] { view.UniqueId, lineStyleName, textTypeName, numberParameter, textHeightMm.ToString("F1", CultureInfo.InvariantCulture) }
                .Concat(dimensions ? new[] { (componentNumbers ? "cmp" : textNumbers ? "txt" : "dim") + view.Scale } : new string[0])
                .Concat(redraw.SelectMany(d => new[] { d.Area.UniqueId, d.Fingerprint }
                    .Concat(d.Labels.Where(l => l != null).SelectMany(l => l.Center).Select(v => Math.Round(v).ToString("F0", CultureInfo.InvariantCulture)))))
                .Concat(remove.Select(r => r.Element.UniqueId).OrderBy(s => s, StringComparer.Ordinal))
                .Concat(writes.SelectMany(w => new[] { w.Area.UniqueId, w.Parameter, w.OldText, w.NewText })));

            bool nothing = redraw.Count == 0 && remove.Count == 0 && writes.Count == 0;
            bool written = false;
            AreaDrawResult drawResult = new AreaDrawResult();
            var unverified = new List<IdType>();
            if (!dryRun)
            {
                if (!string.Equals(planId, expectedPlanId, StringComparison.OrdinalIgnoreCase))
                    throw new Exception("預覽之後模型或設定已經改變，未寫入任何內容。請重新以 dryRun=true 預覽並確認。");
                if (!nothing)
                {
                    drawResult = DrawAreaPieces(doc, request.AreaPlan, redraw, remove, writes, lineStyleName, textTypeName,
                        updateFormulas ? "更新面積計算列式、切線、編號與尺寸" : "更新面積切線與編號", tolerance);
                    written = true;
                    ILookup<string, AreaPieceElement> after = ReadDrawnAreaPieces(doc, view.Id);
                    unverified = redraw.Where(d => !d.IsDrawn(after[d.Area.UniqueId].ToList())).Select(d => d.Area.Id.GetIdValue())
                        .Concat(writes.Where(w => !w.IsApplied()).Select(w => w.Area.Id.GetIdValue())).Distinct().ToList();
                }
            }

            var warnings = new List<string>();
            if (componentFallbackNote != null) warnings.Add(componentFallbackNote);
            if (view.GetCategoryHidden(new ElementId(BuiltInCategory.OST_Lines)) || (lineStyle != null && view.GetCategoryHidden(lineStyle.Id)))
                warnings.Add("此視圖隱藏了線條類別，切線畫了也看不到。");
            if (view.GetCategoryHidden(new ElementId(BuiltInCategory.OST_TextNotes))) warnings.Add("此視圖隱藏了文字註解，編號畫了也看不到。");
            List<string> crowded = slots.Where(t => t.Request.Result.Crowded).Select(t => $"{AreaDisplayName(t.Drawing.Area)} 的 {t.Text}").ToList();
            if (crowded.Count > 0)
                warnings.Add($"{crowded.Count} 個編號附近沒有不會誤讀的空位，先留在自己的切塊上，請移開面積標籤或手動調整：{string.Join("、", crowded)}。");
            if (drawResult.DeletedForeignDimensions > 0) warnings.Add($"有 {drawResult.DeletedForeignDimensions} 個手標在舊切線上的尺寸隨著舊切線一起刪除，需要重新標註。");
            int plannedDimensions = redraw.Sum(d => d.Dimensions.Count);
            if (dimensions)
            {
                if (dryRun)
                {
                    List<double[]> boundaryEndpoints = BoundaryEndpointsMm(doc, view);
                    foreach (AreaPieceDrawing d in redraw.Where(x => !x.TextNumbers)) CountUnreferenceable(d, boundaryEndpoints, tolerance, dimensionNotes, AreaDisplayName(d.Area));
                }
                else dimensionNotes.AddRange(drawResult.DimensionNotes);
                if (dimensionNotes.Count > 0)
                    warnings.Add($"尺寸有 {dimensionNotes.Count} 項" + (dryRun ? "預計無法建立" : "未建立") + "（切線與編號不受影響）：" + string.Join("；", dimensionNotes.Take(10)) + (dimensionNotes.Count > 10 ? "…" : ""));
                if (view.GetCategoryHidden(new ElementId(BuiltInCategory.OST_Dimensions))) warnings.Add("此視圖隱藏了尺寸標註，尺寸建了也看不到。");
            }
            if (unverified.Count > 0) warnings.Add($"{unverified.Count} 個 Area 寫入後讀回的內容不同。");
            if (!request.WholeView && letters.Count > 0) warnings.Add("弓形的字母是全樓層順編。這次只處理部分 Area，其他 Area 的字母可能需要跟著更新，請再對整張視圖執行一次。");
            if (request.Hidden.Count > 0) warnings.Add($"同樓層有 {request.Hidden.Count} 個 Area 不在此視圖中，未處理。");

            Func<string, int> count = action => counts.ContainsKey(action) ? counts[action] : 0;
            int skipped = count(AreaFormulaPlan.Blocked) + count(AreaFormulaPlan.NeedsConfirmation);
            string scale = $"{redraw.Count} 個 Area 的 {redraw.Sum(d => d.Lines.Count)} 條切線與 {slots.Count} 個編號"
                           + (dimensions ? $"、{plannedDimensions} 個尺寸" : "")
                           + (remove.Count > 0 ? $"，移除先前畫的 {remove.Count} 個元素" : "")
                           + (numberParameter == null ? "" : $"，並寫入 {numberWriteCount} 個「{numberParameter}」");
            int formulaWriteCount = formulaWrites.Count(w => !w.NewM2.HasValue), totalWriteCount = formulaWrites.Count - formulaWriteCount;
            if (updateFormulas)
                scale += $"，更新 {formulaWriteCount} 個「{request.FormulaParameter}」" + (totalParameter == null ? "" : $"與 {totalWriteCount} 個「{totalParameter}」");

            // 6. 對帳：還有待寫入的內容時不下結論，避免把預覽當成完成
            List<AreaCheckOutcome> outcomes = request.Targets.Select(request.Check).ToList();
            bool complete = request.WholeView && request.Hidden.Count == 0 && skipped == 0 && unverified.Count == 0 && outcomes.All(o => o.Errors.Count == 0);
            return new
            {
                DryRun = dryRun,
                Written = written,
                PlanId = planId,
                Passed = nothing || written ? complete : (bool?)null,
                FormulaTotalM2 = outcomes.All(o => o.Formula != null) ? outcomes.Sum(o => o.Formula.TotalM2) : (decimal?)null,
                RevitTotalM2 = Math.Round(outcomes.Sum(o => o.RevitAreaM2), 4),
                Message = (written ? $"已畫上 {scale}，可在 Revit 一次復原。"
                           : nothing ? "沒有需要更新的內容。未修改模型。"
                           : $"預覽：將畫上 {scale}。未修改模型。")
                          + (skipped > 0 ? $"另有 {skipped} 條計算式的範圍沒有處理，圖上維持原狀，原因見 Items。" : ""),
                Warnings = warnings,
                ViewId = view.Id.GetIdValue(),
                ViewName = view.Name,
                LineStyle = lineStyleName + (lineStyle == null ? "（執行時自動建立）" : ""),
                TextType = textTypeName + (textType == null ? $"（執行時自動建立，{AreaPieceTextSizeMm} mm）" : ""),
                NumberParameter = numberParameter,
                CutStyle = request.CutStyle,
                ActionSummary = counts,
                AreaCountToDraw = redraw.Count,
                CutLineCount = redraw.Sum(d => d.Lines.Count),
                LabelCount = slots.Count,
                DimensionsRequested = dimensions,
                DimensionCountPlanned = plannedDimensions,
                DimensionsCreated = written ? drawResult.DimensionsCreated : (int?)null,
                LabelWithLeaderCount = slots.Count(s => s.Request.Result.LeaderTo != null),
                RemoveCount = remove.Count,
                OrphanCount = orphans.Count,
                NumberParameterWriteCount = numberWriteCount,
                FormulaWriteCount = formulaWriteCount,
                TotalWriteCount = totalWriteCount,
                ReadBackMismatchIds = unverified,
                AreaWarnings = request.Targets.Where(a => request.Check(a).Warnings.Count > 0)
                    .Select(a => new { ElementId = a.Id.GetIdValue(), request.Check(a).Name, request.Check(a).Warnings }).ToList(),
                Items = items,
                Drawings = !includeGeometry ? null : redraw.Select(d => new
                {
                    ElementId = d.Area.Id.GetIdValue(),
                    LinesMm = d.Lines.Select(l => l.Start.Concat(l.End).Select(c => Math.Round(c, 1)).ToArray()).ToList(),
                    Labels = slots.Where(s => s.Drawing == d).Select(s => new
                    {
                        s.Text,
                        AtMm = s.Request.Result.Center.Select(c => Math.Round(c, 1)).ToArray(),
                        LeaderToMm = s.Request.Result.LeaderTo?.Select(c => Math.Round(c, 1)).ToArray(),
                        ElbowMm = s.Request.Result.Elbow?.Select(c => Math.Round(c, 1)).ToArray()
                    }).ToList()
                }).ToList()
            };
        }

        /// <summary>一個 Area 要畫的全部內容。</summary>
        private sealed class AreaPieceDrawing
        {
            public Area Area;
            public string Fingerprint;
            public List<AreaDecomposer.Piece> Pieces;
            public List<AreaPieceLayout.Segment> Lines;
            /// <summary>各塊的編號與位置；null 代表與相鄰 Area 共用的弓形，由對方標。</summary>
            public List<string> Names;
            public AreaPieceLayout.Label[] Labels;
            /// <summary>要建的尺寸；沒有要求尺寸時為空。</summary>
            public List<AreaDimensionPlan.Placement> Dimensions = new List<AreaDimensionPlan.Placement>();
            /// <summary>true＝數字用文字註記，不建 Revit 尺寸。</summary>
            public bool TextNumbers;
            /// <summary>非 null＝有線的數字用這個沿線詳圖元件（上／下兩個類型，對應數字在線的哪一側）。</summary>
            public FamilySymbol ComponentAbove, ComponentBelow;
            public bool ByComponent(AreaDimensionPlan.Placement p) => ComponentAbove != null && p.LineStart != null;

            /// <summary>圖上是否就是這份：依同樣的切塊畫成，切線與編號一個不多、一個不少。編號被手動移動過仍算相符。</summary>
            public bool IsDrawn(List<AreaPieceElement> elements)
            {
                if (elements.Any(e => e.Fingerprint != Fingerprint)) return false;
                var lines = elements.Select(e => (e.Element as DetailCurve)?.GeometryCurve as Line).Where(l => l != null)
                    .Select(l => new AreaPieceLayout.Segment { Start = ToMm(l.GetEndPoint(0)), End = ToMm(l.GetEndPoint(1)) }).ToList();
                int components = elements.Count(e => e.Element is FamilyInstance);
                if (components != (ComponentAbove == null ? 0 : Dimensions.Count(ByComponent))) return false;
                List<string> texts = elements.Select(e => e.Element as TextNote).Where(t => t != null)
                    .Select(t => t.Text.Trim()).OrderBy(t => t, StringComparer.Ordinal).ToList();
                // 高的虛線輔助線也是本工具畫的，帶同樣的標記，算在「這份」裡
                var expected = Lines.Concat(Dimensions.Where(d => d.Helper != null && ComponentAbove == null).Select(d => new AreaPieceLayout.Segment { Start = d.Helper[0], End = d.Helper[1] })).ToList();
                return AreaPieceLayout.SameLines(expected, lines, 1.0)
                       && texts.SequenceEqual(Names.Where(n => n != null).Concat(TextNumbers ? Dimensions.Where(p => !ByComponent(p)).Select(AreaNumberText) : new string[0])
                           .OrderBy(t => t, StringComparer.Ordinal));
            }

            private static double[] ToMm(XYZ p) => new[] { p.X * FeetToMm, p.Y * FeetToMm };
        }

        private sealed class AreaPieceElement
        {
            public Element Element;
            public string AreaUniqueId, Fingerprint;
        }

        private static Schema AreaPieceSchema()
        {
            Schema schema = Schema.Lookup(AreaPieceSchemaGuid);
            if (schema != null) return schema;
            var builder = new SchemaBuilder(AreaPieceSchemaGuid);
            builder.SetSchemaName("RevitMCP_AreaPiece");
            builder.SetReadAccessLevel(AccessLevel.Public);
            builder.SetWriteAccessLevel(AccessLevel.Public);
            builder.AddSimpleField("AreaUniqueId", typeof(string));
            builder.AddSimpleField("Fingerprint", typeof(string));
            return builder.Finish();
        }

        /// <summary>本工具畫在指定視圖上的元素，依所屬 Area 分組。</summary>
        private static ILookup<string, AreaPieceElement> ReadDrawnAreaPieces(Document doc, ElementId viewId)
        {
            Schema schema = AreaPieceSchema();
            return new FilteredElementCollector(doc).WhereElementIsNotElementType()
                .WherePasses(new ExtensibleStorageFilter(AreaPieceSchemaGuid)).ToElements()
                .Where(e => e.OwnerViewId == viewId)
                .Select(e =>
                {
                    Entity entity = e.GetEntity(schema);
                    return new AreaPieceElement
                    {
                        Element = e, AreaUniqueId = entity.Get<string>("AreaUniqueId"), Fingerprint = entity.Get<string>("Fingerprint")
                    };
                }).ToLookup(p => p.AreaUniqueId);
        }

        private static bool IsBorrowedByOthers(Document doc, Element element) =>
            doc.IsWorkshared && WorksharingUtils.GetCheckoutStatus(doc, element.Id) == CheckoutStatus.OwnedByOtherUser;

        private static Category FindLineStyle(Document doc, string name) =>
            Category.GetCategory(doc, BuiltInCategory.OST_Lines).SubCategories.Cast<Category>().FirstOrDefault(c => c.Name == name);

        private static TextNoteType FindTextNoteType(Document doc, string name) =>
            new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).Cast<TextNoteType>().FirstOrDefault(t => t.Name == name);

        /// <summary>不建尺寸的舊簽名：回傳連帶被刪掉、不是本工具畫的尺寸數量。</summary>
        private static int DrawAreaPieces(Document doc, ViewPlan view, List<AreaPieceDrawing> drawings, List<AreaPieceElement> remove,
            List<AreaParameterWrite> writes, string lineStyleName, string textTypeName, string transactionName) =>
            DrawAreaPieces(doc, view, drawings, remove, writes, lineStyleName, textTypeName, transactionName, 1.5).DeletedForeignDimensions;

        /// <summary>單一交易：刪舊、畫新、（要求時）建尺寸、寫編號算式。回傳連帶被刪掉的手標尺寸數量與尺寸建立結果。</summary>
        private static AreaDrawResult DrawAreaPieces(Document doc, ViewPlan view, List<AreaPieceDrawing> drawings, List<AreaPieceElement> remove,
            List<AreaParameterWrite> writes, string lineStyleName, string textTypeName, string transactionName, double toleranceMm)
        {
            var result = new AreaDrawResult();
            if (doc.IsReadOnly) throw new Exception("文件是唯讀的，無法寫入。");
            using (Transaction trans = TransactionHelper.Begin(doc, transactionName))
            {
                trans.Start();
                try
                {
                    Category lineStyle = FindLineStyle(doc, lineStyleName);
                    if (lineStyle == null)
                    {
                        lineStyle = doc.Settings.Categories.NewSubcategory(Category.GetCategory(doc, BuiltInCategory.OST_Lines), lineStyleName);
                        lineStyle.LineColor = new Color(0, 0, 255);
                        lineStyle.SetLineWeight(1, GraphicsStyleType.Projection);
                    }
                    GraphicsStyle style = lineStyle.GetGraphicsStyle(GraphicsStyleType.Projection);
                    TextNoteType textType = FindTextNoteType(doc, textTypeName);
                    if (textType == null)
                    {
                        TextNoteType source = doc.GetElement(doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType)) as TextNoteType
                                              ?? ResolveTextNoteType(doc, null);
                        textType = (TextNoteType)source.Duplicate(textTypeName);
                        textType.get_Parameter(BuiltInParameter.TEXT_SIZE).Set(AreaPieceTextSizeMm / FeetToMm);
                        textType.get_Parameter(BuiltInParameter.TEXT_BACKGROUND).Set(1);
                        textType.get_Parameter(BuiltInParameter.LINE_COLOR).Set(255 * 65536);
                        // 引線與文字的間距預設約 2 mm，和編號本身一樣大，看起來像沒接上
                        textType.get_Parameter(BuiltInParameter.LEADER_OFFSET_SHEET)?.Set(AreaPieceLeaderOffsetMm / FeetToMm);
                    }

                    if (remove.Count > 0)
                    {
                        var before = new HashSet<ElementId>(new FilteredElementCollector(doc).OfClass(typeof(Dimension)).ToElements()
                            .Where(d => d.OwnerViewId == view.Id).Select(d => d.Id));
                        var ours = new HashSet<ElementId>(remove.Select(r => r.Element.Id));
                        result.DeletedForeignDimensions = doc.Delete(ours.ToList()).Count(id => before.Contains(id) && !ours.Contains(id));
                    }

                    Schema schema = AreaPieceSchema();
                    double z = view.GenLevel.ProjectElevation;
                    Func<double[], XYZ> at = p => new XYZ(p[0] / FeetToMm, p[1] / FeetToMm, z);
                    var options = new TextNoteOptions
                    {
                        TypeId = textType.Id, HorizontalAlignment = HorizontalTextAlignment.Center, VerticalAlignment = VerticalTextAlignment.Middle
                    };
                    List<CurveElement> boundary = drawings.Any(d => d.Dimensions.Count > 0) ? AreaBoundaryCurveElements(doc, view) : new List<CurveElement>();
                    DimensionType areaType = null;
                    GraphicsStyle helperStyle = null;
                    TextNoteType numberType = null;
                    var drawnCurves = new List<KeyValuePair<AreaPieceDrawing, List<DetailCurve>>>();
                    foreach (AreaPieceDrawing drawing in drawings)
                    {
                        var created = new List<Element>();
                        var curves = new List<DetailCurve>();
                        foreach (AreaPieceLayout.Segment line in drawing.Lines)
                        {
                            DetailCurve curve = doc.Create.NewDetailCurve(view, Line.CreateBound(at(line.Start), at(line.End)));
                            curve.LineStyle = style;
                            created.Add(curve);
                            curves.Add(curve);
                        }
                        // 高沒有現成的邊可標時，先畫虛線輔助線（尺寸標在它旁邊）；帶同樣的標記，重畫時一起刪除
                        // 用沿線元件時，元件本身就是那條線，不再另畫輔助虛線
                        foreach (AreaDimensionPlan.Placement helper in drawing.Dimensions.Where(d => d.Helper != null && drawing.ComponentAbove == null))
                        {
                            if (helperStyle == null) helperStyle = EnsureHelperLineStyle(doc, result.DimensionNotes);
                            DetailCurve curve = doc.Create.NewDetailCurve(view, Line.CreateBound(at(helper.Helper[0]), at(helper.Helper[1])));
                            curve.LineStyle = helperStyle;
                            created.Add(curve);
                            curves.Add(curve);
                        }
                        for (int i = 0; i < drawing.Labels.Length; i++)
                        {
                            AreaPieceLayout.Label label = drawing.Labels[i];
                            if (label == null) continue;
                            TextNote note = TextNote.Create(doc, view.Id, at(label.Center), drawing.Names[i], options);
                            if (label.LeaderTo != null)
                            {
                                note.LeaderLeftAttachment = LeaderAtachement.Midpoint;
                                note.LeaderRightAttachment = LeaderAtachement.Midpoint;
                                Leader leader = note.AddLeader(label.LeaderTo[0] < label.Center[0]
                                    ? TextNoteLeaderTypes.TNLT_STRAIGHT_L : TextNoteLeaderTypes.TNLT_STRAIGHT_R);
                                leader.End = at(label.LeaderTo);
                                leader.Elbow = at(label.Elbow);
                            }
                            created.Add(note);
                        }
                        foreach (Element element in created)
                        {
                            var entity = new Entity(schema);
                            entity.Set("AreaUniqueId", drawing.Area.UniqueId);
                            entity.Set("Fingerprint", drawing.Fingerprint);
                            element.SetEntity(entity);
                        }
                        if (drawing.TextNumbers)
                        {
                            CreateAreaNumberNotes(doc, view, drawing, z, ref numberType, schema);
                            result.DimensionsCreated += drawing.Dimensions.Count(p => drawing.ByComponent(p) || p.TextAt != null);
                        }
                        else if (drawing.Dimensions.Count > 0) drawnCurves.Add(new KeyValuePair<AreaPieceDrawing, List<DetailCurve>>(drawing, curves));
                    }
                    // 尺寸要等全部切線都畫完再建：共用的弧，弦線是旁邊那個 Area 畫的
                    if (drawnCurves.Count > 0)
                    {
                        doc.Regenerate(); // 剛畫的切線要先重新計算，端點參照才取得到
                        List<DetailCurve> allCurves = drawnCurves.SelectMany(d => d.Value).ToList();
                        foreach (KeyValuePair<AreaPieceDrawing, List<DetailCurve>> d in drawnCurves)
                            CreateAreaDimensions(doc, view, d.Key, allCurves, boundary, z, toleranceMm, schema, ref areaType, result);
                    }
                    VerifyAreaDimensions(doc, result);
                    foreach (AreaParameterWrite write in writes)
                        if (!write.Apply())
                            throw new Exception($"Area {write.Area.Id.GetIdValue()} 的「{write.Parameter}」拒絕寫入。");
                    TransactionHelper.CommitOrThrow(trans);
                    return result;
                }
                catch (Exception ex)
                {
                    if (trans.GetStatus() == TransactionStatus.Started) trans.RollBack();
                    throw new Exception($"{transactionName}失敗，已全部還原: {ex.Message}", ex);
                }
            }
        }
    }
}
