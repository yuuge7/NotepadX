using System.Buffers;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace NotepadX.Controls;

/// <summary>
/// Draws logical line numbers beside a TextBox. Word wrap means one logical line can
/// occupy several visual lines, so a number is painted only on the visual line that
/// actually starts a logical one.
/// </summary>
public sealed class LineNumberGutter : FrameworkElement
{
    private TextBox? _editor;
    private int _lineCount = 1;
    private bool _retryPending;

    /// <summary>
    /// False when the text holds one of the rare characters a TextBox also starts a new line
    /// for, such as a form feed. Those do not count as lines anywhere else.
    /// </summary>
    private bool _onlyPlainBreaks;

    private readonly DispatcherTimer _recount;
    private readonly List<(int Line, int Row)> _rows = [];
    private readonly Dictionary<int, FormattedText> _numbers = [];
    private (Typeface Typeface, double Size, Brush Brush, double PixelsPerDip)? _numberLook;

    public static readonly DependencyProperty ForegroundProperty =
        DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(LineNumberGutter),
            new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CurrentLineForegroundProperty =
        DependencyProperty.Register(nameof(CurrentLineForeground), typeof(Brush), typeof(LineNumberGutter),
            new FrameworkPropertyMetadata(Brushes.DodgerBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SeparatorBrushProperty =
        DependencyProperty.Register(nameof(SeparatorBrush), typeof(Brush), typeof(LineNumberGutter),
            new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public Brush CurrentLineForeground
    {
        get => (Brush)GetValue(CurrentLineForegroundProperty);
        set => SetValue(CurrentLineForegroundProperty, value);
    }

    public Brush SeparatorBrush
    {
        get => (Brush)GetValue(SeparatorBrushProperty);
        set => SetValue(SeparatorBrushProperty, value);
    }

    public LineNumberGutter()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        _recount = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _recount.Tick += (_, _) => RecountLines();
    }

    public void Attach(TextBox? editor)
    {
        if (ReferenceEquals(_editor, editor)) return;

        if (_editor is not null)
        {
            _editor.TextChanged -= OnEditorTextChanged;
            _editor.SelectionChanged -= OnEditorInvalidated;
            _editor.SizeChanged -= OnEditorInvalidated;
            _editor.RemoveHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnEditorScrolled));
        }

        _editor = editor;
        _recount.Stop();
        _numbers.Clear();

        if (_editor is not null)
        {
            _editor.TextChanged += OnEditorTextChanged;
            _editor.SelectionChanged += OnEditorInvalidated;
            _editor.SizeChanged += OnEditorInvalidated;
            // The inner ScrollViewer is not reachable until the template is applied, but
            // its ScrollChanged is a routed event that reaches the TextBox itself.
            _editor.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnEditorScrolled));
            RecountLines();
        }

        Refresh();
    }

    /// <summary>Call after anything that changes metrics without changing text, such as zoom.</summary>
    public void Refresh()
    {
        InvalidateMeasure();
        InvalidateVisual();
    }

    private void OnEditorTextChanged(object? sender, TextChangedEventArgs e)
    {
        // The total only decides how wide the gutter is, so while someone types it can wait.
        if (e.Changes.Any(c => c.AddedLength > LargeChange || c.RemovedLength > LargeChange))
        {
            RecountLines();
        }
        else
        {
            _recount.Stop();
            _recount.Start();
        }
        InvalidateVisual();
    }

    private const int LargeChange = 200;

    private void OnEditorInvalidated(object? sender, EventArgs e) => InvalidateVisual();

    private void OnEditorScrolled(object? sender, ScrollChangedEventArgs e) => InvalidateVisual();

    private void RecountLines()
    {
        _recount.Stop();
        var text = _editor is null ? "" : _editor.Text.AsSpan();
        int count = text.Count('\n') + 1;
        bool onlyPlainBreaks = !text.ContainsAny(OtherBreaks);
        if (count == _lineCount && onlyPlainBreaks == _onlyPlainBreaks) return;

        _lineCount = count;
        _onlyPlainBreaks = onlyPlainBreaks;
        Refresh();
    }

    private static readonly SearchValues<char> OtherBreaks = SearchValues.Create("\v\f\r\u0085\u2028\u2029");

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_editor is null || Visibility != Visibility.Visible) return new Size(0, 0);

        int digits = Math.Max(2, _lineCount.ToString(CultureInfo.InvariantCulture).Length);
        var sample = BuildText(new string('8', digits), Foreground);
        return new Size(sample.Width + 20, 0);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var editor = _editor;
        if (editor is null || editor.ActualHeight <= 0) return;

        double width = ActualWidth;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, ActualHeight));

        // Switching tabs reparents the editor, and until it has been laid out again its
        // line queries report an empty document while GetFirstVisibleLineIndex still
        // answers 0. Asking for line 0 of a zero-line box throws, so wait for the retry.
        int visualLines = LineCountOf(editor);
        if (visualLines <= 0) { ScheduleRetry(); return; }

        int firstVisual, lastVisual;
        try
        {
            firstVisual = editor.GetFirstVisibleLineIndex();
            lastVisual = editor.GetLastVisibleLineIndex();
        }
        catch (Exception)
        {
            ScheduleRetry();
            return;
        }

        if (firstVisual < 0 || lastVisual < firstVisual) { ScheduleRetry(); return; }
        if (firstVisual >= visualLines) { ScheduleRetry(); return; }
        lastVisual = Math.Min(lastVisual, visualLines - 1);

        _rows.Clear();
        int caretLine;
        double top, lineHeight;
        try
        {
            // Every line of a TextBox is as high as the others, and asking for a position
            // makes it lay out that line again. So ask for two and work out the rest.
            top = editor.GetRectFromCharacterIndex(editor.GetCharacterIndexFromLineIndex(firstVisual)).Top;
            double bottom = editor.GetRectFromCharacterIndex(editor.GetCharacterIndexFromLineIndex(lastVisual)).Top;
            if (!double.IsFinite(top) || !double.IsFinite(bottom)) { ScheduleRetry(); return; }
            lineHeight = (bottom - top) / Math.Max(1, lastVisual - firstVisual);

            // Without wrapping the TextBox knows the numbers itself. Its text is better left
            // alone, because after every change it can only be had as a fresh copy of it all.
            caretLine = editor.TextWrapping == TextWrapping.NoWrap && _onlyPlainBreaks
                ? FindRows(editor, firstVisual, lastVisual)
                : FindRowsInText(editor, firstVisual, lastVisual);
        }
        catch (Exception)
        {
            // The layout moved under us mid-render.
            ScheduleRetry();
            return;
        }

        if (_rows.Count > 0 && _rows[^1].Line > _lineCount)
        {
            // Lines were added faster than they are counted. Make room for the numbers now.
            _lineCount = _rows[^1].Line;
            Dispatcher.BeginInvoke(InvalidateMeasure, DispatcherPriority.Loaded);
        }

        dc.PushClip(new RectangleGeometry(new Rect(0, 0, width, ActualHeight)));

        foreach (var (line, row) in _rows)
        {
            var formatted = line == caretLine
                ? BuildText(line.ToString(CultureInfo.CurrentCulture), CurrentLineForeground)
                : NumberText(line);
            dc.DrawText(formatted, new Point(width - 10 - formatted.Width, top + row * lineHeight));
        }

        dc.Pop();

        var pen = new Pen(SeparatorBrush, 1);
        pen.Freeze();
        dc.DrawLine(pen, new Point(width - 0.5, 0), new Point(width - 0.5, ActualHeight));
    }

    /// <summary>
    /// Lists the numbers to paint in <see cref="_rows"/>, each with how many visual lines it is
    /// below the first visible one, and returns the number of the line the caret is on.
    /// </summary>
    private int FindRows(TextBox editor, int firstVisual, int lastVisual)
    {
        for (int visual = firstVisual; visual <= lastVisual; visual++)
            _rows.Add((visual + 1, visual - firstVisual));

        return editor.GetLineIndexFromCharacterIndex(editor.CaretIndex) + 1;
    }

    private int FindRowsInText(TextBox editor, int firstVisual, int lastVisual)
    {
        var text = editor.Text.AsSpan();
        int logical = 1;
        int counted = 0;

        for (int visual = firstVisual; visual <= lastVisual; visual++)
        {
            int start = Math.Min(editor.GetCharacterIndexFromLineIndex(visual), text.Length);
            logical += text[counted..start].Count('\n');
            counted = start;

            // A wrapped continuation does not start a logical line, so it gets no number.
            if (start == 0 || text[start - 1] == '\n') _rows.Add((logical, visual - firstVisual));
        }

        return text[..Math.Min(editor.CaretIndex, text.Length)].Count('\n') + 1;
    }

    /// <summary>Visual line count, or 0 when the editor has no usable layout yet.</summary>
    private static int LineCountOf(TextBox editor)
    {
        try
        {
            return Math.Max(0, editor.LineCount);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// A render triggered by TextChanged can land before the editor has re-laid out, and
    /// the line queries then report nothing. One deferred repaint at layout priority
    /// covers that without turning into a render loop.
    /// </summary>
    private void ScheduleRetry()
    {
        if (_retryPending) return;
        _retryPending = true;

        Dispatcher.BeginInvoke(() =>
        {
            _retryPending = false;
            InvalidateVisual();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// The visible numbers are nearly the same ones at every paint, and laying out text is
    /// the expensive part of painting them.
    /// </summary>
    private FormattedText NumberText(int line)
    {
        var look = (Typeface: EditorTypeface(), Size: _editor?.FontSize ?? 14, Brush: Foreground,
                    VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (_numberLook != look || _numbers.Count > 1000)
        {
            _numbers.Clear();
            _numberLook = look;
        }

        if (!_numbers.TryGetValue(line, out var formatted))
            _numbers[line] = formatted = BuildText(line.ToString(CultureInfo.CurrentCulture), Foreground);
        return formatted;
    }

    private Typeface EditorTypeface() => _editor is null
        ? new Typeface("Consolas")
        : new Typeface(_editor.FontFamily, _editor.FontStyle, _editor.FontWeight, _editor.FontStretch);

    private FormattedText BuildText(string value, Brush brush) => new(
        value,
        CultureInfo.CurrentCulture,
        FlowDirection.LeftToRight,
        EditorTypeface(),
        _editor?.FontSize ?? 14,
        brush,
        VisualTreeHelper.GetDpi(this).PixelsPerDip);
}
