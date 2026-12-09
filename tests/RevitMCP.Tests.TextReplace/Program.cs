using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using RevitMCP.Tests;

namespace RevitMCP.Tests.TextReplace
{
    /// <summary>
    /// Exercises the pure logic behind replace_text: which targets are accepted, where the
    /// matches are (substring vs whole-text, case), and what the text becomes after replacing.
    ///
    /// What needs a live model is NOT covered: collecting TextNotes and Rooms, writing through
    /// FormattedText so formatting outside the match survives, Room name/number setters, and
    /// duplicate room numbers. Those are checked by hand in Revit.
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

            TargetChecks();
            MatchChecks();
            ApplyChecks();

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
            // Exactly ArgumentException: a subclass (ArgumentOutOfRangeException from a negative
            // StringBuilder.Append count) would mean the guard is missing and something else broke.
            catch (TargetInvocationException tie) when (tie.InnerException?.GetType() == typeof(ArgumentException))
            {
                return true;
            }
        }

        private static void Check(string label, object expected, object actual)
        {
            _checks++;
            bool ok = Equals(expected, actual) || (Fmt(expected) == Fmt(actual) && expected is IEnumerable && actual is IEnumerable);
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
            if (value is string s) return "\"" + s.Replace("\r", "\\r").Replace("\n", "\\n") + "\"";
            if (value is int[] pair) return "[" + string.Join(",", pair) + "]";
            if (value is IEnumerable en)
                return "[" + string.Join(", ", en.Cast<object>().Select(Fmt)) + "]";
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private static List<int[]> Matches(string text, string find, bool matchCase, bool wholeMatch) =>
            (List<int[]>)Invoke("FindTextMatches", text, find, matchCase, wholeMatch);

        private static List<int[]> Spans(params int[] startLen)
        {
            var list = new List<int[]>();
            for (int i = 0; i < startLen.Length; i += 2) list.Add(new[] { startLen[i], startLen[i + 1] });
            return list;
        }

        private static string Apply(string text, List<int[]> matches, string replace) =>
            (string)Invoke("ApplyTextMatches", text, matches, replace);

        // ---------- ResolveReplaceTargets ----------

        private static void TargetChecks()
        {
            Console.WriteLine("ResolveReplaceTargets");
            Check("omitted -> all three", new List<string> { "textNote", "roomName", "roomNumber" },
                Invoke("ResolveReplaceTargets", (JToken)null));
            Check("subset kept in canonical order", new List<string> { "textNote", "roomName" },
                Invoke("ResolveReplaceTargets", new JArray("roomName", "textNote")));
            Check("case-insensitive, duplicates collapse", new List<string> { "roomNumber" },
                Invoke("ResolveReplaceTargets", new JArray("RoomNumber", "roomnumber")));
            Check("unknown target rejected", true, ThrowsArgument("ResolveReplaceTargets", new JArray("sheetName")));
            Check("empty array rejected", true, ThrowsArgument("ResolveReplaceTargets", new JArray()));
        }

        // ---------- FindTextMatches ----------

        private static void MatchChecks()
        {
            Console.WriteLine("FindTextMatches");
            Check("substring: every occurrence", Spans(0, 2, 3, 2), Matches("客廳與客廳走道", "客廳", false, false));
            Check("no match -> empty", Spans(), Matches("臥室", "客廳", false, false));
            Check("ignore case by default", Spans(0, 6, 7, 6), Matches("Living living", "living", false, false));
            Check("matchCase", Spans(7, 6), Matches("Living living", "living", true, false));
            Check("non-overlapping, left to right", Spans(0, 2), Matches("aaa", "aa", false, false));
            Check("wholeMatch: whole text equal", Spans(0, 2), Matches("客廳", "客廳", false, true));
            Check("wholeMatch: trailing paragraph break ignored (TextNote ends with \\r)", Spans(0, 2), Matches("客廳\r", "客廳", false, true));
            Check("wholeMatch: longer text is not a match", Spans(), Matches("客廳走道", "客廳", false, true));
            Check("wholeMatch honours matchCase", Spans(), Matches("LIVING", "living", true, true));
            Check("empty find rejected", true, ThrowsArgument("FindTextMatches", "abc", "", false, false));
        }

        // ---------- ApplyTextMatches ----------

        private static void ApplyChecks()
        {
            Console.WriteLine("ApplyTextMatches");
            Check("replace every match", "臥室與臥室走道", Apply("客廳與客廳走道", Spans(0, 2, 3, 2), "臥室"));
            Check("replacement containing the find text does not cascade", "大客廳與大客廳走道", Apply("客廳與客廳走道", Spans(0, 2, 3, 2), "大客廳"));
            Check("empty replacement deletes", "與走道", Apply("客廳與客廳走道", Spans(0, 2, 3, 2), ""));
            Check("no matches -> unchanged", "臥室", Apply("臥室", Spans(), "X"));
            Check("trailing \\r kept on whole match", "臥室\r", Apply("客廳\r", Spans(0, 2), "臥室"));
            Check("matches must not overlap", true, ThrowsArgument("ApplyTextMatches", "abcdef", Spans(0, 3, 2, 2), "x"));
        }
    }
}
