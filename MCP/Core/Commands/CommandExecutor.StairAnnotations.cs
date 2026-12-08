using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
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
        #region 剖面尺寸標註／踏板編號照另一張圖再做一次

        // 用途：樓梯剖面上的尺寸標註與踏板編號，照另一層剖面的做法在這一層重做。
        // 尺寸標註黏在連結模型的樓梯面上，不能直接複製（會量到原本那座樓梯），
        // 所以分成：讀出原標註量哪些面（get_view_dimension_references）→ 找新樓梯
        // （get_linked_stairs）與它的面（get_element_faces_in_view）→ 用指定的參考建標註
        // （create_dimensions_from_references）、照原設定建踏板編號（create_stair_tread_numbers）。
        //
        // 座標一律用「視圖座標」mm：u = 點·RightDirection、v = 點·UpDirection、w = 點·ViewDirection，
        // 從世界原點量起。同一條剖切線的兩張剖面 u/v 可以直接比；剖面的 v 就是高程（Z）。

        private const double AnnFt = 304.8;

        private sealed class AnnViewFrame
        {
            public readonly XYZ Right;
            public readonly XYZ Up;
            public readonly XYZ Dir;
            public readonly double PlaneW; // ft

            public AnnViewFrame(View v)
            {
                Right = v.RightDirection;
                Up = v.UpDirection;
                Dir = v.ViewDirection;
                PlaneW = v.Origin.DotProduct(Dir);
            }

            public double U(XYZ p) => Math.Round(p.DotProduct(Right) * AnnFt, 1);
            public double V(XYZ p) => Math.Round(p.DotProduct(Up) * AnnFt, 1);
            public double W(XYZ p) => Math.Round(p.DotProduct(Dir) * AnnFt, 1);
            public object UV(XYZ p) => p == null ? null : new { u = U(p), v = V(p) };

            public XYZ FromUV(double uMm, double vMm)
                => Right * (uMm / AnnFt) + Up * (vMm / AnnFt) + Dir * PlaneW;

            public string Axis(XYZ n)
            {
                if (Math.Abs(n.DotProduct(Right)) > 0.999) return "U";
                if (Math.Abs(n.DotProduct(Up)) > 0.999) return "V";
                if (Math.Abs(n.DotProduct(Dir)) > 0.999) return "W";
                return "other";
            }

            public object Vec(XYZ n) => new
            {
                u = Math.Round(n.DotProduct(Right), 4),
                v = Math.Round(n.DotProduct(Up), 4),
                w = Math.Round(n.DotProduct(Dir), 4),
            };
        }

        private sealed class AnnRange
        {
            public double MinU = double.MaxValue, MaxU = double.MinValue;
            public double MinV = double.MaxValue, MaxV = double.MinValue;
            public double MinW = double.MaxValue, MaxW = double.MinValue;
            public bool Empty => MinU > MaxU;

            public void Add(AnnViewFrame f, XYZ p)
            {
                double u = f.U(p), v = f.V(p), w = f.W(p);
                MinU = Math.Min(MinU, u); MaxU = Math.Max(MaxU, u);
                MinV = Math.Min(MinV, v); MaxV = Math.Max(MaxV, v);
                MinW = Math.Min(MinW, w); MaxW = Math.Max(MaxW, w);
            }

            public bool OverlapsUV(AnnRange o, double tolMm)
                => !(Empty || o.Empty)
                   && MinU <= o.MaxU + tolMm && o.MinU <= MaxU + tolMm
                   && MinV <= o.MaxV + tolMm && o.MinV <= MaxV + tolMm;

            public object ToJson() => Empty ? null : new
            {
                u = new[] { MinU, MaxU },
                v = new[] { MinV, MaxV },
                w = new[] { MinW, MaxW },
            };
        }

        private static long AnnId(ElementId id) => id == null ? -1 : (long)id.GetIdValue();

        private static View AnnGetView(Document doc, JObject parameters)
        {
            IdType viewId = parameters["viewId"]?.Value<IdType>() ?? 0;
            View view = doc.GetElement(viewId.ToElementId()) as View;
            if (view == null) throw new Exception($"找不到視圖 ID: {viewId}");
            return view;
        }

        private static AnnRange AnnBoxRange(AnnViewFrame f, BoundingBoxXYZ bb, Transform extra)
        {
            var r = new AnnRange();
            if (bb == null) return r;
            Transform t = bb.Transform ?? Transform.Identity;
            if (extra != null) t = extra.Multiply(t);
            foreach (double x in new[] { bb.Min.X, bb.Max.X })
                foreach (double y in new[] { bb.Min.Y, bb.Max.Y })
                    foreach (double z in new[] { bb.Min.Z, bb.Max.Z })
                        r.Add(f, t.OfPoint(new XYZ(x, y, z)));
            return r;
        }

        private static AnnRange AnnCropRange(View view, AnnViewFrame f)
        {
            if (!view.CropBoxActive) return null;
            return AnnBoxRange(f, view.CropBox, null);
        }

        private static string AnnLevelName(Document d, Element e)
        {
            if (e == null) return null;
            try
            {
                ElementId lid = e.LevelId;
                if ((lid == null || lid == ElementId.InvalidElementId) && e is Stairs st)
                    lid = st.get_Parameter(BuiltInParameter.STAIRS_BASE_LEVEL_PARAM)?.AsElementId();
                if (lid == null || lid == ElementId.InvalidElementId) return null;
                return d.GetElement(lid)?.Name;
            }
            catch { return null; }
        }

        private static long? AnnStairsParent(Element e)
        {
            try
            {
                if (e is StairsRun r) return AnnId(r.GetStairs()?.Id);
                if (e is StairsLanding l) return AnnId(l.GetStairs()?.Id);
            }
            catch { }
            return null;
        }

        private static AnnRange AnnFaceRange(Face face, Transform t, AnnViewFrame f)
        {
            var r = new AnnRange();
            foreach (EdgeArray loop in face.EdgeLoops)
                foreach (Edge ed in loop)
                    foreach (XYZ p in ed.Tessellate())
                        r.Add(f, t.OfPoint(p));
            return r;
        }

        /// <summary>參考的幾何：種類、法向、在視圖的位置（posAlongDim＝沿標註方向的位置，用來排序）。</summary>
        private static object AnnDescribeGeometry(GeometryObject go, Element el, Transform tf, AnnViewFrame f, XYZ dimDir)
        {
            double? Along(XYZ p) => dimDir == null || p == null ? (double?)null : Math.Round(p.DotProduct(dimDir) * AnnFt, 1);

            if (el is Level lv)
            {
                XYZ p = tf.OfPoint(new XYZ(0, 0, lv.ProjectElevation));
                return new { kind = "Level", v = f.V(p), posAlongDim = Along(p) };
            }
            if (el is Grid g && g.Curve != null)
            {
                XYZ a = tf.OfPoint(g.Curve.GetEndPoint(0)), b = tf.OfPoint(g.Curve.GetEndPoint(1));
                return new { kind = "Grid", start = f.UV(a), end = f.UV(b), posAlongDim = Along((a + b) / 2) };
            }
            if (go is PlanarFace pf)
            {
                XYZ n = tf.OfVector(pf.FaceNormal).Normalize();
                XYZ o = tf.OfPoint(pf.Origin);
                string axis = f.Axis(n);
                return new
                {
                    kind = "PlanarFace",
                    axis,
                    normal = f.Vec(n),
                    u = axis == "U" ? f.U(o) : (double?)null,
                    v = axis == "V" ? f.V(o) : (double?)null,
                    posAlongDim = Along(o),
                    extent = AnnFaceRange(pf, tf, f).ToJson(),
                };
            }
            if (go is Face face)
            {
                BoundingBoxUV bb = face.GetBoundingBox();
                UV mid = (bb.Min + bb.Max) / 2;
                XYZ p = tf.OfPoint(face.Evaluate(mid));
                XYZ n = tf.OfVector(face.ComputeNormal(mid)).Normalize();
                return new { kind = "Face", normal = f.Vec(n), point = f.UV(p), posAlongDim = Along(p), extent = AnnFaceRange(face, tf, f).ToJson() };
            }
            if (go is Edge edge)
            {
                Curve c = edge.AsCurve();
                XYZ a = tf.OfPoint(c.GetEndPoint(0)), b = tf.OfPoint(c.GetEndPoint(1));
                return new { kind = "Edge", start = f.UV(a), end = f.UV(b), posAlongDim = Along((a + b) / 2) };
            }
            if (go is Curve cv)
            {
                XYZ a = tf.OfPoint(cv.GetEndPoint(0)), b = tf.OfPoint(cv.GetEndPoint(1));
                return new { kind = "Curve", start = f.UV(a), end = f.UV(b), posAlongDim = Along((a + b) / 2) };
            }
            if (el is ReferencePlane rp)
            {
                XYZ a = tf.OfPoint(rp.BubbleEnd), b = tf.OfPoint(rp.FreeEnd);
                return new { kind = "ReferencePlane", start = f.UV(a), end = f.UV(b), posAlongDim = Along((a + b) / 2) };
            }
            return new { kind = go == null ? "Unknown" : go.GetType().Name };
        }

        private static object AnnDescribeReference(Document doc, Reference r, AnnViewFrame f, XYZ dimDir)
        {
            string stable = null;
            try { stable = r.ConvertToStableRepresentation(doc); } catch { }

            bool linked = r.LinkedElementId != null && r.LinkedElementId != ElementId.InvalidElementId;
            Element hostEl = doc.GetElement(r.ElementId);
            RevitLinkInstance li = linked ? hostEl as RevitLinkInstance : null;
            Document edoc = li?.GetLinkDocument() ?? doc;
            Element el = linked ? edoc?.GetElement(r.LinkedElementId) : hostEl;
            Transform tf = li?.GetTotalTransform() ?? Transform.Identity;

            GeometryObject go = null;
            try { go = linked ? el?.GetGeometryObjectFromReference(r.CreateReferenceInLink()) : el?.GetGeometryObjectFromReference(r); }
            catch { }

            object geometry;
            try { geometry = AnnDescribeGeometry(go, el, tf, f, dimDir); }
            catch (Exception ex) { geometry = new { kind = "Error", error = ex.Message }; }

            return new
            {
                stable,
                linked,
                linkInstanceId = linked ? AnnId(r.ElementId) : (long?)null,
                elementId = el == null ? (long?)null : AnnId(el.Id),
                category = el?.Category?.Name,
                className = el?.GetType().Name,
                name = el?.Name,
                typeName = el == null ? null : (edoc.GetElement(el.GetTypeId()) as ElementType)?.Name,
                levelName = AnnLevelName(edoc, el),
                stairsId = AnnStairsParent(el),
                refType = r.ElementReferenceType.ToString(),
                geometry,
            };
        }

        /// <summary>讀分頁參數：limit（預設 20，0＝不限，負數報錯）、offset（預設 0，負數報錯）。</summary>
        private static void AnnPaging(JObject parameters, out int limit, out int offset)
        {
            limit = parameters["limit"] == null || parameters["limit"].Type == JTokenType.Null ? 20 : parameters["limit"].Value<int>();
            offset = parameters["offset"] == null || parameters["offset"].Type == JTokenType.Null ? 0 : parameters["offset"].Value<int>();
            if (limit < 0) throw new Exception($"limit 不能是負數（收到 {limit}）；要全部請給 0");
            if (offset < 0) throw new Exception($"offset 不能是負數（收到 {offset}）");
        }

        private static HashSet<long> AnnIdSet(JToken t)
        {
            if (!(t is JArray arr) || arr.Count == 0) return null;
            return new HashSet<long>(arr.Select(x => x.Value<long>()));
        }

        /// <summary>輕量版：只解析參考指到哪個元件（不算幾何），給 summaryOnly 用。</summary>
        private static (long? id, string category, bool linked) AnnLightReference(Document doc, Reference r)
        {
            try
            {
                bool linked = r.LinkedElementId != null && r.LinkedElementId != ElementId.InvalidElementId;
                Element hostEl = doc.GetElement(r.ElementId);
                if (!linked) return (hostEl == null ? (long?)null : AnnId(hostEl.Id), hostEl?.Category?.Name, false);
                Document ld = (hostEl as RevitLinkInstance)?.GetLinkDocument();
                Element el = ld?.GetElement(r.LinkedElementId);
                return (AnnId(r.LinkedElementId), el?.Category?.Name, true);
            }
            catch { return (null, null, false); }
        }

        private static object AnnTryUV(AnnViewFrame f, Func<XYZ> get)
        {
            try { return f.UV(get()); } catch { return null; }
        }

        private static object AnnParamValue(Parameter p)
        {
            try
            {
                switch (p.StorageType)
                {
                    case StorageType.Integer: return p.AsInteger();
                    case StorageType.Double: return p.AsValueString() ?? p.AsDouble().ToString();
                    case StorageType.String: return p.AsString();
                    case StorageType.ElementId: return p.AsValueString() ?? AnnId(p.AsElementId()).ToString();
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// 讀出一張視圖裡每個尺寸標註量的是哪些參考（連結模型的哪個元件、哪個面、在視圖的位置），
        /// 以及踏板／豎板編號掛在哪個梯跑、用哪個參考位置、各項設定。只讀。
        /// </summary>
        private object GetViewDimensionReferences(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            View view = AnnGetView(doc, parameters);
            var f = new AnnViewFrame(view);

            var dims = new FilteredElementCollector(doc, view.Id)
                .OfClass(typeof(Dimension))
                .Cast<Dimension>()
                .Where(d => d.OwnerViewId == view.Id)
                .ToList();

            // 分頁／篩選：先依 id 排序讓分頁穩定，再取指定範圍（只對取到的標註算昂貴的參考幾何）
            AnnPaging(parameters, out int limit, out int offset);
            bool summaryOnly = parameters["summaryOnly"]?.Value<bool>() ?? false;
            HashSet<long> idFilter = AnnIdSet(parameters["dimensionIds"]);
            if (idFilter != null) dims = dims.Where(d => idFilter.Contains(AnnId(d.Id))).ToList();
            dims = dims.OrderBy(d => AnnId(d.Id)).ToList();
            int dimensionCount = dims.Count;
            var pageDims = dims.Skip(offset);
            if (limit > 0) pageDims = pageDims.Take(limit);
            var pageList = pageDims.ToList();
            bool truncated = offset + pageList.Count < dimensionCount;

            var dimList = new List<object>();
            foreach (Dimension dim in pageList)
            {
                if (summaryOnly)
                {
                    int segCount = dim.NumberOfSegments > 0 ? dim.NumberOfSegments : 1;
                    double? total = null;
                    try
                    {
                        if (dim.NumberOfSegments > 0)
                        {
                            double sum = 0; bool any = false;
                            foreach (DimensionSegment sg in dim.Segments) if (sg.Value.HasValue) { sum += sg.Value.Value; any = true; }
                            if (any) total = Math.Round(sum * AnnFt, 1);
                        }
                        else if (dim.Value.HasValue) total = Math.Round(dim.Value.Value * AnnFt, 1);
                    }
                    catch { }
                    var refElems = new List<object>();
                    var seenRef = new HashSet<string>();
                    int refCount = 0;
                    foreach (Reference r in dim.References)
                    {
                        refCount++;
                        var lr = AnnLightReference(doc, r);
                        string key = lr.id + "|" + lr.linked;
                        if (seenRef.Add(key)) refElems.Add(new { elementId = lr.id, category = lr.category, linked = lr.linked });
                    }
                    object sumLine = null;
                    try { if (dim.Curve is Line sl) sumLine = AnnLineToJson(f, sl); } catch { }
                    dimList.Add(new
                    {
                        id = AnnId(dim.Id),
                        typeName = dim.DimensionType?.Name,
                        line = sumLine,
                        segmentCount = segCount,
                        totalValueMm = total,
                        referenceCount = refCount,
                        referencedElements = refElems,
                    });
                    continue;
                }

                Line line = null;
                try { line = dim.Curve as Line; } catch { }
                XYZ dir = line?.Direction;

                var segs = new List<object>();
                if (dim.NumberOfSegments > 0)
                {
                    foreach (DimensionSegment s in dim.Segments)
                    {
                        segs.Add(new
                        {
                            value = s.Value.HasValue ? Math.Round(s.Value.Value * AnnFt, 1) : (double?)null,
                            valueString = s.ValueString,
                            origin = AnnTryUV(f, () => s.Origin),
                            textPosition = AnnTryUV(f, () => s.TextPosition),
                            leaderEnd = AnnTryUV(f, () => s.LeaderEndPosition),
                            s.ValueOverride, s.Prefix, s.Suffix, s.Above, s.Below,
                        });
                    }
                }
                else
                {
                    segs.Add(new
                    {
                        value = dim.Value.HasValue ? Math.Round(dim.Value.Value * AnnFt, 1) : (double?)null,
                        valueString = dim.ValueString,
                        origin = AnnTryUV(f, () => dim.Origin),
                        textPosition = AnnTryUV(f, () => dim.TextPosition),
                        leaderEnd = AnnTryUV(f, () => dim.LeaderEndPosition),
                        dim.ValueOverride, dim.Prefix, dim.Suffix, dim.Above, dim.Below,
                    });
                }

                var refs = new List<object>();
                foreach (Reference r in dim.References)
                    refs.Add(AnnDescribeReference(doc, r, f, dir));

                bool? hasLeader = null;
                try { hasLeader = dim.HasLeader; } catch { }

                dimList.Add(new
                {
                    id = AnnId(dim.Id),
                    className = dim.GetType().Name,
                    typeId = AnnId(dim.GetTypeId()),
                    typeName = dim.DimensionType?.Name,
                    shape = dim.DimensionShape.ToString(),
                    line = line == null ? null : AnnLineToJson(f, line),
                    hasLeader,
                    segments = segs,
                    references = refs,
                });
            }

            var numbers = new List<object>();
            foreach (NumberSystem ns in new FilteredElementCollector(doc, view.Id)
                         .OfClass(typeof(NumberSystem)).Cast<NumberSystem>()
                         .Where(n => n.OwnerViewId == view.Id))
            {
                LinkElementId nid = ns.NumberedElementId;
                bool linked = nid.LinkInstanceId != ElementId.InvalidElementId;
                RevitLinkInstance li = linked ? doc.GetElement(nid.LinkInstanceId) as RevitLinkInstance : null;
                Document rdoc = li?.GetLinkDocument() ?? doc;
                Element numbered = linked ? rdoc?.GetElement(nid.LinkedElementId) : doc.GetElement(nid.HostElementId);
                StairsRun run = numbered as StairsRun;

                // 用哪個參考位置：拿梯跑五種位置的參考跟 ReferencePick 比
                string option = null;
                Reference pick = null;
                try { pick = ns.GetReferencePick(); } catch { }
                if (run != null && pick != null)
                {
                    string pickHost = null, pickInLink = null;
                    try { pickHost = pick.ConvertToStableRepresentation(doc); } catch { }
                    try { if (li != null) pickInLink = pick.CreateReferenceInLink().ConvertToStableRepresentation(rdoc); } catch { }
                    foreach (StairsNumberSystemReferenceOption opt in Enum.GetValues(typeof(StairsNumberSystemReferenceOption)))
                    {
                        try
                        {
                            Reference cand = run.GetNumberSystemReference(opt);
                            if (cand == null) continue;
                            string inRun = cand.ConvertToStableRepresentation(rdoc);
                            string asHost = li != null ? cand.CreateLinkReference(li).ConvertToStableRepresentation(doc) : inRun;
                            if (inRun == pickInLink || asHost == pickHost || inRun == pickHost)
                            {
                                option = opt.ToString();
                                break;
                            }
                        }
                        catch { }
                    }
                }

                LinkElementId plid = ns.PlacementLevelId;
                bool levelLinked = plid.LinkInstanceId != ElementId.InvalidElementId;
                Element level = levelLinked
                    ? (doc.GetElement(plid.LinkInstanceId) as RevitLinkInstance)?.GetLinkDocument()?.GetElement(plid.LinkedElementId)
                    : doc.GetElement(plid.HostElementId);

                var prms = new List<object>();
                foreach (Parameter p in ns.Parameters)
                {
                    if (p?.Definition == null) continue;
                    prms.Add(new { name = p.Definition.Name, storage = p.StorageType.ToString(), readOnly = p.IsReadOnly, value = AnnParamValue(p) });
                }

                numbers.Add(new
                {
                    id = AnnId(ns.Id),
                    typeId = AnnId(ns.GetTypeId()),
                    typeName = doc.GetElement(ns.GetTypeId())?.Name,
                    linkInstanceId = linked ? AnnId(nid.LinkInstanceId) : (long?)null,
                    numberedElementId = linked ? AnnId(nid.LinkedElementId) : AnnId(nid.HostElementId),
                    numberedClass = numbered?.GetType().Name,
                    stairsId = AnnStairsParent(numbered),
                    runRisers = run?.ActualRisersNumber,
                    runBaseElevationMm = run == null ? (double?)null : Math.Round(run.BaseElevation * AnnFt, 1),
                    placementLevel = level?.Name,
                    placementLevelLinked = levelLinked,
                    referenceOption = option,
                    displayRule = ns.NumberDisplayRule.ToString(),
                    justify = ns.JustifyOption.ToString(),
                    justifyOffsetMm = Math.Round(ns.JustifyOffset * AnnFt, 2),
                    orientation = ns.NumberOrientation.ToString(),
                    referenceOffsetMm = Math.Round(ns.ReferenceOffset * AnnFt, 2),
                    parameters = summaryOnly ? null : prms,
                });
            }

            return new
            {
                viewId = AnnId(view.Id),
                viewName = view.Name,
                frame = new { right = f.Vec(view.RightDirection), up = f.Vec(view.UpDirection), viewPlaneWMm = Math.Round(f.PlaneW * AnnFt, 1) },
                crop = AnnCropRange(view, f)?.ToJson(),
                dimensionCount,
                returnedCount = dimList.Count,
                offset,
                limit,
                summaryOnly,
                truncated,
                nextOffset = truncated ? offset + dimList.Count : (int?)null,
                dimensions = dimList,
                numberSystemCount = numbers.Count,
                numberSystems = numbers,
            };
        }

        /// <summary>
        /// 列出主模型或連結模型裡的樓梯（含梯跑、平台），可用 viewId 只列在該視圖裁剪範圍內的，位置用視圖座標。只讀。
        /// </summary>
        private object GetLinkedStairs(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            View view = parameters["viewId"] != null ? AnnGetView(doc, parameters) : null;
            AnnViewFrame f = view != null ? new AnnViewFrame(view) : null;
            AnnRange crop = view != null ? AnnCropRange(view, f) : null;
            long linkFilter = parameters["linkInstanceId"]?.Value<long>() ?? 0;
            bool includePaths = parameters["includePaths"]?.Value<bool>() ?? false;
            AnnPaging(parameters, out int limit, out int offset);
            HashSet<long> stairIdFilter = AnnIdSet(parameters["stairIds"]);

            var sources = new List<(RevitLinkInstance li, Document d)>();
            if (linkFilter <= 0) sources.Add((null, doc));
            bool linkMatched = false;
            foreach (RevitLinkInstance li in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
            {
                if (linkFilter > 0 && AnnId(li.Id) != linkFilter) continue;
                linkMatched = true;
                Document ld = li.GetLinkDocument();
                if (ld == null && linkFilter > 0)
                    throw new Exception($"指定的連結實例尚未載入 (linkInstanceId = {linkFilter})，請先在 Revit 載入該連結");
                if (ld != null) sources.Add((li, ld));
            }
            if (linkFilter > 0 && !linkMatched)
                throw new Exception($"找不到指定的連結實例 (linkInstanceId = {linkFilter})");

            // 沒有給 viewId 時沒有視圖座標：box／path 為 null，只回傳 worldBox（世界座標 mm）
            AnnViewFrame frame = f;
            var result = new List<object>();
            foreach (var (li, d) in sources)
            {
                Transform tf = li?.GetTotalTransform() ?? Transform.Identity;
                foreach (Stairs st in new FilteredElementCollector(d).OfCategory(BuiltInCategory.OST_Stairs)
                             .WhereElementIsNotElementType().ToElements().OfType<Stairs>())
                {
                    if (stairIdFilter != null && !stairIdFilter.Contains(AnnId(st.Id))) continue;
                    BoundingBoxXYZ bb = st.get_BoundingBox(null);
                    AnnRange range = frame != null ? AnnBoxRange(frame, bb, tf) : null;
                    if (crop != null && range != null && !range.OverlapsUV(crop, 1.0)) continue;

                    object Box(Element e) => frame == null ? null : AnnBoxRange(frame, e.get_BoundingBox(null), tf).ToJson();
                    XYZ worldMin = bb == null ? null : tf.OfPoint(bb.Min), worldMax = bb == null ? null : tf.OfPoint(bb.Max);

                    var runs = new List<object>();
                    foreach (ElementId rid in st.GetStairsRuns())
                    {
                        if (!(d.GetElement(rid) is StairsRun run)) continue;
                        object path = null;
                        if (includePaths) try
                        {
                            CurveLoop cl = run.GetStairsPath();
                            List<Curve> cs = cl.ToList();
                            if (cs.Count > 0 && frame != null)
                                path = new { start = frame.UV(tf.OfPoint(cs.First().GetEndPoint(0))), end = frame.UV(tf.OfPoint(cs.Last().GetEndPoint(1))) };
                        }
                        catch { }
                        runs.Add(new
                        {
                            id = AnnId(run.Id),
                            risers = run.ActualRisersNumber,
                            treads = run.ActualTreadsNumber,
                            baseElevationMm = Math.Round(run.BaseElevation * AnnFt, 1),
                            topElevationMm = Math.Round(run.TopElevation * AnnFt, 1),
                            beginsWithRiser = run.BeginsWithRiser,
                            endsWithRiser = run.EndsWithRiser,
                            widthMm = Math.Round(run.ActualRunWidth * AnnFt, 1),
                            path,
                            box = Box(run),
                        });
                    }

                    var landings = new List<object>();
                    foreach (ElementId lid in st.GetStairsLandings())
                    {
                        if (!(d.GetElement(lid) is StairsLanding ld)) continue;
                        landings.Add(new
                        {
                            id = AnnId(ld.Id),
                            baseElevationMm = Math.Round(ld.BaseElevation * AnnFt, 1),
                            thicknessMm = Math.Round(ld.Thickness * AnnFt, 1),
                            box = Box(ld),
                        });
                    }

                    result.Add(new
                    {
                        linkInstanceId = li == null ? (long?)null : AnnId(li.Id),
                        linkName = li?.Name,
                        id = AnnId(st.Id),
                        typeName = (d.GetElement(st.GetTypeId()) as ElementType)?.Name,
                        baseLevel = AnnLevelName(d, st),
                        topLevel = d.GetElement(st.get_Parameter(BuiltInParameter.STAIRS_TOP_LEVEL_PARAM)?.AsElementId() ?? ElementId.InvalidElementId)?.Name,
                        baseElevationMm = Math.Round(st.BaseElevation * AnnFt, 1),
                        topElevationMm = Math.Round(st.TopElevation * AnnFt, 1),
                        risers = st.ActualRisersNumber,
                        riserHeightMm = Math.Round(st.ActualRiserHeight * AnnFt, 2),
                        treadDepthMm = Math.Round(st.ActualTreadDepth * AnnFt, 2),
                        multistoryStairsId = AnnId(st.MultistoryStairsId),
                        box = range?.ToJson(),
                        worldBox = worldMin == null ? null : new
                        {
                            min = new { x = Math.Round(worldMin.X * AnnFt), y = Math.Round(worldMin.Y * AnnFt), z = Math.Round(worldMin.Z * AnnFt) },
                            max = new { x = Math.Round(worldMax.X * AnnFt), y = Math.Round(worldMax.Y * AnnFt), z = Math.Round(worldMax.Z * AnnFt) },
                        },
                        runs,
                        landings,
                    });
                }
            }

            int total = result.Count;
            var pageS = result.Skip(offset);
            if (limit > 0) pageS = pageS.Take(limit);
            var pagedStairs = pageS.ToList();
            bool truncated = offset + pagedStairs.Count < total;
            return new
            {
                viewId = view == null ? (long?)null : AnnId(view.Id),
                crop = crop?.ToJson(),
                count = total,
                returnedCount = pagedStairs.Count,
                offset,
                limit,
                includePaths,
                truncated,
                nextOffset = truncated ? offset + pagedStairs.Count : (int?)null,
                stairs = pagedStairs,
            };
        }

        /// <summary>
        /// 列出一個元件（主模型或連結模型）在某視圖裡「看起來是一條線」的平面（法向垂直視線），
        /// 附位置（u 或 v）、範圍、可直接拿去建尺寸標註的參考字串。Level／Grid 回傳本身的參考。只讀。
        /// </summary>
        private object GetElementFacesInView(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            View view = AnnGetView(doc, parameters);
            var f = new AnnViewFrame(view);
            long linkId = parameters["linkInstanceId"]?.Value<long>() ?? 0;
            IdType elemId = parameters["elementId"]?.Value<IdType>() ?? 0;
            string axisFilter = parameters["axis"]?.Value<string>();
            bool withinCrop = parameters["withinCrop"]?.Value<bool>() ?? true;
            bool includeEdges = parameters["includeEdges"]?.Value<bool>() ?? false;
            // 分頁：limit 預設 50（0＝不限，負數報錯）、offset 預設 0；summaryOnly 只回各方向數量與 diagnostics
            int faceLimit = parameters["limit"] == null || parameters["limit"].Type == JTokenType.Null ? 50 : parameters["limit"].Value<int>();
            int faceOffset = parameters["offset"] == null || parameters["offset"].Type == JTokenType.Null ? 0 : parameters["offset"].Value<int>();
            if (faceLimit < 0) throw new Exception("limit 不可為負數（0＝不限）");
            if (faceOffset < 0) throw new Exception("offset 不可為負數");
            bool faceSummaryOnly = parameters["summaryOnly"]?.Value<bool>() ?? false;

            RevitLinkInstance li = null;
            Document edoc = doc;
            if (linkId > 0)
            {
                li = doc.GetElement(((IdType)linkId).ToElementId()) as RevitLinkInstance
                     ?? throw new Exception($"找不到連結實體 ID: {linkId}");
                edoc = li.GetLinkDocument() ?? throw new Exception("連結模型沒有載入");
            }
            Transform tf = li?.GetTotalTransform() ?? Transform.Identity;
            Element el = edoc.GetElement(elemId.ToElementId()) ?? throw new Exception($"找不到元件 ID: {elemId}");

            string Stable(Reference r)
            {
                if (r == null) return null;
                if (li != null) r = r.CreateLinkReference(li);
                return r.ConvertToStableRepresentation(doc);
            }

            if (el is Level lv)
            {
                return new
                {
                    elementId = AnnId(el.Id), className = "Level", name = el.Name,
                    datum = new { v = f.V(tf.OfPoint(new XYZ(0, 0, lv.ProjectElevation))), stable = Stable(new Reference(lv)), planeStable = Stable(lv.GetPlaneReference()), useForDimension = "stable" },
                };
            }
            if (el is Grid gr)
            {
                XYZ a = tf.OfPoint(gr.Curve.GetEndPoint(0)), b = tf.OfPoint(gr.Curve.GetEndPoint(1));
                return new
                {
                    elementId = AnnId(el.Id), className = "Grid", name = el.Name,
                    datum = new { start = f.UV(a), end = f.UV(b), stable = Stable(new Reference(gr)), curveStable = Stable(gr.Curve?.Reference), useForDimension = "stable" },
                };
            }

            var opt = new Options { ComputeReferences = true, IncludeNonVisibleObjects = false };
            if (li == null) opt.View = view;
            else opt.DetailLevel = view.DetailLevel == ViewDetailLevel.Undefined ? ViewDetailLevel.Fine : view.DetailLevel;

            GeometryElement ge = el.get_Geometry(opt);
            if (ge == null) throw new Exception("這個元件沒有幾何");

            AnnRange crop = withinCrop ? AnnCropRange(view, f) : null;
            var faces = new List<(string axis, double pos, object json)>();
            var edges = new List<object>();
            int skippedNoRef = 0, solidsFound = 0, emptySolids = 0, instancesFound = 0, geometryObjects = 0;
            int facesExamined = 0, skippedNonPlanar = 0, skippedOrientation = 0, skippedAxis = 0, skippedOutsideCrop = 0;

            void AddFace(Face fc, Transform t)
            {
                facesExamined++;
                if (!(fc is PlanarFace pf)) { skippedNonPlanar++; return; }
                XYZ n = t.OfVector(pf.FaceNormal).Normalize();
                if (Math.Abs(n.DotProduct(f.Dir)) > 0.01) { skippedOrientation++; return; } // 不是側看成線的面
                string axis = f.Axis(n);
                if (!string.IsNullOrEmpty(axisFilter) && !string.Equals(axis, axisFilter, StringComparison.OrdinalIgnoreCase)) { skippedAxis++; return; }
                AnnRange rg = AnnFaceRange(pf, t, f);
                if (crop != null && !rg.OverlapsUV(crop, 1.0)) { skippedOutsideCrop++; return; }
                if (pf.Reference == null) { skippedNoRef++; return; }
                XYZ o = t.OfPoint(pf.Origin);
                double pos = axis == "U" ? f.U(o) : axis == "V" ? f.V(o) : 0;
                faces.Add((axis, pos, new
                {
                    axis,
                    pos,
                    normal = f.Vec(n),
                    extent = rg.ToJson(),
                    areaM2 = Math.Round(pf.Area * AnnFt * AnnFt / 1e6, 4),
                    stable = Stable(pf.Reference),
                }));
            }

            void AddEdge(Edge ed, Transform t)
            {
                if (ed.Reference == null) return;
                Curve c = ed.AsCurve();
                if (!(c is Line ln)) return;
                XYZ d = t.OfVector(ln.Direction).Normalize();
                if (Math.Abs(d.DotProduct(f.Dir)) < 0.999) return; // 只要沿視線方向、在剖面上看成一點的邊
                XYZ p = t.OfPoint(ln.GetEndPoint(0));
                if (crop != null)
                {
                    double u = f.U(p), v = f.V(p);
                    if (u < crop.MinU - 1 || u > crop.MaxU + 1 || v < crop.MinV - 1 || v > crop.MaxV + 1) return;
                }
                edges.Add(new { point = f.UV(p), stable = Stable(ed.Reference) });
            }

            void Walk(GeometryElement g, Transform t)
            {
                foreach (GeometryObject o in g)
                {
                    geometryObjects++;
                    if (o is Solid s0) { if (s0.Faces.Size > 0) solidsFound++; else emptySolids++; }
                    if (o is Solid s && s.Faces.Size > 0)
                    {
                        foreach (Face fc in s.Faces) AddFace(fc, t);
                        if (includeEdges) foreach (Edge ed in s.Edges) AddEdge(ed, t);
                    }
                    else if (o is GeometryInstance gi)
                    {
                        instancesFound++;
                        Walk(gi.GetSymbolGeometry(), t.Multiply(gi.Transform));
                    }
                }
            }
            Walk(ge, tf);

            string hint = null;
            if (faces.Count == 0 && (el is StairsRun || el is StairsLanding))
            {
                long? parent = AnnStairsParent(el);
                hint = "這是樓梯的梯跑／平台，單獨取不到可用的面（原因待查；實測同一座樓梯的上層元件取得到面）。請改查它所屬的樓梯元件"
                    + (parent.HasValue ? $"（elementId = {parent.Value}）" : "（用 get_linked_stairs 找 id）")
                    + "，再從回傳的面挑需要的。";
            }

            var orderedFaces = faces.OrderBy(x => x.axis).ThenBy(x => x.pos).ToList();
            int totalFaces = orderedFaces.Count;
            var countsByAxis = orderedFaces.GroupBy(x => x.axis).OrderBy(g => g.Key)
                .ToDictionary(g => g.Key, g => g.Count());
            var pageFaces = faceSummaryOnly
                ? new List<object>()
                : orderedFaces.Skip(faceOffset).Take(faceLimit > 0 ? faceLimit : int.MaxValue).Select(x => x.json).ToList();
            bool faceTruncated = !faceSummaryOnly && faceOffset + pageFaces.Count < totalFaces;

            return new
            {
                hint,
                diagnostics = new
                {
                    geometryObjects,
                    solidsFound,
                    emptySolids,
                    geometryInstances = instancesFound,
                    facesExamined,
                    skippedNonPlanar,
                    skippedByOrientation = skippedOrientation,
                    skippedByAxisFilter = skippedAxis,
                    skippedOutsideCrop,
                    skippedNoReference = skippedNoRef,
                    cropApplied = crop != null,
                },
                elementId = AnnId(el.Id),
                className = el.GetType().Name,
                category = el.Category?.Name,
                name = el.Name,
                linkInstanceId = li == null ? (long?)null : AnnId(li.Id),
                box = AnnBoxRange(f, el.get_BoundingBox(null), tf).ToJson(),
                faceCount = totalFaces,
                returnedCount = pageFaces.Count,
                truncated = faceTruncated,
                nextOffset = faceTruncated ? faceOffset + pageFaces.Count : (int?)null,
                summaryOnly = faceSummaryOnly,
                countsByAxis,
                faces = pageFaces,
                edgeCount = edges.Count,
                edges = faceSummaryOnly ? new List<object>() : edges,
                skippedNoReference = skippedNoRef,
            };
        }


        // ── 標註線讀寫共用：只有「垂直於線方向」的座標有意義，沿線方向的座標是任意的 ──
        private const double AnnDirTol = 0.0175; // ≈1°

        private sealed class AnnLineInfo
        {
            public double OriginU, OriginV, Du, Dv;
            public string Orientation; // alongU / alongV / oblique
            public string PositionAxis; // "v"（沿 U）／"u"（沿 V）／null
            public double? PositionMm;
        }

        private static string AnnOrientation(double du, double dv)
        {
            if (Math.Abs(dv) <= AnnDirTol) return "alongU";
            if (Math.Abs(du) <= AnnDirTol) return "alongV";
            return "oblique";
        }

        /// <summary>讀無界或有界 Line 的 origin 與方向（不呼叫 GetEndPoint：無界線會丟例外）。</summary>
        private static AnnLineInfo AnnReadLine(AnnViewFrame f, Line l)
        {
            XYZ d = l.Direction;
            double du = d.DotProduct(f.Right), dv = d.DotProduct(f.Up);
            double len = Math.Sqrt(du * du + dv * dv);
            var info = new AnnLineInfo { OriginU = f.U(l.Origin), OriginV = f.V(l.Origin) };
            if (len < 1e-6) { info.Du = 0; info.Dv = 0; info.Orientation = "oblique"; return info; }
            info.Du = du / len; info.Dv = dv / len;
            info.Orientation = AnnOrientation(info.Du, info.Dv);
            if (info.Orientation == "alongU") { info.PositionAxis = "v"; info.PositionMm = info.OriginV; }
            else if (info.Orientation == "alongV") { info.PositionAxis = "u"; info.PositionMm = info.OriginU; }
            return info;
        }

        private static object AnnLineToJson(AnnViewFrame f, Line l)
        {
            AnnLineInfo i = AnnReadLine(f, l);
            return new
            {
                origin = new { u = i.OriginU, v = i.OriginV },
                // u/v/w 為舊欄位（三維方向在視圖軸上的分量）；du/dv 為視圖平面內的單位向量
                direction = new
                {
                    u = Math.Round(l.Direction.DotProduct(f.Right), 4),
                    v = Math.Round(l.Direction.DotProduct(f.Up), 4),
                    w = Math.Round(l.Direction.DotProduct(f.Dir), 4),
                    du = Math.Round(i.Du, 4),
                    dv = Math.Round(i.Dv, 4),
                },
                orientation = i.Orientation,
                positionAxis = i.PositionAxis,
                positionMm = i.PositionMm,
            };
        }

        private sealed class AnnRefMeasure
        {
            public int Index;
            public string Kind = "Unknown";
            public bool HasDir;      // 有「應量測的方向」（面法向，或線的垂直方向）
            public double Du, Dv;    // 視圖平面內單位向量
            public XYZ Pt;           // 參考上的代表點（世界座標）
        }

        /// <summary>推出一個參考在視圖裡的量測方向：面＝法向；Grid／邊／線＝垂直於它的方向；Level＝垂直方向。端視成一點的參考沒有方向。</summary>
        private static AnnRefMeasure AnnMeasureRef(Document doc, int index, Reference r, AnnViewFrame f)
        {
            var m = new AnnRefMeasure { Index = index };
            try
            {
                bool linked = r.LinkedElementId != null && r.LinkedElementId != ElementId.InvalidElementId;
                Element hostEl = doc.GetElement(r.ElementId);
                RevitLinkInstance li = linked ? hostEl as RevitLinkInstance : null;
                Document edoc = li?.GetLinkDocument() ?? doc;
                Element el = linked ? edoc?.GetElement(r.LinkedElementId) : hostEl;
                Transform tf = li?.GetTotalTransform() ?? Transform.Identity;
                GeometryObject go = null;
                try { go = linked ? el?.GetGeometryObjectFromReference(r.CreateReferenceInLink()) : el?.GetGeometryObjectFromReference(r); } catch { }

                bool Set(XYZ v, bool perpendicular)
                {
                    XYZ n = v.Normalize();
                    double a = n.DotProduct(f.Right), b = n.DotProduct(f.Up);
                    double len = Math.Sqrt(a * a + b * b);
                    if (len < 0.2) return false; // 幾乎沿視線方向：在這張視圖上端視成一點
                    a /= len; b /= len;
                    if (perpendicular) { double t = a; a = -b; b = t; }
                    m.Du = a; m.Dv = b; m.HasDir = true;
                    return true;
                }

                if (el is Level lv)
                {
                    m.Kind = "Level";
                    m.Pt = tf.OfPoint(new XYZ(0, 0, lv.ProjectElevation));
                    Set(tf.OfVector(XYZ.BasisZ), false);
                }
                else if (el is Grid g && g.Curve != null)
                {
                    m.Kind = "Grid";
                    XYZ a = tf.OfPoint(g.Curve.GetEndPoint(0)), b = tf.OfPoint(g.Curve.GetEndPoint(1));
                    m.Pt = (a + b) / 2;
                    Set(b - a, true);
                }
                else if (go is PlanarFace pf)
                {
                    m.Kind = "PlanarFace";
                    m.Pt = tf.OfPoint(pf.Origin);
                    Set(tf.OfVector(pf.FaceNormal), false);
                }
                else if (go is Face face)
                {
                    m.Kind = "Face";
                    BoundingBoxUV bb = face.GetBoundingBox();
                    UV mid = (bb.Min + bb.Max) / 2;
                    m.Pt = tf.OfPoint(face.Evaluate(mid));
                    Set(tf.OfVector(face.ComputeNormal(mid)), false);
                }
                else if (go is Edge || go is Curve)
                {
                    m.Kind = go is Edge ? "Edge" : "Curve";
                    Curve c = go is Edge ed ? ed.AsCurve() : (Curve)go;
                    XYZ a = tf.OfPoint(c.GetEndPoint(0)), b = tf.OfPoint(c.GetEndPoint(1));
                    m.Pt = (a + b) / 2;
                    if (b.DistanceTo(a) > 1e-9) Set(b - a, true); // 端視成點的邊：沒有方向
                }
                else if (el is ReferencePlane rp)
                {
                    m.Kind = "ReferencePlane";
                    m.Pt = tf.OfPoint((rp.BubbleEnd + rp.FreeEnd) / 2);
                    Set(tf.OfVector(rp.Normal), false);
                }
            }
            catch { }
            return m;
        }

        /// <summary>參考的簡述（供建立失敗時診斷）：索引、元件 id、類別、是否連結、是否基準（Grid/Level）。</summary>
        private static string AnnDescribeRefBrief(Document doc, int index, Reference r)
        {
            try
            {
                bool linked = r.LinkedElementId != null && r.LinkedElementId != ElementId.InvalidElementId;
                Element el = doc.GetElement(r.ElementId);
                string cat = el?.Category?.Name ?? "?";
                bool datum = !linked && (el is Grid || el is Level);
                return $"[{index}] id={AnnId(r.ElementId)} 類別={cat} 連結={linked} 基準(Grid/Level)={datum} 型態={r.ElementReferenceType}";
            }
            catch (Exception ex) { return $"[{index}] 無法描述（{ex.Message}）"; }
        }

        /// <summary>
        /// 用指定的參考字串（get_element_faces_in_view／get_view_dimension_references 給的 stable）建線性尺寸標註。
        /// 標註線位置用視圖座標 u/v（mm）。每個標註各自一個交易、整批包成一個復原步驟。
        /// </summary>
        private object CreateDimensionsFromReferences(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            View view = AnnGetView(doc, parameters);
            var f = new AnnViewFrame(view);
            JArray items = parameters["dimensions"] as JArray ?? throw new Exception("缺少 dimensions");

            var results = new List<object>();
            int okCount = 0;
            using (var tg = new TransactionGroup(doc, "依參考建立尺寸標註"))
            {
                tg.Start();
                for (int i = 0; i < items.Count; i++)
                {
                    JObject it = items[i] as JObject;
                    try
                    {
                        JArray refs = it?["references"] as JArray;
                        if (refs == null || refs.Count < 2) throw new Exception("references 至少要 2 個");
                        JObject ln = it["line"] as JObject ?? throw new Exception("缺少 line");

                        var ra = new ReferenceArray();
                        var refDiag = new List<string>();
                        var parsedRefs = new List<Reference>();
                        for (int ri = 0; ri < refs.Count; ri++)
                        {
                            string stableStr = refs[ri].Type == JTokenType.Null ? null : refs[ri].Value<string>();
                            Reference pr = null;
                            string perr = null;
                            if (string.IsNullOrWhiteSpace(stableStr)) perr = "字串為空";
                            else
                            {
                                try { pr = Reference.ParseFromStableRepresentation(doc, stableStr); }
                                catch (Exception pex) { perr = pex.Message; }
                            }
                            if (pr == null)
                                throw new Exception($"references[{ri}] 無法解析成 Revit 參考（{perr ?? "ParseFromStableRepresentation 回傳 null"}）：{stableStr}。請確認此字串來自同一份文件（連結模型的參考需為以主模型為基準的字串）");
                            parsedRefs.Add(pr);
                            ra.Append(pr);
                            refDiag.Add(AnnDescribeRefBrief(doc, ri, pr));
                        }

                        var textWarnings = new List<string>();
                        var measures = new List<AnnRefMeasure>();
                        for (int ri = 0; ri < parsedRefs.Count; ri++) measures.Add(AnnMeasureRef(doc, ri, parsedRefs[ri], f));
                        bool hasDatum = measures.Any(x => x.Kind == "Grid" || x.Kind == "Level");

                        // 1) 由參考推出量測方向（標註線必須垂直於被標註的參考面）
                        double? dDu = null, dDv = null;
                        var dirMs = measures.Where(x => x.HasDir).ToList();
                        if (dirMs.Count > 0)
                        {
                            dDu = dirMs[0].Du; dDv = dirMs[0].Dv;
                            for (int q = 1; q < dirMs.Count; q++)
                            {
                                double dotq = Math.Abs(dirMs[0].Du * dirMs[q].Du + dirMs[0].Dv * dirMs[q].Dv);
                                if (dotq < Math.Cos(Math.PI / 180.0))
                                    textWarnings.Add($"references[{dirMs[0].Index}]（{dirMs[0].Kind}）與 references[{dirMs[q].Index}]（{dirMs[q].Kind}）的量測方向不平行（({dirMs[0].Du:F3},{dirMs[0].Dv:F3}) 對 ({dirMs[q].Du:F3},{dirMs[q].Dv:F3})）。此時標註線的實際位置由 Revit 決定，可能與 positionMm 不符，Revit 也可能拒絕");
                            }
                        }
                        else
                        {
                            var pts = measures.Where(x => x.Pt != null).ToList();
                            if (pts.Count >= 2)
                            {
                                XYZ dv3 = pts[pts.Count - 1].Pt - pts[0].Pt;
                                double a = dv3.DotProduct(f.Right), b = dv3.DotProduct(f.Up), len = Math.Sqrt(a * a + b * b);
                                if (len * AnnFt > 1.0) { dDu = a / len; dDv = b / len; }
                            }
                        }

                        // 2) 解析呼叫端的 line（舊式 u1/v1/u2/v2；或 origin+direction；或 positionAxis+positionMm；或 through 單點）
                        bool legacy = ln["u1"] != null && ln["v1"] != null && ln["u2"] != null && ln["v2"] != null;
                        double? cDu = null, cDv = null, pU = null, pV = null, posMm = null;
                        string posAxis = ln["positionAxis"]?.Value<string>()?.ToLowerInvariant();
                        if (legacy)
                        {
                            double lu1 = ln["u1"].Value<double>(), lv1 = ln["v1"].Value<double>();
                            double ldx = ln["u2"].Value<double>() - lu1, ldy = ln["v2"].Value<double>() - lv1;
                            double llen = Math.Sqrt(ldx * ldx + ldy * ldy);
                            pU = lu1; pV = lv1;
                            if (llen > 1e-6) { cDu = ldx / llen; cDv = ldy / llen; }
                        }
                        else
                        {
                            JObject org = ln["origin"] as JObject ?? ln["through"] as JObject;
                            if (org != null && org["u"] != null && org["v"] != null) { pU = org["u"].Value<double>(); pV = org["v"].Value<double>(); }
                            else if (ln["u"] != null && ln["v"] != null && ln["u"].Type != JTokenType.Null) { pU = ln["u"].Value<double>(); pV = ln["v"].Value<double>(); }
                            JObject dr = ln["direction"] as JObject;
                            if (dr != null)
                            {
                                JToken tu = dr["du"] ?? dr["u"], tv = dr["dv"] ?? dr["v"];
                                if (tu != null && tv != null)
                                {
                                    double ddx = tu.Value<double>(), ddy = tv.Value<double>(), dl = Math.Sqrt(ddx * ddx + ddy * ddy);
                                    if (dl > 1e-9) { cDu = ddx / dl; cDv = ddy / dl; }
                                }
                            }
                            if (ln["positionMm"] != null && ln["positionMm"].Type != JTokenType.Null) posMm = ln["positionMm"].Value<double>();
                        }

                        // 3) 決定最終方向；呼叫端方向與推得方向差 > 1° 時修正並警告
                        double fDu, fDv;
                        bool corrected = false;
                        if (dDu.HasValue)
                        {
                            fDu = dDu.Value; fDv = dDv.Value;
                            if (cDu.HasValue)
                            {
                                double dotc = Math.Abs(cDu.Value * fDu + cDv.Value * fDv);
                                if (dotc < Math.Cos(Math.PI / 180.0))
                                {
                                    corrected = true;
                                    textWarnings.Add($"標註線方向必須垂直於被標註的參考面；收到的方向為 ({cDu.Value:F3}, {cDv.Value:F3})，應為 ({fDu:F3}, {fDv:F3})，已自動修正為應有方向（線仍通過你給的位置）");
                                }
                                else if (cDu.Value * fDu + cDv.Value * fDv < 0) { fDu = cDu.Value; fDv = cDv.Value; }
                            }
                        }
                        else if (cDu.HasValue) { fDu = cDu.Value; fDv = cDv.Value; }
                        else throw new Exception("無法由參考推得標註線方向（參考在這張視圖上端視成點或幾何不明），請在 line 提供 direction（或 u1/v1/u2/v2）");
                        string fOrient = AnnOrientation(fDu, fDv);
                        string dirInfo = $"推得的量測方向 (du,dv)=({(dDu.HasValue ? dDu.Value.ToString("F3") : "無")},{(dDv.HasValue ? dDv.Value.ToString("F3") : "無")})，送出的線方向 ({fDu:F3},{fDv:F3})，{fOrient}";

                        // 4) 決定線通過的點
                        double reqU, reqV;
                        string derivedCoord = null;
                        if (posMm.HasValue && !pU.HasValue)
                        {
                            if (fOrient == "oblique")
                                throw new Exception($"標註線為斜向（{dirInfo}），positionAxis／positionMm 不適用，請改用 origin＋direction 或 through 單點");
                            string needAxis = fOrient == "alongU" ? "v" : "u";
                            if (posAxis != null && posAxis != needAxis)
                                throw new Exception($"這條標註線沿 {(fOrient == "alongU" ? "U" : "V")} 方向（{dirInfo}），位置座標軸必須是 {needAxis}，收到的 positionAxis 是 {posAxis}；沿線方向的座標沒有意義");
                            var alongPts = measures.Where(x => x.Pt != null).Select(x => fOrient == "alongU" ? f.U(x.Pt) : f.V(x.Pt)).ToList();
                            double along = alongPts.Count > 0 ? alongPts.Average() : 0;
                            if (fOrient == "alongU") { reqU = along; reqV = posMm.Value; derivedCoord = "u"; } else { reqU = posMm.Value; reqV = along; derivedCoord = "v"; }
                        }
                        else if (pU.HasValue) { reqU = pU.Value; reqV = pV.Value; }
                        else throw new Exception("line 缺少位置：請給 u1/v1/u2/v2、origin＋direction、through{u,v}，或 positionAxis＋positionMm");

                        Line line;
                        if (legacy && !corrected)
                            line = Line.CreateBound(f.FromUV(ln["u1"].Value<double>(), ln["v1"].Value<double>()), f.FromUV(ln["u2"].Value<double>(), ln["v2"].Value<double>()));
                        else
                            line = Line.CreateBound(f.FromUV(reqU - fDu * 500, reqV - fDv * 500), f.FromUV(reqU + fDu * 500, reqV + fDv * 500));
                        string datumReferenceSource = null;

                        // 文字位置先驗證（建標註之前）：每個非 null 項目都要有 u 與 v
                        JArray tps = it["textPositions"] as JArray;
                        if (tps != null)
                        {
                            for (int k = 0; k < tps.Count; k++)
                            {
                                if (tps[k].Type == JTokenType.Null) continue;
                                JObject tpk = tps[k] as JObject;
                                if (tpk == null || tpk["u"] == null || tpk["v"] == null || tpk["u"].Type == JTokenType.Null || tpk["v"].Type == JTokenType.Null)
                                    throw new Exception($"textPositions[{k}] 必須是 {{u, v}}（視圖座標 mm）或 null");
                            }
                        }

                        IdType typeId = it["typeId"]?.Value<IdType>() ?? 0;
                        DimensionType dt = typeId > 0 ? doc.GetElement(typeId.ToElementId()) as DimensionType : null;

                        Dimension dim = null;
                        using (Transaction t = TransactionHelper.Begin(doc, "建立尺寸標註"))
                        {
                            t.Start();

                            // 基準（Grid／Level）參考的取得方式依序嘗試：elementReference（new Reference(元件)，標註基準的
                            // 正常用法）→ stable（還原字串）→ gridCurve → viewSpecificCurve（Level：levelPlane 排在 stable 前）。
                            bool anyGrid = false, anyLevel = false;
                            var datumEls = new Element[parsedRefs.Count];
                            for (int di = 0; di < parsedRefs.Count; di++)
                            {
                                try
                                {
                                    Reference pr0 = parsedRefs[di];
                                    bool lk = pr0.LinkedElementId != null && pr0.LinkedElementId != ElementId.InvalidElementId;
                                    Element e0 = lk ? null : doc.GetElement(pr0.ElementId);
                                    if (e0 is Grid) { datumEls[di] = e0; anyGrid = true; }
                                    else if (e0 is Level) { datumEls[di] = e0; anyLevel = true; }
                                }
                                catch { }
                            }
                            var strategies = new List<string>();
                            if (anyGrid || anyLevel)
                            {
                                strategies.Add("elementReference");
                                if (anyLevel) strategies.Add("levelPlane");
                                strategies.Add("stable");
                                if (anyGrid) { strategies.Add("gridCurve"); strategies.Add("viewSpecificCurve"); }
                            }
                            else strategies.Add("stable");

                            Reference ResolveDatum(string strat, Element de, Reference parsed)
                            {
                                try
                                {
                                    if (de is Grid pg)
                                    {
                                        if (strat == "elementReference" || strat == "levelPlane") return new Reference(pg);
                                        if (strat == "gridCurve") return pg.Curve?.Reference;
                                        if (strat == "viewSpecificCurve")
                                        {
                                            // 先找此視圖的 view-specific 曲線，沒有再退回 Model 範圍的曲線
                                            foreach (DatumExtentType ext in new[] { DatumExtentType.ViewSpecific, DatumExtentType.Model })
                                            {
                                                IList<Curve> vc = pg.GetCurvesInView(ext, view);
                                                if (vc != null)
                                                    foreach (Curve vcc in vc) if (vcc?.Reference != null) return vcc.Reference;
                                            }
                                            return null;
                                        }
                                    }
                                    else if (de is Level pl)
                                    {
                                        if (strat == "elementReference") return new Reference(pl);
                                        if (strat == "levelPlane") return pl.GetPlaneReference();
                                    }
                                }
                                catch { }
                                return null;
                            }

                            var failures = new List<string>();
                            foreach (string strat in strategies)
                            {
                                var raS = new ReferenceArray();
                                bool changed = strat == "stable";
                                for (int di = 0; di < parsedRefs.Count; di++)
                                {
                                    Reference use = parsedRefs[di];
                                    if (datumEls[di] != null && strat != "stable")
                                    {
                                        Reference alt = ResolveDatum(strat, datumEls[di], parsedRefs[di]);
                                        if (alt != null) { use = alt; changed = true; }
                                    }
                                    raS.Append(use);
                                }
                                if (!changed) { failures.Add($"{strat}：沒有可替換的基準參考（元件不是 Grid／Level，或取不到該種參考）"); continue; }
                                try
                                {
                                    dim = dt != null ? doc.Create.NewDimension(view, line, raS, dt) : doc.Create.NewDimension(view, line, raS);
                                    if (datumEls.Any(x => x != null)) datumReferenceSource = strat;
                                    break;
                                }
                                catch (Exception sex) { failures.Add($"{strat}：{sex.Message}"); dim = null; }
                            }
                            if (dim == null)
                                throw new Exception($"Revit 拒絕這組參考。{dirInfo}。依序嘗試：{string.Join("；", failures)}。逐項診斷：{string.Join("；", refDiag)}");
                            if (dim == null) throw new Exception("Revit 沒有建立標註（參考可能不平行或不在此視圖）");
                            TransactionHelper.CommitOrThrow(t);
                        }
                        if (!dim.IsValidObject) throw new Exception("標註建立後被 Revit 刪除（參考無效）");

                        // 文字位置（選填）：每段一個 {u,v}，null 表示不動

                        // 實測：參考 Level（GetPlaneReference）的標註在剖面裡建得出來、量得到數值，
                        // 但不會顯示，用視圖篩選也找不到。建完就檢查，看不到要讓呼叫端知道（改用實體面重建）。
                        ElementId newId = dim.Id;
                        bool inCollector = new FilteredElementCollector(doc, view.Id)
                            .OfClass(typeof(Dimension)).ToElementIds().Contains(newId);
                        if (!inCollector)
                            textWarnings.Add("標註建立了但在這張視圖上不顯示（常見原因：參考了 Level）。請刪掉，改用該高程上看得見的實體面重建");

                        // 不可默默丟參考：比對建出的標註實際帶的參考與段數
                        int requestedRefCount = parsedRefs.Count, createdRefCount = -1;
                        try
                        {
                            createdRefCount = dim.References.Size;
                            var have = new Dictionary<string, int>();
                            foreach (Reference cr in dim.References)
                            {
                                string key = AnnId(cr.ElementId) + "|" + (cr.LinkedElementId == null ? -1 : AnnId(cr.LinkedElementId));
                                have.TryGetValue(key, out int hv); have[key] = hv + 1;
                            }
                            var missing = new List<int>();
                            for (int mi = 0; mi < parsedRefs.Count; mi++)
                            {
                                Reference rq = parsedRefs[mi];
                                string key = AnnId(rq.ElementId) + "|" + (rq.LinkedElementId == null ? -1 : AnnId(rq.LinkedElementId));
                                if (have.TryGetValue(key, out int hv2) && hv2 > 0) have[key] = hv2 - 1;
                                else missing.Add(mi);
                            }
                            int createdSegs = dim.NumberOfSegments > 0 ? dim.NumberOfSegments : 1;
                            if (createdRefCount < requestedRefCount || missing.Count > 0 || createdSegs < requestedRefCount - 1)
                                textWarnings.Insert(0, $"【參考遺失】要求 {requestedRefCount} 個參考，標註實際只帶 {createdRefCount} 個、{createdSegs} 段（預期 {requestedRefCount - 1} 段），總長與原標註不同。"
                                    + (missing.Count > 0 ? $"結果中找不到 references[{string.Join(", ", missing)}]（依元件 id 比對）。" : "")
                                    + "標註已保留，請核對後重建或手動補上。");
                        }
                        catch (Exception rex) { textWarnings.Add("無法比對建出標註的參考數：" + rex.Message); }

                        // 讀回實際建出的標註線（dim.Curve 常是無界線：不能呼叫 GetEndPoint，用 Origin／Direction）
                        object createdLineJson = null;
                        object lineOffsetVal = null;
                        bool insideCrop = true;
                        {
                            Line cl = null;
                            string clWhy = null;
                            try
                            {
                                Curve dc = dim.Curve;
                                cl = dc as Line;
                                if (cl == null) clWhy = $"dim.Curve 型別為 {(dc == null ? "null" : dc.GetType().Name)}，不是直線";
                            }
                            catch (Exception ce2) { clWhy = "讀取 dim.Curve 失敗：" + ce2.Message; }

                            AnnLineInfo ci = null;
                            if (cl != null)
                            {
                                try
                                {
                                    ci = AnnReadLine(f, cl);
                                    createdLineJson = AnnLineToJson(f, cl);
                                    if (Math.Abs(ci.Du * fDu + ci.Dv * fDv) >= Math.Cos(Math.PI / 180.0))
                                    {
                                        double off = Math.Abs((ci.OriginU - reqU) * fDv - (ci.OriginV - reqV) * fDu);
                                        lineOffsetVal = Math.Round(off, 1);
                                        if (off > 1.0)
                                            textWarnings.Add($"建出的標註線與要求的線相差 {Math.Round(off, 1)} mm（垂直於線方向）；實際位置見 createdLine.positionMm");
                                    }
                                    else lineOffsetVal = $"無法比較：建出的線方向 ({ci.Du:F3},{ci.Dv:F3}) 與要求方向 ({fDu:F3},{fDv:F3}) 不平行";
                                }
                                catch (Exception ce3) { clWhy = "解析建出的標註線失敗：" + ce3.Message; cl = null; ci = null; }
                            }
                            if (cl == null)
                            {
                                createdLineJson = clWhy ?? "無法讀取建出的標註線";
                                lineOffsetVal = "無法計算：" + (clWhy ?? "無法讀取建出的標註線");
                            }

                            // 可見性：以標註自己的幾何（BoundingBox 與標註線位置座標）對照啟用中的裁剪範圍
                            try
                            {
                                AnnRange cropR = AnnCropRange(view, f);
                                if (cropR != null)
                                {
                                    bool bboxOk = true;
                                    try
                                    {
                                        BoundingBoxXYZ dbb = dim.get_BoundingBox(view);
                                        if (dbb != null)
                                        {
                                            AnnRange rg = AnnBoxRange(f, dbb, null);
                                            if (!rg.Empty) bboxOk = rg.OverlapsUV(cropR, 1.0);
                                        }
                                    }
                                    catch { }
                                    bool posOk = true;
                                    if (ci != null && ci.Orientation == "alongU") posOk = ci.OriginV >= cropR.MinV - 1.0 && ci.OriginV <= cropR.MaxV + 1.0;
                                    else if (ci != null && ci.Orientation == "alongV") posOk = ci.OriginU >= cropR.MinU - 1.0 && ci.OriginU <= cropR.MaxU + 1.0;
                                    insideCrop = bboxOk && posOk;
                                }
                            }
                            catch (Exception ce4) { textWarnings.Add("裁剪範圍檢查失敗：" + ce4.Message); }
                        }
                        bool visibleInView = inCollector && insideCrop;
                        if (!insideCrop)
                            textWarnings.Add("標註建立了，但標註線落在這張視圖的裁剪範圍之外，畫面上看不到。請檢查 line 的位置（只有垂直於線方向的座標有意義）與參考是否在這張視圖的範圍內，或刪除後重建");
                        if (tps != null && tps.Count > 0)
                        {
                          // 標註已經提交；文字位置失敗只回報警告，不能讓這一項變成 success:false（會留下找不到的孤兒標註）
                          try
                          {
                            using (Transaction t = TransactionHelper.Begin(doc, "調整標註文字位置"))
                            {
                                t.Start();
                                if (dim.NumberOfSegments > 0)
                                {
                                    for (int k = 0; k < tps.Count && k < dim.NumberOfSegments; k++)
                                    {
                                        if (!(tps[k] is JObject tp)) continue;
                                        DimensionSegment seg = dim.Segments.get_Item(k);
                                        if (seg.IsTextPositionAdjustable()) seg.TextPosition = f.FromUV(tp["u"].Value<double>(), tp["v"].Value<double>());
                                        else textWarnings.Add($"第 {k} 段文字位置不能調整");
                                    }
                                }
                                else if (tps[0] is JObject tp0)
                                {
                                    if (dim.IsTextPositionAdjustable()) dim.TextPosition = f.FromUV(tp0["u"].Value<double>(), tp0["v"].Value<double>());
                                    else textWarnings.Add("文字位置不能調整");
                                }
                                TransactionHelper.CommitOrThrow(t);
                            }
                          }
                          catch (Exception tex)
                          {
                              textWarnings.Add($"標註已建立（id {AnnId(dim.Id)}），但調整文字位置失敗：{tex.Message}");
                          }
                        }

                        var values = new List<double?>();
                        if (dim.NumberOfSegments > 0)
                            foreach (DimensionSegment s in dim.Segments) values.Add(s.Value.HasValue ? Math.Round(s.Value.Value * AnnFt, 1) : (double?)null);
                        else
                            values.Add(dim.Value.HasValue ? Math.Round(dim.Value.Value * AnnFt, 1) : (double?)null);

                        results.Add(new { index = i, success = true, id = AnnId(dim.Id), visibleInView, valuesMm = values, createdLine = createdLineJson, lineOffsetMm = lineOffsetVal, requestedReferenceCount = requestedRefCount, createdReferenceCount = createdRefCount, requestedLine = new { origin = new { u = reqU, v = reqV }, derivedAlongLineCoordinate = derivedCoord != null, derivedCoordinate = derivedCoord, direction = new { du = Math.Round(fDu, 4), dv = Math.Round(fDv, 4) }, orientation = fOrient }, datumReferenceSource, textWarnings });
                        okCount++;
                    }
                    catch (Exception ex)
                    {
                        results.Add(new { index = i, success = false, error = ex.Message });
                    }
                }
                tg.Assimilate();
            }

            return new
            {
                viewId = AnnId(view.Id),
                viewName = view.Name,
                created = okCount,
                failed = results.Count - okCount,
                results,
            };
        }

        /// <summary>
        /// 在剖面／平面上替梯跑（可在連結模型）建踏板／豎板編號。可指定照某個既有編號的類型與設定（copyFromNumberSystemId），
        /// parameterOverrides 覆寫個別參數（例如起始編號）。
        /// </summary>
        private object CreateStairTreadNumbers(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            View view = AnnGetView(doc, parameters);
            JArray items = parameters["items"] as JArray ?? throw new Exception("缺少 items");

            var results = new List<object>();
            using (var tg = new TransactionGroup(doc, "建立踏板編號"))
            {
                tg.Start();
                for (int i = 0; i < items.Count; i++)
                {
                    JObject it = items[i] as JObject;
                    try
                    {
                        long linkId = it?["linkInstanceId"]?.Value<long>() ?? 0;
                        IdType runId = it?["runId"]?.Value<IdType>() ?? 0;
                        RevitLinkInstance li = linkId > 0 ? doc.GetElement(((IdType)linkId).ToElementId()) as RevitLinkInstance : null;
                        if (linkId > 0 && li == null) throw new Exception($"找不到連結實體 ID: {linkId}");
                        Document rdoc = li?.GetLinkDocument() ?? doc;
                        StairsRun run = rdoc.GetElement(runId.ToElementId()) as StairsRun
                                        ?? throw new Exception($"找不到梯跑 ID: {runId}");

                        string optText = it["referenceOption"]?.Value<string>() ?? "Center";
                        if (!Enum.TryParse(optText, true, out StairsNumberSystemReferenceOption opt))
                            throw new Exception($"referenceOption 不認得: {optText}（Center/Left/Right/LeftQuarter/RightQuarter）");

                        NumberSystem src = null;
                        IdType srcId = it["copyFromNumberSystemId"]?.Value<IdType>() ?? 0;
                        if (srcId > 0)
                            src = doc.GetElement(srcId.ToElementId()) as NumberSystem ?? throw new Exception($"找不到來源編號 ID: {srcId}");

                        var numbered = li != null ? new LinkElementId(li.Id, run.Id) : new LinkElementId(run.Id);
                        Stairs st = run.GetStairs();
                        ElementId baseLevel = st?.get_Parameter(BuiltInParameter.STAIRS_BASE_LEVEL_PARAM)?.AsElementId() ?? ElementId.InvalidElementId;
                        var levelLid = li != null ? new LinkElementId(li.Id, baseLevel) : new LinkElementId(baseLevel);

                        NumberSystem ns;
                        string createdWith;
                        var paramWarnings = new List<string>();
                        using (Transaction t = TransactionHelper.Begin(doc, "建立踏板編號"))
                        {
                            t.Start();
                            try
                            {
                                ns = NumberSystem.Create(doc, view.Id, numbered, opt, levelLid);
                                createdWith = "option+level";
                            }
                            catch (Exception ex1)
                            {
                                Reference r = run.GetNumberSystemReference(opt);
                                if (li != null) r = r.CreateLinkReference(li);
                                ns = NumberSystem.Create(doc, view.Id, numbered, r);
                                createdWith = "reference（option+level 失敗：" + ex1.Message + "）";
                            }

                            JObject overrides = it["parameterOverrides"] as JObject;
                            var overrideNames = new HashSet<string>(overrides?.Properties().Select(p => p.Name) ?? Enumerable.Empty<string>());

                            if (src != null)
                            {
                                if (src.GetTypeId() != ns.GetTypeId()) ns.ChangeTypeId(src.GetTypeId());
                                ns.NumberDisplayRule = src.NumberDisplayRule;
                                ns.JustifyOption = src.JustifyOption;
                                ns.JustifyOffset = src.JustifyOffset;
                                ns.NumberOrientation = src.NumberOrientation;
                                ns.ReferenceOffset = src.ReferenceOffset;
                                foreach (Parameter sp in src.Parameters)
                                {
                                    if (sp?.Definition == null || sp.IsReadOnly || overrideNames.Contains(sp.Definition.Name)) continue;
                                    if (sp.StorageType == StorageType.ElementId || sp.StorageType == StorageType.None) continue;
                                    Parameter tp = ns.LookupParameter(sp.Definition.Name);
                                    if (tp == null || tp.IsReadOnly) continue;
                                    try
                                    {
                                        switch (sp.StorageType)
                                        {
                                            case StorageType.Integer: if (tp.AsInteger() != sp.AsInteger()) tp.Set(sp.AsInteger()); break;
                                            case StorageType.Double: if (Math.Abs(tp.AsDouble() - sp.AsDouble()) > 1e-9) tp.Set(sp.AsDouble()); break;
                                            case StorageType.String: if (tp.AsString() != sp.AsString()) tp.Set(sp.AsString() ?? ""); break;
                                        }
                                    }
                                    catch (Exception pex) { paramWarnings.Add($"{sp.Definition.Name}: {pex.Message}"); }
                                }
                            }

                            if (overrides != null)
                            {
                                foreach (JProperty p in overrides.Properties())
                                {
                                    Parameter tp = ns.LookupParameter(p.Name);
                                    if (tp == null) { paramWarnings.Add($"找不到參數 {p.Name}"); continue; }
                                    try
                                    {
                                        switch (tp.StorageType)
                                        {
                                            case StorageType.Integer: tp.Set(p.Value.Value<int>()); break;
                                            case StorageType.Double:
                                                if (p.Value.Type == JTokenType.String) tp.SetValueString(p.Value.Value<string>());
                                                else tp.Set(p.Value.Value<double>());
                                                break;
                                            case StorageType.String: tp.Set(p.Value.Value<string>()); break;
                                            default: paramWarnings.Add($"{p.Name} 型別 {tp.StorageType} 不支援覆寫"); break;
                                        }
                                    }
                                    catch (Exception pex) { paramWarnings.Add($"{p.Name}: {pex.Message}"); }
                                }
                            }

                            TransactionHelper.CommitOrThrow(t);
                        }

                        results.Add(new
                        {
                            index = i,
                            success = true,
                            id = AnnId(ns.Id),
                            runId = AnnId(run.Id),
                            risers = run.ActualRisersNumber,
                            referenceOption = opt.ToString(),
                            createdWith,
                            paramWarnings,
                        });
                    }
                    catch (Exception ex)
                    {
                        results.Add(new { index = i, success = false, error = ex.Message });
                    }
                }
                tg.Assimilate();
            }

            return new { viewId = AnnId(view.Id), viewName = view.Name, results };
        }

        #endregion
    }
}
