using System;
using System.Collections.Generic;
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
    public partial class CommandExecutor
    {
        /// <summary>
        /// 讀取當前選取的細部線 (Detail Lines) 作為排版可用空間 Bounding Box 並暫存
        /// </summary>
        private object SetLayoutBoundary(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            ViewSheet activeSheet = doc.ActiveView as ViewSheet;

            if (activeSheet == null)
            {
                return new { Success = false, Message = "請先切換至圖紙 (Sheet) 視圖，並選取您所繪製的細部線範圍。" };
            }

            var uidoc = _uiApp.ActiveUIDocument;
            var selection = uidoc.Selection.GetElementIds();

            if (selection == null || selection.Count == 0)
            {
                return new { Success = false, Message = "尚未選取任何元件。請先選取圖紙上繪製的細部線範圍。" };
            }

            List<DetailCurve> detailCurves = new List<DetailCurve>();
            foreach (var id in selection)
            {
                Element elem = doc.GetElement(id);
                if (elem is DetailCurve dc)
                {
                    detailCurves.Add(dc);
                }
            }

            if (detailCurves.Count == 0)
            {
                return new { Success = false, Message = "選取的元件中不包含任何細部線 (Detail Lines)。" };
            }

            double minX = double.MaxValue, minY = double.MaxValue, minZ = 0;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = 0;
            bool hasPoints = false;

            foreach (var dc in detailCurves)
            {
                Curve curve = dc.GeometryCurve;
                if (curve == null) continue;

                XYZ p0 = curve.GetEndPoint(0);
                XYZ p1 = curve.GetEndPoint(1);

                minX = Math.Min(minX, Math.Min(p0.X, p1.X));
                minY = Math.Min(minY, Math.Min(p0.Y, p1.Y));
                maxX = Math.Max(maxX, Math.Max(p0.X, p1.X));
                maxY = Math.Max(maxY, Math.Max(p0.Y, p1.Y));
                hasPoints = true;
            }

            if (!hasPoints)
            {
                return new { Success = false, Message = "無法從選取的細部線中讀取幾何端點。" };
            }

            // 更新快取
            _cachedLayoutBoundary = new BoundingBoxXYZ();
            _cachedLayoutBoundary.Min = new XYZ(minX, minY, minZ);
            _cachedLayoutBoundary.Max = new XYZ(maxX, maxY, maxZ);
            _cachedSourceSheetId = activeSheet.Id;
            _cachedLayoutDocKey = GetLayoutDocKey(doc);

            // 尋找圖紙上的 Titleblock (圖框)
            Element titleBlock = new FilteredElementCollector(doc, activeSheet.Id)
                .OfCategory(BuiltInCategory.OST_TitleBlocks)
                .FirstOrDefault();

            if (titleBlock != null)
            {
                _cachedTitleBlockId = titleBlock.GetTypeId();
            }
            else
            {
                _cachedTitleBlockId = ElementId.InvalidElementId;
            }

            double widthMm = (maxX - minX) * 304.8;
            double heightMm = (maxY - minY) * 304.8;

            return new
            {
                Success = true,
                Message = "成功讀取並快取排版邊界！",
                SheetName = activeSheet.Name,
                SheetId = activeSheet.Id.GetIdValue(),
                SheetNumber = activeSheet.SheetNumber,
                MinXMm = Math.Round(minX * 304.8, 1),
                MinYMm = Math.Round(minY * 304.8, 1),
                MaxXMm = Math.Round(maxX * 304.8, 1),
                MaxYMm = Math.Round(maxY * 304.8, 1),
                WidthMm = Math.Round(widthMm, 1),
                HeightMm = Math.Round(heightMm, 1),
                HasTitleBlock = _cachedTitleBlockId != ElementId.InvalidElementId
            };
        }

        /// <summary>
        /// 輔助結構：儲存視圖的排版結果
        /// </summary>
        private class ViewportPlacement
        {
            public ElementId ViewId { get; set; }
            public string ViewName { get; set; }
            public XYZ Center { get; set; }
            public double WidthMm { get; set; }
            public double HeightMm { get; set; }
        }

        /// <summary>
        /// 自動排版並生成圖紙放置視埠 (里程碑 2 實作)
        /// </summary>
        private static string GetLayoutDocKey(Document d)
        {
            return string.IsNullOrEmpty(d.PathName) ? d.Title : d.PathName;
        }

        private object AutoLayoutSheets(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;

            if (_cachedLayoutBoundary == null || _cachedSourceSheetId == null)
            {
                return new { Success = false, Message = "尚未設定排版邊界。請先使用 set_layout_boundary 設定可用範圍。" };
            }

            // 邊界快取為程序層級狀態：確認仍屬於目前文件，且來源圖紙仍存在
            if (_cachedLayoutDocKey != GetLayoutDocKey(doc) || !(doc.GetElement(_cachedSourceSheetId) is ViewSheet))
            {
                return new { Success = false, Message = "排版邊界屬於其他文件，或來源圖紙已不存在。請在目前文件重新執行 set_layout_boundary 設定可用範圍。" };
            }

            // 讀取待排版視圖 ID 陣列
            JArray viewIdsArray = parameters["viewIds"] as JArray;
            if (viewIdsArray == null || viewIdsArray.Count == 0)
            {
                return new { Success = false, Message = "未提供有效的 viewIds 參數。" };
            }

            List<ElementId> viewIds = new List<ElementId>();
            foreach (var token in viewIdsArray)
            {
                try
                {
                    IdType idVal = token.Value<IdType>();
                    viewIds.Add(idVal.ToElementId());
                }
                catch
                {
                    // 忽略無效 ID
                }
            }

            if (viewIds.Count == 0)
            {
                return new { Success = false, Message = "無有效的視圖 ID 可供排版。" };
            }

            // ★ 修正 1：依視圖名稱末尾的剖面編號排序 (自然數字排序)
            viewIds = viewIds
                .OrderBy(id =>
                {
                    View v = doc.GetElement(id) as View;
                    if (v == null) return int.MaxValue;
                    var match = System.Text.RegularExpressions.Regex.Match(v.Name, @"(\d+)\s*$");
                    return match.Success ? int.Parse(match.Groups[1].Value) : int.MaxValue;
                })
                .ToList();

            // 可用空間大小 (mm)
            double minXMm = _cachedLayoutBoundary.Min.X * 304.8;
            double maxXMm = _cachedLayoutBoundary.Max.X * 304.8;
            double minYMm = _cachedLayoutBoundary.Min.Y * 304.8;
            double maxYMm = _cachedLayoutBoundary.Max.Y * 304.8;
            double boundaryWidthMm = maxXMm - minXMm;
            double boundaryHeightMm = maxYMm - minYMm;

            // 視圖間距 (Margin)：裝箱時每個真實框各再膨脹半個間距，保證彼此與邊界間距。
            //   可由參數覆寫以現場微調密度：colMarginMm=欄(水平)間距、rowMarginMm=列(垂直)間距。
            double H_MARGIN_MM = parameters["colMarginMm"]?.Value<double>() ?? 10.0; // 水平視圖間距 (mm)
            double V_MARGIN_MM = parameters["rowMarginMm"]?.Value<double>() ?? 15.0; // 垂直行間距 (mm)
            const double FALLBACK_FOOTPRINT_MM = 60.0;    // 量測失敗時的標題寬後備值 (mm)

            var errors = new List<string>();

            // ================================================
            // 量測 pass：把每個視圖暫時放上來源圖紙，設好標題(氣泡對齊裁剪框左緣 + 線長=名稱寬)，
            //   Regenerate 後以真實 GetBoxOutline 讀「含標題的實際佔用框」，再刪除暫時視埠。
            //   之後裝箱一律以真實框計算 → 從源頭杜絕重疊(不再靠估計值)。
            // ================================================
            // 既有視埠視為已佔用空間：收集第一張目標圖紙（來源圖紙）上與邊界相交的視埠
            //   (視埠框 ∪ 標題框，與量測 pass 同一真實框量法)，轉為裝箱座標 (左上為原點、y 向下)，
            //   並各向外膨脹半個間距，使新視圖與既有視埠保持與彼此相同的間距。
            var occupied = new List<double[]>();
            int existingViewportsOnSheet = 0;
            {
                ViewSheet srcSheetForOcc = doc.GetElement(_cachedSourceSheetId) as ViewSheet;
                if (srcSheetForOcc != null)
                {
                    foreach (ElementId evpId in srcSheetForOcc.GetAllViewports())
                    {
                        Viewport evp = doc.GetElement(evpId) as Viewport;
                        if (evp == null) continue;
                        try
                        {
                            Outline eb = evp.GetBoxOutline();
                            double eMinX = eb.MinimumPoint.X, eMinY = eb.MinimumPoint.Y;
                            double eMaxX = eb.MaximumPoint.X, eMaxY = eb.MaximumPoint.Y;
                            try
                            {
                                Outline el = evp.GetLabelOutline();
                                if (el != null)
                                {
                                    eMinX = Math.Min(eMinX, el.MinimumPoint.X);
                                    eMinY = Math.Min(eMinY, el.MinimumPoint.Y);
                                    eMaxX = Math.Max(eMaxX, el.MaximumPoint.X);
                                    eMaxY = Math.Max(eMaxY, el.MaximumPoint.Y);
                                }
                            }
                            catch { }

                            double rx0 = eMinX * 304.8 - minXMm - H_MARGIN_MM / 2.0;
                            double rx1 = eMaxX * 304.8 - minXMm + H_MARGIN_MM / 2.0;
                            double ry0 = maxYMm - eMaxY * 304.8 - V_MARGIN_MM / 2.0;
                            double ry1 = maxYMm - eMinY * 304.8 + V_MARGIN_MM / 2.0;
                            double cx0 = Math.Max(0, rx0), cy0 = Math.Max(0, ry0);
                            double cx1 = Math.Min(boundaryWidthMm, rx1), cy1 = Math.Min(boundaryHeightMm, ry1);
                            if (cx1 - cx0 <= 1e-6 || cy1 - cy0 <= 1e-6) continue; // 與邊界不相交
                            occupied.Add(new double[] { cx0, cy0, cx1 - cx0, cy1 - cy0 });
                            existingViewportsOnSheet++;
                        }
                        catch { }
                    }
                }
            }

            var packItems = new List<PackItem>();
            using (Transaction tMeasure = new Transaction(doc, "量測視埠佔用尺寸"))
            {
                tMeasure.Start();
                var temps = new List<(Viewport Vp, PackItem Pi)>();

                foreach (var viewId in viewIds)
                {
                    View view = doc.GetElement(viewId) as View;
                    if (view == null || view.IsTemplate)
                    {
                        errors.Add($"ID {viewId} 不是有效的視圖或為視圖樣板。");
                        continue;
                    }
                    if (!Viewport.CanAddViewToSheet(doc, _cachedSourceSheetId, view.Id))
                    {
                        errors.Add($"視圖 '{view.Name}' (ID {view.Id}) 已放置於其他圖紙，無法重複放置。");
                        continue;
                    }
                    BoundingBoxXYZ cropBox = view.CropBox;
                    if (cropBox == null)
                    {
                        errors.Add($"無法取得視圖 '{view.Name}' 的 CropBox。");
                        continue;
                    }
                    double scale = view.Scale > 0 ? view.Scale : 1;
                    double viewWmm = ((cropBox.Max.X - cropBox.Min.X) * 304.8) / scale;
                    double viewHmm = ((cropBox.Max.Y - cropBox.Min.Y) * 304.8) / scale;

                    Viewport tvp = Viewport.Create(doc, _cachedSourceSheetId, view.Id, XYZ.Zero);
                    temps.Add((tvp, new PackItem { ViewId = viewId, View = view, ViewW = viewWmm, ViewH = viewHmm }));
                }

                // (1) 線長先設 0，量「氣泡 + 名稱」純文字寬度
                doc.Regenerate();
                foreach (var (tvp, pi) in temps)
                {
                    try { tvp.LabelLineLength = 0; } catch { }
                }
                doc.Regenerate();

                // (2) 設定標題線長 = 名稱寬、氣泡對齊裁剪框左緣，並記錄以供正式放置沿用
                foreach (var (tvp, pi) in temps)
                {
                    double lineLenFt = FALLBACK_FOOTPRINT_MM / 304.8;
                    double labelDxFt = 0;
                    try
                    {
                        Outline lbl0 = tvp.GetLabelOutline();
                        if (lbl0 != null)
                        {
                            lineLenFt = lbl0.MaximumPoint.X - lbl0.MinimumPoint.X;
                            XYZ bc = tvp.GetBoxCenter();
                            double cropLeftFt = bc.X - (pi.ViewW / 304.8) / 2.0;
                            labelDxFt = cropLeftFt - lbl0.MinimumPoint.X;
                        }
                    }
                    catch { }
                    pi.LineLenFt = lineLenFt;
                    pi.LabelDxFt = labelDxFt;
                    try
                    {
                        tvp.LabelLineLength = lineLenFt;
                        XYZ cur = tvp.LabelOffset ?? XYZ.Zero;
                        tvp.LabelOffset = new XYZ(cur.X + labelDxFt, cur.Y, 0);
                    }
                    catch { }
                }

                // (3) 標題定案後，量「視埠框 GetBoxOutline ∪ 標題框 GetLabelOutline」的聯集
                //     作為真實佔用範圍。GetBoxOutline 不含標題 label，長名稱窄視圖的標題會伸出
                //     視埠框；不取聯集則裝箱不替標題預留空間 → 標題出界。
                doc.Regenerate();
                foreach (var (tvp, pi) in temps)
                {
                    bool ok = false;
                    double uMinX = 0, uMinY = 0, uMaxX = 0, uMaxY = 0, bcX = 0, bcY = 0;
                    try
                    {
                        Outline box = tvp.GetBoxOutline();
                        XYZ bc = tvp.GetBoxCenter();
                        uMinX = box.MinimumPoint.X; uMinY = box.MinimumPoint.Y;
                        uMaxX = box.MaximumPoint.X; uMaxY = box.MaximumPoint.Y;
                        bcX = bc.X; bcY = bc.Y;
                        try
                        {
                            Outline lbl = tvp.GetLabelOutline();
                            if (lbl != null)
                            {
                                uMinX = Math.Min(uMinX, lbl.MinimumPoint.X);
                                uMinY = Math.Min(uMinY, lbl.MinimumPoint.Y);
                                uMaxX = Math.Max(uMaxX, lbl.MaximumPoint.X);
                                uMaxY = Math.Max(uMaxY, lbl.MaximumPoint.Y);
                            }
                        }
                        catch { }
                        ok = true;
                    }
                    catch { }

                    if (ok)
                    {
                        pi.RealWmm = (uMaxX - uMinX) * 304.8;
                        pi.RealHmm = (uMaxY - uMinY) * 304.8;
                        // box 中心相對聯集框左上的位移 → 放置時把聯集框(含標題)對位到格子
                        pi.BoxDxFromUnionLeftMm = (bcX - uMinX) * 304.8;
                        pi.BoxDyFromUnionTopMm = (uMaxY - bcY) * 304.8;
                    }
                    else
                    {
                        pi.RealWmm = pi.ViewW;
                        pi.RealHmm = pi.ViewH;
                        pi.BoxDxFromUnionLeftMm = pi.ViewW / 2.0;
                        pi.BoxDyFromUnionTopMm = pi.ViewH / 2.0;
                    }
                    pi.PackW = pi.RealWmm + H_MARGIN_MM;
                    pi.PackH = pi.RealHmm + V_MARGIN_MM;

                    if (pi.PackW > boundaryWidthMm || pi.PackH > boundaryHeightMm)
                    {
                        errors.Add($"視圖 '{pi.View.Name}' 佔用範圍 ({Math.Round(pi.RealWmm)}×{Math.Round(pi.RealHmm)} mm，含標題) 超過排版邊界，已跳過。");
                        continue;
                    }
                    packItems.Add(pi);
                }

                // 刪除量測用暫時視埠
                foreach (var (tvp, _) in temps)
                {
                    try { doc.Delete(tvp.Id); } catch { }
                }

                tMeasure.Commit();
            }

            // ================================================
            // 第二階段：外層貪婪(號段連續) + 內層 MaxRects 裝箱 (domain §3.3)
            //   packItems 已依剖面編號排序 → 依序消費即保證同紙號段連續
            // ================================================
            var sheetSets = new List<List<PackItem>>();
            var sheetPlacements = new List<List<(PackItem item, double x, double y)>>();

            int idx = 0;
            while (idx < packItems.Count)
            {
                var current = new List<PackItem>();
                List<(PackItem, double, double)> currentPlacement = null;

                int k = idx;
                while (k < packItems.Count)
                {
                    var trial = new List<PackItem>(current) { packItems[k] };
                    var res = TryPackMaxRects(trial, boundaryWidthMm, boundaryHeightMm, sheetSets.Count == 0 ? occupied : null);
                    if (res != null)
                    {
                        // 可行 → 保留，繼續拿下一個編號
                        current = trial;
                        currentPlacement = res;
                        k++;
                    }
                    else
                    {
                        // 不可行 → 收掉這張紙 (方案 A：嚴格號段連續，允許提早結束)
                        break;
                    }
                }

                if (current.Count == 0 && sheetSets.Count == 0 && occupied.Count > 0)
                {
                    // 現有圖紙的剩餘空間放不下任何視圖 → 第一張留空 (不放置)，視圖改放新圖紙
                    sheetSets.Add(current);
                    sheetPlacements.Add(new List<(PackItem, double, double)>());
                    continue;
                }

                if (current.Count == 0)
                {
                    // 單一視圖連空白紙都放不下 (理論上已被上面尺寸檢查攔下，此為保險)
                    errors.Add($"視圖 '{packItems[idx].View.Name}' 無法放入排版邊界，已跳過。");
                    idx++;
                    continue;
                }

                sheetSets.Add(current);
                sheetPlacements.Add(currentPlacement);
                idx += current.Count;
            }

            // ================================================
            // 第三階段：末尾平衡 (domain §3.5)
            //   最後一張填充率 < 50% → 重分末尾兩張，使兩張填充率盡量平均
            //   (級聯重分為後續增強，目前實作兩張版)
            // ================================================
            double boundaryArea = boundaryWidthMm * boundaryHeightMm;
            System.Func<List<PackItem>, double> fill =
                s => (boundaryArea <= 0) ? 0 : s.Sum(p => p.PackW * p.PackH) / boundaryArea;
            const double FILL_THRESHOLD = 0.5;

            if (sheetSets.Count >= 2 && fill(sheetSets[sheetSets.Count - 1]) < FILL_THRESHOLD)
            {
                int a = sheetSets.Count - 2;
                int b = sheetSets.Count - 1;

                // 合併末尾兩張的連續號段 (外層依序消費 → combined 仍為連續)
                var combined = new List<PackItem>(sheetSets[a]);
                combined.AddRange(sheetSets[b]);

                double currentMin = Math.Min(fill(sheetSets[a]), fill(sheetSets[b]));
                double bestMinFill = currentMin;
                List<PackItem> bestFirst = null, bestSecond = null;
                List<(PackItem, double, double)> bestFirstPl = null, bestSecondPl = null;

                // 在連續號段中尋找切點，兩張皆可行且 min(填充率) 最大
                for (int p = 1; p < combined.Count; p++)
                {
                    var first = combined.GetRange(0, p);
                    var second = combined.GetRange(p, combined.Count - p);

                    var pf = TryPackMaxRects(first, boundaryWidthMm, boundaryHeightMm, a == 0 ? occupied : null);
                    if (pf == null) continue;
                    var ps = TryPackMaxRects(second, boundaryWidthMm, boundaryHeightMm, null);
                    if (ps == null) continue;

                    double mf = Math.Min(fill(first), fill(second));
                    if (mf > bestMinFill + 1e-6)
                    {
                        bestMinFill = mf;
                        bestFirst = first; bestSecond = second;
                        bestFirstPl = pf; bestSecondPl = ps;
                    }
                }

                if (bestFirst != null)
                {
                    sheetSets[a] = bestFirst; sheetSets[b] = bestSecond;
                    sheetPlacements[a] = bestFirstPl; sheetPlacements[b] = bestSecondPl;
                }
            }

            // ================================================
            // 放置 pass：把裝箱結果 (膨脹矩形左上角) → 真實框 box 中心，建立圖紙與視埠，
            //   並沿用量測階段定案的標題線長與氣泡對齊位移。
            // ================================================
            var createdSheets = new List<string>();
            int newSheetCount = 0;
            var placedViewports = new List<string>();
            // 放置後需以 SetBoxCenter 校正的視埠 (含標題的真實框中心 → 目標格子中心)
            var toRecenter = new List<(Viewport Vp, XYZ Center)>();

            using (Transaction trans = new Transaction(doc, "自動排版出圖"))
            {
                trans.Start();
                try
                {
                    ViewSheet sourceSheet = doc.GetElement(_cachedSourceSheetId) as ViewSheet;
                    string currentSheetNumber = sourceSheet?.SheetNumber ?? "A-101";
                    string currentSheetName = sourceSheet?.Name ?? "剖面圖紙";

                    for (int s = 0; s < sheetSets.Count; s++)
                    {
                        if (sheetPlacements[s].Count == 0) continue;

                        ElementId targetSheetId;
                        if (s == 0)
                        {
                            // 第一頁直接使用目前設定範圍的來源圖紙
                            targetSheetId = _cachedSourceSheetId;
                            createdSheets.Add($"{currentSheetNumber} — {currentSheetName} [現有圖紙]");
                        }
                        else
                        {
                            // 圖號與名稱遵循同一規則 (domain §3.4)：延續尾端整數 (保留位數補零)，
                            //   無尾端整數則附加 -1；圖號另外跳過專案內已存在者。名稱不檢查重複。
                            currentSheetNumber = IncrementString(currentSheetNumber);
                            int safetyCounter = 0;
                            while (IsSheetNumberExists(doc, currentSheetNumber) && safetyCounter < 1000)
                            {
                                currentSheetNumber = IncrementString(currentSheetNumber);
                                safetyCounter++;
                            }

                            ViewSheet newSheet = ViewSheet.Create(doc, _cachedTitleBlockId);
                            newSheet.SheetNumber = currentSheetNumber;
                            currentSheetName = IncrementString(currentSheetName);
                            newSheet.Name = currentSheetName;
                            createdSheets.Add($"{newSheet.SheetNumber} — {newSheet.Name} [新增圖紙]");
                            newSheetCount++;
                            targetSheetId = newSheet.Id;
                        }

                        foreach (var (item, xTL, yTL) in sheetPlacements[s])
                        {
                            // 膨脹矩形左上 → 聯集框(含標題)左上(內縮半間距) → 用 box 相對聯集左上的
                            //   位移換算 box 中心。SetBoxCenter 移動的是整個視埠(視埠框+標題一起)，
                            //   故聯集框會剛好落在格子內，標題不出界。
                            double absLeftMm = minXMm + xTL;
                            double absTopMm = maxYMm - yTL;
                            double cellLeftMm = absLeftMm + H_MARGIN_MM / 2.0;
                            double cellTopMm = absTopMm - V_MARGIN_MM / 2.0;
                            double boxCenterXMm = cellLeftMm + item.BoxDxFromUnionLeftMm;
                            double boxCenterYMm = cellTopMm - item.BoxDyFromUnionTopMm;
                            XYZ center = new XYZ(boxCenterXMm / 304.8, boxCenterYMm / 304.8, 0);

                            if (!Viewport.CanAddViewToSheet(doc, targetSheetId, item.ViewId))
                            {
                                errors.Add($"無法將視圖 '{item.View.Name}' (ID {item.ViewId}) 放置到圖紙 ({currentSheetNumber})。");
                                continue;
                            }

                            Viewport vp = Viewport.Create(doc, targetSheetId, item.ViewId, center);
                            // 沿用量測階段定案的標題線長與氣泡對齊位移 (皆為相對值，與位置無關)
                            try
                            {
                                vp.LabelLineLength = item.LineLenFt;
                                XYZ cur = vp.LabelOffset ?? XYZ.Zero;
                                vp.LabelOffset = new XYZ(cur.X + item.LabelDxFt, cur.Y, 0);
                            }
                            catch { /* 標題不可調則略過，不影響放置 */ }

                            // 標題移動後整個框會偏移 → 記下目標中心，稍後 Regenerate 再 SetBoxCenter 校正
                            toRecenter.Add((vp, center));
                            placedViewports.Add($"視圖 '{item.View.Name}' ➜ 圖紙 ({currentSheetNumber})");
                        }
                    }

                    // 標題調整會改變含標題的框範圍 → Regenerate 後用 SetBoxCenter 把「含標題的真實框」
                    //   精準對位到裝箱算好的格子中心，避免出界或錯位留縫。
                    doc.Regenerate();
                    foreach (var (vp, c) in toRecenter)
                    {
                        try { vp.SetBoxCenter(c); } catch { }
                    }

                    trans.Commit();
                }
                catch (Exception ex)
                {
                    trans.RollBack();
                    return new { Success = false, Message = $"自動排版過程中發生錯誤已復原，錯誤原因：{ex.Message}" };
                }
            }

            return new
            {
                Success = true,
                Message = "自動排版出圖成功！",
                TotalPagesCreated = newSheetCount,
                SheetsUsed = createdSheets.Count,
                CreatedSheets = createdSheets,
                PlacedViewports = placedViewports,
                ExistingViewportsOnSheet = existingViewportsOnSheet,
                Errors = errors
            };
        }

        /// <summary>
        /// 輔助結構：待裝箱視圖 (含本體尺寸與膨脹後尺寸)
        /// </summary>
        private class PackItem
        {
            public ElementId ViewId { get; set; }
            public View View { get; set; }
            public double ViewW { get; set; }   // 視圖本體寬 (mm)
            public double ViewH { get; set; }   // 視圖本體高 (mm)
            public double PackW { get; set; }   // 膨脹矩形寬 (真實框+間距，mm)
            public double PackH { get; set; }   // 膨脹矩形高 (mm)
            public double RealWmm { get; set; } // 量測到的真實佔用範圍寬 (視埠框 ∪ 標題框，mm)
            public double RealHmm { get; set; } // 量測到的真實佔用範圍高 (mm)
            public double LineLenFt { get; set; } // 標題線長度 (ft，= 氣泡+名稱寬)
            public double LabelDxFt { get; set; } // 氣泡對齊裁剪框左緣的相對位移 (ft)
            public double BoxDxFromUnionLeftMm { get; set; } // box 中心相對聯集框左緣的位移 (mm)
            public double BoxDyFromUnionTopMm { get; set; }  // box 中心相對聯集框上緣的位移 (mm)
        }

        /// <summary>
        /// 內層二維裝箱：MaxRects (Best Short Side Fit)。
        /// 在 W×H 邊界內對 items 的膨脹矩形求無重疊放置。
        /// 尺寸由大到小 (FFD) 排序放置；全部放入回傳各矩形左上角座標，任一放不下回傳 null。
        /// 座標系：(0,0)=左上，x 向右、y 向下。
        /// </summary>
        private List<(PackItem item, double x, double y)> TryPackMaxRects(List<PackItem> items, double W, double H, List<double[]> occupied = null)
        {
            // 嘗試多種排序，任一可行即回傳 → 同一張圖紙盡量多塞、減少不必要的換頁。
            var orders = new List<List<PackItem>>
            {
                items.OrderByDescending(i => i.PackH).ThenByDescending(i => i.PackW).ToList(), // 高度優先
                items.OrderByDescending(i => i.PackW).ThenByDescending(i => i.PackH).ToList(), // 寬度優先
                items.OrderByDescending(i => i.PackW * i.PackH).ToList(),                      // 面積優先
                items.OrderByDescending(i => Math.Max(i.PackW, i.PackH)).ToList(),             // 長邊優先
            };
            foreach (var ord in orders)
            {
                var res = TryPackOnce(ord, W, H, occupied);
                if (res != null) return res;
            }
            return null;
        }

        /// <summary>
        /// 單一排序下的 MaxRects (BSSF) 放置。ordered 為已排序清單；
        /// 全部放入回傳各矩形左上角座標，任一放不下回傳 null。座標系 (0,0)=左上。
        /// </summary>
        private List<(PackItem item, double x, double y)> TryPackOnce(List<PackItem> ordered, double W, double H, List<double[]> occupied = null)
        {
            const double EPS = 1e-6;

            // 剩餘空矩形集：每個 = {x, y, w, h}
            var free = new List<double[]> { new double[] { 0, 0, W, H } };
            // 既有視埠視為已放置的矩形：先從空矩形集中切除
            if (occupied != null)
            {
                foreach (var occ in occupied)
                    free = PruneContained(SplitFreeRects(free, occ, EPS), EPS);
            }
            var result = new List<(PackItem, double, double)>();

            foreach (var it in ordered)
            {
                // 以 BSSF 挑選最佳空矩形
                int bestIdx = -1;
                double bestShort = double.MaxValue, bestLong = double.MaxValue;
                for (int r = 0; r < free.Count; r++)
                {
                    double fw = free[r][2], fh = free[r][3];
                    if (it.PackW <= fw + EPS && it.PackH <= fh + EPS)
                    {
                        double leftH = fw - it.PackW;
                        double leftV = fh - it.PackH;
                        double shortS = Math.Min(leftH, leftV);
                        double longS = Math.Max(leftH, leftV);
                        if (shortS < bestShort - EPS ||
                            (Math.Abs(shortS - bestShort) <= EPS && longS < bestLong - EPS))
                        {
                            bestShort = shortS; bestLong = longS; bestIdx = r;
                        }
                    }
                }
                if (bestIdx < 0) return null; // 放不下 → 不可行

                double px = free[bestIdx][0], py = free[bestIdx][1];
                var placed = new double[] { px, py, it.PackW, it.PackH };
                result.Add((it, px, py));

                var newFree = SplitFreeRects(free, placed, EPS);
                free = PruneContained(newFree, EPS);
            }

            return result;
        }

        /// <summary>MaxRects 分割：切除所有與 placed 重疊的空矩形，回傳新的空矩形集 (未剪枝)</summary>
        private List<double[]> SplitFreeRects(List<double[]> free, double[] placed, double EPS)
        {
            var newFree = new List<double[]>();
            foreach (var fr in free)
            {
                if (Overlaps(fr, placed, EPS))
                {
                    double fx = fr[0], fy = fr[1], fW = fr[2], fH = fr[3];
                    if (placed[1] > fy + EPS)
                        newFree.Add(new double[] { fx, fy, fW, placed[1] - fy });
                    if (placed[1] + placed[3] < fy + fH - EPS)
                        newFree.Add(new double[] { fx, placed[1] + placed[3], fW, (fy + fH) - (placed[1] + placed[3]) });
                    if (placed[0] > fx + EPS)
                        newFree.Add(new double[] { fx, fy, placed[0] - fx, fH });
                    if (placed[0] + placed[2] < fx + fW - EPS)
                        newFree.Add(new double[] { placed[0] + placed[2], fy, (fx + fW) - (placed[0] + placed[2]), fH });
                }
                else
                {
                    newFree.Add(fr);
                }
            }
            return newFree;
        }

        /// <summary>兩矩形是否重疊 (each = {x,y,w,h})</summary>
        private bool Overlaps(double[] a, double[] b, double eps)
        {
            return a[0] < b[0] + b[2] - eps && a[0] + a[2] > b[0] + eps &&
                   a[1] < b[1] + b[3] - eps && a[1] + a[3] > b[1] + eps;
        }

        /// <summary>outer 是否完整包住 inner</summary>
        private bool Contains(double[] outer, double[] inner, double eps)
        {
            return outer[0] <= inner[0] + eps && outer[1] <= inner[1] + eps &&
                   outer[0] + outer[2] >= inner[0] + inner[2] - eps &&
                   outer[1] + outer[3] >= inner[1] + inner[3] - eps;
        }

        /// <summary>移除被其他空矩形完整包含的冗餘矩形</summary>
        private List<double[]> PruneContained(List<double[]> rects, double eps)
        {
            var keep = new List<double[]>();
            for (int i = 0; i < rects.Count; i++)
            {
                // 略過退化 (近零面積) 矩形
                if (rects[i][2] <= eps || rects[i][3] <= eps) continue;

                bool contained = false;
                for (int j = 0; j < rects.Count; j++)
                {
                    if (i == j) continue;
                    if (Contains(rects[j], rects[i], eps))
                    {
                        // 兩者互相包含 (相同矩形) 時只留索引較小者
                        bool reverse = Contains(rects[i], rects[j], eps);
                        if (!reverse || j < i) { contained = true; break; }
                    }
                }
                if (!contained) keep.Add(rects[i]);
            }
            return keep;
        }

        /// <summary>
        /// 輔助方法：檢查圖紙編號是否已存在於專案中
        /// </summary>
        private bool IsSheetNumberExists(Document doc, string sheetNumber)
        {
            return new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSheet))
                .Cast<ViewSheet>()
                .Any(s => s.SheetNumber.Equals(sheetNumber, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 遞增字串尾端的數字群組 (保留前綴)。
        ///   "剖面圖-1" → "剖面圖-2"；"剖面圖-9" → "剖面圖-10"；
        ///   無尾端數字時附加 "-2" (視來源為 -1)。
        /// </summary>
        private string IncrementTrailingNumber(string name)
        {
            if (string.IsNullOrEmpty(name)) return "1";
            var m = System.Text.RegularExpressions.Regex.Match(name, @"^(.*?)(\d+)(\D*)$");
            if (!m.Success)
                return name + "-2";
            string prefix = m.Groups[1].Value;
            string suffix = m.Groups[3].Value;
            if (long.TryParse(m.Groups[2].Value, out long n))
                return prefix + (n + 1) + suffix;
            return name + "-2";
        }
    }
}
