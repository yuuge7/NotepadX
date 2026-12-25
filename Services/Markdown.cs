using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace NotepadX.Services;

// ============================================================================ model

public enum MdAlign { None, Left, Center, Right }
public enum MdStyle { Emphasis, Strong, Strikethrough }
public enum MdAlert { None, Note, Tip, Important, Warning, Caution }

public abstract record MdBlock;
public sealed record MdHeading(int Level, IReadOnlyList<MdInline> Content) : MdBlock;
public sealed record MdParagraph(IReadOnlyList<MdInline> Content) : MdBlock;
public sealed record MdCodeBlock(string Language, string Code) : MdBlock;
public sealed record MdQuote(MdAlert Alert, IReadOnlyList<MdBlock> Blocks) : MdBlock;
public sealed record MdList(bool Ordered, int Start, bool Tight, IReadOnlyList<MdListItem> Items) : MdBlock;
public sealed record MdListItem(bool? Checked, IReadOnlyList<MdBlock> Blocks);
public sealed record MdTable(
    IReadOnlyList<MdAlign> Alignments,
    IReadOnlyList<IReadOnlyList<MdInline>> Header,
    IReadOnlyList<IReadOnlyList<IReadOnlyList<MdInline>>> Rows) : MdBlock;
public sealed record MdRule : MdBlock;

public abstract record MdInline;
public sealed record MdText(string Text) : MdInline;
public sealed record MdCode(string Code) : MdInline;
public sealed record MdStyled(MdStyle Style, IReadOnlyList<MdInline> Content) : MdInline;
public sealed record MdLink(string Url, string? Title, IReadOnlyList<MdInline> Content) : MdInline;
public sealed record MdImage(string Url, string? Title, string Alt) : MdInline;
public sealed record MdLineBreak : MdInline;
public sealed record MdSoftBreak : MdInline;

/// <summary>
/// A small CommonMark parser with the GitHub extensions people actually write: tables,
/// task lists, strikethrough, bare URLs and alert blocks. No dependency, no HTML output:
/// it produces a model the preview turns into a FlowDocument. Raw HTML is not rendered,
/// only mined for the text, line breaks and images inside it.
/// </summary>
public static partial class Markdown
{
    private static readonly string[] Extensions = [".md", ".markdown", ".mdown", ".mkd", ".mkdn"];

    public static bool IsMarkdownFile(string? path) =>
        !string.IsNullOrEmpty(path) &&
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<MdBlock> Parse(string text)
    {
        var lines = SplitLines(text);
        var definitions = CollectDefinitions(lines);
        var parser = new BlockParser(new InlineParser(definitions));

        var blocks = new List<MdBlock>();
        int start = parser.TryFrontMatter(lines, blocks);
        blocks.AddRange(parser.Parse(lines.GetRange(start, lines.Count - start)));
        return blocks;
    }

    /// <summary>Inline Markdown on its own, for a single line such as a table cell.</summary>
    public static IReadOnlyList<MdInline> ParseInlines(string text) =>
        new InlineParser(new Dictionary<string, LinkDefinition>()).Parse(text);

    /// <summary>The text a reader sees, with every bit of formatting dropped.</summary>
    public static string PlainText(IEnumerable<MdInline> inlines)
    {
        var sb = new StringBuilder();
        AppendPlain(sb, inlines);
        return sb.ToString();
    }

    private static void AppendPlain(StringBuilder sb, IEnumerable<MdInline> inlines)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case MdText t: sb.Append(t.Text); break;
                case MdCode c: sb.Append(c.Code); break;
                case MdStyled s: AppendPlain(sb, s.Content); break;
                case MdLink l: AppendPlain(sb, l.Content); break;
                case MdImage i: sb.Append(i.Alt); break;
                case MdLineBreak or MdSoftBreak: sb.Append(' '); break;
            }
        }
    }

    /// <summary>
    /// GitHub's heading anchor: lower case, punctuation dropped, spaces to hyphens. The
    /// caller adds the -1, -2 suffixes for repeated headings.
    /// </summary>
    public static string Slug(string heading)
    {
        var sb = new StringBuilder(heading.Length);
        foreach (char c in heading.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c is '_' or '-') sb.Append(c);
            else if (c == ' ') sb.Append('-');
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------------ lines

    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            lines.Add(ExpandLeadingTabs(raw));
        return lines;
    }

    /// <summary>Indentation is measured in columns, so leading tabs become 4-column stops.</summary>
    private static string ExpandLeadingTabs(string line)
    {
        if (!line.StartsWith('\t') && !line.StartsWith(" \t") && !line.StartsWith("  \t") && !line.StartsWith("   \t"))
            return line;

        var sb = new StringBuilder();
        int i = 0;
        for (; i < line.Length && line[i] is ' ' or '\t'; i++)
        {
            if (line[i] == ' ') sb.Append(' ');
            else sb.Append(' ', 4 - sb.Length % 4);
        }
        return sb.Append(line, i, line.Length - i).ToString();
    }

    private static bool IsBlank(string line) => string.IsNullOrWhiteSpace(line);

    private static int Indent(string line)
    {
        int i = 0;
        while (i < line.Length && line[i] == ' ') i++;
        return i;
    }

    // ------------------------------------------------------------------------ link definitions

    internal sealed record LinkDefinition(string Url, string? Title);

    [GeneratedRegex("""^ {0,3}\[((?:[^\]\\]|\\.)+)\]:[ \t]*<?([^\s>]*)>?(?:[ \t]+("[^"]*"|'[^']*'|\([^)]*\)))?[ \t]*$""")]
    private static partial Regex DefinitionRegex();

    /// <summary>
    /// Reference definitions may sit below the links that use them, so they are gathered
    /// before any inline text is parsed. Fenced code is skipped so examples stay inert.
    /// </summary>
    private static Dictionary<string, LinkDefinition> CollectDefinitions(List<string> lines)
    {
        var defs = new Dictionary<string, LinkDefinition>(StringComparer.Ordinal);
        string? fence = null;
        foreach (var line in lines)
        {
            string t = line.TrimStart();
            if (fence is not null)
            {
                if (t.StartsWith(fence, StringComparison.Ordinal)) fence = null;
                continue;
            }
            if (t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal))
            {
                fence = t[..3];
                continue;
            }

            var m = DefinitionRegex().Match(line);
            if (!m.Success) continue;

            string label = NormalizeLabel(m.Groups[1].Value);
            if (label.Length == 0 || defs.ContainsKey(label)) continue;   // first definition wins

            string? title = m.Groups[3].Success ? Unescape(m.Groups[3].Value[1..^1]) : null;
            defs[label] = new LinkDefinition(Unescape(m.Groups[2].Value), title);
        }
        return defs;
    }

    internal static string NormalizeLabel(string label) =>
        string.Join(' ', label.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    private static bool IsAsciiPunctuation(char c) => c < 128 && char.IsPunctuation(c) || c < 128 && char.IsSymbol(c);

    internal static string Unescape(string s)
    {
        if (s.IndexOf('\\') < 0 && s.IndexOf('&') < 0) return s;

        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length && IsAsciiPunctuation(s[i + 1])) { sb.Append(s[++i]); continue; }
            if (s[i] == '&')
            {
                var m = EntityRegex().Match(s, i);
                if (m.Success)
                {
                    sb.Append(WebUtility.HtmlDecode(m.Value));
                    i += m.Length - 1;
                    continue;
                }
            }
            sb.Append(s[i]);
        }
        return sb.ToString();
    }

    // \G ties it to the position asked about. Unanchored, every stray & scanned the rest of
    // the text, which froze the app on a line made of them.
    [GeneratedRegex(@"\G&(?:#[0-9]{1,7}|#[xX][0-9A-Fa-f]{1,6}|[A-Za-z][A-Za-z0-9]{1,31});")]
    private static partial Regex EntityRegex();

    // ======================================================================== blocks

    private readonly record struct ListMarker(bool Ordered, char Symbol, int Number, int ContentIndent, string Content);

    private sealed partial class BlockParser(InlineParser inlines)
    {
        [GeneratedRegex(@"^(#{1,6})(?:[ \t]+(.*?))?(?:[ \t]+#+)?[ \t]*$")]
        private static partial Regex AtxRegex();

        [GeneratedRegex(@"^\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\]\s*$", RegexOptions.IgnoreCase)]
        private static partial Regex AlertRegex();

        [GeneratedRegex(@"^</?([A-Za-z][A-Za-z0-9-]*)(?:\s|/?>|$)")]
        private static partial Regex HtmlTagStartRegex();

        [GeneratedRegex(@"^[A-Za-z0-9_-]+\s*:")]
        private static partial Regex YamlKeyRegex();

        private static readonly HashSet<string> HtmlBlockTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "address", "article", "aside", "blockquote", "body", "center", "details", "dialog", "dd", "div",
            "dl", "dt", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6",
            "header", "hr", "html", "img", "li", "main", "nav", "ol", "p", "picture", "pre", "section",
            "source", "summary", "table", "tbody", "td", "tfoot", "th", "thead", "tr", "ul", "a", "br", "sup", "sub"
        };

        /// <summary>YAML front matter is shown as a code block rather than hidden or mangled.</summary>
        public int TryFrontMatter(List<string> lines, List<MdBlock> blocks)
        {
            if (lines.Count < 3 || lines[0].TrimEnd() != "---" || !YamlKeyRegex().IsMatch(lines[1])) return 0;

            for (int i = 1; i < lines.Count; i++)
            {
                string t = lines[i].TrimEnd();
                if (t is not ("---" or "...")) continue;
                blocks.Add(new MdCodeBlock("yaml", string.Join('\n', lines.GetRange(1, i - 1))));
                return i + 1;
            }
            return 0;
        }

        /// <summary>
        /// Quotes and lists recurse; a file of ten thousand nested &gt; would otherwise run the
        /// stack out, which ends the process rather than throwing.
        /// </summary>
        private const int MaxNesting = 32;
        private int _depth;

        public List<MdBlock> Parse(IReadOnlyList<string> lines)
        {
            if (_depth >= MaxNesting)
                return [new MdParagraph(inlines.Parse(string.Join('\n', lines.Select(l => l.Trim())).Trim()))];

            _depth++;
            try { return ParseBlocks(lines); }
            finally { _depth--; }
        }

        private List<MdBlock> ParseBlocks(IReadOnlyList<string> lines)
        {
            var blocks = new List<MdBlock>();
            int i = 0;
            while (i < lines.Count)
            {
                string line = lines[i];
                if (IsBlank(line)) { i++; continue; }

                int indent = Indent(line);
                if (indent >= 4) { i = IndentedCode(lines, i, blocks); continue; }

                string t = line[indent..];

                if (IsFence(t, out _, out _)) { i = FencedCode(lines, i, blocks); continue; }
                if (IsThematicBreak(t)) { blocks.Add(new MdRule()); i++; continue; }
                if (TryAtx(t, blocks)) { i++; continue; }
                if (t.StartsWith('>')) { i = Quote(lines, i, blocks); continue; }
                if (TryListMarker(line, out var marker)) { i = List(lines, i, marker, blocks); continue; }
                if (t.StartsWith("<!--", StringComparison.Ordinal)) { i = HtmlComment(lines, i); continue; }
                if (HtmlTagStartRegex().IsMatch(t)) { i = HtmlBlock(lines, i, blocks); continue; }
                if (DefinitionRegex().IsMatch(line)) { i++; continue; }
                if (TryTable(lines, i, blocks, out int afterTable)) { i = afterTable; continue; }

                i = Paragraph(lines, i, blocks);
            }
            return blocks;
        }

        // -------------------------------------------------------------------- leaf blocks

        private static bool IsFence(string t, out char symbol, out int length)
        {
            symbol = t.Length > 0 ? t[0] : '\0';
            length = 0;
            if (symbol is not ('`' or '~')) return false;

            while (length < t.Length && t[length] == symbol) length++;
            if (length < 3) return false;

            // A backtick fence's info string may not itself contain backticks (that is inline code).
            return symbol == '~' || t.IndexOf('`', length) < 0;
        }

        private static int FencedCode(IReadOnlyList<string> lines, int i, List<MdBlock> blocks)
        {
            string open = lines[i];
            int indent = Indent(open);
            IsFence(open[indent..], out char symbol, out int length);
            string info = Unescape(open[(indent + length)..].Trim());
            string language = info.Split(' ', 2)[0];

            var code = new List<string>();
            int j = i + 1;
            for (; j < lines.Count; j++)
            {
                string line = lines[j];
                int ind = Indent(line);
                if (ind < 4 && IsFence(line[ind..], out char s, out int len) && s == symbol && len >= length &&
                    line[(ind + len)..].Trim().Length == 0)
                {
                    j++;
                    break;
                }
                code.Add(line[Math.Min(indent, ind)..]);
            }

            blocks.Add(new MdCodeBlock(language, string.Join('\n', code)));
            return j;
        }

        private static int IndentedCode(IReadOnlyList<string> lines, int i, List<MdBlock> blocks)
        {
            var code = new List<string>();
            int j = i;
            for (; j < lines.Count; j++)
            {
                string line = lines[j];
                if (IsBlank(line)) code.Add("");
                else if (Indent(line) >= 4) code.Add(line[4..]);
                else break;
            }
            while (code.Count > 0 && code[^1].Length == 0) code.RemoveAt(code.Count - 1);

            blocks.Add(new MdCodeBlock("", string.Join('\n', code)));
            return j;
        }

        private static bool IsThematicBreak(string t)
        {
            char symbol = '\0';
            int count = 0;
            foreach (char c in t)
            {
                if (c is ' ' or '\t') continue;
                if (c is not ('*' or '-' or '_')) return false;
                if (symbol == '\0') symbol = c;
                else if (c != symbol) return false;
                count++;
            }
            return count >= 3;
        }

        private bool TryAtx(string t, List<MdBlock> blocks)
        {
            var m = AtxRegex().Match(t);
            if (!m.Success) return false;

            string content = m.Groups[2].Value;
            if (content.Trim('#').Length == 0) content = "";   // "## ##" is an empty heading
            blocks.Add(new MdHeading(m.Groups[1].Length, inlines.Parse(content.Trim())));
            return true;
        }

        private static bool IsSetextUnderline(string line, out int level)
        {
            level = 0;
            if (Indent(line) >= 4) return false;
            string t = line.Trim();
            if (t.Length == 0) return false;
            if (t.All(c => c == '=')) { level = 1; return true; }
            if (t.All(c => c == '-')) { level = 2; return true; }
            return false;
        }

        /// <summary>True when a line would start a new block and so ends a paragraph.</summary>
        private static bool Interrupts(string line)
        {
            int indent = Indent(line);
            if (indent >= 4 || IsBlank(line)) return false;
            string t = line[indent..];

            if (IsFence(t, out _, out _) || IsThematicBreak(t) || AtxRegex().IsMatch(t) || t.StartsWith('>'))
                return true;

            if (t.StartsWith("<!--", StringComparison.Ordinal)) return true;
            var tag = HtmlTagStartRegex().Match(t);
            if (tag.Success && HtmlBlockTags.Contains(tag.Groups[1].Value)) return true;

            // Only a list that visibly starts one may interrupt: "- item" or "1. item".
            return TryListMarker(line, out var m) && m.Content.Trim().Length > 0 && (!m.Ordered || m.Number == 1);
        }

        private int Paragraph(IReadOnlyList<string> lines, int i, List<MdBlock> blocks)
        {
            var text = new List<string> { lines[i].TrimStart() };
            int j = i + 1;
            for (; j < lines.Count; j++)
            {
                string line = lines[j];
                if (IsBlank(line)) break;

                if (IsSetextUnderline(line, out int level))
                {
                    blocks.Add(new MdHeading(level, inlines.Parse(string.Join('\n', text).Trim())));
                    return j + 1;
                }

                if (Interrupts(line) || IsTableStart(lines, j)) break;
                text.Add(line.TrimStart());
            }

            blocks.Add(new MdParagraph(inlines.Parse(string.Join('\n', text).Trim())));
            return j;
        }

        // -------------------------------------------------------------------- html

        private static int HtmlComment(IReadOnlyList<string> lines, int i)
        {
            for (int j = i; j < lines.Count; j++)
            {
                int from = j == i ? lines[j].IndexOf("<!--", StringComparison.Ordinal) + 4 : 0;
                if (lines[j].IndexOf("-->", from, StringComparison.Ordinal) >= 0) return j + 1;
            }
            return lines.Count;
        }

        /// <summary>
        /// Raw HTML is never rendered as HTML. Its text, images and line breaks are kept,
        /// and an &lt;h1&gt;..&lt;h6&gt; still reads as a heading, which covers the centred
        /// logo-and-title block most READMEs open with.
        /// </summary>
        private int HtmlBlock(IReadOnlyList<string> lines, int i, List<MdBlock> blocks)
        {
            var text = new List<string>();
            int j = i;
            for (; j < lines.Count && !IsBlank(lines[j]); j++) text.Add(lines[j].Trim());

            string joined = string.Join('\n', text);
            var content = inlines.Parse(joined);
            if (content.Count == 0 || content.All(c => c is MdSoftBreak or MdLineBreak || c is MdText { Text: var s } && string.IsNullOrWhiteSpace(s)))
                return j;

            var heading = Regex.Match(joined, @"^<h([1-6])[\s>]", RegexOptions.IgnoreCase);
            blocks.Add(heading.Success
                ? new MdHeading(heading.Groups[1].Value[0] - '0', TrimBreaks(content))
                : new MdParagraph(TrimBreaks(content)));
            return j;
        }

        private static List<MdInline> TrimBreaks(IReadOnlyList<MdInline> content)
        {
            var list = content.ToList();
            while (list.Count > 0 && list[0] is MdSoftBreak or MdLineBreak or MdText { Text: "" or " " }) list.RemoveAt(0);
            while (list.Count > 0 && list[^1] is MdSoftBreak or MdLineBreak or MdText { Text: "" or " " }) list.RemoveAt(list.Count - 1);
            return list;
        }

        // -------------------------------------------------------------------- containers

        private int Quote(IReadOnlyList<string> lines, int i, List<MdBlock> blocks)
        {
            var inner = new List<string>();
            int j = i;
            for (; j < lines.Count; j++)
            {
                string line = lines[j];
                int indent = Indent(line);
                if (indent < 4 && indent < line.Length && line[indent] == '>')
                {
                    string rest = line[(indent + 1)..];
                    inner.Add(ExpandLeadingTabs(rest.StartsWith(' ') ? rest[1..] : rest));
                    continue;
                }

                // Lazy continuation: an unmarked line still belongs to a quoted paragraph.
                bool lazy = !IsBlank(line) && inner.Count > 0 && !IsBlank(inner[^1]) && !Interrupts(line);
                if (!lazy) break;
                inner.Add(line.TrimStart());
            }

            var alert = MdAlert.None;
            int first = inner.FindIndex(l => !IsBlank(l));
            if (first >= 0 && AlertRegex().Match(inner[first].Trim()) is { Success: true } m)
            {
                alert = Enum.Parse<MdAlert>(m.Groups[1].Value, ignoreCase: true);
                inner.RemoveAt(first);
            }

            blocks.Add(new MdQuote(alert, Parse(inner)));
            return j;
        }

        private static bool TryListMarker(string line, out ListMarker marker)
        {
            marker = default;
            int indent = Indent(line);
            if (indent >= 4 || indent >= line.Length) return false;

            int pos = indent;
            bool ordered;
            char symbol;
            int number = 0;

            if (line[pos] is '-' or '+' or '*')
            {
                ordered = false;
                symbol = line[pos];
                pos++;
            }
            else
            {
                int digits = 0;
                while (pos < line.Length && char.IsAsciiDigit(line[pos]) && digits < 9) { pos++; digits++; }
                if (digits == 0 || pos >= line.Length || line[pos] is not ('.' or ')')) return false;
                number = int.Parse(line.AsSpan(indent, digits));
                ordered = true;
                symbol = line[pos];
                pos++;
            }

            if (pos < line.Length && line[pos] != ' ') return false;

            int spaces = 0;
            while (pos + spaces < line.Length && line[pos + spaces] == ' ') spaces++;

            int contentIndent;
            if (pos + spaces >= line.Length) contentIndent = pos + 1;       // empty item
            else if (spaces > 4) contentIndent = pos + 1;                   // indented code inside the item
            else contentIndent = pos + spaces;

            string content = contentIndent < line.Length ? line[contentIndent..] : "";
            marker = new ListMarker(ordered, symbol, number, contentIndent, content);
            return true;
        }

        private int List(IReadOnlyList<string> lines, int i, ListMarker first, List<MdBlock> blocks)
        {
            var items = new List<MdListItem>();
            bool tight = true;
            int j = i;

            while (j < lines.Count &&
                   TryListMarker(lines[j], out var marker) &&
                   marker.Ordered == first.Ordered && marker.Symbol == first.Symbol &&
                   !IsThematicBreak(lines[j].TrimStart()))
            {
                var body = new List<string> { marker.Content };
                j++;
                for (; j < lines.Count; j++)
                {
                    string line = lines[j];
                    if (IsBlank(line)) { body.Add(""); continue; }

                    if (Indent(line) >= marker.ContentIndent) { body.Add(line[marker.ContentIndent..]); continue; }

                    // Less indented: a lazy paragraph line, or the end of this item.
                    if (IsBlank(body[^1]) || TryListMarker(line, out _) || Interrupts(line)) break;
                    body.Add(line.TrimStart());
                }

                int trailing = 0;
                while (body.Count > 1 && IsBlank(body[^1])) { body.RemoveAt(body.Count - 1); trailing++; }

                bool? check = null;
                if (body[0].Length >= 3 && body[0][0] == '[' && body[0][2] == ']' && body[0][1] is ' ' or 'x' or 'X' &&
                    (body[0].Length == 3 || body[0][3] == ' '))
                {
                    check = body[0][1] != ' ';
                    body[0] = body[0].Length > 4 ? body[0][4..] : "";
                }

                var content = Parse(body);
                if (content.Count > 1 && HasInnerBlankLine(body)) tight = false;
                items.Add(new MdListItem(check, content));

                if (trailing > 0 && j < lines.Count && TryListMarker(lines[j], out var next) &&
                    next.Ordered == first.Ordered && next.Symbol == first.Symbol)
                    tight = false;
            }

            blocks.Add(new MdList(first.Ordered, first.Number, tight, items));
            return j;
        }

        private static bool HasInnerBlankLine(List<string> body)
        {
            bool inFence = false;
            for (int k = 1; k < body.Count - 1; k++)
            {
                string t = body[k].TrimStart();
                if (t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal)) inFence = !inFence;
                if (!inFence && IsBlank(body[k]) && Indent(body[k + 1]) == 0) return true;
            }
            return false;
        }

        // -------------------------------------------------------------------- tables

        private static bool IsTableStart(IReadOnlyList<string> lines, int i) =>
            i + 1 < lines.Count && TableHeader(lines[i], lines[i + 1]) is not null;

        private static List<MdAlign>? TableHeader(string header, string delimiter)
        {
            if (header.IndexOf('|') < 0 || Indent(header) >= 4 || Indent(delimiter) >= 4) return null;
            if (delimiter.Trim().Trim('|').Length == 0) return null;

            var delims = SplitRow(delimiter);
            var aligns = new List<MdAlign>();
            foreach (var cell in delims)
            {
                string c = cell.Trim();
                if (c.Length == 0 || c.Trim(':').Length == 0 || c.Trim(':').Any(ch => ch != '-')) return null;
                bool left = c.StartsWith(':'), right = c.EndsWith(':');
                aligns.Add(left && right ? MdAlign.Center : right ? MdAlign.Right : left ? MdAlign.Left : MdAlign.None);
            }

            return SplitRow(header).Count == aligns.Count ? aligns : null;
        }

        private bool TryTable(IReadOnlyList<string> lines, int i, List<MdBlock> blocks, out int next)
        {
            next = i;
            if (i + 1 >= lines.Count) return false;
            var aligns = TableHeader(lines[i], lines[i + 1]);
            if (aligns is null) return false;

            IReadOnlyList<MdInline>[] Row(string line)
            {
                var cells = SplitRow(line);
                var row = new IReadOnlyList<MdInline>[aligns.Count];
                for (int c = 0; c < row.Length; c++)
                    row[c] = c < cells.Count ? inlines.Parse(cells[c].Trim()) : [];
                return row;
            }

            var header = Row(lines[i]);
            var rows = new List<IReadOnlyList<IReadOnlyList<MdInline>>>();
            int j = i + 2;
            for (; j < lines.Count && !IsBlank(lines[j]) && !Interrupts(lines[j]); j++)
                rows.Add(Row(lines[j]));

            blocks.Add(new MdTable(aligns, header, rows));
            next = j;
            return true;
        }

        /// <summary>Splits on pipes that are neither escaped nor inside a code span.</summary>
        private static List<string> SplitRow(string line)
        {
            string t = line.Trim();
            if (t.StartsWith('|')) t = t[1..];
            if (t.EndsWith('|') && !t.EndsWith("\\|", StringComparison.Ordinal)) t = t[..^1];

            var cells = new List<string>();
            var cell = new StringBuilder();
            int ticks = 0;
            for (int k = 0; k < t.Length; k++)
            {
                char c = t[k];
                if (c == '\\' && k + 1 < t.Length && t[k + 1] == '|') { cell.Append('|'); k++; continue; }
                if (c == '`') ticks ^= 1;
                if (c == '|' && ticks == 0) { cells.Add(cell.ToString()); cell.Clear(); continue; }
                cell.Append(c);
            }
            cells.Add(cell.ToString());
            return cells;
        }
    }

    // ======================================================================== inlines

    /// <summary>
    /// Emphasis follows the CommonMark delimiter-run rules, which is what makes
    /// snake_case_words and 2*3*4 come out as plain text instead of italics.
    /// </summary>
    private sealed partial class InlineParser(Dictionary<string, LinkDefinition> definitions)
    {
        /// <summary>CommonMark's limits on a link label and on parentheses inside a destination.</summary>
        private const int MaxLabel = 999;
        private const int MaxParens = 32;

        /// <summary>
        /// Emphasis nested deeper than this is left as typed. Nobody writes it, but a file made of
        /// thousands of asterisks would otherwise build a tree deep enough to overflow the
        /// stack of whatever walks it, and that ends the process instead of throwing.
        /// </summary>
        private const int MaxEmphasisDepth = 64;

        /// <summary>A run of * _ ~ or an opening bracket, still waiting to find its partner.</summary>
        private sealed class Delimiter
        {
            public char Symbol;
            public int Count;
            public int Original;
            public bool CanOpen;
            public bool CanClose;
            public bool Active = true;
            public int LabelStart;

            public string Text => Symbol switch
            {
                '!' => "![",
                '[' => "[",
                _ => new string(Symbol, Count)
            };
        }

        [GeneratedRegex(@"\G<([A-Za-z][A-Za-z0-9+.-]{1,31}:[^\s<>]*)>")]
        private static partial Regex UriAutolinkRegex();

        [GeneratedRegex(@"\G<([A-Za-z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?)+)>")]
        private static partial Regex EmailAutolinkRegex();

        [GeneratedRegex("""\G<(/?)([A-Za-z][A-Za-z0-9-]*)((?:\s+[A-Za-z_:][\w:.-]*(?:\s*=\s*(?:"[^"]*"|'[^']*'|[^\s"'=<>`]+))?)*)\s*/?>""")]
        private static partial Regex HtmlTagRegex();

        [GeneratedRegex("""([A-Za-z_:][\w:.-]*)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'=<>`]+))""")]
        private static partial Regex HtmlAttributeRegex();

        [GeneratedRegex(@"\G(?:https?://|www\.)[^\s<]*", RegexOptions.IgnoreCase)]
        private static partial Regex BareUrlRegex();

        public IReadOnlyList<MdInline> Parse(string s)
        {
            var nodes = new List<object>();
            var brackets = new List<Delimiter>();
            var text = new StringBuilder();

            void Flush()
            {
                if (text.Length == 0) return;
                nodes.Add(new MdText(text.ToString()));
                text.Clear();
            }

            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                switch (c)
                {
                    case '\\':
                        if (i + 1 < s.Length && s[i + 1] == '\n')
                        {
                            Flush();
                            nodes.Add(new MdLineBreak());
                            i = SkipSpaces(s, i + 2);
                        }
                        else if (i + 1 < s.Length && IsAsciiPunctuation(s[i + 1]))
                        {
                            text.Append(s[i + 1]);
                            i += 2;
                        }
                        else
                        {
                            text.Append('\\');
                            i++;
                        }
                        break;

                    case '`':
                        i = CodeSpan(s, i, text, nodes, Flush);
                        break;

                    case '*' or '_' or '~':
                    {
                        int n = 1;
                        while (i + n < s.Length && s[i + n] == c) n++;
                        if (c == '~' && n > 2) { text.Append('~', n); i += n; break; }

                        char before = i > 0 ? s[i - 1] : '\n';
                        char after = i + n < s.Length ? s[i + n] : '\n';
                        bool left = !char.IsWhiteSpace(after) &&
                                    (!IsPunctuation(after) || char.IsWhiteSpace(before) || IsPunctuation(before));
                        bool right = !char.IsWhiteSpace(before) &&
                                     (!IsPunctuation(before) || char.IsWhiteSpace(after) || IsPunctuation(after));

                        Flush();
                        nodes.Add(new Delimiter
                        {
                            Symbol = c,
                            Count = n,
                            Original = n,
                            CanOpen = c == '_' ? left && (!right || IsPunctuation(before)) : left,
                            CanClose = c == '_' ? right && (!left || IsPunctuation(after)) : right
                        });
                        i += n;
                        break;
                    }

                    case '!' when i + 1 < s.Length && s[i + 1] == '[':
                    {
                        Flush();
                        var d = new Delimiter { Symbol = '!', LabelStart = i + 2 };
                        nodes.Add(d);
                        brackets.Add(d);
                        i += 2;
                        break;
                    }

                    case '[':
                    {
                        Flush();
                        var d = new Delimiter { Symbol = '[', LabelStart = i + 1 };
                        nodes.Add(d);
                        brackets.Add(d);
                        i++;
                        break;
                    }

                    case ']':
                        Flush();
                        i = CloseBracket(s, i, nodes, brackets, text);
                        break;

                    case '<':
                        i = Angle(s, i, text, nodes, Flush);
                        break;

                    case '&':
                    {
                        var m = EntityRegex().Match(s, i);
                        if (m.Success)
                        {
                            text.Append(WebUtility.HtmlDecode(m.Value));
                            i += m.Length;
                        }
                        else
                        {
                            text.Append('&');
                            i++;
                        }
                        break;
                    }

                    case '\n':
                    {
                        int spaces = 0;
                        while (spaces < text.Length && text[text.Length - 1 - spaces] == ' ') spaces++;
                        text.Length -= spaces;
                        Flush();
                        nodes.Add(spaces >= 2 ? new MdLineBreak() : new MdSoftBreak());
                        i = SkipSpaces(s, i + 1);
                        break;
                    }

                    case 'h' or 'H' or 'w' or 'W' when AtWordStart(s, i) && TryBareUrl(s, i, out var url, out int length):
                        Flush();
                        nodes.Add(new MdLink(url, null, [new MdText(s.Substring(i, length))]));
                        i += length;
                        break;

                    default:
                        text.Append(c);
                        i++;
                        break;
                }
            }

            Flush();
            ProcessEmphasis(nodes);
            return Finish(nodes);
        }

        private static int SkipSpaces(string s, int i)
        {
            while (i < s.Length && s[i] == ' ') i++;
            return i;
        }

        private static bool IsPunctuation(char c) => char.IsPunctuation(c) || char.IsSymbol(c);

        private static bool AtWordStart(string s, int i) =>
            i == 0 || char.IsWhiteSpace(s[i - 1]) || s[i - 1] is '(' or '*' or '_' or '~';

        // -------------------------------------------------------------------- code spans

        private static int CodeSpan(string s, int i, StringBuilder text, List<object> nodes, Action flush)
        {
            int n = 1;
            while (i + n < s.Length && s[i + n] == '`') n++;

            // The closing run must be exactly as long as the opening one.
            int search = i + n;
            while (search < s.Length)
            {
                int close = s.IndexOf('`', search);
                if (close < 0) break;
                int m = 1;
                while (close + m < s.Length && s[close + m] == '`') m++;
                if (m == n)
                {
                    string code = s[(i + n)..close].Replace('\n', ' ');
                    if (code.Length >= 2 && code[0] == ' ' && code[^1] == ' ' && code.Trim().Length > 0)
                        code = code[1..^1];
                    flush();
                    nodes.Add(new MdCode(code));
                    return close + m;
                }
                search = close + m;
            }

            text.Append('`', n);
            return i + n;
        }

        // -------------------------------------------------------------------- links

        private int CloseBracket(string s, int i, List<object> nodes, List<Delimiter> brackets, StringBuilder text)
        {
            if (brackets.Count == 0) { text.Append(']'); return i + 1; }

            var opener = brackets[^1];
            if (!opener.Active)
            {
                brackets.RemoveAt(brackets.Count - 1);
                text.Append(']');
                return i + 1;
            }

            string label = s[opener.LabelStart..i];
            int end;
            string url;
            string? title;

            if (TryInlineDestination(s, i + 1, out url, out title, out end)) { }
            else if (TryReference(s, i + 1, label, out url, out title, out end)) { }
            else
            {
                brackets.RemoveAt(brackets.Count - 1);
                text.Append(']');
                return i + 1;
            }

            int at = nodes.IndexOf(opener);
            var inner = nodes.GetRange(at + 1, nodes.Count - at - 1);
            nodes.RemoveRange(at, nodes.Count - at);
            brackets.RemoveAt(brackets.Count - 1);

            ProcessEmphasis(inner);
            var content = Finish(inner);

            if (opener.Symbol == '!')
            {
                nodes.Add(new MdImage(url, title, PlainText(content)));
            }
            else
            {
                nodes.Add(new MdLink(url, title, content));
                foreach (var b in brackets) if (b.Symbol == '[') b.Active = false;   // no links inside links
            }
            return end;
        }

        private static bool TryInlineDestination(string s, int i, out string url, out string? title, out int end)
        {
            url = "";
            title = null;
            end = i;
            if (i >= s.Length || s[i] != '(') return false;

            int p = SkipWhitespace(s, i + 1);

            if (p < s.Length && s[p] == '<')
            {
                int close = s.IndexOf('>', p + 1);
                if (close < 0 || s.IndexOf('\n', p, close - p) >= 0) return false;
                url = s[(p + 1)..close];
                p = close + 1;
            }
            else
            {
                int start = p, depth = 0;
                for (; p < s.Length; p++)
                {
                    char c = s[p];
                    if (c == '\\' && p + 1 < s.Length) { p++; continue; }
                    if (char.IsWhiteSpace(c) || char.IsControl(c)) break;
                    if (c == '(') { if (++depth > MaxParens) return false; }
                    else if (c == ')') { if (depth == 0) break; depth--; }
                }
                url = s[start..p];
            }

            int q = SkipWhitespace(s, p);
            if (q < s.Length && q > p && s[q] is '"' or '\'' or '(')
            {
                char close = s[q] == '(' ? ')' : s[q];
                int k = q + 1;
                for (; k < s.Length && s[k] != close; k++)
                    if (s[k] == '\\') k++;
                if (k >= s.Length) return false;
                title = Unescape(s[(q + 1)..k]);
                q = SkipWhitespace(s, k + 1);
            }

            if (q >= s.Length || s[q] != ')') return false;

            url = Unescape(url);
            end = q + 1;
            return true;
        }

        private static int SkipWhitespace(string s, int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            return i;
        }

        private bool TryReference(string s, int i, string label, out string url, out string? title, out int end)
        {
            url = "";
            title = null;
            end = i;
            string key = label;
            if (label.Length > MaxLabel && !(i < s.Length && s[i] == '[')) return false;

            if (i < s.Length && s[i] == '[')
            {
                int close = s.IndexOf(']', i + 1);
                if (close >= 0)
                {
                    string explicitLabel = s[(i + 1)..close];
                    if (explicitLabel.Trim().Length > 0) key = explicitLabel;
                    end = close + 1;
                }
            }

            if (key.Length > MaxLabel || !definitions.TryGetValue(NormalizeLabel(key), out var def)) { end = i; return false; }

            url = def.Url;
            title = def.Title;
            return true;
        }

        private static bool TryBareUrl(string s, int i, out string url, out int length)
        {
            url = "";
            length = 0;
            var m = BareUrlRegex().Match(s, i);
            if (!m.Success) return false;

            string candidate = m.Value;

            // Trailing punctuation belongs to the sentence, not the address.
            int kept = candidate.Length;
            int unmatched = candidate.Count(ch => ch == ')') - candidate.Count(ch => ch == '(');
            while (kept > 0)
            {
                char last = candidate[kept - 1];
                if (last == ')' && unmatched > 0) unmatched--;
                else if (last is not ('?' or '!' or '.' or ',' or ':' or '*' or '_' or '~' or '\'' or '"' or ';')) break;
                kept--;
            }
            candidate = candidate[..kept];

            int hostStart = candidate.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? 0 : candidate.IndexOf("//", StringComparison.Ordinal) + 2;
            string host = candidate[hostStart..].Split('/', '?', '#')[0];
            if (host.IndexOf('.') <= 0 || host.EndsWith('.')) return false;

            url = candidate.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "http://" + candidate : candidate;
            length = candidate.Length;
            return true;
        }

        // -------------------------------------------------------------------- < ... >

        private static int Angle(string s, int i, StringBuilder text, List<object> nodes, Action flush)
        {
            if (string.CompareOrdinal(s, i, "<!--", 0, 4) == 0)
            {
                int close = s.IndexOf("-->", i + 4, StringComparison.Ordinal);
                if (close >= 0) return close + 3;
            }

            var uri = UriAutolinkRegex().Match(s, i);
            if (uri.Success)
            {
                flush();
                nodes.Add(new MdLink(uri.Groups[1].Value, null, [new MdText(uri.Groups[1].Value)]));
                return i + uri.Length;
            }

            var email = EmailAutolinkRegex().Match(s, i);
            if (email.Success)
            {
                flush();
                nodes.Add(new MdLink("mailto:" + email.Groups[1].Value, null, [new MdText(email.Groups[1].Value)]));
                return i + email.Length;
            }

            var tag = HtmlTagRegex().Match(s, i);
            if (tag.Success)
            {
                string name = tag.Groups[2].Value.ToLowerInvariant();
                bool closing = tag.Groups[1].Length > 0;

                if (!closing && name == "br")
                {
                    flush();
                    nodes.Add(new MdLineBreak());
                }
                else if (!closing && name == "img")
                {
                    var attrs = Attributes(tag.Groups[3].Value);
                    if (attrs.TryGetValue("src", out var src))
                    {
                        flush();
                        attrs.TryGetValue("alt", out var alt);
                        attrs.TryGetValue("title", out var title);
                        nodes.Add(new MdImage(src, title, alt ?? ""));
                    }
                }
                // Every other tag is dropped; the text between tags stays.
                return i + tag.Length;
            }

            text.Append('<');
            return i + 1;
        }

        private static Dictionary<string, string> Attributes(string source)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in HtmlAttributeRegex().Matches(source))
            {
                string value = m.Groups[2].Success ? m.Groups[2].Value
                             : m.Groups[3].Success ? m.Groups[3].Value
                             : m.Groups[4].Value;
                map.TryAdd(m.Groups[1].Value, WebUtility.HtmlDecode(value));
            }
            return map;
        }

        // -------------------------------------------------------------------- emphasis

        /// <summary>
        /// Pairs up delimiter runs in one forward pass. Finished nodes collect in
        /// <c>output</c>, and a closer only ever folds up the end of it, so the cost does not
        /// grow with the square of the paragraph.
        /// </summary>
        private static void ProcessEmphasis(List<object> nodes)
        {
            var output = new List<object>(nodes.Count);
            var depths = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);

            // Where the search for each kind of closer last came up empty: there is no point
            // looking further back than that again.
            var bottoms = new Dictionary<(char, int, bool), int>();

            for (int i = 0; i < nodes.Count; i++)
            {
                if (nodes[i] is not Delimiter { CanClose: true, Symbol: '*' or '_' or '~' } closer)
                {
                    output.Add(nodes[i]);
                    continue;
                }

                while (closer.Count > 0)
                {
                    var kind = (closer.Symbol, closer.Symbol == '~' ? closer.Count : closer.Original % 3, closer.CanOpen);
                    int oi = FindOpener(output, closer, bottoms.GetValueOrDefault(kind));
                    if (oi < 0) { bottoms[kind] = output.Count; break; }

                    var opener = (Delimiter)output[oi];
                    int use = closer.Symbol == '~' ? closer.Count : opener.Count >= 2 && closer.Count >= 2 ? 2 : 1;
                    var style = closer.Symbol == '~' ? MdStyle.Strikethrough : use == 2 ? MdStyle.Strong : MdStyle.Emphasis;

                    var inner = output.GetRange(oi + 1, output.Count - oi - 1);
                    int depth = 1;
                    foreach (var node in inner)
                        if (depths.TryGetValue(node, out int d)) depth = Math.Max(depth, d + 1);

                    if (depth > MaxEmphasisDepth)
                    {
                        // Whatever is left reads as typed.
                        output.AddRange(nodes.GetRange(i, nodes.Count - i));
                        nodes.Clear();
                        nodes.AddRange(output);
                        return;
                    }

                    opener.Count -= use;
                    closer.Count -= use;

                    int keep = opener.Count == 0 ? oi : oi + 1;
                    output.RemoveRange(keep, output.Count - keep);

                    // Whatever comes next lands from here on, so no search may stop short of it.
                    foreach (var k in bottoms.Keys.ToList()) bottoms[k] = Math.Min(bottoms[k], keep);

                    var styled = new MdStyled(style, Finish(inner));
                    depths[styled] = depth;
                    output.Add(styled);
                }

                if (closer.Count > 0) output.Add(closer);   // may still open something later
            }

            nodes.Clear();
            nodes.AddRange(output);
        }

        private static int FindOpener(List<object> output, Delimiter closer, int bottom)
        {
            for (int k = output.Count - 1; k >= bottom; k--)
            {
                if (output[k] is not Delimiter { CanOpen: true } o || o.Symbol != closer.Symbol || o.Count == 0) continue;

                if (closer.Symbol == '~')
                {
                    if (o.Count != closer.Count) continue;
                }
                else if ((o.CanClose || closer.CanOpen) &&
                         (o.Original + closer.Original) % 3 == 0 &&
                         !(o.Original % 3 == 0 && closer.Original % 3 == 0))
                {
                    continue;   // CommonMark's "rule of three"
                }
                return k;
            }
            return -1;
        }

        /// <summary>Leftover delimiters become the literal text they were typed as.</summary>
        private static List<MdInline> Finish(List<object> nodes)
        {
            var result = new List<MdInline>();
            var run = new StringBuilder();   // adjacent text is gathered here rather than joined piece by piece

            void Flush()
            {
                if (run.Length > 0) result.Add(new MdText(run.ToString()));
                run.Clear();
            }

            foreach (var node in nodes)
            {
                var inline = node switch
                {
                    Delimiter d => d.Symbol is '[' or '!' || d.Count > 0 ? new MdText(d.Text) : null,
                    MdInline m => m,
                    _ => null
                };
                if (inline is null) continue;

                if (inline is MdText t) { run.Append(t.Text); continue; }
                Flush();
                result.Add(inline);
            }
            Flush();
            return result;
        }
    }
}
