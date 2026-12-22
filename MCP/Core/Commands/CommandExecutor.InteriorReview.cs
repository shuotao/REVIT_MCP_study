using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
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
    /// 室內裝修審查圖說工具（domain/interior-review-drawings.md）
    ///   get_room_area_decomposition          — Room 牆心邊界 → 矩形/三角形/梯形/扇形分割
    ///   get_ceiling_boundaries               — Ceiling Sketch 邊界（可分割、依 Type 分組）
    ///   create_area_calculation_drafting_view — Drafting View 面積計算圖（單線圖＋編號＋邊長＋計算式）
    ///   create_walking_distance_review        — 步行距離 / 重複步距檢討文字
    ///   create_fire_compartment_review        — 防火區劃面積檢討文字
    ///   set_project_information               — 寫入 Project Information（缺參數可建立）
    /// 單位：輸入/輸出座標 mm；計算式 m、2 位小數；邊長標註 cm。
    /// </summary>
    public partial class CommandExecutor
    {
        private const double IR_M_TO_FT = 1.0 / 0.3048;

        #region 共用

        private static SpatialElementBoundaryLocation ParseBoundaryLocation(string s, SpatialElementBoundaryLocation fallback)
        {
            switch ((s ?? "").Trim().ToLowerInvariant())
            {
                case "center": return SpatialElementBoundaryLocation.Center;
                case "finish": return SpatialElementBoundaryLocation.Finish;
                case "corecenter": return SpatialElementBoundaryLocation.CoreCenter;
                case "coreboundary": return SpatialElementBoundaryLocation.CoreBoundary;
                default: return fallback;
            }
        }

        private static List<List<Curve>> GetRoomLoops(SpatialElement room, SpatialElementBoundaryLocation loc)
        {
            var opt = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = loc };
            var segs = room.GetBoundarySegments(opt);
            var loops = new List<List<Curve>>();
            if (segs == null) return loops;
            foreach (var loop in segs)
                loops.Add(loop.Select(s => s.GetCurve()).Where(c => c != null).ToList());
            return loops;
        }

        private static List<List<Curve>> GetCeilingLoops(Document doc, Ceiling ceiling, out string source)
        {
            var loops = new List<List<Curve>>();
            source = "sketch";
            try
            {
                if (ceiling.SketchId != null && ceiling.SketchId != ElementId.InvalidElementId)
                {
                    if (doc.GetElement(ceiling.SketchId) is Sketch sk && sk.Profile != null)
                    {
                        foreach (CurveArray arr in sk.Profile)
                        {
                            var l = new List<Curve>();
                            foreach (Curve c in arr) l.Add(c);
                            if (l.Count > 0) loops.Add(l);
                        }
                    }
                }
            }
            catch { loops.Clear(); }

            if (loops.Count > 0) return loops;

            // 後備：取底面邊緣
            source = "bottom_face";
            try
            {
                foreach (Reference r in HostObjectUtils.GetBottomFaces(ceiling))
                {
                    if (ceiling.GetGeometryObjectFromReference(r) is Face f)
                        foreach (CurveLoop cl in f.GetEdgesAsCurveLoops())
                            loops.Add(cl.ToList());
                }
            }
            catch { }
            return loops;
        }

        private static List<List<Curve>> GetFilledRegionLoops(FilledRegion fr)
        {
            return fr.GetBoundaries().Select(cl => cl.ToList()).ToList();
        }

        private static object SerializePiece(InteriorAreaDecomposer.AreaPiece p, int index)
        {
            return new
            {
                Index = index,
                Label = InteriorAreaDecomposer.CircledNumber(index),
                Shape = p.Shape,
                Sign = p.Sign,
                Dimensions = p.Dimensions,
                AreaM2 = InteriorAreaDecomposer.R2(p.Sign * p.RoundedArea),
                ExactAreaM2 = Math.Round(p.Sign * p.ExactArea, 4),
                Expression = p.Expression,
                Formula = $"{index}. {p.Formula}",
                Deductions = p.Deductions.Count == 0 ? null : p.Deductions.Select(d => new
                {
                    d.Shape, d.Dimensions, d.Expression,
                    VerticesMm = d.Vertices.Select(v => new[] { Math.Round(v[0] * 1000, 1), Math.Round(v[1] * 1000, 1) }).ToList()
                }).ToList(),
                CenterMm = new[] { Math.Round(p.Cx * 1000, 1), Math.Round(p.Cy * 1000, 1) },
                VerticesMm = p.Vertices.Select(v => new[] { Math.Round(v[0] * 1000, 1), Math.Round(v[1] * 1000, 1) }).ToList()
            };
        }

        private static object SerializeLoops(List<List<InteriorAreaDecomposer.BEdge>> loops)
        {
            return loops.Select(l => l.Select(e => e.IsArc
                ? (object)new
                {
                    Type = "arc",
                    StartMm = new[] { Math.Round(e.X0 * 1000, 1), Math.Round(e.Y0 * 1000, 1) },
                    EndMm = new[] { Math.Round(e.X1 * 1000, 1), Math.Round(e.Y1 * 1000, 1) },
                    CenterMm = new[] { Math.Round(e.Cx * 1000, 1), Math.Round(e.Cy * 1000, 1) },
                    RadiusM = InteriorAreaDecomposer.R2(e.R),
                    AngleDeg = Math.Round(e.Theta * 180 / Math.PI, 2)
                }
                : new
                {
                    Type = "line",
                    StartMm = new[] { Math.Round(e.X0 * 1000, 1), Math.Round(e.Y0 * 1000, 1) },
                    EndMm = new[] { Math.Round(e.X1 * 1000, 1), Math.Round(e.Y1 * 1000, 1) },
                    LengthM = InteriorAreaDecomposer.R2(Math.Sqrt((e.X1 - e.X0) * (e.X1 - e.X0) + (e.Y1 - e.Y0) * (e.Y1 - e.Y0)))
                }).ToList()).ToList();
        }

        private static double? ReadNullableDouble(JToken t)
        {
            if (t == null || t.Type == JTokenType.Null) return null;
            return t.Value<double>();
        }

        // ReadIdList(JToken) 重用 CommandExecutor.ViewDuplicate.cs 的既有 helper。

        private View ResolveViewOrActive(Document doc, JObject parameters)
        {
            IdType viewId = parameters["viewId"]?.Value<IdType>() ?? 0;
            View view = viewId != 0 ? doc.GetElement(viewId.ToElementId()) as View : _uiApp.ActiveUIDocument.ActiveView;
            if (view == null) throw new Exception(viewId != 0 ? $"找不到視圖 ID: {viewId}" : "沒有作用中視圖");
            return view;
        }

        /// <summary>依 id / 名稱（完全相符優先，其次包含）取得 TextNoteType；找不到時退回第一個並記錄警告。</summary>
        private static TextNoteType ResolveTextNoteType(Document doc, IdType? typeId, string typeName, List<string> warnings)
        {
            if (typeId.HasValue && typeId.Value != 0)
            {
                if (doc.GetElement(typeId.Value.ToElementId()) is TextNoteType byId) return byId;
                warnings?.Add($"找不到 TextNoteType ID {typeId.Value}，改用預設類型。");
            }
            var all = new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).Cast<TextNoteType>().ToList();
            if (all.Count == 0) throw new Exception("專案中找不到任何 TextNoteType");
            if (!string.IsNullOrWhiteSpace(typeName))
            {
                var t = all.FirstOrDefault(x => x.Name == typeName)
                        ?? all.FirstOrDefault(x => x.Name.IndexOf(typeName, StringComparison.OrdinalIgnoreCase) >= 0);
                if (t != null) return t;
                warnings?.Add($"找不到 TextNoteType「{typeName}」，改用預設類型「{all[0].Name}」。");
            }
            ElementId defId = doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
            return (defId != null && defId != ElementId.InvalidElementId ? doc.GetElement(defId) as TextNoteType : null) ?? all[0];
        }

        private static HorizontalTextAlignment ParseHAlign(string s)
        {
            switch ((s ?? "").Trim().ToLowerInvariant())
            {
                case "center": return HorizontalTextAlignment.Center;
                case "right": return HorizontalTextAlignment.Right;
                default: return HorizontalTextAlignment.Left;
            }
        }

        private static TextNote IrCreateText(Document doc, View view, XYZ pt, string text, ElementId typeId,
            double rotationRad = 0, HorizontalTextAlignment h = HorizontalTextAlignment.Left,
            VerticalTextAlignment v = VerticalTextAlignment.Top)
        {
            var opt = new TextNoteOptions
            {
                TypeId = typeId,
                HorizontalAlignment = h,
                VerticalAlignment = v,
                Rotation = rotationRad,
                KeepRotatedTextReadable = true
            };
            return TextNote.Create(doc, view.Id, pt, text, opt);
        }

        private static void IrApplyLineStyle(Document doc, CurveElement ce, string styleName, List<string> warnings)
        {
            if (string.IsNullOrWhiteSpace(styleName)) return;
            foreach (ElementId sid in ce.GetLineStyleIds())
            {
                Element st = doc.GetElement(sid);
                if (st != null && st.Name == styleName) { ce.LineStyle = st; return; }
            }
            foreach (ElementId sid in ce.GetLineStyleIds())
            {
                Element st = doc.GetElement(sid);
                if (st != null && st.Name.IndexOf(styleName, StringComparison.OrdinalIgnoreCase) >= 0) { ce.LineStyle = st; return; }
            }
            if (warnings != null && !warnings.Any(w => w.Contains(styleName)))
                warnings.Add($"找不到線型「{styleName}」，使用預設線型。");
        }

        private static XYZ M2Ft(double x, double y) => new XYZ(x * IR_M_TO_FT, y * IR_M_TO_FT, 0);

        /// <summary>
        /// 區域編號：Detail Line 畫圓＋圓心數字 TextNote（不用帶圈字元 ①…，數字不受上限限制）。
        /// 半徑依文字高與位數：r = 字高 *（0.55 + 0.3*位數）（圖面 mm）。回傳圓半徑（ft，模型）。
        /// </summary>
        private static double IrDrawCircledNumber(Document doc, View view, XYZ c, int n, TextNoteType labelType, string lineStyle, List<string> warnings, double? radiusFt = null)
        {
            string txt = n.ToString(CultureInfo.InvariantCulture);
            double hFt = labelType?.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 0;
            if (hFt <= 0) hFt = 2.5 / 304.8;
            double rFt = radiusFt ?? hFt * (0.55 + 0.3 * txt.Length) * view.Scale;
            var arc = Arc.Create(c, rFt, 0, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY);
            var dc = doc.Create.NewDetailCurve(view, arc);
            IrApplyLineStyle(doc, dc, lineStyle, warnings);
            IrCreateText(doc, view, c, txt, labelType.Id, 0, HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);
            return rFt;
        }

        /// <summary>視圖名稱前綴：取第一個「_」或「 - 」之前的文字。</summary>
        internal static string IrViewNamePrefix(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            int a = name.IndexOf('_'); int b = name.IndexOf(" - ", StringComparison.Ordinal);
            int cut = a < 0 ? b : (b < 0 ? a : Math.Min(a, b));
            return cut > 0 ? name.Substring(0, cut).Trim() : name.Trim();
        }

        private static DetailCurve IrDrawLine(Document doc, View view, double x0, double y0, double x1, double y1)
        {
            XYZ a = M2Ft(x0, y0), b = M2Ft(x1, y1);
            if (a.DistanceTo(b) < doc.Application.ShortCurveTolerance) return null;
            return doc.Create.NewDetailCurve(view, Line.CreateBound(a, b));
        }

        private static DetailCurve IrDrawArc(Document doc, View view, InteriorAreaDecomposer.BEdge e)
        {
            var pts = InteriorAreaDecomposer.ArcPoints(e, 2);
            Arc arc = Arc.Create(M2Ft(pts[0][0], pts[0][1]), M2Ft(pts[2][0], pts[2][1]), M2Ft(pts[1][0], pts[1][1]));
            return doc.Create.NewDetailCurve(view, arc);
        }

        #endregion

        #region 1. get_room_area_decomposition

        private object GetRoomAreaDecomposition(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var rooms = CollectInteriorRooms(doc, parameters);
            var loc = ParseBoundaryLocation(parameters["boundaryLocation"]?.Value<string>(), SpatialElementBoundaryLocation.Center);
            double? sweep = ReadNullableDouble(parameters["sweepAngleDeg"]);
            int index = parameters["startNumber"]?.Value<int>() ?? 1;

            var items = new List<object>();
            var formulaLines = new List<string>();
            double total = 0;
            foreach (var room in rooms)
            {
                var warnings = new List<string>();
                var loops = InteriorAreaDecomposer.FromCurveLoops(GetRoomLoops(room, loc), warnings);
                if (loops.Count == 0)
                {
                    items.Add(new { ElementId = room.Id.GetIdValue(), Name = room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(), Error = "無法取得邊界（未封閉或未放置）" });
                    continue;
                }
                var dec = InteriorAreaDecomposer.Decompose(loops, sweep);
                warnings.AddRange(dec.Warnings);
                var pieces = new List<object>();
                foreach (var p in dec.Pieces)
                {
                    pieces.Add(SerializePiece(p, index));
                    formulaLines.Add($"{index}. {p.Formula}");
                    index++;
                }
                total += dec.RoundedTotal;
                items.Add(new
                {
                    ElementId = room.Id.GetIdValue(),
                    Name = room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(),
                    Number = room.Number,
                    Level = doc.GetElement(room.LevelId)?.Name,
                    BoundaryLocation = loc.ToString(),
                    RevitRoomAreaM2 = Math.Round(room.Area * 0.09290304, 2),
                    BoundaryAreaM2 = Math.Round(dec.ExactArea, 4),
                    DecomposedTotalM2 = dec.RoundedTotal,
                    DifferenceM2 = Math.Round(dec.RoundedTotal - dec.ExactArea, 4),
                    SweepAngleDeg = dec.SweepAngleDeg,
                    PieceCount = dec.Pieces.Count,
                    Pieces = pieces,
                    BoundaryLoops = SerializeLoops(dec.Loops),
                    Warnings = warnings
                });
            }

            return new
            {
                RoomCount = rooms.Count,
                TotalM2 = InteriorAreaDecomposer.R2(total),
                TotalText = InteriorAreaDecomposer.Fmt(InteriorAreaDecomposer.R2(total)),
                FormulaLines = formulaLines,
                Rooms = items,
                Note = "計算式以已取 2 位小數的尺寸計算（可用計算機驗算）；BoundaryAreaM2 為牆心邊界精確面積，RevitRoomAreaM2 依專案面積計算設定（通常為牆面），兩者不同屬正常。"
            };
        }

        private List<Room> CollectInteriorRooms(Document doc, JObject parameters)
        {
            var ids = ReadIdList(parameters["roomIds"]);
            if (ids.Count > 0)
            {
                var list = new List<Room>();
                foreach (var id in ids)
                {
                    if (doc.GetElement(id.ToElementId()) is Room r) list.Add(r);
                    else throw new Exception($"找不到房間 ID: {id}");
                }
                return list;
            }
            string levelName = parameters["levelName"]?.Value<string>();
            if (string.IsNullOrWhiteSpace(levelName))
                throw new Exception("請提供 roomIds 或 levelName");
            Level level = FindLevel(doc, levelName, false);
            return new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                .Cast<Room>().Where(r => r.LevelId == level.Id && r.Area > 0)
                .OrderBy(r => r.Number, StringComparer.OrdinalIgnoreCase).ToList();
        }

        #endregion

        #region 3. get_ceiling_boundaries

        private class IrCeilingItem
        {
            /// <summary>Ceiling，或族群名稱含「天花」的其他品類元件（FamilyInstance，以平面投影外接矩形計算）</summary>
            public Element Ceiling;
            public ElementId LevelId;
            public string TypeName;
            public string BoundarySource;
            public double RevitAreaM2;
            public double HeightOffsetMm;
            public List<List<InteriorAreaDecomposer.BEdge>> Loops;
            public bool InApplicationScope;
            public double OverlapM2;
            public InteriorAreaDecomposer.DecompositionResult Dec;
        }

        private class IrCeilingGroup
        {
            public string TypeName;
            public List<IrCeilingItem> Items = new List<IrCeilingItem>();
            public List<InteriorAreaDecomposer.AreaPiece> Pieces = new List<InteriorAreaDecomposer.AreaPiece>();
            public double TotalM2;
            public int CancelledPairs;
            public int MergedDeductions;
            public List<string> Warnings = new List<string>();
            public string SheetExpression => string.Join("+", Pieces.Select(p => p.Expression));
        }

        private class IrCeilingSetResult
        {
            public List<IrCeilingItem> AllItems = new List<IrCeilingItem>();
            public List<IrCeilingItem> AppItems = new List<IrCeilingItem>();
            public List<IrCeilingItem> NonAppItems = new List<IrCeilingItem>();
            public List<IrCeilingGroup> Groups = new List<IrCeilingGroup>();
            public double GrandTotalM2;
            public string DefaultLevel;
            public List<string> Warnings = new List<string>();
        }

        // 族群名稱含關鍵字（預設「天花」）的非 Ceiling 元件也視為天花；以下設備/燈具類品類不納入（天花燈、天花喇叭等）
        private static readonly HashSet<BuiltInCategory> IrCeilingFamilyExcludedCats = new HashSet<BuiltInCategory>
        {
            BuiltInCategory.OST_LightingFixtures, BuiltInCategory.OST_LightingDevices, BuiltInCategory.OST_ElectricalFixtures,
            BuiltInCategory.OST_ElectricalEquipment, BuiltInCategory.OST_MechanicalEquipment, BuiltInCategory.OST_DuctTerminal,
            BuiltInCategory.OST_FireAlarmDevices, BuiltInCategory.OST_Sprinklers, BuiltInCategory.OST_CommunicationDevices,
            BuiltInCategory.OST_DataDevices, BuiltInCategory.OST_SecurityDevices, BuiltInCategory.OST_NurseCallDevices,
            BuiltInCategory.OST_TelephoneDevices, BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_GenericAnnotation
        };

        private static string IrCeilingFamilyKeyword(JObject parameters) =>
            parameters["ceilingFamilyKeyword"]?.Value<string>() is string k && !string.IsNullOrWhiteSpace(k) ? k : "天花";

        private static bool IrIsCeilingFamily(FamilyInstance fi, string keyword, bool checkCategory)
        {
            if (fi == null || fi.Symbol == null) return false;
            if (checkCategory && fi.Category != null && IrCeilingFamilyExcludedCats.Contains((BuiltInCategory)fi.Category.Id.GetIdValue())) return false;
            return (fi.Symbol.FamilyName ?? "").IndexOf(keyword, StringComparison.Ordinal) >= 0;
        }

        private static double IrMinZ(Element e)
        {
            var bb = e.get_BoundingBox(null);
            return bb?.Min.Z ?? double.NaN;
        }

        /// <summary>天花元件的計算樓層：Ceiling 用自身樓層；其他元件（常以上層樓板為主體）依視圖樓層，否則依高度落在哪一樓層。</summary>
        private static ElementId IrCeilingLevelId(Document doc, Element e, JObject parameters, string viewKey)
        {
            if (e is Ceiling c) return c.LevelId;
            IdType vid = parameters[viewKey]?.Value<IdType>() ?? parameters["contextViewId"]?.Value<IdType>() ?? 0;
            if (vid != 0 && doc.GetElement(vid.ToElementId()) is ViewPlan vp && vp.GenLevel != null) return vp.GenLevel.Id;
            string levelName = parameters["levelName"]?.Value<string>();
            if (!string.IsNullOrWhiteSpace(levelName))
            {
                var lv = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => l.Name == levelName);
                if (lv != null) return lv.Id;
            }
            double z = IrMinZ(e);
            if (!double.IsNaN(z))
            {
                var below = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                    .Where(l => l.Elevation <= z + 1e-6).OrderByDescending(l => l.Elevation).FirstOrDefault();
                if (below != null) return below.Id;
            }
            return e.LevelId;
        }

        /// <summary>非 Ceiling 天花元件的平面投影：可見實體頂點投影到 XY，依元件方向取外接矩形（m 以 ft 表示的 Line loop）。</summary>
        private static List<List<Curve>> IrFamilyFootprintLoops(FamilyInstance fi, out double areaM2)
        {
            areaM2 = 0;
            var pts = new List<XYZ>();
            void Walk(GeometryElement ge)
            {
                if (ge == null) return;
                foreach (GeometryObject go in ge)
                {
                    if (go is Solid s && s.Volume > 1e-9)
                    {
                        foreach (Edge ed in s.Edges) pts.AddRange(ed.Tessellate());
                    }
                    else if (go is GeometryInstance gi) Walk(gi.GetInstanceGeometry());
                    else if (go is Mesh m) for (int i = 0; i < m.Vertices.Count; i++) pts.Add(m.Vertices[i]);
                }
            }
            Walk(fi.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine, IncludeNonVisibleObjects = false }));
            if (pts.Count < 3) return new List<List<Curve>>();
            XYZ bx = fi.GetTransform().BasisX;
            double ang = Math.Sqrt(bx.X * bx.X + bx.Y * bx.Y) > 1e-6 ? Math.Atan2(bx.Y, bx.X) : 0;
            double ca = Math.Cos(ang), sa = Math.Sin(ang);
            double minU = double.MaxValue, maxU = double.MinValue, minV = double.MaxValue, maxV = double.MinValue;
            foreach (var p in pts)
            {
                double u = p.X * ca + p.Y * sa, v = -p.X * sa + p.Y * ca;
                minU = Math.Min(minU, u); maxU = Math.Max(maxU, u); minV = Math.Min(minV, v); maxV = Math.Max(maxV, v);
            }
            // 去掉浮點雜訊：局部尺寸取到 0.1 mm
            double q = 0.1 / 304.8;
            minU = Math.Round(minU / q) * q; maxU = Math.Round(maxU / q) * q; minV = Math.Round(minV / q) * q; maxV = Math.Round(maxV / q) * q;
            if (maxU - minU < 1e-6 || maxV - minV < 1e-6) return new List<List<Curve>>();
            XYZ P(double u, double v) => new XYZ(u * ca - v * sa, u * sa + v * ca, 0);
            var c0 = P(minU, minV); var c1 = P(maxU, minV); var c2 = P(maxU, maxV); var c3 = P(minU, maxV);
            areaM2 = (maxU - minU) * (maxV - minV) * 0.09290304;
            return new List<List<Curve>> { new List<Curve> { Line.CreateBound(c0, c1), Line.CreateBound(c1, c2), Line.CreateBound(c2, c3), Line.CreateBound(c3, c0) } };
        }

        private List<Element> CollectCeilings(Document doc, JObject parameters, string idKey = "ceilingIds", string viewKey = "viewId")
        {
            string keyword = IrCeilingFamilyKeyword(parameters);
            bool includeFamilies = parameters["includeCeilingFamilies"]?.Value<bool>() ?? true;
            var ids = ReadIdList(parameters[idKey]);
            if (ids.Count > 0)
            {
                var list = new List<Element>();
                foreach (var id in ids)
                {
                    var e = doc.GetElement(id.ToElementId());
                    if (e is Ceiling c) list.Add(c);
                    else if (e is FamilyInstance fi && IrIsCeilingFamily(fi, keyword, false)) list.Add(fi);
                    else if (e is FamilyInstance fi2)
                        throw new Exception($"元件 {id}（族群「{fi2.Symbol?.FamilyName}」）不是天花：非 Ceiling 品類的族群名稱須包含「{keyword}」");
                    else throw new Exception($"找不到天花板 ID: {id}");
                }
                return list;
            }
            IdType viewId = parameters[viewKey]?.Value<IdType>() ?? 0;
            string levelName = parameters["levelName"]?.Value<string>();
            if (viewId == 0 && string.IsNullOrWhiteSpace(levelName))
                throw new Exception("請提供 ceilingIds、levelName 或 viewId");
            FilteredElementCollector NewCol() => viewId != 0 ? new FilteredElementCollector(doc, viewId.ToElementId()) : new FilteredElementCollector(doc);
            var all = NewCol().OfClass(typeof(Ceiling)).Cast<Element>().ToList();
            var fams = includeFamilies
                ? NewCol().OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>().Where(fi => IrIsCeilingFamily(fi, keyword, true)).ToList()
                : new List<FamilyInstance>();
            if (!string.IsNullOrWhiteSpace(levelName))
            {
                // 先找名稱完全相符的樓層，避免「餐廳1FL」模糊比對到「1FL」
                Level level = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                    .FirstOrDefault(l => l.Name == levelName) ?? FindLevel(doc, levelName, false);
                all = all.Where(c => c.LevelId == level.Id).ToList();
                if (viewId == 0)
                {
                    // 無視圖時，非 Ceiling 元件依高度判斷樓層（常以上層樓板為主體，LevelId 為上層）
                    double nextElev = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                        .Where(l => l.Elevation > level.Elevation + 1e-6).Select(l => l.Elevation).DefaultIfEmpty(double.MaxValue).Min();
                    fams = fams.Where(fi => { double z = IrMinZ(fi); return !double.IsNaN(z) && z >= level.Elevation - 1e-6 && z < nextElev - 1e-6; }).ToList();
                }
            }
            all.AddRange(fams);
            return all;
        }

        private static double IrCeilingOverlapM2(List<List<InteriorAreaDecomposer.BEdge>> loops, List<IrRoomPoly> appPolys)
        {
            var polys = InteriorAreaDecomposer.ToPolylines(loops);
            if (polys.Count == 0 || appPolys.Count == 0) return 0;
            var pts = polys.SelectMany(x => x).ToList();
            var cp = new IrRoomPoly
            {
                P = polys,
                MinX = pts.Min(v => v[0]), MinY = pts.Min(v => v[1]),
                MaxX = pts.Max(v => v[0]), MaxY = pts.Max(v => v[1])
            };
            double step = Math.Min(0.10, Math.Max(0.02, Math.Min(cp.MaxX - cp.MinX, cp.MaxY - cp.MinY) / 10.0));
            return appPolys.Sum(rp => IrIntersectAreaM2(cp, rp, step));
        }

        private List<IrRoomPoly> IrCollectCeilingApplicationPolys(Document doc, JObject parameters, IEnumerable<ElementId> levelIds, string roomParam, string viewKey)
        {
            var lvlSet = new HashSet<ElementId>(levelIds.Where(id => id != null && id != ElementId.InvalidElementId));
            string phaseName = parameters["phaseName"]?.Value<string>();
            Phase ph = null;
            if (!string.IsNullOrWhiteSpace(phaseName))
                ph = IrFindPhase(doc, phaseName);
            else
            {
                IdType vid = parameters[viewKey]?.Value<IdType>() ?? parameters["contextViewId"]?.Value<IdType>() ?? 0;
                if (vid != 0 && doc.GetElement(vid.ToElementId()) is View v)
                    ph = A2ViewPhase(doc, v);
            }
            var candidates = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                .Cast<Room>().Where(r => r.Area > 0 && (lvlSet.Count == 0 || lvlSet.Contains(r.LevelId))).ToList();
            if (ph == null)
            {
                var phases = doc.Phases.Cast<Phase>().ToList();
                ph = phases.LastOrDefault(x => candidates.Any(r => IrRoomPhaseId(r) == x.Id && IrYesNo(r, roomParam)));
            }
            var appRooms = candidates.Where(r => (ph == null || IrRoomPhaseId(r) == ph.Id) && IrYesNo(r, roomParam)).ToList();
            return appRooms.Select(IrRoomPolygon).Where(p => p != null).ToList();
        }

        private IrCeilingSetResult IrBuildCeilingSet(Document doc, JObject parameters, string idKey, string viewKey, double? sweep, double viewRot, bool decompose)
        {
            var res = new IrCeilingSetResult();
            var ceilings = CollectCeilings(doc, parameters, idKey, viewKey);
            bool explicitIds = ReadIdList(parameters[idKey]).Count > 0;
            bool restrict = parameters["restrictToApplicationRooms"]?.Value<bool>() ?? !explicitIds;
            string roomParam = parameters["roomParameterName"]?.Value<string>() ?? "室裝申請範圍";
            List<IrRoomPoly> appPolys = null;
            if (restrict)
            {
                appPolys = IrCollectCeilingApplicationPolys(doc, parameters, ceilings.Select(c => IrCeilingLevelId(doc, c, parameters, viewKey)), roomParam, viewKey);
                if (appPolys.Count == 0)
                    throw new Exception($"找不到勾選「{roomParam}」的房間，無法篩選申請範圍天花（若要計算全部天花請設 restrictToApplicationRooms=false）");
            }

            foreach (var c in ceilings)
            {
                var w = new List<string>();
                ElementId lvlId = IrCeilingLevelId(doc, c, parameters, viewKey);
                if (res.DefaultLevel == null) res.DefaultLevel = doc.GetElement(lvlId)?.Name;
                string typeName;
                List<List<Curve>> raw;
                string src;
                double revitArea, hMm;
                if (c is Ceiling ceil)
                {
                    typeName = doc.GetElement(ceil.GetTypeId())?.Name ?? "(未知類型)";
                    raw = GetCeilingLoops(doc, ceil, out src);
                    revitArea = (ceil.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble() ?? 0) * 0.09290304;
                    hMm = Math.Round((ceil.get_Parameter(BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM)?.AsDouble() ?? 0) * 304.8, 1);
                }
                else
                {
                    // 非 Ceiling 品類（族群名稱含「天花」）：以族群名稱分組，取平面投影外接矩形
                    var fi = (FamilyInstance)c;
                    typeName = fi.Symbol?.FamilyName ?? "(未知族群)";
                    raw = IrFamilyFootprintLoops(fi, out revitArea);
                    src = "family_projection";
                    double lvElev = (doc.GetElement(lvlId) as Level)?.Elevation ?? 0;
                    double z = IrMinZ(fi);
                    hMm = double.IsNaN(z) ? 0 : Math.Round((z - lvElev) * 304.8, 1);
                }
                var loops = InteriorAreaDecomposer.FromCurveLoops(raw, w);

                var item = new IrCeilingItem
                {
                    Ceiling = c, LevelId = lvlId, TypeName = typeName, BoundarySource = src,
                    RevitAreaM2 = Math.Round(revitArea, 2), HeightOffsetMm = hMm, Loops = loops
                };
                if (loops.Count == 0)
                {
                    item.InApplicationScope = !restrict;
                    res.AllItems.Add(item);
                    res.Warnings.Add($"天花板 {c.Id.GetIdValue()} 無法取得邊界。");
                    continue;
                }

                double exactArea = Math.Abs(InteriorAreaDecomposer.SignedArea(loops));
                if (restrict)
                {
                    item.OverlapM2 = IrCeilingOverlapM2(loops, appPolys);
                    item.InApplicationScope = exactArea > 0 && item.OverlapM2 / exactArea >= 0.05;
                }
                else
                {
                    item.InApplicationScope = true;
                }

                if (decompose && item.InApplicationScope)
                {
                    item.Dec = InteriorAreaDecomposer.Decompose(loops, sweep);
                    res.Warnings.AddRange(w);
                    res.Warnings.AddRange(item.Dec.Warnings.Select(msg => $"[{c.Id.GetIdValue()}] {msg}"));
                }
                else
                {
                    res.Warnings.AddRange(w);
                }

                res.AllItems.Add(item);
                if (item.InApplicationScope) res.AppItems.Add(item);
                else res.NonAppItems.Add(item);
            }

            bool cancelOpp = parameters["cancelOppositePieces"]?.Value<bool>() ?? true;
            foreach (var g in res.AppItems.Where(x => x.Loops.Count > 0).GroupBy(x => x.TypeName).OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                var grp = new IrCeilingGroup { TypeName = g.Key, Items = g.ToList() };
                if (decompose)
                {
                    IEnumerable<InteriorAreaDecomposer.AreaPiece> pieces = grp.Items.SelectMany(s => s.Dec.Pieces);
                    int cp = 0, md = 0;
                    if (cancelOpp)
                        pieces = InteriorAreaDecomposer.CancelOpposites(pieces.ToList(), out cp);
                    var kept = InteriorAreaDecomposer.AbsorbDeductions(pieces.ToList(), out md);
                    if (cp > 0 || md > 0)
                    {
                        foreach (var s in grp.Items)
                        {
                            s.Dec.SplitLines = InteriorAreaDecomposer.KeepSplitLines(s.Dec.SplitLines, kept);
                            s.Dec.Pieces.RemoveAll(p => !kept.Contains(p));
                        }
                    }
                    grp.CancelledPairs = cp;
                    grp.MergedDeductions = md;
                    grp.Pieces = InteriorAreaDecomposer.OrderTopLeft(kept, viewRot);
                    grp.TotalM2 = InteriorAreaDecomposer.R2(grp.Pieces.Sum(p => p.Sign * p.RoundedArea));
                }
                else
                {
                    grp.TotalM2 = InteriorAreaDecomposer.R2(grp.Items.Sum(s => InteriorAreaDecomposer.R2(Math.Abs(InteriorAreaDecomposer.SignedArea(s.Loops)))));
                }
                res.GrandTotalM2 = InteriorAreaDecomposer.R2(res.GrandTotalM2 + grp.TotalM2);
                res.Groups.Add(grp);
            }
            return res;
        }

        private object GetCeilingBoundaries(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            bool decompose = parameters["includeDecomposition"]?.Value<bool>() ?? true;
            double? sweep = ReadNullableDouble(parameters["sweepAngleDeg"]);
            int index = parameters["startNumber"]?.Value<int>() ?? 1;
            double viewRot = 0;
            IdType vid = parameters["contextViewId"]?.Value<IdType>() ?? parameters["viewId"]?.Value<IdType>() ?? 0;
            if (vid != 0 && doc.GetElement(vid.ToElementId()) is ViewPlan vp && !vp.IsTemplate)
            {
                XYZ right = vp.CropBox?.Transform?.BasisX;
                if (right == null || Math.Sqrt(right.X * right.X + right.Y * right.Y) < 1e-6) right = vp.RightDirection;
                viewRot = Math.Atan2(right.Y, right.X);
            }

            var set = IrBuildCeilingSet(doc, parameters, "ceilingIds", "viewId", sweep, viewRot, decompose);
            var byType = new List<object>();
            var pieceMap = new Dictionary<InteriorAreaDecomposer.AreaPiece, object>();
            foreach (var grp in set.Groups)
            {
                var formulaLines = new List<string>();
                foreach (var p in grp.Pieces)
                {
                    pieceMap[p] = SerializePiece(p, index);
                    formulaLines.Add($"{index}. {p.Formula}");
                    index++;
                }
                string totalLine = $"={InteriorAreaDecomposer.Fmt(grp.TotalM2)}㎡";
                string sheetText = grp.TypeName + "\n" + grp.SheetExpression + "\n" + totalLine;
                byType.Add(new
                {
                    TypeName = grp.TypeName,
                    CeilingCount = grp.Items.Count,
                    PieceCount = grp.Pieces.Count,
                    TotalM2 = grp.TotalM2,
                    FormulaLines = formulaLines,
                    TotalLine = $"合計：{InteriorAreaDecomposer.Fmt(grp.TotalM2)}㎡",
                    SheetExpression = grp.SheetExpression,
                    SheetFormulaText = sheetText,
                    CancelledPairs = grp.CancelledPairs,
                    MergedDeductions = grp.MergedDeductions
                });
            }

            var items = set.AllItems.Select(item =>
            {
                if (item.Loops.Count == 0)
                    return (object)new { ElementId = item.Ceiling.Id.GetIdValue(), TypeName = item.TypeName, InApplicationScope = item.InApplicationScope, Error = "無法取得天花板邊界" };
                double exactArea = item.Dec?.ExactArea ?? Math.Abs(InteriorAreaDecomposer.SignedArea(item.Loops));
                var pcs = item.Dec == null ? null : item.Dec.Pieces.Select(p => pieceMap.TryGetValue(p, out var sp) ? sp : SerializePiece(p, 0)).ToList();
                return (object)new
                {
                    ElementId = item.Ceiling.Id.GetIdValue(),
                    TypeName = item.TypeName,
                    Level = doc.GetElement(item.LevelId)?.Name,
                    Category = item.Ceiling.Category?.Name,
                    HeightOffsetMm = item.HeightOffsetMm,
                    InApplicationScope = item.InApplicationScope,
                    OverlapM2 = Math.Round(item.OverlapM2, 3),
                    BoundarySource = item.BoundarySource,
                    RevitAreaM2 = item.RevitAreaM2,
                    BoundaryAreaM2 = Math.Round(exactArea, 4),
                    DecomposedTotalM2 = item.Dec?.RoundedTotal,
                    SweepAngleDeg = item.Dec?.SweepAngleDeg,
                    BoundaryLoops = SerializeLoops(item.Dec?.Loops ?? item.Loops),
                    Pieces = pcs
                };
            }).ToList();

            return new
            {
                CeilingCount = set.AllItems.Count,
                ApplicationCeilingCount = set.AppItems.Count,
                NonApplicationCeilingCount = set.NonAppItems.Count,
                GrandTotalM2 = set.GrandTotalM2,
                ByType = byType,
                Ceilings = items,
                Warnings = set.Warnings
            };
        }

        #endregion

        #region 2. create_area_calculation_drafting_view

        private class IrSourceItem
        {
            public string GroupKey;
            public string Name;
            public IdType Id;
            public InteriorAreaDecomposer.DecompositionResult Dec;
        }

        private object CreateAreaCalculationDraftingView(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            string source = (parameters["source"]?.Value<string>() ?? (parameters["areaPlanId"] != null ? "area" : parameters["viewId"] != null ? "wallcenterline" : "room")).Trim().ToLowerInvariant();
            double? sweep = ReadNullableDouble(parameters["sweepAngleDeg"]);
            int startNumber = parameters["startNumber"]?.Value<int>() ?? 1;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            int scale = parameters["scale"]?.Value<int>() ?? 100;
            bool drawEdgeLabels = parameters["drawEdgeLabels"]?.Value<bool>() ?? true;
            bool drawNumbers = parameters["drawNumbers"]?.Value<bool>() ?? true;
            bool drawSplitLines = parameters["drawSplitLines"]?.Value<bool>() ?? true;
            string levelName = parameters["levelName"]?.Value<string>();

            // --- 取得來源與分割 ---
            var srcItems = new List<IrSourceItem>();
            var contextRooms = new List<SpatialElement>();
            var contextCeilings = new List<IrCeilingItem>();
            var sheetFormulas = new List<object>();
            var ctxLoc = ParseBoundaryLocation(parameters["boundaryLocation"]?.Value<string>(), SpatialElementBoundaryLocation.Center);
            string nonAppTypeName = parameters["nonApplicationFilledRegionTypeName"]?.Value<string>() ?? "室裝_非申請範圍";
            string defaultLevel = levelName;
            IrViewGraph wcg = null;
            var wcHatchFaces = new List<int>();
            var wcGroups = new List<List<int>>();
            double viewRot = 0;
            View orientView = null;
            bool viewRotResolved = false;
            if (source == "wallcenterline")
            {
                // 視圖牆心線 → 封閉面；Agent 以 areaGroups 指定組合（每組聯集成一個封閉聚合線）
                wcg = IrBuildViewGraph(doc, parameters);
                warnings.AddRange(wcg.Warnings);
                if (defaultLevel == null) defaultLevel = wcg.LevelName;
                var allFaceIds = new HashSet<int>(wcg.G.Faces.Select(f => f.FaceId));
                if (parameters["areaGroups"] is JArray ag && ag.Count > 0)
                    wcGroups = ag.Select(t => (t is JArray ja ? ja.Values<int>() : new[] { t.Value<int>() }).Distinct().ToList()).ToList();
                else
                {
                    var mixedIds = wcg.Rooms.Where(r => r.FaceId > 0).GroupBy(r => r.FaceId)
                        .Where(x => x.Any(r => r.Application) && x.Any(r => !r.Application)).Select(x => x.Key).ToList();
                    wcGroups = IrContiguousGroups(wcg.G, wcg.Rooms.Where(r => r.Application && r.FaceId > 0).Select(r => r.FaceId)
                        .Distinct().Except(mixedIds).ToList());
                    if (mixedIds.Count > 0) warnings.Add($"面 {string.Join(",", mixedIds)} 同時含申請與非申請 Room，未列入計算（請以 areaGroups 指定或補線分隔）。");
                    warnings.Add("未給 areaGroups，採用建議組合（相鄰申請範圍面合併）。");
                }
                var bad = wcGroups.SelectMany(x => x).Where(id => !allFaceIds.Contains(id)).Distinct().ToList();
                if (bad.Count > 0) throw new Exception($"找不到面 ID：{string.Join(",", bad)}（牆心線參數須與 get_view_wall_centerline_faces 相同）");
                var dupFaces = wcGroups.SelectMany(x => x).GroupBy(x => x).Where(x => x.Count() > 1).Select(x => x.Key).ToList();
                if (dupFaces.Count > 0) throw new Exception($"面 ID 重複出現在多組 areaGroups：{string.Join(",", dupFaces)}");
                var inGroups = new HashSet<int>(wcGroups.SelectMany(x => x));
                foreach (var r in wcg.Rooms.Where(r => r.Application && !inGroups.Contains(r.FaceId)))
                    warnings.Add($"申請範圍 Room {GetRoomNumberName(r.Room)} 未列入任何 areaGroups（{(r.FaceId > 0 ? "面 " + r.FaceId : "不在封閉面內")}）。");
                foreach (var grp in wcGroups)
                {
                    var loops = IrGroupLoops(wcg.G, grp);
                    if (loops.Count == 0) { warnings.Add($"面組 [{string.Join(",", grp)}] 無法組成封閉邊界，已略過。"); continue; }
                    var names = wcg.Rooms.Where(r => grp.Contains(r.FaceId)).Select(r => GetRoomNumberName(r.Room)).ToList();
                    srcItems.Add(new IrSourceItem { GroupKey = "", Name = $"面 {string.Join(",", grp)}" + (names.Count > 0 ? $"（{string.Join("、", names)}）" : ""),
                        Id = 0, Dec = InteriorAreaDecomposer.Decompose(loops, sweep) });
                }
                if (parameters["hatchFaceIds"] is JArray hf)
                    wcHatchFaces = hf.Values<int>().Where(allFaceIds.Contains).Distinct().ToList();
                else
                    wcHatchFaces = wcg.Rooms.Where(r => !r.Application && r.FaceId > 0 && !inGroups.Contains(r.FaceId))
                        .Select(r => r.FaceId).Distinct().OrderBy(x => x).ToList();
            }
            else if (source == "area")
            {
                // A2 面積計算：Area Plan（面積方案 室內裝修執照申請面積）中 室裝申請範圍=Yes 的 Area，每個 Area 各自分割
                var areas = IrCollectInteriorAreas(doc, parameters, out ViewPlan areaPlan);
                if (defaultLevel == null) defaultLevel = areaPlan.GenLevel?.Name;
                var appAreas = areas.Where(a => IrIsApplicationRoom(a)).ToList();
                if (appAreas.Count == 0) throw new Exception($"Area Plan「{areaPlan.Name}」中沒有 室裝申請範圍=Yes 的 Area");
                foreach (var a in appAreas)
                {
                    var loops = InteriorAreaDecomposer.FromCurveLoops(GetRoomLoops(a, SpatialElementBoundaryLocation.Center), warnings);
                    if (loops.Count == 0) { warnings.Add($"Area {IrSpatialName(a)} 無法取得邊界，已略過。"); continue; }
                    srcItems.Add(new IrSourceItem { GroupKey = "", Name = IrSpatialName(a), Id = a.Id.GetIdValue(), Dec = InteriorAreaDecomposer.Decompose(loops, sweep) });
                }
                if (parameters["includeContextRooms"]?.Value<bool>() ?? true)
                    contextRooms = areas.Where(a => !IrIsApplicationRoom(a)).Cast<SpatialElement>().ToList();
            }
            else if (source == "ceiling")
            {
                var rawCeilings = CollectCeilings(doc, parameters, "elementIds", "viewId");
                foreach (var c in rawCeilings)
                    if (defaultLevel == null) defaultLevel = doc.GetElement(IrCeilingLevelId(doc, c, parameters, "viewId"))?.Name;
                viewRot = IrResolveCalcViewRotation(doc, parameters, source, null, defaultLevel, warnings, out orientView);
                viewRotResolved = true;
                var cset = IrBuildCeilingSet(doc, parameters, "elementIds", "viewId", sweep, viewRot, true);
                warnings.AddRange(cset.Warnings);
                foreach (var item in cset.AppItems.Where(x => x.Dec != null))
                {
                    srcItems.Add(new IrSourceItem { GroupKey = item.TypeName, Name = item.TypeName, Id = item.Ceiling.Id.GetIdValue(), Dec = item.Dec });
                }
                if (parameters["includeContextCeilings"]?.Value<bool>() ?? parameters["includeContextRooms"]?.Value<bool>() ?? true)
                    contextCeilings = cset.NonAppItems.Where(x => x.Loops.Count > 0).ToList();
            }
            else
            {
                var p2 = new JObject(parameters);
                if (p2["roomIds"] == null && p2["elementIds"] != null) p2["roomIds"] = p2["elementIds"];
                var rooms = CollectInteriorRooms(doc, p2);
                var loc = ParseBoundaryLocation(parameters["boundaryLocation"]?.Value<string>(), SpatialElementBoundaryLocation.Center);
                if (ReadIdList(p2["roomIds"]).Count == 0)
                {
                    // levelName：只取 室裝申請範圍=Yes，且限單一階段（phaseName，預設最後階段）
                    rooms = rooms.Where(r => IrIsApplicationRoom(r)).ToList();
                    var phases = doc.Phases.Cast<Phase>().ToList();
                    string phaseName = parameters["phaseName"]?.Value<string>();
                    Phase ph = !string.IsNullOrWhiteSpace(phaseName)
                        ? phases.FirstOrDefault(x => x.Name == phaseName) ?? throw new Exception($"找不到階段「{phaseName}」")
                        : phases.LastOrDefault(x => rooms.Any(r => r.CreatedPhaseId == x.Id));
                    if (ph != null) rooms = rooms.Where(r => r.CreatedPhaseId == ph.Id).ToList();
                    if (rooms.Count == 0) throw new Exception("該樓層沒有勾選 室裝申請範圍 的 Room");
                }
                contextRooms = IrCollectContextRooms(doc, parameters, rooms, warnings).Cast<SpatialElement>().ToList();
                bool merge = parameters["mergeRoomBoundaries"]?.Value<bool>() ?? false;
                Solid merged = null;
                if (merge && (rooms.Count == 0 || rooms.Any(r => r.LevelId != rooms[0].LevelId ||
                    r.CreatedPhaseId != rooms[0].CreatedPhaseId || r.LookupParameter("室裝申請範圍")?.AsInteger() != 1)))
                    throw new Exception("合併來源須為同樓層、同階段且已勾選室裝申請範圍的 Room。");
                foreach (var r in rooms)
                {
                    var boundary = GetRoomLoops(r, loc);
                    if (defaultLevel == null) defaultLevel = doc.GetElement(r.LevelId)?.Name;
                    if (merge)
                    {
                        if (boundary.Count == 0) throw new Exception($"房間 {r.Number} 缺少閉合邊界。");
                        var shift = Transform.CreateTranslation(-XYZ.BasisZ * boundary[0][0].GetEndPoint(0).Z);
                        var profiles = boundary.Select(edges => CurveLoop.Create(edges.Select(e => e.CreateTransformed(shift)).ToList())).ToList();
                        var solid = GeometryCreationUtilities.CreateExtrusionGeometry(profiles, XYZ.BasisZ, 1.0);
                        merged = merged == null ? solid : BooleanOperationsUtils.ExecuteBooleanOperation(merged, solid, BooleanOperationsType.Union);
                        continue;
                    }
                    var loops = InteriorAreaDecomposer.FromCurveLoops(boundary, warnings);
                    if (loops.Count == 0) { warnings.Add($"房間 {r.Id.GetIdValue()} 無法取得邊界，已略過。"); continue; }
                    if (defaultLevel == null) defaultLevel = doc.GetElement(r.LevelId)?.Name;
                    srcItems.Add(new IrSourceItem { GroupKey = "", Name = r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(), Id = r.Id.GetIdValue(), Dec = InteriorAreaDecomposer.Decompose(loops, sweep) });
                }
                if (merged != null)
                {
                    foreach (var face in merged.Faces.OfType<PlanarFace>().Where(f => f.FaceNormal.Z > 0.999999))
                    {
                        var loops = InteriorAreaDecomposer.FromCurveLoops(face.GetEdgesAsCurveLoops(), warnings);
                        var dec = InteriorAreaDecomposer.Decompose(loops, sweep);
                        if (dec.Pieces.Count == 0 || Math.Abs(dec.ExactArea - face.Area * 0.3048 * 0.3048) >= 0.01)
                            throw new Exception("合併後外框與幾何面積不符，請檢查 Room 邊界。");
                        srcItems.Add(new IrSourceItem { GroupKey = "", Name = defaultLevel, Id = rooms[0].Id.GetIdValue(), Dec = dec });
                    }
                }
            }
            if (srcItems.Count == 0) throw new Exception("沒有可分割的來源元素");

            // 圖面方向：跟來源平面視圖的 Crop View 一致。分割與面積一律以模型座標計算，繪製時才旋轉。
            if (!viewRotResolved)
                viewRot = IrResolveCalcViewRotation(doc, parameters, source, wcg?.View, defaultLevel, warnings, out orientView);
            if (source != "ceiling")
                foreach (var s in srcItems) warnings.AddRange(s.Dec.Warnings.Select(w => $"[{(s.Id != 0 ? s.Id.ToString() : s.Name)}] {w}"));

            // --- 編號與計算式 ---
            string title = parameters["title"]?.Value<string>();
            if (title == null)
                title = source == "ceiling" ? "" : $"{defaultLevel} 室裝 申請面積計算：";
            var lines = new List<string>();
            var rowNums = new Dictionary<int, int>();      // 行索引 → 編號（計算式每行前畫圓圈編號）
            var rowTexts = new Dictionary<int, string>();  // 行索引 → 不含編號的算式
            if (!string.IsNullOrEmpty(title)) lines.Add(title);
            int n = startNumber;
            var numbered = new List<KeyValuePair<int, InteriorAreaDecomposer.AreaPiece>>();
            var groupTotals = new List<object>();
            double grand = 0;
            int cancelledPairs = 0, mergedDeductions = 0;
            foreach (var g in srcItems.GroupBy(s => s.GroupKey))
            {
                if (source == "ceiling") lines.Add($"{g.Key} 面積計算：");
                double sub = 0;
                // 整層分塊依圖面左上到右下編號（天花分 Type 群組，各自左上到右下並跨 Type 連續編號）
                var pieces = g.SelectMany(s => s.Dec.Pieces);
                // 弧牆兩側皆為申請範圍（或同 Type 相鄰天花）：同一扇形一加一減，成對移除後再編號（合計不變）
                int cp = 0, md = 0;
                if (parameters["cancelOppositePieces"]?.Value<bool>() ?? true)
                {
                    pieces = InteriorAreaDecomposer.CancelOpposites(pieces.ToList(), out cp);
                }
                // 圈號一律為加項：扣除形狀併入所屬分塊算式，詳圖以虛線表示
                var kept = InteriorAreaDecomposer.AbsorbDeductions(pieces.ToList(), out md);
                if (cp > 0 || md > 0)
                    foreach (var s in g)
                    {
                        s.Dec.SplitLines = InteriorAreaDecomposer.KeepSplitLines(s.Dec.SplitLines, kept);
                        s.Dec.Pieces.RemoveAll(p => !kept.Contains(p));
                    }
                cancelledPairs += cp;
                mergedDeductions += md;
                pieces = InteriorAreaDecomposer.OrderTopLeft(kept, viewRot);
                var pieceList = pieces.ToList();
                foreach (var p in pieceList)
                {
                    lines.Add($"{n}. {p.Formula}");
                    rowNums[lines.Count - 1] = n;
                    rowTexts[lines.Count - 1] = p.Formula;
                    numbered.Add(new KeyValuePair<int, InteriorAreaDecomposer.AreaPiece>(n, p));
                    sub += p.Sign * p.RoundedArea;
                    n++;
                }
                sub = InteriorAreaDecomposer.R2(sub);
                grand += sub;
                if (source == "ceiling")
                {
                    lines.Add($"合計：{InteriorAreaDecomposer.Fmt(sub)}㎡");
                    lines.Add("");
                    groupTotals.Add(new { TypeName = g.Key, PieceCount = pieceList.Count, TotalM2 = sub });
                    string sheetExpr = string.Join("+", pieceList.Select(p => p.Expression));
                    sheetFormulas.Add(new
                    {
                        TypeName = g.Key,
                        CeilingCount = g.Count(),
                        PieceCount = pieceList.Count,
                        TotalM2 = sub,
                        Expression = sheetExpr,
                        SheetText = $"{g.Key}\n{sheetExpr}\n={InteriorAreaDecomposer.Fmt(sub)}㎡"
                    });
                }
            }
            grand = InteriorAreaDecomposer.R2(grand);
            if (source == "ceiling" && groupTotals.Count > 0)
            {
                while (lines.Count > 0 && lines[lines.Count - 1] == "") lines.RemoveAt(lines.Count - 1);
                lines.Add($"天花面積合計：{InteriorAreaDecomposer.Fmt(grand)} ㎡");
            }
            var negatives = numbered.Where(k => k.Value.Sign < 0).Select(k => k.Key).ToList();
            if (negatives.Count > 0)
                warnings.Add($"第 {string.Join("、", negatives)} 號為扣除項，找不到可完整包含它的單一加項分塊，未能併入算式；圈號須為加項，請調整分割（例：sweepAngleDeg）後再產生。");
            const int rowsPerColumn = 15;
            int detailEnd = lines.Count;
            var sumStarts = new List<int>();
            string OperatorAt(int i) => numbered[i].Value.Sign < 0 ? "-" : i == 0 ? "" : "+";
            string ValueLine(int start, int count) =>
                (start == 0 ? "=" : "") + string.Concat(Enumerable.Range(start, count).Select(i =>
                    OperatorAt(i) + InteriorAreaDecomposer.Fmt(numbered[i].Value.RoundedArea)));
            void AppendTotals()
            {
                var values = new List<string>();
                for (int row = 0; row < sumStarts.Count; row++)
                {
                    int start = sumStarts[row];
                    int end = row + 1 < sumStarts.Count ? sumStarts[row + 1] : numbered.Count;
                    var indices = Enumerable.Range(start, end - start);
                    lines.Add(string.Concat(indices.Select(i => OperatorAt(i) + "(" + numbered[i].Key + ")")));
                    values.Add(ValueLine(start, end - start));
                }
                lines.AddRange(values);
                lines.Add($"{parameters["totalLabel"]?.Value<string>()}={InteriorAreaDecomposer.Fmt(grand)} m²");
            }
            bool fitTotals = source != "ceiling" && numbered.Count > rowsPerColumn;
            if (source != "ceiling" && (!fitTotals || dryRun))
            {
                for (int start = 0; start < numbered.Count; start += fitTotals ? numbered.Count : 10)
                    sumStarts.Add(start);
                if (fitTotals) warnings.Add("預覽總計未分行，建立視圖時依明細實測寬度換行。");
                AppendTotals();
            }
            while (lines.Count > 0 && lines[lines.Count - 1] == "") lines.RemoveAt(lines.Count - 1);
            string calcText = string.Join("\r", lines);

            var piecesOut = numbered.Select(kv => SerializePiece(kv.Value, kv.Key)).ToList();

            // --- 目標視圖、邊長單位、局部面積詳圖 ---
            string unit = (parameters["edgeLabelUnit"]?.Value<string>() ?? "m").Trim().ToLowerInvariant();
            bool drawDetail = (parameters["drawDetailTable"]?.Value<bool>() ?? true) && drawNumbers && drawEdgeLabels && unit == "m";
            bool replaceGenerated = parameters["replaceGenerated"]?.Value<bool>() ?? false;
            IdType targetId = parameters["targetViewId"]?.Value<IdType>() ?? 0;
            ViewDrafting target = null;
            if (targetId != 0)
            {
                target = doc.GetElement(targetId.ToElementId()) as ViewDrafting;
                if (target == null || target.IsTemplate) throw new Exception($"targetViewId {targetId} 不是 Drafting View");
            }
            if (replaceGenerated && target == null) throw new Exception("replaceGenerated 須同時指定 targetViewId");
            if (dryRun)
            {
                object detailPreview = null;
                if (drawDetail)
                {
                    // 預覽用概估字寬；建立時以視圖實測字寬重排
                    var lt = ResolveTextNoteType(doc, parameters["labelTextNoteTypeId"]?.Value<IdType>() ?? parameters["textNoteTypeId"]?.Value<IdType>(),
                        parameters["labelTextNoteTypeName"]?.Value<string>() ?? parameters["textNoteTypeName"]?.Value<string>(), null);
                    double hMm = (lt.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 2.5 / 304.8) * 304.8;
                    double pm = (target?.Scale ?? scale) / 1000.0;
                    foreach (var s in srcItems) InteriorAreaDecomposer.RotateResult(s.Dec, -viewRot);
                    var mp = IrAreaDetailLayout.PlanMain(numbered, hMm * 1.15 * pm, pm, hMm, hMm * 0.75);
                    detailPreview = new { Scale = target?.Scale ?? scale, TextNoteType = lt.Name, TextSizeMm = Math.Round(hMm, 2), DetailCount = mp.DetailNumbers.Count, DetailNumbers = mp.DetailNumbers, MainLabelCount = mp.Labels.Count };
                }
                return new
                {
                    DryRun = true,
                    Source = source,
                    OrientationViewId = orientView?.Id.GetIdValue(),
                    OrientationViewName = orientView?.Name,
                    ViewRotationDeg = Math.Round(viewRot * 180 / Math.PI, 4),
                    ElementCount = srcItems.Count,
                    PieceCount = numbered.Count,
                    CancelledPairs = cancelledPairs,
                    MergedDeductions = mergedDeductions,
                    UnmergedDeductionNumbers = negatives,
                    TotalM2 = grand,
                    GroupTotals = groupTotals,
                    SheetFormulas = source == "ceiling" ? sheetFormulas : null,
                    NonApplicationCeilingCount = source == "ceiling" ? contextCeilings.Count : (int?)null,
                    CalculationText = string.Join("\n", lines),
                    DetailPreview = detailPreview,
                    TargetView = target == null ? null : IrDescribeCalcView(doc, target),
                    Pieces = (parameters["includePieces"]?.Value<bool>() ?? true) ? piecesOut : null,
                    ContextRoomCount = contextRooms.Count,
                    NonApplicationRooms = contextRooms.Where(r => !IrIsApplicationRoom(r)).Select(r => IrSpatialName(r)).ToList(),
                    NonApplicationFilledRegionType = contextRooms.Count > 0 || wcHatchFaces.Count > 0 ? nonAppTypeName : null,
                    AreaGroups = wcg == null ? null : srcItems.Select(s => new { s.Name, AreaM2 = Math.Round(s.Dec.ExactArea, 4), DecomposedM2 = s.Dec.RoundedTotal }).ToList(),
                    HatchFaceIds = wcg == null ? null : wcHatchFaces,
                    WallCenterlineSegments = wcg?.G.Segs.Count,
                    Warnings = warnings
                };
            }

            // --- 繪製 ---
            // 以下座標皆為圖面座標＝模型座標繞原點旋轉 -viewRot（piecesOut 已先以模型座標輸出）
            var toSheet = Transform.CreateRotation(XYZ.BasisZ, -viewRot);
            foreach (var s in srcItems) InteriorAreaDecomposer.RotateResult(s.Dec, -viewRot);
            // 預設名稱：對應平面視圖名稱前綴（例「宿舍1FL_規劃平面圖_裝修後」→「宿舍1FL_面積計算」）；無平面視圖時用樓層名
            string namePrefix = defaultLevel;
            var planForName = parameters["viewId"] != null
                ? doc.GetElement(((IdType)parameters["viewId"].Value<long>()).ToElementId()) as ViewPlan : null;
            if (planForName != null) namePrefix = IrViewNamePrefix(planForName.Name);
            string viewName = parameters["viewName"]?.Value<string>()
                              ?? (source == "ceiling" ? $"{namePrefix}_天花材料數量計算" : $"{namePrefix}_面積計算");
            string policy = (parameters["existingViewPolicy"]?.Value<string>() ?? "suffix").ToLowerInvariant();
            string boundaryStyle = parameters["lineStyleName"]?.Value<string>();
            string splitStyle = parameters["splitLineStyleName"]?.Value<string>() ?? boundaryStyle;
            string symbolFamily = parameters["numberSymbolFamilyName"]?.Value<string>();
            string symbolType = parameters["numberSymbolTypeName"]?.Value<string>();
            string symbolParam = parameters["numberParameterName"]?.Value<string>() ?? "編號";

            int linesDrawn = 0, labelsDrawn = 0, numbersDrawn = 0;
            var nonAppRegions = new List<object>();
            var nonAppSkipped = new List<object>();
            object detailInfo = null, replacedInfo = null;
            ViewDrafting view;
            using (var trans = TransactionHelper.Begin(doc, "建立面積計算圖"))
            {
                trans.Start();
                var existing = new FilteredElementCollector(doc).OfClass(typeof(ViewDrafting)).Cast<ViewDrafting>()
                    .Where(v => !v.IsTemplate).ToList();
                if (target != null) policy = "reuse";
                view = target ?? existing.FirstOrDefault(v => v.Name == viewName);
                if (view != null && policy == "error")
                    throw new Exception($"Drafting View「{viewName}」已存在（existingViewPolicy=error）");
                if (view == null || policy == "suffix")
                {
                    string finalName = viewName;
                    int k = 2;
                    while (existing.Any(v => v.Name == finalName)) finalName = $"{viewName}_{k++}";
                    view = ViewDrafting.Create(doc, FindViewFamilyTypeId(doc, ViewFamily.Drafting));
                    view.Name = finalName;
                    view.Scale = scale;
                }
                scale = view.Scale;
                double paper = scale / 1000.0; // 1 mm 圖面 = paper m 模型
                // 重畫前的圖元與視埠左下角（replaceGenerated 用）
                var before = replaceGenerated ? IrClassifyCalcElements(doc, view) : null;
                var portsBefore = replaceGenerated ? IrCalcViewports(doc, view).ToDictionary(v => v.Id, v => v.GetBoxOutline()) : null;

                var calcType = ResolveTextNoteType(doc, parameters["textNoteTypeId"]?.Value<IdType>(), parameters["textNoteTypeName"]?.Value<string>(), warnings);
                var labelType = ResolveTextNoteType(doc, parameters["labelTextNoteTypeId"]?.Value<IdType>(),
                    parameters["labelTextNoteTypeName"]?.Value<string>() ?? parameters["textNoteTypeName"]?.Value<string>(), warnings);

                double hCalc = calcType.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 2.5 / 304.8;
                double hLabel = labelType.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? hCalc;
                int maxDigits = Math.Max(2, rowNums.Values.Select(n => n.ToString(CultureInfo.InvariantCulture).Length).DefaultIfEmpty().Max());
                double rCalc = Math.Max(hCalc, hLabel) * (0.55 + 0.3 * maxDigits) * scale;
                FamilySymbol numberSymbol = null;
                if (drawNumbers && !string.IsNullOrWhiteSpace(symbolFamily))
                {
                    numberSymbol = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                        .Where(fs => fs.Family?.Name == symbolFamily)
                        .FirstOrDefault(fs => string.IsNullOrWhiteSpace(symbolType) || fs.Name == symbolType);
                    if (numberSymbol == null) warnings.Add($"找不到 Generic Annotation 族群「{symbolFamily}」，改用文字圓圈編號。");
                    else if (!numberSymbol.IsActive) numberSymbol.Activate();
                }

                double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                var drawnSegs = new List<double[]>();
                var drawnArcs = new List<double[]>();
                void DrawEdge(InteriorAreaDecomposer.BEdge e)
                {
                    foreach (var pt in new[] { new[] { e.X0, e.Y0 }, new[] { e.X1, e.Y1 } })
                    {
                        minX = Math.Min(minX, pt[0]); minY = Math.Min(minY, pt[1]);
                        maxX = Math.Max(maxX, pt[0]); maxY = Math.Max(maxY, pt[1]);
                    }
                    if (e.IsArc)
                    {
                        if (IrArcDrawn(drawnArcs, e)) return;
                        drawnArcs.Add(new[] { e.Cx, e.Cy, e.R, e.X0, e.Y0, e.X1, e.Y1 });
                        DetailCurve ac = IrDrawArc(doc, view, e);
                        if (ac != null) { IrApplyLineStyle(doc, ac, boundaryStyle, warnings); linesDrawn++; }
                        return;
                    }
                    foreach (var part in IrUncoveredParts(drawnSegs, e.X0, e.Y0, e.X1, e.Y1))
                    {
                        DetailCurve dc = IrDrawLine(doc, view, part[0], part[1], part[2], part[3]);
                        if (dc != null) { IrApplyLineStyle(doc, dc, boundaryStyle, warnings); linesDrawn++; }
                    }
                    drawnSegs.Add(new[] { e.X0, e.Y0, e.X1, e.Y1 });
                }

                // 非申請範圍斜線 Filled Region（先建，線在其上）
                if (contextRooms.Count > 0)
                {
                    var frType = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>()
                        .FirstOrDefault(t => t.Name == nonAppTypeName);
                    if (frType == null) warnings.Add($"找不到 Filled Region Type「{nonAppTypeName}」，非申請範圍未加斜線（不自動建立，請確認專案設定）。");
                    ElementId invisibleId = frType == null ? null : IrFindInvisibleFilledRegionLineStyle(doc);
                    foreach (var r in contextRooms.Where(x => !IrIsApplicationRoom(x)))
                    {
                        if (frType == null) break;
                        var fr = IrCreateRoomRegionFlat(doc, view, frType.Id, r, ctxLoc, toSheet, out string err);
                        if (fr == null) { nonAppSkipped.Add(new { Room = IrSpatialName(r), Reason = err }); continue; }
                        if (invisibleId != null) { try { fr.SetLineStyleId(invisibleId); } catch { } }
                        nonAppRegions.Add(new { Room = IrSpatialName(r), FilledRegionId = fr.Id.GetIdValue() });
                    }
                    if (frType != null && invisibleId == null) warnings.Add("找不到 Filled Region 可用的不可見線型，斜線區邊線保留 Type 預設線型。");
                }

                if (wcg != null && wcHatchFaces.Count > 0)
                {
                    var frType = new FilteredElementCollector(doc).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>()
                        .FirstOrDefault(t => t.Name == nonAppTypeName);
                    if (frType == null) warnings.Add($"找不到 Filled Region Type「{nonAppTypeName}」，非申請範圍未加斜線（不自動建立，請確認專案設定）。");
                    else
                    {
                        ElementId invisibleId = IrFindInvisibleFilledRegionLineStyle(doc);
                        foreach (int fid in wcHatchFaces)
                        {
                            try
                            {
                                var fr = FilledRegion.Create(doc, frType.Id, view.Id,
                                    IrFaceCurveLoops(wcg.G, fid).Select(l => CurveLoop.CreateViaTransform(l, toSheet)).ToList());
                                if (invisibleId != null) { try { fr.SetLineStyleId(invisibleId); } catch { } }
                                nonAppRegions.Add(new { FaceId = fid, FilledRegionId = fr.Id.GetIdValue() });
                            }
                            catch (Exception ex) { nonAppSkipped.Add(new { FaceId = fid, Reason = ex.Message }); }
                        }
                        if (invisibleId == null) warnings.Add("找不到 Filled Region 可用的不可見線型，斜線區邊線保留 Type 預設線型。");
                    }
                }

                foreach (var s in srcItems)
                {
                    foreach (var loop in s.Dec.Loops)
                        foreach (var e in loop) DrawEdge(e);
                    if (drawSplitLines)
                        foreach (var sl in s.Dec.SplitLines)
                        {
                            var dc = IrDrawLine(doc, view, sl[0], sl[1], sl[2], sl[3]);
                            if (dc != null) { IrApplyLineStyle(doc, dc, splitStyle, warnings); linesDrawn++; }
                        }
                }

                // 整個視圖牆心線單線底圖（與已畫線重疊部分略過）
                if (wcg != null)
                {
                    bool drawDangling = parameters["drawDanglingSegments"]?.Value<bool>() ?? true;
                    foreach (var sg in wcg.G.Segs)
                    {
                        if (sg.Dangling && !drawDangling) continue;
                        var be = new InteriorAreaDecomposer.BEdge { X0 = sg.X0, Y0 = sg.Y0, X1 = sg.X1, Y1 = sg.Y1 };
                        if (sg.IsArc) { be.IsArc = true; be.Cx = sg.Cx; be.Cy = sg.Cy; be.R = sg.R; be.Theta = Math.Abs(sg.Sweep); be.Ccw = sg.Sweep > 0; }
                        DrawEdge(InteriorAreaDecomposer.RotateEdge(be, -viewRot));
                    }
                }

                // 整層單線底圖：其他 Room 牆心邊界或非申請範圍 Ceiling 邊界（與已畫線重疊部分略過）
                foreach (var r in contextRooms)
                {
                    var cl = InteriorAreaDecomposer.FromCurveLoops(GetRoomLoops(r, ctxLoc), null);
                    if (cl.Count == 0) { warnings.Add($"{IrSpatialName(r)} 無法取得邊界，底圖未畫。"); continue; }
                    foreach (var loop in cl) foreach (var e in loop) DrawEdge(InteriorAreaDecomposer.RotateEdge(e, -viewRot));
                }
                foreach (var cc in contextCeilings)
                {
                    foreach (var loop in cc.Loops) foreach (var e in loop) DrawEdge(InteriorAreaDecomposer.RotateEdge(e, -viewRot));
                }

                IrAreaDetailLayout.MainPlan mainPlan = null;
                if (drawDetail)
                {
                    double hMm = hLabel * 304.8;
                    double charW = IrMeasureCharWidthMm(doc, view, labelType.Id, hMm);
                    mainPlan = IrAreaDetailLayout.PlanMain(numbered, rCalc * 0.3048, paper, hMm, charW);
                    foreach (var l in mainPlan.Labels)
                    {
                        IrCreateText(doc, view, M2Ft(l.Box.Cx, l.Box.Cy), l.Text, labelType.Id, l.Box.Ang,
                            HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);
                        labelsDrawn++;
                    }
                    if (mainPlan.DetailNumbers.Count > 0)
                        detailInfo = IrDrawDetailTable(doc, view, parameters, numbered, mainPlan.DetailNumbers, minX, minY, maxX - minX,
                            paper, hMm, charW, rCalc, labelType, splitStyle, warnings);
                }

                foreach (var kv in numbered)
                {
                    var p = kv.Value;
                    if (drawNumbers)
                    {
                        XYZ c = mainPlan != null ? M2Ft(mainPlan.Circles[kv.Key][0], mainPlan.Circles[kv.Key][1]) : M2Ft(p.Cx, p.Cy);
                        if (numberSymbol != null)
                        {
                            var fi = doc.Create.NewFamilyInstance(c, numberSymbol, view);
                            var prm = fi.LookupParameter(symbolParam);
                            if (prm != null && !prm.IsReadOnly)
                            {
                                if (prm.StorageType == StorageType.String) prm.Set(kv.Key.ToString(CultureInfo.InvariantCulture));
                                else if (prm.StorageType == StorageType.Integer) prm.Set(kv.Key);
                            }
                            else if (numbersDrawn == 0) warnings.Add($"Generic Annotation 找不到可寫入的參數「{symbolParam}」。");
                        }
                        else
                        {
                            IrDrawCircledNumber(doc, view, c, kv.Key, labelType, splitStyle, warnings, rCalc);
                        }
                        numbersDrawn++;
                    }
                    if (drawEdgeLabels && mainPlan == null)
                    {
                        foreach (var le in p.LabelEdges)
                        {
                            double mx = (le[0] + le[2]) / 2, my = (le[1] + le[3]) / 2;
                            double dx = le[2] - le[0], dy = le[3] - le[1];
                            double len = Math.Sqrt(dx * dx + dy * dy);
                            if (len < 1e-6) continue;
                            double ang = IrReadableAngle(Math.Atan2(dy, dx));
                            // 朝塊中心內縮 2.5 mm（圖面）
                            double nx = -dy / len, ny = dx / len;
                            if ((p.Cx - mx) * nx + (p.Cy - my) * ny < 0) { nx = -nx; ny = -ny; }
                            double off = 2.5 * paper;
                            string edgeText = unit == "m" ? IrAreaDetailLayout.LengthText(le[4])
                                : (InteriorAreaDecomposer.R2(le[4]) * 100).ToString("F0", CultureInfo.InvariantCulture);
                            IrCreateText(doc, view, M2Ft(mx + nx * off, my + ny * off), edgeText, labelType.Id, ang,
                                HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);
                            labelsDrawn++;
                        }
                    }
                }

                // 計算式：預設置於圖形右上
                double tx = (parameters["textX"]?.Value<double>() / 1000.0) ?? (maxX + 15 * paper);
                double ty = (parameters["textY"]?.Value<double>() / 1000.0) ?? maxY;
                // 逐行：編號行＝畫圓＋數字，右側算式；其他行（標題、小計、合計）為文字
                double lineH = rCalc * 2 + hCalc * 0.8 * scale;
                XYZ origin = M2Ft(tx, ty);
                TextNote calcNote = null;
                int headingRows = detailEnd - numbered.Count;
                int detailRows = Math.Min(rowsPerColumn, numbered.Count);
                double em = hCalc * scale;
                double columnX = 0;
                var columnNotes = new List<TextNote>(rowsPerColumn);
                double RightEdge(TextNote note)
                {
                    var bounds = note.get_BoundingBox(view);
                    double width = note.Width * view.Scale;
                    if (width <= 0 && bounds == null) width = note.Text.Length * em;
                    return Math.Max(bounds?.Max.X ?? note.Coord.X, note.Coord.X + width);
                }
                void FitTotalRows()
                {
                    doc.Regenerate();
                    double available = columnNotes.Max(RightEdge) - origin.X;
                    // 每項預留一個運算符位置，首列與續列的圈心保持對齊。
                    int capacity = Math.Max(1, (int)Math.Floor(available / (2 * rCalc + 2 * em)));
                    using (var measure = new SubTransaction(doc))
                    {
                        measure.Start();
                        var probe = IrCreateText(doc, view, origin, "0", calcType.Id);
                        for (int start = 0; start < numbered.Count;)
                        {
                            sumStarts.Add(start);
                            int low = 0;
                            int high = Math.Min(capacity, numbered.Count - start);
                            while (low < high)
                            {
                                int count = (low + high + 1) / 2;
                                probe.Text = ValueLine(start, count);
                                doc.Regenerate();
                                if (RightEdge(probe) - origin.X <= available) low = count;
                                else high = count - 1;
                            }
                            if (low == 0) warnings.Add($"總計第 {start + 1} 項超出明細寬度。");
                            start += Math.Max(1, low);
                        }
                        measure.RollBack();
                    }
                    AppendTotals();
                    calcText = string.Join("\r", lines);
                }
                double ceilingColRow = 0;
                for (int li = 0; li < lines.Count; li++)
                {
                    XYZ rowTop = origin - new XYZ(0, li * lineH, 0);
                    if (source != "ceiling" && li >= detailEnd)
                    {
                        int sumRow = li - detailEnd;
                        int sumRows = sumStarts.Count;
                        double y = (headingRows + detailRows + 1.5 + sumRow) * lineH;
                        if (sumRow >= sumRows) y += lineH * 0.5;
                        XYZ pos = origin - new XYZ(0, y, 0);
                        if (sumRow < sumRows)
                        {
                            int start = sumStarts[sumRow];
                            int end = sumRow + 1 < sumRows ? sumStarts[sumRow + 1] : numbered.Count;
                            if (start == 0 && numbered[0].Value.Sign >= 0)
                                pos += XYZ.BasisX * (2 * em);
                            for (int i = start; i < end; i++)
                            {
                                string op = OperatorAt(i);
                                if (op.Length > 0)
                                {
                                    IrCreateText(doc, view, pos + XYZ.BasisX * em, op, calcType.Id,
                                        0, HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);
                                    pos += XYZ.BasisX * (2 * em);
                                }
                                IrDrawCircledNumber(doc, view, pos + XYZ.BasisX * rCalc, numbered[i].Key, calcType, splitStyle, warnings, rCalc);
                                pos += XYZ.BasisX * (2 * rCalc);
                            }
                        }
                        else
                            IrCreateText(doc, view, pos, lines[li], calcType.Id, 0,
                                HorizontalTextAlignment.Left, VerticalTextAlignment.Middle);
                        continue;
                    }
                    if (source == "ceiling")
                    {
                        bool isTypeHeader = lines[li].EndsWith("面積計算：", StringComparison.Ordinal);
                        if (string.IsNullOrEmpty(lines[li]))
                        {
                            if (ceilingColRow > 0) ceilingColRow += 0.5;
                            continue;
                        }
                        if (ceilingColRow >= rowsPerColumn || (isTypeHeader && ceilingColRow >= rowsPerColumn - 1))
                        {
                            doc.Regenerate();
                            double rightEdge = columnNotes.Count > 0 ? columnNotes.Max(RightEdge) : origin.X + columnX;
                            columnX = rightEdge - origin.X + 3 * em;
                            columnNotes.Clear();
                            ceilingColRow = 0;
                        }
                        rowTop = origin + new XYZ(columnX, -ceilingColRow * lineH, 0);
                        ceilingColRow += 1;
                    }
                    if (rowNums.TryGetValue(li, out int num))
                    {
                        if (source != "ceiling")
                        {
                            int row = (li - headingRows) % rowsPerColumn;
                            if (row == 0 && li > headingRows)
                            {
                                // 文字建立後須先再生，才可取得每行在視圖中的實際右界。
                                doc.Regenerate();
                                double rightEdge = columnNotes.Max(RightEdge);
                                columnX = rightEdge - origin.X + 3 * em;
                                columnNotes.Clear();
                            }
                            rowTop = origin + new XYZ(columnX, -(headingRows + row) * lineH, 0);
                        }
                        XYZ cc = rowTop + new XYZ(rCalc, -lineH / 2, 0);
                        IrDrawCircledNumber(doc, view, cc, num, calcType, splitStyle, warnings, rCalc);
                        var formulaNote = IrCreateText(doc, view, rowTop + new XYZ(rCalc * 2 + hCalc * 0.6 * scale, -lineH / 2, 0), rowTexts[li], calcType.Id,
                            0, HorizontalTextAlignment.Left, VerticalTextAlignment.Middle);
                        columnNotes.Add(formulaNote);
                        if (fitTotals && li == detailEnd - 1) FitTotalRows();
                    }
                    else if (!string.IsNullOrEmpty(lines[li]))
                    {
                        var tn = IrCreateText(doc, view, rowTop + new XYZ(0, -lineH / 2, 0), lines[li], calcType.Id,
                            0, HorizontalTextAlignment.Left, VerticalTextAlignment.Middle);
                        if (source == "ceiling") columnNotes.Add(tn);
                        if (calcNote == null) calcNote = tn;
                    }
                }

                if (replaceGenerated)
                {
                    // 新圖畫完才刪舊圖元；非工具產生的圖元（Other）保留
                    doc.Delete(before.Generated);
                    doc.Regenerate();
                    var ports = new List<object>();
                    foreach (var vp in IrCalcViewports(doc, view))
                    {
                        var old = portsBefore[vp.Id]; var now = vp.GetBoxOutline();
                        ElementTransformUtils.MoveElement(doc, vp.Id, new XYZ(
                            old.MinimumPoint.X - now.MinimumPoint.X, old.MinimumPoint.Y - now.MinimumPoint.Y, 0));
                        ports.Add(new { ViewportId = vp.Id.GetIdValue(), BeforeMm = IrOutlineMm(old), AfterMm = IrOutlineMm(vp.GetBoxOutline()) });
                    }
                    replacedInfo = new { DeletedCount = before.Generated.Count, Deleted = before.Counts, KeptElements = before.Other, Viewports = ports };
                }

                trans.Commit();

                return new
                {
                    ViewId = view.Id.GetIdValue(),
                    ViewName = view.Name,
                    Scale = scale,
                    Source = source,
                    OrientationViewId = orientView?.Id.GetIdValue(),
                    OrientationViewName = orientView?.Name,
                    ViewRotationDeg = Math.Round(viewRot * 180 / Math.PI, 4),
                    ElementCount = srcItems.Count,
                    PieceCount = numbered.Count,
                    CancelledPairs = cancelledPairs,
                    MergedDeductions = mergedDeductions,
                    UnmergedDeductionNumbers = negatives,
                    TotalM2 = grand,
                    GroupTotals = groupTotals,
                    SheetFormulas = source == "ceiling" ? sheetFormulas : null,
                    NonApplicationCeilingCount = source == "ceiling" ? contextCeilings.Count : (int?)null,
                    DetailLinesCreated = linesDrawn,
                    NumberLabelsCreated = numbersDrawn,
                    EdgeLabelsCreated = labelsDrawn,
                    CalculationTextNoteId = calcNote?.Id.GetIdValue() ?? 0,
                    CalculationRows = lines.Count,
                    CalculationText = string.Join("\n", lines),
                    EdgeLabelUnit = unit,
                    DetailTable = detailInfo,
                    Replaced = replacedInfo,
                    Pieces = (parameters["includePieces"]?.Value<bool>() ?? true) ? piecesOut : null,
                    ContextRoomCount = contextRooms.Count,
                    AreaGroups = wcg == null ? null : wcGroups,
                    NonApplicationFilledRegions = nonAppRegions,
                    NonApplicationSkipped = nonAppSkipped,
                    Warnings = warnings
                };
            }
        }

        private class IrCalcElements
        {
            public List<ElementId> Generated = new List<ElementId>();
            public Dictionary<string, int> Counts = new Dictionary<string, int>();
            public List<object> Other = new List<object>();
        }

        private static readonly System.Text.RegularExpressions.Regex IrGeneratedText = new System.Text.RegularExpressions.Regex(
            @"^(?:[\d\s.,+\-*/()=°πR]|㎡|m²|m)+$|^局部面積詳圖$|面積計算：$|^申請面積合計|^天花面積合計|^合計：|^弦心距 |^扣 R[\d.]+ m");

        /// <summary>
        /// 面積計算圖既有圖元分類：Detail Curve、Filled Region、僅含數字／算式／尺寸或固定標題的 Text Note 視為工具產生；
        /// 其餘（含說明文字、群組成員、釘選、其他品類）列 Other 保留。
        /// </summary>
        private static IrCalcElements IrClassifyCalcElements(Document doc, View view)
        {
            var res = new IrCalcElements();
            foreach (Element e in new FilteredElementCollector(doc).OwnedByView(view.Id).WhereElementIsNotElementType())
            {
                if (e.Category == null) continue;
                string text = (e as TextNote)?.Text?.Trim();
                bool kind = e is DetailCurve || e is FilledRegion || (text != null && IrGeneratedText.IsMatch(text));
                if (!kind && text == null && !(e is Autodesk.Revit.DB.Group) && !(e is FamilyInstance) && !(e is Dimension) && !(e is IndependentTag) && !(e is ImageInstance)) continue;
                if (kind && !e.Pinned && e.GroupId == ElementId.InvalidElementId)
                {
                    res.Generated.Add(e.Id);
                    string key = e.GetType().Name;
                    res.Counts[key] = res.Counts.TryGetValue(key, out int c) ? c + 1 : 1;
                }
                else res.Other.Add(new { ElementId = e.Id.GetIdValue(), Kind = e.GetType().Name, Text = text });
            }
            return res;
        }

        private static List<Viewport> IrCalcViewports(Document doc, View view) =>
            new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>().Where(v => v.ViewId == view.Id).ToList();

        private static double[] IrOutlineMm(Outline o) =>
            new[] { o.MinimumPoint.X, o.MinimumPoint.Y, o.MaximumPoint.X, o.MaximumPoint.Y }.Select(v => Math.Round(v * 304.8, 1)).ToArray();

        private static object IrDescribeCalcView(Document doc, ViewDrafting view)
        {
            var c = IrClassifyCalcElements(doc, view);
            Dictionary<string, int> Tally(IEnumerable<string> names) => names.GroupBy(x => x ?? "").ToDictionary(g => g.Key, g => g.Count());
            var els = c.Generated.Select(doc.GetElement).ToList();
            return new
            {
                ViewId = view.Id.GetIdValue(), ViewName = view.Name, Scale = view.Scale,
                GeneratedCount = c.Generated.Count, Generated = c.Counts, KeptElements = c.Other,
                LineStyles = Tally(els.OfType<DetailCurve>().Select(x => x.LineStyle?.Name)),
                TextNoteTypes = Tally(els.OfType<TextNote>().Select(x => x.TextNoteType?.Name)),
                Viewports = IrCalcViewports(doc, view).Select(v => new { ViewportId = v.Id.GetIdValue(), SheetNumber = (doc.GetElement(v.SheetId) as ViewSheet)?.SheetNumber, OutlineMm = IrOutlineMm(v.GetBoxOutline()) }).ToList()
            };
        }

        /// <summary>以探測文字量測該文字類型的平均字寬（紙上 mm）；量不到時以字高概估。</summary>
        private static double IrMeasureCharWidthMm(Document doc, View view, ElementId typeId, double textH)
        {
            const string sample = "R28.80 m";
            double w = 0;
            using (var st = new SubTransaction(doc))
            {
                st.Start();
                var note = IrCreateText(doc, view, XYZ.Zero, sample, typeId);
                doc.Regenerate();
                w = note.Width * 304.8;
                st.RollBack();
            }
            return w > 0 ? w / sample.Length : textH * 0.75;
        }

        /// <summary>
        /// 大圖正下方「局部面積詳圖」表：每格左側圈號欄、垂直分隔線、右側圖形與尺寸（m）；不含算式與面積。
        /// left／bottom／width 為大圖左界、下界、寬（m）。
        /// </summary>
        private object IrDrawDetailTable(Document doc, View view, JObject parameters,
            List<KeyValuePair<int, InteriorAreaDecomposer.AreaPiece>> numbered, List<int> numbers,
            double left, double bottom, double width, double paper, double textH, double charW, double rFt,
            TextNoteType labelType, string lineStyle, List<string> warnings)
        {
            double cellH = parameters["detailCellHeightMm"]?.Value<double>() ?? 17;
            double minCellW = parameters["detailCellWidthMm"]?.Value<double>() ?? 33;
            double gapTop = parameters["detailGapMm"]?.Value<double>() ?? 6;
            double rMm = rFt * 304.8 / view.Scale;
            double numW = Math.Max(8.4, 2 * rMm + 2), headH = Math.Max(6, textH * 2.4);
            double widthMm = width / paper;
            int cols = parameters["detailColumns"]?.Value<int>() ?? Math.Max(1, (int)Math.Floor(widthMm / minCellW + 1e-6));
            var byNumber = numbered.ToDictionary(k => k.Key, k => k.Value);
            int units = numbers.Sum(k => byNumber[k].Deductions.Count > 0 ? 2 : 1);
            bool full = units >= cols;
            cols = Math.Max(1, Math.Min(cols, units));
            double cellW = full ? Math.Max(minCellW, widthMm / cols) : minCellW;
            var slots = IrAreaDetailLayout.PlaceCells(numbers.Select(k => byNumber[k].Deductions.Count > 0), cols, out int rows);
            double top = -gapTop, tableW = cols * cellW, tableH = headH + rows * cellH;
            XYZ At(double x, double y) => M2Ft(left + x * paper, bottom + y * paper); // 表格座標 mm，原點＝大圖左下
            void Ln(double x0, double y0, double x1, double y1)
            {
                var a = At(x0, y0); var b = At(x1, y1);
                if (a.DistanceTo(b) < doc.Application.ShortCurveTolerance) return;
                IrApplyLineStyle(doc, doc.Create.NewDetailCurve(view, Line.CreateBound(a, b)), lineStyle, warnings);
            }
            double body = top - headH;
            Ln(0, top, tableW, top);
            for (int r = 0; r <= rows; r++) Ln(0, body - r * cellH, tableW, body - r * cellH);
            Ln(0, top, 0, top - tableH); Ln(tableW, top, tableW, top - tableH);
            // 垂直線：連續列接成一條；跨欄格內不畫欄線
            void Runs(double x, Func<int, bool> on)
            {
                for (int r = 0; r < rows; r++)
                {
                    if (!on(r)) continue;
                    int e = r;
                    while (e + 1 < rows && on(e + 1)) e++;
                    Ln(x, body - r * cellH, x, body - (e + 1) * cellH);
                    r = e;
                }
            }
            for (int c = 0; c < cols; c++)
            {
                int col = c;
                if (c > 0) Runs(c * cellW, r => !slots.Any(s => s[0] == r && s[1] < col && s[1] + s[2] > col));
                Runs(c * cellW + numW, r => slots.Any(s => s[0] == r && s[1] == col));
            }
            IrCreateText(doc, view, At(tableW / 2, top - headH / 2), "局部面積詳圖", labelType.Id, 0, HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);

            string dashStyle = parameters["deductionLineStyleName"]?.Value<string>() ?? "<Hidden>";
            var tight = new List<int>();
            for (int i = 0; i < numbers.Count; i++)
            {
                double x = slots[i][1] * cellW, y = body - (slots[i][0] + 1) * cellH;
                IrDrawCircledNumber(doc, view, At(x + numW / 2, y + cellH / 2), numbers[i], labelType, lineStyle, warnings, rFt);
                var cell = IrAreaDetailLayout.BuildCell(byNumber[numbers[i]], slots[i][2] * cellW - numW, cellH, textH, charW);
                if (!cell.Fits) tight.Add(numbers[i]);
                foreach (var l in cell.Lines) Ln(x + numW + l[0], y + l[1], x + numW + l[2], y + l[3]);
                foreach (var d in cell.Curves)
                {
                    XYZ P(int k) => At(x + numW + d.Points[k][0], y + d.Points[k][1]);
                    XYZ a = P(0), b = P(d.Points.Count - 1);
                    if (a.DistanceTo(b) < doc.Application.ShortCurveTolerance) continue;
                    Curve cv = d.IsArc ? (Curve)Arc.Create(a, b, P(d.Points.Count / 2)) : Line.CreateBound(a, b);
                    IrApplyLineStyle(doc, doc.Create.NewDetailCurve(view, cv), d.Dashed ? dashStyle : lineStyle, warnings);
                }
                foreach (var l in cell.Labels)
                    IrCreateText(doc, view, At(x + numW + l.Box.Cx, y + l.Box.Cy), l.Text, labelType.Id, l.Box.Ang, HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);
            }
            if (tight.Count > 0) warnings.Add($"局部面積詳圖第 {string.Join("、", tight)} 號文字放不下，請加大 detailCellWidthMm／detailCellHeightMm。");
            return new { Count = numbers.Count, Numbers = numbers, Columns = cols, Rows = rows, CellWidthMm = Math.Round(cellW, 2), CellHeightMm = cellH, TableWidthMm = Math.Round(tableW, 1), TableHeightMm = Math.Round(tableH, 1), CrowdedNumbers = tight };
        }

        /// <summary>
        /// 面積計算圖方向：來源平面視圖 Crop View 的右方向在模型 XY 的角度（rad）。
        /// 來源視圖＝viewId，其次 contextViewId（ceiling 相反，因 viewId 用於篩選可見天花）；
        /// wallCenterline 用取牆心線的視圖；area 未給時用 Area Plan 本身並警告。
        /// </summary>
        private double IrResolveCalcViewRotation(Document doc, JObject parameters, string source, View graphView,
            string levelName, List<string> warnings, out View orientView)
        {
            orientView = graphView;
            if (orientView == null)
            {
                IdType vid = parameters["viewId"]?.Value<IdType>() ?? 0, cid = parameters["contextViewId"]?.Value<IdType>() ?? 0;
                IdType id = source == "ceiling" ? (cid != 0 ? cid : vid) : (vid != 0 ? vid : cid);
                if (id != 0)
                {
                    var plan = doc.GetElement(id.ToElementId()) as ViewPlan;
                    if (plan == null || plan.IsTemplate) throw new Exception($"視圖 {id} 不是平面視圖，無法作為面積計算圖的方向來源");
                    if (levelName != null && plan.GenLevel != null && plan.GenLevel.Name != levelName)
                        warnings.Add($"方向來源視圖「{plan.Name}」樓層為 {plan.GenLevel.Name}，與計算樓層 {levelName} 不同，請確認 viewId。");
                    orientView = plan;
                }
                else if (source == "area")
                {
                    IrCollectInteriorAreas(doc, parameters, out ViewPlan areaPlan);
                    orientView = areaPlan;
                    warnings.Add($"未給 viewId（來源裝修後 Floor Plan），方向暫依 Area Plan「{areaPlan.Name}」，可能與 Floor Plan 的 Crop View 不同。");
                }
                else
                {
                    warnings.Add("未給來源平面視圖 ID，圖面方向依模型 XY，可能與 Floor Plan 的 Crop View 不同。");
                    return 0;
                }
            }
            XYZ right = orientView.CropBox?.Transform?.BasisX;
            if (right == null || Math.Sqrt(right.X * right.X + right.Y * right.Y) < 1e-6) right = orientView.RightDirection;
            double ang = Math.Atan2(right.Y, right.X);
            return Math.Abs(ang) < 1e-9 ? 0 : ang;
        }

        /// <summary>文字正讀角度（-90°, 90°]：由下或由右側閱讀；約 0.06° 內的近水平／近垂直取正，避免垂直文字方向不一。</summary>
        private static double IrReadableAngle(double ang)
        {
            const double tol = 1e-3;
            while (ang > Math.PI / 2 + tol) ang -= Math.PI;
            while (ang <= -Math.PI / 2 + tol) ang += Math.PI;
            if (Math.Abs(ang) < tol) return 0;
            return Math.Abs(ang - Math.PI / 2) <= tol ? Math.PI / 2 : ang;
        }

        private string IrSpatialName(SpatialElement e) => e is Room rm ? GetRoomNumberName(rm)
            : $"{e.get_Parameter(BuiltInParameter.ROOM_NUMBER)?.AsString()} {e.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString()}".Trim();

        private static bool IrIsApplicationRoom(Element r)
        {
            var p = r.LookupParameter("室裝申請範圍");
            return p != null && p.StorageType == StorageType.Integer && p.AsInteger() == 1;
        }

        /// <summary>整層單線底圖用的其他 Room：contextViewId 視圖可見者，否則同樓層同建立階段者（不含來源 Room）。</summary>
        private List<Room> IrCollectContextRooms(Document doc, JObject parameters, List<Room> rooms, List<string> warnings)
        {
            bool include = parameters["includeContextRooms"]?.Value<bool>() ?? true;
            if (!include || rooms.Count == 0) return new List<Room>();
            var srcIds = new HashSet<ElementId>(rooms.Select(r => r.Id));
            IdType ctxViewId = parameters["contextViewId"]?.Value<IdType>() ?? 0;
            IEnumerable<Room> cand;
            if (ctxViewId != 0)
            {
                if (!(doc.GetElement(ctxViewId.ToElementId()) is View)) throw new Exception($"找不到 contextViewId 視圖: {ctxViewId}");
                cand = new FilteredElementCollector(doc, ctxViewId.ToElementId()).OfCategory(BuiltInCategory.OST_Rooms)
                    .WhereElementIsNotElementType().Cast<Room>();
            }
            else
            {
                ElementId lvl = rooms[0].LevelId, ph = rooms[0].CreatedPhaseId;
                cand = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                    .Cast<Room>().Where(r => r.LevelId == lvl && r.CreatedPhaseId == ph);
            }
            var list = cand.Where(r => r.Area > 0 && !srcIds.Contains(r.Id))
                .OrderBy(r => r.Number, StringComparer.OrdinalIgnoreCase).ToList();
            var yesNotSource = list.Where(IrIsApplicationRoom).ToList();
            if (yesNotSource.Count > 0)
                warnings.Add($"以下 Room 勾選 室裝申請範圍 但未列入計算（只畫單線、不加斜線）：{string.Join("、", yesNotSource.Select(r => GetRoomNumberName(r)))}");
            return list;
        }

        /// <summary>直線段扣除與已畫共線線段重疊的部分，回傳未覆蓋的子段（m）。</summary>
        private static List<double[]> IrUncoveredParts(List<double[]> drawn, double x0, double y0, double x1, double y1)
        {
            const double tol = 0.001;
            double dx = x1 - x0, dy = y1 - y0, len = Math.Sqrt(dx * dx + dy * dy);
            var result = new List<double[]>();
            if (len < tol) return result;
            double ux = dx / len, uy = dy / len;
            var covered = new List<double[]>();
            foreach (var d in drawn)
            {
                double d0 = Math.Abs((d[0] - x0) * uy - (d[1] - y0) * ux);
                double d1 = Math.Abs((d[2] - x0) * uy - (d[3] - y0) * ux);
                if (d0 > tol || d1 > tol) continue;
                double t0 = (d[0] - x0) * ux + (d[1] - y0) * uy, t1 = (d[2] - x0) * ux + (d[3] - y0) * uy;
                double a = Math.Max(0, Math.Min(t0, t1)), b = Math.Min(len, Math.Max(t0, t1));
                if (b - a > tol) covered.Add(new[] { a, b });
            }
            double cur = 0;
            foreach (var c in covered.OrderBy(c => c[0]))
            {
                if (c[0] - cur > tol) result.Add(new[] { x0 + ux * cur, y0 + uy * cur, x0 + ux * c[0], y0 + uy * c[0] });
                cur = Math.Max(cur, c[1]);
            }
            if (len - cur > tol) result.Add(new[] { x0 + ux * cur, y0 + uy * cur, x1, y1 });
            return result;
        }

        private static bool IrArcDrawn(List<double[]> arcs, InteriorAreaDecomposer.BEdge e)
        {
            const double tol = 0.001;
            bool Near(double ax, double ay, double bx, double by) => Math.Abs(ax - bx) < tol && Math.Abs(ay - by) < tol;
            return arcs.Any(a => Near(a[0], a[1], e.Cx, e.Cy) && Math.Abs(a[2] - e.R) < tol &&
                ((Near(a[3], a[4], e.X0, e.Y0) && Near(a[5], a[6], e.X1, e.Y1)) || (Near(a[3], a[4], e.X1, e.Y1) && Near(a[5], a[6], e.X0, e.Y0))));
        }

        private static ElementId IrFindInvisibleFilledRegionLineStyle(Document doc)
        {
            try
            {
                foreach (ElementId id in FilledRegion.GetValidLineStyleIdsForFilledRegion(doc))
                {
                    string n = doc.GetElement(id)?.Name ?? "";
                    if (n.IndexOf("Invisible", StringComparison.OrdinalIgnoreCase) >= 0 || n.Contains("不可見")) return id;
                }
                // 其他語系名稱不同：改以內建類別尋找
                var invisibleCat = new ElementId(BuiltInCategory.OST_InvisibleLines);
                foreach (var gs in new FilteredElementCollector(doc).OfClass(typeof(GraphicsStyle)).Cast<GraphicsStyle>())
                    if (gs.GraphicsStyleCategory?.Id == invisibleCat && FilledRegion.IsValidLineStyleIdForFilledRegion(doc, gs.Id)) return gs.Id;
            }
            catch { }
            return null;
        }

        /// <summary>Room 邊界壓平至 Z=0、轉到圖面方向後建 Filled Region（Drafting View）；依序嘗試原邊界、清理極短邊、內縮 2mm。</summary>
        private FilledRegion IrCreateRoomRegionFlat(Document doc, View view, ElementId typeId, SpatialElement room, SpatialElementBoundaryLocation loc, Transform toSheet, out string error)
        {
            error = null;
            var segs = room.GetBoundarySegments(new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = loc });
            if (segs == null || segs.Count == 0) { error = "No room boundary"; return null; }
            var loops = BuildRoomCurveLoops(segs);
            if (loops.Count == 0) { error = "No valid boundary loops"; return null; }
            double z = loops[0].First().GetEndPoint(0).Z;
            var shift = toSheet.Multiply(Transform.CreateTranslation(new XYZ(0, 0, -z)));
            loops = loops.Select(l => CurveLoop.CreateViaTransform(l, shift)).ToList();
            var attempts = new List<Func<List<CurveLoop>>>
            {
                () => loops,
                () => ExpCleanLoops(loops, 0.005),
                () => ExpShrinkLoops(ExpCleanLoops(loops, 0.005), 0.002)
            };
            foreach (var at in attempts)
            {
                try
                {
                    var l = at();
                    if (l == null || l.Count == 0) continue;
                    return FilledRegion.Create(doc, typeId, view.Id, l);
                }
                catch (Exception ex) { if (error == null) error = ex.Message; }
            }
            return null;
        }

        private object CreateCeilingQuantityReview(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            View view = ResolveViewOrActive(doc, parameters);
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            bool place = parameters["placeTextNote"]?.Value<bool>() ?? true;
            bool clearExisting = parameters["clearExisting"]?.Value<bool>() ?? true;
            double? sweep = ReadNullableDouble(parameters["sweepAngleDeg"]);
            double wrapMm = parameters["textWrapWidthMm"]?.Value<double>() ?? 100;
            double colGapMm = parameters["columnGapMm"]?.Value<double>() ?? 12;
            double blockGapMm = parameters["blockGapMm"]?.Value<double>() ?? 6;
            double maxColHMm = parameters["maxColumnHeightMm"]?.Value<double>() ?? 250;

            string sourceViewKey = parameters["sourceViewId"] != null ? "sourceViewId"
                : (view is ViewPlan ? "viewId" : "sourceViewId");
            double viewRot = 0;
            IdType rotVid = parameters["sourceViewId"]?.Value<IdType>() ?? (view is ViewPlan ? view.Id.GetIdValue() : 0);
            if (rotVid != 0 && doc.GetElement(rotVid.ToElementId()) is ViewPlan svp && !svp.IsTemplate)
            {
                XYZ rdir = svp.CropBox?.Transform?.BasisX;
                if (rdir == null || Math.Sqrt(rdir.X * rdir.X + rdir.Y * rdir.Y) < 1e-6) rdir = svp.RightDirection;
                viewRot = Math.Atan2(rdir.Y, rdir.X);
            }

            // 若未傳入 sourceViewId/levelName 且目標視圖是 ViewSheet，嘗試從圖紙上的天花視埠尋找 levelName
            JObject buildParams = new JObject(parameters);
            if (sourceViewKey == "sourceViewId" && buildParams["sourceViewId"] == null &&
                buildParams["levelName"] == null && ReadIdList(buildParams["ceilingIds"]).Count == 0 &&
                view is ViewSheet vs)
            {
                var cpVp = new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>()
                    .Where(vp => vp.SheetId == vs.Id)
                    .Select(vp => doc.GetElement(vp.ViewId) as ViewPlan)
                    .FirstOrDefault(vp => vp != null && vp.ViewType == ViewType.CeilingPlan);
                if (cpVp != null)
                {
                    buildParams["sourceViewId"] = cpVp.Id.GetIdValue();
                    XYZ rdir = cpVp.CropBox?.Transform?.BasisX;
                    if (rdir == null || Math.Sqrt(rdir.X * rdir.X + rdir.Y * rdir.Y) < 1e-6) rdir = cpVp.RightDirection;
                    viewRot = Math.Atan2(rdir.Y, rdir.X);
                }
            }

            var cset = IrBuildCeilingSet(doc, buildParams, "ceilingIds", "sourceViewId", sweep, viewRot, true);
            warnings.AddRange(cset.Warnings);
            if (cset.Groups.Count == 0) throw new Exception("沒有可計算的申請範圍天花板");

            var type = ResolveTextNoteType(doc, parameters["textNoteTypeId"]?.Value<IdType>(), parameters["textNoteTypeName"]?.Value<string>(), warnings);
            double hMm = (type.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 2.0 / 304.8) * 304.8;
            double charMmEst = hMm * 0.72;

            List<string> BuildBlockLines(IrCeilingGroup grp, double charMm)
            {
                var block = new List<string> { grp.TypeName };
                string expr = grp.SheetExpression;
                if (wrapMm > 0 && charMm > 0)
                    block.AddRange(IrAreaDetailLayout.WrapFormula(expr, wrapMm / charMm));
                else
                    block.Add(expr);
                block.Add($"={InteriorAreaDecomposer.Fmt(grp.TotalM2)}㎡");
                return block;
            }

            var previewBlocks = cset.Groups.Select(grp =>
            {
                var bl = BuildBlockLines(grp, charMmEst);
                return new
                {
                    TypeName = grp.TypeName,
                    CeilingCount = grp.Items.Count,
                    PieceCount = grp.Pieces.Count,
                    TotalM2 = grp.TotalM2,
                    CancelledPairs = grp.CancelledPairs,
                    MergedDeductions = grp.MergedDeductions,
                    Text = string.Join("\n", bl)
                };
            }).ToList();

            string groupName = parameters["groupName"]?.Value<string>() ?? $"{cset.DefaultLevel ?? view.Name}_天花材料數量計算";
            if (dryRun || !place)
            {
                return new
                {
                    DryRun = dryRun,
                    ViewId = view.Id.GetIdValue(),
                    ViewName = view.Name,
                    Level = cset.DefaultLevel,
                    GroupName = groupName,
                    CeilingCount = cset.AllItems.Count,
                    ApplicationCeilingCount = cset.AppItems.Count,
                    NonApplicationCeilingCount = cset.NonAppItems.Count,
                    GrandTotalM2 = cset.GrandTotalM2,
                    Types = previewBlocks,
                    ReviewText = string.Join("\n\n", previewBlocks.Select(b => b.Text)),
                    Warnings = warnings
                };
            }

            var placedNoteIds = new List<ElementId>();
            var placedBlocks = new List<object>();
            var placedTexts = new List<string>();
            int deletedGroups = 0;
            IdType groupId = 0;

            using (var trans = TransactionHelper.Begin(doc, "放置天花材料數量計算式"))
            {
                trans.Start();
                if (clearExisting)
                {
                    var oldGroups = new FilteredElementCollector(doc).OfClass(typeof(Autodesk.Revit.DB.Group)).Cast<Autodesk.Revit.DB.Group>()
                        .Where(g => g.OwnerViewId == view.Id && (g.Name == groupName || g.GroupType?.Name == groupName))
                        .Select(g => g.Id).ToList();
                    if (oldGroups.Count > 0)
                    {
                        doc.Delete(oldGroups);
                        deletedGroups = oldGroups.Count;
                    }
                }

                double charMm = IrMeasureCharWidthMm(doc, view, type.Id, hMm);
                double paperFt = view.Scale / 304.8; // 1 mm 圖面 = paperFt ft 模型
                XYZ right = view is ViewSheet ? XYZ.BasisX : view.RightDirection;
                XYZ up = view is ViewSheet ? XYZ.BasisY : view.UpDirection;
                double zCoord = view is ViewPlan vpl && vpl.GenLevel != null ? vpl.GenLevel.Elevation : 0;

                XYZ colOrigin;
                if (parameters["textX"] != null && parameters["textY"] != null)
                {
                    colOrigin = M2Ft(parameters["textX"].Value<double>() / 1000.0, parameters["textY"].Value<double>() / 1000.0) + new XYZ(0, 0, zCoord);
                }
                else if (view is ViewSheet vsheet)
                {
                    var vps = new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>()
                        .Where(vp => vp.SheetId == vsheet.Id).ToList();
                    if (vps.Count > 0)
                    {
                        var outlines = vps.Select(vp => vp.GetBoxOutline()).ToList();
                        colOrigin = new XYZ(outlines.Max(o => o.MaximumPoint.X) + 10 * paperFt, outlines.Max(o => o.MaximumPoint.Y), 0);
                    }
                    else
                    {
                        colOrigin = new XYZ(50 / 304.8, 500 / 304.8, 0);
                        warnings.Add("圖紙上找不到視埠且未指定 textX/textY，計算式暫放 (50, 500) mm。");
                    }
                }
                else
                {
                    double maxR = double.MinValue, maxU = double.MinValue;
                    foreach (var it in cset.AllItems.Where(x => x.Loops.Count > 0))
                        foreach (var l in it.Loops)
                            foreach (var e in l)
                                foreach (var pt in new[] { new[] { e.X0, e.Y0 }, new[] { e.X1, e.Y1 } })
                                {
                                    XYZ pft = M2Ft(pt[0], pt[1]);
                                    maxR = Math.Max(maxR, pft.DotProduct(right));
                                    maxU = Math.Max(maxU, pft.DotProduct(up));
                                }
                    if (maxR == double.MinValue) { maxR = 0; maxU = 0; }
                    colOrigin = right * (maxR + 10 * paperFt) + up * maxU + new XYZ(0, 0, zCoord);
                }

                XYZ cursor = colOrigin;
                double colHeightMm = 0;
                double colMaxWidthFt = 0;
                var finalBlocks = new List<object>();

                foreach (var grp in cset.Groups)
                {
                    var bl = BuildBlockLines(grp, charMm);
                    string text = string.Join("\r", bl);
                    var note = IrCreateText(doc, view, cursor, text, type.Id);
                    doc.Regenerate();
                    var bb = note.get_BoundingBox(view);
                    double wFt = note.Width > 0 ? note.Width * view.Scale : (bb != null ? bb.Max.X - bb.Min.X : wrapMm * paperFt);
                    double hFt = note.Height > 0 ? note.Height * view.Scale : (bb != null ? Math.Abs(bb.Max.Y - bb.Min.Y) : bl.Count * hMm * 1.45 * paperFt);
                    double thisHMm = hFt / paperFt;

                    if (colHeightMm > 0 && colHeightMm + thisHMm > maxColHMm)
                    {
                        colOrigin = colOrigin + right * (colMaxWidthFt + colGapMm * paperFt);
                        cursor = colOrigin;
                        ElementTransformUtils.MoveElement(doc, note.Id, cursor - note.Coord);
                        doc.Regenerate();
                        colHeightMm = thisHMm + blockGapMm;
                        colMaxWidthFt = wFt;
                    }
                    else
                    {
                        colHeightMm += thisHMm + blockGapMm;
                        colMaxWidthFt = Math.Max(colMaxWidthFt, wFt);
                    }

                    placedNoteIds.Add(note.Id);
                    cursor = cursor - up * (hFt + blockGapMm * paperFt);
                    string blockText = string.Join("\n", bl);
                    placedTexts.Add(blockText);
                    finalBlocks.Add(new
                    {
                        TypeName = grp.TypeName,
                        CeilingCount = grp.Items.Count,
                        PieceCount = grp.Pieces.Count,
                        TotalM2 = grp.TotalM2,
                        TextNoteId = note.Id.GetIdValue(),
                        Text = blockText
                    });
                }

                if (placedNoteIds.Count > 0)
                {
                    var g = doc.Create.NewGroup(placedNoteIds);
                    try { g.GroupType.Name = groupName; } catch { warnings.Add($"Group 名稱「{groupName}」已存在"); }
                    groupId = g.Id.GetIdValue();
                }
                placedBlocks = finalBlocks;
                trans.Commit();
            }

            return new
            {
                ViewId = view.Id.GetIdValue(),
                ViewName = view.Name,
                Level = cset.DefaultLevel,
                GroupId = groupId,
                GroupName = groupName,
                DeletedOldGroups = deletedGroups,
                CeilingCount = cset.AllItems.Count,
                ApplicationCeilingCount = cset.AppItems.Count,
                NonApplicationCeilingCount = cset.NonAppItems.Count,
                GrandTotalM2 = cset.GrandTotalM2,
                Types = placedBlocks,
                ReviewText = string.Join("\n\n", placedTexts),
                Warnings = warnings
            };
        }

        #endregion

        #region 4. create_walking_distance_review

        private class IrPathSeg { public double X0, Y0, X1, Y1; public double Len => Math.Sqrt((X1 - X0) * (X1 - X0) + (Y1 - Y0) * (Y1 - Y0)); }

        private object CreateWalkingDistanceReview(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            View view = ResolveViewOrActive(doc, parameters);
            string prefix = parameters["groupNamePrefix"]?.Value<string>() ?? "步行距離L";
            string mainStyle = parameters["mainPathLineStyle"]?.Value<string>() ?? "步行距離_主路徑";
            string arrowStyle = parameters["arrowLineStyle"]?.Value<string>() ?? "步行距離_方向箭頭";
            double walkLimit = parameters["walkingLimitM"]?.Value<double>() ?? 50;
            double repeatLimit = parameters["repeatLimitM"]?.Value<double>() ?? 25;
            bool mergeCollinear = parameters["mergeCollinear"]?.Value<bool>() ?? true;
            bool place = parameters["placeTextNote"]?.Value<bool>() ?? true;
            string repeatMeasure = (parameters["repeatMeasure"]?.Value<string>() ?? "segment").ToLowerInvariant();
            var exitKeywords = (parameters["exitRoomKeywords"] as JArray)?.Select(x => x.Value<string>()).ToList()
                               ?? new List<string> { "梯", "Stair", "STAIR" };
            var labels = parameters["labels"] as JObject;
            var loc = ParseBoundaryLocation(parameters["boundaryLocation"]?.Value<string>(), SpatialElementBoundaryLocation.Finish);

            var rx = new Regex("^" + Regex.Escape(prefix) + @"(\d+)(.*)$");
            var groups = new FilteredElementCollector(doc).OfClass(typeof(Autodesk.Revit.DB.Group)).Cast<Autodesk.Revit.DB.Group>()
                .Where(g => g.OwnerViewId == view.Id)
                .Select(g => new { G = g, M = rx.Match(g.Name ?? "") })
                .Where(x => x.M.Success)
                .OrderBy(x => int.Parse(x.M.Groups[1].Value, CultureInfo.InvariantCulture))
                .ToList();
            if (groups.Count == 0)
                throw new Exception($"視圖「{view.Name}」中找不到名稱為「{prefix}<n>」的 Detail Group");

            // 房間（視圖樓層）
            var roomIds = ReadIdList(parameters["roomIds"]);
            List<Room> rooms;
            if (roomIds.Count > 0) rooms = roomIds.Select(id => doc.GetElement(id.ToElementId()) as Room).Where(r => r != null).ToList();
            else
            {
                Level lvl = (view as ViewPlan)?.GenLevel;
                if (lvl == null) throw new Exception("視圖不是平面圖，請以 roomIds 指定房間");
                rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                    .Cast<Room>().Where(r => r.LevelId == lvl.Id && r.Area > 0).ToList();
            }
            var roomPolys = rooms.Select(r => new
            {
                Room = r,
                Name = r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? "",
                Polys = InteriorAreaDecomposer.ToPolylines(InteriorAreaDecomposer.FromCurveLoops(GetRoomLoops(r, loc), null))
            }).Where(x => x.Polys.Count > 0).ToList();

            var walkLines = new List<string>();
            var repeatLines = new List<string>();
            var results = new List<object>();
            double maxX = double.MinValue, maxY = double.MinValue;

            foreach (var gx in groups)
            {
                string lname = "L" + gx.M.Groups[1].Value;
                string suffix = gx.M.Groups[2].Value.Trim();
                string label = labels?[lname]?.Value<string>() ?? labels?[gx.G.Name]?.Value<string>();
                if (label == null && suffix.Length > 0)
                    label = suffix.Trim('_', '-', ' ', '(', ')', '（', '）');
                string head = string.IsNullOrEmpty(label) ? lname : $"{lname}({label})";

                var curves = gx.G.GetMemberIds().Select(id => doc.GetElement(id)).OfType<CurveElement>()
                    .Where(ce => ce.GeometryCurve is Line).ToList();
                var main = curves.Where(ce => ce.LineStyle?.Name == mainStyle).ToList();
                if (main.Count == 0)
                {
                    main = curves.Where(ce => ce.LineStyle?.Name != arrowStyle).ToList();
                    if (main.Count > 0) warnings.Add($"{gx.G.Name}: 找不到線型「{mainStyle}」，改用群組內所有非箭頭線段。");
                }
                if (main.Count == 0) { warnings.Add($"{gx.G.Name}: 群組內沒有直線線段，已略過。"); continue; }

                var segs = main.Select(ce =>
                {
                    XYZ a = ce.GeometryCurve.GetEndPoint(0), b = ce.GeometryCurve.GetEndPoint(1);
                    return new IrPathSeg { X0 = a.X * 0.3048, Y0 = a.Y * 0.3048, X1 = b.X * 0.3048, Y1 = b.Y * 0.3048 };
                }).ToList();
                foreach (var s in segs) { maxX = Math.Max(maxX, Math.Max(s.X0, s.X1)); maxY = Math.Max(maxY, Math.Max(s.Y0, s.Y1)); }

                var chain = OrderChain(segs, out bool isChain);
                if (!isChain) warnings.Add($"{gx.G.Name}: 線段不是單一連續路徑（有分岔或斷開），依原順序加總。");

                // 起點判斷：終點應在出口（梯）房間內或在所有房間之外
                Func<double, double, string> roomAt = (x, y) =>
                    roomPolys.FirstOrDefault(rp => InteriorAreaDecomposer.PointInPolygons(x, y, rp.Polys))?.Name;
                Func<string, bool> isExit = nm => nm == null || exitKeywords.Any(k => nm.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0);
                if (isChain && chain.Count > 0)
                {
                    var first = chain[0]; var last = chain[chain.Count - 1];
                    bool startExit = isExit(roomAt(first.X0, first.Y0));
                    bool endExit = isExit(roomAt(last.X1, last.Y1));
                    if (startExit && !endExit) chain = ReverseChain(chain);
                    else if (startExit == endExit) warnings.Add($"{gx.G.Name}: 無法判斷路徑起點（居室端），以群組線段順序為準。");
                }

                if (mergeCollinear) chain = MergeChainCollinear(chain);
                var terms = chain.Select(s => InteriorAreaDecomposer.R2(s.Len)).ToList();
                double total = InteriorAreaDecomposer.R2(terms.Sum());
                walkLines.Add(FormatCheckLine(head, terms, total, walkLimit));

                // 重複步距：起點所在房間，線段在房間內或與邊界相交
                var startRoom = chain.Count > 0 ? roomPolys.FirstOrDefault(rp => InteriorAreaDecomposer.PointInPolygons(chain[0].X0, chain[0].Y0, rp.Polys)) : null;
                var perRoom = new List<object>();
                List<double> repeatTerms = null;
                foreach (var rp in roomPolys)
                {
                    var rterms = new List<double>();
                    foreach (var s in chain)
                    {
                        double v = RepeatLength(s, rp.Polys, repeatMeasure);
                        if (v > 1e-6) rterms.Add(InteriorAreaDecomposer.R2(v));
                    }
                    if (rterms.Count == 0) continue;
                    perRoom.Add(new { RoomId = rp.Room.Id.GetIdValue(), RoomName = rp.Name, RoomNumber = rp.Room.Number, TermsM = rterms, TotalM = InteriorAreaDecomposer.R2(rterms.Sum()) });
                    if (startRoom != null && rp.Room.Id == startRoom.Room.Id) repeatTerms = rterms;
                }
                if (startRoom == null) warnings.Add($"{gx.G.Name}: 路徑起點不在任何房間內，無法計算重複步距。");
                else if (repeatTerms != null)
                    repeatLines.Add(FormatCheckLine(lname, repeatTerms, InteriorAreaDecomposer.R2(repeatTerms.Sum()), repeatLimit));

                results.Add(new
                {
                    GroupId = gx.G.Id.GetIdValue(),
                    GroupName = gx.G.Name,
                    Path = lname,
                    Label = label,
                    TermsM = terms,
                    TotalM = total,
                    WalkingOk = total < walkLimit,
                    StartRoom = startRoom?.Name,
                    RepeatTermsM = repeatTerms,
                    RepeatTotalM = repeatTerms != null ? InteriorAreaDecomposer.R2(repeatTerms.Sum()) : (double?)null,
                    RepeatOk = repeatTerms == null || repeatTerms.Sum() < repeatLimit,
                    RoomOverlaps = perRoom
                });
            }

            string titlePrefix = parameters["titlePrefix"]?.Value<string>() ?? (view as ViewPlan)?.GenLevel?.Name ?? "";
            var all = new List<string> { $"{titlePrefix} 步行距離檢討：".Trim() };
            all.AddRange(walkLines);
            if (repeatLines.Count > 0) { all.Add("重複步行距離檢討："); all.AddRange(repeatLines); }

            IdType? noteId = null;
            if (place)
            {
                using (var trans = TransactionHelper.Begin(doc, "建立步行距離檢討文字"))
                {
                    trans.Start();
                    var type = ResolveTextNoteType(doc, parameters["textNoteTypeId"]?.Value<IdType>(), parameters["textNoteTypeName"]?.Value<string>(), warnings);
                    double paper = view.Scale / 1000.0;
                    double tx = (parameters["textX"]?.Value<double>() / 1000.0) ?? (maxX + 10 * paper);
                    double ty = (parameters["textY"]?.Value<double>() / 1000.0) ?? maxY;
                    noteId = IrCreateText(doc, view, M2Ft(tx, ty), string.Join("\r", all), type.Id).Id.GetIdValue();
                    trans.Commit();
                }
            }

            return new
            {
                ViewId = view.Id.GetIdValue(),
                ViewName = view.Name,
                PathCount = results.Count,
                WalkingLimitM = walkLimit,
                RepeatLimitM = repeatLimit,
                ReviewText = string.Join("\n", all),
                TextNoteId = noteId,
                Paths = results,
                Warnings = warnings
            };
        }

        private static string FormatCheckLine(string head, List<double> terms, double total, double limit)
        {
            string lim = limit.ToString("0.##", CultureInfo.InvariantCulture);
            string expr = terms.Count > 1
                ? string.Join("+", terms.Select(InteriorAreaDecomposer.Fmt)) + "=" + InteriorAreaDecomposer.Fmt(total)
                : InteriorAreaDecomposer.Fmt(total);
            bool ok = total < limit;
            return $"{head}: {expr}{(ok ? "<" : "≧")}{lim}M.....{(ok ? "OK" : "NG")}";
        }

        private static double RepeatLength(IrPathSeg s, List<List<double[]>> polys, string measure)
        {
            var ts = InteriorAreaDecomposer.SegmentBoundaryIntersections(s.X0, s.Y0, s.X1, s.Y1, polys);
            bool midIn = InteriorAreaDecomposer.PointInPolygons((s.X0 + s.X1) / 2, (s.Y0 + s.Y1) / 2, polys);
            if (measure != "clipped")
                return (midIn || ts.Count > 0) ? s.Len : 0; // 依繪製原則：在房間內或與邊界相交 → 整段計入
            var cuts = new List<double> { 0 };
            cuts.AddRange(ts);
            cuts.Add(1);
            double sum = 0;
            for (int i = 0; i + 1 < cuts.Count; i++)
            {
                double ta = cuts[i], tb = cuts[i + 1];
                if (tb - ta < 1e-9) continue;
                double tm = (ta + tb) / 2;
                if (InteriorAreaDecomposer.PointInPolygons(s.X0 + (s.X1 - s.X0) * tm, s.Y0 + (s.Y1 - s.Y0) * tm, polys))
                    sum += (tb - ta) * s.Len;
            }
            return sum;
        }

        private static List<IrPathSeg> OrderChain(List<IrPathSeg> segs, out bool isChain)
        {
            const double tol = 0.005; // 5 mm
            Func<double, double, double, double, bool> near = (ax, ay, bx, by) => Math.Abs(ax - bx) < tol && Math.Abs(ay - by) < tol;
            int Degree(double x, double y) => segs.Count(s => near(s.X0, s.Y0, x, y) || near(s.X1, s.Y1, x, y));

            isChain = false;
            if (segs.Count <= 1) { isChain = segs.Count == 1; return new List<IrPathSeg>(segs); }

            // 找端點（度數 1）
            IrPathSeg start = null; bool startAtP0 = true;
            foreach (var s in segs)
            {
                if (Degree(s.X0, s.Y0) == 1) { start = s; startAtP0 = true; break; }
                if (Degree(s.X1, s.Y1) == 1) { start = s; startAtP0 = false; break; }
            }
            if (start == null) return new List<IrPathSeg>(segs);

            var remaining = new List<IrPathSeg>(segs);
            var chain = new List<IrPathSeg>();
            var cur = startAtP0 ? start : new IrPathSeg { X0 = start.X1, Y0 = start.Y1, X1 = start.X0, Y1 = start.Y0 };
            remaining.Remove(start);
            chain.Add(cur);
            while (remaining.Count > 0)
            {
                var nxt = remaining.FirstOrDefault(s => near(s.X0, s.Y0, cur.X1, cur.Y1) || near(s.X1, s.Y1, cur.X1, cur.Y1));
                if (nxt == null) break;
                remaining.Remove(nxt);
                cur = near(nxt.X0, nxt.Y0, cur.X1, cur.Y1) ? nxt : new IrPathSeg { X0 = nxt.X1, Y0 = nxt.Y1, X1 = nxt.X0, Y1 = nxt.Y0 };
                chain.Add(cur);
            }
            if (remaining.Count > 0) { chain.AddRange(remaining); return chain; }
            isChain = true;
            return chain;
        }

        private static List<IrPathSeg> ReverseChain(List<IrPathSeg> chain)
        {
            var r = new List<IrPathSeg>();
            for (int i = chain.Count - 1; i >= 0; i--)
                r.Add(new IrPathSeg { X0 = chain[i].X1, Y0 = chain[i].Y1, X1 = chain[i].X0, Y1 = chain[i].Y0 });
            return r;
        }

        private static List<IrPathSeg> MergeChainCollinear(List<IrPathSeg> chain)
        {
            var r = new List<IrPathSeg>();
            foreach (var s in chain)
            {
                if (r.Count > 0)
                {
                    var p = r[r.Count - 1];
                    double ax = p.X1 - p.X0, ay = p.Y1 - p.Y0, bx = s.X1 - s.X0, by = s.Y1 - s.Y0;
                    double la = p.Len, lb = s.Len;
                    bool joined = Math.Abs(p.X1 - s.X0) < 0.005 && Math.Abs(p.Y1 - s.Y0) < 0.005;
                    if (joined && la > 1e-9 && lb > 1e-9 && Math.Abs((ax * by - ay * bx) / (la * lb)) < 1e-6 && (ax * bx + ay * by) > 0)
                    {
                        r[r.Count - 1] = new IrPathSeg { X0 = p.X0, Y0 = p.Y0, X1 = s.X1, Y1 = s.Y1 };
                        continue;
                    }
                }
                r.Add(s);
            }
            return r;
        }

        #endregion

        #region 5. create_fire_compartment_review

        private object CreateFireCompartmentReview(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var warnings = new List<string>();
            var comps = parameters["compartments"] as JArray;
            if (comps == null || comps.Count == 0) throw new Exception("請提供 compartments");
            double limit = parameters["limitM2"]?.Value<double>() ?? 1500;
            string limText = limit.ToString("0.##", CultureInfo.InvariantCulture);
            string appComp = parameters["applicationCompartment"]?.Value<string>();
            string header = parameters["header"]?.Value<string>() ?? "■本層依建築技術規則第79條防火區劃檢討：";
            string article = parameters["articleText"]?.Value<string>();
            bool place = parameters["placeTextNote"]?.Value<bool>() ?? true;
            bool annotate = parameters["annotatePieces"]?.Value<bool>() ?? true;
            bool drawSplit = parameters["drawSplitLines"]?.Value<bool>() ?? true;
            bool drawEdges = parameters["drawEdgeLabels"]?.Value<bool>() ?? true;
            double? sweep = ReadNullableDouble(parameters["sweepAngleDeg"]);
            int n = parameters["startNumber"]?.Value<int>() ?? 1;
            string splitStyle = parameters["splitLineStyleName"]?.Value<string>();

            View view = place ? ResolveViewOrActive(doc, parameters) : null;

            var compResults = new List<object>();
            var checkLines = new List<string>();
            var sumBlocks = new List<KeyValuePair<double[], string>>(); // 位置(m, 可為 null) → 文字
            var drawJobs = new List<KeyValuePair<int, InteriorAreaDecomposer.AreaPiece>>();
            var splitJobs = new List<double[]>();
            int letter = parameters["startLetterIndex"]?.Value<int>() ?? 0;

            foreach (JObject c in comps)
            {
                string name = c["name"]?.Value<string>() ?? $"區劃{letter + 1}";
                string code = InteriorAreaDecomposer.CircledLetter(letter++);
                var numbers = new List<int>();
                var areas = new List<double>();
                var pieceOut = new List<object>();
                double cxSum = 0, cySum = 0; int cCount = 0;

                foreach (var frId in ReadIdList(c["filledRegionIds"]))
                {
                    if (!(doc.GetElement(frId.ToElementId()) is FilledRegion fr)) { warnings.Add($"{name}: 找不到 Filled Region {frId}"); continue; }
                    var loops = InteriorAreaDecomposer.FromCurveLoops(GetFilledRegionLoops(fr), warnings);
                    var dec = InteriorAreaDecomposer.Decompose(loops, sweep);
                    warnings.AddRange(dec.Warnings.Select(w => $"{name}/{frId}: {w}"));
                    foreach (var p in dec.Pieces)
                    {
                        numbers.Add(n); areas.Add(p.Sign * p.RoundedArea);
                        pieceOut.Add(SerializePiece(p, n));
                        drawJobs.Add(new KeyValuePair<int, InteriorAreaDecomposer.AreaPiece>(n, p));
                        cxSum += p.Cx; cySum += p.Cy; cCount++;
                        n++;
                    }
                    if (drawSplit) splitJobs.AddRange(dec.SplitLines);
                }
                if (c["pieces"] is JArray manual)
                {
                    foreach (JObject mp in manual)
                    {
                        double a = InteriorAreaDecomposer.R2(mp["areaM2"]?.Value<double>() ?? 0);
                        numbers.Add(n); areas.Add(a);
                        string expr = mp["expression"]?.Value<string>();
                        pieceOut.Add(new { Index = n, Label = InteriorAreaDecomposer.CircledNumber(n), AreaM2 = a, Formula = expr != null ? $"{expr}={InteriorAreaDecomposer.Fmt(a)}" : null });
                        n++;
                    }
                }
                if (c["areaM2"] != null && numbers.Count == 0)
                {
                    areas.Add(InteriorAreaDecomposer.R2(c["areaM2"].Value<double>()));
                }
                if (areas.Count == 0) { warnings.Add($"{name}: 沒有分割塊或面積，已略過。"); continue; }

                double total = InteriorAreaDecomposer.R2(areas.Sum());
                string sumText;
                if (numbers.Count > 1)
                    sumText = $"{code}={string.Join("+", numbers.Select(InteriorAreaDecomposer.CircledNumber))}\r" +
                              $"={string.Join("+", areas.Select(InteriorAreaDecomposer.Fmt))}\r" +
                              $"={InteriorAreaDecomposer.Fmt(total)}㎡";
                else if (numbers.Count == 1)
                    sumText = $"{code}={InteriorAreaDecomposer.CircledNumber(numbers[0])}={InteriorAreaDecomposer.Fmt(total)}㎡";
                else
                    sumText = $"{code}={InteriorAreaDecomposer.Fmt(total)}㎡";

                double[] pos = null;
                if (c["sumX"] != null && c["sumY"] != null) pos = new[] { c["sumX"].Value<double>() / 1000.0, c["sumY"].Value<double>() / 1000.0 };
                else if (cCount > 0) pos = new[] { cxSum / cCount, cySum / cCount };
                sumBlocks.Add(new KeyValuePair<double[], string>(pos, sumText));

                bool ok = total <= limit;
                checkLines.Add($"{name}{code}={InteriorAreaDecomposer.Fmt(total)}㎡{(ok ? "≦" : ">")}{limText}㎡.....{(ok ? "OK" : "NG")}");
                compResults.Add(new { Name = name, Code = code, PieceNumbers = numbers, AreasM2 = areas, TotalM2 = total, Ok = ok, SumText = sumText.Replace("\r", "\n"), Pieces = pieceOut });
            }

            var review = new List<string> { header };
            if (!string.IsNullOrWhiteSpace(article)) review.Add(article);
            review.AddRange(checkLines);
            if (!string.IsNullOrWhiteSpace(appComp)) review.Add($"本層申請區劃為{appComp}.....OK");
            // 沒有位置的總和式放進檢討文字中
            var unplaced = sumBlocks.Where(b => b.Key == null).Select(b => b.Value).ToList();
            var reviewFull = new List<string>(unplaced.SelectMany(u => u.Split('\r')));
            reviewFull.AddRange(review);

            IdType? reviewId = null;
            int pieceNotes = 0, sumNotes = 0, linesDrawn = 0;
            if (place)
            {
                using (var trans = TransactionHelper.Begin(doc, "建立防火區劃檢討文字"))
                {
                    trans.Start();
                    var type = ResolveTextNoteType(doc, parameters["textNoteTypeId"]?.Value<IdType>(), parameters["textNoteTypeName"]?.Value<string>(), warnings);
                    var labelType = ResolveTextNoteType(doc, parameters["labelTextNoteTypeId"]?.Value<IdType>(),
                        parameters["labelTextNoteTypeName"]?.Value<string>() ?? parameters["textNoteTypeName"]?.Value<string>(), warnings);
                    double paper = view.Scale / 1000.0;

                    foreach (var sl in splitJobs)
                    {
                        var dc = IrDrawLine(doc, view, sl[0], sl[1], sl[2], sl[3]);
                        if (dc != null) { IrApplyLineStyle(doc, dc, splitStyle, warnings); linesDrawn++; }
                    }
                    double maxX = double.MinValue, maxY = double.MinValue;
                    foreach (var kv in drawJobs)
                    {
                        var p = kv.Value;
                        foreach (var v in p.Vertices) { maxX = Math.Max(maxX, v[0]); maxY = Math.Max(maxY, v[1]); }
                        if (annotate)
                        {
                            // 編號：畫圓＋數字（圓在塊中心上方），計算式文字在下方
                            XYZ pc = M2Ft(p.Cx, p.Cy);
                            double hFt = labelType.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 2.5 / 304.8;
                            double rFt = hFt * (0.55 + 0.3 * kv.Key.ToString(CultureInfo.InvariantCulture).Length) * view.Scale;
                            IrDrawCircledNumber(doc, view, pc + new XYZ(0, rFt, 0), kv.Key, labelType, splitStyle, warnings);
                            IrCreateText(doc, view, pc - new XYZ(0, hFt * 0.5 * view.Scale, 0), $"{p.Formula}㎡", labelType.Id, 0, HorizontalTextAlignment.Center, VerticalTextAlignment.Top);
                            pieceNotes++;
                        }
                        if (drawEdges)
                        {
                            foreach (var le in p.LabelEdges)
                            {
                                double mx = (le[0] + le[2]) / 2, my = (le[1] + le[3]) / 2;
                                double dx = le[2] - le[0], dy = le[3] - le[1];
                                double len = Math.Sqrt(dx * dx + dy * dy);
                                if (len < 1e-6) continue;
                                double ang = Math.Atan2(dy, dx);
                                while (ang > Math.PI / 2 + 1e-9) ang -= Math.PI;
                                while (ang <= -Math.PI / 2 + 1e-9) ang += Math.PI;
                                double nx = -dy / len, ny = dx / len;
                                if ((p.Cx - mx) * nx + (p.Cy - my) * ny < 0) { nx = -nx; ny = -ny; }
                                IrCreateText(doc, view, M2Ft(mx + nx * 2.5 * paper, my + ny * 2.5 * paper),
                                    InteriorAreaDecomposer.Fmt(InteriorAreaDecomposer.R2(le[4])), labelType.Id, ang,
                                    HorizontalTextAlignment.Center, VerticalTextAlignment.Middle);
                                pieceNotes++;
                            }
                        }
                    }
                    foreach (var sb in sumBlocks.Where(b => b.Key != null))
                    {
                        IrCreateText(doc, view, M2Ft(sb.Key[0], sb.Key[1] - 8 * paper), sb.Value, labelType.Id, 0, HorizontalTextAlignment.Center, VerticalTextAlignment.Top);
                        sumNotes++;
                    }
                    double tx = (parameters["textX"]?.Value<double>() / 1000.0) ?? (maxX > double.MinValue ? maxX + 15 * paper : 0);
                    double ty = (parameters["textY"]?.Value<double>() / 1000.0) ?? (maxY > double.MinValue ? maxY : 0);
                    if (parameters["textX"] == null && maxX == double.MinValue)
                        warnings.Add("未指定 textX/textY 且無 Filled Region 可定位，檢討文字放在原點 (0,0)。");
                    reviewId = IrCreateText(doc, view, M2Ft(tx, ty), string.Join("\r", reviewFull), type.Id).Id.GetIdValue();
                    trans.Commit();
                }
            }

            return new
            {
                ViewId = view?.Id.GetIdValue(),
                LimitM2 = limit,
                Compartments = compResults,
                ReviewText = string.Join("\n", reviewFull),
                ReviewTextNoteId = reviewId,
                PieceTextNotesCreated = pieceNotes,
                SumTextNotesCreated = sumNotes,
                SplitLinesCreated = linesDrawn,
                Warnings = warnings
            };
        }

        #endregion

        #region 6. set_project_information

        private object SetProjectInformation(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            var fields = parameters["fields"] as JObject;
            if (fields == null || !fields.Properties().Any()) throw new Exception("請提供 fields（參數名稱 → 值）");
            bool createMissing = parameters["createMissing"]?.Value<bool>() ?? true;
            bool useAliases = parameters["useBuiltInAliases"]?.Value<bool>() ?? true;
            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;

            ProjectInfo pi = doc.ProjectInformation;
            var aliases = new Dictionary<string, BuiltInParameter>(StringComparer.OrdinalIgnoreCase)
            {
                { "起造人", BuiltInParameter.CLIENT_NAME },
                { "Owner", BuiltInParameter.CLIENT_NAME },
                { "ClientName", BuiltInParameter.CLIENT_NAME },
                { "申請位置", BuiltInParameter.PROJECT_ADDRESS },
                { "Address", BuiltInParameter.PROJECT_ADDRESS },
            };

            Func<string, Parameter> find = name =>
            {
                if (useAliases && aliases.TryGetValue(name, out var bip)) return pi.get_Parameter(bip);
                return pi.LookupParameter(name);
            };

            var missing = fields.Properties().Select(p => p.Name).Where(nm => find(nm) == null).ToList();
            var results = new List<object>();

            if (dryRun)
            {
                foreach (var p in fields.Properties())
                {
                    var prm = find(p.Name);
                    results.Add(new
                    {
                        Field = p.Name,
                        Parameter = prm?.Definition?.Name,
                        Current = prm == null ? null : (prm.StorageType == StorageType.String ? prm.AsString() : prm.AsValueString()),
                        NewValue = p.Value?.ToString(),
                        Status = prm == null ? (createMissing ? "缺少，將建立 Project Parameter（文字）" : "缺少，不會建立") : (prm.IsReadOnly ? "唯讀，無法寫入" : "將寫入")
                    });
                }
                return new { DryRun = true, Missing = missing, Results = results };
            }

            var created = new List<string>();
            var notCreated = new List<string>();
            using (var trans = TransactionHelper.Begin(doc, "寫入專案資訊"))
            {
                trans.Start();
                if (missing.Count > 0 && createMissing)
                {
                    created = CreateProjectInfoTextParameters(doc, missing, notCreated);
                    doc.Regenerate();
                }
                foreach (var p in fields.Properties())
                {
                    string val = p.Value?.Type == JTokenType.Null ? "" : p.Value?.ToString() ?? "";
                    var prm = find(p.Name);
                    if (prm == null) { results.Add(new { Field = p.Name, Success = false, Status = "參數不存在" + (createMissing ? "（建立失敗）" : "（createMissing=false）") }); continue; }
                    if (prm.IsReadOnly) { results.Add(new { Field = p.Name, Parameter = prm.Definition.Name, Success = false, Status = "唯讀" }); continue; }
                    bool ok;
                    switch (prm.StorageType)
                    {
                        case StorageType.String: ok = prm.Set(val); break;
                        case StorageType.Integer: ok = int.TryParse(val, out int iv) && prm.Set(iv); break;
                        case StorageType.Double: ok = prm.SetValueString(val); break;
                        default: ok = false; break;
                    }
                    results.Add(new { Field = p.Name, Parameter = prm.Definition.Name, Success = ok, Value = val, Status = ok ? "已寫入" : "寫入失敗（型別不符）" });
                }
                trans.Commit();
            }
            return new { CreatedParameters = created, FailedToCreate = notCreated, Results = results };
        }

        /// <summary>
        /// 以暫存共用參數檔建立文字型參數並以 Instance 綁定到 Project Information。
        /// 結束後還原使用者原本的共用參數檔設定並刪除暫存檔。須在 Transaction 內呼叫。
        /// </summary>
        private List<string> CreateProjectInfoTextParameters(Document doc, List<string> names, List<string> failed)
        {
            var created = new List<string>();
            var app = doc.Application;
            string original = app.SharedParametersFilename ?? string.Empty;
            string tmp = Path.Combine(Path.GetTempPath(), $"RevitMCP_ProjectInfo_{Guid.NewGuid():N}.txt");
            try
            {
                File.WriteAllText(tmp,
                    "# This is a Revit shared parameter file.\r\n# Do not edit manually.\r\n*META\tVERSION\tMINVERSION\r\nMETA\t2\t1\r\n" +
                    "*GROUP\tID\tNAME\r\n*PARAM\tGUID\tNAME\tDATATYPE\tDATACATEGORY\tGROUP\tVISIBLE\tDESCRIPTION\tUSERMODIFIABLE\tHIDEWHENNOVALUE\r\n",
                    new UTF8Encoding(false));
                app.SharedParametersFilename = tmp;
                DefinitionFile defFile = app.OpenSharedParameterFile();
                if (defFile == null) throw new Exception("無法開啟暫存共用參數檔");
                DefinitionGroup grp = defFile.Groups.get_Item("RevitMCP_InteriorReview") ?? defFile.Groups.Create("RevitMCP_InteriorReview");

                var cats = new CategorySet();
                cats.Insert(Category.GetCategory(doc, BuiltInCategory.OST_ProjectInformation));
                var binding = app.Create.NewInstanceBinding(cats);

                foreach (var name in names)
                {
                    try
                    {
                        var opt = new ExternalDefinitionCreationOptions(name, SpecTypeId.String.Text) { Visible = true, UserModifiable = true };
                        var def = grp.Definitions.Create(opt);
                        bool ok = false;
#if REVIT2024_OR_GREATER
                        ok = doc.ParameterBindings.Insert(def, binding, GroupTypeId.IdentityData);
#else
                        ok = doc.ParameterBindings.Insert(def, binding, BuiltInParameterGroup.PG_IDENTITY_DATA);
#endif
                        if (ok) created.Add(name); else failed.Add(name);
                    }
                    catch (Exception ex)
                    {
                        failed.Add($"{name}: {ex.Message}");
                    }
                }
            }
            finally
            {
                try { app.SharedParametersFilename = original; } catch { }
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
            return created;
        }

        #endregion
    }
}
