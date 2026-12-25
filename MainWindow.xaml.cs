using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using NotepadX.Controls;
using NotepadX.Dialogs;
using NotepadX.Interop;
using NotepadX.Models;
using NotepadX.Services;

namespace NotepadX;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private const string AppName = "NotepadX";

    private DocumentTab? _activeTab;
    private double _zoom = 1.0;
    private string _statusLeft = "";
    private string _statusPosition = "Ln 1, Col 1";
    private bool _closing;

    private readonly DispatcherTimer _autosaveTimer;
    private readonly DispatcherTimer _statusTimer;
    private Point _dragStart;
    private DocumentTab? _dragTab;

    /// <summary>Snapshots of recently closed tabs, newest last, for Ctrl+Shift+T.</summary>
    private readonly List<ClosedTab> _closedTabs = [];
    private const int ClosedTabLimit = 10;

    private MatchHighlightAdorner? _highlightAdorner;
    private bool _highlightRetryPending;
    private bool _checkingDisk;

    private sealed record ClosedTab(
        string? FilePath, string Title, string Text, TextEncodingInfo Encoding,
        LineEnding LineEnding, int CaretIndex, bool WasDirty, DateTime DiskWriteTimeUtc, long DiskLength);

    public ObservableCollection<DocumentTab> Documents { get; } = new();
    public AppSettings Settings => AppSettings.Current;

    /// <summary>Drives the update bar. Shared, so every window shows the same state.</summary>
    public UpdateManager Updates => UpdateManager.Instance;

    /// <summary>The window used most recently, which is where a file opened from Explorer goes.</summary>
    public static MainWindow? LastActive { get; private set; }

    public MainWindow(SessionWindow? session)
    {
        // Commands first: they are plain properties with no change notification, so a
        // Command="{Binding ...}" evaluated during InitializeComponent would latch onto
        // null and never recover.
        BuildCommands();
        InitializeComponent();
        BuildInputBindings();

        _zoom = Settings.Zoom <= 0 ? 1.0 : Settings.Zoom;

        _autosaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _autosaveTimer.Tick += (_, _) => { StopAutosave(); App.PersistSession(); };

        _statusTimer = new DispatcherTimer { Interval = QuickStatus };
        _statusTimer.Tick += (_, _) => { _statusTimer.Stop(); UpdateStatus(); };

        Settings.PropertyChanged += OnSettingsChanged;
        ThemeManager.ThemeChanged += OnThemeChanged;

        if (session is not null) RestoreSession(session);
        if (Documents.Count == 0) NewTab(activate: true);

        StatusBarRoot.Visibility = Settings.ShowStatusBar ? Visibility.Visible : Visibility.Collapsed;

        ApplyGutterVisibility();

        Drop += OnWindowDrop;
        DragOver += OnWindowDragOver;
        StateChanged += OnWindowStateChanged;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
        // Polling on focus rather than watching the filesystem: it catches every case that
        // matters, costs one stat call, and cannot fire duplicate events off-thread.
        Activated += OnWindowActivated;
        SizeChanged += (_, _) => Rendering.Adapt(this);
        LastActive ??= this;
    }

    // ==================================================================== window chrome

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);

        NativeMethods.SetDarkTitleBar(hwnd, ThemeManager.IsDark);
        NativeMethods.TryRoundCorners(hwnd);
        NativeMethods.TryEnableMica(hwnd);
        UpdateMaximizeGlyph();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case NativeMethods.WM_GETMINMAXINFO:
                NativeMethods.ApplyMaxSizeToWorkArea(hwnd, lParam, MinWidth, MinHeight);
                handled = true;
                break;

            case NativeMethods.WM_SETTINGCHANGE:
                // Fires when the user flips the system light/dark preference or the accent, but
                // also for every unrelated setting; only the colours are worth a full repaint.
                if (lParam != IntPtr.Zero &&
                    System.Runtime.InteropServices.Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet")
                    Dispatcher.BeginInvoke(() => ThemeManager.Apply(Settings.Theme), DispatcherPriority.Background);
                break;
        }
        return IntPtr.Zero;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        RootBorder.BorderThickness = WindowState == WindowState.Maximized
            ? new Thickness(0)
            : new Thickness(1);
        UpdateMaximizeGlyph();
    }

    private void UpdateMaximizeGlyph()
    {
        MaxButton.Content = WindowState == WindowState.Maximized
            ? FindResource("Glyph.Restore")
            : FindResource("Glyph.Maximize");
        MaxButton.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximize";
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeRestore_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // ==================================================================== commands

    public ICommand NewTabCommand { get; private set; } = null!;
    public ICommand NewWindowCommand { get; private set; } = null!;
    public ICommand OpenCommand { get; private set; } = null!;
    public ICommand SaveCommand { get; private set; } = null!;
    public ICommand SaveAsCommand { get; private set; } = null!;
    public ICommand SaveAllCommand { get; private set; } = null!;
    public ICommand CloseTabCommand { get; private set; } = null!;
    public ICommand CloseSpecificTabCommand { get; private set; } = null!;
    public ICommand CloseWindowCommand { get; private set; } = null!;
    public ICommand ExitCommand { get; private set; } = null!;
    public ICommand PrintCommand { get; private set; } = null!;

    public ICommand UndoCommand { get; private set; } = null!;
    public ICommand RedoCommand { get; private set; } = null!;
    public ICommand CutCommand { get; private set; } = null!;
    public ICommand CopyCommand { get; private set; } = null!;
    public ICommand PasteCommand { get; private set; } = null!;
    public ICommand DeleteCommand { get; private set; } = null!;
    public ICommand SelectAllCommand { get; private set; } = null!;
    public ICommand TimeDateCommand { get; private set; } = null!;

    public ICommand FindCommand { get; private set; } = null!;
    public ICommand ReplaceCommand { get; private set; } = null!;
    public ICommand FindNextCommand { get; private set; } = null!;
    public ICommand FindPreviousCommand { get; private set; } = null!;
    public ICommand ReplaceOneCommand { get; private set; } = null!;
    public ICommand ReplaceAllCommand { get; private set; } = null!;
    public ICommand GoToCommand { get; private set; } = null!;
    public ICommand EscapeCommand { get; private set; } = null!;

    public ICommand ZoomInCommand { get; private set; } = null!;
    public ICommand ZoomOutCommand { get; private set; } = null!;
    public ICommand ZoomResetCommand { get; private set; } = null!;
    public ICommand NextTabCommand { get; private set; } = null!;
    public ICommand PreviousTabCommand { get; private set; } = null!;
    public ICommand SettingsCommand { get; private set; } = null!;
    public ICommand ReopenClosedTabCommand { get; private set; } = null!;
    public ICommand TextToolCommand { get; private set; } = null!;
    public ICommand TogglePreviewCommand { get; private set; } = null!;
    public ICommand ShowEditorCommand { get; private set; } = null!;
    public ICommand ShowPreviewCommand { get; private set; } = null!;

    private void BuildCommands()
    {
        NewTabCommand = new RelayCommand(() => NewTab(activate: true));
        NewWindowCommand = new RelayCommand(OpenNewWindow);
        OpenCommand = new RelayCommand(OpenWithDialog);
        SaveCommand = new RelayCommand(() => { if (ActiveTab is not null) SaveTab(ActiveTab, saveAs: false); });
        SaveAsCommand = new RelayCommand(() => { if (ActiveTab is not null) SaveTab(ActiveTab, saveAs: true); });
        SaveAllCommand = new RelayCommand(() => { foreach (var t in Documents.ToList()) if (t.IsDirty) SaveTab(t, false); });
        CloseTabCommand = new RelayCommand(() => { if (ActiveTab is not null) CloseTab(ActiveTab); });
        CloseSpecificTabCommand = new RelayCommand(p => { if (p is DocumentTab t) CloseTab(t); });
        CloseWindowCommand = new RelayCommand(Close);
        ExitCommand = new RelayCommand(() => App.ExitAll());
        PrintCommand = new RelayCommand(PrintActive);

        // The preview is read-only: anything that would change the text waits for the editor.
        UndoCommand = new RelayCommand(() => ActiveTab?.Editor.Undo(), CanEdit);
        RedoCommand = new RelayCommand(() => ActiveTab?.Editor.Redo(), CanEdit);
        CutCommand = new RelayCommand(() => ActiveTab?.Editor.Cut(), CanEdit);
        CopyCommand = new RelayCommand(() =>
        {
            if (VisiblePreview is { } view) view.CopySelection();
            else ActiveTab?.Editor.Copy();
        });
        PasteCommand = new RelayCommand(() => ActiveTab?.Editor.Paste(), CanEdit);
        DeleteCommand = new RelayCommand(() =>
        {
            var ed = ActiveTab?.Editor;
            if (ed is null) return;
            if (ed.SelectionLength == 0)
            {
                if (ed.CaretIndex >= ed.Text.Length) return;
                // An emoji is two chars; taking one leaves half a character behind.
                int at = ed.CaretIndex;
                bool pair = at + 1 < ed.Text.Length && char.IsSurrogatePair(ed.Text[at], ed.Text[at + 1]);
                ed.Select(at, pair ? 2 : 1);   // keeps the deletion on the undo stack
            }
            ed.SelectedText = "";
        }, CanEdit);
        SelectAllCommand = new RelayCommand(() =>
        {
            if (VisiblePreview is { } view) view.SelectAll();
            else ActiveTab?.Editor.SelectAll();
        });
        TimeDateCommand = new RelayCommand(InsertTimeDate, CanEdit);

        FindCommand = new RelayCommand(() => ShowFindBar(replace: false));
        ReplaceCommand = new RelayCommand(() => { ShowEditor(); ShowFindBar(replace: true); });
        FindNextCommand = new RelayCommand(() => { Settings.RememberSearch(FindBox.Text); FindStep(up: false, fromCaret: true); });
        FindPreviousCommand = new RelayCommand(() => { Settings.RememberSearch(FindBox.Text); FindStep(up: true, fromCaret: true); });
        ReplaceOneCommand = new RelayCommand(ReplaceOne, CanEdit);
        ReplaceAllCommand = new RelayCommand(ReplaceAll, CanEdit);
        GoToCommand = new RelayCommand(() => { ShowEditor(); GoToLine(); });
        // Guarded so Escape still reaches open menus and dialogs when the bar is hidden.
        EscapeCommand = new RelayCommand(HideFindBar, () => FindBar.Visibility == Visibility.Visible);

        ZoomInCommand = new RelayCommand(() => SetZoom(_zoom + 0.1));
        ZoomOutCommand = new RelayCommand(() => SetZoom(_zoom - 0.1));
        ZoomResetCommand = new RelayCommand(() => SetZoom(1.0));
        NextTabCommand = new RelayCommand(() => CycleTab(1));
        PreviousTabCommand = new RelayCommand(() => CycleTab(-1));
        SettingsCommand = new RelayCommand(OpenSettings);
        ReopenClosedTabCommand = new RelayCommand(ReopenClosedTab, () => _closedTabs.Count > 0);
        TextToolCommand = new RelayCommand(p => ApplyTextTool(p as string), _ => CanEdit());

        TogglePreviewCommand = new RelayCommand(() => { if (ActiveTab is { } tab) SetPreview(tab, !tab.IsPreview); });
        ShowEditorCommand = new RelayCommand(ShowEditor);
        ShowPreviewCommand = new RelayCommand(() => { if (ActiveTab is { } tab) SetPreview(tab, true); });
    }

    private bool CanEdit() => ActiveTab?.IsPreview != true;

    /// <summary>
    /// Shortcuts are matched during the tunnel, before the editor sees the key. TextBox
    /// swallows a few of these itself (Ctrl+H is backspace in Win32 edit controls), so
    /// waiting for the bubble to reach the window's InputBindings loses them.
    /// </summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        var mods = Keyboard.Modifiers;

        // AltGr arrives as Ctrl+Alt. On a Polish keyboard AltGr+S types a letter, and must
        // not be taken for Ctrl+Alt+S, which saves every open file.
        if (mods == (ModifierKeys.Control | ModifierKeys.Alt) && Keyboard.IsKeyDown(Key.RightAlt))
        {
            base.OnPreviewKeyDown(e);
            return;
        }

        foreach (var binding in InputBindings.OfType<KeyBinding>())
        {
            if (binding.Key != e.Key || binding.Modifiers != mods) continue;
            if (binding.Command?.CanExecute(null) != true) continue;

            binding.Command.Execute(null);
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    private void BuildInputBindings()
    {
        void Bind(ICommand command, Key key, ModifierKeys modifiers = ModifierKeys.None) =>
            InputBindings.Add(new KeyBinding(command, key, modifiers));

        Bind(NewTabCommand, Key.N, ModifierKeys.Control);
        Bind(NewWindowCommand, Key.N, ModifierKeys.Control | ModifierKeys.Shift);
        Bind(OpenCommand, Key.O, ModifierKeys.Control);
        Bind(SaveCommand, Key.S, ModifierKeys.Control);
        Bind(SaveAsCommand, Key.S, ModifierKeys.Control | ModifierKeys.Shift);
        Bind(SaveAllCommand, Key.S, ModifierKeys.Control | ModifierKeys.Alt);
        Bind(CloseTabCommand, Key.W, ModifierKeys.Control);
        Bind(CloseWindowCommand, Key.W, ModifierKeys.Control | ModifierKeys.Shift);
        Bind(PrintCommand, Key.P, ModifierKeys.Control);

        Bind(FindCommand, Key.F, ModifierKeys.Control);
        Bind(ReplaceCommand, Key.H, ModifierKeys.Control);
        Bind(GoToCommand, Key.G, ModifierKeys.Control);
        Bind(FindNextCommand, Key.F3);
        Bind(FindPreviousCommand, Key.F3, ModifierKeys.Shift);
        Bind(TimeDateCommand, Key.F5);

        Bind(ZoomInCommand, Key.OemPlus, ModifierKeys.Control);
        Bind(ZoomInCommand, Key.Add, ModifierKeys.Control);
        Bind(ZoomOutCommand, Key.OemMinus, ModifierKeys.Control);
        Bind(ZoomOutCommand, Key.Subtract, ModifierKeys.Control);
        Bind(ZoomResetCommand, Key.D0, ModifierKeys.Control);
        Bind(ZoomResetCommand, Key.NumPad0, ModifierKeys.Control);

        Bind(NextTabCommand, Key.Tab, ModifierKeys.Control);
        Bind(PreviousTabCommand, Key.Tab, ModifierKeys.Control | ModifierKeys.Shift);
        Bind(ReopenClosedTabCommand, Key.T, ModifierKeys.Control | ModifierKeys.Shift);
        Bind(TogglePreviewCommand, Key.V, ModifierKeys.Control | ModifierKeys.Shift);
        Bind(EscapeCommand, Key.Escape);
    }

    // ==================================================================== tabs

    public DocumentTab? ActiveTab
    {
        get => _activeTab;
        private set
        {
            if (ReferenceEquals(_activeTab, value)) return;

            if (value is not null && !TryLoad(value, out string? problem))
            {
                DropUnreadable(value, problem);
                return;
            }

            if (_activeTab is not null)
            {
                _activeTab.IsActive = false;
                RememberScroll(_activeTab);
            }

            _activeTab = value;

            DetachHighlighter();

            if (_activeTab is not null)
            {
                _activeTab.IsActive = true;
                ShowSurface(_activeTab);
            }
            else
            {
                EditorHost.Content = null;
                Gutter.Attach(null);
            }

            ScrollActiveTabIntoView();

            OnPropertyChanged();
            OnPropertyChanged(nameof(WindowTitle));
            OnViewModeChanged();
            UpdateStatus();
        }
    }

    /// <summary>Reads the file of a restored tab that has not been looked at yet.</summary>
    private static bool TryLoad(DocumentTab tab, [NotNullWhen(false)] out string? problem)
    {
        try
        {
            tab.Load();
            problem = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// The file went away or got locked after the session was restored. An empty tab under
    /// its name would invite saving over it, so the tab goes, as it would have at startup.
    /// </summary>
    private void DropUnreadable(DocumentTab tab, string problem)
    {
        int index = Documents.IndexOf(tab);
        tab.PropertyChanged -= OnTabPropertyChanged;
        Documents.Remove(tab);

        if (_activeTab is null || !Documents.Contains(_activeTab))
        {
            if (Documents.Count == 0) NewTab(activate: true);
            else ActiveTab = Documents[Math.Clamp(index, 0, Documents.Count - 1)];
        }

        MessageBox.Show($"Cannot open {tab.Title}:\n\n{problem}",
            AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>Puts the tab's editor, or its formatted preview, in the document area.</summary>
    private void ShowSurface(DocumentTab tab)
    {
        if (tab.IsPreview)
        {
            var view = EnsurePreview(tab);
            EditorHost.Content = view;
            Gutter.Visibility = Visibility.Collapsed;
            Gutter.Attach(null);
            view.ScrollToFraction(tab.PreviewScroll);
            Dispatcher.BeginInvoke(() =>
            {
                if (!ReferenceEquals(_activeTab, tab) || !tab.IsPreview) return;
                view.Focus();
                RefreshHighlights();
            }, DispatcherPriority.Loaded);
            return;
        }

        EditorHost.Content = tab.Editor;
        Gutter.Visibility = Settings.ShowLineNumbers ? Visibility.Visible : Visibility.Collapsed;
        Dispatcher.BeginInvoke(() =>
        {
            // Switching again before this ran would otherwise attach the gutter and
            // a second adorner to an editor that is no longer on screen.
            if (!ReferenceEquals(_activeTab, tab) || tab.IsPreview) return;

            tab.Editor.ScrollToVerticalOffset(tab.ScrollOffset);
            tab.Editor.Focus();
            if (Settings.ShowLineNumbers) Gutter.Attach(tab.Editor);
            AttachHighlighter(tab.Editor);
            RefreshHighlights();
        }, DispatcherPriority.Loaded);
    }

    private static void RememberScroll(DocumentTab tab)
    {
        if (tab.IsPreview) tab.PreviewScroll = tab.Preview?.ScrollFraction ?? 0;
        else tab.ScrollOffset = tab.Editor.VerticalOffset;
    }

    // ==================================================================== markdown preview

    /// <summary>The active tab's preview, when that is what is on screen.</summary>
    private MarkdownView? VisiblePreview => ActiveTab is { IsPreview: true } tab ? tab.Preview : null;

    public bool IsPreviewActive
    {
        get => ActiveTab?.IsPreview == true;
        set { if (ActiveTab is { } tab) SetPreview(tab, value); }
    }

    public bool IsEditActive => !IsPreviewActive;

    /// <summary>The Edit / Preview switch shows for Markdown files, and for any tab already previewed.</summary>
    public bool ShowViewSwitch => ActiveTab is { } tab && (tab.IsMarkdown || tab.IsPreview);

    private void OnViewModeChanged()
    {
        OnPropertyChanged(nameof(IsPreviewActive));
        OnPropertyChanged(nameof(IsEditActive));
        OnPropertyChanged(nameof(ShowViewSwitch));
        CommandManager.InvalidateRequerySuggested();
    }

    private void ShowEditor()
    {
        if (ActiveTab is { } tab) SetPreview(tab, false);
    }

    /// <summary>
    /// Switches a tab between its source and its formatted view, keeping the reader at
    /// the same point in the document. The two lay the same text out at very different
    /// heights, so the position carries over as a fraction of the way down.
    /// </summary>
    private void SetPreview(DocumentTab tab, bool on)
    {
        if (tab.IsPreview == on) return;

        bool shown = ReferenceEquals(tab, ActiveTab);
        double fraction = on ? EditorScrollFraction(tab.Editor) : tab.Preview?.ScrollFraction ?? 0;

        tab.IsPreview = on;
        if (on)
        {
            tab.PreviewScroll = fraction;
        }
        else
        {
            var ed = tab.Editor;
            tab.ScrollOffset = fraction * Math.Max(0, ed.ExtentHeight - ed.ViewportHeight);
        }

        if (shown)
        {
            DetachHighlighter();
            if (on) ReplaceRow.Visibility = Visibility.Collapsed;
            ShowSurface(tab);
            if (FindBar.Visibility == Visibility.Visible) UpdateMatchCount();
        }

        OnViewModeChanged();
        SchedulePersist();
    }

    private static double EditorScrollFraction(TextBox ed)
    {
        double scrollable = ed.ExtentHeight - ed.ViewportHeight;
        return scrollable > 0 ? ed.VerticalOffset / scrollable : 0;
    }

    private MarkdownView EnsurePreview(DocumentTab tab)
    {
        var view = tab.Preview;
        if (view is null)
        {
            view = new MarkdownView { ContextMenu = BuildPreviewContextMenu() };
            view.LinkClicked += url => FollowLink(tab, url);
            view.PreviewMouseWheel += Editor_PreviewMouseWheel;
            view.AllowDrop = true;
            view.PreviewDragOver += OnEditorDragOver;   // files dropped on the preview open, as on the editor
            view.PreviewDrop += OnEditorDrop;
            tab.Preview = view;
        }

        if (tab.PreviewStale)
        {
            view.Render(tab.Editor.Text, DocumentFolder(tab));
            tab.PreviewStale = false;
        }
        view.SetZoom(_zoom);
        return view;
    }

    /// <summary>Re-renders the preview on screen after its text changed, e.g. a reload from disk.</summary>
    private void RefreshVisiblePreview()
    {
        if (ActiveTab is not { IsPreview: true, PreviewStale: true, Preview: { } view } tab) return;

        double fraction = view.ScrollFraction;
        EnsurePreview(tab);
        view.ScrollToFraction(fraction);
        if (FindBar.Visibility == Visibility.Visible) UpdateMatchCount();
        Dispatcher.BeginInvoke(RefreshHighlights, DispatcherPriority.Loaded);
    }

    private static string? DocumentFolder(DocumentTab tab) =>
        tab.FilePath is null ? null : Path.GetDirectoryName(tab.FilePath);

    private void FollowLink(DocumentTab tab, string url)
    {
        var target = MarkdownLinks.Resolve(url, DocumentFolder(tab));
        switch (target.Kind)
        {
            case LinkKind.Anchor:
                tab.Preview?.ScrollToAnchor(target.Value);
                break;

            case LinkKind.Web:
                ShellOpen(target.Value);
                break;

            case LinkKind.File:
                OpenLinkedFile(target.Value, target.Fragment);
                break;

            default:
                MessageBox.Show(
                    $"This link does not open from the preview:\n\n{url}\n\n" +
                    "Web addresses, files on this PC and headings in this document do. " +
                    "Network paths and other kinds of link are left alone.",
                    AppName, MessageBoxButton.OK, MessageBoxImage.Information);
                break;
        }
    }

    /// <summary>
    /// Text opens in a tab and folders open in Explorer. Anything binary is only shown in
    /// Explorer: a link in a document must never be a way to run a program.
    /// </summary>
    private void OpenLinkedFile(string path, string? fragment)
    {
        if (Directory.Exists(path)) { ShowInExplorer(path, select: false); return; }

        if (!File.Exists(path))
        {
            MessageBox.Show($"Cannot find {Path.GetFileName(path)}.\n\n{path}",
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (TextFileIo.LooksBinary(path)) { ShowInExplorer(path, select: true); return; }

        if (OpenFiles([path]) is not null && fragment is not null) VisiblePreview?.ScrollToAnchor(fragment);
    }

    private static void ShellOpen(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    private static void ShowInExplorer(string path, bool select)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = select ? $"/select,\"{path}\"" : $"\"{path}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    public DocumentTab NewTab(bool activate, string? title = null)
    {
        var tab = new DocumentTab();
        if (title is not null) tab.Title = title;
        tab.Encoding = TextFileIo.ByName(Settings.DefaultEncoding);
        tab.LineEnding = Settings.DefaultLineEnding == "LF" ? LineEnding.Lf : LineEnding.Crlf;

        WireEditor(tab);
        tab.ApplyOptions(Settings, _zoom);
        tab.PropertyChanged += OnTabPropertyChanged;

        Documents.Add(tab);
        if (activate) ActiveTab = tab;
        SchedulePersist();
        return tab;
    }

    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DocumentTab.Title) or nameof(DocumentTab.IsDirty) or nameof(DocumentTab.FilePath))
            OnPropertyChanged(nameof(WindowTitle));

        // Saving as .md, or renaming away from it, shows or hides the Edit / Preview switch.
        if (e.PropertyName is nameof(DocumentTab.IsMarkdown) && ReferenceEquals(sender, ActiveTab))
            OnPropertyChanged(nameof(ShowViewSwitch));
    }

    private void WireEditor(DocumentTab tab)
    {
        var ed = tab.Editor;
        // Plain template on purpose: the Fluent TextBox draws a focus underline and a
        // rounded fill that make no sense for a full-window editing surface.
        ed.Style = (Style)FindResource("EditorTextBoxStyle");
        ed.SetResourceReference(ForegroundProperty, "App.Text");
        ed.SetResourceReference(TextBoxBase.SelectionBrushProperty, "App.Selection");
        ed.SetResourceReference(TextBoxBase.CaretBrushProperty, "App.Text");
        ed.SelectionOpacity = 0.4;

        AutomationProperties.SetName(ed, "Document text");

        ed.SelectionChanged += (_, _) => ScheduleStatus(edited: false);
        // Highlights are recomputed after layout: right on TextChanged the editor cannot
        // yet report which lines are visible.
        ed.TextChanged += (_, _) =>
        {
            ScheduleStatus(edited: true);
            SchedulePersist();
            if (FindBar.Visibility == Visibility.Visible)
                Dispatcher.BeginInvoke(RefreshHighlights, DispatcherPriority.Loaded);
            if (tab.IsPreview) Dispatcher.BeginInvoke(RefreshVisiblePreview, DispatcherPriority.Background);
        };
        ed.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => RefreshHighlights()));
        ed.PreviewMouseWheel += Editor_PreviewMouseWheel;
        ed.PreviewKeyDown += Editor_PreviewKeyDown;
        ed.AllowDrop = true;
        ed.PreviewDragOver += OnEditorDragOver;
        ed.PreviewDrop += OnEditorDrop;
        ed.ContextMenu = _editorMenu;
        ed.ContextMenuOpening += (_, _) => FillEditorContextMenu();
    }

    // ==================================================================== gutter & highlights

    private void ApplyGutterVisibility()
    {
        bool show = Settings.ShowLineNumbers && CanEdit();   // the preview has no source lines to number
        Gutter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Gutter.Attach(show ? ActiveTab?.Editor : null);   // following an editor costs time at every key
        Gutter.Refresh();
    }

    private void AttachHighlighter(TextBox editor)
    {
        var layer = AdornerLayer.GetAdornerLayer(editor);
        if (layer is null) return;

        _highlightAdorner = new MatchHighlightAdorner(editor);
        if (TryFindResource("App.FindHighlight") is Brush brush) _highlightAdorner.HighlightBrush = brush;
        layer.Add(_highlightAdorner);
    }

    private void DetachHighlighter()
    {
        if (_highlightAdorner is null) return;

        var layer = AdornerLayer.GetAdornerLayer(_highlightAdorner.AdornedElement);
        layer?.Remove(_highlightAdorner);
        _highlightAdorner = null;
    }

    /// <summary>
    /// Repaints the secondary match highlights. Only the visible character range is
    /// scanned, so this stays cheap on a large document.
    /// </summary>
    private void RefreshHighlights()
    {
        if (VisiblePreview is { } view)
        {
            string term = FindBar.Visibility == Visibility.Visible ? FindBox.Text : "";
            if (term.Length > 0 && DocumentSearch.TryBuild(term, CurrentSearchOptions, out _) is null) term = "";
            view.HighlightMatches(term, CurrentSearchOptions, all: Settings.HighlightAllMatches);
            return;
        }

        if (_highlightAdorner is null) return;

        var editor = ActiveTab?.Editor;
        string pattern = FindBox?.Text ?? "";

        if (editor is null || pattern.Length == 0 ||
            FindBar.Visibility != Visibility.Visible ||
            !Settings.HighlightAllMatches)
        {
            _highlightAdorner.Clear();
            return;
        }

        // A just-switched-to editor has no layout yet, so its line queries throw. Retry
        // once after layout rather than leaving the bar looking like there are no matches.
        int lineCount;
        try { lineCount = editor.LineCount; } catch (Exception) { lineCount = 0; }
        if (lineCount <= 0)
        {
            _highlightAdorner.Clear();
            if (!_highlightRetryPending)
            {
                _highlightRetryPending = true;
                Dispatcher.BeginInvoke(() => { _highlightRetryPending = false; RefreshHighlights(); },
                    DispatcherPriority.Background);
            }
            return;
        }

        try
        {
            int firstLine = editor.GetFirstVisibleLineIndex();
            int lastLine = editor.GetLastVisibleLineIndex();
            if (firstLine < 0 || lastLine < firstLine) { _highlightAdorner.Clear(); return; }
            if (firstLine >= lineCount) { _highlightAdorner.Clear(); return; }
            lastLine = Math.Min(lastLine, lineCount - 1);

            int from = editor.GetCharacterIndexFromLineIndex(firstLine);
            int lastStart = editor.GetCharacterIndexFromLineIndex(lastLine);
            if (from < 0 || lastStart < 0) { _highlightAdorner.Clear(); return; }

            int to = Math.Min(editor.Text.Length, lastStart + editor.GetLineLength(lastLine));
            var hits = DocumentSearch.FindInRange(editor.Text, pattern, CurrentSearchOptions, from, to - from);
            _highlightAdorner.SetHits(hits);
        }
        catch (Exception)
        {
            _highlightAdorner.Clear();
        }
    }

    private void CycleTab(int delta)
    {
        if (Documents.Count < 2 || ActiveTab is null) return;
        int i = Documents.IndexOf(ActiveTab);
        int next = (i + delta + Documents.Count) % Documents.Count;
        ActiveTab = Documents[next];
    }

    public void CloseTab(DocumentTab tab)
    {
        if (!ConfirmAndRemove(tab)) return;

        if (Documents.Count == 0)
        {
            if (Application.Current.Windows.OfType<MainWindow>().Count() > 1) Close();
            else NewTab(activate: true);
        }
        SchedulePersist();
    }

    private bool ConfirmAndRemove(DocumentTab tab)
    {
        switch (AskToSave(tab, Settings.AskToSaveOnClose))
        {
            case SaveAnswer.Cancel: return false;
            case SaveAnswer.Discard: Discard([tab]); break;
        }
        RemoveTab(tab);
        return true;
    }

    private void RemoveTab(DocumentTab tab)
    {
        int index = Documents.IndexOf(tab);
        if (index < 0) return;

        RememberClosedTab(tab);

        tab.PropertyChanged -= OnTabPropertyChanged;
        Documents.Remove(tab);
        SessionStore.DeleteBuffer(tab.Id);
        SpareMemory.ReleaseSoon();

        if (ReferenceEquals(ActiveTab, tab))
            ActiveTab = Documents.Count == 0 ? null : Documents[Math.Min(index, Documents.Count - 1)];
    }

    private void RememberClosedTab(DocumentTab tab)
    {
        if (!TryLoad(tab, out _)) return;   // unreadable, so there is nothing to bring back

        string text = tab.Editor.Text;
        if (!tab.HasFile && text.Length == 0) return;   // nothing worth bringing back

        _closedTabs.Add(new ClosedTab(
            tab.FilePath, tab.Title, text, tab.Encoding, tab.LineEnding,
            tab.Editor.CaretIndex, tab.IsDirty, tab.DiskWriteTimeUtc, tab.DiskLength));

        if (_closedTabs.Count > ClosedTabLimit) _closedTabs.RemoveAt(0);
    }

    private void ReopenClosedTab()
    {
        if (_closedTabs.Count == 0) return;

        var closed = _closedTabs[^1];
        _closedTabs.RemoveAt(_closedTabs.Count - 1);

        // A saved file that still exists is reopened from disk so it is current; an
        // unsaved buffer comes back exactly as it was.
        if (!closed.WasDirty && closed.FilePath is not null && File.Exists(closed.FilePath))
        {
            if (OpenFiles([closed.FilePath]) is { } reopened)
                reopened.Editor.CaretIndex = Math.Clamp(closed.CaretIndex, 0, reopened.Editor.Text.Length);
            return;
        }

        var tab = NewTab(activate: true, title: closed.Title);
        tab.SetTextSilently(closed.Text);
        tab.Encoding = closed.Encoding;
        tab.LineEnding = closed.LineEnding;
        if (closed.FilePath is not null)
        {
            tab.FilePath = closed.FilePath;
            tab.Title = closed.Title;
            tab.RestoreSyncPoint(closed.DiskWriteTimeUtc, closed.DiskLength);
        }
        // Text that exists nowhere on disk is unsaved whatever was answered when it was
        // closed; treated as clean, it would vanish without a question the second time.
        tab.IsDirty = closed.WasDirty || closed.FilePath is null || !File.Exists(closed.FilePath);
        tab.Editor.CaretIndex = Math.Clamp(closed.CaretIndex, 0, tab.Editor.Text.Length);
        SchedulePersist();
    }

    // ==================================================================== text tools

    /// <summary>
    /// Applies a transform to the selection, or to the whole document when nothing is
    /// selected. Going through SelectedText keeps every one of these undoable in one step.
    /// </summary>
    private void ApplyTextTool(string? tool)
    {
        var tab = ActiveTab;
        var ed = tab?.Editor;
        if (tab is null || ed is null || tool is null) return;
        if (!EnsureWritable(tab)) return;

        if (tool == "path")
        {
            ed.SelectedText = tab.FilePath ?? tab.Title;
            ed.CaretIndex = ed.SelectionStart + ed.SelectionLength;
            ed.SelectionLength = 0;
            ed.Focus();
            return;
        }

        bool wholeDocument = ed.SelectionLength == 0;
        string input = wholeDocument ? ed.Text : ed.SelectedText;
        if (input.Length == 0) return;

        string output = tool switch
        {
            "sort" => TextTools.SortLines(input),
            "sortdesc" => TextTools.SortLines(input, descending: true),
            "reverse" => TextTools.ReverseLines(input),
            "dedupe" => TextTools.RemoveDuplicateLines(input),
            "noempty" => TextTools.RemoveEmptyLines(input),
            "trim" => TextTools.TrimTrailingWhitespace(input),
            "join" => TextTools.JoinLines(input),
            "upper" => TextTools.ToUpper(input),
            "lower" => TextTools.ToLower(input),
            "title" => TextTools.ToTitleCase(input),
            "toggle" => TextTools.ToggleCase(input),
            _ => input
        };

        if (output == input) return;

        if (wholeDocument)
        {
            int caret = ed.CaretIndex;
            ed.SelectAll();
            ed.SelectedText = output;
            ed.CaretIndex = Math.Clamp(caret, 0, ed.Text.Length);
            ed.SelectionLength = 0;
        }
        else
        {
            int at = ed.SelectionStart;
            ed.SelectedText = output;
            ed.Select(at, output.Length);
        }

        ed.Focus();
    }

    private enum SaveAnswer { Proceed, Discard, Cancel }

    /// <summary>
    /// Deals with unsaved text before a tab goes away. Only reports a "don't save": acting
    /// on it is left to the caller, because a later tab may still cancel the whole thing.
    /// </summary>
    private SaveAnswer AskToSave(DocumentTab tab, bool ask)
    {
        if (!tab.IsDirty || !ask) return SaveAnswer.Proceed;
        if (!tab.HasFile && tab.Editor.Text.Length == 0) return SaveAnswer.Proceed;

        var result = MessageBox.Show(
            $"Do you want to save changes to {tab.Title}?",
            AppName, MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

        return result switch
        {
            MessageBoxResult.Yes => SaveTab(tab, saveAs: false) ? SaveAnswer.Proceed : SaveAnswer.Cancel,
            MessageBoxResult.No => SaveAnswer.Discard,
            _ => SaveAnswer.Cancel
        };
    }

    /// <summary>
    /// Asks about every unsaved tab in this window. Returns the ones to throw away, or null
    /// when the user cancelled, in which case nothing has been changed.
    /// </summary>
    /// <param name="restored">
    /// Whether the text comes back at the next start. If it does not, the question is asked
    /// even when the user turned it off: they opted out of a prompt, not of keeping their text.
    /// </param>
    public IReadOnlyList<DocumentTab>? ConfirmClose(bool restored)
    {
        var discarded = new List<DocumentTab>();
        foreach (var tab in Documents.ToList())
        {
            switch (AskToSave(tab, Settings.AskToSaveOnClose || !restored))
            {
                case SaveAnswer.Cancel: return null;
                case SaveAnswer.Discard: discarded.Add(tab); break;
            }
        }
        return discarded;
    }

    /// <summary>Honours "don't save": drops the recovery text so it does not come back.</summary>
    public static void Discard(IEnumerable<DocumentTab> tabs)
    {
        foreach (var tab in tabs)
        {
            tab.Discarded = true;
            tab.IsDirty = false;
            SessionStore.DeleteBuffer(tab.Id);
        }
    }

    // ==================================================================== file io

    private const string FileDialogFilter =
        "Text documents (*.txt)|*.txt|Markdown (*.md)|*.md;*.markdown;*.mdown;*.mkd;*.mkdn|All files (*.*)|*.*";

    private void OpenWithDialog()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open",
            Filter = FileDialogFilter,
            Multiselect = true,
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) == true) OpenFiles(dlg.FileNames);
    }

    /// <summary>Opens each file in a tab. Returns the tab of the last one, or null when none opened.</summary>
    public DocumentTab? OpenFiles(IEnumerable<string> paths)
    {
        DocumentTab? last = null;
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;

            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                MessageBox.Show($"Cannot open {path}:\n\n{ex.Message}",
                    AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
                continue;
            }

            if (Directory.Exists(full))
            {
                MessageBox.Show($"{full} is a folder. NotepadX opens files.",
                    AppName, MessageBoxButton.OK, MessageBoxImage.Information);
                continue;
            }

            var existing = Documents.FirstOrDefault(
                d => d.FilePath is not null && string.Equals(d.FilePath, full, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) { last = existing; continue; }

            if (!File.Exists(full))
            {
                var create = MessageBox.Show(
                    $"{Path.GetFileName(full)} was not found.\n\nCreate a new file?",
                    AppName, MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (create != MessageBoxResult.Yes) continue;

                var blank = NewTab(activate: false, title: Path.GetFileName(full));
                blank.FilePath = full;
                last = blank;
                continue;
            }

            if (!ConfirmLargeFile(full)) continue;

            try
            {
                var loaded = TextFileIo.Load(full);
                var target = ReusableBlankTab() ?? NewTab(activate: false);
                target.SetTextSilently(loaded.Text);
                target.Encoding = loaded.Encoding;
                target.LineEnding = loaded.LineEnding;
                target.FilePath = full;
                target.Title = Path.GetFileName(full);
                target.MarkSynchronized();
                SetPreview(target, Settings.OpenMarkdownInPreview && Markdown.IsMarkdownFile(full));
                last = target;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or OutOfMemoryException)
            {
                MessageBox.Show($"Cannot open {Path.GetFileName(full)}:\n\n{ex.Message}",
                    AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        if (last is not null) ActiveTab = last;
        SchedulePersist();
        SpareMemory.ReleaseSoon();
        return last;
    }

    /// <summary>
    /// The editor is a plain TextBox, which holds the whole document in one run. Past a
    /// few tens of megabytes typing becomes visibly slow, so say so before opening rather
    /// than after the window has frozen.
    /// </summary>
    private bool ConfirmLargeFile(string path)
    {
        int limitMb = Settings.LargeFileWarningMb;
        if (limitMb <= 0) return true;

        try
        {
            long bytes = new FileInfo(path).Length;
            if (bytes < limitMb * 1024L * 1024L) return true;

            double mb = bytes / (1024.0 * 1024.0);
            var answer = MessageBox.Show(
                $"{Path.GetFileName(path)} is {mb:N0} MB.\n\n" +
                "NotepadX keeps the whole file in memory, so editing a file this large will be slow.\n\n" +
                "Open it anyway?",
                AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning);

            return answer == MessageBoxResult.Yes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Blocks edits to a file marked read-only, offering to clear the attribute. Returns
    /// false when the caller should abandon the change.
    /// </summary>
    private bool EnsureWritable(DocumentTab tab)
    {
        if (!tab.IsReadOnly || tab.FilePath is null) return true;

        var answer = MessageBox.Show(
            $"{tab.Title} is marked read-only.\n\nRemove the read-only attribute and continue?",
            AppName, MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes) return false;

        try
        {
            var info = new FileInfo(tab.FilePath) { IsReadOnly = false };
            tab.IsReadOnly = info.IsReadOnly;
            return !tab.IsReadOnly;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show($"Cannot clear the read-only attribute:\n\n{ex.Message}",
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    /// <summary>
    /// Compares the file on disk against what this tab last read or wrote. Runs when the
    /// window regains focus, which is when a change made elsewhere becomes relevant.
    /// </summary>
    private void OnWindowActivated(object? sender, EventArgs e)
    {
        LastActive = this;
        if (_checkingDisk || _closing) return;

        _checkingDisk = true;
        try
        {
            foreach (var tab in Documents.ToList())
            {
                if (tab.ReloadPromptOpen || !tab.HasChangedOnDisk()) continue;
                HandleExternalChange(tab);
            }
        }
        finally
        {
            _checkingDisk = false;
        }
    }

    private void HandleExternalChange(DocumentTab tab)
    {
        if (tab.FilePath is null) return;

        tab.ReloadPromptOpen = true;
        try
        {
            if (!tab.IsDirty)
            {
                // Nothing of the user's to lose, so take the newer content.
                ReloadFromDisk(tab);
                return;
            }

            var answer = MessageBox.Show(
                $"{tab.Title} was changed by another program, and this tab has unsaved edits.\n\n" +
                "Reload from disk and discard your changes?",
                AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning);

            if (answer == MessageBoxResult.Yes) ReloadFromDisk(tab);
            else tab.MarkSynchronized();   // user keeps their copy; stop asking about this version
        }
        finally
        {
            tab.ReloadPromptOpen = false;
        }
    }

    private void ReloadFromDisk(DocumentTab tab)
    {
        if (tab.FilePath is null) return;
        try
        {
            int caret = tab.Editor.CaretIndex;
            double scroll = tab.Editor.VerticalOffset;

            var loaded = TextFileIo.Load(tab.FilePath);
            tab.SetTextSilently(loaded.Text);
            tab.Encoding = loaded.Encoding;
            tab.LineEnding = loaded.LineEnding;
            tab.MarkSynchronized();

            tab.Editor.CaretIndex = Math.Clamp(caret, 0, tab.Editor.Text.Length);
            tab.Editor.ScrollToVerticalOffset(scroll);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show($"Cannot reload {tab.Title}:\n\n{ex.Message}",
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>An untouched "Untitled" tab is recycled instead of piling up empties.</summary>
    private DocumentTab? ReusableBlankTab()
    {
        if (Documents.Count != 1) return null;
        var only = Documents[0];
        return !only.HasFile && !only.IsDirty && only.Editor.Text.Length == 0 ? only : null;
    }

    private bool SaveTab(DocumentTab tab, bool saveAs)
    {
        string? path = tab.FilePath;

        if (saveAs || string.IsNullOrEmpty(path))
        {
            var dlg = new SaveFileDialog
            {
                Title = saveAs ? "Save as" : "Save",
                Filter = FileDialogFilter,
                FilterIndex = tab.IsMarkdown ? 2 : 1,
                FileName = tab.HasFile ? Path.GetFileName(tab.FilePath!) : tab.Title,
                DefaultExt = tab.IsMarkdown ? ".md" : ".txt",
                AddExtension = true
            };
            if (tab.HasFile)
            {
                var dir = Path.GetDirectoryName(tab.FilePath!);
                if (!string.IsNullOrEmpty(dir)) dlg.InitialDirectory = dir;
            }
            if (dlg.ShowDialog(this) != true) return false;
            path = dlg.FileName;
        }
        else
        {
            if (!EnsureWritable(tab)) return false;
            if (!ConfirmOverwriteExternalChange(tab)) return false;
        }

        var encoding = tab.Encoding;
        if (!ConfirmEncoding(tab, ref encoding)) return false;

        try
        {
            TextFileIo.Save(path!, tab.Editor.Text, encoding, tab.LineEnding);
            tab.Encoding = encoding;
            tab.FilePath = path;
            tab.Title = Path.GetFileName(path!);
            tab.IsDirty = false;
            tab.MarkSynchronized();
            SessionStore.DeleteBuffer(tab.Id);
            SchedulePersist();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            MessageBox.Show($"Cannot save {Path.GetFileName(path)}:\n\n{ex.Message}",
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    /// <summary>
    /// ANSI and other legacy code pages cannot represent most of Unicode, and the default
    /// encoder quietly substitutes '?'. Saying so is the difference between a warning and
    /// silent data loss.
    /// </summary>
    private bool ConfirmEncoding(DocumentTab tab, ref TextEncodingInfo encoding)
    {
        if (TextFileIo.CanEncode(tab.Editor.Text, encoding, out int count, out string sample)) return true;

        string detail = string.IsNullOrEmpty(sample) ? "" : $"\n\nFor example: {sample}";
        var answer = MessageBox.Show(
            $"{count:N0} character{(count == 1 ? "" : "s")} cannot be written as {encoding.Name} " +
            $"and would be replaced with '?'.{detail}\n\n" +
            "Save as UTF-8 instead, keeping every character?\n\n" +
            "Yes — save as UTF-8\n" +
            "No — save as " + encoding.Name + " and lose them\n" +
            "Cancel — go back",
            AppName, MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);

        switch (answer)
        {
            case MessageBoxResult.Yes:
                encoding = TextFileIo.Utf8;
                return true;
            case MessageBoxResult.No:
                return true;
            default:
                return false;
        }
    }

    /// <summary>Last line of defence against clobbering an edit made by another program.</summary>
    private bool ConfirmOverwriteExternalChange(DocumentTab tab)
    {
        if (!tab.HasChangedOnDisk()) return true;

        var answer = MessageBox.Show(
            $"{tab.Title} was changed by another program since you opened it.\n\n" +
            "Saving now overwrites those changes. Continue?",
            AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning);

        return answer == MessageBoxResult.Yes;
    }

    private void OpenNewWindow()
    {
        var w = new MainWindow(null);
        w.Show();
        w.Activate();
        SchedulePersist();
    }

    // ==================================================================== drag & drop

    private static bool HasFiles(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.FileDrop);

    private void OnWindowDragOver(object sender, DragEventArgs e)
    {
        if (!HasFiles(e)) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnWindowDrop(object sender, DragEventArgs e)
    {
        if (!HasFiles(e)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) OpenFiles(files);
        e.Handled = true;
    }

    private void OnEditorDragOver(object sender, DragEventArgs e)
    {
        if (!HasFiles(e)) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnEditorDrop(object sender, DragEventArgs e)
    {
        if (!HasFiles(e)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) OpenFiles(files);
        e.Handled = true;
    }

    // ==================================================================== editor input

    private void Editor_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        SetZoom(_zoom + (e.Delta > 0 ? 0.1 : -0.1));
        e.Handled = true;
    }

    private void Editor_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox ed) return;

        // Enter is always taken over: left alone, the TextBox would insert \r\n into text
        // that is otherwise held with bare \n.
        if (e.Key != Key.Enter || Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift)) return;

        string indent = "";
        if (Settings.AutoIndent && Keyboard.Modifiers == ModifierKeys.None && ed.CaretIndex > 0)
        {
            string text = ed.Text;
            int caret = ed.CaretIndex;
            int lineStart = text.LastIndexOf('\n', caret - 1) + 1;
            int i = lineStart;
            while (i < caret && (text[i] == ' ' || text[i] == '\t')) i++;
            indent = text[lineStart..i];
        }

        DocumentTab.InsertLineBreak(ed, indent);
        e.Handled = true;
    }

    private void InsertTimeDate()
    {
        var ed = ActiveTab?.Editor;
        if (ed is null) return;
        string stamp = DateTime.Now.ToString("t", CultureInfo.CurrentCulture) + " " +
                       DateTime.Now.ToString("d", CultureInfo.CurrentCulture);
        ed.SelectedText = stamp;
        ed.CaretIndex = ed.SelectionStart + ed.SelectionLength;
        ed.SelectionLength = 0;
        ed.Focus();
    }

    // ==================================================================== zoom

    private void SetZoom(double value)
    {
        _zoom = Math.Clamp(Math.Round(value, 2), 0.2, 5.0);
        foreach (var tab in Documents)
        {
            tab.ApplyOptions(Settings, _zoom);
            tab.Preview?.SetZoom(_zoom);
        }
        Settings.Zoom = _zoom;
        Gutter.Refresh();
        RefreshHighlights();
        OnPropertyChanged(nameof(StatusZoom));
    }

    private void ZoomStatus_Click(object sender, RoutedEventArgs e)
    {
        var menu = NewContextMenu((FrameworkElement)sender);
        foreach (var pct in new[] { 50, 75, 100, 125, 150, 200, 300 })
        {
            var item = new MenuItem
            {
                Header = pct + "%",
                IsCheckable = true,
                IsChecked = Math.Abs(_zoom * 100 - pct) < 0.5
            };
            item.Click += (_, _) => SetZoom(pct / 100.0);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    // ==================================================================== status bar

    /// <summary>
    /// Counting takes a copy of the whole text after every change to it. For a long one that
    /// waits for a pause in the typing; moving the caret around stays immediate.
    /// </summary>
    private void ScheduleStatus(bool edited)
    {
        _editedSinceStatus |= edited;
        _statusTimer.Interval = _editedSinceStatus && _statusLength > LargeTextLength ? SlowStatus : QuickStatus;
        _statusTimer.Stop();
        _statusTimer.Start();
    }

    private static readonly TimeSpan QuickStatus = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan SlowStatus = TimeSpan.FromMilliseconds(250);
    private bool _editedSinceStatus;
    private int _statusLength;

    public string StatusLeft
    {
        get => _statusLeft;
        private set { if (_statusLeft != value) { _statusLeft = value; OnPropertyChanged(); } }
    }

    public string StatusPosition
    {
        get => _statusPosition;
        private set { if (_statusPosition != value) { _statusPosition = value; OnPropertyChanged(); } }
    }

    public string StatusZoom => (int)Math.Round(_zoom * 100) + "%";

    public string WindowTitle
    {
        get
        {
            if (ActiveTab is null) return AppName;
            return (ActiveTab.IsDirty ? "*" : "") + ActiveTab.Title + " - " + AppName;
        }
    }

    private void UpdateStatus()
    {
        var tab = ActiveTab;
        if (tab is null)
        {
            StatusLeft = "";
            StatusPosition = "Ln 1, Col 1";
            return;
        }

        var ed = tab.Editor;
        string text = ed.Text;
        int caret = Math.Clamp(ed.CaretIndex, 0, text.Length);
        _editedSinceStatus = false;
        _statusLength = text.Length;

        var before = text.AsSpan(0, caret);
        int line = before.Count('\n') + 1;
        int col = caret - before.LastIndexOf('\n');

        StatusPosition = $"Ln {line}, Col {col}";

        var status = new StringBuilder();
        status.Append(ed.SelectionLength > 0
            ? $"{ed.SelectionLength:N0} selected of {text.Length:N0} character{(text.Length == 1 ? "" : "s")}"
            : $"{text.Length:N0} character{(text.Length == 1 ? "" : "s")}");

        if (Settings.ShowWordCount)
        {
            string counted = ed.SelectionLength > 0 ? ed.SelectedText : text;
            status.Append($"   ·   {TextTools.CountWords(counted):N0} words");
        }

        if (tab.IsReadOnly) status.Append("   ·   Read-only");

        StatusLeft = status.ToString();

        OnPropertyChanged(nameof(WindowTitle));
    }

    private void LineEndingStatus_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveTab is null) return;
        var menu = NewContextMenu((FrameworkElement)sender);
        foreach (var eol in new[] { LineEnding.Crlf, LineEnding.Lf, LineEnding.Cr })
        {
            var item = new MenuItem
            {
                Header = TextFileIo.Label(eol),
                IsCheckable = true,
                IsChecked = ActiveTab.LineEnding == eol
            };
            item.Click += (_, _) =>
            {
                if (ActiveTab is null || ActiveTab.LineEnding == eol) return;
                ActiveTab.LineEnding = eol;
                ActiveTab.IsDirty = true;
                SchedulePersist();
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void EncodingStatus_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveTab is null) return;
        var menu = NewContextMenu((FrameworkElement)sender);
        foreach (var enc in TextFileIo.All)
        {
            var item = new MenuItem
            {
                Header = enc.Name,
                IsCheckable = true,
                IsChecked = ActiveTab.Encoding.Name == enc.Name
            };
            item.Click += (_, _) =>
            {
                if (ActiveTab is null || ActiveTab.Encoding.Name == enc.Name) return;
                ActiveTab.Encoding = enc;
                ActiveTab.IsDirty = true;
                SchedulePersist();
            };
            menu.Items.Add(item);
        }

        if (ActiveTab.HasFile)
        {
            menu.Items.Add(new Separator());
            var reopen = new MenuItem { Header = "Reopen with encoding..." };
            foreach (var enc in TextFileIo.All)
            {
                var sub = new MenuItem { Header = enc.Name };
                sub.Click += (_, _) => ReopenWithEncoding(enc);
                reopen.Items.Add(sub);
            }
            menu.Items.Add(reopen);
        }

        menu.IsOpen = true;
    }

    private void ReopenWithEncoding(TextEncodingInfo enc)
    {
        var tab = ActiveTab;
        if (tab?.FilePath is null) return;

        if (tab.IsDirty)
        {
            var answer = MessageBox.Show(
                $"{tab.Title} has unsaved edits.\n\nReopening it as {enc.Name} reads the file again and discards them. Continue?",
                AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }

        try
        {
            var bytes = TextFileIo.ReadShared(tab.FilePath);
            int skip = 0;
            var preamble = enc.Encoding.GetPreamble();
            if (preamble.Length > 0 && bytes.Length >= preamble.Length &&
                bytes.Take(preamble.Length).SequenceEqual(preamble))
                skip = preamble.Length;

            string text = enc.Encoding.GetString(bytes, skip, bytes.Length - skip);
            tab.SetTextSilently(TextFileIo.Normalize(text));
            tab.Encoding = enc;
            tab.LineEnding = TextFileIo.DetectLineEnding(text);
            tab.MarkSynchronized();
            SchedulePersist();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(ex.Message, AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private ContextMenu NewContextMenu(FrameworkElement placement)
    {
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("AppContextMenuStyle"),
            PlacementTarget = placement,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Top
        };
        return menu;
    }

    // ==================================================================== find & replace

    private void ShowFindBar(bool replace)
    {
        bool wasHidden = FindBar.Visibility != Visibility.Visible;

        FindBar.Visibility = Visibility.Visible;
        ReplaceRow.Visibility = replace ? Visibility.Visible : Visibility.Collapsed;

        string selected = VisiblePreview?.SelectedText ?? ActiveTab?.Editor.SelectedText ?? "";
        if (selected.Length > 0 && !selected.Contains('\n')) FindBox.Text = selected;

        if (wasHidden) AnimateFindBarIn();

        FindBox.Focus();
        FindBox.SelectAll();
        UpdateMatchCount();
    }

    /// <summary>Short slide-and-fade so the bar does not just pop into place.</summary>
    private void AnimateFindBarIn()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(160));

        FindBar.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, duration) { EasingFunction = ease });

        FindBarSlide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(-8, 0, duration) { EasingFunction = ease });
    }

    private void HideFindBar()
    {
        FindBar.Visibility = Visibility.Collapsed;
        if (VisiblePreview is { } view)
        {
            RefreshHighlights();   // clears them, now that the bar is closed
            view.Focus();
        }
        else ActiveTab?.Editor.Focus();
    }

    private void CloseFind_Click(object sender, RoutedEventArgs e) => HideFindBar();

    private void FindBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            FindStep(up: Keyboard.Modifiers == ModifierKeys.Shift, fromCaret: true);
            Settings.RememberSearch(FindBox.Text);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            HideFindBar();
            e.Handled = true;
        }
    }

    private void FindBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // Incremental search keeps focus in the box, the selection is still painted
        // because the editor keeps inactive-selection highlighting on.
        FindStep(up: false, fromCaret: false);
        UpdateMatchCount();
    }

    private void ReplaceBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { ReplaceOne(); e.Handled = true; }
        else if (e.Key == Key.Escape) { HideFindBar(); e.Handled = true; }
    }

    private bool WrapAround => WrapAroundToggle.IsChecked == true;

    private SearchOptions CurrentSearchOptions => new(
        MatchCase: MatchCaseToggle.IsChecked == true,
        WholeWord: WholeWordToggle.IsChecked == true,
        UseRegex: RegexToggle.IsChecked == true);

    private void SearchOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateMatchCount();
        RefreshHighlights();
    }

    private void FindHistory_Click(object sender, RoutedEventArgs e)
    {
        var history = Settings.FindHistory;
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("AppContextMenuStyle"),
            PlacementTarget = (FrameworkElement)sender,
            Placement = PlacementMode.Bottom
        };

        if (history.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "No recent searches", IsEnabled = false });
        }
        else
        {
            foreach (var term in history)
            {
                var item = new MenuItem { Header = term };
                item.Click += (_, _) =>
                {
                    FindBox.Text = term;
                    FindBox.CaretIndex = term.Length;
                    FindBox.Focus();
                };
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
            var clear = new MenuItem { Header = "Clear history" };
            clear.Click += (_, _) => { Settings.FindHistory = []; Settings.Save(); };
            menu.Items.Add(clear);
        }

        menu.IsOpen = true;
    }

    private void FindStep(bool up, bool fromCaret)
    {
        // Stepping from the find bar leaves the focus there. Moving it to the editor would
        // put the next press of Enter over the match just selected, and delete it.
        bool keepFocus = FindBar.IsKeyboardFocusWithin;

        var ed = ActiveTab?.Editor;
        string pattern = FindBox.Text;
        if (ed is null || pattern.Length == 0) return;

        var options = CurrentSearchOptions;
        if (DocumentSearch.TryBuild(pattern, options, out string? error) is null)
        {
            FindStatus.Text = error is null ? "" : "Invalid pattern";
            _highlightAdorner?.Clear();
            return;
        }

        // The preview searches the text as it reads, without the Markdown punctuation.
        if (VisiblePreview is { } view)
        {
            bool found = view.Find(pattern, options, up, fromCaret, WrapAround);
            RefreshHighlights();
            if (!found)
            {
                FindStatus.Text = "No results";
                return;
            }
            if (!keepFocus) view.Focus();
            UpdateMatchCount();
            return;
        }

        string text = ed.Text;
        int start = fromCaret
            ? (up ? ed.SelectionStart : ed.SelectionStart + ed.SelectionLength)
            : ed.SelectionStart;

        var hit = DocumentSearch.FindWrapped(text, pattern, start, up, options, WrapAround);
        if (hit is null)
        {
            FindStatus.Text = "No results";
            return;
        }

        ed.Select(hit.Value.Index, hit.Value.Length);
        ScrollToCharacter(ed, hit.Value.Index);
        if (!keepFocus) ed.Focus();

        UpdateMatchCount();
        RefreshHighlights();
    }

    private void UpdateMatchCount()
    {
        var ed = ActiveTab?.Editor;
        string pattern = FindBox.Text;
        if (ed is null || pattern.Length == 0) { FindStatus.Text = ""; return; }

        var options = CurrentSearchOptions;
        if (DocumentSearch.TryBuild(pattern, options, out _) is null)
        {
            FindStatus.Text = "Invalid pattern";
            return;
        }

        int count = VisiblePreview is { } view
            ? view.CountMatches(pattern, options)
            : DocumentSearch.Count(ed.Text, pattern, options);
        FindStatus.Text = count == 0 ? "No results" : count + (count == 1 ? " result" : " results");
    }

    private void ReplaceOne()
    {
        var ed = ActiveTab?.Editor;
        string pattern = FindBox.Text;
        if (ed is null || pattern.Length == 0 || !CanEdit()) return;
        if (!EnsureWritable(ActiveTab!)) return;

        var options = CurrentSearchOptions;
        var hit = DocumentSearch.Find(ed.Text, pattern, ed.SelectionStart, backwards: false, options);

        // Only replace when the selection is exactly the match under the caret; otherwise
        // this acts as "find next" so the first press never overwrites something else.
        if (hit is { } current && current.Index == ed.SelectionStart && current.Length == ed.SelectionLength)
        {
            string replacement = DocumentSearch.ExpandReplacement(ed.Text, current, pattern, ReplaceBox.Text, options);
            int at = ed.SelectionStart;
            ed.SelectedText = replacement;
            ed.Select(at + replacement.Length, 0);
        }

        Settings.RememberSearch(pattern);
        FindStep(up: false, fromCaret: true);
    }

    private void ReplaceAll()
    {
        var ed = ActiveTab?.Editor;
        string pattern = FindBox.Text;
        if (ed is null || pattern.Length == 0 || !CanEdit()) return;
        if (!EnsureWritable(ActiveTab!)) return;

        var options = CurrentSearchOptions;
        if (DocumentSearch.TryBuild(pattern, options, out _) is null)
        {
            FindStatus.Text = "Invalid pattern";
            return;
        }

        string result = DocumentSearch.ReplaceAll(ed.Text, pattern, ReplaceBox.Text, options, out int replaced);

        if (replaced > 0)
        {
            int caret = ed.CaretIndex;
            ed.SelectAll();
            ed.SelectedText = result;
            ed.CaretIndex = Math.Min(caret, ed.Text.Length);
            ed.SelectionLength = 0;
        }

        Settings.RememberSearch(pattern);
        FindStatus.Text = replaced == 0 ? "No results" : $"Replaced {replaced}";
        RefreshHighlights();
    }

    private void GoToLine()
    {
        var ed = ActiveTab?.Editor;
        if (ed is null) return;

        string text = ed.Text;
        int totalLines = 1;
        foreach (char c in text) if (c == '\n') totalLines++;

        var dlg = new InputDialog($"Line number (1 - {totalLines}):", "Go to line", "")
        {
            Owner = this
        };
        if (dlg.ShowDialog() != true) return;
        if (!int.TryParse(dlg.Value.Trim(), out int target)) return;

        GoToLine(target);
    }

    /// <summary>Moves the caret to a 1-based line. Also used by the <c>file:42</c> argument.</summary>
    public void GoToLine(int target)
    {
        ShowEditor();   // a line number means the source, also for file:42 on a Markdown file
        var ed = ActiveTab?.Editor;
        if (ed is null) return;

        string text = ed.Text;
        int totalLines = 1;
        foreach (char c in text) if (c == '\n') totalLines++;

        target = Math.Clamp(target, 1, totalLines);

        int index = 0, line = 1;
        while (line < target && index < text.Length)
        {
            int nl = text.IndexOf('\n', index);
            if (nl < 0) break;
            index = nl + 1;
            line++;
        }

        ed.CaretIndex = index;
        ed.SelectionLength = 0;
        ScrollToCharacter(ed, index);
        ed.Focus();
    }

    /// <summary>
    /// Scrolls a character offset into view. A freshly hosted editor has not been laid out
    /// yet and its line queries throw, so the scroll is retried once after layout.
    /// </summary>
    private void ScrollToCharacter(TextBox ed, int index)
    {
        if (!TryScrollToCharacter(ed, index))
            Dispatcher.BeginInvoke(() => TryScrollToCharacter(ed, index), DispatcherPriority.Loaded);
    }

    private static bool TryScrollToCharacter(TextBox ed, int index)
    {
        try
        {
            if (ed.LineCount <= 0) return false;
            int line = ed.GetLineIndexFromCharacterIndex(Math.Clamp(index, 0, ed.Text.Length));
            ed.ScrollToLine(Math.Clamp(line, 0, ed.LineCount - 1));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Opens files, honouring any <c>:line</c> suffix. Returns the tab of the last file.
    /// </summary>
    public void OpenRequests(IReadOnlyList<FileRequest> requests)
    {
        foreach (var request in requests)
        {
            // Declined or unreadable: the line number must not move the caret in another file.
            if (OpenFiles([request.Path]) is null) continue;
            if (request.Line is int line) GoToLine(line);
        }
    }

    // ==================================================================== printing

    private void PrintActive() => PrintTab(ActiveTab, prompt: true);

    /// <summary>Prints a tab. With <paramref name="prompt"/> false it goes to the default printer.</summary>
    public void PrintTab(DocumentTab? tab, bool prompt)
    {
        if (tab is null) return;

        var dlg = new PrintDialog();
        if (prompt && dlg.ShowDialog() != true) return;

        // A previewed tab prints as it reads, in the light palette whatever the theme.
        var doc = tab.IsPreview
            ? MarkdownView.RenderForPaper(tab.Editor.Text, DocumentFolder(tab))
            : new FlowDocument(new Paragraph(new Run(tab.Editor.Text)))
            {
                FontFamily = tab.Editor.FontFamily,
                FontSize = Settings.FontSize * 96.0 / 72.0
            };
        doc.PagePadding = tab.IsPreview
            ? new Thickness(48 + MarkdownDocumentBuilder.MarginMarkWidth, 48, 48, 48)   // room for the heading marks
            : new Thickness(48);
        doc.PageWidth = dlg.PrintableAreaWidth;
        doc.PageHeight = dlg.PrintableAreaHeight;
        doc.ColumnWidth = doc.PageWidth;   // one column, never newspaper-style splits

        dlg.PrintDocument(((IDocumentPaginatorSource)doc).DocumentPaginator, tab.Title);
    }

    // ==================================================================== menus

    /// <summary>
    /// The menus hold some sixty commands. Building them, and asking each after every key
    /// whether it is available, can wait until someone reaches for the menu bar.
    /// </summary>
    private void FillMenus(object sender, RoutedEventArgs e)
    {
        foreach (var menu in MenuBar.Items.OfType<MenuItem>())
        {
            if (menu.Tag is not string key) continue;
            menu.Tag = null;
            foreach (var item in (Array)FindResource(key)) menu.Items.Add(item);
            menu.Items.RemoveAt(0);   // the placeholder; last, as a menu without items cannot be open
        }
    }

    /// <summary>One for all tabs, since its commands act on the active one. Filled when first opened.</summary>
    private readonly ContextMenu _editorMenu = new();

    private void FillEditorContextMenu()
    {
        var menu = _editorMenu;
        if (menu.Items.Count > 0) return;
        menu.Style = (Style)FindResource("AppContextMenuStyle");

        void Add(string header, ICommand command, string gesture = "")
        {
            menu.Items.Add(new MenuItem { Header = header, Command = command, InputGestureText = gesture });
        }

        Add("Undo", UndoCommand, "Ctrl+Z");
        Add("Redo", RedoCommand, "Ctrl+Y");
        menu.Items.Add(new Separator());
        Add("Cut", CutCommand, "Ctrl+X");
        Add("Copy", CopyCommand, "Ctrl+C");
        Add("Paste", PasteCommand, "Ctrl+V");
        Add("Delete", DeleteCommand, "Del");
        menu.Items.Add(new Separator());
        Add("Select all", SelectAllCommand, "Ctrl+A");
        Add("Find", FindCommand, "Ctrl+F");
        Add("Go to...", GoToCommand, "Ctrl+G");
    }

    private ContextMenu BuildPreviewContextMenu()
    {
        var menu = new ContextMenu { Style = (Style)FindResource("AppContextMenuStyle") };

        void Add(string header, ICommand command, string gesture) =>
            menu.Items.Add(new MenuItem { Header = header, Command = command, InputGestureText = gesture });

        Add("Copy", CopyCommand, "Ctrl+C");
        Add("Select all", SelectAllCommand, "Ctrl+A");
        Add("Find", FindCommand, "Ctrl+F");
        menu.Items.Add(new Separator());
        Add("Edit", ShowEditorCommand, "Ctrl+Shift+V");
        Add("Print...", PrintCommand, "Ctrl+P");
        return menu;
    }

    private void ShowTabContextMenu(DocumentTab tab, FrameworkElement anchor)
    {
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("AppContextMenuStyle"),
            PlacementTarget = anchor
        };

        void Add(string header, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        Add("Close tab", () => CloseTab(tab));
        Add("Close other tabs", () =>
        {
            foreach (var other in Documents.Where(d => d != tab).ToList())
                if (!ConfirmAndRemove(other)) break;
            SchedulePersist();
        }, Documents.Count > 1);
        Add("Close tabs to the right", () =>
        {
            int i = Documents.IndexOf(tab);
            foreach (var other in Documents.Skip(i + 1).ToList())
                if (!ConfirmAndRemove(other)) break;
            SchedulePersist();
        }, Documents.IndexOf(tab) < Documents.Count - 1);

        menu.Items.Add(new Separator());
        Add("Rename...", () => RenameTab(tab), tab.HasFile);
        Add("Copy full path", () =>
        {
            try { Clipboard.SetText(tab.FilePath ?? tab.Title); } catch (System.Runtime.InteropServices.COMException) { }
        }, tab.HasFile);
        Add("Open containing folder", () =>
        {
            if (tab.FilePath is not null) ShowInExplorer(tab.FilePath, select: true);
        }, tab.HasFile);

        menu.IsOpen = true;
    }

    private void RenameTab(DocumentTab tab)
    {
        if (tab.FilePath is null) return;

        var dlg = new InputDialog("New file name:", "Rename", Path.GetFileName(tab.FilePath)) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        string newName = dlg.Value.Trim();
        if (newName.Length == 0 || newName == Path.GetFileName(tab.FilePath)) return;
        if (newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            MessageBox.Show("That name contains characters a file name cannot use.",
                AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string dir = Path.GetDirectoryName(tab.FilePath)!;
        string target = Path.Combine(dir, newName);
        try
        {
            File.Move(tab.FilePath, target);
            tab.FilePath = target;
            tab.Title = newName;
            SchedulePersist();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(ex.Message, AppName, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ==================================================================== tab strip mouse

    private static DocumentTab? TabFromPoint(ItemsControl list, Point p)
    {
        var hit = list.InputHitTest(p) as DependencyObject;
        while (hit is not null)
        {
            if (hit is FrameworkElement fe && fe.DataContext is DocumentTab t) return t;
            hit = VisualTreeHelper.GetParent(hit);
        }
        return null;
    }

    private void TabList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var tab = TabFromPoint(TabList, e.GetPosition(TabList));
        if (tab is null) return;
        ActiveTab = tab;
        _dragStart = e.GetPosition(this);
        _dragTab = tab;
    }

    private void TabList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragTab is null || e.LeftButton != MouseButtonState.Pressed) return;

        var now = e.GetPosition(this);
        if (Math.Abs(now.X - _dragStart.X) < 12) return;

        var over = TabFromPoint(TabList, e.GetPosition(TabList));
        if (over is null || ReferenceEquals(over, _dragTab)) return;

        int from = Documents.IndexOf(_dragTab);
        int to = Documents.IndexOf(over);
        if (from >= 0 && to >= 0 && from != to)
        {
            Documents.Move(from, to);
            _dragStart = now;
            SchedulePersist();
        }
    }

    private void TabList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _dragTab = null;

    private TabStripPanel? _tabStrip;

    private void TabStrip_Loaded(object sender, RoutedEventArgs e)
    {
        _tabStrip = (TabStripPanel)sender;
        UpdateTabStripWidth();
    }

    private void TabScroller_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTabStripWidth();

    /// <summary>
    /// Hands the strip the width it may divide between the tabs. The ScrollViewer's own width
    /// comes from the title-bar grid and never grows with its content, so this cannot feed back
    /// into itself the way binding to the viewport does.
    /// </summary>
    private void UpdateTabStripWidth()
    {
        if (_tabStrip is not null) _tabStrip.AvailableWidth = TabScroller.ActualWidth;
    }

    private void TabScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Only claim the wheel when the strip actually overflows; otherwise let it bubble.
        if (TabScroller.ScrollableWidth <= 0) return;
        TabScroller.ScrollToHorizontalOffset(TabScroller.HorizontalOffset - e.Delta);
        e.Handled = true;
    }

    /// <summary>
    /// Scrolls the active tab back into view. Tabs stop shrinking at a minimum width, so a
    /// strip with enough tabs on it overflows and the active one can sit off-screen.
    /// </summary>
    private void ScrollActiveTabIntoView()
    {
        var tab = _activeTab;
        if (tab is null) return;

        Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_activeTab, tab)) return;
            if (TabList.ItemContainerGenerator.ContainerFromItem(tab) is FrameworkElement container)
                container.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void TabList_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var tab = TabFromPoint(TabList, e.GetPosition(TabList));
        if (tab is null) return;

        if (e.ChangedButton == MouseButton.Middle)
        {
            CloseTab(tab);
            e.Handled = true;
        }
        else if (e.ChangedButton == MouseButton.Right)
        {
            ActiveTab = tab;
            ShowTabContextMenu(tab, TabList);
            e.Handled = true;
        }
    }

    // ==================================================================== settings & theme

    private void OpenSettings()
    {
        var dlg = new SettingsWindow { Owner = this };
        dlg.ShowDialog();
        Settings.Save();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppSettings.Theme):
                ThemeManager.Apply(Settings.Theme);
                OnPropertyChanged(nameof(IsThemeSystem));
                OnPropertyChanged(nameof(IsThemeLight));
                OnPropertyChanged(nameof(IsThemeDark));
                break;

            case nameof(AppSettings.ShowStatusBar):
                StatusBarRoot.Visibility = Settings.ShowStatusBar ? Visibility.Visible : Visibility.Collapsed;
                break;

            case nameof(AppSettings.ShowLineNumbers):
                ApplyGutterVisibility();
                break;

            case nameof(AppSettings.ShowWordCount):
                UpdateStatus();
                break;

            case nameof(AppSettings.HighlightAllMatches):
                RefreshHighlights();
                break;

            case nameof(AppSettings.OpenMarkdownInPreview):
            case nameof(AppSettings.CheckForUpdates):
            case nameof(AppSettings.SkippedVersion):
            case nameof(AppSettings.LastUpdateCheckUtc):
                break;    // nothing on screen depends on these

            case nameof(AppSettings.FindHistory):
                return;   // written straight to disk below without touching the editors

            case nameof(AppSettings.Zoom):
                return;   // already applied by SetZoom, and it is written out on close

            default:
                foreach (var tab in Documents) tab.ApplyOptions(Settings, _zoom);
                Gutter.Refresh();
                break;
        }
        Settings.Save();
    }

    private void OnThemeChanged()
    {
        NativeMethods.SetDarkTitleBar(this, ThemeManager.IsDark);

        if (_highlightAdorner is not null && TryFindResource("App.FindHighlight") is Brush brush)
        {
            _highlightAdorner.HighlightBrush = brush;
            _highlightAdorner.InvalidateVisual();
        }

        // Previews bake their colours in when rendered, so each is redrawn in the new palette.
        foreach (var tab in Documents) tab.PreviewStale = true;
        RefreshVisiblePreview();
    }

    public bool IsThemeSystem
    {
        get => Settings.Theme == AppTheme.System;
        set { if (value) Settings.Theme = AppTheme.System; }
    }

    public bool IsThemeLight
    {
        get => Settings.Theme == AppTheme.Light;
        set { if (value) Settings.Theme = AppTheme.Light; }
    }

    public bool IsThemeDark
    {
        get => Settings.Theme == AppTheme.Dark;
        set { if (value) Settings.Theme = AppTheme.Dark; }
    }

    // ==================================================================== session

    /// <summary>
    /// Saves shortly after the last change, but never puts it off for longer than a few
    /// seconds: someone typing without a pause must not be the one who loses everything.
    /// </summary>
    private void SchedulePersist()
    {
        if (_closing) return;
        var now = DateTime.UtcNow;
        _unsavedSince ??= now;
        if (_autosaveTimer.IsEnabled && now - _unsavedSince > MaxAutosaveDelay) return;
        _autosaveTimer.Stop();
        _autosaveTimer.Start();
    }

    private static readonly TimeSpan MaxAutosaveDelay = TimeSpan.FromSeconds(5);
    private DateTime? _unsavedSince;

    private void StopAutosave()
    {
        _autosaveTimer.Stop();
        _unsavedSince = null;
    }

    /// <param name="complete">Set to false when some unsaved text could not be written.</param>
    public SessionWindow CaptureSession(ref bool complete)
    {
        var bounds = RestoreBounds.IsEmpty
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;

        var sw = new SessionWindow
        {
            ActiveIndex = ActiveTab is null ? 0 : Math.Max(0, Documents.IndexOf(ActiveTab)),
            Maximized = WindowState == WindowState.Maximized,
            Left = double.IsNaN(bounds.Left) ? double.NaN : bounds.Left,
            Top = double.IsNaN(bounds.Top) ? double.NaN : bounds.Top,
            Width = double.IsNaN(bounds.Width) || bounds.Width < 200 ? 1040 : bounds.Width,
            Height = double.IsNaN(bounds.Height) || bounds.Height < 150 ? 720 : bounds.Height
        };

        foreach (var tab in Documents)
        {
            // A file whose edits were thrown away is still an open tab, just a clean one.
            if (tab.Discarded && !tab.HasFile) continue;

            // Unsaved edits that empty a file are edits too, so for a file even "" is kept.
            bool keepBuffer = tab.HasFile ? tab.IsDirty : tab.Editor.Text.Length > 0;
            if (keepBuffer) complete &= tab.WriteBuffer();
            else SessionStore.DeleteBuffer(tab.Id);

            sw.Tabs.Add(new SessionTab
            {
                Id = tab.Id,
                FilePath = tab.FilePath,
                Title = tab.Title,
                HasUnsavedBuffer = keepBuffer,
                DiskWriteTimeUtc = keepBuffer && tab.DiskLength >= 0 ? tab.DiskWriteTimeUtc : null,
                DiskLength = keepBuffer && tab.HasFile ? tab.DiskLength : null,
                EncodingName = tab.Encoding.Name,
                LineEnding = tab.LineEnding,
                CaretIndex = tab.CaretIndex,
                ScrollOffset = ReferenceEquals(tab, ActiveTab) && !tab.IsPreview ? tab.Editor.VerticalOffset : tab.ScrollOffset,
                Preview = tab.IsPreview
            });
        }

        return sw;
    }

    private void RestoreSession(SessionWindow sw)
    {
        if (!double.IsNaN(sw.Left) && !double.IsNaN(sw.Top) && sw.Width > 200 && sw.Height > 150)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = sw.Left;
            Top = sw.Top;
            Width = sw.Width;
            Height = sw.Height;
            EnsureOnScreen();
        }
        if (sw.Maximized) WindowState = WindowState.Maximized;

        foreach (var st in sw.Tabs)
        {
            var tab = new DocumentTab { Id = st.Id };
            tab.PropertyChanged += OnTabPropertyChanged;
            tab.Encoding = TextFileIo.ByName(st.EncodingName);
            tab.LineEnding = st.LineEnding;
            tab.Title = st.Title;

            string? buffer = st.HasUnsavedBuffer ? SessionStore.ReadBuffer(st.Id) : null;

            if (buffer is not null || st.FilePath is null)
            {
                WireEditor(tab);
                tab.ApplyOptions(Settings, _zoom);
            }

            if (buffer is not null)
            {
                tab.SetTextSilently(TextFileIo.Normalize(buffer));
                if (st.FilePath is not null)
                {
                    tab.FilePath = st.FilePath;
                    if (st.DiskLength is long length) tab.RestoreSyncPoint(st.DiskWriteTimeUtc ?? default, length);
                    else tab.MarkSynchronized();   // written by an older build, which kept no stamp
                }
                tab.IsDirty = true;
                tab.Editor.CaretIndex = Math.Clamp(st.CaretIndex, 0, tab.Editor.Text.Length);
            }
            else if (st.FilePath is not null)
            {
                // Gone, or locked: drop the tab rather than fail startup.
                if (!TextFileIo.IsReadable(st.FilePath)) continue;

                tab.FilePath = st.FilePath;
                tab.MarkSynchronized();   // for the read-only flag
                tab.LoadWhenNeeded(st.CaretIndex, () => LoadRestored(tab));
            }

            tab.ScrollOffset = st.ScrollOffset;
            tab.IsPreview = st.Preview;   // rendered when first shown, not during startup
            Documents.Add(tab);
        }

        if (Documents.Count == 0) return;
        var active = Documents[Math.Clamp(sw.ActiveIndex, 0, Documents.Count - 1)];
        if (!TryLoad(active, out _) || active.Editor.Text.Length < LargeTextLength)
        {
            ActiveTab = active;
            return;
        }

        // Laying out a long text takes seconds, and the window would stay hidden for all of
        // them. So it appears first. By then a file from the command line may be in front.
        Dispatcher.BeginInvoke(() =>
        {
            if (ActiveTab is null && Documents.Contains(active)) ActiveTab = active;
        }, DispatcherPriority.Loaded);
    }

    private const int LargeTextLength = 200_000;

    private void LoadRestored(DocumentTab tab)
    {
        var loaded = TextFileIo.Load(tab.FilePath!);
        WireEditor(tab);
        tab.ApplyOptions(Settings, _zoom);
        tab.SetTextSilently(loaded.Text);
        tab.Encoding = loaded.Encoding;
        tab.LineEnding = loaded.LineEnding;
        tab.MarkSynchronized();
        SpareMemory.ReleaseSoon();
    }

    private void EnsureOnScreen()
    {
        // Every monitor, not just the primary one, or a window left on the second screen
        // would be dragged back at each start.
        var area = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (Left + Width < area.Left + 80 || Left > area.Right - 80 ||
            Top < area.Top - 10 || Top > area.Bottom - 60)
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    // ==================================================================== lifetime

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_closing) return;

        if (!App.SkipClosePrompts)
        {
            // Closing one window of several forgets it; only the last one is remembered.
            bool last = Application.Current.Windows.OfType<MainWindow>().Count() == 1;
            if (ConfirmClose(restored: last && App.SessionIsRestored) is not { } discarded)
            {
                e.Cancel = true;
                return;
            }
            Discard(discarded);
        }

        _closing = true;
        StopAutosave();
        Settings.Zoom = _zoom;
        Settings.Save();
        App.PersistSession();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Settings.PropertyChanged -= OnSettingsChanged;
        ThemeManager.ThemeChanged -= OnThemeChanged;
        if (ReferenceEquals(LastActive, this))
            LastActive = Application.Current?.Windows.OfType<MainWindow>().LastOrDefault(w => !w._closing);

        // Only rewrite the session while other windows survive. When this was the last
        // one, the snapshot written during Closing is exactly what should be restored.
        if (Application.Current?.Windows.OfType<MainWindow>().Any() == true)
            App.PersistSession();
    }

    // ==================================================================== INotifyPropertyChanged

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
