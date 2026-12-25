using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NotepadX.Services;

public enum AppTheme { System, Light, Dark }
public enum OpenFilesIn { NewTab, NewWindow }
public enum SessionMode { ContinuePrevious, OpenNewTab }

public sealed class AppSettings : INotifyPropertyChanged
{
    private static AppSettings? _current;
    public static AppSettings Current => _current ??= Load();

    private AppTheme _theme = AppTheme.System;
    private string _fontFamily = "Consolas";
    private double _fontSize = 11;
    private bool _fontBold;
    private bool _fontItalic;
    private bool _wordWrap = true;
    private bool _showStatusBar = true;
    private bool _spellCheck;
    private bool _autoIndent;
    private SessionMode _sessionMode = SessionMode.ContinuePrevious;
    private bool _askToSave = true;
    private OpenFilesIn _openFilesIn = OpenFilesIn.NewTab;
    private string _defaultEncoding = "UTF-8";
    private string _defaultLineEnding = "CRLF";
    private double _zoom = 1.0;
    private bool _lineNumbers;
    private bool _wordCount;
    private bool _highlightMatches = true;
    private int _largeFileWarningMb = 20;
    private bool _openMarkdownInPreview = true;
    private bool _checkForUpdates = true;
    private string? _skippedVersion;
    private DateTime? _lastUpdateCheckUtc;
    private List<string> _findHistory = new();

    public AppTheme Theme { get => _theme; set => Set(ref _theme, value); }
    public string FontFamily { get => _fontFamily; set => Set(ref _fontFamily, value); }
    public double FontSize { get => _fontSize; set => Set(ref _fontSize, value); }
    public bool FontBold { get => _fontBold; set => Set(ref _fontBold, value); }
    public bool FontItalic { get => _fontItalic; set => Set(ref _fontItalic, value); }
    public bool WordWrap { get => _wordWrap; set => Set(ref _wordWrap, value); }
    public bool ShowStatusBar { get => _showStatusBar; set => Set(ref _showStatusBar, value); }
    public bool SpellCheck { get => _spellCheck; set => Set(ref _spellCheck, value); }
    public bool AutoIndent { get => _autoIndent; set => Set(ref _autoIndent, value); }
    public SessionMode SessionMode { get => _sessionMode; set => Set(ref _sessionMode, value); }
    public bool AskToSaveOnClose { get => _askToSave; set => Set(ref _askToSave, value); }
    public OpenFilesIn OpenFilesIn { get => _openFilesIn; set => Set(ref _openFilesIn, value); }
    public string DefaultEncoding { get => _defaultEncoding; set => Set(ref _defaultEncoding, value); }
    public string DefaultLineEnding { get => _defaultLineEnding; set => Set(ref _defaultLineEnding, value); }
    public double Zoom { get => _zoom; set => Set(ref _zoom, value); }
    public bool ShowLineNumbers { get => _lineNumbers; set => Set(ref _lineNumbers, value); }
    public bool ShowWordCount { get => _wordCount; set => Set(ref _wordCount, value); }
    public bool HighlightAllMatches { get => _highlightMatches; set => Set(ref _highlightMatches, value); }
    public int LargeFileWarningMb { get => _largeFileWarningMb; set => Set(ref _largeFileWarningMb, value); }
    public bool OpenMarkdownInPreview { get => _openMarkdownInPreview; set => Set(ref _openMarkdownInPreview, value); }

    /// <summary>Asks GitHub once a day whether there is a newer release. The only thing that uses the network.</summary>
    public bool CheckForUpdates { get => _checkForUpdates; set => Set(ref _checkForUpdates, value); }
    /// <summary>A release the user chose not to be told about again, e.g. "1.9".</summary>
    public string? SkippedVersion { get => _skippedVersion; set => Set(ref _skippedVersion, value); }
    public DateTime? LastUpdateCheckUtc { get => _lastUpdateCheckUtc; set => Set(ref _lastUpdateCheckUtc, value); }

    public List<string> FindHistory { get => _findHistory; set => Set(ref _findHistory, value ?? new()); }

    private const int FindHistoryLimit = 15;

    /// <summary>Most recent first, no duplicates.</summary>
    public void RememberSearch(string term)
    {
        if (string.IsNullOrWhiteSpace(term)) return;

        var list = new List<string>(FindHistory);
        list.RemoveAll(t => string.Equals(t, term, StringComparison.Ordinal));
        list.Insert(0, term);
        if (list.Count > FindHistoryLimit) list.RemoveRange(FindHistoryLimit, list.Count - FindHistoryLimit);

        FindHistory = list;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                return Parse(File.ReadAllText(AppPaths.SettingsFile));
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // A corrupt settings file must never stop the editor from opening.
        }
        return new AppSettings();
    }

    /// <summary>
    /// Reads settings and pulls anything out of range back in. The file can be edited by
    /// hand, and a font size of 0 or a zoom of 1e9 would otherwise take the window down.
    /// </summary>
    public static AppSettings Parse(string json)
    {
        var s = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        var d = new AppSettings();

        if (string.IsNullOrWhiteSpace(s.FontFamily)) s.FontFamily = d.FontFamily;
        s.FontSize = double.IsFinite(s.FontSize) && s.FontSize > 0 ? Math.Clamp(s.FontSize, 4, 200) : d.FontSize;
        s.Zoom = double.IsFinite(s.Zoom) && s.Zoom > 0 ? Math.Clamp(s.Zoom, 0.2, 5.0) : d.Zoom;
        s.DefaultEncoding = TextFileIo.ByName(s.DefaultEncoding).Name;
        s.DefaultLineEnding ??= d.DefaultLineEnding;
        if (!Enum.IsDefined(s.Theme)) s.Theme = d.Theme;
        if (!Enum.IsDefined(s.SessionMode)) s.SessionMode = d.SessionMode;
        if (!Enum.IsDefined(s.OpenFilesIn)) s.OpenFilesIn = d.OpenFilesIn;
        s.FindHistory = s.FindHistory.Where(t => !string.IsNullOrEmpty(t)).Take(FindHistoryLimit).ToList();
        return s;
    }

    /// <summary>Puts every preference back to its default. What the user did, such as searches, stays.</summary>
    public void Reset()
    {
        var d = new AppSettings();
        Theme = d.Theme;
        FontFamily = d.FontFamily;
        FontSize = d.FontSize;
        FontBold = d.FontBold;
        FontItalic = d.FontItalic;
        WordWrap = d.WordWrap;
        ShowStatusBar = d.ShowStatusBar;
        SpellCheck = d.SpellCheck;
        AutoIndent = d.AutoIndent;
        SessionMode = d.SessionMode;
        AskToSaveOnClose = d.AskToSaveOnClose;
        OpenFilesIn = d.OpenFilesIn;
        DefaultEncoding = d.DefaultEncoding;
        DefaultLineEnding = d.DefaultLineEnding;
        Zoom = d.Zoom;
        ShowLineNumbers = d.ShowLineNumbers;
        ShowWordCount = d.ShowWordCount;
        HighlightAllMatches = d.HighlightAllMatches;
        LargeFileWarningMb = d.LargeFileWarningMb;
        OpenMarkdownInPreview = d.OpenMarkdownInPreview;
        CheckForUpdates = d.CheckForUpdates;
        SkippedVersion = d.SkippedVersion;
    }

    public void Save()
    {
        try
        {
            AtomicFile.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
