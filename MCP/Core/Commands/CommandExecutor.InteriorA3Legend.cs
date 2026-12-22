using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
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
    /// 室裝審查 A3 裝修後天花平面圖：create_ceiling_legend（裝修範圍、天花材料圖例表）。
    /// </summary>
    public partial class CommandExecutor
    {
        #region create_ceiling_legend

        private const string A3_DEFAULT_CODE_STRIP = @"^[A-Za-z]+_[A-Za-z]?\d+(-\d+)?_";

        private class A3LegendRow
        {
            public string Kind;          // Region / Frame（只有外框）/ Ceiling
            public ElementId RegionTypeId; // Region 列：既有 FilledRegionType
            public string Key;           // Ceiling 列：Type 名（Ceiling Type 或族群名）
            public string Text;
            public bool Existing;
            public int Count;
            public string Category;
            public Material FaceMaterial;
            public string PatternInfo;
            public string MaterialSource;
            public List<object> MaterialCandidates;
        }

        private object CreateCeilingLegend(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            View plan = ResolveViewOrActive(doc, parameters);
            if (!(plan is ViewPlan vp) || vp.ViewType != ViewType.CeilingPlan || vp.GenLevel == null)
                throw new Exception("請指定裝修後天花平面視圖（Ceiling Plan）");
            Phase phase = A2ViewPhase(doc, plan);
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            string legendName = parameters["legendName"]?.Value<string>() ?? $"室裝審查_圖例_天花_{A2LegendZoneLevel(plan, parameters["zoneName"]?.Value<string>(), warnings)}";
            string seedName = parameters["seedLegendName"]?.Value<string>();
            string inName = parameters["applicationRegionTypeName"]?.Value<string>() ?? "室裝_申請範圍";
            string outName = parameters["nonApplicationRegionTypeName"]?.Value<string>() ?? "室裝_非申請範圍";
            string inText = parameters["applicationText"]?.Value<string>() ?? "本案申請範圍";
            string outText = parameters["nonApplicationText"]?.Value<string>() ?? "非本案申請範圍";
            string swatchPrefix = parameters["swatchTypePrefix"]?.Value<string>() ?? "室裝_天花圖例_";
            string codeStrip = parameters["typeCodeStripRegex"]?.Value<string>() ?? A3_DEFAULT_CODE_STRIP;
            var excludeNames = new HashSet<string>(A2StrList(parameters["excludeTypeNames"]), StringComparer.Ordinal);
            var swatchMaterials = new Dictionary<string, string>(StringComparer.Ordinal);
            if (parameters["swatchMaterials"] is JObject sm)
                foreach (var p in sm.Properties()) swatchMaterials[p.Name] = p.Value?.ToString() ?? "";
            var textOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
            if (parameters["textOverrides"] is JObject to)
                foreach (var p in to.Properties()) textOverrides[p.Name] = p.Value?.ToString() ?? "";
            double colW1 = parameters["symbolColumnMm"]?.Value<double>() ?? 30;
            double colW2 = parameters["textColumnMm"]?.Value<double>() ?? 110;
            double rowH = parameters["rowHeightMm"]?.Value<double>() ?? 12;
            int scale = parameters["scale"]?.Value<int>() ?? plan.Scale;

            var rows = new List<A3LegendRow>();
            var frTypes = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().ToList();
            var frIn = frTypes.FirstOrDefault(t => t.Name == inName);
            var frOut = frTypes.FirstOrDefault(t => t.Name == outName);
            if (frIn != null) rows.Add(new A3LegendRow { Kind = "Region", RegionTypeId = frIn.Id, Text = inText }); else warnings.Add($"找不到 Filled Region Type「{inName}」");
            if (frOut != null) rows.Add(new A3LegendRow { Kind = "Region", RegionTypeId = frOut.Id, Text = outText }); else warnings.Add($"找不到 Filled Region Type「{outName}」");
            // 既有天花：圖塊只畫外框（無填充），預設列在範圍之後、天花 Type 之前
            string existingCeilingText = parameters["existingCeilingText"]?.Value<string>() ?? "既有天花";
            if (parameters["includeExistingCeilingRow"]?.Value<bool>() ?? true)
                rows.Add(new A3LegendRow { Kind = "Frame", Text = existingCeilingText });

            // 天花元件：視圖中可見的 Ceiling（本樓層）＋族群名稱含「天花」的非 Ceiling 元件（常以上層樓板為主體）
            var p2 = new JObject { ["viewId"] = plan.Id.GetIdValue(), ["levelName"] = vp.GenLevel.Name };
            if (parameters["ceilingFamilyKeyword"] != null) p2["ceilingFamilyKeyword"] = parameters["ceilingFamilyKeyword"];
            if (parameters["includeCeilingFamilies"] != null) p2["includeCeilingFamilies"] = parameters["includeCeilingFamilies"];
            var elems = CollectCeilings(doc, p2);
            var groups = elems.GroupBy(e => e is Ceiling c ? (doc.GetElement(c.GetTypeId())?.Name ?? "?") : ((e as FamilyInstance)?.Symbol?.FamilyName ?? "?")).ToList();
            var ceilRows = new List<A3LegendRow>();
            foreach (var g in groups)
            {
                if (excludeNames.Contains(g.Key)) continue;
                bool existing = phase != null && g.All(e => e.CreatedPhaseId != phase.Id);
                if (phase != null && !existing && g.Any(e => e.CreatedPhaseId != phase.Id))
                    warnings.Add($"天花 Type「{g.Key}」同時有既有與新設元件，列為新設");
                // 圖塊材料：
                //  指定（swatchMaterials）→ 非 Ceiling 族群：Type/Instance 材料參數＋朝下面材料，取「有表面圖樣」且朝下投影面積最大者
                //  → Ceiling：最低朝下面（天花平面看到的面）材料
                Material mat = null; string matSrc = null; List<object> cands = null;
                if (swatchMaterials.TryGetValue(g.Key, out var smName))
                {
                    mat = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(m => m.Name == smName);
                    if (mat == null) warnings.Add($"swatchMaterials：找不到材料「{smName}」（{g.Key}）"); else matSrc = "指定";
                }
                if (mat == null && g.First() is FamilyInstance)
                {
                    mat = A3FamilySurfaceMaterial(doc, g.Cast<FamilyInstance>().ToList(), out matSrc, out cands);
                }
                if (mat == null)
                {
                    mat = g.Select(e => A3BottomFaceMaterial(doc, e)).Where(m => m != null)
                        .GroupBy(m => m.Id.GetIdValue()).OrderByDescending(x => x.Count()).Select(x => x.First()).FirstOrDefault();
                    if (mat != null) matSrc = "最低朝下面";
                }
                if (mat == null) warnings.Add($"天花「{g.Key}」找不到底面材料，圖塊將無圖樣");
                else if (mat.SurfaceForegroundPatternId == ElementId.InvalidElementId && mat.SurfaceBackgroundPatternId == ElementId.InvalidElementId)
                    warnings.Add($"天花「{g.Key}」底面材料「{mat.Name}」未設定表面圖樣（Surface Pattern）");
                Element first = g.First();
                Element typeElem = first is Ceiling ? doc.GetElement(first.GetTypeId()) : (first as FamilyInstance)?.Symbol;
                string desc = typeElem?.get_Parameter(BuiltInParameter.ALL_MODEL_DESCRIPTION)?.AsString();
                string text;
                if (textOverrides.TryGetValue(g.Key, out var ov)) text = ov;
                else
                {
                    string body = !string.IsNullOrWhiteSpace(desc) ? desc.Trim() : Regex.Replace(g.Key, codeStrip, "");
                    text = body.StartsWith("新設") || body.StartsWith("原有") || body.StartsWith("既有") ? body : (existing ? "原有" : "新設") + body;
                }
                ceilRows.Add(new A3LegendRow
                {
                    Kind = "Ceiling", Key = g.Key, Text = text, Existing = existing, Count = g.Count(),
                    Category = first.Category?.Name, FaceMaterial = mat, PatternInfo = A3PatternInfo(doc, mat),
                    MaterialSource = matSrc, MaterialCandidates = cands
                });
            }
            // 原有在前、新設在後；同組依 Type 名
            rows.AddRange(ceilRows.OrderBy(r => r.Existing ? 0 : 1).ThenBy(r => r.Key, StringComparer.Ordinal));

            IdType? legendId = null; var swatchTypes = new List<object>();
            if (!dryRun && rows.Count > 0)
            {
                var legends = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => v.ViewType == ViewType.Legend && !v.IsTemplate).ToList();
                if (legends.Count == 0) throw new Exception("專案中沒有任何 Legend 視圖可複製（Revit API 無法憑空建立 Legend）");
                FilledRegionType baseFr = frIn ?? frOut ?? frTypes.FirstOrDefault();
                if (baseFr == null) throw new Exception("專案中沒有任何 Filled Region Type 可複製");

                using (var trans = TransactionHelper.Begin(doc, "裝修範圍、天花材料圖例"))
                {
                    trans.Start();
                    // 天花圖塊 Filled Region Type：圖樣＝天花底面材料的表面前景/背景圖樣與顏色（只複製 FilledRegionType，不改材料）
                    foreach (var r in rows.Where(x => x.Kind == "Ceiling"))
                    {
                        string tn = swatchPrefix + r.Key;
                        var ft = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().FirstOrDefault(t => t.Name == tn)
                                 ?? baseFr.Duplicate(tn) as FilledRegionType;
                        A3ApplyMaterialPattern(ft, r.FaceMaterial, warnings, r.Key);
                        r.RegionTypeId = ft.Id;
                        swatchTypes.Add(new { r.Key, FilledRegionTypeId = ft.Id.GetIdValue(), FilledRegionTypeName = tn, Material = r.FaceMaterial?.Name, r.PatternInfo });
                    }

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
                    }
                    try { legend.Scale = scale; } catch { }
                    double k = legend.Scale / 304.8; // 紙面 mm → ft
                    double w1 = colW1 * k, w2 = colW2 * k, h = rowH * k;
                    int n = rows.Count + 1;
                    var type = ResolveTextNoteType(doc, parameters["textNoteTypeId"]?.Value<IdType>(), parameters["textNoteTypeName"]?.Value<string>(), warnings);
                    Action<XYZ, XYZ> line = (a, b) => doc.Create.NewDetailCurve(legend, Line.CreateBound(a, b));
                    for (int i = 0; i <= n; i++) line(new XYZ(0, -i * h, 0), new XYZ(w1 + w2, -i * h, 0));
                    foreach (double x in new[] { 0, w1, w1 + w2 }) line(new XYZ(x, 0, 0), new XYZ(x, -n * h, 0));
                    IrCreateText(doc, legend, new XYZ(w1 / 2, -h / 2, 0), "圖例", type.Id, 0, HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);
                    IrCreateText(doc, legend, new XYZ(w1 + w2 / 2, -h / 2, 0), "說　明", type.Id, 0, HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);
                    for (int i = 0; i < rows.Count; i++)
                    {
                        var r = rows[i];
                        double yc = -(i + 1.5) * h;
                        double sw = w1 * 0.7, sh = h * 0.6;
                        var loop = CurveLoop.Create(new List<Curve>
                        {
                            Line.CreateBound(new XYZ((w1 - sw) / 2, yc - sh / 2, 0), new XYZ((w1 + sw) / 2, yc - sh / 2, 0)),
                            Line.CreateBound(new XYZ((w1 + sw) / 2, yc - sh / 2, 0), new XYZ((w1 + sw) / 2, yc + sh / 2, 0)),
                            Line.CreateBound(new XYZ((w1 + sw) / 2, yc + sh / 2, 0), new XYZ((w1 - sw) / 2, yc + sh / 2, 0)),
                            Line.CreateBound(new XYZ((w1 - sw) / 2, yc + sh / 2, 0), new XYZ((w1 - sw) / 2, yc - sh / 2, 0))
                        });
                        if (r.Kind == "Frame")
                        {
                            foreach (Curve c in loop) doc.Create.NewDetailCurve(legend, c);
                        }
                        else try { FilledRegion.Create(doc, r.RegionTypeId, legend.Id, new List<CurveLoop> { loop }); }
                        catch (Exception ex) { warnings.Add($"圖塊「{r.Text}」建立失敗：{ex.Message}"); }
                        IrCreateText(doc, legend, new XYZ(w1 + 2 * k, yc, 0), r.Text, type.Id, 0, HorizontalTextAlignment.Left, VerticalTextAlignment.Middle);
                    }
                    legendId = legend.Id.GetIdValue();
                    trans.Commit();
                }
            }

            return new
            {
                PlanViewId = plan.Id.GetIdValue(),
                Phase = phase?.Name,
                LegendName = legendName,
                LegendId = legendId,
                DryRun = dryRun,
                Rows = rows.Select(r => new
                {
                    r.Kind,
                    TypeName = r.Kind == "Region" ? doc.GetElement(r.RegionTypeId)?.Name : r.Kind == "Frame" ? "(外框)" : r.Key,
                    r.Text,
                    Existing = r.Kind == "Ceiling" ? (bool?)r.Existing : null,
                    Count = r.Kind == "Ceiling" ? (int?)r.Count : null,
                    r.Category,
                    Material = r.FaceMaterial?.Name,
                    r.MaterialSource,
                    r.PatternInfo,
                    r.MaterialCandidates
                }).ToList(),
                SwatchTypes = swatchTypes,
                Warnings = warnings
            };
        }

        /// <summary>元件最低的朝下平面（天花平面看到的面）材料；找不到時退回 Ceiling Type 構造層最下層／品類材料。</summary>
        private static Material A3BottomFaceMaterial(Document doc, Element e)
        {
            Material best = null; double bestZ = double.MaxValue;
            void Walk(GeometryElement ge)
            {
                if (ge == null) return;
                foreach (GeometryObject go in ge)
                {
                    if (go is Solid s && s.Volume > 1e-9)
                    {
                        foreach (Face f in s.Faces)
                        {
                            if (!(f is PlanarFace pf) || pf.FaceNormal.Z > -0.9) continue;
                            if (pf.Origin.Z >= bestZ - 1e-6) continue;
                            var m = doc.GetElement(pf.MaterialElementId) as Material;
                            if (m == null) continue;
                            best = m; bestZ = pf.Origin.Z;
                        }
                    }
                    else if (go is GeometryInstance gi) Walk(gi.GetInstanceGeometry());
                }
            }
            try { Walk(e.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine })); } catch { }
            if (best != null) return best;
            if (e is Ceiling c && doc.GetElement(c.GetTypeId()) is HostObjAttributes ht)
            {
                var cs = ht.GetCompoundStructure();
                if (cs != null && cs.LayerCount > 0)
                    for (int i = cs.LayerCount - 1; i >= 0; i--)
                        if (doc.GetElement(cs.GetMaterialId(i)) is Material lm) return lm;
            }
            return e.Category?.Material;
        }

        private static bool A3HasSurfacePattern(Material m) =>
            m != null && (m.SurfaceForegroundPatternId != ElementId.InvalidElementId || m.SurfaceBackgroundPatternId != ElementId.InvalidElementId);

        /// <summary>
        /// 非 Ceiling 天花族群的表面材料：候選＝Type/Instance 的材料參數＋實體朝下面的材料；
        /// 只取有表面圖樣者，依朝下投影面積（m²，各實例合計）最大者；皆無面積時取第一個有圖樣的材料參數。
        /// </summary>
        private static Material A3FamilySurfaceMaterial(Document doc, List<FamilyInstance> insts, out string source, out List<object> candidates)
        {
            source = null;
            var mats = new Dictionary<IdType, Material>();
            var paramNames = new Dictionary<IdType, List<string>>();
            var downArea = new Dictionary<IdType, double>();
            void AddParam(Element el, string scope)
            {
                if (el == null) return;
                foreach (Parameter p in el.Parameters)
                {
                    if (p.StorageType != StorageType.ElementId || !p.HasValue) continue;
                    if (!(doc.GetElement(p.AsElementId()) is Material m)) continue;
                    IdType id = m.Id.GetIdValue();
                    mats[id] = m;
                    if (!paramNames.TryGetValue(id, out var l)) paramNames[id] = l = new List<string>();
                    string nm = $"{scope}:{p.Definition?.Name}";
                    if (!l.Contains(nm)) l.Add(nm);
                }
            }
            AddParam(insts[0].Symbol, "Type");
            AddParam(insts[0], "Instance");
            void Walk(GeometryElement ge)
            {
                if (ge == null) return;
                foreach (GeometryObject go in ge)
                {
                    if (go is Solid s && s.Volume > 1e-9)
                    {
                        foreach (Face f in s.Faces)
                        {
                            if (!(f is PlanarFace pf) || pf.FaceNormal.Z > -0.9) continue;
                            if (!(doc.GetElement(pf.MaterialElementId) is Material m)) continue;
                            IdType id = m.Id.GetIdValue();
                            mats[id] = m;
                            downArea[id] = (downArea.TryGetValue(id, out var a) ? a : 0) + pf.Area * 0.09290304;
                        }
                    }
                    else if (go is GeometryInstance gi) Walk(gi.GetInstanceGeometry());
                }
            }
            foreach (var fi in insts)
                try { Walk(fi.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine })); } catch { }

            candidates = mats.Values.Select(m => (object)new
            {
                Material = m.Name,
                Parameters = paramNames.TryGetValue(m.Id.GetIdValue(), out var l) ? string.Join("、", l) : null,
                HasSurfacePattern = A3HasSurfacePattern(m),
                DownFaceAreaM2 = Math.Round(downArea.TryGetValue(m.Id.GetIdValue(), out var a) ? a : 0, 2)
            }).ToList();
            var withPat = mats.Values.Where(A3HasSurfacePattern).ToList();
            if (withPat.Count == 0) return null;
            var best = withPat.OrderByDescending(m => downArea.TryGetValue(m.Id.GetIdValue(), out var a) ? a : 0)
                .ThenBy(m => paramNames.ContainsKey(m.Id.GetIdValue()) ? 0 : 1).First();
            IdType bid = best.Id.GetIdValue();
            source = downArea.ContainsKey(bid) ? "族群材料：有表面圖樣且朝下面積最大" : "族群材料參數：有表面圖樣";
            if (paramNames.TryGetValue(bid, out var pn)) source += $"（{string.Join("、", pn)}）";
            return best;
        }

        private static string A3PatternInfo(Document doc, Material m)
        {
            if (m == null) return null;
            string P(ElementId id, Color c)
            {
                if (id == ElementId.InvalidElementId) return "無";
                var fp = doc.GetElement(id) as FillPatternElement;
                string rgb = c != null && c.IsValid ? $"RGB({c.Red},{c.Green},{c.Blue})" : "";
                return $"{fp?.Name}({fp?.GetFillPattern()?.Target}) {rgb}".Trim();
            }
            return $"前景 {P(m.SurfaceForegroundPatternId, m.SurfaceForegroundPatternColor)}；背景 {P(m.SurfaceBackgroundPatternId, m.SurfaceBackgroundPatternColor)}";
        }

        /// <summary>FilledRegionType 圖樣＝材料表面前景/背景圖樣與顏色（不修改材料）。</summary>
        private static void A3ApplyMaterialPattern(FilledRegionType ft, Material m, List<string> warnings, string key)
        {
            ft.IsMasking = false;
            var black = new Color(0, 0, 0);
            try
            {
                ft.ForegroundPatternId = m?.SurfaceForegroundPatternId ?? ElementId.InvalidElementId;
                ft.ForegroundPatternColor = m != null && m.SurfaceForegroundPatternColor.IsValid ? m.SurfaceForegroundPatternColor : black;
            }
            catch (Exception ex) { warnings.Add($"「{key}」前景圖樣設定失敗：{ex.Message}"); }
            try
            {
                ft.BackgroundPatternId = m?.SurfaceBackgroundPatternId ?? ElementId.InvalidElementId;
                ft.BackgroundPatternColor = m != null && m.SurfaceBackgroundPatternColor.IsValid ? m.SurfaceBackgroundPatternColor : black;
            }
            catch (Exception ex) { warnings.Add($"「{key}」背景圖樣設定失敗：{ex.Message}"); }
        }

        #endregion
    }
}
