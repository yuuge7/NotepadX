using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NotepadX.Services;

namespace NotepadX.Controls;

/// <summary>A rendered document plus the heading each <c>#anchor</c> points at.</summary>
public sealed record RenderedMarkdown(FlowDocument Document, IReadOnlyDictionary<string, Block> Anchors);

/// <summary>
/// Where the preview takes its colours from. On screen they follow the current theme; on
/// paper they are always the light palette, whatever the window looks like.
/// </summary>
public static class MarkdownPalette
{
    private static ResourceDictionary? _paper;

    public static Brush Screen(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;

    public static Brush Paper(string key)
    {
        _paper ??= new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Themes/Light.xaml", UriKind.Absolute)
        };
        return _paper[key] as Brush ?? Brushes.Black;
    }
}

/// <summary>
/// Lays parsed Markdown out as a FlowDocument. Reading type is deliberately set apart
/// from the editor: Sitka, the serif Windows ships for long-form screen reading, for body
/// text; Segoe UI Variable Display for headings; monospace only where the source is code.
/// Heading levels hang in the left margin as faint # marks, so the shape of the source
/// stays visible without sitting in the text.
/// </summary>
public sealed class MarkdownDocumentBuilder
{
    /// <summary>Width of the body column, about 75 characters of Sitka at reading size.</summary>
    public const double MeasureWidth = 700;

    /// <summary>The margin the heading marks hang in, wide enough for ######.</summary>
    public const double MarginMarkWidth = 60;

    /// <summary>Tags the runs holding heading marks, which search skips over.</summary>
    public const string MarginMark = "margin-mark";

    private const double MarkSize = 12;

    private static readonly FontFamily BodyFont = new("Sitka Text, Georgia, Cambria");
    private static readonly FontFamily HeadingFont = new("Segoe UI Variable Display, Segoe UI");
    private static readonly FontFamily UiFont = new("Segoe UI Variable Text, Segoe UI");
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Courier New");
    private static readonly FontFamily IconFont = new("Segoe MDL2 Assets");
    private static readonly Typeface MarkFace = new(MonoFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private const double BodySize = 16;
    private const double BodyLeading = 26;
    private const double TaskBoxWidth = 26;

    /// <summary>Beyond this, nested emphasis is flattened; deep Span trees exhaust WPF's layout stack.</summary>
    private const int MaxInlineNesting = 16;

    // Size, line height, space above, space below; h1 through h6.
    private static readonly (double Size, double Leading, double Above, double Below)[] HeadingMetrics =
    [
        (32, 40, 12, 18),
        (25, 32, 36, 12),
        (20, 28, 30, 10),
        (17, 26, 26, 8),
        (15, 24, 24, 8),
        (14, 22, 24, 8)
    ];

    private readonly Func<string, Brush> _brush;
    private readonly string? _baseDirectory;
    private readonly Action<string>? _navigate;
    private readonly Dictionary<string, Block> _anchors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _slugUses = new(StringComparer.Ordinal);

    private MarkdownDocumentBuilder(Func<string, Brush> brush, string? baseDirectory, Action<string>? navigate)
    {
        _brush = brush;
        _baseDirectory = baseDirectory;
        _navigate = navigate;
    }

    /// <param name="navigate">Called with a link's target when it is clicked; null leaves links inert, as on paper.</param>
    public static RenderedMarkdown Build(
        IReadOnlyList<MdBlock> blocks, string? baseDirectory, Func<string, Brush> brush, Action<string>? navigate)
    {
        var builder = new MarkdownDocumentBuilder(brush, baseDirectory, navigate);
        var doc = new FlowDocument
        {
            FontFamily = BodyFont,
            FontSize = BodySize,
            LineHeight = BodyLeading,
            Foreground = brush("App.Text"),
            Background = Brushes.Transparent,
            TextAlignment = TextAlignment.Left,
            IsOptimalParagraphEnabled = true,
            IsHyphenationEnabled = false,
            PagePadding = new Thickness(MarginMarkWidth + 24, 36, 24, 72)
        };

        foreach (var block in blocks) doc.Blocks.Add(builder.Block(block, listDepth: 0, tight: false, hanging: true));

        if (doc.Blocks.Count == 0)
        {
            doc.Blocks.Add(new Paragraph(new Run("This document is empty. Switch to Edit (Ctrl+Shift+V) to start writing."))
            {
                FontFamily = UiFont,
                FontSize = 14,
                Foreground = brush("App.TextTertiary")
            });
        }

        return new RenderedMarkdown(doc, builder._anchors);
    }

    // ------------------------------------------------------------------------ blocks

    private Block Block(MdBlock block, int listDepth, bool tight, bool hanging) => block switch
    {
        MdHeading h => Heading(h, hanging),
        MdParagraph p => Paragraph(p.Content, tight),
        MdCodeBlock c => CodeBlock(c),
        MdQuote q => Quote(q, listDepth),
        MdList l => List(l, listDepth),
        MdTable t => Table(t),
        MdRule => Rule(),
        _ => new Paragraph()
    };

    private Paragraph Heading(MdHeading h, bool hanging)
    {
        var (size, leading, above, below) = HeadingMetrics[h.Level - 1];
        var p = new Paragraph
        {
            FontFamily = HeadingFont,
            FontSize = size,
            LineHeight = leading,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, above, 0, below),
            KeepWithNext = true
        };
        if (h.Level == 6) p.Foreground = _brush("App.TextSecondary");

        if (hanging)
        {
            // Plain text rather than an embedded element, so it shares the heading's baseline
            // without adding to the line height. The indent is the mark's measured width, so
            // the heading itself still starts exactly on the column edge.
            string mark = new string('#', h.Level) + "\u00A0\u00A0";
            p.TextIndent = -new FormattedText(mark, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                MarkFace, MarkSize, Brushes.Black, 1.0).WidthIncludingTrailingWhitespace;
            p.Inlines.Add(new Run(mark)
            {
                FontFamily = MonoFont,
                FontSize = MarkSize,
                FontWeight = FontWeights.Normal,
                Foreground = _brush("App.TextTertiary"),
                Tag = MarginMark
            });
        }

        AddInlines(p.Inlines, h.Content, size, inLink: false);

        string slug = Markdown.Slug(Markdown.PlainText(h.Content));
        string unique = slug;
        int uses = _slugUses.GetValueOrDefault(slug);
        while (_anchors.ContainsKey(unique)) unique = slug + "-" + ++uses;
        _slugUses[slug] = uses;
        _anchors[unique] = p;

        return p;
    }

    private Paragraph Paragraph(IReadOnlyList<MdInline> content, bool tight)
    {
        var p = new Paragraph { Margin = new Thickness(0, 0, 0, tight ? 4 : 16) };
        AddInlines(p.Inlines, content, BodySize, inLink: false);
        return p;
    }

    private Paragraph CodeBlock(MdCodeBlock code)
    {
        var p = new Paragraph
        {
            FontFamily = MonoFont,
            FontSize = 13.5,
            LineHeight = 21,
            Background = _brush("Md.CodeBackground"),
            BorderBrush = _brush("Md.CodeBorder"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(16, 12, 16, 12),
            Margin = new Thickness(0, 2, 0, 18)
        };
        AutomationProperties.SetName(p, code.Language.Length > 0 ? code.Language + " code" : "Code");

        var lines = code.Code.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0) p.Inlines.Add(new LineBreak());
            p.Inlines.Add(new Run(lines[i].Replace("\t", "    ")));
        }
        return p;
    }

    private Section Quote(MdQuote quote, int listDepth)
    {
        var (barKey, glyph, label) = quote.Alert switch
        {
            MdAlert.Note => ("Md.Note", "\uE946", "Note"),
            MdAlert.Tip => ("Md.Tip", "\uEA80", "Tip"),
            MdAlert.Important => ("Md.Important", "\uE8C9", "Important"),
            MdAlert.Warning => ("Md.Warning", "\uE7BA", "Warning"),
            MdAlert.Caution => ("Md.Caution", "\uEA39", "Caution"),
            _ => ("Md.QuoteBar", "", "")
        };

        var section = new Section
        {
            BorderBrush = _brush(barKey),
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(18, 2, 0, 2),
            Margin = new Thickness(0, 2, 0, 18)
        };

        if (quote.Alert == MdAlert.None)
        {
            section.Foreground = _brush("App.TextSecondary");
        }
        else
        {
            var accent = _brush(barKey);
            var title = new Paragraph { FontFamily = UiFont, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = accent, Margin = new Thickness(0, 0, 0, 6) };
            title.Inlines.Add(new Run(glyph) { FontFamily = IconFont, FontWeight = FontWeights.Normal, BaselineAlignment = BaselineAlignment.Center });
            title.Inlines.Add(new Run("  " + label));
            section.Blocks.Add(title);
        }

        foreach (var block in quote.Blocks) section.Blocks.Add(Block(block, listDepth, tight: false, hanging: false));
        TrimLastMargin(section.Blocks);
        return section;
    }

    private List List(MdList list, int depth)
    {
        bool tasks = list.Items.Any(i => i.Checked is not null);
        var result = new List
        {
            MarkerStyle = list.Ordered ? TextMarkerStyle.Decimal
                        : tasks ? TextMarkerStyle.None
                        : (depth % 3) switch { 0 => TextMarkerStyle.Disc, 1 => TextMarkerStyle.Circle, _ => TextMarkerStyle.Square },
            StartIndex = Math.Max(1, list.Start),
            MarkerOffset = 10,
            Padding = new Thickness(tasks ? TaskBoxWidth + 4 : 28, 0, 0, 0),
            Margin = new Thickness(0, 0, 0, depth == 0 ? 16 : 4)
        };

        foreach (var item in list.Items)
        {
            var li = new ListItem();
            foreach (var block in item.Blocks) li.Blocks.Add(Block(block, depth + 1, list.Tight, hanging: false));
            if (li.Blocks.Count == 0) li.Blocks.Add(new Paragraph());

            if (item.Checked is bool done)
            {
                if (li.Blocks.FirstBlock is not Paragraph first)
                {
                    first = new Paragraph { Margin = new Thickness(0, 0, 0, 4) };
                    li.Blocks.InsertBefore(li.Blocks.FirstBlock, first);
                }
                first.TextIndent = -TaskBoxWidth;
                if (first.Inlines.FirstInline is { } head) first.Inlines.InsertBefore(head, TaskBox(done));
                else first.Inlines.Add(TaskBox(done));
                if (done) li.Foreground = _brush("App.TextSecondary");   // finished work recedes
            }

            if (list.Tight) TrimLastMargin(li.Blocks);
            result.ListItems.Add(li);
        }
        return result;
    }

    private InlineUIContainer TaskBox(bool done)
    {
        var box = new TextBlock
        {
            Text = done ? "\uE73D" : "\uE739",
            FontFamily = IconFont,
            FontSize = 15,
            Width = TaskBoxWidth,
            Foreground = _brush(done ? "App.Accent" : "App.TextTertiary")
        };
        AutomationProperties.SetName(box, done ? "Done" : "Not done");
        return new InlineUIContainer(box) { BaselineAlignment = BaselineAlignment.Center };
    }

    private Table Table(MdTable table)
    {
        int columns = table.Alignments.Count;
        var result = new Table
        {
            CellSpacing = 0,
            FontFamily = UiFont,
            FontSize = 14,
            LineHeight = 21,
            BorderBrush = _brush("Md.TableRule"),
            BorderThickness = new Thickness(0, 1, 0, 1),
            Margin = new Thickness(0, 4, 0, 20)
        };

        // FlowDocument tables cannot size columns to their content, so weight them by the
        // longest text each holds; a column of numbers stays narrow, prose gets room.
        for (int c = 0; c < columns; c++)
        {
            int longest = Markdown.PlainText(table.Header[c]).Length;
            foreach (var row in table.Rows) longest = Math.Max(longest, Markdown.PlainText(row[c]).Length);
            result.Columns.Add(new TableColumn { Width = new GridLength(Math.Clamp(longest, 4, 60), GridUnitType.Star) });
        }

        var group = new TableRowGroup();
        result.RowGroups.Add(group);

        group.Rows.Add(Row(table.Header, header: true, last: false));
        for (int r = 0; r < table.Rows.Count; r++)
            group.Rows.Add(Row(table.Rows[r], header: false, last: r == table.Rows.Count - 1));

        return result;

        TableRow Row(IReadOnlyList<IReadOnlyList<MdInline>> cells, bool header, bool last)
        {
            var row = new TableRow();
            if (header) row.FontWeight = FontWeights.SemiBold;

            for (int c = 0; c < columns; c++)
            {
                // A fixed line box keeps every cell on one baseline, even one holding only
                // smaller code text.
                var p = new Paragraph
                {
                    Margin = new Thickness(0),
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    TextAlignment = table.Alignments[c] switch
                    {
                        MdAlign.Center => TextAlignment.Center,
                        MdAlign.Right => TextAlignment.Right,
                        _ => TextAlignment.Left
                    }
                };
                AddInlines(p.Inlines, cells[c], 14, inLink: false);

                // No vertical rules: the outer columns sit flush with the body text.
                row.Cells.Add(new TableCell(p)
                {
                    Padding = new Thickness(c == 0 ? 0 : 10, 7, c == columns - 1 ? 0 : 10, 7),
                    BorderBrush = _brush(header ? "Md.TableRule" : "Md.Rule"),
                    BorderThickness = new Thickness(0, 0, 0, last ? 0 : 1)
                });
            }
            return row;
        }
    }

    private BlockUIContainer Rule() =>
        new(new Border { Height = 1, Background = _brush("Md.Rule"), SnapsToDevicePixels = true })
        {
            Margin = new Thickness(0, 14, 0, 30)
        };

    private static void TrimLastMargin(BlockCollection blocks)
    {
        if (blocks.LastBlock is { } last)
            last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
    }

    // ------------------------------------------------------------------------ inlines

    private void AddInlines(InlineCollection target, IReadOnlyList<MdInline> inlines, double size, bool inLink, int depth = 0)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case MdText t:
                    target.Add(new Run(t.Text));
                    break;

                case MdSoftBreak:
                    target.Add(new Run(" "));
                    break;

                case MdLineBreak:
                    target.Add(new LineBreak());
                    break;

                case MdCode c:
                    target.Add(new Run(c.Code)
                    {
                        FontFamily = MonoFont,
                        FontSize = Math.Round(size * 0.85, 1),
                        Background = _brush("Md.CodeBackground")
                    });
                    break;

                case MdStyled s when depth >= MaxInlineNesting:
                    target.Add(new Run(Markdown.PlainText(s.Content)));   // absurd nesting reads as plain text
                    break;

                case MdStyled s:
                    Span span = s.Style switch
                    {
                        MdStyle.Emphasis => new Italic(),
                        MdStyle.Strong => new Bold(),
                        _ => new Span { TextDecorations = TextDecorations.Strikethrough }
                    };
                    AddInlines(span.Inlines, s.Content, size, inLink, depth + 1);
                    target.Add(span);
                    break;

                case MdLink l when inLink:
                    AddInlines(target, l.Content, size, inLink, depth + 1);   // a link inside a link keeps its text only
                    break;

                case MdLink l:
                    target.Add(Link(l.Url, l.Title, l.Content, size));
                    break;

                case MdImage image:
                    target.Add(Image(image, size, inLink));
                    break;
            }
        }
    }

    private Hyperlink Link(string url, string? title, IReadOnlyList<MdInline> content, double size)
    {
        var accent = _brush("App.Accent");
        var link = new Hyperlink
        {
            Foreground = accent,
            TextDecorations = Underline(accent, 0.4),
            ToolTip = string.IsNullOrEmpty(title) ? url : title + "\n" + url,
            Focusable = _navigate is not null
        };

        // A quiet underline at rest that firms up under the pointer: still a link without
        // colour, but not a wall of rules across link-heavy prose.
        link.MouseEnter += (_, _) => link.TextDecorations = Underline(accent, 1);
        link.MouseLeave += (_, _) => link.TextDecorations = Underline(accent, 0.4);
        if (_navigate is { } navigate) link.Click += (_, _) => navigate(url);

        if (content.Count == 0) link.Inlines.Add(new Run(url));
        else AddInlines(link.Inlines, content, size, inLink: true);
        return link;
    }

    private static TextDecorationCollection Underline(Brush brush, double opacity)
    {
        var faded = brush.CloneCurrentValue();
        faded.Opacity = opacity;
        var pen = new Pen(faded, 1);
        pen.Freeze();
        var decorations = new TextDecorationCollection
        {
            new TextDecoration(TextDecorationLocation.Underline, pen, 1, TextDecorationUnit.FontRecommended, TextDecorationUnit.Pixel)
        };
        decorations.Freeze();
        return decorations;
    }

    private Inline Image(MdImage image, double size, bool inLink)
    {
        string? path = MarkdownLinks.ResolveImage(image.Url, _baseDirectory);
        if (path is not null && File.Exists(path))
        {
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;   // do not hold the file open
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bitmap.UriSource = new Uri(path);
                bitmap.EndInit();
                bitmap.Freeze();

                var element = new Image
                {
                    Source = bitmap,
                    Stretch = Stretch.Uniform,
                    StretchDirection = StretchDirection.DownOnly,
                    MaxWidth = MeasureWidth,
                    ToolTip = string.IsNullOrEmpty(image.Alt) ? null : image.Alt
                };
                RenderOptions.SetBitmapScalingMode(element, BitmapScalingMode.HighQuality);
                AutomationProperties.SetName(element, image.Alt);
                return new InlineUIContainer(element) { BaselineAlignment = BaselineAlignment.Bottom };
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException
                                           or ArgumentException or InvalidOperationException or ExternalException
                                           or FormatException or ArithmeticException or OutOfMemoryException)
            {
                // Unreadable or not really an image: fall through to the description.
            }
        }

        // Web images are never downloaded (NotepadX makes no network requests), so the
        // reader gets the description and, outside a link, a way to open it in the browser.
        var target = MarkdownLinks.Resolve(image.Url, _baseDirectory);
        string label = image.Alt.Length > 0 ? image.Alt : Path.GetFileName(image.Url.Split('?', '#')[0]);
        if (label.Length == 0) label = "Image";

        string tip = target.Kind == LinkKind.Web
            ? "Web image, not downloaded: " + image.Url
            : "Image not found: " + image.Url;

        Span placeholder = inLink || target.Kind != LinkKind.Web
            ? new Span { Foreground = _brush("App.TextSecondary") }
            : Link(image.Url, image.Title, [], size);
        placeholder.Inlines.Clear();
        placeholder.Inlines.Add(new Run("\uE91B\u2009") { FontFamily = IconFont, FontSize = Math.Round(size * 0.8), BaselineAlignment = BaselineAlignment.Center });
        placeholder.Inlines.Add(new Run(label));
        placeholder.ToolTip = tip;
        return placeholder;
    }
}
