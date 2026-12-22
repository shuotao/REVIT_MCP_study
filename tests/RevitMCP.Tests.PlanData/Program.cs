using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using RevitMCP.Core.PlanData;
using RevitMCP.Tests;

namespace RevitMCP.Tests.PlanData
{
    /// <summary>
    /// Exercises the pure normalisation behind preview_plan_data / create_floor_from_plan_data:
    /// unit gate, id assignment, short-wall removal, endpoint snapping, T-junction snapping,
    /// opening-to-host binding and clamping, floor ring cleanup and orientation, grid de-dup,
    /// skip_inferred, window sill heights and the risk lines shown before anything is built.
    ///
    /// What needs a live model is NOT covered: type resolution against the project, the
    /// TransactionGroup / per-element rollback, sill-height read-back, room tags. Those are
    /// checked by hand in Revit (see domain/pdf-plan-to-model.md, "Verification status").
    ///
    /// Expected values are hand-worked literals from the plan geometry, never recomputed the
    /// way the code computes them. Exit code 0 = every check passed.
    /// </summary>
    internal static class Program
    {
        private static int _failures;
        private static int _checks;

        private static int Main()
        {
            if (!RevitAssemblies.TryInstallResolver()) return 2;
            try
            {
                return Run();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[harness] FATAL {ex.GetType().FullName}: {ex.Message}");
                if (ex.InnerException != null)
                    Console.WriteLine($"[harness]   inner {ex.InnerException.GetType().FullName}: {ex.InnerException.Message}");
                return 2;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Run()
        {
            Console.WriteLine($"[harness] target: {typeof(PlanDataPrepare).Assembly.Location}");
            Console.WriteLine();

            UnitChecks();
            WallChecks();
            SnapChecks();
            TJunctionChecks();
            OpeningChecks();
            FloorColumnGridChecks();
            InferredAndNotesChecks();
            SampleFileChecks();

            Console.WriteLine();
            Console.WriteLine($"[harness] {_checks - _failures}/{_checks} passed");
            return _failures == 0 ? 0 : 1;
        }

        // ---------- slices ----------

        private static void UnitChecks()
        {
            Console.WriteLine("units");
            var errors = ErrorsOf(new JObject { ["units"] = "m", ["walls"] = Walls(Wall("W1", 0, 0, 1000, 0)) });
            Check("metres are refused", true, errors.Any(e => e.Contains("units")));

            var ok = PlanDataPrepare.Prepare(new JObject { ["units"] = "公厘", ["walls"] = Walls(Wall("W1", 0, 0, 1000, 0)) });
            Check("公厘 is accepted as mm", 1, ok.Walls.Count);

            errors = ErrorsOf(new JObject { ["walls"] = Walls(Wall("W1", 0, 0, 1000, 0)) });
            Check("missing units is refused", true, errors.Any(e => e.Contains("units")));
        }

        private static void WallChecks()
        {
            Console.WriteLine("walls");
            var plan = PlanDataPrepare.Prepare(Plan(Walls(
                Wall("W1", 0, 0, 20600, 0),
                Wall("W2", 20600, 0, 20600, 8600),
                Wall("W3", 20600, 8600, 0, 8600),
                Wall("W4", 0, 8600, 0, 0))));
            Check("four walls kept", 4, plan.Walls.Count);
            Check("ids kept in order", "W1,W2,W3,W4", string.Join(",", plan.Walls.Select(w => w.Id)));
            Check("W2 end point", "20600,8600", Pt(plan.Walls[1].P2));
            Check("no height given -> 3200", 3200.0, plan.HeightMm);
            Check("default height is reported", true, PlanDataPrepare.Risks(plan).Any(r => r.Contains("3200")));
            Check("nothing moved -> no snap risk", false, plan.SnapMoved);
        }

        private static void SnapChecks()
        {
            Console.WriteLine("endpoint snap");
            // 每個轉角留 8 mm 縫；W5 只有 10 mm。手算：先丟 W5，四個轉角各收成兩端點的中點。
            var plan = PlanDataPrepare.Prepare(Plan(Walls(
                Wall("W1", 0, 0, 1000, 0),
                Wall("W2", 1008, 0, 1008, 500),
                Wall("W3", 1000, 500, 0, 508),
                Wall("W4", 0, 500, 0, 0),
                Wall("W5", 0, 0, 10, 0))));
            Check("short W5 dropped", "W1,W2,W3,W4", string.Join(",", plan.Walls.Select(w => w.Id)));
            Check("W5 drop reason names min_wall_mm", true, plan.Dropped.Any(d => d.Id == "W5" && d.Reason.Contains("min_wall_mm")));
            Check("W1 = (0,0)-(1004,0)", "0,0 1004,0", Pt(plan.Walls[0].P1) + " " + Pt(plan.Walls[0].P2));
            Check("W2 = (1004,0)-(1004,500)", "1004,0 1004,500", Pt(plan.Walls[1].P1) + " " + Pt(plan.Walls[1].P2));
            Check("W3 = (1004,500)-(0,504)", "1004,500 0,504", Pt(plan.Walls[2].P1) + " " + Pt(plan.Walls[2].P2));
            Check("W4 = (0,504)-(0,0)", "0,504 0,0", Pt(plan.Walls[3].P1) + " " + Pt(plan.Walls[3].P2));
            Check("snap is reported", true, plan.SnapMoved && PlanDataPrepare.Risks(plan).Any(r => r.Contains("收成同一點")));

            var off = PlanDataPrepare.Prepare(Plan(Walls(
                Wall("W1", 0, 0, 1000, 0),
                Wall("W2", 1008, 0, 1008, 500)), new JObject { ["snap_mm"] = 0 }));
            Check("snap_mm 0 leaves the gap", "1000,0", Pt(off.Walls[0].P2));

            // 12 mm 的牆過得了 min_wall_mm=10，但兩端互相收成一點 → 收點後再丟。
            var collapse = PlanDataPrepare.Prepare(Plan(Walls(
                Wall("W1", 0, 0, 1000, 0),
                Wall("W6", 3000, 0, 3012, 0)), new JObject { ["min_wall_mm"] = 10 }));
            Check("wall collapsed by snapping is dropped", "W1", string.Join(",", collapse.Walls.Select(w => w.Id)));
        }

        private static void TJunctionChecks()
        {
            Console.WriteLine("T junctions");
            // 6000 x 4000 外框；W5 差 9 mm 碰到 W1、W6 穿過 W1 12 mm、W7 差 40 mm（超過 snap_mm 15，不動）。
            var plan = PlanDataPrepare.Prepare(Plan(Walls(
                Wall("W1", 0, 0, 6000, 0),
                Wall("W2", 6000, 0, 6000, 4000),
                Wall("W3", 6000, 4000, 0, 4000),
                Wall("W4", 0, 4000, 0, 0),
                Wall("W5", 3000, 4000, 3000, 9, 100),
                Wall("W6", 1500, 4000, 1500, -12, 100),
                Wall("W7", 4500, 4000, 4500, 40, 100),
                // W8 的端點離 W1「延長線」只有 10 mm，但在 W1 的端點（x=6000）外面，不是 T 接。
                Wall("W8", 7000, 3000, 6500, 10, 100))));
            PlanWall W(string id) => plan.Walls.First(w => w.Id == id);
            Check("W8 near W1's extension but past its end stays", "6500,10", Pt(W("W8").P2));
            Check("W5 short end lands on W1 centreline", "3000,0", Pt(W("W5").P2));
            Check("W6 overshoot is pulled back to W1", "1500,0", Pt(W("W6").P2));
            Check("W7 40 mm gap is left alone", "4500,40", Pt(W("W7").P2));
            Check("W5 start already on W3 stays", "3000,4000", Pt(W("W5").P1));
            Check("host W1 is not moved", "0,0 6000,0", Pt(W("W1").P1) + " " + Pt(W("W1").P2));
            Check("two T junctions recorded", 2, plan.TJunctions.Count);
            Check("T junctions are reported", true, PlanDataPrepare.Risks(plan).Count(r => r.Contains("T 形")) == 2);
        }

        private static void OpeningChecks()
        {
            Console.WriteLine("openings");
            // W1 長 5000；可接受的中心距範圍 -300～5300，收回牆內時兩端各留 30（→ 30～4970）。
            var plan = PlanDataPrepare.Prepare(Plan(
                Walls(Wall("W1", 0, 0, 5000, 0), Wall("W2", 5000, 0, 5000, 3000)),
                new JObject
                {
                    ["openings"] = new JArray(
                        Opening("D1", "W1", "Doors", 2500, 900),
                        Opening("D2", "W9", "Doors", 100, 900),
                        Opening("D3", "W1", "Doors", 5200, null),
                        Opening("D4", "W1", "Doors", 5400, null),
                        Opening("D5", "W1", "door", 4800, 900),
                        Opening("N1", "W2", "Windows", 1500, 1200, 900),
                        Opening("N2", "W2", "窗", 1000, 1200)),
                }));
            PlanOpening O(string id) => plan.Openings.FirstOrDefault(o => o.Id == id);
            var risks = PlanDataPrepare.Risks(plan);

            Check("kept openings", "D1,D3,D5,N1,N2", string.Join(",", plan.Openings.Select(o => o.Id)));
            Check("D1 offset untouched", 2500.0, O("D1").OffsetFromP1Mm);
            Check("D2 dropped: host missing", true, plan.Dropped.Any(d => d.Id == "D2" && d.Reason.Contains("W9")));
            Check("D3 5200 clamped to 4970", 4970.0, O("D3").OffsetFromP1Mm);
            Check("D3 clamp is reported", true, risks.Any(r => r.Contains("D3") && r.Contains("5200") && r.Contains("4970")));
            Check("D4 5400 dropped (beyond 5300)", true, plan.Dropped.Any(d => d.Id == "D4" && d.Reason.Contains("5400")));
            Check("D5 900 wide at 4800 may overrun", true, O("D5").PlacementNote.Contains("超出"));
            Check("'door' and '窗' normalised", "Doors/Windows", O("D5").Category + "/" + O("N2").Category);
            Check("N1 sill 900 kept", 900.0, O("N1").SillHeightMm);
            Check("N2 without sill is reported, not filled in", true,
                O("N2").SillHeightMm == null && risks.Any(r => r.Contains("N2") && r.Contains("sill_height_mm")));
            Check("N1 with sill raises no sill risk", false, risks.Any(r => r.Contains("N1") && r.Contains("sill_height_mm")));
        }

        private static JArray Box() => Walls(
            Wall("W1", 0, 0, 6000, 0),
            Wall("W2", 6000, 0, 6000, 4000),
            Wall("W3", 6000, 4000, 0, 4000),
            Wall("W4", 0, 4000, 0, 0));

        private static void FloorColumnGridChecks()
        {
            Console.WriteLine("floors, columns, grids, ids");
            var plan = PlanDataPrepare.Prepare(Plan(Box(), new JObject
            {
                // 順時針、一個角點差 6 mm、最後一點重複起點 → 收點、去尾、反轉成逆時針
                ["floors"] = new JArray(
                    new JObject { ["id"] = "F1", ["boundary"] = new JArray(P(0, 0), P(0, 4000), P(6000, 4006), P(6000, 0), P(0, 0.5)) },
                    new JObject { ["id"] = "F2", ["boundary"] = new JArray(P(0, 0), P(10, 0)) }),
                ["columns"] = new JArray(
                    new JObject { ["id"] = "C1", ["center"] = P(5, -7) },
                    new JObject { ["center"] = P(3000, 2000), ["kind"] = "建築柱" }),
                ["grids"] = new JArray(
                    new JObject { ["name"] = "A", ["p1"] = P(0, -1000), ["p2"] = P(0, 5000) },
                    new JObject { ["name"] = "A", ["p1"] = P(6000, -1000), ["p2"] = P(6000, 5000) },
                    new JObject { ["name"] = "B", ["p1"] = P(0, 0), ["p2"] = P(50, 0) }),
            }));
            Check("F1 ring cleaned and counter-clockwise", "6000,0 6000,4000 0,4000 0,0", string.Join(" ", plan.Floors[0].Boundary.Select(Pt)));
            Check("F2 with two points dropped", true, plan.Floors.Count == 1 && plan.Dropped.Any(d => d.Id == "F2"));
            Check("C1 snapped onto wall corner", "0,0", Pt(plan.Columns[0].Center));
            Check("C2 in the open stays", "3000,2000", Pt(plan.Columns[1].Center));
            Check("missing column id filled without clashing", "C1,C2", string.Join(",", plan.Columns.Select(c => c.Id)));
            Check("建築柱 -> architectural", "architectural", plan.Columns[1].Kind);
            Check("duplicate grid A and 50 mm grid B dropped", "A", string.Join(",", plan.Grids.Select(g => g.Name)));
            Check("both grid drops reported", 2, plan.Dropped.Count(d => d.Kind == "grids"));

            var dup = ErrorsOf(Plan(Walls(Wall("W1", 0, 0, 1000, 0), Wall("W1", 0, 0, 0, 1000))));
            Check("duplicate wall id is refused", true, dup.Any(e => e.Contains("W1")));

            var roomOnly = ErrorsOf(new JObject
            {
                ["units"] = "mm",
                ["columns"] = new JArray(new JObject { ["center"] = P(0, 0) }),
                ["rooms"] = new JArray(new JObject { ["name"] = "客廳", ["center"] = P(100, 100) }),
            });
            Check("rooms without walls are refused", true, roomOnly.Any(e => e.Contains("房間")));
        }

        private static void InferredAndNotesChecks()
        {
            Console.WriteLine("inferred, conflicts, notes");
            JObject Raw(bool skip) => Plan(Walls(
                    Wall("W1", 0, 0, 6000, 0),
                    new JObject
                    {
                        ["id"] = "W2", ["p1"] = P(6000, 0), ["p2"] = P(6000, 3600),
                        ["inferred"] = true, ["note"] = "6000-2400=3600",
                    }),
                new JObject
                {
                    ["skip_inferred"] = skip,
                    ["height_mm"] = 3600,
                    ["conflicts"] = new JArray("北側總長 12000 與分段和 11950 不符"),
                    ["notes"] = "原點取 A/1 軸交點",
                });

            var kept = PlanDataPrepare.Prepare(Raw(false));
            var risks = PlanDataPrepare.Risks(kept);
            Check("inferred wall kept by default", 2, kept.Walls.Count);
            Check("inferred wall listed with its formula", true, risks.Any(r => r.Contains("W2") && r.Contains("6000-2400=3600")));
            Check("conflict listed", true, risks.Any(r => r.Contains("11950")));
            Check("single-string notes accepted and listed", true, risks.Any(r => r.Contains("A/1")));
            Check("height given -> no default-height line", false, risks.Any(r => r.Contains("3200")));

            var skipped = PlanDataPrepare.Prepare(Raw(true));
            Check("skip_inferred drops W2", "W1", string.Join(",", skipped.Walls.Select(w => w.Id)));
            Check("skip reason keeps the formula", true, skipped.Dropped.Any(d => d.Id == "W2" && d.Reason.Contains("6000-2400")));
        }

        // The shipped sample is what a first-time user feeds the tools; it must prepare cleanly.
        private static void SampleFileChecks()
        {
            Console.WriteLine("scripts/plan_data/sample_plan_data.json");
            string path = FindUp(System.IO.Path.Combine("scripts", "plan_data", "sample_plan_data.json"));
            Check("sample file found above the harness", true, path != null);
            if (path == null) return;

            var plan = PlanDataPrepare.Prepare(JObject.Parse(System.IO.File.ReadAllText(path, System.Text.Encoding.UTF8)));
            var risks = PlanDataPrepare.Risks(plan);
            Check("sample: 5 walls, 3 openings, 2 rooms, 1 floor, 4 grids, 4 columns",
                "5,3,2,1,4,4",
                $"{plan.Walls.Count},{plan.Openings.Count},{plan.Rooms.Count},{plan.Floors.Count},{plan.Grids.Count},{plan.Columns.Count}");
            Check("sample: nothing dropped", 0, plan.Dropped.Count);
            Check("sample: partition W5 untouched (ends already on W1/W3)", "10300,0|10300,8600",
                Pt(plan.Walls[4].P1) + "|" + Pt(plan.Walls[4].P2));
            Check("sample: every window has a sill, so no sill risk line", false, risks.Any(r => r.Contains("sill_height_mm")));
        }

        private static string FindUp(string relative)
        {
            var dir = new System.IO.DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            for (int i = 0; dir != null && i < 10; i++, dir = dir.Parent)
            {
                string candidate = System.IO.Path.Combine(dir.FullName, relative);
                if (System.IO.File.Exists(candidate)) return candidate;
            }
            return null;
        }

        // ---------- builders ----------

        private static JObject Plan(JArray walls, JObject extra = null)
        {
            var o = new JObject { ["units"] = "mm", ["level"] = "Level 1", ["walls"] = walls };
            if (extra != null) foreach (var p in extra.Properties()) o[p.Name] = p.Value;
            return o;
        }

        private static JArray P(double x, double y) => new JArray(x, y);

        private static JArray Walls(params JObject[] walls) => new JArray(walls.Cast<object>().ToArray());

        private static JObject Wall(string id, double x1, double y1, double x2, double y2, double thickness = 200)
            => new JObject
            {
                ["id"] = id,
                ["type"] = "EXT_200",
                ["thickness_mm"] = thickness,
                ["p1"] = new JArray(x1, y1),
                ["p2"] = new JArray(x2, y2),
            };

        private static JObject Opening(string id, string host, string category, double offset, double? width, double? sill = null)
        {
            var o = new JObject
            {
                ["id"] = id,
                ["host_wall"] = host,
                ["category"] = category,
                ["offset_from_p1_mm"] = offset,
            };
            if (width != null) o["width_mm"] = width.Value;
            if (sill != null) o["sill_height_mm"] = sill.Value;
            return o;
        }

        private static List<string> ErrorsOf(JObject raw)
        {
            try
            {
                PlanDataPrepare.Prepare(raw);
                return new List<string>();
            }
            catch (PlanDataException ex)
            {
                return ex.Errors.ToList();
            }
        }

        // ---------- checks ----------

        private static string Pt(double[] p)
            => string.Format(CultureInfo.InvariantCulture, "{0:0.##},{1:0.##}", p[0], p[1]);

        private static void Check(string label, object expected, object actual)
        {
            _checks++;
            bool ok = Equals(expected, actual);
            if (!ok && expected is double e && actual is double a) ok = Math.Abs(e - a) < 1e-6;
            Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {label}");
            if (!ok)
            {
                Console.WriteLine($"        expected: {expected}");
                Console.WriteLine($"        actual  : {actual}");
                _failures++;
            }
        }
    }
}
