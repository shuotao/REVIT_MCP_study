using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;

namespace RevitMCP.Core
{
    public static class DwgBeamExecutor
    {
        const double FtMm = 304.8;
        const double MmFt = 1.0 / 304.8;
        const double Tol = 5.0;
        const int LabelTimeoutMs = 120000;   // DWG 要先經 ODA 轉檔，大圖超過 20 秒

        public class BeamData
        {
            public XYZ StartPoint { get; set; }
            public XYZ EndPoint { get; set; }
            public XYZ Center { get; set; }
            public double LengthMm { get; set; }
            public double WidthMm { get; set; }
            public bool IsXAligned { get; set; }
            public bool IsYAligned { get; set; }
            public double Angle { get; set; }
        }

        class LabelData
        {
            public string Text; public double X; public double Y; public double RawX; public double RawY;
            // 給了 sizeTableCsv 時才有：查表結果（mm）；Size == false 表示表上查不到
            public bool Size; public double SizeW; public double SizeD; public string SizeSource; public int SizeLine;
        }

        const string BeamNumberParam = "梁號";
        const double OrthoReachMm = 2500.0;   // 與名稱對應模式相同
        const double SizeTolMm = 6.0;         // 與 audit_dwg_import 的 SIZE_TOL 一致

        // 尺寸表模式的回報
        class SizeTableReport
        {
            public readonly List<object> TableMiss = new List<object>();
            public readonly List<object> LabelAmbiguous = new List<object>();
            public readonly List<object> TableDrawingMismatch = new List<object>();
            public readonly List<object> NoLabel = new List<object>();
            public readonly Dictionary<string, int> SizeUse = new Dictionary<string, int>();
            public int Written;
        }

        // 取排名第一的標籤（在 reachMm 內才算），記為已用，再交給 SymFromSizeTable 定尺寸
        static FamilySymbol PickBySizeTable(Document doc, FamilySymbol baseSym, BeamData b, List<(LabelData l, double d)> ranked,
            double reachMm, double defaultDepthMm, string wp, string dp, SizeTableReport rep, HashSet<string> used, out string code)
        {
            code = null;
            if (ranked.Count == 0 || ranked[0].d >= reachMm)
                return SymFromSizeTable(doc, baseSym, b, null, null, 0, defaultDepthMm, wp, dp, rep);
            var pick = ranked[0].l;
            used.Add(LabelKey(pick));
            code = pick.Text;
            (LabelData l, double d)? second = ranked.Count > 1 ? ranked[1] : ((LabelData l, double d)?)null;
            return SymFromSizeTable(doc, baseSym, b, pick, second, ranked[0].d, defaultDepthMm, wp, dp, rep);
        }

        // 一根樑：依已選好的標籤（或 null）定尺寸並取型別。寬深照表；查不到或無標籤時寬取雙線、深取族群預設
        static FamilySymbol SymFromSizeTable(Document doc, FamilySymbol baseSym, BeamData b, LabelData lb,
            (LabelData l, double d)? second, double nearestDistMm, double defaultDepthMm,
            string wp, string dp, SizeTableReport rep)
        {
            var pos = new { x = Math.Round(b.Center.X * FtMm, 1), y = Math.Round(b.Center.Y * FtMm, 1), lengthMm = Math.Round(b.LengthMm) };
            if (lb == null)
            {
                rep.NoLabel.Add(new { pos.x, pos.y, pos.lengthMm, drawingWidth = Math.Round(b.WidthMm) });
                return DwgColumnExecutor.GetOrCreate(doc, baseSym, b.WidthMm, defaultDepthMm, wp, dp);
            }
            string code = lb.Text;
            if (second.HasValue && second.Value.d < 2.0 * nearestDistMm)
                rep.LabelAmbiguous.Add(new { code, other = second.Value.l.Text, distMm = Math.Round(nearestDistMm), otherDistMm = Math.Round(second.Value.d), pos.x, pos.y });

            if (!lb.Size)
            {
                rep.TableMiss.Add(new { code, pos.x, pos.y, drawingWidth = Math.Round(b.WidthMm) });
                return DwgColumnExecutor.GetOrCreate(doc, baseSym, b.WidthMm, defaultDepthMm, wp, dp);
            }
            if (Math.Abs(b.WidthMm - lb.SizeW) > SizeTolMm)
                rep.TableDrawingMismatch.Add(new { code, tableWidth = lb.SizeW, drawingWidth = Math.Round(b.WidthMm), csvLine = lb.SizeLine, pos.x, pos.y });

            string key = $"{code} → {lb.SizeW:F0}x{lb.SizeD:F0} ({lb.SizeSource})";
            rep.SizeUse[key] = rep.SizeUse.TryGetValue(key, out int n) ? n + 1 : 1;
            return DwgColumnExecutor.GetOrCreate(doc, baseSym, lb.SizeW, lb.SizeD, wp, dp);
        }

        public static object GetDwgBeamLayers(Document doc)
        {
            var vp = doc.ActiveView as ViewPlan;
            if (vp == null) throw new Exception("請在平面視圖中執行");

            var cads = new FilteredElementCollector(doc, vp.Id)
                .OfClass(typeof(ImportInstance))
                .Cast<ImportInstance>()
                .ToList();
            if (cads.Count == 0) throw new Exception("目前視圖中找不到任何 CAD 連結或匯入");

            var layerNames = new HashSet<string>();
            // 每圖層線段數：與 CollectLayerLines（preview_dwg_beams 的 rawLineCount）同一收集規則——
            // Line 算 1 段；PolyLine 每個長度 > 0.005 ft 的相鄰頂點算 1 段（零長略過）；其餘幾何不計。
            var lineCounts = new Dictionary<string, int>();
            var opts = new Options { ComputeReferences = true, View = vp };

            foreach (var cad in cads)
            {
                var ge = cad.get_Geometry(opts);
                if (ge == null) continue;
                foreach (var go in ge)
                {
                    var gi = go as GeometryInstance;
                    if (gi == null) continue;
                    var ig = gi.GetInstanceGeometry();
                    if (ig == null) continue;
                    foreach (var obj in ig)
                    {
                        if (obj.GraphicsStyleId == ElementId.InvalidElementId) continue;
                        var gs = doc.GetElement(obj.GraphicsStyleId) as GraphicsStyle;
                        if (gs?.GraphicsStyleCategory == null) continue;
                        string lname = gs.GraphicsStyleCategory.Name;
                        layerNames.Add(lname);
                        int segs = 0;
                        if (obj is Line) segs = 1;
                        else if (obj is PolyLine plc)
                        {
                            var pts = plc.GetCoordinates();
                            for (int i = 0; i < pts.Count - 1; i++)
                                if (pts[i].DistanceTo(pts[i + 1]) > 0.005) segs++;
                        }
                        lineCounts.TryGetValue(lname, out int prev);
                        lineCounts[lname] = prev + segs;
                    }
                }
            }

            if (layerNames.Count == 0) throw new Exception("無法從 CAD 讀取任何圖層");
            var sortedLayers = layerNames.OrderBy(n => n).ToList();

            string[] beamKeywords = { "樑", "梁", "beam", "bm" };
            var suggested = sortedLayers.FirstOrDefault(l =>
                beamKeywords.Any(k => l.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0));

            return new
            {
                viewName = vp.Name,
                cadCount = cads.Count,
                layerCount = sortedLayers.Count,
                layers = sortedLayers,
                layerDetails = sortedLayers.Select(l => new { name = l, lineCount = lineCounts.TryGetValue(l, out int c) ? c : 0 }).ToList(),
                suggestedLayer = suggested
            };
        }

        public static object PreviewDwgBeams(Document doc, JObject p)
        {
            var vp = doc.ActiveView as ViewPlan;
            if (vp == null) throw new Exception("請在平面視圖中執行");

            string layerName = p["layerName"]?.Value<string>();
            if (string.IsNullOrEmpty(layerName)) throw new Exception("必須提供 layerName 參數");

            var lines = CollectLayerLines(doc, vp, layerName);
            var beams = ExtractBeamCenterLines(lines);

            var xBeams = beams.Where(b => b.IsXAligned).ToList();
            var yBeams = beams.Where(b => b.IsYAligned).ToList();

            // 提案：@sx89514（issue #150）。選填，預設 false；false 時回傳形狀與舊版完全相同。
            bool includeGeometry = p["includeGeometry"]?.Value<bool>() ?? false;
            // 為避免原始線段過多造成回應過大的上限（選填，預設 5000；0 = 不限制）。僅在 includeGeometry 時有效。
            int maxRawLines = p["maxRawLines"]?.Value<int>() ?? 5000;
            if (maxRawLines < 0) throw new Exception("maxRawLines 不可為負數（0 = 不限制）");

            var summary = new
            {
                layerName = layerName,
                totalBeams = beams.Count,
                xAlignedCount = xBeams.Count,
                yAlignedCount = yBeams.Count,
                otherCount = beams.Count - xBeams.Count - yBeams.Count,
                sampleBeams = beams.Take(5).Select(b => new {
                    width_mm = Math.Round(b.WidthMm, 1),
                    length_mm = Math.Round(b.LengthMm, 1),
                    isX = b.IsXAligned,
                    isY = b.IsYAligned
                })
            };
            if (!includeGeometry) return summary;

            // includeGeometry：回傳全部中心線與原始線段。Revit 內部單位為英尺，這裡統一換成公釐
            // （座標來自 GetInstanceGeometry，與建樑/建牆使用的專案座標系相同）。
            Func<double, double> mm = v => Math.Round(v * FtMm, 1);
            var rawSource = (maxRawLines > 0 ? lines.Take(maxRawLines) : lines).ToList();
            return new
            {
                summary.layerName,
                summary.totalBeams,
                summary.xAlignedCount,
                summary.yAlignedCount,
                summary.otherCount,
                summary.sampleBeams,
                centerlines = beams.Select(b => new {
                    sx = mm(b.StartPoint.X), sy = mm(b.StartPoint.Y),
                    ex = mm(b.EndPoint.X), ey = mm(b.EndPoint.Y),
                    width_mm = Math.Round(b.WidthMm, 1)
                }).ToList(),
                rawLineCount = lines.Count,
                rawLinesTruncated = rawSource.Count < lines.Count,
                rawLines = rawSource.Select(l => new[] {
                    mm(l.GetEndPoint(0).X), mm(l.GetEndPoint(0).Y),
                    mm(l.GetEndPoint(1).X), mm(l.GetEndPoint(1).Y)
                }).ToList()
            };
        }

        public static object CreateBeamsFromDwg(Document doc, JObject p)
        {
            var vp = doc.ActiveView as ViewPlan;
            if (vp == null) throw new Exception("請在平面視圖中執行");

            string layerName = p["layerName"]?.Value<string>();
            if (string.IsNullOrEmpty(layerName)) throw new Exception("必須提供 layerName (樑線段) 參數");

            string requestedFamilyName = p["familyName"]?.Value<string>();
            if (string.IsNullOrEmpty(requestedFamilyName)) throw new Exception("必須提供 familyName (族群名稱) 參數");

            string typeName = p["typeName"]?.Value<string>();
            string textLayerNameX = p["textLayerNameX"]?.Value<string>();
            string textLayerNameY = p["textLayerNameY"]?.Value<string>();
            string beamRole = p["beamRole"]?.Value<string>();

            bool isQuickMode = !string.IsNullOrEmpty(typeName);
            bool isLabelMode = !string.IsNullOrEmpty(textLayerNameX) || !string.IsNullOrEmpty(textLayerNameY);

            if (!isQuickMode && !isLabelMode)
                throw new Exception("必須提供 typeName (快速模式) 或至少一個文字圖層 (名稱對應模式)");

            // 尺寸表模式：寬深照人審過的 CSV，樑號寫進「梁號」參數
            string sizeTableCsv = p["sizeTableCsv"]?.Value<string>()?.Trim();
            bool sizeMode = !string.IsNullOrEmpty(sizeTableCsv);
            if (sizeMode)
            {
                if (isQuickMode)
                    throw new Exception("sizeTableCsv 與 typeName（快速模式）只能擇一");
                if (!isLabelMode)
                    throw new Exception("給了 sizeTableCsv 時必須給樑號文字圖層（textLayerNameX 或 textLayerNameY）");
                if (!System.IO.File.Exists(sizeTableCsv))
                    throw new Exception($"找不到尺寸表 CSV：{sizeTableCsv}（先用 export_dwg_size_table 匯出）");
            }

            var bLv = vp.GenLevel;
            if (bLv == null) throw new Exception("無法取得基準樓層");

            var lines = CollectLayerLines(doc, vp, layerName);
            if (lines.Count == 0) throw new Exception($"圖層「{layerName}」中找不到直線幾何");

            var beams = ExtractBeamCenterLines(lines);
            if (beams.Count == 0) throw new Exception($"圖層「{layerName}」中無法配對出雙線樑中心線");

            FamilySymbol baseSym = FindFramingFamily(doc, requestedFamilyName);
            if (baseSym == null)
                throw new Exception($"找不到名稱為「{requestedFamilyName}」的結構樑族群");

            FamilySymbol quickModeSym = null;
            if (isQuickMode)
            {
                quickModeSym = baseSym.Family.GetFamilySymbolIds()
                    .Select(id => doc.GetElement(id) as FamilySymbol)
                    .FirstOrDefault(s => NormalizeX(s.Name).Equals(NormalizeX(typeName), StringComparison.OrdinalIgnoreCase));
                
                if (quickModeSym == null)
                    throw new Exception($"在族群「{requestedFamilyName}」中找不到類型「{typeName}」");
            }

            string wp = null, dp = null;
            DetectParams(baseSym, ref wp, ref dp); // 樑通常 b, h 或 寬度, 深度

            double defaultDepthMm = 0;
            if (sizeMode)
            {
                if (wp == null || dp == null)
                    throw new Exception($"族群「{baseSym.Family.Name}」找不到寬／深參數（b/h、寬度/深度…），尺寸表模式無法建型別");
                defaultDepthMm = (baseSym.LookupParameter(dp)?.AsDouble() ?? 0) * FtMm;
            }
            string csvForLabels = sizeMode ? sizeTableCsv : null;

            List<LabelData> labelsX = null;
            List<LabelData> labelsY = null;
            string labelStatus = "skipped";
            string labelWarning = null;

            if (isLabelMode && !isQuickMode)
            {
                try
                {
                    labelsX = string.IsNullOrEmpty(textLayerNameX) ? null : ReadLabelsFromCad(doc, vp, textLayerNameX, beams.Select(b => b.Center).ToList(), csvForLabels);
                    labelsY = string.IsNullOrEmpty(textLayerNameY) ? null : ReadLabelsFromCad(doc, vp, textLayerNameY, beams.Select(b => b.Center).ToList(), csvForLabels);
                    labelStatus = (labelsX != null || labelsY != null) ? "ok" : "no_worker";
                    if (labelsX == null && labelsY == null)
                        labelWarning = "找不到 ezdxf_worker.py，或視圖內沒有能取得原始檔路徑的連結 CAD";
                    
                    if (labelsX != null) labelsX = FilterLabels(labelsX, beams.Where(b => b.IsXAligned).Select(b => b.Center).ToList());
                    if (labelsY != null) labelsY = FilterLabels(labelsY, beams.Where(b => b.IsYAligned).Select(b => b.Center).ToList());
                }
                catch (Exception ex) when (sizeMode)
                {
                    // 尺寸表模式靠標籤定尺寸，讀不到就不建，免得整批退回幾何尺寸卻像成功
                    throw new Exception("尺寸表模式讀取樑號失敗：" + ex.Message.Replace("NO_ODA:", ""));
                }
                catch (Exception ex) when (ex.Message.StartsWith("NO_ODA:"))
                {
                    labelStatus = "no_oda";
                    labelWarning = "DWG 格式需要 ODA File Converter 才能讀取文字標注。";
                }
                catch (Exception ex)
                {
                    labelStatus = "error";
                    labelWarning = "讀取 CAD 文字標注時發生錯誤：" + ex.Message;
                }
            }

            if (sizeMode)
            {
                if (labelsX == null && labelsY == null)
                    throw new Exception("尺寸表模式讀不到樑號：" + labelWarning);
                // 0 筆編號時每根都會退回幾何尺寸、看起來卻建成功了：直接擋，多半是圖層名給錯
                int codes = (labelsX ?? new List<LabelData>()).Concat(labelsY ?? new List<LabelData>())
                    .Select(LabelKey).Distinct().Count();
                if (codes == 0)
                    throw new Exception("樑號文字圖層上沒有任何編號（非編號文字已濾掉）；請確認 textLayerNameX / textLayerNameY");
            }

            int ok = 0, fail = 0;
            var errors = new List<string>();
            var unmatchedLabels = new List<string>();
            var typeMapping = new List<string>();
            var sizeRep = sizeMode ? new SizeTableReport() : null;
            Definition numberDef = null;
            string numberParamAction = null;

            var orthogonalBeams = beams.Where(b => b.IsXAligned || b.IsYAligned).ToList();
            var diagonalBeams = beams.Where(b => !b.IsXAligned && !b.IsYAligned).ToList();
            var usedLabelKeys = new HashSet<string>(); // C# 端維護：已配對的標籤座標 key

            using (var tr = new Transaction(doc, "從DWG建立結構樑"))
            {
                tr.Start();
                if (!baseSym.IsActive) { baseSym.Activate(); doc.Regenerate(); }
                if (quickModeSym != null && !quickModeSym.IsActive) { quickModeSym.Activate(); doc.Regenerate(); }
                if (sizeMode)
                    numberDef = SharedParamHelper.EnsureInstanceTextParam(doc, BeamNumberParam, BuiltInCategory.OST_StructuralFraming, out numberParamAction);

                // 第一波：正交樑（優先消耗文字標籤，避免干擾第二波）
                foreach (var b in orthogonalBeams)
                {
                    try
                    {
                        FamilySymbol sym = null;
                        string numberToWrite = null;
                        if (sizeMode)
                        {
                            var ranked = ((b.IsXAligned ? labelsX : labelsY) ?? new List<LabelData>())
                                .Where(l => !usedLabelKeys.Contains(LabelKey(l)))
                                .Select(l => (l, d: b.Center.DistanceTo(new XYZ(l.X, l.Y, b.Center.Z)) * FtMm))
                                .OrderBy(t => t.d).Take(2).ToList();
                            sym = PickBySizeTable(doc, baseSym, b, ranked, OrthoReachMm, defaultDepthMm, wp, dp, sizeRep,
                                usedLabelKeys, out numberToWrite);
                        }
                        else if (isQuickMode)
                        {
                            sym = quickModeSym;
                        }
                        else if (isLabelMode)
                        {
                            var targetLabels = b.IsXAligned ? labelsX : labelsY;
                            if (targetLabels != null)
                            {
                                var available = targetLabels.Where(l => !usedLabelKeys.Contains(LabelKey(l))).ToList();
                                var nearest = available.OrderBy(l => b.Center.DistanceTo(new XYZ(l.X, l.Y, b.Center.Z))).FirstOrDefault();
                                if (nearest != null)
                                {
                                    double distMm = b.Center.DistanceTo(new XYZ(nearest.X, nearest.Y, b.Center.Z)) * FtMm;
                                    if (distMm < 2500)
                                    {
                                        sym = MatchSymbolByLabel(doc, baseSym, nearest.Text, wp, dp, b.WidthMm, 500);
                                        if (sym != null)
                                            usedLabelKeys.Add(LabelKey(nearest));
                                        else if (!unmatchedLabels.Contains(nearest.Text))
                                            unmatchedLabels.Add(nearest.Text);
                                    }
                                }
                            }
                        }
                        if (sym == null) { fail++; continue; }
                        var inst = PlaceBeamInstance(doc, b, bLv, sym, typeMapping, ref ok, beamRole);
                        if (inst != null && numberDef != null && numberToWrite != null && SharedParamHelper.SetText(inst, numberDef, numberToWrite))
                            sizeRep.Written++;
                    }
                    catch (Exception ex) { fail++; errors.Add(ex.Message); }
                }

                // 第二波：非正交（斜）樑，使用剩餘標籤，點到線段距離配對
                foreach (var b in diagonalBeams)
                {
                    try
                    {
                        FamilySymbol sym = null;
                        string numberToWrite = null;
                        if (sizeMode)
                        {
                            // X、Y 給同一個文字圖層時兩份清單是同一批標籤；依座標去重，否則每根斜樑都會被誤列「編號不確定」
                            var ranked = (labelsX ?? new List<LabelData>()).Concat(labelsY ?? new List<LabelData>())
                                .Where(l => !usedLabelKeys.Contains(LabelKey(l)))
                                .GroupBy(LabelKey).Select(g => g.First())
                                .Select(l => (l, d: PointToLineDistanceMm(new XYZ(l.X, l.Y, b.Center.Z), b.StartPoint, b.EndPoint)))
                                .OrderBy(t => t.d).Take(2).ToList();
                            sym = PickBySizeTable(doc, baseSym, b, ranked, b.WidthMm / 2.0 + 500.0, defaultDepthMm, wp, dp, sizeRep,
                                usedLabelKeys, out numberToWrite);
                        }
                        else if (isQuickMode)
                        {
                            sym = quickModeSym;
                        }
                        else if (isLabelMode)
                        {
                            var remaining = new List<LabelData>();
                            if (labelsX != null) remaining.AddRange(labelsX.Where(l => !usedLabelKeys.Contains(LabelKey(l))));
                            if (labelsY != null) remaining.AddRange(labelsY.Where(l => !usedLabelKeys.Contains(LabelKey(l))));

                            var nearest = remaining
                                .OrderBy(l => PointToLineDistanceMm(new XYZ(l.X, l.Y, b.Center.Z), b.StartPoint, b.EndPoint))
                                .FirstOrDefault();
                            if (nearest != null)
                            {
                                double distMm = PointToLineDistanceMm(new XYZ(nearest.X, nearest.Y, b.Center.Z), b.StartPoint, b.EndPoint);
                                double threshold = b.WidthMm / 2.0 + 500.0; // 樑寬一半 + 500mm 緩衝
                                if (distMm < threshold)
                                {
                                    sym = MatchSymbolByLabel(doc, baseSym, nearest.Text, wp, dp, b.WidthMm, 500);
                                    if (sym != null)
                                        usedLabelKeys.Add(LabelKey(nearest));
                                    else if (!unmatchedLabels.Contains(nearest.Text))
                                        unmatchedLabels.Add(nearest.Text);
                                }
                            }
                        }
                        if (sym == null) { fail++; continue; }
                        var inst = PlaceBeamInstance(doc, b, bLv, sym, typeMapping, ref ok, beamRole);
                        if (inst != null && numberDef != null && numberToWrite != null && SharedParamHelper.SetText(inst, numberDef, numberToWrite))
                            sizeRep.Written++;
                    }
                    catch (Exception ex) { fail++; errors.Add(ex.Message); }
                }

                tr.Commit();
            }

            if (sizeMode)
            {
                return new
                {
                    mode = "尺寸表模式",
                    beamRole,
                    familyName = baseSym.Family.Name,
                    sizeTableCsv,
                    numberParam = new { name = BeamNumberParam, action = numberParamAction },
                    labelCountX = labelsX?.Count ?? 0,
                    labelCountY = labelsY?.Count ?? 0,
                    widthParam = wp,
                    depthParam = dp,
                    defaultDepthMm = Math.Round(defaultDepthMm),
                    totalDetected = beams.Count,
                    created = ok,
                    failed = fail,
                    numbersWritten = sizeRep.Written,
                    typesUsed = typeMapping,
                    sizeTable = sizeRep.SizeUse.OrderBy(kv => kv.Key).Select(kv => new { use = kv.Key, beams = kv.Value }).ToList(),
                    tableMiss = sizeRep.TableMiss,
                    labelAmbiguous = sizeRep.LabelAmbiguous,
                    tableDrawingMismatch = sizeRep.TableDrawingMismatch,
                    noLabel = sizeRep.NoLabel,
                    errors = errors.Take(10).ToList()
                };
            }

            return new
            {
                mode = isQuickMode ? "快速模式" : "名稱對應模式",
                beamRole = beamRole,
                familyName = baseSym.Family.Name,
                labelReadStatus = labelStatus,
                labelWarning = labelWarning,
                labelCountX = labelsX?.Count ?? 0,
                labelCountY = labelsY?.Count ?? 0,
                totalDetected = beams.Count,
                created = ok,
                failed = fail,
                typesUsed = typeMapping,
                unmatchedLabels = unmatchedLabels,
                errors = errors.Take(10).ToList()
            };
        }

        static List<Line> CollectLayerLines(Document doc, ViewPlan vp, string layerName)
        {
            var result = new List<Line>();
            var cads = new FilteredElementCollector(doc, vp.Id)
                .OfClass(typeof(ImportInstance)).Cast<ImportInstance>().ToList();
            var opts = new Options { ComputeReferences = true, View = vp };

            foreach (var cad in cads)
            {
                var ge = cad.get_Geometry(opts);
                if (ge == null) continue;
                foreach (var go in ge)
                {
                    var gi = go as GeometryInstance;
                    if (gi == null) continue;
                    var ig = gi.GetInstanceGeometry();
                    if (ig == null) continue;
                    foreach (var obj in ig)
                    {
                        if (obj.GraphicsStyleId == ElementId.InvalidElementId) continue;
                        var gs = doc.GetElement(obj.GraphicsStyleId) as GraphicsStyle;
                        if (gs?.GraphicsStyleCategory?.Name == layerName)
                        {
                            if (obj is Line ln) result.Add(ln);
                            else if (obj is PolyLine pl)
                            {
                                var pts = pl.GetCoordinates();
                                for (int i = 0; i < pts.Count - 1; i++)
                                {
                                    // #90 過濾零長（重合頂點）線段，Line.CreateBound 遇零長會丟例外
                                    if (pts[i].DistanceTo(pts[i + 1]) > 0.005)
                                        result.Add(Line.CreateBound(pts[i], pts[i + 1]));
                                }
                            }
                        }
                    }
                }
            }
            return result;
        }

        static List<BeamData> ExtractBeamCenterLines(List<Line> lines)
        {
            var results = new List<BeamData>();
            var used = new HashSet<int>();

            for (int i = 0; i < lines.Count; i++)
            {
                if (used.Contains(i)) continue;
                Line L1 = lines[i];
                XYZ d1 = (L1.GetEndPoint(1) - L1.GetEndPoint(0)).Normalize();
                
                double angle = Math.Atan2(d1.Y, d1.X) * 180 / Math.PI;
                if (angle < 0) angle += 180;
                if (angle >= 180) angle -= 180;

                bool isX = (angle <= 15 || angle >= 165);
                bool isY = (angle >= 75 && angle <= 105);

                int bestPair = -1;
                // 上限由下方的 100–2500 mm 範圍檢查決定；原本起始值 2000 mm 讓 2000–2500 mm 的配對永遠選不到。
                double bestDist = double.MaxValue;
                
                for (int j = i + 1; j < lines.Count; j++)
                {
                    if (used.Contains(j)) continue;
                    Line L2 = lines[j];
                    XYZ d2 = (L2.GetEndPoint(1) - L2.GetEndPoint(0)).Normalize();
                    
                    if (Math.Abs(d1.DotProduct(d2)) < 0.95) continue; 
                    
                    XYZ p1 = L1.GetEndPoint(0);
                    XYZ p2 = L2.GetEndPoint(0);
                    XYZ v = p2 - p1;
                    double dist = (v - v.DotProduct(d1) * d1).GetLength();
                    
                    if (dist < 100 * MmFt || dist > 2500 * MmFt) continue;

                    double p0 = L1.GetEndPoint(0).DotProduct(d1);
                    double p1_proj = L1.GetEndPoint(1).DotProduct(d1);
                    double min1 = Math.Min(p0, p1_proj);
                    double max1 = Math.Max(p0, p1_proj);

                    double p2_proj = L2.GetEndPoint(0).DotProduct(d1);
                    double p3_proj = L2.GetEndPoint(1).DotProduct(d1);
                    double min2 = Math.Min(p2_proj, p3_proj);
                    double max2 = Math.Max(p2_proj, p3_proj);

                    double overlap = Math.Max(0, Math.Min(max1, max2) - Math.Max(min1, min2));
                    if (overlap > 300 * MmFt)
                    {
                        if (dist < bestDist)
                        {
                            bestDist = dist;
                            bestPair = j;
                        }
                    }
                }

                if (bestPair != -1)
                {
                    used.Add(i);
                    used.Add(bestPair);
                    Line L2 = lines[bestPair];
                    
                    XYZ dir = (L1.GetEndPoint(1) - L1.GetEndPoint(0)).Normalize();
                    double p0 = L1.GetEndPoint(0).DotProduct(dir);
                    double p1_proj = L1.GetEndPoint(1).DotProduct(dir);
                    double min1 = Math.Min(p0, p1_proj);
                    double max1 = Math.Max(p0, p1_proj);

                    double p2 = L2.GetEndPoint(0).DotProduct(dir);
                    double p3 = L2.GetEndPoint(1).DotProduct(dir);
                    double min2 = Math.Min(p2, p3);
                    double max2 = Math.Max(p2, p3);

                    double overlapMin = Math.Max(min1, min2);
                    double overlapMax = Math.Min(max1, max2);

                    XYZ basePt = L1.GetEndPoint(0) - p0 * dir; 
                    XYZ centerOffset = (L2.GetEndPoint(0) - (L2.GetEndPoint(0).DotProduct(dir) * dir + basePt)); 
                    XYZ midOffset = centerOffset / 2.0;

                    XYZ finalStart = basePt + dir * overlapMin + midOffset;
                    XYZ finalEnd = basePt + dir * overlapMax + midOffset;

                    results.Add(new BeamData {
                        StartPoint = finalStart,
                        EndPoint = finalEnd,
                        Center = (finalStart + finalEnd) / 2.0,
                        LengthMm = (finalEnd - finalStart).GetLength() * FtMm,
                        WidthMm = bestDist * FtMm,
                        IsXAligned = isX,
                        IsYAligned = isY,
                        Angle = angle
                    });
                }
            }
            return results;
        }

        static FamilySymbol FindFramingFamily(Document doc, string name)
        {
            var syms = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralFraming)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>().ToList();
            if (syms.Count == 0) return null;
            if (!string.IsNullOrEmpty(name))
                return syms.FirstOrDefault(s => s.Family.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            return syms.FirstOrDefault();
        }

        static void DetectParams(FamilySymbol sym, ref string wp, ref string dp)
        {
            string[] wNames = { "b", "Width", "寬", "寬度" };
            string[] dNames = { "h", "Depth", "深", "深度", "高", "高度" };
            foreach (Parameter p in sym.Parameters)
            {
                string n = p.Definition.Name;
                if (wNames.Contains(n) && wp == null) wp = n;
                if (dNames.Contains(n) && dp == null) dp = n;
            }
        }

        static List<LabelData> FilterLabels(List<LabelData> labels, List<XYZ> refPts)
        {
            return labels;
        }

        static string LabelKey(LabelData l) => $"{l.X:F6},{l.Y:F6}";

        static double PointToLineDistanceMm(XYZ pt, XYZ lineStart, XYZ lineEnd)
        {
            XYZ dir = lineEnd - lineStart;
            double len = dir.GetLength();
            if (len < 1e-9) return pt.DistanceTo(lineStart) * FtMm;
            dir = dir.Normalize();
            double proj = (pt - lineStart).DotProduct(dir);
            proj = Math.Max(0, Math.Min(len, proj));
            XYZ closest = lineStart + proj * dir;
            return pt.DistanceTo(closest) * FtMm;
        }

        static FamilyInstance PlaceBeamInstance(Document doc, BeamData b, Level bLv, FamilySymbol sym, List<string> typeMapping, ref int ok, string beamRole)
        {
            if (!sym.IsActive) { sym.Activate(); doc.Regenerate(); }
            if (!typeMapping.Contains(sym.Name) && typeMapping.Count < 10)
                typeMapping.Add(sym.Name);

            XYZ st = new XYZ(b.StartPoint.X, b.StartPoint.Y, bLv.Elevation);
            XYZ en = new XYZ(b.EndPoint.X, b.EndPoint.Y, bLv.Elevation);
            var inst = doc.Create.NewFamilyInstance(Line.CreateBound(st, en), sym, bLv, StructuralType.Beam);
            if (inst == null) return null;

            // #117 依批次角色設定結構用途：大樑/地樑→Girder、次樑/小樑→Joist。
            // 對新建樑而言 INSTANCE_STRUCTURAL_USAGE_PARAM 為唯讀，須直接對 FamilyInstance.StructuralUsage 賦值。
            // 不再吞例外：賦值失敗要讓呼叫端的 catch (Exception ex) { fail++; errors.Add(...) } 看得到。
            var usage = MapBeamRoleToUsage(beamRole);
            if (usage.HasValue)
            {
                inst.StructuralUsage = usage.Value;
            }

            var yJust = inst.get_Parameter(BuiltInParameter.Y_JUSTIFICATION);
            if (yJust != null && !yJust.IsReadOnly) yJust.Set(1); // Center

            var zOff = inst.get_Parameter(BuiltInParameter.Z_OFFSET_VALUE);
            if (zOff != null && !zOff.IsReadOnly) zOff.Set(0.0);

            var zJust = inst.get_Parameter(BuiltInParameter.Z_JUSTIFICATION);
            if (zJust != null && !zJust.IsReadOnly) zJust.Set(0); // Top

            ok++;
            return inst;
        }

        /// <summary>將批次樑角色字串對應到 Revit 結構用途；無法判定（空字串或未知）時回傳 null，維持族群預設。</summary>
        static StructuralInstanceUsage? MapBeamRoleToUsage(string beamRole)
        {
            if (string.IsNullOrWhiteSpace(beamRole)) return null;
            if (beamRole.Contains("次樑") || beamRole.Contains("次梁") ||
                beamRole.Contains("小樑") || beamRole.Contains("小梁")) return StructuralInstanceUsage.Joist;
            if (beamRole.Contains("大樑") || beamRole.Contains("大梁") ||
                beamRole.Contains("地樑") || beamRole.Contains("地梁")) return StructuralInstanceUsage.Girder;
            return null;
        }

        static string FindWorkerScript()
        {
            string asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string candidate = Path.Combine(asmDir, "ezdxf_worker.py");
            if (File.Exists(candidate)) return candidate;

            DirectoryInfo dir = new DirectoryInfo(asmDir);
            for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
            {
                candidate = Path.Combine(dir.FullName, "bridge", "python", "skills", "ezdxf_worker.py");
                if (File.Exists(candidate)) return candidate;
            }
            string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RevitMCP", "ezdxf_worker.py");
            return File.Exists(appData) ? appData : null;
        }

        static string GetCadFilePath(Document doc, ImportInstance cad)
        {
            if (!cad.IsLinked) return null;
            try
            {
                var linkType = doc.GetElement(cad.GetTypeId()) as CADLinkType;
                if (linkType == null) return null;
                var extRef = linkType.GetExternalFileReference();
                if (extRef == null) return null;
                string pathStr = ModelPathUtils.ConvertModelPathToUserVisiblePath(extRef.GetPath());
                if (!Path.IsPathRooted(pathStr) && !string.IsNullOrEmpty(doc.PathName))
                    pathStr = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(doc.PathName), pathStr));
                return File.Exists(pathStr) ? pathStr : null;
            }
            catch { return null; }
        }

        static List<LabelData> ReadLabelsFromCad(Document doc, ViewPlan vp, string textLayerName, List<XYZ> refPts,
            string sizeTableCsv = null)
        {
            string workerPath = FindWorkerScript();
            if (workerPath == null) return null;

            var cads = new FilteredElementCollector(doc, vp.Id)
                .OfClass(typeof(ImportInstance)).Cast<ImportInstance>().ToList();

            double[] trialScales = { 1.0 / 304.8, 1.0 / 30.48, 1.0 / 0.3048, 1.0 / 25.4, 1.0 };
            var allLabels = new List<LabelData>();
            int cadsRead = 0;

            foreach (var cad in cads)
            {
                string filePath = GetCadFilePath(doc, cad);
                if (filePath == null) continue;

                string args = $"\"{filePath}\" \"{textLayerName}\"";
                if (!string.IsNullOrEmpty(sizeTableCsv)) args += $" \"{sizeTableCsv}\" beam";
                var run = PythonWorker.Run(workerPath, args, LabelTimeoutMs);
                string output = run.Stdout;
                if (string.IsNullOrWhiteSpace(output))
                    throw new Exception($"ezdxf_worker.py 無回應（{run.Python}，exit {run.ExitCode}）：" + run.Stderr.Trim());

                var json = JObject.Parse(output);
                string errorType = json["error_type"]?.Value<string>();
                if (errorType == "no_oda")
                    throw new Exception("NO_ODA:" + json["error"]?.Value<string>());
                // 圖層沒有文字時 worker 回 success + 空 data，不是 error；error 一律是真的失敗（缺 ezdxf、
                // 檔案解析失敗）。原本在這裡 continue，缺 ezdxf 就被報成「找不到 ezdxf_worker.py」（實機冒煙測試發現）
                if (json["error"] != null)
                    throw new Exception(json["error"].Value<string>() + $"（{run.Python}）");
                cadsRead++;

                var rawItems = new List<(string text, double rx, double ry, JObject size)>();
                foreach (JObject item in json["data"] as JArray ?? new JArray())
                {
                    string text = (item["text"]?.Value<string>() ?? "").Trim();
                    if (!string.IsNullOrEmpty(text))
                        rawItems.Add((text, item["x"]?.Value<double>() ?? 0, item["y"]?.Value<double>() ?? 0, item["size"] as JObject));
                }
                if (rawItems.Count == 0) continue;

                var transform = cad.GetTotalTransform();
                double bestScale = trialScales[0];
                double bestErr = double.MaxValue;
                foreach (var sc in trialScales)
                {
                    double sumMinDist = 0;
                    foreach (var (_, rx, ry, _) in rawItems)
                    {
                        var pt = transform.OfPoint(new XYZ(rx * sc, ry * sc, 0));
                        double minD = refPts.Count > 0 ? refPts.Min(c => c.DistanceTo(pt)) : 1e18;
                        sumMinDist += minD;
                    }
                    if (sumMinDist < bestErr) { bestErr = sumMinDist; bestScale = sc; }
                }

                foreach (var (text, rx, ry, size) in rawItems)
                {
                    var pt = transform.OfPoint(new XYZ(rx * bestScale, ry * bestScale, 0));
                    var lb = new LabelData { Text = text, X = pt.X, Y = pt.Y, RawX = rx, RawY = ry };
                    if (size != null)
                    {
                        lb.Size = true;
                        lb.SizeW = size["w"]?.Value<double>() ?? 0;
                        lb.SizeD = size["d"]?.Value<double>() ?? 0;
                        lb.SizeSource = size["source"]?.Value<string>();
                        lb.SizeLine = size["line"]?.Value<int>() ?? 0;
                    }
                    allLabels.Add(lb);
                }
            }

            // null 只代表「沒有讀到任何 CAD」；讀到了但 0 筆標籤回傳空清單，狀態才不會被報成 no_worker
            return cadsRead > 0 ? allLabels : null;
        }

        static string NormalizeX(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return s.Replace("X", "x").Replace("×", "x");
        }

        static FamilySymbol MatchSymbolByLabel(Document doc, FamilySymbol baseSym, string labelText, string wp, string dp, double wMm, double dMm)
        {
            var syms = baseSym.Family.GetFamilySymbolIds()
                .Select(id => doc.GetElement(id) as FamilySymbol)
                .Where(s => s != null).ToList();

            string normLabel = NormalizeX(labelText);

            // Step 1: 完全符合
            var exact = syms.FirstOrDefault(s => NormalizeX(s.Name).Equals(normLabel, StringComparison.Ordinal));
            if (exact != null) return exact;

            // Step 2: 完整標註文字直接當作前綴比對
            var prefixMatch = syms.FirstOrDefault(s => 
                NormalizeX(s.Name).StartsWith(normLabel + "_", StringComparison.Ordinal) || 
                NormalizeX(s.Name).StartsWith(normLabel + "-", StringComparison.Ordinal));
            
            return prefixMatch;
        }


    }
}
