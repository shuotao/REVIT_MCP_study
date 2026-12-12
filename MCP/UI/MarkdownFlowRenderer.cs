using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

using WpfColor = System.Windows.Media.Color;

namespace RevitMCP.UI
{
    /// <summary>
    /// 輕量級 Markdown → WPF FlowDocument 渲染器（零外部依賴）。
    /// 支援標題、粗體/斜體/行內程式碼、程式碼區塊、項目清單、引言、分隔線與 Markdown 表格。
    /// </summary>
    internal static class MarkdownFlowRenderer
    {
        private static readonly FontFamily MonoFont = new FontFamily("Consolas, Courier New");
        private static readonly Brush CodeInlineBg = Freeze("#EEF2F7");
        private static readonly Brush CodeBlockBg = Freeze("#1E293B");
        private static readonly Brush CodeBlockFg = Freeze("#E2E8F0");
        private static readonly Brush QuoteBg = Freeze("#F4F8FC");
        private static readonly Brush TableHeaderBg = Freeze("#EDF4FB");
        private static readonly Brush TableBorderBrush = Freeze("#D5E1EE");

        private static readonly Regex InlinePattern = new Regex(
            @"(`[^`\r\n]+`)|(\*\*[^*\r\n]+\*\*)|(__[^_\r\n]+__)|(\*[^*\r\n]+\*)",
            RegexOptions.Compiled,
            TimeSpan.FromMilliseconds(500));

        private static readonly Regex OrderedListPattern = new Regex(
            @"^\s*(\d+)\.\s+(.*)$",
            RegexOptions.Compiled,
            TimeSpan.FromMilliseconds(200));

        public static FlowDocument Render(string markdown)
        {
            var doc = new FlowDocument
            {
                FontFamily = CameraManagerTheme.UiFont,
                FontSize = CameraManagerTheme.BodyFontSize,
                Foreground = CameraManagerTheme.Text,
                PagePadding = new Thickness(0),
                TextAlignment = TextAlignment.Left
            };

            if (string.IsNullOrEmpty(markdown))
                return doc;

            // 超長內容直接以純文字段落顯示，避免 WPF FlowDocument 排版卡住 UI 執行緒
            if (markdown.Length > 60000)
            {
                doc.Blocks.Add(new Paragraph(new Run(markdown)) { Margin = new Thickness(0) });
                return doc;
            }

            string[] lines = markdown.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            int i = 0;

            while (i < lines.Length)
            {
                string line = lines[i];
                string trimmed = line.Trim();

                // 空行跳過
                if (trimmed.Length == 0)
                {
                    i++;
                    continue;
                }

                // 1. 圍欄程式碼區塊 ```
                if (trimmed.StartsWith("```", StringComparison.Ordinal))
                {
                    var codeSb = new StringBuilder();
                    i++;
                    while (i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal))
                    {
                        if (codeSb.Length > 0) codeSb.AppendLine();
                        codeSb.Append(lines[i]);
                        i++;
                    }
                    if (i < lines.Length) i++; // skip closing ```

                    var codePara = new Paragraph(new Run(codeSb.ToString()))
                    {
                        FontFamily = MonoFont,
                        FontSize = 11.2,
                        Foreground = CodeBlockFg,
                        Background = CodeBlockBg,
                        Padding = new Thickness(8, 6, 8, 6),
                        Margin = new Thickness(0, 4, 0, 6)
                    };
                    doc.Blocks.Add(codePara);
                    continue;
                }

                // 2. 水平分隔線 --- / ***
                if (trimmed == "---" || trimmed == "***" || trimmed == "___")
                {
                    var hr = new Paragraph
                    {
                        BorderBrush = CameraManagerTheme.BorderBrush,
                        BorderThickness = new Thickness(0, 0, 0, 1),
                        Margin = new Thickness(0, 6, 0, 6),
                        FontSize = 2
                    };
                    doc.Blocks.Add(hr);
                    i++;
                    continue;
                }

                // 3. 標題 # / ## / ###
                if (trimmed.StartsWith("#", StringComparison.Ordinal))
                {
                    int level = 0;
                    while (level < trimmed.Length && level < 4 && trimmed[level] == '#') level++;
                    if (level < trimmed.Length && trimmed[level] == ' ')
                    {
                        string headingText = trimmed.Substring(level + 1).Trim();
                        double size = level == 1 ? 15.5 : (level == 2 ? 14.0 : 12.8);
                        var hPara = new Paragraph
                        {
                            FontWeight = FontWeights.Bold,
                            FontSize = size,
                            Foreground = CameraManagerTheme.Text,
                            Margin = new Thickness(0, 6, 0, 4)
                        };
                        if (level <= 2)
                        {
                            hPara.BorderBrush = CameraManagerTheme.GridDivider;
                            hPara.BorderThickness = new Thickness(0, 0, 0, 1);
                            hPara.Padding = new Thickness(0, 0, 0, 2);
                        }
                        AppendInlines(hPara.Inlines, headingText);
                        doc.Blocks.Add(hPara);
                        i++;
                        continue;
                    }
                }

                // 4. 引言區塊 >
                if (trimmed.StartsWith(">", StringComparison.Ordinal))
                {
                    var qLines = new List<string>();
                    while (i < lines.Length && lines[i].Trim().StartsWith(">", StringComparison.Ordinal))
                    {
                        string q = lines[i].Trim().Substring(1).TrimStart();
                        qLines.Add(q);
                        i++;
                    }
                    var qPara = new Paragraph
                    {
                        Background = QuoteBg,
                        BorderBrush = CameraManagerTheme.Accent,
                        BorderThickness = new Thickness(3, 0, 0, 0),
                        Padding = new Thickness(8, 4, 6, 4),
                        Margin = new Thickness(0, 4, 0, 6),
                        Foreground = CameraManagerTheme.SecondaryText
                    };
                    AppendInlines(qPara.Inlines, string.Join("\n", qLines));
                    doc.Blocks.Add(qPara);
                    continue;
                }

                // 5. Markdown 表格 (| a | b |)
                if (trimmed.StartsWith("|", StringComparison.Ordinal) &&
                    i + 1 < lines.Length &&
                    IsTableSeparator(lines[i + 1]))
                {
                    var tableRows = new List<string[]>();
                    tableRows.Add(SplitTableRow(line));
                    i += 2; // 跳過表頭與分隔線
                    while (i < lines.Length && lines[i].Trim().StartsWith("|", StringComparison.Ordinal))
                    {
                        tableRows.Add(SplitTableRow(lines[i]));
                        i++;
                    }
                    doc.Blocks.Add(BuildTable(tableRows));
                    continue;
                }

                // 6. 無序清單 (- / * / •)
                if (IsUnorderedListLine(trimmed, out _))
                {
                    var list = new List
                    {
                        MarkerStyle = TextMarkerStyle.Disc,
                        Margin = new Thickness(0, 2, 0, 6),
                        Padding = new Thickness(18, 0, 0, 0)
                    };
                    while (i < lines.Length && IsUnorderedListLine(lines[i].Trim(), out string itemText))
                    {
                        var p = new Paragraph { Margin = new Thickness(0, 1, 0, 2) };
                        AppendInlines(p.Inlines, itemText);
                        list.ListItems.Add(new ListItem(p));
                        i++;
                    }
                    doc.Blocks.Add(list);
                    continue;
                }

                // 7. 有序清單 (1. 2. ...)
                if (OrderedListPattern.IsMatch(trimmed))
                {
                    var list = new List
                    {
                        MarkerStyle = TextMarkerStyle.Decimal,
                        Margin = new Thickness(0, 2, 0, 6),
                        Padding = new Thickness(20, 0, 0, 0)
                    };
                    while (i < lines.Length)
                    {
                        var m = OrderedListPattern.Match(lines[i].Trim());
                        if (!m.Success) break;
                        var p = new Paragraph { Margin = new Thickness(0, 1, 0, 2) };
                        AppendInlines(p.Inlines, m.Groups[2].Value);
                        list.ListItems.Add(new ListItem(p));
                        i++;
                    }
                    doc.Blocks.Add(list);
                    continue;
                }

                // 8. 一般段落（合併連續非特殊行）
                var paraLines = new List<string>();
                while (i < lines.Length)
                {
                    string cur = lines[i].Trim();
                    if (cur.Length == 0 ||
                        cur.StartsWith("```", StringComparison.Ordinal) ||
                        cur.StartsWith("#", StringComparison.Ordinal) ||
                        cur.StartsWith(">", StringComparison.Ordinal) ||
                        cur == "---" || cur == "***" || cur == "___" ||
                        IsUnorderedListLine(cur, out _) ||
                        OrderedListPattern.IsMatch(cur) ||
                        (cur.StartsWith("|", StringComparison.Ordinal) && i + 1 < lines.Length && IsTableSeparator(lines[i + 1])))
                    {
                        break;
                    }
                    paraLines.Add(lines[i]);
                    i++;
                }

                var para = new Paragraph { Margin = new Thickness(0, 2, 0, 5) };
                for (int pIdx = 0; pIdx < paraLines.Count; pIdx++)
                {
                    if (pIdx > 0) para.Inlines.Add(new LineBreak());
                    AppendInlines(para.Inlines, paraLines[pIdx]);
                }
                doc.Blocks.Add(para);
            }

            return doc;
        }

        private static void AppendInlines(InlineCollection target, string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            MatchCollection matches;
            try
            {
                matches = InlinePattern.Matches(text);
            }
            catch (RegexMatchTimeoutException)
            {
                target.Add(new Run(text));
                return;
            }

            int pos = 0;
            foreach (Match m in matches)
            {
                if (m.Index > pos)
                    target.Add(new Run(text.Substring(pos, m.Index - pos)));

                string val = m.Value;
                if (val.StartsWith("`", StringComparison.Ordinal))
                {
                    string inner = val.Substring(1, val.Length - 2);
                    target.Add(new Run(" " + inner + " ")
                    {
                        FontFamily = MonoFont,
                        FontSize = 11.2,
                        Background = CodeInlineBg,
                        Foreground = CameraManagerTheme.Accent
                    });
                }
                else if (val.StartsWith("**", StringComparison.Ordinal) || val.StartsWith("__", StringComparison.Ordinal))
                {
                    string inner = val.Substring(2, val.Length - 4);
                    target.Add(new Bold(new Run(inner)));
                }
                else if (val.StartsWith("*", StringComparison.Ordinal))
                {
                    string inner = val.Substring(1, val.Length - 2);
                    target.Add(new Italic(new Run(inner)));
                }
                else
                {
                    target.Add(new Run(val));
                }

                pos = m.Index + m.Length;
            }

            if (pos < text.Length)
                target.Add(new Run(text.Substring(pos)));
        }

        private static bool IsUnorderedListLine(string trimmed, out string itemText)
        {
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) ||
                trimmed.StartsWith("* ", StringComparison.Ordinal) ||
                trimmed.StartsWith("• ", StringComparison.Ordinal))
            {
                itemText = trimmed.Substring(2).Trim();
                return true;
            }
            itemText = null;
            return false;
        }

        private static bool IsTableSeparator(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return false;
            string t = line.Trim();
            if (!t.Contains("|") || !t.Contains("-")) return false;
            return t.All(c => c == '|' || c == '-' || c == ':' || c == ' ' || c == '\t');
        }

        private static string[] SplitTableRow(string line)
        {
            string t = line.Trim();
            if (t.StartsWith("|", StringComparison.Ordinal)) t = t.Substring(1);
            if (t.EndsWith("|", StringComparison.Ordinal)) t = t.Substring(0, t.Length - 1);
            return t.Split('|').Select(s => s.Trim()).ToArray();
        }

        private static Table BuildTable(List<string[]> rows)
        {
            int colCount = Math.Min(20, rows.Max(r => r.Length));
            var table = new Table
            {
                CellSpacing = 0,
                BorderBrush = TableBorderBrush,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 4, 0, 6)
            };

            for (int c = 0; c < colCount; c++)
                table.Columns.Add(new TableColumn());

            var rowGroup = new TableRowGroup();
            for (int r = 0; r < rows.Count; r++)
            {
                var tr = new TableRow();
                bool isHeader = (r == 0);
                if (isHeader) tr.Background = TableHeaderBg;

                for (int c = 0; c < colCount; c++)
                {
                    string cellText = c < rows[r].Length ? rows[r][c] : "";
                    var p = new Paragraph { Margin = new Thickness(0), FontSize = 11.2 };
                    if (isHeader) p.FontWeight = FontWeights.SemiBold;
                    AppendInlines(p.Inlines, cellText);

                    tr.Cells.Add(new TableCell(p)
                    {
                        BorderBrush = TableBorderBrush,
                        BorderThickness = new Thickness(0, 0, c < colCount - 1 ? 1 : 0, r < rows.Count - 1 ? 1 : 0),
                        Padding = new Thickness(5, 3, 5, 3)
                    });
                }
                rowGroup.Rows.Add(tr);
            }

            table.RowGroups.Add(rowGroup);
            return table;
        }

        private static Brush Freeze(string hex)
        {
            var b = new SolidColorBrush((WpfColor)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }
    }
}
