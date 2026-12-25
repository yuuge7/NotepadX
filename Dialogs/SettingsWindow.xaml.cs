using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NotepadX.Interop;
using NotepadX.Services;

namespace NotepadX.Dialogs;

public partial class SettingsWindow : Window
{
    private static AppSettings S => AppSettings.Current;
    private bool _loading = true;

    public SettingsWindow()
    {
        InitializeComponent();

        PopulateFonts();
        PopulateSizes();
        PopulateEncodings();
        LoadValues();
        _loading = false;
        Wire();

        VersionText.Text = "NotepadX " +
            UpdateClient.Display(UpdateInstaller.CurrentVersion);

        RefreshAssociationState();
        Activated += (_, _) => RefreshAssociationState();

        RefreshUpdateState();
        UpdateManager.Instance.PropertyChanged += OnUpdateChanged;
        Closed += (_, _) => UpdateManager.Instance.PropertyChanged -= OnUpdateChanged;
    }

    /// <summary>
    /// Dark caption has to be asked for before the window is first painted. Doing it from
    /// Loaded is too late: the frame is already drawn light and stays that way.
    /// </summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeMethods.SetDarkTitleBar(this, ThemeManager.IsDark);
    }

    private void PopulateFonts()
    {
        var names = Fonts.SystemFontFamilies
            .Select(f => f.Source)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        FontFamilyBox.ItemsSource = names;
    }

    private void PopulateSizes()
    {
        FontSizeBox.ItemsSource = new[] { 8, 9, 10, 11, 12, 14, 16, 18, 20, 24, 28, 36, 48, 72 };
    }

    private void PopulateEncodings()
    {
        EncodingBox.ItemsSource = TextFileIo.All.Select(e => e.Name).ToList();
    }

    private void LoadValues()
    {
        ThemeBox.SelectedIndex = S.Theme switch
        {
            AppTheme.Light => 1,
            AppTheme.Dark => 2,
            _ => 0
        };

        FontFamilyBox.SelectedItem = S.FontFamily;
        if (FontFamilyBox.SelectedItem is null) FontFamilyBox.Text = S.FontFamily;
        FontSizeBox.Text = S.FontSize.ToString("0.##");

        BoldCheck.IsChecked = S.FontBold;
        ItalicCheck.IsChecked = S.FontItalic;
        WrapCheck.IsChecked = S.WordWrap;
        LineNumbersCheck.IsChecked = S.ShowLineNumbers;
        StatusCheck.IsChecked = S.ShowStatusBar;
        WordCountCheck.IsChecked = S.ShowWordCount;
        HighlightCheck.IsChecked = S.HighlightAllMatches;
        SpellCheckBox.IsChecked = S.SpellCheck;
        IndentCheck.IsChecked = S.AutoIndent;

        OpenInBox.SelectedIndex = S.OpenFilesIn == OpenFilesIn.NewWindow ? 1 : 0;
        StartupBox.SelectedIndex = S.SessionMode == SessionMode.OpenNewTab ? 1 : 0;
        AskSaveCheck.IsChecked = S.AskToSaveOnClose;
        MarkdownPreviewCheck.IsChecked = S.OpenMarkdownInPreview;
        AutoUpdateCheck.IsChecked = S.CheckForUpdates;
        EncodingBox.SelectedItem = S.DefaultEncoding;
        EolBox.SelectedIndex = S.DefaultLineEnding == "LF" ? 1 : 0;

        UpdatePreview();
    }

    private void Wire()
    {
        ThemeBox.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            S.Theme = ThemeBox.SelectedIndex switch { 1 => AppTheme.Light, 2 => AppTheme.Dark, _ => AppTheme.System };
        };

        FontFamilyBox.SelectionChanged += (_, _) =>
        {
            if (_loading || FontFamilyBox.SelectedItem is not string name) return;
            S.FontFamily = name;
            UpdatePreview();
        };

        FontSizeBox.SelectionChanged += (_, _) => ApplySize();
        FontSizeBox.LostFocus += (_, _) => ApplySize();
        FontSizeBox.KeyUp += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) ApplySize(); };

        BoldCheck.Click += (_, _) => { S.FontBold = BoldCheck.IsChecked == true; UpdatePreview(); };
        ItalicCheck.Click += (_, _) => { S.FontItalic = ItalicCheck.IsChecked == true; UpdatePreview(); };
        WrapCheck.Click += (_, _) => S.WordWrap = WrapCheck.IsChecked == true;
        LineNumbersCheck.Click += (_, _) => S.ShowLineNumbers = LineNumbersCheck.IsChecked == true;
        StatusCheck.Click += (_, _) => S.ShowStatusBar = StatusCheck.IsChecked == true;
        WordCountCheck.Click += (_, _) => S.ShowWordCount = WordCountCheck.IsChecked == true;
        HighlightCheck.Click += (_, _) => S.HighlightAllMatches = HighlightCheck.IsChecked == true;
        SpellCheckBox.Click += (_, _) => S.SpellCheck = SpellCheckBox.IsChecked == true;
        IndentCheck.Click += (_, _) => S.AutoIndent = IndentCheck.IsChecked == true;

        OpenInBox.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            S.OpenFilesIn = OpenInBox.SelectedIndex == 1 ? OpenFilesIn.NewWindow : OpenFilesIn.NewTab;
        };
        StartupBox.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            S.SessionMode = StartupBox.SelectedIndex == 1 ? SessionMode.OpenNewTab : SessionMode.ContinuePrevious;
        };
        AskSaveCheck.Click += (_, _) => S.AskToSaveOnClose = AskSaveCheck.IsChecked == true;
        MarkdownPreviewCheck.Click += (_, _) => S.OpenMarkdownInPreview = MarkdownPreviewCheck.IsChecked == true;
        AutoUpdateCheck.Click += (_, _) => S.CheckForUpdates = AutoUpdateCheck.IsChecked == true;
        EncodingBox.SelectionChanged += (_, _) =>
        {
            if (_loading || EncodingBox.SelectedItem is not string n) return;
            S.DefaultEncoding = n;
        };
        EolBox.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            S.DefaultLineEnding = EolBox.SelectedIndex == 1 ? "LF" : "CRLF";
        };
    }

    private void ApplySize()
    {
        if (_loading) return;
        string raw = (FontSizeBox.SelectedItem?.ToString() ?? FontSizeBox.Text ?? "").Trim();
        if (double.TryParse(raw, out double size) && size >= 4 && size <= 200)
        {
            S.FontSize = size;
            UpdatePreview();
        }
    }

    private void UpdatePreview()
    {
        try { FontPreview.FontFamily = new FontFamily(S.FontFamily); }
        catch (Exception) { FontPreview.FontFamily = new FontFamily("Consolas"); }

        FontPreview.FontSize = Math.Clamp(S.FontSize * 96.0 / 72.0, 6, 60);
        FontPreview.FontWeight = S.FontBold ? FontWeights.Bold : FontWeights.Normal;
        FontPreview.FontStyle = S.FontItalic ? FontStyles.Italic : FontStyles.Normal;
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = AppPaths.Root, UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        var ok = MessageBox.Show("Reset every setting to its default?", "NotepadX",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ok != MessageBoxResult.Yes) return;

        S.Reset();
        // Each window keeps its own zoom and writes it back on close, so they are told directly.
        foreach (var w in Application.Current.Windows.OfType<MainWindow>()) w.ZoomResetCommand.Execute(null);

        _loading = true;
        LoadValues();
        _loading = false;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // ------------------------------------------------------------------ updates

    private void OnUpdateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => RefreshUpdateState();

    private void RefreshUpdateState()
    {
        var updates = UpdateManager.Instance;
        UpdateStatus.Text = updates.Message;
        UpdateStatus.Visibility = updates.Message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CheckUpdatesButton.IsEnabled = !updates.IsBusy;
        InstallUpdateButton.Content = updates.InstallLabel;
        InstallUpdateButton.Visibility = updates.CanInstall ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CheckUpdates_Click(object sender, RoutedEventArgs e) => _ = UpdateManager.Instance.CheckAsync(manual: true);

    /// <summary>The main window shows the progress, so this dialog gets out of the way.</summary>
    private void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        Close();
        _ = UpdateManager.Instance.InstallAsync();
    }

    // ------------------------------------------------------------------ file types

    private void RefreshAssociationState()
    {
        bool registered = FileAssociation.IsRegistered();
        AssociationState.Text = registered
            ? "NotepadX is registered with Windows for text file types."
            : "NotepadX is not registered with Windows yet.";

        RegisterButton.IsEnabled = !registered;
        UnregisterButton.IsEnabled = registered;

        var missing = FileAssociation.MissingDefaults(FileAssociation.PrimaryExtensions);
        DefaultState.Text = missing.Count == 0
            ? "NotepadX opens .txt and .md files."
            : "Windows still opens " + string.Join(" and ", missing) + " with another app.";

        MakeDefaultButton.IsEnabled = missing.Count > 0;
        if (missing.Count == 0) DefaultHint.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// What the user has to do once the Settings app is in front of them. Windows 11 opens
    /// straight onto the app's own page; Windows 10 ignores that part of the link and lands
    /// on the overview, so it takes one more step there.
    /// </summary>
    private static string DefaultAppsInstructions => NativeMethods.IsWindows11
        ? "Windows Settings is now open on NotepadX. Pick .txt and .md in the list, then come back here."
        : "Windows Settings is now open. Choose “Choose default apps by file type”, find .txt and .md, and pick NotepadX. Then come back here.";

    private void MakeDefault_Click(object sender, RoutedEventArgs e)
    {
        if (!FileAssociation.MakeDefault(out string? error))
        {
            MessageBox.Show("Could not register NotepadX with Windows:" +
                Environment.NewLine + Environment.NewLine + error,
                "NotepadX", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        RefreshAssociationState();

        DefaultHint.Text = DefaultAppsInstructions;
        DefaultHint.Visibility = Visibility.Visible;
    }

    private void Register_Click(object sender, RoutedEventArgs e)
    {
        if (FileAssociation.Register(out string? error))
        {
            RefreshAssociationState();
            MessageBox.Show(
                "Registered.\n\n" +
                "Windows does not allow an app to make itself the default — open Windows " +
                "default apps and pick NotepadX for the types you want.",
                "NotepadX", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            MessageBox.Show("Could not register:\n\n" + error, "NotepadX",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Unregister_Click(object sender, RoutedEventArgs e)
    {
        if (FileAssociation.Unregister(out string? error)) RefreshAssociationState();
        else
        {
            MessageBox.Show("Could not unregister:\n\n" + error, "NotepadX",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenDefaultApps_Click(object sender, RoutedEventArgs e) =>
        FileAssociation.OpenDefaultAppsSettings();
}
