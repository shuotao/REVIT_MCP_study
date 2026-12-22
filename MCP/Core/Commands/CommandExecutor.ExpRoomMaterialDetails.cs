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
    /// <summary>
    /// (實驗性，wave T-C2，#174) get_room_material_details：唯讀逐房逐面材質分解與面積對帳。
    /// 方法：domain/material-inventory-batch-edit.md §4。不開 Transaction（SpatialElementGeometryCalculator 只讀）。
    /// 未經本專案 Revit 實機驗證。
    /// </summary>
    public partial class CommandExecutor
    {
        private sealed class TC2RoomRow
        {
            public long RoomId;
            public string RoomNumber;
            public string RoomName;
            public string Level;
            public string Surface;
            public long MaterialId;
            public string MaterialName;
            public string Source;
            public string Method;
            public double AreaSqFt;
            public int FaceCount;
            public bool Estimated;
        }

        private const string TC2Unassigned = "(未指定材質)";

        private object ExpGetRoomMaterialDetails(JObject parameters)
        {
            Document doc = _uiApp.ActiveUIDocument.Document;
            string scope = (parameters["scope"]?.Value<string>() ?? "all").Trim().ToLowerInvariant();
            int maxRooms = Math.Max(1, parameters["maxRooms"]?.Value<int?>() ?? 100);
            var warnings = new List<string>();

            var validSurfaces = new HashSet<string> { "floor", "wall", "ceiling", "other" };
            HashSet<string> surfaces = null;
            if (parameters["surfaces"] is JArray sArr && sArr.Count > 0)
            {
                surfaces = new HashSet<string>();
                foreach (var s in sArr.Select(x => x.ToString().Trim().ToLowerInvariant()))
                {
                    if (validSurfaces.Contains(s)) surfaces.Add(s);
                    else warnings.Add($"surfaces 中的「{s}」不是 floor/wall/ceiling/other，已忽略");
                }
                if (surfaces.Count == 0) throw new Exception("surfaces 沒有任何有效值（floor / wall / ceiling / other）");
            }

            // 1. 房間範圍
            List<Room> rooms;
            if (parameters["roomIds"] is JArray rArr && rArr.Count > 0)
            {
                rooms = new List<Room>();
                foreach (var t in rArr)
                {
                    long id = t.Value<long>();
                    if (doc.GetElement(new ElementId((IdType)id)) is Room r) rooms.Add(r);
                    else warnings.Add($"Id {id} 不是房間，已略過");
                }
            }
            else if (scope == "selection")
            {
                rooms = _uiApp.ActiveUIDocument.Selection.GetElementIds().Select(id => doc.GetElement(id)).OfType<Room>().ToList();
                if (rooms.Count == 0) throw new Exception("scope=selection 但選取中沒有房間");
            }
            else if (scope == "view")
            {
                View v = doc.ActiveView ?? throw new Exception("沒有作用中視圖");
                rooms = new FilteredElementCollector(doc, v.Id).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>().ToList();
            }
            else if (scope == "all")
            {
                rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>().ToList();
            }
            else throw new Exception("scope 必須是 all、selection 或 view");

            IdType? levelId = parameters["levelId"]?.Value<IdType?>();
            string levelName = parameters["levelName"]?.Value<string>();
            if (levelId.HasValue) rooms = rooms.Where(r => r.LevelId != null && r.LevelId.GetIdValue() == levelId.Value).ToList();
            else if (!string.IsNullOrWhiteSpace(levelName))
            {
                Level lv = FindLevel(doc, levelName, false, out _);
                if (lv == null) throw new Exception($"找不到樓層「{levelName}」");
                rooms = rooms.Where(r => r.LevelId == lv.Id).ToList();
            }

            int unplaced = rooms.Count(r => r.Area <= 0 || r.Location == null);
            rooms = rooms.Where(r => r.Area > 0 && r.Location != null)
                .OrderBy(r => r.Level?.Elevation ?? 0).ThenBy(r => r.Number, StringComparer.OrdinalIgnoreCase).ToList();
            int totalRooms = rooms.Count;
            if (rooms.Count > maxRooms) rooms = rooms.Take(maxRooms).ToList();

            // 2. 精確路徑：共用一個計算器，Finish 邊界
            var opts = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
            var calc = new SpatialElementGeometryCalculator(doc, opts);
            var rawRows = new List<TC2RoomRow>();
            var fallbackRooms = new List<object>();

            foreach (Room room in rooms)
            {
                var roomRows = new List<TC2RoomRow>();
                try
                {
                    TC2ExactRoomRows(doc, room, calc, roomRows, warnings);
                }
                catch (Exception ex)
                {
                    roomRows.Clear();
                    try
                    {
                        TC2FallbackRoomRows(doc, room, opts, roomRows);
                        fallbackRooms.Add(new { RoomId = (long)room.Id.GetIdValue(), room.Number, Name = room.Name, Reason = ex.Message });
                    }
                    catch (Exception ex2)
                    {
                        warnings.Add($"房間 {room.Id.GetIdValue()}「{room.Number}」精確與備援路徑都失敗：{ex.Message} / {ex2.Message}");
                        continue;
                    }
                }
                rawRows.AddRange(roomRows);
            }

            // 3. 彙整：鍵＝（房間、表面、材質 Id、材質名、來源、方法）；面積不先四捨五入
            var detail = rawRows
                .Where(r => surfaces == null || surfaces.Contains(r.Surface))
                .GroupBy(r => new { r.RoomId, r.Surface, r.MaterialId, r.MaterialName, r.Source, r.Method })
                .Select(g =>
                {
                    var f = g.First();
                    return new TC2RoomRow
                    {
                        RoomId = f.RoomId, RoomNumber = f.RoomNumber, RoomName = f.RoomName, Level = f.Level,
                        Surface = f.Surface, MaterialId = f.MaterialId, MaterialName = f.MaterialName, Source = f.Source, Method = f.Method,
                        AreaSqFt = g.Sum(x => x.AreaSqFt), FaceCount = g.Sum(x => x.FaceCount), Estimated = g.Any(x => x.Estimated)
                    };
                }).ToList();

            double totalSqFt = detail.Sum(r => r.AreaSqFt);
            var byRoom = detail.GroupBy(r => new { r.RoomId, r.RoomNumber, r.RoomName, r.Level })
                .Select(g => new
                {
                    g.Key.RoomId, g.Key.RoomNumber, g.Key.RoomName, g.Key.Level,
                    AreaM2 = Math.Round(g.Sum(x => x.AreaSqFt) * TC2SqFtToSqM, 4),
                    EstimatedAreaM2 = Math.Round(g.Where(x => x.Estimated).Sum(x => x.AreaSqFt) * TC2SqFtToSqM, 4),
                    BySurface = g.GroupBy(x => x.Surface).Select(s => new { Surface = s.Key, AreaM2 = Math.Round(s.Sum(x => x.AreaSqFt) * TC2SqFtToSqM, 4) }).ToList()
                }).ToList();
            var byMaterial = detail.GroupBy(r => new { r.MaterialId, r.MaterialName })
                .Select(g => new
                {
                    g.Key.MaterialId, g.Key.MaterialName,
                    AreaM2 = Math.Round(g.Sum(x => x.AreaSqFt) * TC2SqFtToSqM, 4),
                    RoomCount = g.Select(x => x.RoomId).Distinct().Count()
                }).OrderByDescending(x => x.AreaM2).ToList();

            return new
            {
                Success = true,
                ReadOnly = true,
                BoundaryLocation = "Finish",
                RoomsInScope = totalRooms,
                RoomsProcessed = rooms.Count,
                Truncated = totalRooms > rooms.Count,
                UnplacedRoomsSkipped = unplaced,
                TotalAreaM2 = Math.Round(totalSqFt * TC2SqFtToSqM, 4),
                Rows = detail.Select(r => new
                {
                    r.RoomId, r.RoomNumber, r.RoomName, r.Level, r.Surface, r.MaterialId, r.MaterialName, r.Source, r.Method,
                    AreaM2 = Math.Round(r.AreaSqFt * TC2SqFtToSqM, 4), r.FaceCount, r.Estimated
                }).ToList(),
                ByRoom = byRoom,
                ByMaterial = byMaterial,
                FallbackRooms = fallbackRooms,
                Warnings = warnings,
                Note = "明細／房間別／材質別由同一批明細列導出，面積先以未四捨五入值加總再各自四捨五入（m²，4 位）。" +
                       "門窗開口一律未扣除：本工具無法證明開口歸屬（domain §4 保守原則，證據不足不扣）。" +
                       "表面分類依房間實體面的法向量：|nz| < 0.7071（與鉛直夾角 < 45°）為 wall，朝下為 floor，朝上為 ceiling。"
            };
        }

        private void TC2ExactRoomRows(Document doc, Room room, SpatialElementGeometryCalculator calc, List<TC2RoomRow> rows, List<string> warnings)
        {
            SpatialElementGeometryResults results = calc.CalculateSpatialElementGeometry(room);
            Solid solid = results.GetGeometry();
            if (solid == null || solid.Faces.Size == 0) throw new InvalidOperationException("空間幾何計算沒有回傳任何面");
            long roomId = room.Id.GetIdValue();
            string lvName = room.Level?.Name;

            foreach (Face face in solid.Faces)
            {
                double faceArea;
                try { faceArea = face.Area; }
                catch { warnings.Add($"房間 {roomId} 有一個面無法讀取面積，以 0 計"); faceArea = 0; }
                string surface = TC2ClassifyFace(face, out bool normalOk);
                if (!normalOk) warnings.Add($"房間 {roomId} 有一個面無法判定法向量，歸入 other");

                var subRows = new List<TC2RoomRow>();
                bool readFailed = false;
                try
                {
                    foreach (SpatialElementBoundarySubface sub in results.GetBoundaryFaceInfo(face))
                    {
                        double a = 0;
                        try { a = sub.GetSubface()?.Area ?? 0; } catch { }
                        long matId = -1;
                        string matName = TC2Unassigned;
                        string source = "BoundaryFace";
                        try
                        {
                            Face bf = sub.GetBoundingElementFace();
                            ElementId mid = bf?.MaterialElementId;
                            if (mid != null && mid != ElementId.InvalidElementId && doc.GetElement(mid) is Material mat)
                            {
                                matId = mid.GetIdValue();
                                matName = mat.Name;
                            }
                            else
                            {
                                LinkElementId lid = sub.SpatialBoundaryElement;
                                if (lid != null && lid.LinkInstanceId != ElementId.InvalidElementId) source = "LinkedElement";
                            }
                        }
                        catch { source = "BoundaryFaceUnreadable"; }
                        subRows.Add(TC2Row(room, roomId, lvName, surface, matId, matName, source, "Exact_SpatialGeometry", a, false));
                    }
                }
                catch
                {
                    readFailed = true;
                }

                if (readFailed)
                {
                    // 單一面讀取失敗：面面積可讀就整面保留為估算的未知列，不可靜默丟面積
                    rows.Add(TC2Row(room, roomId, lvName, surface, -1, TC2Unassigned, "FaceReadFailed", "Exact_SpatialGeometry", faceArea, true));
                    warnings.Add($"房間 {roomId} 有一個面的子面讀取失敗，整面 {Math.Round(faceArea * TC2SqFtToSqM, 4)} m² 列為估算的未知材質");
                    continue;
                }

                double sum = subRows.Sum(r => r.AreaSqFt);
                double tol = Math.Max(1e-7, 1e-6 * faceArea);
                if (sum > faceArea + tol && sum > 0)
                {
                    // API 子面總和大於面積：按比例縮小（不可只調最後一筆）並標估算
                    double k = faceArea / sum;
                    foreach (var r in subRows) { r.AreaSqFt *= k; r.Estimated = true; }
                    warnings.Add($"房間 {roomId} 有一個 {surface} 面的子面總和大於面面積，已按比例縮小（×{Math.Round(k, 6)}）");
                }
                else if (sum < faceArea - tol)
                {
                    subRows.Add(TC2Row(room, roomId, lvName, surface, -1, TC2Unassigned, "Estimated_Residual", "Exact_SpatialGeometry", faceArea - sum, true));
                }
                rows.AddRange(subRows);
            }
        }

        private static TC2RoomRow TC2Row(Room room, long roomId, string level, string surface, long matId, string matName, string source, string method, double areaSqFt, bool estimated)
        {
            return new TC2RoomRow
            {
                RoomId = roomId, RoomNumber = room.Number, RoomName = room.Name, Level = level, Surface = surface,
                MaterialId = matId, MaterialName = matName, Source = source, Method = method,
                AreaSqFt = areaSqFt, FaceCount = 1, Estimated = estimated
            };
        }

        private static string TC2ClassifyFace(Face face, out bool ok)
        {
            ok = true;
            try
            {
                XYZ n;
                if (face is PlanarFace pf) n = pf.FaceNormal;
                else
                {
                    BoundingBoxUV bb = face.GetBoundingBox();
                    n = face.ComputeNormal(new UV((bb.Min.U + bb.Max.U) / 2, (bb.Min.V + bb.Max.V) / 2));
                }
                if (n == null || n.GetLength() < 1e-9) { ok = false; return "other"; }
                double nz = n.Normalize().Z;
                if (Math.Abs(nz) < 0.7071) return "wall";
                return nz < 0 ? "floor" : "ceiling";
            }
            catch { ok = false; return "other"; }
        }

        /// <summary>
        /// 備援：邊界線段長 × 房間高度估牆面；地坪與天花以房間面積估。全部 estimated=true。
        /// 牆面材質只在邊界元素恰有一種非油漆材質時採用，否則列為未指定材質。
        /// </summary>
        private static void TC2FallbackRoomRows(Document doc, Room room, SpatialElementBoundaryOptions opts, List<TC2RoomRow> rows)
        {
            const string method = "Fallback_BoundarySegments";
            long roomId = room.Id.GetIdValue();
            string lvName = room.Level?.Name;
            double height = room.UnboundedHeight;
            var loops = room.GetBoundarySegments(opts);
            if (loops == null || loops.Count == 0) throw new InvalidOperationException("房間沒有邊界線段");
            foreach (var loop in loops)
            {
                foreach (BoundarySegment seg in loop)
                {
                    double len = seg.GetCurve()?.Length ?? 0;
                    long matId = -1;
                    string matName = TC2Unassigned;
                    Element el = seg.ElementId != null && seg.ElementId != ElementId.InvalidElementId ? doc.GetElement(seg.ElementId) : null;
                    if (el != null)
                    {
                        try
                        {
                            var mids = el.GetMaterialIds(false);
                            if (mids.Count == 1 && doc.GetElement(mids.First()) is Material m) { matId = m.Id.GetIdValue(); matName = m.Name; }
                        }
                        catch { }
                    }
                    rows.Add(TC2Row(room, roomId, lvName, "wall", matId, matName, "BoundarySegment", method, len * height, true));
                }
            }
            rows.Add(TC2Row(room, roomId, lvName, "floor", -1, TC2Unassigned, "RoomArea", method, room.Area, true));
            rows.Add(TC2Row(room, roomId, lvName, "ceiling", -1, TC2Unassigned, "RoomArea", method, room.Area, true));
        }
    }
}
