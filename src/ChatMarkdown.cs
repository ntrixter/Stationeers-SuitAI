using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SuitAI;

/// <summary>
/// Markdown → TMP rich text for replies: headings, bullets, bold, inline code, code blocks and tables.
/// Tables are laid out in fixed-width characters (TMP mspace) with cells padded by no-break spaces, so the
/// columns line up and a copy turns the padding back into tabs. A table wider than the panel is shown as one
/// block per row instead.
/// Coloured text: a color tag with a colour name or #RRGGBB. Any other tag is shown as text.
/// </summary>
internal static class ChatMarkdown
{
    private static readonly Regex Heading = new Regex(@"^\s*(#{1,6})\s+(.*)$");
    private static readonly Regex Bullet = new Regex(@"^(\s*)[-*+]\s+");
    private static readonly Regex Numbered = new Regex(@"^(\s*)(\d+)[.)]\s+");
    private static readonly Regex Bold = new Regex(@"\*\*(.+?)\*\*");
    private static readonly Regex Code = new Regex(@"`([^`]+)`");
    private static readonly Regex Separator = new Regex(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$");
    private static readonly Regex ColorTag = new Regex(@"<color\s*=\s*[""']?(#[0-9A-Fa-f]{6}|#[0-9A-Fa-f]{3}|[A-Za-z]+)[""']?\s*>|</color\s*>", RegexOptions.IgnoreCase);
    private static readonly Regex Marks = new Regex("[^]*|");

    // Colour tags become private-use marks before escaping, then real TMP tags after, so no other tag gets through.
    private const char Open = '', OpenEnd = '', Close = '';

    private static string ColorFor(string name)
    {
        if (name.StartsWith("#")) return name;
        switch (name.ToLowerInvariant())
        {
            case "accent": case "highlight": return Theme.Hex(Theme.Accent);
            case "warn": case "warning": return Theme.Hex(Theme.Warn);
            case "danger": case "error": return Theme.Hex(Theme.Danger);
            case "dim": case "grey": case "gray": return Theme.Hex(Theme.Dim);
            case "red": return "#F0645A";
            case "orange": return "#F09A3A";
            case "yellow": case "amber": return "#E8D44D";
            case "green": return "#5BD67A";
            case "cyan": case "teal": return "#46D3C1";
            case "blue": return "#5AA9F0";
            case "purple": case "violet": return "#B48CF0";
            case "pink": return "#F08CC8";
            case "white": return "#FFFFFF";
            default: return null;
        }
    }

    /// <summary>Turns colour tags into marks, closing any left open at the end of the line and dropping stray closes.</summary>
    private static string MarkColors(string line)
    {
        if (line.IndexOf('<') < 0) return line;
        int depth = 0;
        var s = ColorTag.Replace(line, m =>
        {
            if (m.Value.StartsWith("</"))
            {
                if (depth == 0) return "";
                depth--;
                return Close.ToString();
            }
            var c = ColorFor(m.Groups[1].Value);
            if (c == null) return m.Value;
            depth++;
            return Open + c + OpenEnd;
        });
        return depth > 0 ? s + new string(Close, depth) : s;
    }

    private static string Unmark(string s) =>
        s.IndexOf(Open) < 0 && s.IndexOf(Close) < 0 ? s
            : s.Replace(Open.ToString(), "<color=").Replace(OpenEnd.ToString(), ">").Replace(Close.ToString(), "</color>");

    /// <summary>Reply text without colour tags, for copying and notices.</summary>
    public static string StripColor(string text) => string.IsNullOrEmpty(text) ? text ?? "" : ColorTag.Replace(text, "");

    // No-break space if the game font has it (a copy turns runs of them into tabs), else a plain space.
    private static char Pad => GameStyle.Font == null || GameStyle.Font.HasCharacter(' ', true) ? ' ' : ' ';
    public const float MonoEm = 0.6f;

    /// <param name="maxChars">How many fixed-width characters fit across the chat, for tables.</param>
    public static string Render(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text)) return "";
        // Swap missing glyphs first so table widths are measured on the text that is shown.
        var lines = Ui.FontSafe(text).Replace("\r", "").Split('\n');
        var sb = new StringBuilder();
        string code = Theme.Hex(UnityEngine.Color.Lerp(Theme.Text, Theme.Accent, 0.55f));
        string head = Theme.Hex(Theme.Accent);
        bool inCode = false;
        for (int i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            if (!inCode && !raw.TrimStart().StartsWith("```")) raw = MarkColors(raw);
            if (raw.TrimStart().StartsWith("```"))
            {
                inCode = !inCode;
                continue;
            }
            if (inCode)
            {
                sb.Append($"<mspace={MonoEm}em><color={code}>").Append(Ui.Escape(raw)).Append("</color></mspace>\n");
                continue;
            }

            // A table: a header row, a separator row, then rows that start with |.
            if (IsRow(raw) && i + 1 < lines.Length && Separator.IsMatch(lines[i + 1]))
            {
                var rows = new List<List<string>> { Cells(raw) };
                int j = i + 2;
                while (j < lines.Length && IsRow(lines[j])) rows.Add(Cells(MarkColors(lines[j++])));
                Table(sb, rows, maxChars);
                i = j - 1;
                continue;
            }

            var line = Ui.Escape(raw);
            var h = Heading.Match(line);
            if (h.Success) { sb.Append($"<b><color={head}>").Append(Inline(h.Groups[2].Value)).Append("</color></b>\n"); continue; }
            var b = Bullet.Match(line);
            if (b.Success)
            {
                var indent = 1 + b.Groups[1].Value.Length / 2;
                line = $"<indent={indent}em><space=-0.8em>•<space=0.4em>" + line.Substring(b.Length) + "</indent>";
            }
            else
            {
                var n = Numbered.Match(line);
                if (n.Success)
                {
                    var indent = 1.4f + n.Groups[1].Value.Length / 2;
                    line = $"<indent={indent}em><space=-1.3em>{n.Groups[2].Value}.<space=0.4em>" + line.Substring(n.Length) + "</indent>";
                }
            }
            sb.Append(Inline(line)).Append('\n');
        }
        return Unmark(sb.ToString().TrimEnd());
    }

    private static bool IsRow(string s) => s.TrimStart().StartsWith("|") && s.Count(c => c == '|') >= 2;

    private static List<string> Cells(string row)
    {
        var s = row.Trim();
        if (s.StartsWith("|")) s = s.Substring(1);
        if (s.EndsWith("|")) s = s.Substring(0, s.Length - 1);
        return s.Split('|').Select(c => c.Trim()).ToList();
    }

    private static string Plain(string cell) => Marks.Replace(cell, "").Replace("**", "").Replace("`", "");

    private static void Table(StringBuilder sb, List<List<string>> rows, int maxChars)
    {
        int cols = rows.Max(r => r.Count);
        foreach (var r in rows) while (r.Count < cols) r.Add("");
        var width = new int[cols];
        foreach (var r in rows)
            for (int c = 0; c < cols; c++) width[c] = System.Math.Max(width[c], Plain(r[c]).Length);
        int total = width.Sum() + 2 * (cols - 1);
        string dim = Theme.Hex(Theme.Dim);

        if (total > maxChars && cols > 1)
        {
            // Too wide: each row as a block, first cell as its title.
            var header = rows[0];
            for (int r = 1; r < rows.Count; r++)
            {
                sb.Append("<b>").Append(Inline(Ui.Escape(rows[r][0]))).Append("</b>\n");
                for (int c = 1; c < cols; c++)
                    sb.Append($"<indent=1em><color={dim}>").Append(Ui.Escape(Plain(header[c]))).Append(":</color> ")
                      .Append(Inline(Ui.Escape(rows[r][c]))).Append("</indent>\n");
            }
            return;
        }

        for (int r = 0; r < rows.Count; r++)
        {
            sb.Append($"<mspace={MonoEm}em>");
            if (r == 0) sb.Append($"<color={dim}>");
            for (int c = 0; c < cols; c++)
            {
                var cell = rows[r][c];
                var plain = Plain(cell);
                sb.Append(r == 0 ? Ui.Escape(plain.ToUpperInvariant()) : Inline(Ui.Escape(cell)));
                if (c < cols - 1) sb.Append(Pad, width[c] - plain.Length + 2);
            }
            if (r == 0) sb.Append("</color>");
            sb.Append("</mspace>\n");
        }
    }

    private static string Inline(string s)
    {
        string code = Theme.Hex(UnityEngine.Color.Lerp(Theme.Text, Theme.Accent, 0.55f));
        s = Code.Replace(s, $"<color={code}>$1</color>");
        return Bold.Replace(s, "<b>$1</b>");
    }
}
