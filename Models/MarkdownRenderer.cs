using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace VppEasyBuilder
{
    /// <summary>
    /// Lightweight Markdown → WPF FlowDocument inline renderer. The chat log is a single
    /// <see cref="Paragraph"/> "bubble" per message, and a Paragraph can only host inlines (not
    /// block-level List/Table), so this renders everything as styled inlines + LineBreaks:
    /// headings, bold/italic, inline code, fenced code blocks, bullet/numbered lists, and GFM pipe
    /// tables (column-padded in a monospace font so they line up). Unterminated markers degrade to
    /// literal text rather than throwing.
    ///
    /// Kept dependency-free and self-contained on purpose — the AI emits rich Markdown and the goal
    /// is "readable", not a full CommonMark engine.
    /// </summary>
    public static class MarkdownRenderer
    {
        /// <summary>Parses <paramref name="markdown"/> and appends the styled inlines to <paramref name="para"/>.</summary>
        public static void Append(Paragraph para, string markdown, Brush body, Brush code, FontFamily mono)
        {
            if (string.IsNullOrEmpty(markdown))
            {
                para.Inlines.Add(new Run(markdown ?? "") { Foreground = body });
                return;
            }

            string[] lines = markdown.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            bool first = true;
            bool inFence = false;

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];

                // --- fenced code block toggle ---
                if (line.TrimStart().StartsWith("```"))
                {
                    inFence = !inFence;
                    continue; // don't render the fence markers themselves
                }
                if (inFence)
                {
                    if (!first) para.Inlines.Add(new LineBreak());
                    para.Inlines.Add(new Run(line) { Foreground = code, FontFamily = mono, FontSize = 11.5 });
                    first = false;
                    continue;
                }

                // --- GFM table: collect consecutive pipe rows and render aligned ---
                if (IsTableRow(line) && i + 1 < lines.Length && IsTableSeparator(lines[i + 1]))
                {
                    var rows = new List<string> { line };
                    int j = i + 2; // skip header + separator
                    while (j < lines.Length && IsTableRow(lines[j])) { rows.Add(lines[j]); j++; }
                    AppendTable(para, rows, body, mono, ref first);
                    i = j - 1;
                    continue;
                }

                if (!first) para.Inlines.Add(new LineBreak());
                first = false;

                // --- horizontal rule ---
                if (line.Trim() == "---" || line.Trim() == "***" || line.Trim() == "___")
                {
                    para.Inlines.Add(new Run(new string('─', 24)) { Foreground = code });
                    continue;
                }

                // --- heading ---
                int h = 0;
                while (h < line.Length && line[h] == '#') h++;
                if (h > 0 && h <= 6 && h < line.Length && line[h] == ' ')
                {
                    double size = h <= 1 ? 15.5 : h == 2 ? 14 : 13;
                    AppendInline(para, line.Substring(h + 1).Trim(), body, code, mono,
                        bold: true, fontSize: size);
                    continue;
                }

                // --- list item (unordered / ordered) ---
                string trimmed = line.TrimStart();
                int indent = line.Length - trimmed.Length;
                if (trimmed.StartsWith("- ") || trimmed.StartsWith("* ") || trimmed.StartsWith("+ "))
                {
                    para.Inlines.Add(new Run(new string(' ', indent + 2) + "• ") { Foreground = body });
                    AppendInline(para, trimmed.Substring(2), body, code, mono);
                    continue;
                }
                int dot = OrderedMarkerLength(trimmed);
                if (dot > 0)
                {
                    para.Inlines.Add(new Run(new string(' ', indent + 2) + trimmed.Substring(0, dot) + " ") { Foreground = body });
                    AppendInline(para, trimmed.Substring(dot + 1).TrimStart(), body, code, mono);
                    continue;
                }

                // --- normal paragraph line ---
                AppendInline(para, line, body, code, mono);
            }
        }

        // "1. " / "12. " → length of "1."/"12." ; else 0
        private static int OrderedMarkerLength(string s)
        {
            int k = 0;
            while (k < s.Length && char.IsDigit(s[k])) k++;
            if (k > 0 && k + 1 < s.Length && s[k] == '.' && s[k + 1] == ' ') return k + 1;
            return 0;
        }

        private static bool IsTableRow(string s)
        {
            string t = s.Trim();
            return t.StartsWith("|") && t.Length > 1;
        }

        private static bool IsTableSeparator(string s)
        {
            string t = s.Trim();
            if (!t.StartsWith("|")) return false;
            foreach (char c in t)
                if (c != '|' && c != '-' && c != ':' && c != ' ') return false;
            return t.Contains("-");
        }

        private static string[] SplitCells(string row)
        {
            string t = row.Trim();
            if (t.StartsWith("|")) t = t.Substring(1);
            if (t.EndsWith("|")) t = t.Substring(0, t.Length - 1);
            return t.Split('|').Select(c => c.Trim()).ToArray();
        }

        private static void AppendTable(Paragraph para, List<string> rows, Brush body, FontFamily mono, ref bool first)
        {
            var grid = rows.Select(SplitCells).ToList();
            int cols = grid.Max(r => r.Length);
            var width = new int[cols];
            foreach (var r in grid)
                for (int c = 0; c < r.Length; c++)
                    width[c] = Math.Max(width[c], DisplayWidth(r[c]));

            for (int rIdx = 0; rIdx < grid.Count; rIdx++)
            {
                if (!first) para.Inlines.Add(new LineBreak());
                first = false;

                var cells = grid[rIdx];
                var sb = new System.Text.StringBuilder();
                for (int c = 0; c < cols; c++)
                {
                    string val = c < cells.Length ? cells[c] : "";
                    sb.Append(val);
                    sb.Append(new string(' ', Math.Max(0, width[c] - DisplayWidth(val))));
                    if (c < cols - 1) sb.Append("  │ ");
                }
                bool header = rIdx == 0;
                para.Inlines.Add(new Run(sb.ToString())
                {
                    Foreground = body,
                    FontFamily = mono,
                    FontSize = 11.5,
                    FontWeight = header ? FontWeights.Bold : FontWeights.Normal
                });
            }
        }

        // CJK glyphs are ~2 monospace cells wide; approximate so padding lines up.
        private static int DisplayWidth(string s)
        {
            int w = 0;
            foreach (char c in s) w += c >= 0x1100 && c <= 0xFFE6 ? 2 : 1;
            return w;
        }

        /// <summary>Parses inline markers (`code`, **bold**, *italic*) and appends styled runs.</summary>
        private static void AppendInline(Paragraph para, string text, Brush body, Brush code, FontFamily mono,
            bool bold = false, double fontSize = 0)
        {
            int i = 0;
            var buf = new System.Text.StringBuilder();

            void FlushPlain()
            {
                if (buf.Length == 0) return;
                var run = new Run(buf.ToString()) { Foreground = body };
                if (bold) run.FontWeight = FontWeights.Bold;
                if (fontSize > 0) run.FontSize = fontSize;
                para.Inlines.Add(run);
                buf.Clear();
            }

            while (i < text.Length)
            {
                char ch = text[i];

                // inline code: `...`
                if (ch == '`')
                {
                    int end = text.IndexOf('`', i + 1);
                    if (end > i)
                    {
                        FlushPlain();
                        para.Inlines.Add(new Run(text.Substring(i + 1, end - i - 1))
                        { Foreground = code, FontFamily = mono, FontSize = fontSize > 0 ? fontSize : 11.5 });
                        i = end + 1;
                        continue;
                    }
                }
                // bold: **...** or __...__
                if ((ch == '*' || ch == '_') && i + 1 < text.Length && text[i + 1] == ch)
                {
                    string marker = new string(ch, 2);
                    int end = text.IndexOf(marker, i + 2, StringComparison.Ordinal);
                    if (end > i + 1)
                    {
                        FlushPlain();
                        var run = new Run(text.Substring(i + 2, end - i - 2))
                        { Foreground = body, FontWeight = FontWeights.Bold };
                        if (fontSize > 0) run.FontSize = fontSize;
                        para.Inlines.Add(run);
                        i = end + 2;
                        continue;
                    }
                }
                // italic: *...* or _..._
                if (ch == '*' || ch == '_')
                {
                    int end = text.IndexOf(ch, i + 1);
                    if (end > i && end > i + 1) // non-empty
                    {
                        FlushPlain();
                        var run = new Run(text.Substring(i + 1, end - i - 1))
                        { Foreground = body, FontStyle = FontStyles.Italic };
                        if (bold) run.FontWeight = FontWeights.Bold;
                        if (fontSize > 0) run.FontSize = fontSize;
                        para.Inlines.Add(run);
                        i = end + 1;
                        continue;
                    }
                }

                buf.Append(ch);
                i++;
            }
            FlushPlain();
        }
    }
}
