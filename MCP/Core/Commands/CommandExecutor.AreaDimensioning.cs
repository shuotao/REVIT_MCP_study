using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core
{
    /// <summary>
    /// 在切線旁建立尺寸，讓計算式的每個數字在圖上找得到（規格：domain/permit-floor-area-formula.md 10.9）。
    /// 要標哪些尺寸、尺寸線放哪裡是純運算（AreaDimensionPlan.Plan／Layout，有離線測試）；這裡只負責找參照、建立、讀回驗證。
    /// 尺寸建立失敗不會讓整批回復：略過那一個並說明原因，切線與編號照畫。
    /// </summary>
    public partial class CommandExecutor
    {
        private const string AreaDimensionTypeName = "面積尺寸";
        /// <summary>徑向尺寸是另一個類型家族，不能用線性尺寸的類型，要另外複製一份（同樣設成公尺三位）。</summary>
        private const string AreaRadialDimensionTypeName = "面積尺寸（徑向）";
        /// <summary>第一條尺寸線離該塊的紙面距離，與同一塊每多一個尺寸多出來的距離（mm，紙面）。</summary>
        private const double AreaDimensionOffsetPaperMm = 1.2;
        private const double AreaDimensionStepPaperMm = 0.0;
        private const double AreaDimensionDefaultTextMm = 2.5;
        /// <summary>建出來的尺寸值與預期差超過這個量（mm）就視為參照到了錯的東西，刪除並略過。</summary>
        private const double AreaDimensionValueToleranceMm = 1.5;

        private sealed class AreaDrawResult
        {
            /// <summary>連帶被刪掉、不是本工具畫的尺寸（手標的）數量。</summary>
            public int DeletedForeignDimensions;
            public int DimensionsCreated;
            /// <summary>專用尺寸類型只試一次，不管成不成功。</summary>
            public bool TypeTried;
            public List<string> DimensionNotes = new List<string>();
            /// <summary>已建立、等重新生成後再驗值的尺寸。建立當下讀到的 Value 是暫時值，Revit 重新生成後才量實際距離。</summary>
            public List<PendingDimension> Pending = new List<PendingDimension>();
        }

        private const string AreaHelperLineStyle = "面積高度線";
        private const string AreaNumberTextTypeName = "面積尺寸數字";
        private const string AreaComponentFamily = "ANN_步行距離";
        private const string AreaComponentTypeAbove = "建照面積";
        private const string AreaComponentTypeBelow = "建照面積_下";

        private static FamilySymbol FindDetailComponentSymbol(Document doc, string familyName, string typeName)
        {
            FamilySymbol symbol = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                .FirstOrDefault(s => s.FamilyName == familyName && s.Name == typeName);
            if (symbol == null)
                throw new Exception($"專案裡找不到詳圖元件「{familyName}」的類型「{typeName}」。請先載入該族群，或用 componentFamily／componentType／componentTypeBelow 指定。");
            if (symbol.Family.FamilyPlacementType != FamilyPlacementType.CurveBasedDetail)
                throw new Exception($"「{familyName}」不是沿線放置的詳圖元件（CurveBasedDetail），無法用來標註。");
            return symbol;
        }
        /// <summary>
        /// 找沿線詳圖元件的上、下兩個類型（可由 componentFamily／componentType／componentTypeBelow 覆寫）。
        /// 找不到就回傳 false 並給說明，呼叫端改用純文字數字，不中斷整個流程。
        /// </summary>
        private static bool TryResolveAreaComponents(Document doc, JObject parameters, out FamilySymbol above, out FamilySymbol below, out string fallbackNote)
        {
            above = below = null;
            fallbackNote = null;
            string family = parameters["componentFamily"]?.Value<string>()?.Trim(), typeAbove = parameters["componentType"]?.Value<string>()?.Trim(),
                   typeBelow = parameters["componentTypeBelow"]?.Value<string>()?.Trim();
            try
            {
                above = FindDetailComponentSymbol(doc, string.IsNullOrEmpty(family) ? AreaComponentFamily : family, string.IsNullOrEmpty(typeAbove) ? AreaComponentTypeAbove : typeAbove);
                below = FindDetailComponentSymbol(doc, string.IsNullOrEmpty(family) ? AreaComponentFamily : family, string.IsNullOrEmpty(typeBelow) ? AreaComponentTypeBelow : typeBelow);
                return true;
            }
            catch (Exception ex)
            {
                above = below = null;
                fallbackNote = "dimensionStyle=component 無法使用，已改用 text：" + ex.Message;
                return false;
            }
        }

        private const double AreaNumberTextMm = 2.0;

        /// <summary>圖上寫的數字：與算式印出的一樣（去掉尾端的 0），半徑前面加 R。</summary>
        private static string AreaNumberText(AreaDimensionPlan.Placement p) =>
            (p.Item.IsRadius ? "R" : "") + p.Item.ValueM.ToString("0.######", CultureInfo.InvariantCulture);

        /// <summary>純文字模式：每個數字一個文字註記，沿邊旋轉，帶與切線相同的標記，重畫時一起刪除重建。</summary>
        private static void CreateAreaNumberNotes(Document doc, ViewPlan view, AreaPieceDrawing drawing, double z, ref TextNoteType numberType, Schema schema)
        {
            if (numberType == null)
            {
                numberType = new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).Cast<TextNoteType>().FirstOrDefault(t => t.Name == AreaNumberTextTypeName);
                if (numberType == null)
                {
                    TextNoteType source = doc.GetElement(doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType)) as TextNoteType ?? ResolveTextNoteType(doc, null);
                    numberType = (TextNoteType)source.Duplicate(AreaNumberTextTypeName);
                    numberType.get_Parameter(BuiltInParameter.TEXT_SIZE).Set(AreaNumberTextMm / FeetToMm);
                    numberType.get_Parameter(BuiltInParameter.TEXT_BACKGROUND).Set(1); // 透明，不蓋住底下的線
                }
            }
            foreach (AreaDimensionPlan.Placement p in drawing.Dimensions)
            {
                if (drawing.ByComponent(p))
                {
                    // 線方向統一成由左往右（垂直時由下往上），文字才會正著讀；「上」是線的左側
                    AreaDimensionPlan.Normalized(p, out double[] s, out double[] e);
                    double dx = e[0] - s[0], dy = e[1] - s[1];
                    // 數字放在線的外側（遠離這一塊）：外側＝線的中點相對於所標邊的中點
                    double ox, oy;
                    if (p.Outward != null) { ox = p.Outward[0]; oy = p.Outward[1]; }
                    else { ox = (s[0] + e[0]) / 2 - (p.Item.A1[0] + p.Item.B1[0]) / 2; oy = (s[1] + e[1]) / 2 - (p.Item.A1[1] + p.Item.B1[1]) / 2; }
                    bool above = p.Above ?? ((-dy) * ox + dx * oy >= 0);
                    FamilySymbol symbol = above ? drawing.ComponentAbove : drawing.ComponentBelow;
                    if (!symbol.IsActive) { symbol.Activate(); doc.Regenerate(); }
                    FamilyInstance instance = doc.Create.NewFamilyInstance(
                        Line.CreateBound(new XYZ(s[0] / FeetToMm, s[1] / FeetToMm, z), new XYZ(e[0] / FeetToMm, e[1] / FeetToMm, z)), symbol, view);
                    var cEntity = new Entity(schema);
                    cEntity.Set("AreaUniqueId", drawing.Area.UniqueId);
                    cEntity.Set("Fingerprint", drawing.Fingerprint);
                    instance.SetEntity(cEntity);
                    continue;
                }
                if (p.TextAt == null) continue;
                double angle = p.LineStart == null ? 0 : Math.Atan2(p.LineEnd[1] - p.LineStart[1], p.LineEnd[0] - p.LineStart[0]); // 沿著數字所在的線
                if (angle > Math.PI / 2 + 1e-9) angle -= Math.PI;
                else if (angle <= -Math.PI / 2 + 1e-9) angle += Math.PI;
                var options = new TextNoteOptions
                {
                    TypeId = numberType.Id, HorizontalAlignment = HorizontalTextAlignment.Center, VerticalAlignment = VerticalTextAlignment.Middle, Rotation = angle
                };
                TextNote note = TextNote.Create(doc, view.Id, new XYZ(p.TextAt[0] / FeetToMm, p.TextAt[1] / FeetToMm, z), AreaNumberText(p), options);
                var entity = new Entity(schema);
                entity.Set("AreaUniqueId", drawing.Area.UniqueId);
                entity.Set("Fingerprint", drawing.Fingerprint);
                note.SetEntity(entity);
            }
        }

        /// <summary>高的虛線輔助線線型：沒有就建立（藍色、細線、虛線圖樣）；找不到虛線圖樣就用實線並說明。</summary>
        private static GraphicsStyle EnsureHelperLineStyle(Document doc, List<string> notes)
        {
            Category style = FindLineStyle(doc, AreaHelperLineStyle);
            if (style == null)
            {
                style = doc.Settings.Categories.NewSubcategory(Category.GetCategory(doc, BuiltInCategory.OST_Lines), AreaHelperLineStyle);
                style.LineColor = new Color(0, 0, 255);
                style.SetLineWeight(1, GraphicsStyleType.Projection);
                LinePatternElement dash = new FilteredElementCollector(doc).OfClass(typeof(LinePatternElement)).Cast<LinePatternElement>()
                    .FirstOrDefault(e => e.Name == "Dash") ?? new FilteredElementCollector(doc).OfClass(typeof(LinePatternElement)).Cast<LinePatternElement>()
                    .FirstOrDefault(e => e.Name.IndexOf("Dash", StringComparison.OrdinalIgnoreCase) >= 0 && e.Name.IndexOf("Dot", StringComparison.OrdinalIgnoreCase) < 0);
                if (dash != null) style.SetLinePatternId(dash.Id, GraphicsStyleType.Projection);
                else notes.Add($"找不到虛線線型圖樣，「{AreaHelperLineStyle}」暫用實線；請在線型設定指定虛線圖樣。");
            }
            return style.GetGraphicsStyle(GraphicsStyleType.Projection);
        }

        /// <summary>
        /// 讓尺寸貼線：界線（延伸線）縮到 0、與標的線的間隙 0、記號縮小。參數名稱依 Revit 的語言而異，所以用內建參數名稱比對；
        /// 設不到的只列在說明裡，不影響尺寸本身。
        /// </summary>
        private static List<string> TightenDimensionType(DimensionType type)
        {
            var applied = new List<string>();
            foreach (Parameter prm in type.Parameters)
            {
                if (prm.IsReadOnly || prm.StorageType != StorageType.Double) continue;
                string bip = (prm.Definition as InternalDefinition)?.BuiltInParameter.ToString() ?? "";
                bool extension = bip.IndexOf("WITNESS", StringComparison.OrdinalIgnoreCase) >= 0 && bip.IndexOf("EXT", StringComparison.OrdinalIgnoreCase) >= 0;
                bool gap = bip.IndexOf("WITNESS", StringComparison.OrdinalIgnoreCase) >= 0 && bip.IndexOf("GAP", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!extension && !gap) continue;
                try { if (prm.Set(0.0)) applied.Add(bip); } catch (Exception) { }
            }
            return applied;
        }

        /// <summary>尺寸線改淺灰、最細線寬，降低對底圖的干擾。設不到的略過。</summary>
        private static void LightenDimensionType(DimensionType type)
        {
            foreach (var (bip, value) in new[] { (BuiltInParameter.LINE_COLOR, 128 + 128 * 256 + 128 * 65536), (BuiltInParameter.LINE_PEN, 1) })
            {
                try { Parameter prm = type.get_Parameter(bip); if (prm != null && !prm.IsReadOnly) prm.Set(value); } catch (Exception) { }
            }
        }

        private sealed class PendingDimension
        {
            public Dimension Dim;
            public double ExpectedMm;
            public string Label;
        }

        /// <summary>
        /// 在外層交易內重新生成後，逐一核對尺寸的值；與預期不符的（參照到不對的點，或 Revit 量的不是預期的距離）刪除並列入說明。
        /// 刪除的是本工具剛建立的尺寸。Regenerate 放在外層交易，不在 SubTransaction 內（見 domain/revit-regenerate-in-subtransaction.md）。
        /// </summary>
        private static void VerifyAreaDimensions(Document doc, AreaDrawResult result)
        {
            if (result.Pending.Count == 0) return;
            doc.Regenerate();
            foreach (PendingDimension pending in result.Pending)
            {
                double measured = double.NaN;
                if (pending.Dim.IsValidObject) measured = (pending.Dim.Value ?? double.NaN) * FeetToMm;
                if (!double.IsNaN(measured) && Math.Abs(measured - pending.ExpectedMm) <= AreaDimensionValueToleranceMm) continue;
                if (pending.Dim.IsValidObject) doc.Delete(pending.Dim.Id);
                result.DimensionsCreated--;
                result.DimensionNotes.Add($"{pending.Label}：重新生成後量到 {measured:F1} mm，與預期 {pending.ExpectedMm:F1} mm 不符，已移除，請手動標註");
            }
            result.Pending.Clear();
        }

        /// <summary>規劃一個 Area 的尺寸：要標哪些、尺寸線在哪（無 Revit 呼叫）。無法規劃的原因放進 notes。</summary>
        private static List<AreaDimensionPlan.Placement> PlanAreaDimensions(
            List<AreaDecomposer.Piece> pieces, int lengthDecimals, double viewScale, string areaName, List<string> notes, string style)
        {
            AreaDimensionPlan.PlanResult plan = AreaDimensionPlan.Plan(pieces, lengthDecimals);
            foreach (string error in plan.Errors) notes.Add($"{areaName}：{error}，不標尺寸。");
            if (plan.Errors.Count > 0) return new List<AreaDimensionPlan.Placement>();
            double scale = Math.Max(viewScale, 1);
            // 文字：文字中心離線約半個字高加一點空隙；尺寸：尺寸線離邊 1.2 mm，文字寫在尺寸線上方
            // component：線端點就在邊的精確座標上（偏移 0）；哪一側是外側由 Placement.Outward 決定
            double offsetPaper = style == "text" ? AreaNumberTextMm * 0.7 + 0.3 : style == "component" ? 0 : AreaDimensionOffsetPaperMm;
            return AreaDimensionPlan.Layout(plan, pieces, offsetPaper * scale, AreaDimensionStepPaperMm * scale);
        }

        /// <summary>
        /// 尺寸文字的範圍，編號擺位時要避開。數字已決定放在線的哪一側時（component），依實際字數與實際位置算貼身的框，
        /// 才不會把切塊裡的空位吃光、逼編號去拉引線；其他情況維持概略的大框。
        /// </summary>
        private static List<AreaPieceLayout.Box> DimensionTextBoxes(IEnumerable<AreaDimensionPlan.Placement> placements, double textHeightMm) =>
            placements.Where(p => p.TextAt != null).Select(p =>
            {
                if (p.Above != null && p.LineStart != null && p.Item != null && !p.Item.IsRadius)
                {
                    AreaDimensionPlan.Normalized(p, out double[] s, out double[] e);
                    double len = Math.Sqrt((e[0] - s[0]) * (e[0] - s[0]) + (e[1] - s[1]) * (e[1] - s[1]));
                    if (len > 1e-6)
                    {
                        double ux = (e[0] - s[0]) / len, uy = (e[1] - s[1]) / len;
                        int chars = p.Item.ValueM.ToString("0.###", CultureInfo.InvariantCulture).Length;
                        double w = textHeightMm * (0.65 * chars + 0.3), d = textHeightMm * 1.2;
                        double gap = textHeightMm * 0.2 + textHeightMm / 2, side = p.Above.Value ? 1 : -1;
                        double cx = (s[0] + e[0]) / 2 - uy * side * gap, cy = (s[1] + e[1]) / 2 + ux * side * gap;
                        return AreaPieceLayout.Box.Around(cx, cy, w * Math.Abs(ux) + d * Math.Abs(uy), w * Math.Abs(uy) + d * Math.Abs(ux));
                    }
                }
                double width = textHeightMm * 4.8, depth = textHeightMm * 2.4;
                double cos = p.Direction == null ? 1 : Math.Abs(p.Direction[0]), sin = p.Direction == null ? 0 : Math.Abs(p.Direction[1]);
                return AreaPieceLayout.Box.Around(p.TextAt[0], p.TextAt[1], width * cos + depth * sin, width * sin + depth * cos);
            }).ToList();

        /// <summary>預覽用：這個點上有沒有線的端點可以當參照（面積邊界線的端點，或這次要畫的切線的端點）。</summary>
        private static bool HasEndpointNear(IEnumerable<double[]> endpoints, double[] p, double toleranceMm) =>
            endpoints.Any(e => Math.Abs(e[0] - p[0]) <= toleranceMm && Math.Abs(e[1] - p[1]) <= toleranceMm);

        private static List<double[]> BoundaryEndpointsMm(Document doc, View view)
        {
            var points = new List<double[]>();
            foreach (CurveElement e in AreaBoundaryCurveElements(doc, view))
            {
                Curve c = e.GeometryCurve;
                if (c == null || !c.IsBound) continue;
                foreach (int i in new[] { 0, 1 })
                {
                    XYZ p = c.GetEndPoint(i);
                    points.Add(new[] { p.X * FeetToMm, p.Y * FeetToMm });
                }
            }
            return points;
        }

        private static List<CurveElement> AreaBoundaryCurveElements(Document doc, View view) =>
            new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_AreaSchemeLines).WhereElementIsNotElementType()
                .OfType<CurveElement>().ToList();

        /// <summary>預覽：每個尺寸的兩個參照點是否都找得到端點。回傳找不到的數量與說明。</summary>
        private static int CountUnreferenceable(AreaPieceDrawing drawing, List<double[]> boundaryEndpoints, double toleranceMm, List<string> notes, string areaName)
        {
            var endpoints = boundaryEndpoints.Concat(drawing.Lines.SelectMany(l => new[] { l.Start, l.End }))
                .Concat(drawing.Dimensions.Where(d => d.Helper != null).SelectMany(d => d.Helper)).ToList();
            int bad = 0;
            foreach (AreaDimensionPlan.Placement p in drawing.Dimensions)
            {
                if (p.Item.IsRadius || p.Item.Role == "矢高") continue; // 弧上的尺寸，預覽判斷不了
                if (HasEndpointNear(endpoints, p.PointA, toleranceMm) && HasEndpointNear(endpoints, p.PointB, toleranceMm)) continue;
                bad++;
                notes.Add($"{areaName} 的{p.Item.Role} {p.Item.ValueM} m：找不到端點可以參照");
            }
            return bad;
        }

        /// <summary>
        /// 在已建好切線的交易內為一個 Area 建立尺寸。curves 是這個 Area 剛畫出的切線；邊界線的端點優先（比較不會因重畫而消失）。
        /// 每個尺寸各自包在 SubTransaction 裡，失敗只還原那一個。
        /// </summary>
        private static void CreateAreaDimensions(Document doc, ViewPlan view, AreaPieceDrawing drawing, List<DetailCurve> curves,
            List<CurveElement> boundary, double z, double toleranceMm, Schema schema, ref DimensionType areaType, AreaDrawResult result)
        {
            double tol = toleranceMm / FeetToMm;
            Func<double[], XYZ> at = p => new XYZ(p[0] / FeetToMm, p[1] / FeetToMm, z);
            string areaName = AreaDisplayName(drawing.Area);
            var curveList = boundary.Select(b => b.GeometryCurve).Concat(curves.Select(c => c.GeometryCurve)).Where(c => c != null && c.IsBound).ToList();

            Func<double[], Reference> endpoint = p =>
            {
                foreach (Curve c in curveList)
                    foreach (int i in new[] { 0, 1 })
                    {
                        XYZ e = c.GetEndPoint(i);
                        if (Math.Abs(e.X - p[0] / FeetToMm) <= tol && Math.Abs(e.Y - p[1] / FeetToMm) <= tol) return c.GetEndPointReference(i);
                    }
                return null;
            };

            foreach (AreaDimensionPlan.Placement p in drawing.Dimensions)
            {
                string label = $"{areaName} 的{p.Item.Role} {p.Item.ValueM} m";
                using (var sub = new SubTransaction(doc))
                try
                {
                    sub.Start();
                    Dimension dim;
                    string skip = null;
                    if (p.Item.IsRadius) dim = CreateRadiusDimension(doc, view, p, boundary, tol, out skip);
                    else dim = CreateLinearDimension(doc, view, p, curveList, endpoint, at, tol, ref areaType, out skip);
                    if (dim == null)
                    {
                        sub.RollBack();
                        result.DimensionNotes.Add($"{label}：{skip ?? "建立失敗"}");
                        continue;
                    }
                    double measured = (dim.Value ?? double.NaN) * FeetToMm;
                    if (double.IsNaN(measured) || Math.Abs(measured - p.Item.ValueMm) > AreaDimensionValueToleranceMm)
                    {
                        sub.RollBack();
                        result.DimensionNotes.Add($"{label}：建立後量到 {measured:F1} mm，與預期 {p.Item.ValueMm:F1} mm 不符，已移除");
                        continue;
                    }
                    var entity = new Entity(schema);
                    entity.Set("AreaUniqueId", drawing.Area.UniqueId);
                    entity.Set("Fingerprint", drawing.Fingerprint);
                    dim.SetEntity(entity);
                    sub.Commit();
                    result.DimensionsCreated++;
                    result.Pending.Add(new PendingDimension { Dim = dim, ExpectedMm = p.Item.ValueMm, Label = label });
                    // 專用類型在第一個成功的尺寸之後、自己的 SubTransaction 內建立，不會跟著某個失敗的尺寸一起還原
                    if (p.Item.IsRadius) TryApplyAreaDimensionType(doc, dim, AreaRadialDimensionTypeName);
                    else if (areaType == null && !result.TypeTried)
                    {
                        result.TypeTried = true;
                        areaType = TryApplyAreaDimensionType(doc, dim, AreaDimensionTypeName);
                    }
                }
                catch (Exception ex)
                {
                    if (sub.IsValidObject && sub.GetStatus() == TransactionStatus.Started) sub.RollBack();
                    result.DimensionNotes.Add($"{label}：{ex.Message}");
                }
            }
        }

        private static Dimension CreateLinearDimension(Document doc, ViewPlan view, AreaDimensionPlan.Placement p, List<Curve> curves,
            Func<double[], Reference> endpoint, Func<double[], XYZ> at, double tol, ref DimensionType areaType, out string skip)
        {
            skip = null;
            Reference a = endpoint(p.PointA), b;
            if (p.Item.Role == "矢高")
            {
                // 頂點在弧上，沒有端點可以參照：改量弦線到弧本身。這條路徑未經實機驗證，失敗就略過
                b = null;
                Reference chord = null;
                foreach (Curve c in curves.OfType<Line>())
                {
                    XYZ s = c.GetEndPoint(0), e = c.GetEndPoint(1);
                    Func<double[], XYZ, bool> near = (q, x) => Math.Abs(x.X - q[0] / FeetToMm) <= tol && Math.Abs(x.Y - q[1] / FeetToMm) <= tol;
                    if ((near(p.Item.B1, s) && near(p.Item.B2, e)) || (near(p.Item.B1, e) && near(p.Item.B2, s))) { chord = c.Reference; break; }
                }
                XYZ apex = at(p.PointB);
                foreach (Arc arc in curves.OfType<Arc>())
                {
                    IntersectionResult hit = arc.Project(apex);
                    if (hit != null && hit.Distance <= tol) { b = arc.Reference; break; }
                }
                a = chord;
                if (a == null || b == null) { skip = "矢高：找不到弦線或弧可參照，請手動標註"; return null; }
            }
            else
            {
                b = endpoint(p.PointB);
                if (a == null || b == null)
                {
                    skip = $"找不到端點可以參照（{(a == null ? "起點" : "終點")} {(a == null ? p.PointA : p.PointB)[0]:F0},{(a == null ? p.PointA : p.PointB)[1]:F0}）";
                    return null;
                }
            }
            var refs = new ReferenceArray();
            refs.Append(a);
            refs.Append(b);
            Line dimLine = Line.CreateBound(at(p.LineStart), at(p.LineEnd));
            Dimension dim = null;
            if (areaType != null)
            {
                try { dim = doc.Create.NewDimension(view, dimLine, refs, areaType); }
                catch (Autodesk.Revit.Exceptions.ArgumentException) { dim = null; }
            }
            if (dim == null)
            {
                dim = doc.Create.NewDimension(view, dimLine, refs);
            }
            return dim;
        }

        /// <summary>
        /// 取得專用尺寸類型：已存在就沿用（不更新它）；否則複製這個尺寸自己的類型（複製別的類型會被拒），設成公尺、三位小數、四捨五入並顯示單位。
        /// 任何一步失敗都只回傳 null 並保留預設類型：尺寸照建，只是顯示用專案單位。
        /// </summary>
        private static DimensionType TryApplyAreaDimensionType(Document doc, Dimension dim, string typeName)
        {
            using (var sub = new SubTransaction(doc))
            {
                try
                {
                    sub.Start();
                    DimensionType type = EnsureAreaDimensionType(doc, dim, typeName);
                    if (type == null) { sub.RollBack(); return null; }
                    sub.Commit();
                    return type;
                }
                catch (Exception)
                {
                    if (sub.IsValidObject && sub.GetStatus() == TransactionStatus.Started) sub.RollBack();
                    return null;
                }
            }
        }

        /// <summary>公尺三位小數、不帶單位符號、淺灰最細線；線性尺寸另把延伸線的延伸與間隙設為 0。設不到的項目略過。</summary>
        private static void ConfigureAreaDimensionType(DimensionType type, string typeName)
        {
            try
            {
                var plain = new FormatOptions(UnitTypeId.Meters, new ForgeTypeId()) { Accuracy = 0.001, RoundingMethod = RoundingMethod.Nearest, SuppressTrailingZeros = true };
                type.SetUnitsFormatOptions(plain);
            }
            catch (Exception)
            {
                try { type.SetUnitsFormatOptions(new FormatOptions(UnitTypeId.Meters, SymbolTypeId.Meter) { Accuracy = 0.001, RoundingMethod = RoundingMethod.Nearest, SuppressTrailingZeros = true }); }
                catch (Exception) { }
            }
            LightenDimensionType(type);
            if (typeName == AreaDimensionTypeName) TightenDimensionType(type);
        }

        private static DimensionType EnsureAreaDimensionType(Document doc, Dimension dim, string typeName)
        {
            DimensionType existing = new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>()
                .FirstOrDefault(t => t.Name == typeName && t.FamilyName == dim.DimensionType.FamilyName);
            try
            {
                if (existing == null) existing = (DimensionType)dim.DimensionType.Duplicate(typeName);
                // 每次都套用：這個類型由本工具管理（要自訂樣式請另建類型），舊版建出來的也會跟著更新
                ConfigureAreaDimensionType(existing, typeName);
                dim.DimensionType = existing;
                return existing;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;
            }
        }

        private static Dimension CreateRadiusDimension(Document doc, ViewPlan view, AreaDimensionPlan.Placement p, List<CurveElement> boundary, double tol, out string skip)
        {
            skip = null;
#if REVIT2025_OR_GREATER
            double radius = p.Item.ValueMm / FeetToMm;
            foreach (CurveElement e in boundary)
            {
                Arc arc = e.GeometryCurve as Arc;
                if (arc == null) continue;
                if (Math.Abs(arc.Radius - radius) > tol) continue;
                if (Math.Abs(arc.Center.X - p.PointA[0] / FeetToMm) > tol || Math.Abs(arc.Center.Y - p.PointA[1] / FeetToMm) > tol) continue;
                return RadialDimension.Create(doc, view, arc.Reference, false);
            }
            skip = "找不到圓心與半徑相符的面積邊界弧可標徑向尺寸，請手動標註";
            return null;
#else
            skip = "此 Revit 版本沒有 RadialDimension.Create，半徑請手動標註";
            return null;
#endif
        }
    }
}
