using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using RevitMCP.Tests;

namespace RevitMCP.Tests.WallTopFit
{
    /// <summary>
    /// Exercises the pure decisions behind adjust_wall_tops_to_structure: where along a wall
    /// the upward rays are fired, how the per-station undersides become one target top
    /// (uniform / mixed beam-and-slab / partial / nothing above), and how that target is written
    /// as top constraint + top offset.
    ///
    /// What needs a live model is NOT covered: the rays themselves (ReferenceIntersector,
    /// linked models), reading the wall's base/top parameters and writing them, attached tops.
    /// Those are checked by hand in Revit.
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

            StationChecks();
            PickHitChecks();
            TargetChecks();
            PlanChecks();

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
            if (value is double d) return Math.Round(d, 6).ToString("0.######", CultureInfo.InvariantCulture);
            if (value is IEnumerable en)
                return "[" + string.Join(", ", en.Cast<object>().Select(Fmt)) + "]";
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private static List<double> Stations(double lengthMm) => (List<double>)Invoke("WallTopStationFractions", lengthMm);

        private static Tuple<int, string> Pick(double minZ, double maxZ, params (double z, string kind)[] hits) =>
            (Tuple<int, string>)Invoke("PickStationHit", hits.Select(h => Tuple.Create(h.z, h.kind)).ToList(), minZ, maxZ);

        private static Tuple<double?, string> Target(double tol, params double?[] undersides) =>
            (Tuple<double?, string>)Invoke("ResolveWallTopTargetMm", undersides.ToList(), tol);

        private static Tuple<double?, double> Plan(double targetMm, double baseMm, double? currentTopLevelMm, params double[] levels) =>
            (Tuple<double?, double>)Invoke("PlanWallTop", targetMm, baseMm, currentTopLevelMm, levels.ToList());

        // ---------- WallTopStationFractions ----------

        private static void StationChecks()
        {
            Console.WriteLine("WallTopStationFractions");
            Check("short wall -> one ray at the middle", new List<double> { 0.5 }, Stations(400));
            Check("3 m wall -> 3 rays, ends inset 150 mm", new List<double> { 0.05, 0.5, 0.95 }, Stations(3000));
            Check("6 m wall -> 5 rays (about every 1.5 m)", 5, Stations(6000).Count);
            Check("long wall capped at 9 rays", 9, Stations(30000).Count);
            Check("long wall still covers both ends", true, Stations(30000).First() < 0.01 && Stations(30000).Last() > 0.99);
            Check("zero length rejected", true, ThrowsArgument("WallTopStationFractions", 0.0));
        }

        // ---------- PickStationHit ----------

        private static void PickHitChecks()
        {
            Console.WriteLine("PickStationHit");
            // Hits are (absolute z in mm, kind), in whatever order the intersector returned them.
            var beam = Pick(1500, 8000, (4000, "beam"), (3200, "beam"));
            Check("nearest in-range hit wins (beam underside, not its top)", "beam", beam.Item2);
            Check("index points at that hit", 1, beam.Item1);

            var belowMin = Pick(1500, 8000, (150, "floor"), (3850, "floor"));
            Check("hit under minZ (the slab the wall stands on) is ignored", 1, belowMin.Item1);

            Check("hit above maxZ -> none", "none", Pick(1500, 3000, (3200, "beam")).Item2);
            Check("no hits -> none, index -1", -1, Pick(1500, 8000).Item1);

            // TEST.rvt 2026-12-04: wall ends sit in a 75x60 column that cuts the beam above,
            // so the ray from inside the column only exits through the column's top face.
            // That station must be skipped, not counted as "nothing above" (false partial).
            var inColumn = Pick(1500, 8000, (4000, "column"));
            Check("station inside a column -> column", "column", inColumn.Item2);

            var beamThenColumn = Pick(1500, 8000, (4000, "column"), (3200, "beam"));
            Check("beam below an upper-storey column still wins", "beam", beamThenColumn.Item2);

            Check("min above max rejected", true, ThrowsArgument("PickStationHit", new List<Tuple<double, string>>(), 3000.0, 1500.0));
        }

        // ---------- ResolveWallTopTargetMm ----------

        private static void TargetChecks()
        {
            Console.WriteLine("ResolveWallTopTargetMm");
            var uniform = Target(5, 2800, 2802, 2800);
            Check("same underside everywhere -> uniform, the highest", "uniform", uniform.Item2);
            Check("uniform target", 2802.0, uniform.Item1);

            // Beam crossing over the middle of a wall that otherwise stands under the slab.
            var mixed = Target(5, 3000, 2400, 3000);
            Check("beam over part of the wall -> mixed", "mixed", mixed.Item2);
            Check("mixed -> slab bottom (highest), beam is cut by a later join", 3000.0, mixed.Item1);

            var partial = Target(5, 3000, null, 3000);
            Check("a station with nothing above -> partial", "partial", partial.Item2);
            Check("partial still uses the hits it has", 3000.0, partial.Item1);

            var none = Target(5, null, null);
            Check("nothing above at all -> noStructure", "noStructure", none.Item2);
            Check("noStructure has no target", null, none.Item1);

            Check("empty station list rejected", true, ThrowsArgument("ResolveWallTopTargetMm", new List<double?>(), 5.0));
        }

        // ---------- PlanWallTop ----------

        private static void PlanChecks()
        {
            Console.WriteLine("PlanWallTop");
            // Wall based on 1F (0), top constrained to 2F (3500), slab bottom at 3350.
            var keep = Plan(3350, 0, 3500, 0, 3500, 7000);
            Check("existing top level is kept", 3500.0, keep.Item1);
            Check("offset = target - top level", -150.0, keep.Item2);

            // Unconnected wall: pick the highest level above the base that is not above the target.
            var unconnected = Plan(6800, 3500, null, 0, 3500, 7000);
            Check("unconnected wall gets the highest level at or below the target", 3500.0, unconnected.Item1);
            Check("offset from that level", 3300.0, unconnected.Item2);

            // Unconnected wall on the base level with no level between base and target:
            // the base level itself is a valid top constraint (offset = full height).
            var onBase = Plan(2900, 0, null, 0, 3500);
            Check("no level between base and target -> base level", 0.0, onBase.Item1);
            Check("offset = full height", 2900.0, onBase.Item2);

            // No level at or below the target at all (base below the lowest level).
            var noLevel = Plan(2900, -500, null, 0.0 + 3500);
            Check("no level at or below target -> unconnected (null level)", null, noLevel.Item1);
            Check("unconnected height = target - base", 3400.0, noLevel.Item2);

            Check("target not above base rejected", true, ThrowsArgument("PlanWallTop", 100.0, 200.0, (double?)null, new List<double> { 0 }));
        }
    }
}
