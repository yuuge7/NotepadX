using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NotepadX.Controls;
using NotepadX.Services;

namespace NotepadX.Models;

/// <summary>
/// One tab. Owns its own TextBox instance for the lifetime of the tab so that undo
/// history, caret position and scroll offset survive switching between tabs.
/// </summary>
public sealed class DocumentTab : INotifyPropertyChanged
{
    private string _title = "Untitled";
    private string? _filePath;
    private bool _isDirty;
    private bool _isActive;
    private bool _isReadOnly;
    private bool _isPreview;
    private TextEncodingInfo _encoding = TextFileIo.Utf8;
    private LineEnding _lineEnding = LineEnding.Crlf;
    private bool _bufferWritten;

    public Guid Id { get; init; } = Guid.NewGuid();

    private TextBox? _editor;
    private Action? _load;
    private int _restoredCaret;

    /// <summary>Asking for the editor of a restored tab nobody has looked at yet loads its file.</summary>
    /// <exception cref="IOException">The file could not be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The file could not be read.</exception>
    public TextBox Editor
    {
        get
        {
            Load();
            return _editor ??= CreateEditor();
        }
    }

    /// <summary>False for a restored tab whose file has not been read yet.</summary>
    public bool IsLoaded => _load is null;

    /// <summary>
    /// An editor costs close to a megabyte plus its text, so a session with many files open
    /// only pays for the ones that are looked at. <see cref="FilePath"/> has to be set first.
    /// </summary>
    public void LoadWhenNeeded(int caret, Action load)
    {
        _restoredCaret = caret;
        _load = load;
    }

    /// <summary>Does nothing when already loaded. A failure leaves the tab as it was.</summary>
    public void Load()
    {
        if (_load is not { } load) return;

        _load = null;   // the callback uses the editor itself
        try
        {
            load();
            Editor.CaretIndex = Math.Clamp(_restoredCaret, 0, Editor.Text.Length);
        }
        catch
        {
            _load = load;
            throw;
        }
    }

    public int CaretIndex => IsLoaded ? Editor.CaretIndex : _restoredCaret;

    /// <summary>Remembered while the tab is not the one shown in the editor host.</summary>
    public double ScrollOffset { get; set; }

    /// <summary>Set when the user answered "Don't save", so nothing is kept for recovery.</summary>
    public bool Discarded { get; set; }

    /// <summary>
    /// Size and timestamp of the file as this tab last read or wrote it. Comparing against
    /// the file on disk is how an edit made by another program gets noticed.
    /// </summary>
    public DateTime DiskWriteTimeUtc { get; private set; }
    public long DiskLength { get; private set; } = -1;

    /// <summary>Suppresses repeat prompts while one reload question is already on screen.</summary>
    public bool ReloadPromptOpen { get; set; }

    /// <summary>The formatted view, created the first time this tab is previewed.</summary>
    public MarkdownView? Preview { get; set; }

    /// <summary>Set whenever the text changes, so the preview is rebuilt before it is next shown.</summary>
    public bool PreviewStale { get; set; } = true;

    /// <summary>How far down the preview was read, as a fraction, while another tab is shown.</summary>
    public double PreviewScroll { get; set; }

    private TextBox CreateEditor()
    {
        var editor = new TextBox
        {
            AcceptsReturn = true,
            AcceptsTab = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top,
            Padding = new Thickness(10, 6, 10, 6),
            UndoLimit = 500,
            SpellCheck = { IsEnabled = false },
            Tag = this
        };
        editor.IsInactiveSelectionHighlightEnabled = true;
        KeepLineBreaksUniform(editor);
        editor.TextChanged += (_, _) =>
        {
            PreviewStale = true;
            _bufferWritten = false;
            if (!Suppressed) IsDirty = true;
        };
        return editor;
    }

    /// <summary>
    /// Files are held with a bare \n, but a TextBox inserts \r\n for Enter and for pasted
    /// text. The mix broke regular expressions: "$" did not match at the end of a typed
    /// line, and "(.*)" captured the stray \r. Text copied out gets \r\n back, which is
    /// what other Windows programs expect on the clipboard.
    /// </summary>
    private static void KeepLineBreaksUniform(TextBox editor)
    {
        DataObject.AddPastingHandler(editor, (_, e) =>
        {
            if (e.DataObject.GetData(DataFormats.UnicodeText, autoConvert: true) is string text && text.Contains('\r'))
                e.DataObject = new DataObject(DataFormats.UnicodeText, TextFileIo.Normalize(text));
        });

        DataObject.AddCopyingHandler(editor, (_, e) =>
        {
            if (e.DataObject.GetData(DataFormats.UnicodeText, autoConvert: true) is not string text || !text.Contains('\n')) return;
            string windows = TextFileIo.Denormalize(text, LineEnding.Crlf);
            e.DataObject.SetData(DataFormats.UnicodeText, windows);
            e.DataObject.SetData(DataFormats.Text, windows);
        });
    }

    /// <summary>
    /// Keeps the text for recovery. The session is saved after every pause in typing, and
    /// the tabs nobody touched since last time need not be written to disk again.
    /// </summary>
    public bool WriteBuffer()
    {
        if (_bufferWritten && File.Exists(AppPaths.BufferFor(Id))) return true;
        return _bufferWritten = SessionStore.WriteBuffer(Id, Editor.Text);
    }

    /// <summary>What Enter does: one \n, in place of any selection, with the caret after it.</summary>
    public static void InsertLineBreak(TextBox editor, string indent = "")
    {
        editor.SelectedText = "\n" + indent;
        editor.CaretIndex = editor.SelectionStart + editor.SelectionLength;
        editor.SelectionLength = 0;
    }

    public string Title
    {
        get => _title;
        set
        {
            if (!Set(ref _title, value)) return;
            OnPropertyChanged(nameof(DisplayTitle));
            OnPropertyChanged(nameof(AccessibleName));
            OnPropertyChanged(nameof(IsMarkdown));
        }
    }

    public string DisplayTitle => IsDirty ? Title + "*" : Title;

    /// <summary>
    /// What a screen reader announces for this tab. Without it the automation tree
    /// reports the class name, which is useless.
    /// </summary>
    public string AccessibleName => Title;

    /// <summary>What a screen reader announces for the tab as a list item.</summary>
    public override string ToString() => Title;

    public string AccessibleStatus =>
        (IsDirty ? "Unsaved changes. " : "") + (IsReadOnly ? "Read-only. " : "") + (IsPreview ? "Preview. " : "");

    public string? FilePath
    {
        get => _filePath;
        set
        {
            if (!Set(ref _filePath, value)) return;
            Title = string.IsNullOrEmpty(value) ? Title : Path.GetFileName(value);
            OnPropertyChanged(nameof(ToolTipText));
            OnPropertyChanged(nameof(HasFile));
        }
    }

    public bool HasFile => !string.IsNullOrEmpty(FilePath);

    public string ToolTipText => (FilePath ?? Title) + (IsReadOnly ? "  (read-only)" : "");

    public bool IsDirty
    {
        get => _isDirty;
        set
        {
            if (!Set(ref _isDirty, value)) return;
            OnPropertyChanged(nameof(DisplayTitle));
            OnPropertyChanged(nameof(AccessibleStatus));
        }
    }

    public bool IsActive
    {
        get => _isActive;
        set => Set(ref _isActive, value);
    }

    /// <summary>Showing the formatted Markdown instead of the editable source.</summary>
    public bool IsPreview
    {
        get => _isPreview;
        set
        {
            if (!Set(ref _isPreview, value)) return;
            OnPropertyChanged(nameof(IsEditing));
            OnPropertyChanged(nameof(AccessibleStatus));
        }
    }

    public bool IsEditing => !IsPreview;

    /// <summary>Judged by extension, so an untitled tab only previews when asked to.</summary>
    public bool IsMarkdown => Markdown.IsMarkdownFile(FilePath ?? Title);

    public bool IsReadOnly
    {
        get => _isReadOnly;
        set
        {
            if (!Set(ref _isReadOnly, value)) return;
            OnPropertyChanged(nameof(ToolTipText));
            OnPropertyChanged(nameof(AccessibleStatus));
        }
    }

    /// <summary>Records the current on-disk stamp as the one this tab is in sync with.</summary>
    public void MarkSynchronized()
    {
        if (FilePath is null) { DiskLength = -1; return; }
        try
        {
            var info = new FileInfo(FilePath);
            if (!info.Exists) { DiskLength = -1; return; }

            DiskWriteTimeUtc = info.LastWriteTimeUtc;
            DiskLength = info.Length;
            IsReadOnly = info.IsReadOnly;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiskLength = -1;
        }
    }

    /// <summary>
    /// Goes back to an earlier sync point, for unsaved text that was based on that version
    /// of the file. The file may well have moved on since.
    /// </summary>
    public void RestoreSyncPoint(DateTime writeTimeUtc, long length)
    {
        MarkSynchronized();   // for the read-only flag
        DiskWriteTimeUtc = writeTimeUtc;
        DiskLength = length;
    }

    /// <summary>True when the file changed underneath us since <see cref="MarkSynchronized"/>.</summary>
    public bool HasChangedOnDisk()
    {
        if (FilePath is null || !IsLoaded) return false;   // reading it later gets the current version
        try
        {
            var info = new FileInfo(FilePath);
            if (!info.Exists) return false;   // deletion is handled at save time instead
            if (DiskLength < 0) return true;  // there was no file when this tab last looked
            return info.LastWriteTimeUtc != DiskWriteTimeUtc || info.Length != DiskLength;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public TextEncodingInfo Encoding
    {
        get => _encoding;
        set { if (Set(ref _encoding, value)) OnPropertyChanged(nameof(EncodingLabel)); }
    }

    public string EncodingLabel => Encoding.Name;

    public LineEnding LineEnding
    {
        get => _lineEnding;
        set { if (Set(ref _lineEnding, value)) OnPropertyChanged(nameof(LineEndingLabel)); }
    }

    public string LineEndingLabel => TextFileIo.Label(LineEnding);

    /// <summary>Set while loading a file so TextChanged does not mark the tab dirty.</summary>
    public bool Suppressed { get; private set; }

    public void SetTextSilently(string text)
    {
        Suppressed = true;
        try
        {
            Editor.IsUndoEnabled = false;   // clears the stack, so loading is not undoable
            Editor.Text = text;
            Editor.CaretIndex = 0;
            Editor.IsUndoEnabled = true;
        }
        finally
        {
            Suppressed = false;
        }
        IsDirty = false;
    }

    public void ApplyOptions(AppSettings s, double zoom)
    {
        if (!IsLoaded) return;   // done along with loading

        Editor.FontFamily = SafeFont(s.FontFamily);
        Editor.FontSize = Math.Max(1, s.FontSize * 96.0 / 72.0 * zoom);
        Editor.FontWeight = s.FontBold ? FontWeights.Bold : FontWeights.Normal;
        Editor.FontStyle = s.FontItalic ? FontStyles.Italic : FontStyles.Normal;
        Editor.TextWrapping = s.WordWrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        Editor.HorizontalScrollBarVisibility = s.WordWrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        Editor.SpellCheck.IsEnabled = s.SpellCheck;
    }

    private static FontFamily SafeFont(string name)
    {
        try { return new FontFamily(name); }
        catch (Exception) { return new FontFamily("Consolas"); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged(string? name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
