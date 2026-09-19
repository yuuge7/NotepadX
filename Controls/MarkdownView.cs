using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NotepadX.Services;

namespace NotepadX.Controls;

/// <summary>
/// The formatted, read-only view of a Markdown tab. Holds one rendered FlowDocument,
/// keeps its text column centred at a readable width, and searches what the reader sees
/// rather than the source.
/// </summary>
public sealed class MarkdownView : FlowDocumentScrollViewer
{
    private ScrollViewer? _scroller;
    private IReadOnlyDictionary<string, Block> _anchors = new Dictionary<string, Block>();

    // Search runs over the rendered text; each run remembers where it starts in it.
    private string? _plainText;
    private List<(Run Run, int Start)> _runs = [];
    private int _matchStart;
    private int _matchLength;

    // A viewer only paints its selection while it has focus, and during incremental
    // search the focus stays in the find box, so matches are drawn on a layer of their own.
    private MatchLayer? _layer;
    private (TextPointer Start, TextPointer End)? _current;
    private List<(TextPointer Start, TextPointer End)> _matches = [];

    /// <summary>Raised with the raw target of a clicked link.</summary>
    public event Action<string>? LinkClicked;

    public MarkdownView()
    {
        IsToolBarVisible = false;
        IsSelectionEnabled = true;
        IsInactiveSelectionHighlightEnabled = true;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        Background = Brushes.Transparent;
        Focusable = true;
        FocusVisualStyle = null;   // the editor draws no focus frame either
        MinZoom = 20;
        MaxZoom = 500;
        SelectionOpacity = 0.4;
        SetResourceReference(SelectionBrushProperty, "App.Selection");

        // Display mode suits the editor's monospace grid; running prose wants ideal spacing.
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        AutomationProperties.SetName(this, "Formatted document");

        SizeChanged += (_, _) => FitColumn();
        IsKeyboardFocusWithinChanged += (_, _) => _layer?.InvalidateVisual();
    }

    public override void OnApplyTemplate()
    {
        if (_scroller is not null) _scroller.ScrollChanged -= OnScrollChanged;
        base.OnApplyTemplate();
        _scroller = GetTemplateChild("PART_ContentHost") as ScrollViewer;
        if (_scroller is not null) _scroller.ScrollChanged += OnScrollChanged;
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e) => _layer?.InvalidateVisual();

    public void Render(string markdown, string? baseDirectory)
    {
        var rendered = MarkdownDocumentBuilder.Build(
            Markdown.Parse(markdown), baseDirectory, MarkdownPalette.Screen, url => LinkClicked?.Invoke(url));

        Document = rendered.Document;
        _anchors = rendered.Anchors;
        _plainText = null;
        _runs = [];
        _matchStart = _matchLength = 0;
        _current = null;
        _matches = [];
        _layer?.InvalidateVisual();
        FitColumn();
    }

    /// <summary>A copy of the document for printing: light palette, inert links.</summary>
    public static FlowDocument RenderForPaper(string markdown, string? baseDirectory) =>
        MarkdownDocumentBuilder.Build(Markdown.Parse(markdown), baseDirectory, MarkdownPalette.Paper, navigate: null).Document;

    public void SetZoom(double factor)
    {
        Zoom = Math.Clamp(factor * 100, MinZoom, MaxZoom);
        FitColumn();
    }

    /// <summary>
    /// Centres a fixed reading measure in whatever width the window offers. Padding is
    /// in document units, so the zoom factor is divided back out first.
    /// </summary>
    private void FitColumn()
    {
        if (Document is null || ActualWidth <= 0) return;

        double scale = Math.Max(0.2, Zoom / 100.0);
        double width = (ActualWidth - SystemParameters.VerticalScrollBarWidth) / scale;
        double side = (width - MarkdownDocumentBuilder.MeasureWidth) / 2;

        Document.PagePadding = new Thickness(
            Math.Max(MarkdownDocumentBuilder.MarginMarkWidth + 16, side), 36,
            Math.Max(24, side), 72);
    }

    // ------------------------------------------------------------------------ scrolling

    /// <summary>How far down the document is scrolled, from 0 at the top to 1 at the end.</summary>
    public double ScrollFraction
    {
        get
        {
            if (_scroller is null || _scroller.ScrollableHeight <= 0) return 0;
            return _scroller.VerticalOffset / _scroller.ScrollableHeight;
        }
    }

    /// <summary>Scrolls once layout has settled; a freshly rendered document has no height yet.</summary>
    public void ScrollToFraction(double fraction)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_scroller is not null) _scroller.ScrollToVerticalOffset(Math.Clamp(fraction, 0, 1) * _scroller.ScrollableHeight);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Brings a heading to the top of the view. Accepts either a slug or the heading text.</summary>
    public bool ScrollToAnchor(string name)
    {
        if (!_anchors.TryGetValue(name, out var block) &&
            !_anchors.TryGetValue(Markdown.Slug(name), out block))
            return false;

        Dispatcher.BeginInvoke(() => Reveal(block.ContentStart, toTop: true), DispatcherPriority.Loaded);
        return true;
    }

    private void Reveal(TextPointer at, bool toTop)
    {
        if (_scroller?.Content is not FrameworkElement scope) return;

        var rect = at.GetCharacterRect(LogicalDirection.Forward);
        if (rect.IsEmpty)
        {
            (at.Parent as FrameworkContentElement)?.BringIntoView();
            return;
        }

        // A target rect as tall as the viewport lands the heading at the top; a padded one
        // keeps a search match clear of the edges instead of pinned against them.
        double view = _scroller.ViewportHeight / Math.Max(0.2, Zoom / 100.0);
        scope.BringIntoView(toTop
            ? new Rect(rect.X, Math.Max(0, rect.Top - 24), 1, view)
            : new Rect(rect.X, Math.Max(0, rect.Top - view / 3), 1, rect.Height + view * 2 / 3));
    }

    // ------------------------------------------------------------------------ clipboard

    public string SelectedText => Selection?.Text ?? "";

    public void CopySelection()
    {
        if (ApplicationCommands.Copy.CanExecute(null, this)) ApplicationCommands.Copy.Execute(null, this);
    }

    public void SelectAll()
    {
        if (Document is not null) Selection?.Select(Document.ContentStart, Document.ContentEnd);
    }

    // ------------------------------------------------------------------------ search

    public int CountMatches(string pattern, SearchOptions options) =>
        DocumentSearch.Count(PlainText, pattern, options);

    /// <summary>
    /// Selects the next match in the rendered text. <paramref name="fromCurrent"/> steps
    /// past the current match; without it, typing in the find box refines the match in place.
    /// </summary>
    public bool Find(string pattern, SearchOptions options, bool backwards, bool fromCurrent, bool wrap)
    {
        string text = PlainText;
        int start = fromCurrent && _matchLength > 0 && !backwards ? _matchStart + _matchLength : _matchStart;

        var hit = DocumentSearch.FindWrapped(text, pattern, start, backwards, options, wrap);
        _current = hit is { } h ? RangeOf(h) : null;
        EnsureLayer()?.InvalidateVisual();
        if (hit is not { } found || _current is not { } range) return false;
        var (from, to) = range;

        _matchStart = found.Index;
        _matchLength = found.Length;
        Selection?.Select(from, to);
        Dispatcher.BeginInvoke(() => Reveal(from, toTop: false), DispatcherPriority.Loaded);
        return true;
    }

    /// <summary>
    /// Marks every match of <paramref name="pattern"/>, or with <paramref name="all"/> false
    /// only the current one. An empty pattern clears the lot.
    /// </summary>
    public void HighlightMatches(string pattern, SearchOptions options, bool all)
    {
        _matches = [];
        if (pattern.Length == 0) _current = null;
        else if (all)
        {
            // Bounded so a one-letter search in a long document stays responsive.
            foreach (var hit in DocumentSearch.FindAll(PlainText, pattern, options).Take(2000))
                if (RangeOf(hit) is { } range) _matches.Add(range);
        }
        EnsureLayer()?.InvalidateVisual();
    }

    private (TextPointer, TextPointer)? RangeOf(SearchHit hit)
    {
        var from = PointerAt(hit.Index, isEnd: false);
        var to = PointerAt(hit.Index + hit.Length, isEnd: true);
        return from is null || to is null ? null : (from, to);
    }

    private MatchLayer? EnsureLayer()
    {
        if (_layer is not null) return _layer;
        if (_scroller?.Content is not FrameworkElement scope || AdornerLayer.GetAdornerLayer(scope) is not { } layer) return null;

        _layer = new MatchLayer(scope, this);
        layer.Add(_layer);
        return _layer;
    }

    private string PlainText
    {
        get
        {
            if (_plainText is not null) return _plainText;

            var sb = new StringBuilder();
            _runs = [];
            if (Document is not null)
                foreach (var block in Document.Blocks) Collect(block, sb, _runs);
            return _plainText = sb.ToString();
        }
    }

    private static void Collect(Block block, StringBuilder sb, List<(Run, int)> runs)
    {
        switch (block)
        {
            case Paragraph p:
                // Paragraphs are separated so a match cannot silently join two of them.
                if (sb.Length > 0) sb.Append('\n');
                foreach (var inline in p.Inlines) Collect(inline, sb, runs);
                break;
            case Section s:
                foreach (var b in s.Blocks) Collect(b, sb, runs);
                break;
            case List l:
                foreach (var item in l.ListItems)
                    foreach (var b in item.Blocks) Collect(b, sb, runs);
                break;
            case Table t:
                foreach (var group in t.RowGroups)
                    foreach (var row in group.Rows)
                        foreach (var cell in row.Cells)
                            foreach (var b in cell.Blocks) Collect(b, sb, runs);
                break;
        }
    }

    private static void Collect(Inline inline, StringBuilder sb, List<(Run, int)> runs)
    {
        switch (inline)
        {
            case Run { Tag: MarkdownDocumentBuilder.MarginMark }:
                break;   // heading marks are decoration, not document text
            case Run r:
                runs.Add((r, sb.Length));
                sb.Append(r.Text);
                break;
            case LineBreak:
                sb.Append('\n');
                break;
            case Span s:
                foreach (var child in s.Inlines) Collect(child, sb, runs);
                break;
        }
    }

    /// <summary>
    /// Maps an offset in the rendered text back into the document. An end offset that falls
    /// exactly on a run boundary is kept at the end of the earlier run.
    /// </summary>
    private TextPointer? PointerAt(int index, bool isEnd)
    {
        int lo = 0, hi = _runs.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            int start = _runs[mid].Start;
            if (isEnd ? start < index : start <= index) { found = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        if (found < 0) return _runs.Count > 0 ? _runs[0].Run.ContentStart : null;

        var (run, runStart) = _runs[found];
        return run.ContentStart.GetPositionAtOffset(Math.Min(index - runStart, run.Text.Length));
    }

    /// <summary>
    /// Paints search matches behind the rendered text, the preview's counterpart to the
    /// editor's <see cref="MatchHighlightAdorner"/>. The current match uses the selection
    /// colour until the viewer takes focus and paints its real selection.
    /// </summary>
    private sealed class MatchLayer(FrameworkElement scope, MarkdownView owner) : Adorner(scope)
    {
        private static readonly Brush Fallback = Freeze(new SolidColorBrush(Color.FromArgb(80, 255, 200, 0)));

        protected override void OnRender(DrawingContext dc)
        {
            if (owner._matches.Count == 0 && owner._current is null) return;

            // Character rectangles come back already zoomed, while this layer inherits the
            // zoom from the element it adorns; dividing it out avoids scaling twice.
            double scale = Math.Max(0.2, owner.Zoom / 100.0);
            double height = scope.ActualHeight;
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, scope.ActualWidth, height)));

            var others = owner.TryFindResource("App.FindHighlight") as Brush ?? Fallback;
            foreach (var (start, end) in owner._matches) Paint(dc, start, end, others, height, scale);

            if (owner._current is { } current && !owner.IsKeyboardFocusWithin &&
                owner.TryFindResource("App.Selection") is Brush selection)
            {
                var brush = selection.CloneCurrentValue();
                brush.Opacity = 0.45;
                Paint(dc, current.Start, current.End, brush, height, scale);
            }

            dc.Pop();
        }

        /// <summary>A match can wrap, so it is painted one line at a time.</summary>
        private static void Paint(DrawingContext dc, TextPointer start, TextPointer end, Brush brush, double height, double scale)
        {
            try
            {
                var from = start;
                for (int line = 0; line < 64 && from.CompareTo(end) < 0; line++)
                {
                    var next = from.GetLineStartPosition(1);
                    var until = next is null || next.CompareTo(end) >= 0 ? end : next;

                    var left = from.GetCharacterRect(LogicalDirection.Forward);
                    var right = until.GetCharacterRect(LogicalDirection.Backward);
                    if (left.IsEmpty || right.IsEmpty || left.Bottom < 0) { if (next is null) break; from = next; continue; }
                    if (left.Top / scale > height) break;   // everything further is below the view

                    if (right.Left > left.Left)
                        dc.DrawRoundedRectangle(brush, null,
                            new Rect(left.Left / scale, left.Top / scale, (right.Left - left.Left) / scale, left.Height / scale), 2, 2);

                    if (next is null) break;
                    from = next;
                }
            }
            catch (InvalidOperationException)
            {
                // Layout is being rebuilt under the paint; the next pass picks it up.
            }
        }

        private static Brush Freeze(Brush b)
        {
            b.Freeze();
            return b;
        }
    }
}
