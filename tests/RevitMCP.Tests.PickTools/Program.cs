using System;
using System.Collections;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using RevitMCP.Tests;

namespace RevitMCP.Tests.PickTools
{
    /// <summary>
    /// Exercises the pure decision logic behind pick_points and pick_elements: argument
    /// parsing, which views can host a picked point, how a pick session is summarised, unit
    /// conversion, and category-name resolution.
    ///
    /// The interactive part — Selection.PickPoint / PickObject(s) waiting on the user inside
    /// Revit — needs a live UI session and is NOT covered here. It is verified by hand in
    /// Revit and is not claimed to be tested by this harness.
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

            PointCountChecks();
            ModeChecks();
            ViewSupportChecks();
            StatusChecks();
            UnitChecks();
            CategoryParseChecks();

            Console.WriteLine();
            Console.WriteLine($"[harness] {_checks - _failures}/{_checks} checks passed");
            if (_failures > 0)
                Console.WriteLine($"[harness] FAILED: {_failures} check(s)");
            return _failures == 0 ? 0 : 1;
        }

        // ---------- reflection helpers ----------

        private static MethodInfo M(string name)
        {
            var method = _executor.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
            if (method == null) throw new Exception($"method not found: {name}");
            return method;
        }

        private static object Invoke(string name, params object[] args) => M(name).Invoke(null, args);

        /// <summary>Runs the call and reports whether it threw ArgumentException.</summary>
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

        private static void Check(string label, object expected, object actual)
        {
            _checks++;
            bool ok = Equals(expected, actual);
            if (!ok && expected is double e && actual is double a) ok = Math.Abs(e - a) < 1e-9;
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
            if (value is double d) return d.ToString("G17", CultureInfo.InvariantCulture);
            if (value is IEnumerable en && !(value is string))
                return "[" + string.Join(", ", en.Cast<object>().Select(Fmt)) + "]";
            return value.ToString();
        }

        // ---------- ResolvePickPointCount ----------

        private static void PointCountChecks()
        {
            Console.WriteLine("ResolvePickPointCount");
            var max = (int)_executor.GetField("PickPointsMaxCount", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            Check("max count constant matches the TS schema maximum", 100, max);

            Check("omitted count = pick until ESC (0)", 0, Invoke("ResolvePickPointCount", (JToken)null));
            Check("JSON null count = pick until ESC (0)", 0, Invoke("ResolvePickPointCount", JValue.CreateNull()));
            Check("count 1", 1, Invoke("ResolvePickPointCount", new JValue(1)));
            Check("count at max", 100, Invoke("ResolvePickPointCount", new JValue(100)));
            Check("count 0 rejected", true, ThrowsArgument("ResolvePickPointCount", new JValue(0)));
            Check("negative count rejected", true, ThrowsArgument("ResolvePickPointCount", new JValue(-3)));
            Check("count above max rejected", true, ThrowsArgument("ResolvePickPointCount", new JValue(101)));
            Check("fractional count rejected", true, ThrowsArgument("ResolvePickPointCount", new JValue(2.5)));
            Check("string count rejected", true, ThrowsArgument("ResolvePickPointCount", new JValue("3")));
        }

        // ---------- ResolvePickMultiple ----------

        private static void ModeChecks()
        {
            Console.WriteLine("ResolvePickMultiple");
            Check("omitted mode = single", false, Invoke("ResolvePickMultiple", (JToken)null));
            Check("single", false, Invoke("ResolvePickMultiple", new JValue("single")));
            Check("multiple", true, Invoke("ResolvePickMultiple", new JValue("multiple")));
            Check("mode is case-insensitive", true, Invoke("ResolvePickMultiple", new JValue("Multiple")));
            Check("unknown mode rejected", true, ThrowsArgument("ResolvePickMultiple", new JValue("rectangle")));
        }

        // ---------- PickPointViewProblem ----------

        private static void ViewSupportChecks()
        {
            Console.WriteLine("PickPointViewProblem");
            Check("floor plan is fine", null, Invoke("PickPointViewProblem", ViewType.FloorPlan, false));
            Check("ceiling plan is fine", null, Invoke("PickPointViewProblem", ViewType.CeilingPlan, false));
            Check("structural plan is fine", null, Invoke("PickPointViewProblem", ViewType.EngineeringPlan, false));
            Check("area plan is fine", null, Invoke("PickPointViewProblem", ViewType.AreaPlan, false));
            Check("section is fine", null, Invoke("PickPointViewProblem", ViewType.Section, false));
            Check("elevation is fine", null, Invoke("PickPointViewProblem", ViewType.Elevation, false));
            Check("drafting view is fine", null, Invoke("PickPointViewProblem", ViewType.DraftingView, false));
            Check("3D with a work plane is fine", null, Invoke("PickPointViewProblem", ViewType.ThreeD, true));
            Check("3D without a work plane is refused", true, Invoke("PickPointViewProblem", ViewType.ThreeD, false) is string);
            Check("schedule is refused", true, Invoke("PickPointViewProblem", ViewType.Schedule, false) is string);
            Check("project browser is refused", true, Invoke("PickPointViewProblem", ViewType.ProjectBrowser, false) is string);
        }

        // ---------- PickSessionStatus ----------

        private static void StatusChecks()
        {
            Console.WriteLine("PickSessionStatus");
            // requested = 0 means "until ESC": ESC is the normal way to finish.
            Check("until-ESC with points = complete", "complete", Invoke("PickSessionStatus", 0, 3, true));
            Check("until-ESC with no points = cancelled", "cancelled", Invoke("PickSessionStatus", 0, 0, true));
            Check("fixed count reached = complete", "complete", Invoke("PickSessionStatus", 2, 2, false));
            Check("fixed count, ESC midway = partial", "partial", Invoke("PickSessionStatus", 3, 1, true));
            Check("fixed count, ESC before first = cancelled", "cancelled", Invoke("PickSessionStatus", 3, 0, true));
        }

        // ---------- FeetToMmRounded ----------

        private static void UnitChecks()
        {
            Console.WriteLine("FeetToMmRounded");
            Check("1 ft = 304.8 mm", 304.8, Invoke("FeetToMmRounded", 1.0));
            Check("negative feet", -609.6, Invoke("FeetToMmRounded", -2.0));
            Check("rounded to 2 decimals", 0.03, Invoke("FeetToMmRounded", 0.0001));
        }

        // ---------- TryParseBuiltInCategory ----------

        private static void CategoryParseChecks()
        {
            Console.WriteLine("TryParseBuiltInCategory");
            Check("OST_ name", BuiltInCategory.OST_Walls, Invoke("TryParseBuiltInCategory", "OST_Walls"));
            Check("bare English name", BuiltInCategory.OST_Walls, Invoke("TryParseBuiltInCategory", "Walls"));
            Check("case-insensitive", BuiltInCategory.OST_Doors, Invoke("TryParseBuiltInCategory", "doors"));
            Check("surrounding spaces ignored", BuiltInCategory.OST_Rooms, Invoke("TryParseBuiltInCategory", "  Rooms "));
            Check("localized name not parsed here (resolved against the document)", null, Invoke("TryParseBuiltInCategory", "牆"));
            Check("numeric string not accepted as an enum value", null, Invoke("TryParseBuiltInCategory", "-2000011"));
            Check("empty string", null, Invoke("TryParseBuiltInCategory", ""));
        }
    }
}
