using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using RevitMCP.Tests;

namespace RevitMCP.Tests.WallOutline
{
    /// <summary>
    /// Exercises the pure geometry behind create_wall_outline_area: the boundaryLocation
    /// argument, loop orientation, where the probe points land beyond a wall, and the
    /// per-edge outward offset that turns a wall-centre loop into an exterior-face loop
    /// (including collinear walls of different thickness and concave corners).
    ///
    /// What needs a live model is NOT covered: temporary rooms, deciding interior vs
    /// exterior walls from whether a probe room encloses, the rollback, and writing area
    /// boundary lines / Areas / tags. Those are checked by hand in Revit.
    ///
    /// Reached by reflection because the helpers are internal to the add-in assembly.
    /// Exit code 0 = every check passed.
    /// </summary>
    internal static class Program
    {
        private static int _failures;
        private static int _checks;
        private static Type _executor;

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
            _executor = typeof(RevitMCP.Core.CommandExecutor);
            Console.WriteLine($"[harness] target: {_executor.Assembly.Location}");
            Console.WriteLine();

            LocationChecks();
            OrientationChecks();
            ProbeChecks();
            OffsetChecks();
            CoreChecks();
            EdgeShiftChecks();
            LocationLineRegression();

            Console.WriteLine();
            Console.WriteLine($"[harness] {_checks - _failures}/{_checks} checks passed");
            if (_failures > 0)
                Console.WriteLine($"[harness] FAILED: {_failures} check(s)");
            return _failures == 0 ? 0 : 1;
        }

        // ---------- helpers ----------

        private static MethodInfo M(string name)
        {
            var method = _executor.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
            if (method == null) throw new Exception($"method not found: {name}");
            return method;
        }

        private static object Invoke(string name, params object[] args) => M(name).Invoke(null, args);

        private static bool ThrowsArgument(string name, params object[] args)
        {
            try
            {
                Invoke(name, args);
                return false;
            }
            catch (TargetInvocationException tie) when (tie.InnerException is ArgumentException)
            {
                return true;
            }
        }

        private static List<double[]> Pts(params double[] xy)
        {
            var list = new List<double[]>();
            for (int i = 0; i < xy.Length; i += 2) list.Add(new[] { xy[i], xy[i + 1] });
            return list;
        }

        private static List<double> Offsets(params double[] values) => values.ToList();

        private static void Check(string label, object expected, object actual)
        {
            _checks++;
            bool ok = Equals(expected, actual);
            if (!ok && expected is double e && actual is double a) ok = Math.Abs(e - a) < 1e-6;
            Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {label}");
            if (!ok)
            {
                Console.WriteLine($"        expected: {Fmt(expected)}");
                Console.WriteLine($"        actual  : {Fmt(actual)}");
                _failures++;
            }
        }

        /// <summary>Same vertex set, any start vertex, same cyclic order (either direction).</summary>
        private static void CheckLoop(string label, List<double[]> expected, List<double[]> actual)
        {
            _checks++;
            bool ok = SameLoop(expected, actual);
            Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {label}");
            if (!ok)
            {
                Console.WriteLine($"        expected: {FmtPts(expected)}");
                Console.WriteLine($"        actual  : {FmtPts(actual)}");
                _failures++;
            }
        }

        private static bool SameLoop(List<double[]> expected, List<double[]> actual)
        {
            if (actual == null || expected.Count != actual.Count) return false;
            int n = expected.Count;
            foreach (var reversed in new[] { false, true })
            {
                var candidate = reversed ? Enumerable.Reverse(actual).ToList() : actual;
                for (int shift = 0; shift < n; shift++)
                {
                    bool all = true;
                    for (int i = 0; i < n && all; i++)
                    {
                        var p = candidate[(i + shift) % n];
                        all = Math.Abs(p[0] - expected[i][0]) < 1e-6 && Math.Abs(p[1] - expected[i][1]) < 1e-6;
                    }
                    if (all) return true;
                }
            }
            return false;
        }

        private static string FmtPts(List<double[]> pts) =>
            pts == null ? "null" : "[" + string.Join(" ", pts.Select(p => $"({p[0].ToString("0.###", CultureInfo.InvariantCulture)},{p[1].ToString("0.###", CultureInfo.InvariantCulture)})")) + "]";

        private static string Fmt(object value)
        {
            if (value == null) return "null";
            if (value is string s) return "\"" + s + "\"";
            if (value is double d) return d.ToString("G17", CultureInfo.InvariantCulture);
            if (value is IEnumerable en && !(value is string))
                return "[" + string.Join(", ", en.Cast<object>().Select(Fmt)) + "]";
            return value.ToString();
        }

        private static List<double[]> Simplify(List<double[]> pts) =>
            (List<double[]>)Invoke("SimplifyPolygon", pts, 1.0, 1.0);

        // ---------- ResolveOutlineLocation ----------

        private static void LocationChecks()
        {
            Console.WriteLine("ResolveOutlineLocation");
            Check("omitted = center", "center", Invoke("ResolveOutlineLocation", (JToken)null));
            Check("center", "center", Invoke("ResolveOutlineLocation", new JValue("center")));
            Check("core", "core", Invoke("ResolveOutlineLocation", new JValue("core")));
            Check("exterior", "exterior", Invoke("ResolveOutlineLocation", new JValue("exterior")));
            Check("case-insensitive", "exterior", Invoke("ResolveOutlineLocation", new JValue("Exterior")));
            Check("finish rejected (that is the room side, not the outline)", true, ThrowsArgument("ResolveOutlineLocation", new JValue("finish")));
        }

        // ---------- IsCounterClockwise ----------

        private static void OrientationChecks()
        {
            Console.WriteLine("IsCounterClockwise");
            Check("CCW rectangle", true, Invoke("IsCounterClockwise", Pts(0, 0, 10000, 0, 10000, 8000, 0, 8000)));
            Check("CW rectangle", false, Invoke("IsCounterClockwise", Pts(0, 0, 0, 8000, 10000, 8000, 10000, 0)));
        }

        // ---------- ProbePointsBeyondEdge ----------

        private static void ProbeChecks()
        {
            Console.WriteLine("ProbePointsBeyondEdge");
            var a = new[] { 0.0, 0.0 };
            var b = new[] { 10000.0, 0.0 };

            // Bottom edge of a CCW loop: the outside is -Y.
            var one = (List<double[]>)Invoke("ProbePointsBeyondEdge", a, b, true, 250.0, 1);
            CheckLoop("CCW, 1 station -> midpoint, outside (-Y)", Pts(5000, -250), one);

            // Same edge direction in a CW loop: the outside is +Y.
            var cw = (List<double[]>)Invoke("ProbePointsBeyondEdge", a, b, false, 250.0, 1);
            CheckLoop("CW, 1 station -> midpoint, outside (+Y)", Pts(5000, 250), cw);

            var three = (List<double[]>)Invoke("ProbePointsBeyondEdge", a, b, true, 250.0, 3);
            Check("3 stations -> 3 points", 3, three.Count);
            Check("station 1 at quarter length", 2500.0, three[0][0]);
            Check("station 3 at three-quarter length", 7500.0, three[2][0]);
            Check("all stations on the outside", true, three.All(p => Math.Abs(p[1] + 250.0) < 1e-6));

            // A slanted edge: the probe must be offset perpendicular to it, at the full distance.
            var slant = (List<double[]>)Invoke("ProbePointsBeyondEdge", new[] { 0.0, 0.0 }, new[] { 3000.0, 4000.0 }, true, 500.0, 1);
            Check("slanted edge: perpendicular offset distance", 500.0,
                Math.Round(Math.Abs((4000.0 * slant[0][0] - 3000.0 * slant[0][1])) / 5000.0, 6));
        }

        // ---------- OffsetPolygonOutward ----------

        private static void OffsetChecks()
        {
            Console.WriteLine("OffsetPolygonOutward");

            var square = Pts(0, 0, 10000, 0, 10000, 8000, 0, 8000);
            var grown = (List<double[]>)Invoke("OffsetPolygonOutward", square, Offsets(100, 100, 100, 100));
            CheckLoop("CCW rectangle grows outward by 100", Pts(-100, -100, 10100, -100, 10100, 8100, -100, 8100), Simplify(grown));
            Check("grown area = 10.2 x 8.2", 83.64, Math.Round((double)Invoke("PolygonAreaM2", grown), 6));

            var cwSquare = Pts(0, 0, 0, 8000, 10000, 8000, 10000, 0);
            var cwGrown = (List<double[]>)Invoke("OffsetPolygonOutward", cwSquare, Offsets(100, 100, 100, 100));
            CheckLoop("CW rectangle still grows outward, not inward", Pts(-100, -100, 10100, -100, 10100, 8100, -100, 8100), Simplify(cwGrown));

            // Bottom wall split in two collinear pieces of the same thickness: merges back.
            var split = Pts(0, 0, 5000, 0, 10000, 0, 10000, 8000, 0, 8000);
            var splitGrown = (List<double[]>)Invoke("OffsetPolygonOutward", split, Offsets(100, 100, 100, 100, 100));
            CheckLoop("collinear walls, same thickness -> one straight edge", Pts(-100, -100, 10100, -100, 10100, 8100, -100, 8100), Simplify(splitGrown));

            // Collinear walls of different thickness: centres align, faces do not -> a jog.
            var jog = (List<double[]>)Invoke("OffsetPolygonOutward", split, Offsets(100, 150, 100, 100, 100));
            CheckLoop("collinear walls, different thickness -> perpendicular jog",
                Pts(-100, -100, 5000, -100, 5000, -150, 10100, -150, 10100, 8100, -100, 8100), Simplify(jog));

            // L shape: the concave corner moves outward too (into the notch).
            var l = Pts(0, 0, 10000, 0, 10000, 4000, 4000, 4000, 4000, 8000, 0, 8000);
            var lGrown = (List<double[]>)Invoke("OffsetPolygonOutward", l, Offsets(100, 100, 100, 100, 100, 100));
            CheckLoop("L shape: convex and concave corners",
                Pts(-100, -100, 10100, -100, 10100, 4100, 4100, 4100, 4100, 8100, -100, 8100), Simplify(lGrown));

            // Zero offset leaves the loop alone.
            var same = (List<double[]>)Invoke("OffsetPolygonOutward", square, Offsets(0, 0, 0, 0));
            CheckLoop("zero offsets -> unchanged", square, Simplify(same));

            Check("offset count must match edge count", true, ThrowsArgument("OffsetPolygonOutward", square, Offsets(100, 100, 100)));
            Check("fewer than 3 vertices rejected", true, ThrowsArgument("OffsetPolygonOutward", Pts(0, 0, 1000, 0), Offsets(100, 100)));
        }

        // ---------- CoreCenterFromExteriorFaceMm ----------

        private static void CoreChecks()
        {
            Console.WriteLine("CoreCenterFromExteriorFaceMm");
            Check("single all-core layer -> half its width", 100.0,
                Invoke("CoreCenterFromExteriorFaceMm", Offsets(200), 0, 0));
            Check("symmetric finish layers -> wall middle", 115.0,
                Invoke("CoreCenterFromExteriorFaceMm", Offsets(15, 200, 15), 1, 1));
            Check("thick exterior finish pushes the core inward", 125.0,
                Invoke("CoreCenterFromExteriorFaceMm", Offsets(50, 150, 10), 1, 1));
            Check("multi-layer core -> middle of the core layers", 130.0,
                Invoke("CoreCenterFromExteriorFaceMm", Offsets(30, 100, 100, 20), 1, 2));
            Check("core index out of range rejected", true,
                ThrowsArgument("CoreCenterFromExteriorFaceMm", Offsets(200), 0, 1));
        }

        // ---------- OutlineEdgeShiftMm ----------
        // All distances are measured from the wall's own centre plane, positive = toward the
        // outside of the loop. The shift moves Revit's boundary edge to the requested line.

        private static void EdgeShiftChecks()
        {
            Console.WriteLine("OutlineEdgeShiftMm");
            // Hypothetical: if Revit ever returned the room boundary on the exterior face (+100 from
            // centre for a 200 mm wall). Not observed live -- the 2026-12-04 report of exactly this
            // turned out to be a misdiagnosis -- but the edge shift must still be right if it does.
            Check("boundary on exterior face, center -> move in 100", -100.0, Invoke("OutlineEdgeShiftMm", "center", 100.0, 200.0, 0.0));
            Check("boundary on exterior face, exterior -> stays", 0.0, Invoke("OutlineEdgeShiftMm", "exterior", 100.0, 200.0, 0.0));
            Check("boundary on exterior face, core (all-core wall) -> move in 100", -100.0, Invoke("OutlineEdgeShiftMm", "core", 100.0, 200.0, 0.0));
            Check("boundary at centre, center -> no shift", 0.0, Invoke("OutlineEdgeShiftMm", "center", 0.0, 200.0, 0.0));
            Check("boundary at centre, exterior -> out half the width", 100.0, Invoke("OutlineEdgeShiftMm", "exterior", 0.0, 200.0, 0.0));
            Check("boundary on inner face, exterior -> out the full width", 200.0, Invoke("OutlineEdgeShiftMm", "exterior", -100.0, 200.0, 0.0));
            Check("core offset toward inside is honoured", -20.0, Invoke("OutlineEdgeShiftMm", "core", 0.0, 210.0, -20.0));
            Check("unknown location rejected", true, ThrowsArgument("OutlineEdgeShiftMm", "finish", 0.0, 200.0, 0.0));
        }

        // ---------- whole-loop cases ----------

        private static void LocationLineRegression()
        {
            Console.WriteLine("Whole loop: live TEST.rvt 2026-12-04 and a hypothetical face boundary");

            // Live, verified against the walls' bounding boxes: four 200 mm walls, boundary at the
            // wall centre, 9500 x 8100. Tool returned center 76.95 / exterior 80.51.
            var atCentres = Pts(0, 0, 9500, 0, 9500, 8100, 0, 8100);
            double L(string loc) => (double)Invoke("OutlineEdgeShiftMm", loc, 0.0, 200.0, 0.0);
            var liveCenter = Simplify((List<double[]>)Invoke("OffsetPolygonOutward", atCentres, Offsets(L("center"), L("center"), L("center"), L("center"))));
            Check("live: center = 76.95 m2", 76.95, Math.Round((double)Invoke("PolygonAreaM2", liveCenter), 6));
            var liveExterior = Simplify((List<double[]>)Invoke("OffsetPolygonOutward", atCentres, Offsets(L("exterior"), L("exterior"), L("exterior"), L("exterior"))));
            Check("live: exterior = 80.51 m2 (9700 x 8300)", 80.51, Math.Round((double)Invoke("PolygonAreaM2", liveExterior), 6));

            // Hypothetical: the same kind of loop returned on the walls' exterior faces (7400 x 5600);
            // the true wall centres would then form 7200 x 5400 = 38.88 m2.
            var onExteriorFaces = Pts(0, 0, 7400, 0, 7400, 5600, 0, 5600);

            double S(string loc) => (double)Invoke("OutlineEdgeShiftMm", loc, 100.0, 200.0, 0.0);

            var center = Simplify((List<double[]>)Invoke("OffsetPolygonOutward", onExteriorFaces, Offsets(S("center"), S("center"), S("center"), S("center"))));
            Check("hypothetical: center = 38.88 m2", 38.88, Math.Round((double)Invoke("PolygonAreaM2", center), 6));

            var exterior = Simplify((List<double[]>)Invoke("OffsetPolygonOutward", onExteriorFaces, Offsets(S("exterior"), S("exterior"), S("exterior"), S("exterior"))));
            Check("hypothetical: exterior = 41.44 m2", 41.44, Math.Round((double)Invoke("PolygonAreaM2", exterior), 6));
        }
    }
}
