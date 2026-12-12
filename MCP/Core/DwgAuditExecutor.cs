using Autodesk.Revit.DB;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

#if REVIT2025_OR_GREATER
using IdType = System.Int64;
#else
using IdType = System.Int32;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// audit_dwg_import：以 DWG 為基準，稽核 create_columns/beams/grids_from_dwg 的翻模結果（唯讀）。
    ///
    /// 比對核心在 bridge/python/skills/dwg_audit_worker.py；這裡只負責：
    ///   找出連結 CAD 的檔案路徑與 transform、收集 Revit 元件、寫 input.json、啟動 worker、回傳結果。
    /// 刻意不呼叫 DwgColumnExecutor / DwgBeamExecutor / GridFromDwg 的任何函式：稽核必須獨立於被稽核的萃取程式。
    ///
    /// Revit 端尺寸取自元件實體幾何，不讀型別參數：翻模工具的 DetectParams 找不到 b/h 時會退而取
    /// 最小的兩個 double 參數，寫錯參數時型別值看起來對、實際斷面卻錯，量幾何才抓得到（2026-11-02 定案）。
    /// </summary>
    public static class DwgAuditExecutor
    {
        const double FtMm = 304.8;
        const double RangeMarginMm = 1000.0;   // CAD 範圍外擴，柱心或梁端落在邊框外一點仍收
        const int WorkerTimeoutMs = 300000;    // DWG 要先經 ODA 轉檔，給寬一點
        const string WorkerName = "dwg_audit_worker.py";

        public static object AuditDwgImport(Document doc, JObject p)
        {
            var vp = doc.ActiveView as ViewPlan;
            if (vp == null) throw new Exception("請在平面視圖中執行");
            var level = vp.GenLevel;
            if (level == null) throw new Exception("目前視圖沒有所屬樓層");

            var layers = new JObject();
            AddLayer(layers, "column", p["columnLayer"]);
            AddLayer(layers, "beam", p["beamLayer"]);
            AddLayer(layers, "grid", p["gridLayer"]);
            if (layers.Count == 0)
                throw new Exception("columnLayer、beamLayer、gridLayer 至少要給一個");
            AddLayer(layers, "columnText", p["columnTextLayer"]);
            AddLayer(layers, "beamText", p["beamTextLayer"]);
            AddLayer(layers, "gridText", p["gridTextLayer"]);

            var cad = PickCad(doc, vp, p["cadId"]);
            string cadPath = GetCadFilePath(doc, cad);
            if (cadPath == null)
                throw new Exception($"讀不到 CAD 連結 {cad.Id.GetIdValue()} 的原始檔案路徑（檔案已移動或不存在）");

            var bb = cad.get_BoundingBox(vp) ?? cad.get_BoundingBox(null);
            if (bb == null) throw new Exception("無法取得 CAD 連結的範圍");
            double m = RangeMarginMm / FtMm;
            double x0 = bb.Min.X - m, y0 = bb.Min.Y - m, x1 = bb.Max.X + m, y1 = bb.Max.Y + m;
            Func<XYZ, bool> inside = q => q.X >= x0 && q.X <= x1 && q.Y >= y0 && q.Y <= y1;

            HashSet<IdType> only = null;
            if (p["elementIds"] is JArray ids && ids.Count > 0)
                only = new HashSet<IdType>(ids.Select(t => (IdType)t.Value<long>()));
            Func<Element, bool> wanted = e => only == null || only.Contains(e.Id.GetIdValue());

            var skipped = new List<string>();
            var columns = CollectColumns(doc, level, inside, wanted, skipped);
            var beams = CollectBeams(doc, level, inside, wanted, skipped);
            var grids = CollectGrids(doc, vp, x0, y0, x1, y1, wanted, skipped);

            string outDir = p["outputDir"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(outDir))
                outDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "RevitMCP", "dwg-audit", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(outDir);

            var t = cad.GetTotalTransform();
            var payload = new JObject
            {
                ["schema"] = 1,
                ["cadPath"] = cadPath,
                ["unitScaleMm"] = p["unitScaleMm"]?.Type == JTokenType.Float || p["unitScaleMm"]?.Type == JTokenType.Integer
                    ? p["unitScaleMm"] : JValue.CreateNull(),
                ["outputDir"] = outDir,
                ["transform"] = new JObject
                {
                    ["originMm"] = Vec(t.Origin, FtMm),
                    ["basisX"] = Vec(t.BasisX, 1),
                    ["basisY"] = Vec(t.BasisY, 1),
                    ["basisZ"] = Vec(t.BasisZ, 1)
                },
                ["layers"] = layers,
                ["revit"] = new JObject { ["columns"] = columns, ["beams"] = beams, ["grids"] = grids }
            };
            string inputPath = Path.Combine(outDir, "input.json");
            File.WriteAllText(inputPath, payload.ToString(Formatting.Indented), new UTF8Encoding(false));

            string worker = FindWorker();
            if (worker == null)
                throw new Exception($"找不到 {WorkerName}（DLL 同層、repo 的 bridge/python/skills、%APPDATA%\\RevitMCP 都沒有）");

            var run = PythonWorker.Run(worker, $"\"{inputPath}\"", WorkerTimeoutMs);
            JObject result;
            try { result = JObject.Parse(run.Stdout); }
            catch (Exception)
            {
                throw new Exception($"worker 沒有回傳 JSON（{run.Python}，exit {run.ExitCode}）：" +
                                    Trim(string.IsNullOrWhiteSpace(run.Stderr) ? run.Stdout : run.Stderr));
            }
            if (run.ExitCode == 1 || result["success"]?.Value<bool>() != true)
                throw new Exception($"稽核失敗（{run.Python}）：" + (result["error"]?.Value<string>() ?? Trim(run.Stderr)));

            // worker 的 exit code 是判讀的一部分：3 = 某類比對了 0 個，4 = 連結錯位、逐筆差異未輸出。
            // 欄名不用 verdict：那是 issues.csv 留給人工判定的欄
            result["exitCode"] = run.ExitCode;
            result["outcome"] = run.ExitCode == 0 ? "audited"
                : run.ExitCode == 3 ? "failed: a kind compared 0 items"
                : run.ExitCode == 4 ? "withheld: CAD link looks misaligned"
                : "unexpected exit " + run.ExitCode;
            result["python"] = run.Python;
            result["inputJson"] = inputPath;
            result["cadId"] = cad.Id.GetIdValue();
            result["level"] = level.Name;
            result["revitSkipped"] = new JArray(skipped);
            return result;
        }

        // ────────────────────────────────────────────────
        // CAD 連結
        // ────────────────────────────────────────────────
        // internal：export_dwg_size_table（DwgSizeTableExecutor）用同一套挑連結的規則
        internal static ImportInstance PickCad(Document doc, ViewPlan vp, JToken cadIdTok)
        {
            if (cadIdTok != null && cadIdTok.Type != JTokenType.Null)
            {
                var id = ((IdType)cadIdTok.Value<long>()).ToElementId();
                var chosen = doc.GetElement(id) as ImportInstance;
                if (chosen == null) throw new Exception($"cadId {cadIdTok} 不是 CAD 連結或匯入");
                if (!chosen.IsLinked) throw new Exception($"cadId {cadIdTok} 是「匯入」的 CAD，讀不到原始檔，請改用連結 CAD");
                return chosen;
            }

            var cads = new FilteredElementCollector(doc, vp.Id)
                .OfClass(typeof(ImportInstance)).Cast<ImportInstance>().ToList();
            var linked = cads.Where(c => c.IsLinked).ToList();
            if (linked.Count == 1) return linked[0];
            if (linked.Count == 0)
                throw new Exception(cads.Count == 0
                    ? "目前視圖中找不到任何 CAD 連結"
                    : "視圖內的 CAD 均以「匯入(Import)」方式加入，讀不到原始檔，請改用「插入 → 連結 CAD」");
            // 多支連結不猜：稽核到錯的那張比報錯更糟
            var list = string.Join("、", linked.Select(c => $"{c.Id.GetIdValue()}={doc.GetElement(c.GetTypeId())?.Name}"));
            throw new Exception($"視圖內有 {linked.Count} 支 CAD 連結，請用 cadId 指定其中一支：{list}");
        }

        // 只有連結(Link CAD)才有外部檔案參考；回傳 null 表示路徑讀不到或檔案不存在
        internal static string GetCadFilePath(Document doc, ImportInstance cad)
        {
            try
            {
                var linkType = doc.GetElement(cad.GetTypeId()) as CADLinkType;
                var extRef = linkType?.GetExternalFileReference();
                if (extRef == null) return null;
                string path = ModelPathUtils.ConvertModelPathToUserVisiblePath(extRef.GetPath());
                if (string.IsNullOrEmpty(path)) return null;
                if (!Path.IsPathRooted(path) && !string.IsNullOrEmpty(doc.PathName))
                    path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(doc.PathName), path));
                return File.Exists(path) ? path : null;
            }
            catch { return null; }
        }

        // ────────────────────────────────────────────────
        // Revit 元件收集（本樓層、落在 CAD 範圍內；可用 elementIds 縮小）
        // ────────────────────────────────────────────────
        static JArray CollectColumns(Document doc, Level level, Func<XYZ, bool> inside, Func<Element, bool> wanted,
                                     List<string> skipped)
        {
            var arr = new JArray();
            var cats = new[] { BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns };
            foreach (var bic in cats)
            {
                foreach (var fi in new FilteredElementCollector(doc).OfCategory(bic)
                             .WhereElementIsNotElementType().OfType<FamilyInstance>())
                {
                    if (!wanted(fi) || BaseLevelId(fi, BuiltInParameter.FAMILY_BASE_LEVEL_PARAM) != level.Id) continue;
                    var lp = fi.Location as LocationPoint;
                    if (lp == null || !inside(lp.Point)) continue;

                    var tf = fi.GetTransform();
                    var box = LocalBox(fi, tf.Inverse);
                    if (box == null) { skipped.Add($"column {fi.Id.GetIdValue()}: 沒有實體幾何"); continue; }
                    double rot = Math.Atan2(tf.BasisX.Y, tf.BasisX.X) * 180.0 / Math.PI;
                    arr.Add(new JObject
                    {
                        ["id"] = fi.Id.GetIdValue(),
                        ["x"] = Math.Round(lp.Point.X * FtMm, 1),
                        ["y"] = Math.Round(lp.Point.Y * FtMm, 1),
                        ["b"] = Math.Round((box[2] - box[0]) * FtMm, 1),
                        ["h"] = Math.Round((box[3] - box[1]) * FtMm, 1),
                        ["rotationDeg"] = Math.Round(rot, 3),
                        ["typeName"] = fi.Symbol?.Name,
                        ["familyName"] = fi.Symbol?.Family?.Name,
                        ["category"] = bic == BuiltInCategory.OST_StructuralColumns ? "structural" : "architectural"
                    });
                }
            }
            return arr;
        }

        static JArray CollectBeams(Document doc, Level level, Func<XYZ, bool> inside, Func<Element, bool> wanted,
                                   List<string> skipped)
        {
            var arr = new JArray();
            foreach (var fi in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralFraming)
                         .WhereElementIsNotElementType().OfType<FamilyInstance>())
            {
                if (!wanted(fi) || BaseLevelId(fi, BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM) != level.Id) continue;
                var ln = (fi.Location as LocationCurve)?.Curve as Line;
                if (ln == null)
                {
                    if (fi.Location is LocationCurve) skipped.Add($"beam {fi.Id.GetIdValue()}: 非直線梁，不稽核");
                    continue;
                }
                XYZ a = ln.GetEndPoint(0), b = ln.GetEndPoint(1);
                if (!inside(a) && !inside(b) && !inside((a + b) / 2.0)) continue;
                arr.Add(new JObject
                {
                    ["id"] = fi.Id.GetIdValue(),
                    ["x1"] = Math.Round(a.X * FtMm, 1),
                    ["y1"] = Math.Round(a.Y * FtMm, 1),
                    ["x2"] = Math.Round(b.X * FtMm, 1),
                    ["y2"] = Math.Round(b.Y * FtMm, 1),
                    ["b"] = BeamWidthMm(fi, a, b),   // null = 量不到，worker 計為 revitWidthUnknown
                    ["typeName"] = fi.Symbol?.Name,
                    ["familyName"] = fi.Symbol?.Family?.Name
                });
            }
            return arr;
        }

        static JArray CollectGrids(Document doc, ViewPlan vp, double x0, double y0, double x1, double y1,
                                   Func<Element, bool> wanted, List<string> skipped)
        {
            var arr = new JArray();
            // 網格線不屬於樓層，以「本視圖看得到」代替上面的樓層條件
            foreach (var g in new FilteredElementCollector(doc, vp.Id).OfClass(typeof(Grid)).Cast<Grid>())
            {
                if (!wanted(g)) continue;
                var ln = g.Curve as Line;
                if (ln == null) { skipped.Add($"grid {g.Id.GetIdValue()} ({g.Name}): 弧形網格，不稽核"); continue; }
                XYZ a = ln.GetEndPoint(0), b = ln.GetEndPoint(1);
                if (Math.Max(a.X, b.X) < x0 || Math.Min(a.X, b.X) > x1 ||
                    Math.Max(a.Y, b.Y) < y0 || Math.Min(a.Y, b.Y) > y1) continue;
                arr.Add(new JObject
                {
                    ["id"] = g.Id.GetIdValue(),
                    ["name"] = g.Name,
                    ["x1"] = Math.Round(a.X * FtMm, 1),
                    ["y1"] = Math.Round(a.Y * FtMm, 1),
                    ["x2"] = Math.Round(b.X * FtMm, 1),
                    ["y2"] = Math.Round(b.Y * FtMm, 1)
                });
            }
            return arr;
        }

        static ElementId BaseLevelId(FamilyInstance fi, BuiltInParameter bip)
        {
            var id = fi.get_Parameter(bip)?.AsElementId();
            return id != null && id != ElementId.InvalidElementId ? id : fi.LevelId;
        }

        // ────────────────────────────────────────────────
        // 實體幾何量測
        // ────────────────────────────────────────────────
        static List<XYZ> SolidPoints(Element e)
        {
            var pts = new List<XYZ>();
            var ge = e.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine });
            Walk(ge, pts, 0);
            return pts;
        }

        static void Walk(GeometryElement ge, List<XYZ> pts, int depth)
        {
            if (ge == null || depth > 5) return;
            foreach (var obj in ge)
            {
                if (obj is Solid s && s.Volume > 1e-9)
                {
                    foreach (Edge edge in s.Edges) pts.AddRange(edge.Tessellate());
                }
                else if (obj is GeometryInstance gi)
                {
                    Walk(gi.GetInstanceGeometry(), pts, depth + 1);
                }
            }
        }

        // 柱斷面：實體頂點轉到柱自身座標系的 XY 外接框 [minX, minY, maxX, maxY]（ft）
        static double[] LocalBox(Element e, Transform toLocal)
        {
            var pts = SolidPoints(e);
            if (pts.Count == 0) return null;
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var q in pts)
            {
                var l = toLocal.OfPoint(q);
                minX = Math.Min(minX, l.X); maxX = Math.Max(maxX, l.X);
                minY = Math.Min(minY, l.Y); maxY = Math.Max(maxY, l.Y);
            }
            return new[] { minX, minY, maxX, maxY };
        }

        // 梁寬：實體頂點投影到「水平、垂直於梁軸」方向的跨距。被柱切過只會短，不會變窄
        static double? BeamWidthMm(Element e, XYZ a, XYZ b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y, len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9) return null;
            double nx = -dy / len, ny = dx / len;
            var pts = SolidPoints(e);
            if (pts.Count == 0) return null;
            double lo = double.MaxValue, hi = double.MinValue;
            foreach (var q in pts)
            {
                double s = (q.X - a.X) * nx + (q.Y - a.Y) * ny;
                lo = Math.Min(lo, s); hi = Math.Max(hi, s);
            }
            return Math.Round((hi - lo) * FtMm, 1);
        }

        // ────────────────────────────────────────────────
        // worker
        // ────────────────────────────────────────────────
        internal static string FindWorker(string name = WorkerName)
        {
            string asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string candidate = Path.Combine(asmDir, name);
            if (File.Exists(candidate)) return candidate;

            var dir = new DirectoryInfo(asmDir);
            for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
            {
                candidate = Path.Combine(dir.FullName, "bridge", "python", "skills", name);
                if (File.Exists(candidate)) return candidate;
            }

            candidate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "RevitMCP", name);
            return File.Exists(candidate) ? candidate : null;
        }

        // ────────────────────────────────────────────────
        // 小工具
        // ────────────────────────────────────────────────
        static void AddLayer(JObject layers, string key, JToken tok)
        {
            string v = tok?.Type == JTokenType.String ? tok.Value<string>() : null;
            if (!string.IsNullOrWhiteSpace(v)) layers[key] = v.Trim();
        }

        static JArray Vec(XYZ v, double k) =>
            new JArray(Math.Round(v.X * k, 6), Math.Round(v.Y * k, 6), Math.Round(v.Z * k, 6));

        static string Trim(string s) =>
            string.IsNullOrEmpty(s) ? "(無輸出)" : (s.Length > 800 ? s.Substring(s.Length - 800) : s).Trim();
    }
}
