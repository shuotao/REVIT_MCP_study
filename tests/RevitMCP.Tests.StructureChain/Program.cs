using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using RevitMCP.Tests;

namespace RevitMCP.Tests.StructureChain
{
    /// <summary>
    /// Exercises the pure plan geometry behind the column -> beam -> floor chain:
    ///   create_beams_between_columns: which column pairs get a beam (adjacent on one axis),
    ///     and whether an existing beam already covers a span;
    ///   create_floors_from_beams: the plan footprint of a beam or column, telling a bay from
    ///     the region outside the building, cleaning a loop, area, and an interior point
    ///     (used to skip bays that already have a floor).
    ///
    /// What needs a live model is NOT covered: collecting columns/beams/floors from the host
    /// and linked models, the Boolean union/difference that cuts the bays, placing beams and
    /// floors. Those are checked by hand in Revit.
    ///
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

            PairChecks();
            CoveredChecks();
            FootprintChecks();
            BayChecks();
            CleanChecks();
            AreaAndInteriorChecks();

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
            catch (TargetInvocationException tie) when (tie.InnerException?.GetType() == typeof(ArgumentException))
            {
                return true;
            }
        }

        private static void Check(string label, object expected, object actual)
        {
            _checks++;
            bool ok = Equals(expected, actual) || Fmt(expected) == Fmt(actual);
            if (!ok && expected is double e && actual is double a) ok = Math.Abs(e - a) < 1e-6;
            Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {label}");
            if (!ok)
            {
                Console.WriteLine($"        expected: {Fmt(expected)}");
                Console.WriteLine($"        actual  : {Fmt(actual)}");
                _failures++;
            }
        }

        private static string Fmt(object value)
        {
            if (value == null) return "null";
            if (value is string s) return "\"" + s + "\"";
            if (value is double d) return Math.Round(d, 3).ToString("0.###", CultureInfo.InvariantCulture);
            if (value is IEnumerable en)
                return "[" + string.Join(", ", en.Cast<object>().Select(Fmt)) + "]";
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private static double[] P(double x, double y) => new[] { x, y };
        private static List<double[]> L(params double[][] pts) => pts.ToList();

        private static List<int[]> Pairs(double tol, double min, double max, params double[][] centers) =>
            (List<int[]>)Invoke("PairColumnsOnAxes", centers.ToList(), tol, min, max);

        private static string PairText(List<int[]> pairs) =>
            string.Join(" ", pairs.Select(p => $"{p[0]}-{p[1]}{(p[2] == 0 ? "x" : "y")}"));

        private static bool Covered(double[] a, double[] b, double tol, params double[][] beams) =>
            (bool)Invoke("SpanCoveredByBeams", a, b, beams.ToList(), tol);

        private static List<double[]> Footprint(double angleRad, double extendMm, params double[][] pts) =>
            (List<double[]>)Invoke("OrientedFootprintMm", pts.ToList(), angleRad, extendMm);

        private static List<double[]> Rect(double x0, double y0, double x1, double y1) =>
            L(P(x0, y0), P(x1, y0), P(x1, y1), P(x0, y1));

        // Each face = its loops, outer first. Result: each bay = its loops, outer first, openings after.
        private static List<List<List<double[]>>> Bays(params List<List<double[]>>[] faces) =>
            (List<List<List<double[]>>>)Invoke("BaysFromUnionFaces", faces.ToList());

        private static string BayText(List<List<List<double[]>>> bays) =>
            string.Join(" ", bays.Select(b => $"{Math.Round(Area(b[0]) / 1e6, 2).ToString(CultureInfo.InvariantCulture)}m2/{b.Count - 1}"));

        private static List<double[]> Clean(double minEdge, params double[][] pts) =>
            (List<double[]>)Invoke("CleanLoopMm", pts.ToList(), minEdge);

        private static double Area(List<double[]> loop) => (double)Invoke("LoopAreaMm2", loop);

        private static double[] Interior(List<double[]> loop) => (double[])Invoke("InteriorPointMm", loop);

        private static bool Inside(double[] p, List<double[]> loop) => (bool)Invoke("PointInPolygonMm", p, loop);

        private static bool OnFace(double[] p, List<List<double[]>> loops) => (bool)Invoke("PointOnFaceMm", p, loops);

        // ---------- PairColumnsOnAxes ----------

        private static void PairChecks()
        {
            Console.WriteLine("PairColumnsOnAxes");
            // 2 x 2 grid, 6 m x 8 m: indices 0 (0,0) 1 (6000,0) 2 (0,8000) 3 (6000,8000).
            var grid = Pairs(50, 500, 12000, P(0, 0), P(6000, 0), P(0, 8000), P(6000, 8000));
            Check("2x2 grid -> 4 beams, X runs first (by Y), then Y runs (by X)", "0-1x 2-3x 0-2y 1-3y", PairText(grid));

            // Three columns on one line: only neighbours connect, never 0-2 across the middle one.
            var row = Pairs(50, 500, 12000, P(0, 0), P(12000, 0), P(6000, 0));
            Check("only adjacent columns on a line connect", "0-2x 2-1x", PairText(row));

            // Off-axis by 30 mm is still on the axis; by 80 mm it is not.
            Check("30 mm off the axis still pairs", "0-1x", PairText(Pairs(50, 500, 12000, P(0, 0), P(6000, 30))));
            Check("80 mm off the axis does not pair", "", PairText(Pairs(50, 500, 12000, P(0, 0), P(6000, 80))));

            // A long chain drifting 40 mm per column must not be pulled into one axis.
            var drift = Pairs(50, 500, 12000, P(0, 0), P(6000, 40), P(12000, 80));
            Check("axis grouping does not chain a slow drift", "0-1x", PairText(drift));

            Check("span over maxSpanMm is skipped", "", PairText(Pairs(50, 500, 12000, P(0, 0), P(15000, 0))));
            Check("span under minSpanMm is skipped", "", PairText(Pairs(50, 500, 12000, P(0, 0), P(300, 0))));
            Check("tolerance 0 rejected", true, ThrowsArgument("PairColumnsOnAxes", L(P(0, 0)), 0.0, 500.0, 12000.0));
            Check("minSpan >= maxSpan rejected", true, ThrowsArgument("PairColumnsOnAxes", L(P(0, 0)), 50.0, 12000.0, 12000.0));
        }

        // ---------- SpanCoveredByBeams ----------

        private static void CoveredChecks()
        {
            Console.WriteLine("SpanCoveredByBeams");
            var a = P(0, 0);
            var b = P(6000, 0);
            Check("beam along the whole span covers it", true, Covered(a, b, 50, new double[] { 300, 0, 5700, 0 }));
            Check("beam reversed still covers it", true, Covered(a, b, 50, new double[] { 5700, 10, 300, 10 }));
            Check("beam on a parallel line 400 mm away does not", false, Covered(a, b, 50, new double[] { 0, 400, 6000, 400 }));
            Check("beam covering under half the span does not", false, Covered(a, b, 50, new double[] { 0, 0, 2500, 0 }));
            Check("collinear beam outside the span does not", false, Covered(a, b, 50, new double[] { 7000, 0, 12000, 0 }));
            Check("crossing beam does not", false, Covered(a, b, 50, new double[] { 3000, -3000, 3000, 3000 }));
            Check("no beams -> not covered", false, Covered(a, b, 50));
        }

        // ---------- OrientedFootprintMm ----------

        private static void FootprintChecks()
        {
            Console.WriteLine("OrientedFootprintMm");
            // Column 600 x 750 (unrotated), vertices of its section.
            var col = Footprint(0, 0, P(-300, -375), P(300, -375), P(300, 375), P(-300, 375), P(0, 0));
            Check("unrotated column -> its section, CCW from min corner",
                "[[-300, -375], [300, -375], [300, 375], [-300, 375]]", Fmt(col));

            // Beam along X, 400 wide, 6 m long; extended 20 mm at both ends.
            var beam = Footprint(0, 20, P(0, -200), P(6000, -200), P(6000, 200), P(0, 200));
            Check("beam extended along its own axis only", "[[-20, -200], [6020, -200], [6020, 200], [-20, 200]]", Fmt(beam));

            // Beam along Y (90 deg): the extension follows the beam, not world X.
            var beamY = Footprint(Math.PI / 2, 20, P(-200, 0), P(200, 0), P(200, 6000), P(-200, 6000));
            Check("90 deg beam: extension along world Y", "[[200, -20], [200, 6020], [-200, 6020], [-200, -20]]", Fmt(beamY));

            // A 45 deg square column: footprint stays the rotated square, not its world bounding box.
            double h = 300 * Math.Sqrt(2);
            var rot = Footprint(Math.PI / 4, 0, P(0, -h), P(h, 0), P(0, h), P(-h, 0));
            Check("45 deg column keeps its own size (area 600x600)", 360000.0, Area(rot));
            Check("no points rejected", true, ThrowsArgument("OrientedFootprintMm", new List<double[]>(), 0.0, 0.0));
        }

        // ---------- BaysFromUnionFaces ----------

        private static void BayChecks()
        {
            Console.WriteLine("BaysFromUnionFaces");
            // The union of beams and columns: one ring, 10 x 8 m outside, two holes (the bays).
            var ring = new List<List<double[]>>
            {
                Rect(0, 0, 10000, 8000),
                Rect(400, 400, 4800, 7600),
                Rect(5200, 400, 9600, 7600),
            };
            Check("holes of the ring are the bays (area m2 / openings)", "31.68m2/0 31.68m2/0", BayText(Bays(ring)));

            // An isolated column inside the first bay is its own face -> an opening in that bay.
            var island = new List<List<double[]>> { Rect(2000, 3000, 2600, 3600) };
            Check("isolated column becomes an opening of the bay around it", "31.68m2/1 31.68m2/0", BayText(Bays(ring, island)));

            // Nested: a beam ring standing inside a big bay, a column inside the inner ring.
            // The column belongs to the smallest bay around it (the inner one), not the big one.
            var outer = new List<List<double[]>> { Rect(0, 0, 20000, 20000), Rect(400, 400, 19600, 19600) };
            var inner = new List<List<double[]>> { Rect(5000, 5000, 10000, 10000), Rect(5400, 5400, 9600, 9600) };
            var post = new List<List<double[]>> { Rect(7000, 7000, 7600, 7600) };
            Check("nested: inner ring is an opening of the big bay, column goes to the inner bay",
                "368.64m2/1 17.64m2/1", BayText(Bays(outer, inner, post)));
            Check("order of faces does not matter", "31.68m2/1 31.68m2/0", BayText(Bays(island, ring)));

            // A ring with no hole: beams that never close -> no bay.
            Check("no holes -> no bays", "", BayText(Bays(new List<List<double[]>> { Rect(0, 0, 10000, 400) })));

            // A second, separate building: its holes are bays too; it is not an opening of anything.
            var second = new List<List<double[]>> { Rect(20000, 0, 26000, 6000), Rect(20400, 400, 25600, 5600) };
            Check("separate ring is not an opening; its hole is a bay", "31.68m2/0 31.68m2/0 27.04m2/0", BayText(Bays(ring, second)));

            // Revit can return ONE face with TWO outer loops (two rings side by side), loops in any
            // order: the largest loop is not "the" outer one. Holes are loops inside another loop.
            var twoRingsOneFace = new List<List<double[]>>
            {
                Rect(20400, 400, 25600, 5600),   // hole of the small ring, listed first
                Rect(0, 0, 10000, 8000),         // big ring
                Rect(20000, 0, 26000, 6000),     // small ring
                Rect(400, 400, 4800, 7600),      // hole of the big ring
            };
            Check("one face, two outer loops in any order -> both holes are bays", "27.04m2/0 31.68m2/0", BayText(Bays(twoRingsOneFace)));

            // Existing floor cut in two by a beam: one top face, two outer loops (2026-12-06 TEST.rvt).
            var floorTop = new List<List<double[]>> { Rect(-6383, -3300, 5017, 700), Rect(-6383, 1100, 5017, 4400) };
            Check("point in the smaller of two outer loops is on the face", true, OnFace(P(-1018, 3700), floorTop));
            Check("point in the larger outer loop is on the face", true, OnFace(P(-1018, -2460), floorTop));
            Check("point in the gap between them is not", false, OnFace(P(-1018, 900), floorTop));
            var withOpening = new List<List<double[]>> { Rect(0, 0, 6000, 4000), Rect(2000, 1000, 3000, 2000) };
            Check("point in a floor opening is not on the face", false, OnFace(P(2500, 1500), withOpening));
        }

        // ---------- CleanLoopMm ----------

        private static void CleanChecks()
        {
            Console.WriteLine("CleanLoopMm");
            var collinear = Clean(5, P(0, 0), P(3000, 0), P(6000, 0), P(6000, 4000), P(0, 4000));
            Check("collinear vertex removed", "[[0, 0], [6000, 0], [6000, 4000], [0, 4000]]", Fmt(collinear));

            var dup = Clean(5, P(0, 0), P(6000, 0), P(6002, 0.5), P(6000, 4000), P(0, 4000), P(0, 0.4));
            Check("near-duplicate vertices (incl. wrap-around) removed", 4, dup.Count);

            var sliver = Clean(5, P(0, 0), P(6000, 0), P(0, 0.1));
            Check("degenerate loop -> empty", 0, sliver.Count);
        }

        // ---------- LoopAreaMm2 / InteriorPointMm / PointInPolygonMm ----------

        private static void AreaAndInteriorChecks()
        {
            Console.WriteLine("LoopAreaMm2 / InteriorPointMm / PointInPolygonMm");
            var rect = L(P(0, 0), P(6000, 0), P(6000, 4000), P(0, 4000));
            Check("area of 6 x 4 m", 24e6, Area(rect));
            Check("area ignores orientation", 24e6, Area(rect.AsEnumerable().Reverse().ToList()));

            Check("centre is inside", true, Inside(P(3000, 2000), rect));
            Check("point outside is outside", false, Inside(P(7000, 2000), rect));

            // U shape: its centroid lies in the notch, outside the polygon.
            var u = L(P(0, 0), P(6000, 0), P(6000, 6000), P(4000, 6000), P(4000, 2000), P(2000, 2000), P(2000, 6000), P(0, 6000));
            var ip = Interior(u);
            Check("interior point of a U is inside the U", true, Inside(ip, u));
            Check("interior point of a rectangle is inside it", true, Inside(Interior(rect), rect));
        }
    }
}
