using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace RevitMCP.Core.PlanData
{
    /// <summary>
    /// 把 plan_data.json 檢查並正規化成 <see cref="PreparedPlan"/>，在碰 Revit API 之前做完。
    /// 純 C#：不參考 RevitAPI，測試在 tests/RevitMCP.Tests.PlanData。方法見 domain/pdf-plan-to-model.md。
    /// </summary>
    public static class PlanDataPrepare
    {
        public const double DefaultHeightMm = 3200;
        public const double DefaultSnapMm = 15;
        public const double DefaultMinWallMm = 50;

        private static readonly string[] TypeMapKeys = { "walls", "doors", "windows", "columns", "floors" };

        public static PreparedPlan Prepare(JObject raw)
        {
            if (raw == null) throw new PlanDataException(new[] { "JSON 根節點必須是物件。" });

            var errors = new List<string>();
            var plan = new PreparedPlan();

            CheckUnits(raw["units"], errors);
            plan.Level = Text(raw["level"]);
            plan.LevelElevationMm = OptionalNumber(raw["level_elevation_mm"], "level_elevation_mm", errors);
            double? height = OptionalNumber(raw["height_mm"], "height_mm", errors);
            plan.HeightDefaulted = height == null;
            plan.HeightMm = height ?? DefaultHeightMm;
            plan.SnapMm = NonNegative(raw["snap_mm"], "snap_mm", DefaultSnapMm, errors);
            plan.MinWallMm = NonNegative(raw["min_wall_mm"], "min_wall_mm", DefaultMinWallMm, errors);
            plan.SkipInferred = raw["skip_inferred"]?.Type == JTokenType.Boolean && raw["skip_inferred"].Value<bool>();
            plan.TypeMap = ParseTypeMap(raw["type_map"], errors);
            plan.Conflicts = TextList(raw["conflicts"]);
            plan.Notes = TextList(raw["notes"]);

            plan.Grids = Items(raw["grids"], "grids", errors, ParseGrid);
            plan.Columns = Items(raw["columns"], "columns", errors, ParseColumn);
            plan.Walls = Items(raw["walls"], "walls", errors, ParseWall);
            plan.Openings = Items(raw["openings"], "openings", errors, ParseOpening);
            plan.Rooms = Items(raw["rooms"], "rooms", errors, ParseRoom);
            plan.Floors = Items(raw["floors"], "floors", errors, ParseFloor);

            Unique(plan.Walls.Select(w => w.Id), "牆", errors);
            Unique(plan.Openings.Select(o => o.Id), "門窗", errors);
            Unique(plan.Rooms.Select(r => r.Id), "房間", errors);
            Unique(plan.Columns.Select(c => c.Id), "柱", errors);
            Unique(plan.Floors.Select(f => f.Id), "樓板", errors);
            if (errors.Count > 0) throw new PlanDataException(errors);

            AssignIds(plan.Grids, g => g.Id, (g, id) => g.Id = id, "G");
            AssignIds(plan.Columns, c => c.Id, (c, id) => c.Id = id, "C");
            AssignIds(plan.Walls, w => w.Id, (w, id) => w.Id = id, "W");
            AssignIds(plan.Openings, o => o.Id, (o, id) => o.Id = id, "O");
            AssignIds(plan.Rooms, r => r.Id, (r, id) => r.Id = id, "R");
            AssignIds(plan.Floors, f => f.Id, (f, id) => f.Id = id, "F");

            if (plan.SkipInferred) DropInferred(plan);

            // 先丟短牆再收點：幾 mm 長的碎牆若先參與收點，會把真正的角點拖離原位。
            DropShortWalls(plan, "");
            SnapWallEnds(plan);
            SnapTJunctions(plan);
            DropShortWalls(plan, "收點後");
            SnapColumns(plan);
            PrepareFloors(plan);
            BindOpenings(plan);
            DropBadGrids(plan);

            if (plan.Walls.Count == 0 && plan.Columns.Count == 0 && plan.Grids.Count == 0 && plan.Floors.Count == 0)
                throw new PlanDataException(new[] { "沒有可建立的牆、柱、軸網或樓板。" });
            if (plan.Rooms.Count > 0 && plan.Walls.Count == 0)
                throw new PlanDataException(new[] { "只有房間、沒有牆。房間要放在封閉的牆內。" });
            return plan;
        }

        /// <summary>建模前要給使用者看的清單：預設值、收點、略過、衝突、推測、放置說明、備註。</summary>
        public static List<string> Risks(PreparedPlan plan)
        {
            var lines = new List<string>();
            if (plan.HeightDefaulted)
                lines.Add(string.Format(CultureInfo.InvariantCulture, "JSON 沒有 height_mm，牆高暫用 {0:0} mm。", DefaultHeightMm));
            if (plan.SnapMoved)
                lines.Add(string.Format(CultureInfo.InvariantCulture, "已把相距 {0:0.##} mm 以內的端點收成同一點，讓轉角閉合。", plan.SnapMm));
            foreach (var t in plan.TJunctions)
                lines.Add("T 形接頭：" + t);
            foreach (var d in plan.Dropped)
                lines.Add($"略過 {d.Kind} {d.Id}：{d.Reason}");
            foreach (var c in plan.Conflicts)
                lines.Add("尺寸衝突：" + c);
            AddInferred(lines, "牆", plan.Walls.Select(x => (x.Id, x.Inferred, x.Note)));
            AddInferred(lines, "門窗", plan.Openings.Select(x => (x.Id, x.Inferred, x.Note)));
            AddInferred(lines, "柱", plan.Columns.Select(x => (x.Id, x.Inferred, x.Note)));
            AddInferred(lines, "房間", plan.Rooms.Select(x => (x.Id, x.Inferred, x.Note)));
            AddInferred(lines, "樓板", plan.Floors.Select(x => (x.Id, x.Inferred, x.Note)));
            AddInferred(lines, "軸網", plan.Grids.Select(x => (x.Id, x.Inferred, x.Note)));
            foreach (var n in plan.Notes)
                lines.Add("備註：" + n);
            foreach (var o in plan.Openings)
            {
                if (o.PlacementNote.Length > 0) lines.Add($"門窗 {o.Id}：{o.PlacementNote}");
                // 窗台高平面圖通常看不到；不補預設值，讓人去看立面或門窗表決定。
                if (o.Category == "Windows" && o.SillHeightMm == null)
                    lines.Add($"窗 {o.Id}：沒有 sill_height_mm，程式不設窗台高，實際高度由 Revit 放置決定（尚未實測，可能是 0），建完要讀回確認。");
            }
            return lines;
        }

        /// <summary>
        /// 開口綁到宿主牆：宿主不在 → 略過；中心距超出牆段 300 mm 以上 → 略過；
        /// 超出一點點 → 收回牆段內（兩端各留 30 mm）並記下；開口寬可能超出牆段 → 只記下。
        /// </summary>
        private static void BindOpenings(PreparedPlan plan)
        {
            const double Tolerance = 300;
            const double Margin = 30;
            var walls = new Dictionary<string, PlanWall>(StringComparer.Ordinal);
            foreach (var w in plan.Walls) walls[w.Id] = w;

            var kept = new List<PlanOpening>();
            foreach (var o in plan.Openings)
            {
                if (!walls.TryGetValue(o.HostWall, out PlanWall host))
                {
                    Drop(plan, "openings", o.Id, $"找不到宿主牆 {o.HostWall}");
                    continue;
                }
                double length = Distance(host.P1, host.P2);
                if (length <= Margin * 2)
                {
                    Drop(plan, "openings", o.Id, $"宿主牆 {host.Id} 太短，放不下開口");
                    continue;
                }
                double offset = o.OffsetFromP1Mm;
                if (offset < -Tolerance || offset > length + Tolerance)
                {
                    Drop(plan, "openings", o.Id, string.Format(CultureInfo.InvariantCulture,
                        "中心距起點 {0:0} mm，牆長只有 {1:0} mm", offset, length));
                    continue;
                }
                double clamped = Math.Min(Math.Max(offset, Margin), length - Margin);
                var notes = new List<string>();
                if (Math.Abs(clamped - offset) > 0.5)
                {
                    notes.Add(string.Format(CultureInfo.InvariantCulture, "中心距由 {0:0} mm 收到牆段內的 {1:0} mm", offset, clamped));
                    o.OffsetFromP1Mm = clamped;
                }
                double width = o.WidthMm ?? 0;
                if (width > 0 && (clamped - width / 2 < 0 || clamped + width / 2 > length))
                    notes.Add(string.Format(CultureInfo.InvariantCulture, "開口寬 {0:0} mm，可能超出牆段", width));
                o.PlacementNote = string.Join("；", notes);
                kept.Add(o);
            }
            plan.Openings = kept;
        }

        private static void Drop(PreparedPlan plan, string kind, string id, string reason)
            => plan.Dropped.Add(new PlanDropped { Kind = kind, Id = id, Reason = reason });

        private static void AddInferred(List<string> lines, string label, IEnumerable<(string Id, bool Inferred, string Note)> items)
        {
            foreach (var item in items)
                if (item.Inferred)
                    lines.Add($"推測{label} {item.Id}：{(item.Note.Length > 0 ? item.Note : "未寫依據")}");
        }

        private static void Unique(IEnumerable<string> ids, string label, List<string> errors)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in ids)
            {
                if (id.Length == 0) continue;
                if (!seen.Add(id)) errors.Add($"重複的{label} id：{id}");
            }
        }

        private static void AssignIds<T>(List<T> items, Func<T, string> get, Action<T, string> set, string prefix)
        {
            var used = new HashSet<string>(items.Select(get).Where(id => id.Length > 0), StringComparer.Ordinal);
            int serial = 1;
            foreach (var item in items)
            {
                if (get(item).Length > 0) continue;
                string candidate;
                do candidate = prefix + (serial++).ToString(CultureInfo.InvariantCulture);
                while (used.Contains(candidate));
                used.Add(candidate);
                set(item, candidate);
            }
        }

        private static void DropInferred(PreparedPlan plan)
        {
            string Reason(string note) => note.Length > 0 ? "標了 inferred，依 skip_inferred 略過（" + note + "）" : "標了 inferred，依 skip_inferred 略過";
            plan.Walls = Keep(plan, plan.Walls, "walls", w => w.Inferred, w => w.Id, w => Reason(w.Note));
            plan.Openings = Keep(plan, plan.Openings, "openings", o => o.Inferred, o => o.Id, o => Reason(o.Note));
            plan.Columns = Keep(plan, plan.Columns, "columns", c => c.Inferred, c => c.Id, c => Reason(c.Note));
            plan.Rooms = Keep(plan, plan.Rooms, "rooms", r => r.Inferred, r => r.Id, r => Reason(r.Note));
            plan.Floors = Keep(plan, plan.Floors, "floors", f => f.Inferred, f => f.Id, f => Reason(f.Note));
            plan.Grids = Keep(plan, plan.Grids, "grids", g => g.Inferred, g => g.Id, g => Reason(g.Note));
        }

        private static List<T> Keep<T>(PreparedPlan plan, List<T> items, string kind, Func<T, bool> drop, Func<T, string> id, Func<T, string> reason)
        {
            var kept = new List<T>();
            foreach (var item in items)
            {
                if (drop(item)) Drop(plan, kind, id(item), reason(item));
                else kept.Add(item);
            }
            return kept;
        }

        private static List<double[]> WallEnds(PreparedPlan plan)
        {
            var ends = new List<double[]>();
            foreach (var w in plan.Walls)
            {
                ends.Add(w.P1);
                ends.Add(w.P2);
            }
            return ends;
        }

        /// <summary>點在 snap_mm 內有牆端點就移過去（取最近的一個）。</summary>
        private static double[] MoveNear(PreparedPlan plan, double[] point, List<double[]> targets)
        {
            if (plan.SnapMm <= 0 || targets.Count == 0) return point;
            double[] best = null;
            double bestDistance = plan.SnapMm;
            foreach (var t in targets)
            {
                double d = Distance(point, t);
                if (d <= bestDistance)
                {
                    best = t;
                    bestDistance = d;
                }
            }
            if (best == null || bestDistance <= 0.1) return point;
            plan.SnapMoved = true;
            return new[] { best[0], best[1] };
        }

        private static void SnapColumns(PreparedPlan plan)
        {
            var ends = WallEnds(plan);
            foreach (var c in plan.Columns) c.Center = MoveNear(plan, c.Center, ends);
        }

        /// <summary>樓板角點收到牆端、去掉相鄰重複點與重複的收尾點、少於 3 點就略過、統一成逆時針。</summary>
        private static void PrepareFloors(PreparedPlan plan)
        {
            var ends = WallEnds(plan);
            var kept = new List<PlanFloor>();
            foreach (var floor in plan.Floors)
            {
                var ring = new List<double[]>();
                foreach (var raw in floor.Boundary)
                {
                    var p = MoveNear(plan, raw, ends);
                    if (ring.Count == 0 || Distance(ring[ring.Count - 1], p) > 1.0) ring.Add(p);
                }
                if (ring.Count >= 2 && Distance(ring[0], ring[ring.Count - 1]) <= 1.0) ring.RemoveAt(ring.Count - 1);
                if (ring.Count < 3)
                {
                    Drop(plan, "floors", floor.Id, "邊界少於 3 個有效點");
                    continue;
                }
                if (SignedArea(ring) < 0) ring.Reverse();
                floor.Boundary = ring;
                kept.Add(floor);
            }
            plan.Floors = kept;
        }

        private static double SignedArea(List<double[]> ring)
        {
            double area = 0;
            for (int i = 0; i < ring.Count; i++)
            {
                var a = ring[i];
                var b = ring[(i + 1) % ring.Count];
                area += a[0] * b[1] - b[0] * a[1];
            }
            return area / 2;
        }

        private static void DropBadGrids(PreparedPlan plan)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var kept = new List<PlanGrid>();
            foreach (var g in plan.Grids)
            {
                if (g.Name.Length > 0 && seen.Contains(g.Name))
                {
                    Drop(plan, "grids", g.Id, $"軸號 {g.Name} 在 JSON 裡重複");
                    continue;
                }
                if (Distance(g.P1, g.P2) < 100)
                {
                    Drop(plan, "grids", g.Id, "軸線短於 100 mm");
                    continue;
                }
                if (g.Name.Length > 0) seen.Add(g.Name);
                kept.Add(g);
            }
            plan.Grids = kept;
        }

        // ---------- 正規化 ----------

        private static void DropShortWalls(PreparedPlan plan, string stage)
        {
            var kept = new List<PlanWall>();
            foreach (var wall in plan.Walls)
            {
                double length = Distance(wall.P1, wall.P2);
                if (length < plan.MinWallMm)
                {
                    plan.Dropped.Add(new PlanDropped
                    {
                        Kind = "walls",
                        Id = wall.Id,
                        Reason = string.Format(CultureInfo.InvariantCulture, "{0}長度 {1:0} mm，短於 min_wall_mm（{2:0.##}）", stage, length, plan.MinWallMm),
                    });
                }
                else
                {
                    kept.Add(wall);
                }
            }
            plan.Walls = kept;
        }

        /// <summary>
        /// 相距 snap_mm 以內的牆端點收成一群（可傳遞：A 近 B、B 近 C 就三點同群），整群移到平均位置。
        /// </summary>
        private static void SnapWallEnds(PreparedPlan plan)
        {
            if (plan.SnapMm <= 0 || plan.Walls.Count == 0) return;
            var points = new List<double[]>();
            foreach (var wall in plan.Walls)
            {
                points.Add(wall.P1);
                points.Add(wall.P2);
            }

            int[] parent = Enumerable.Range(0, points.Count).ToArray();
            int Find(int i)
            {
                while (parent[i] != i)
                {
                    parent[i] = parent[parent[i]];
                    i = parent[i];
                }
                return i;
            }

            for (int i = 0; i < points.Count; i++)
            for (int j = i + 1; j < points.Count; j++)
            {
                if (Distance(points[i], points[j]) <= plan.SnapMm)
                {
                    int a = Find(i), b = Find(j);
                    if (a != b) parent[b] = a;
                }
            }

            var snapped = new double[points.Count][];
            foreach (var group in Enumerable.Range(0, points.Count).GroupBy(Find))
            {
                double x = group.Average(i => points[i][0]);
                double y = group.Average(i => points[i][1]);
                foreach (int i in group)
                {
                    snapped[i] = new[] { x, y };
                    if (Distance(points[i], snapped[i]) > 0.1) plan.SnapMoved = true;
                }
            }

            for (int w = 0; w < plan.Walls.Count; w++)
            {
                plan.Walls[w].P1 = snapped[2 * w];
                plan.Walls[w].P2 = snapped[2 * w + 1];
            }
        }

        /// <summary>
        /// 收完端點後，還「孤單」的牆端點（沒和別道牆端點重合）若離另一道牆中心線的中段
        /// 不超過 snap_mm，就投影到那條中心線上——隔間牆頂到外牆中段的 T 形接頭。
        /// 宿主牆不動，只動孤單的那一端。
        /// </summary>
        private static void SnapTJunctions(PreparedPlan plan)
        {
            if (plan.SnapMm <= 0 || plan.Walls.Count < 2) return;
            foreach (var wall in plan.Walls)
            {
                foreach (bool start in new[] { true, false })
                {
                    double[] end = start ? wall.P1 : wall.P2;
                    if (SharesEndpoint(plan.Walls, wall, end)) continue;

                    PlanWall bestHost = null;
                    double[] bestPoint = null;
                    double bestDistance = double.MaxValue;
                    foreach (var host in plan.Walls)
                    {
                        if (ReferenceEquals(host, wall)) continue;
                        double[] foot = ProjectInside(end, host.P1, host.P2);
                        if (foot == null) continue;
                        double d = Distance(end, foot);
                        if (d <= plan.SnapMm && d < bestDistance)
                        {
                            bestHost = host;
                            bestPoint = foot;
                            bestDistance = d;
                        }
                    }
                    if (bestHost == null || bestDistance <= 0.1) continue;

                    plan.TJunctions.Add(string.Format(CultureInfo.InvariantCulture,
                        "牆 {0} 的端點 ({1:0.#}, {2:0.#}) 收到牆 {3} 的中心線上 ({4:0.#}, {5:0.#})，相差 {6:0.#} mm",
                        wall.Id, end[0], end[1], bestHost.Id, bestPoint[0], bestPoint[1], bestDistance));
                    if (start) wall.P1 = bestPoint;
                    else wall.P2 = bestPoint;
                    plan.SnapMoved = true;
                }
            }
        }

        private static bool SharesEndpoint(List<PlanWall> walls, PlanWall self, double[] point)
        {
            foreach (var other in walls)
            {
                if (ReferenceEquals(other, self)) continue;
                if (Distance(other.P1, point) <= 0.1 || Distance(other.P2, point) <= 0.1) return true;
            }
            return false;
        }

        /// <summary>point 在線段 a-b 上的垂足；垂足落在兩端點（含端點）以外就回 null。</summary>
        private static double[] ProjectInside(double[] point, double[] a, double[] b)
        {
            double dx = b[0] - a[0], dy = b[1] - a[1];
            double len2 = dx * dx + dy * dy;
            if (len2 < 1e-9) return null;
            double t = ((point[0] - a[0]) * dx + (point[1] - a[1]) * dy) / len2;
            if (t <= 0 || t >= 1) return null;
            return new[] { a[0] + t * dx, a[1] + t * dy };
        }

        private static double Distance(double[] a, double[] b)
        {
            double dx = a[0] - b[0], dy = a[1] - b[1];
            return Math.Sqrt(dx * dx + dy * dy);
        }

        // ---------- 解析 ----------

        private static void CheckUnits(JToken token, List<string> errors)
        {
            string text = Text(token).ToLowerInvariant().Replace(" ", "");
            if (text == "mm" || text == "millimeter" || text == "millimetre" || text == "毫米" || text == "公厘") return;
            errors.Add("必須寫 \"units\": \"mm\"。不接受公尺或英吋。");
        }

        private static List<T> Items<T>(JToken token, string label, List<string> errors, Func<JObject, string, List<string>, T> parse)
        {
            var list = new List<T>();
            if (token == null || token.Type == JTokenType.Null) return list;
            if (!(token is JArray array))
            {
                errors.Add($"{label} 必須是陣列。");
                return list;
            }
            for (int i = 0; i < array.Count; i++)
            {
                if (array[i] is JObject obj) list.Add(parse(obj, $"{label}[{i}]", errors));
                else errors.Add($"{label}[{i}] 必須是物件。");
            }
            return list;
        }

        private static PlanGrid ParseGrid(JObject o, string at, List<string> errors) => new PlanGrid
        {
            Id = Text(o["id"]),
            Name = Text(o["name"]),
            P1 = Point(o["p1"], at + ".p1", errors),
            P2 = Point(o["p2"], at + ".p2", errors),
            Inferred = Flag(o["inferred"]),
            Note = Text(o["note"]),
        };

        private static PlanColumn ParseColumn(JObject o, string at, List<string> errors) => new PlanColumn
        {
            Id = Text(o["id"]),
            Type = Text(o["type"]),
            Kind = ColumnKind(o["kind"]),
            Center = Point(o["center"], at + ".center", errors),
            WidthMm = OptionalNumber(o["width_mm"], at + ".width_mm", errors),
            DepthMm = OptionalNumber(o["depth_mm"], at + ".depth_mm", errors),
            RotationDeg = OptionalNumber(o["rotation_deg"], at + ".rotation_deg", errors) ?? 0,
            TopLevel = Text(o["top_level"]),
            HeightMm = OptionalNumber(o["height_mm"], at + ".height_mm", errors),
            Inferred = Flag(o["inferred"]),
            Note = Text(o["note"]),
        };

        private static PlanWall ParseWall(JObject o, string at, List<string> errors) => new PlanWall
        {
            Id = Text(o["id"]),
            Type = Text(o["type"]),
            ThicknessMm = OptionalNumber(o["thickness_mm"], at + ".thickness_mm", errors),
            P1 = Point(o["p1"], at + ".p1", errors),
            P2 = Point(o["p2"], at + ".p2", errors),
            BaseOffsetMm = OptionalNumber(o["base_offset_mm"], at + ".base_offset_mm", errors) ?? 0,
            HeightMm = OptionalNumber(o["height_mm"], at + ".height_mm", errors),
            Flip = Flag(o["flip"]),
            Structural = Flag(o["structural"]),
            Inferred = Flag(o["inferred"]),
            Note = Text(o["note"]),
        };

        private static PlanOpening ParseOpening(JObject o, string at, List<string> errors)
        {
            string category = Text(o["category"]).ToLowerInvariant();
            string normalized;
            if (category == "door" || category == "doors" || category == "門") normalized = "Doors";
            else if (category == "window" || category == "windows" || category == "窗") normalized = "Windows";
            else
            {
                errors.Add($"{at}.category 必須是 Doors 或 Windows。");
                normalized = "Doors";
            }

            double? offset = OptionalNumber(o["offset_from_p1_mm"], at + ".offset_from_p1_mm", errors);
            if (offset == null) errors.Add($"{at} 缺少 offset_from_p1_mm。");
            string host = Text(o["host_wall"]);
            if (host.Length == 0) errors.Add($"{at} 缺少 host_wall。");

            return new PlanOpening
            {
                Id = Text(o["id"]),
                HostWall = host,
                Category = normalized,
                Type = Text(o["type"]),
                OffsetFromP1Mm = offset ?? 0,
                WidthMm = OptionalNumber(o["width_mm"], at + ".width_mm", errors),
                HeightMm = OptionalNumber(o["height_mm"], at + ".height_mm", errors),
                SillHeightMm = OptionalNumber(o["sill_height_mm"], at + ".sill_height_mm", errors),
                FacingFlip = Flag(o["facing_flip"]),
                HandFlip = Flag(o["hand_flip"]),
                Inferred = Flag(o["inferred"]),
                Note = Text(o["note"]),
            };
        }

        private static PlanRoom ParseRoom(JObject o, string at, List<string> errors)
        {
            string name = Text(o["name"]);
            if (name.Length == 0) errors.Add($"{at} 缺少 name。");
            return new PlanRoom
            {
                Id = Text(o["id"]),
                Name = name,
                Number = Text(o["number"]),
                Center = Point(o["center"], at + ".center", errors),
                AreaM2 = OptionalNumber(o["area_m2"], at + ".area_m2", errors),
                Inferred = Flag(o["inferred"]),
                Note = Text(o["note"]),
            };
        }

        private static PlanFloor ParseFloor(JObject o, string at, List<string> errors)
        {
            var floor = new PlanFloor
            {
                Id = Text(o["id"]),
                Type = Text(o["type"]),
                ThicknessMm = OptionalNumber(o["thickness_mm"], at + ".thickness_mm", errors),
                Inferred = Flag(o["inferred"]),
                Note = Text(o["note"]),
            };
            if (o["boundary"] is JArray ring)
            {
                for (int i = 0; i < ring.Count; i++)
                    floor.Boundary.Add(Point(ring[i], $"{at}.boundary[{i}]", errors));
            }
            else
            {
                errors.Add($"{at}.boundary 必須是點陣列。");
            }
            return floor;
        }

        private static Dictionary<string, Dictionary<string, string>> ParseTypeMap(JToken token, List<string> errors)
        {
            var map = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            foreach (string key in TypeMapKeys) map[key] = new Dictionary<string, string>(StringComparer.Ordinal);
            if (token == null || token.Type == JTokenType.Null) return map;
            if (!(token is JObject obj))
            {
                errors.Add("type_map 必須是物件。");
                return map;
            }
            foreach (string key in TypeMapKeys)
            {
                JToken entry = obj[key];
                if (entry == null || entry.Type == JTokenType.Null) continue;
                if (!(entry is JObject pairs))
                {
                    errors.Add($"type_map.{key} 必須是物件。");
                    continue;
                }
                foreach (var p in pairs.Properties())
                    map[key][p.Name.Trim()] = Text(p.Value);
            }
            return map;
        }

        private static string ColumnKind(JToken token)
        {
            string text = Text(token).ToLowerInvariant();
            if (text == "architectural" || text == "architecture" || text == "建築" || text == "建築柱") return "architectural";
            return "structural";
        }

        // ---------- 基本型別 ----------

        private static double[] Point(JToken token, string at, List<string> errors)
        {
            if (token is JArray a && a.Count >= 2)
            {
                double? x = Finite(a[0], at + ".x", errors);
                double? y = Finite(a[1], at + ".y", errors);
                if (x != null && y != null) return new[] { x.Value, y.Value };
                return new[] { 0.0, 0.0 };
            }
            errors.Add($"{at} 必須是 [x, y]，單位 mm。");
            return new[] { 0.0, 0.0 };
        }

        private static double? Finite(JToken token, string at, List<string> errors)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean)
            {
                errors.Add($"{at} 不是數字。");
                return null;
            }
            double value;
            if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
            {
                value = token.Value<double>();
            }
            else if (!double.TryParse(token.ToString().Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                errors.Add($"{at} 不是數字。");
                return null;
            }
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                errors.Add($"{at} 不是有限數字。");
                return null;
            }
            return value;
        }

        private static double? OptionalNumber(JToken token, string at, List<string> errors)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            if (token.Type == JTokenType.String && token.ToString().Trim().Length == 0) return null;
            return Finite(token, at, errors);
        }

        private static double NonNegative(JToken token, string at, double fallback, List<string> errors)
        {
            double? value = OptionalNumber(token, at, errors);
            if (value == null) return fallback;
            if (value.Value < 0)
            {
                errors.Add($"{at} 不可為負。");
                return fallback;
            }
            return value.Value;
        }

        private static bool Flag(JToken token) => token != null && token.Type == JTokenType.Boolean && token.Value<bool>();

        private static string Text(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Boolean) return "";
            if (token.Type == JTokenType.Float)
            {
                double d = token.Value<double>();
                if (d == Math.Floor(d) && Math.Abs(d) < 1e15) return ((long)d).ToString(CultureInfo.InvariantCulture);
            }
            return token.ToString().Trim();
        }

        private static List<string> TextList(JToken token)
        {
            var list = new List<string>();
            if (token == null || token.Type == JTokenType.Null) return list;
            if (token is JArray a)
            {
                foreach (var item in a)
                {
                    string t = Text(item);
                    if (t.Length > 0) list.Add(t);
                }
                return list;
            }
            string single = Text(token);
            if (single.Length > 0) list.Add(single);
            return list;
        }
    }
}
