using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using RevitMCP.Tests;

namespace RevitMCP.Tests.OpeningMarks
{
    /// <summary>
    /// Exercises the pure decisions behind renumber_opening_type_marks (門窗類型標記依尺寸重編):
    /// which prefix a type gets (D / W / DW by keyword), the categories argument, and how marks
    /// are numbered inside each prefix (width ascending, then height, then type name).
    ///
    /// What needs a live model is NOT covered: reading type width/height parameters, counting
    /// instances, writing the Type Mark and reading it back. Those are checked by hand in Revit.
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

            PrefixChecks();
            KeywordChecks();
            CategoryChecks();
            AssignChecks();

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

        // The executor's own default (dwKeywords not given), so the prefix checks exercise what callers get.
        private static List<string> DefaultKeywords => Keywords(null);

        private static List<string> Keywords(JToken token) => (List<string>)Invoke("ResolveOpeningDwKeywords", new object[] { token });

        private static string Prefix(string category, string family, string type, List<string> keywords = null) =>
            (string)Invoke("OpeningMarkPrefix", category, family, type, keywords ?? DefaultKeywords, "D", "W", "DW");

        private static List<string> Categories(JToken token) => (List<string>)Invoke("ResolveOpeningCategories", token);

        private static List<string> Assign(int start, params (string prefix, double w, double h, string name)[] types) =>
            (List<string>)Invoke("AssignOpeningMarks",
                types.Select(t => Tuple.Create(t.prefix, t.w, t.h, t.name)).ToList(), start);

        // ---------- OpeningMarkPrefix ----------

        private static void PrefixChecks()
        {
            Console.WriteLine("OpeningMarkPrefix");
            Check("door -> D", "D", Prefix("door", "單扇門", "90x210"));
            Check("window -> W", "W", Prefix("window", "推射窗", "120x150"));
            Check("keyword in family name -> DW (door category)", "DW", Prefix("door", "門連窗-單開", "150x210"));
            Check("keyword in type name -> DW (window category)", "DW", Prefix("window", "固定窗", "門連窗 180x240"));
            Check("custom keyword list, case-insensitive", "DW", Prefix("door", "Door-Window Combo", "A", new List<string> { "door-window" }));
            Check("empty keyword never matches", "D", Prefix("door", "單扇門", "90x210", new List<string> { "" }));
            Check("unknown category rejected", true, ThrowsArgument("OpeningMarkPrefix", "wall", "x", "y", DefaultKeywords, "D", "W", "DW"));

            // Default "DW" (user choice 2026-12-07): an ASCII keyword must not touch an ASCII letter on
            // either side, so DW2 / dw-6 / 門DW match but Sandwich / Shadow do not. Non-ASCII keywords
            // (門連窗) keep plain substring matching.
            Check("default DW: family DW2 -> DW (window category)", "DW", Prefix("window", "DW2", "DW2"));
            Check("default DW: digit or hyphen after is fine, case-insensitive", "DW", Prefix("door", "單開門", "dw-6"));
            Check("default DW: CJK neighbours are fine", "DW", Prefix("door", "門DW連", "A"));
            Check("default DW: Sandwich is not DW", "D", Prefix("door", "Sandwich Panel Door", "90x210"));
            Check("default DW: SHADOW is not DW", "W", Prefix("window", "SHADOW BOX", "120x150"));
            Check("default DW: a letter right after blocks it (DWG)", "D", Prefix("door", "DWG 匯入門", "90x210"));
            Check("default DW: a letter right before blocks it (XDW-1)", "W", Prefix("window", "固定窗", "XDW-1"));
            Check("default DW: a standalone DW after a Sandwich still matches", "DW", Prefix("door", "Sandwich", "Sandwich DW3"));
            Check("non-ASCII keyword keeps substring match next to a letter", "DW", Prefix("door", "單開門連窗A", "x"));
            Check("custom ASCII keyword inside a longer word does not match", "D",
                Prefix("door", "Outdoor-Windows", "x", new List<string> { "door-window" }));
        }

        // ---------- ResolveOpeningDwKeywords ----------

        private static void KeywordChecks()
        {
            Console.WriteLine("ResolveOpeningDwKeywords");
            Check("missing -> 門連窗 and DW", new List<string> { "門連窗", "DW" }, Keywords(null));
            Check("explicit list replaces the default, blanks dropped", new List<string> { "X" }, Keywords(new JArray("X", "")));
            Check("explicit empty list -> no keywords", new List<string>(), Keywords(new JArray()));
        }

        // ---------- ResolveOpeningCategories ----------

        private static void CategoryChecks()
        {
            Console.WriteLine("ResolveOpeningCategories");
            Check("missing -> door and window", new List<string> { "door", "window" }, Categories(null));
            Check("case-insensitive, canonical order", new List<string> { "door", "window" }, Categories(new JArray("Window", "DOOR")));
            Check("window only", new List<string> { "window" }, Categories(new JArray("window")));
            Check("unknown rejected", true, ThrowsArgument("ResolveOpeningCategories", new JArray("wall")));
            Check("empty rejected", true, ThrowsArgument("ResolveOpeningCategories", new JArray()));
        }

        // ---------- AssignOpeningMarks ----------

        private static void AssignChecks()
        {
            Console.WriteLine("AssignOpeningMarks");
            // Input order is the model's order; marks come back in the same order.
            var marks = Assign(1,
                ("W", 1800, 1500, "W-c"),
                ("W", 900, 1200, "W-a"),
                ("D", 900, 2100, "D-a"),
                ("W", 1800, 1200, "W-b"),
                ("DW", 2400, 2400, "DW-a"),
                ("D", 1000, 2100, "D-b"));
            Check("narrowest first, same width -> lower first; each prefix counts on its own",
                new List<string> { "W3", "W1", "D1", "W2", "DW1", "D2" }, marks);

            // Same size: ordered by type name, ordinal.
            Check("same size -> by type name", new List<string> { "W2", "W1" },
                Assign(1, ("W", 900, 1200, "B"), ("W", 900, 1200, "A")));

            // Sub-millimetre noise from feet conversion must not split equal widths.
            Check("widths equal to the millimetre count as equal (then height decides)", new List<string> { "W2", "W1" },
                Assign(1, ("W", 899.9996, 1500, "A"), ("W", 900.0004, 1200, "B")));

            Check("start number honoured", new List<string> { "D5", "D6" }, Assign(5, ("D", 800, 2100, "a"), ("D", 900, 2100, "b")));
            Check("start number below 1 rejected", true,
                ThrowsArgument("AssignOpeningMarks", new List<Tuple<string, double, double, string>>(), 0));
            Check("empty input -> empty", new List<string>(), Assign(1));
        }
    }
}
