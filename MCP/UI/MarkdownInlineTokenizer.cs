using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace RevitMCP.UI
{
    internal enum MarkdownInlineKind
    {
        Text,
        Code,
        Bold,
        Italic
    }

    /// <summary>
    /// Splits one line of Markdown into inline spans (plain text, `code`, **bold**, *italic*).
    /// Kept free of WPF so it can be tested outside Revit; <see cref="MarkdownFlowRenderer"/>
    /// turns the tokens into Runs.
    ///
    /// Backslash escapes follow CommonMark: a backslash before an ASCII punctuation character
    /// shows that character and stops it acting as markup (so C1D1\_B3FL shows C1D1_B3FL and
    /// \*x\* is not italic). A backslash before anything else is shown as typed, and inside a
    /// code span every backslash is literal.
    /// </summary>
    internal static class MarkdownInlineTokenizer
    {
        // ASCII punctuation, the set CommonMark allows after a backslash.
        private const string EscapablePunct = @"[!-/:-@\[-`{-~]";

        // Order matters: at each position the first alternative that matches wins, so an
        // escape is consumed before it can open emphasis or a code span. The (?<!\\) on the
        // closing delimiters stops an escaped delimiter from closing bold/italic.
        private static readonly Regex InlinePattern = new Regex(
            @"(\\" + EscapablePunct + @")" +
            @"|(`[^`\r\n]+`)" +
            @"|(\*\*[^*\r\n]+(?<!\\)\*\*)" +
            @"|(__[^_\r\n]+(?<!\\)__)" +
            @"|(\*[^*\r\n]+(?<!\\)\*)",
            RegexOptions.Compiled,
            TimeSpan.FromMilliseconds(500));

        private static readonly Regex EscapeInside = new Regex(
            @"\\(" + EscapablePunct + @")",
            RegexOptions.Compiled,
            TimeSpan.FromMilliseconds(200));

        internal static List<KeyValuePair<MarkdownInlineKind, string>> Tokenize(string text)
        {
            var tokens = new List<KeyValuePair<MarkdownInlineKind, string>>();
            if (string.IsNullOrEmpty(text)) return tokens;

            MatchCollection matches;
            try
            {
                matches = InlinePattern.Matches(text);
                // Matches is lazy; force evaluation inside the try so a timeout lands here.
                _ = matches.Count;
            }
            catch (RegexMatchTimeoutException)
            {
                tokens.Add(new KeyValuePair<MarkdownInlineKind, string>(MarkdownInlineKind.Text, text));
                return tokens;
            }

            int pos = 0;
            foreach (Match m in matches)
            {
                if (m.Index > pos)
                    AddText(tokens, text.Substring(pos, m.Index - pos));

                string val = m.Value;
                if (val.StartsWith("\\", StringComparison.Ordinal))
                {
                    AddText(tokens, val.Substring(1));
                }
                else if (val.StartsWith("`", StringComparison.Ordinal))
                {
                    tokens.Add(new KeyValuePair<MarkdownInlineKind, string>(
                        MarkdownInlineKind.Code, val.Substring(1, val.Length - 2)));
                }
                else if (val.StartsWith("**", StringComparison.Ordinal) || val.StartsWith("__", StringComparison.Ordinal))
                {
                    tokens.Add(new KeyValuePair<MarkdownInlineKind, string>(
                        MarkdownInlineKind.Bold, Unescape(val.Substring(2, val.Length - 4))));
                }
                else
                {
                    tokens.Add(new KeyValuePair<MarkdownInlineKind, string>(
                        MarkdownInlineKind.Italic, Unescape(val.Substring(1, val.Length - 2))));
                }

                pos = m.Index + m.Length;
            }

            if (pos < text.Length)
                AddText(tokens, text.Substring(pos));

            return tokens;
        }

        /// <summary>Appends plain text, merging with a preceding plain-text token.</summary>
        private static void AddText(List<KeyValuePair<MarkdownInlineKind, string>> tokens, string text)
        {
            int last = tokens.Count - 1;
            if (last >= 0 && tokens[last].Key == MarkdownInlineKind.Text)
                tokens[last] = new KeyValuePair<MarkdownInlineKind, string>(MarkdownInlineKind.Text, tokens[last].Value + text);
            else
                tokens.Add(new KeyValuePair<MarkdownInlineKind, string>(MarkdownInlineKind.Text, text));
        }

        private static string Unescape(string text)
        {
            try
            {
                return EscapeInside.Replace(text, "$1");
            }
            catch (RegexMatchTimeoutException)
            {
                return text;
            }
        }
    }
}
