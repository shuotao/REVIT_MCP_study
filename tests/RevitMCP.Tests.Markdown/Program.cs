using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using RevitMCP.Tests;

namespace RevitMCP.Tests.Markdown
{
    /// <summary>
    /// Exercises the inline Markdown tokenizer behind the built-in AI assistant pane:
    /// which spans become code / bold / italic / plain text, and what text each span shows.
    ///
    /// The case that prompted it: a model answering with a table of levels wrote
    /// C1D1\_B3FL (a standard Markdown escape), and the pane printed the backslash.
    ///
    /// What needs WPF is NOT covered: turning tokens into Runs, fonts and colours, block-level
    /// parsing (headings, lists, tables). Those are checked by eye in the pane.
    ///
    /// Reached by reflection because the tokenizer is internal to the add-in assembly.
    /// Exit code 0 = every check passed.
    /// </summary>
    internal static class Program
    {
        private static int _failures;
        private static int _checks;
        private static MethodInfo _tokenize;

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
            Assembly addin = typeof(RevitMCP.Core.CommandExecutor).Assembly;
            Console.WriteLine($"[harness] target: {addin.Location}");
            Console.WriteLine();

            Type tokenizer = addin.GetType("RevitMCP.UI.MarkdownInlineTokenizer");
            if (tokenizer == null) throw new Exception("type not found: RevitMCP.UI.MarkdownInlineTokenizer");
            _tokenize = tokenizer.GetMethod("Tokenize", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            if (_tokenize == null) throw new Exception("method not found: MarkdownInlineTokenizer.Tokenize");

            EscapeChecks();
            CodeSpanChecks();
            EmphasisChecks();
            RegressionChecks();

            Console.WriteLine();
            Console.WriteLine($"[harness] {_checks - _failures}/{_checks} checks passed");
            if (_failures > 0)
                Console.WriteLine($"[harness] FAILED: {_failures} check(s)");
            return _failures == 0 ? 0 : 1;
        }

        // ---------- helpers ----------

        /// <summary>Tokens rendered as "Kind:text" joined by " | ", so a failure shows the whole split.</summary>
        private static string Tokens(string input)
        {
            var parts = new List<string>();
            foreach (object token in (IEnumerable)_tokenize.Invoke(null, new object[] { input }))
            {
                Type t = token.GetType();
                object kind = t.GetProperty("Key").GetValue(token);
                object text = t.GetProperty("Value").GetValue(token);
                parts.Add($"{kind}:{text}");
            }
            return string.Join(" | ", parts);
        }

        private static void Check(string label, string input, string expected)
        {
            _checks++;
            string actual = Tokens(input);
            if (actual == expected)
            {
                Console.WriteLine($"  PASS  {label}");
                return;
            }
            _failures++;
            Console.WriteLine($"  FAIL  {label}");
            Console.WriteLine($"        input    {input}");
            Console.WriteLine($"        expected {expected}");
            Console.WriteLine($"        actual   {actual}");
        }

        // ---------- checks ----------

        private static void EscapeChecks()
        {
            Console.WriteLine("[escapes]");
            Check("escaped underscore shows the underscore only", @"C1D1\_B3FL", "Text:C1D1_B3FL");
            Check("escaped asterisks do not start italic", @"\*not italic\*", "Text:*not italic*");
            Check("escaped backslash shows one backslash", @"a\\b", @"Text:a\b");
            Check("backslash before a letter is kept (Windows path)", @"C:\Users\x", @"Text:C:\Users\x");
            Check("backslash before a CJK character is kept", @"中\文", @"Text:中\文");
            Check("trailing backslash is kept", @"x\", @"Text:x\");
            Check("escaped backtick does not open a code span", @"\`a\`", "Text:`a`");
        }

        private static void CodeSpanChecks()
        {
            Console.WriteLine("[code spans]");
            Check("backslash inside a code span is literal", @"`a\_b`", @"Code:a\_b");
            Check("text around a code span is still unescaped", @"x\_ `y\_` z\_", @"Text:x_  | Code:y\_ | Text: z_");
        }

        private static void EmphasisChecks()
        {
            Console.WriteLine("[emphasis]");
            Check("escape inside bold is unescaped", @"**C1D1\_B3FL**", "Bold:C1D1_B3FL");
            Check("escape inside italic is unescaped", @"*a\_b*", "Italic:a_b");
            Check("escaped closing asterisk does not close italic", @"*a\*", "Text:*a*");
            Check("escaped closing asterisk does not close bold", @"**a\**", "Text:**a**");
        }

        private static void RegressionChecks()
        {
            Console.WriteLine("[unchanged behaviour]");
            Check("plain text is one token", "樓層 C1D1_B3FL", "Text:樓層 C1D1_B3FL");
            Check("bold, italic and code still split",
                "a **b** c *d* e `f`",
                "Text:a  | Bold:b | Text: c  | Italic:d | Text: e  | Code:f");
            Check("double-underscore bold still works", "__b__", "Bold:b");
            Check("empty string gives no tokens", "", "");
        }
    }
}
