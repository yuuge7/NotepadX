using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Threading;

namespace NotepadX.Services;

public enum UpdateState { Idle, Checking, UpToDate, Available, Downloading, Failed }

/// <summary>
/// The update feature as the windows see it: one state, one line of text, and the commands
/// that make sense in it. Lives on the UI thread.
/// </summary>
public sealed class UpdateManager : INotifyPropertyChanged
{
    public static UpdateManager Instance { get; } = new();

    private static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);
    private static AppSettings Settings => AppSettings.Current;

    private DispatcherTimer? _timer;
    private CancellationTokenSource? _cts;
    private ReleaseInfo? _release;
    private UpdateState _state = UpdateState.Idle;
    private string _message = "";
    private double _progress;
    private bool _barDismissed = true;

    private UpdateManager()
    {
        CheckCommand = new RelayCommand(() => _ = CheckAsync(manual: true), () => !IsBusy);
        InstallCommand = new RelayCommand(() => _ = InstallAsync(), () => !IsBusy);
        CancelCommand = new RelayCommand(() => _cts?.Cancel());
        SkipCommand = new RelayCommand(Skip);
        DismissCommand = new RelayCommand(() => { _barDismissed = true; Notify(); });
        OpenPageCommand = new RelayCommand(() => Open(_release?.PageUrl ?? UpdateClient.RepositoryUrl + "/releases/latest"));
        OpenRepositoryCommand = new RelayCommand(() => Open(UpdateClient.RepositoryUrl));
    }

    public ICommand CheckCommand { get; }
    public ICommand InstallCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand SkipCommand { get; }
    public ICommand DismissCommand { get; }
    public ICommand OpenPageCommand { get; }
    public ICommand OpenRepositoryCommand { get; }

    public UpdateState State => _state;
    public string Message => _message;

    /// <summary>From 0 to 100.</summary>
    public double Progress => _progress;

    public bool IsBusy => _state is UpdateState.Checking or UpdateState.Downloading;
    public bool IsBarVisible => !_barDismissed && _state != UpdateState.Idle;
    public bool IsDownloading => _state == UpdateState.Downloading;
    public bool CanInstall => _release is not null && _state is (UpdateState.Available or UpdateState.Failed);
    public bool CanSkip => _state == UpdateState.Available;
    public bool CanOpenPage => _state is UpdateState.Available or UpdateState.Failed;
    public bool CanDismiss => !IsDownloading;
    public string InstallLabel => _state == UpdateState.Failed ? "Try again"
        : CanInstall && UpdateInstaller.Kind == InstallKind.Unsupported ? "Download"
        : "Update and restart";

    // ------------------------------------------------------------------------ checking

    /// <summary>Looks once a day at most, and only while the setting is on.</summary>
    public void StartAutomaticChecks()
    {
        if (_timer is not null) return;

        // The first look waits until the window has settled; after that, a session left open
        // for days still notices when the next one is due.
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5) };
        _timer.Tick += (_, _) =>
        {
            _timer.Interval = TimeSpan.FromHours(1);
            bool alreadyOffered = IsBarVisible && _state == UpdateState.Available;
            if (!IsBusy && !alreadyOffered && IsDue(Settings, DateTime.UtcNow)) _ = CheckAsync(manual: false);
        };
        _timer.Start();
    }

    public static bool IsDue(AppSettings settings, DateTime nowUtc)
    {
        if (!settings.CheckForUpdates) return false;
        if (settings.LastUpdateCheckUtc is not { } last) return true;
        return nowUtc - last >= CheckInterval || last > nowUtc;   // a clock set back must not stop the checks
    }

    /// <param name="manual">The user asked, so they get an answer even when it is "no" or an error.</param>
    public async Task CheckAsync(bool manual)
    {
        if (IsBusy) return;

        var before = _state;
        if (manual) Set(UpdateState.Checking, "Checking for updates…", show: true);
        else _state = UpdateState.Checking;   // silently

        try
        {
            // Made for the occasion, so the network code does not linger for the rest of the day.
            using var client = new UpdateClient();
            var release = await client.GetLatestAsync(CancellationToken.None);
            Settings.LastUpdateCheckUtc = DateTime.UtcNow;

            bool newer = UpdateClient.IsNewer(release.Version, UpdateInstaller.CurrentVersion);
            string current = UpdateClient.Display(UpdateInstaller.CurrentVersion);

            if (!newer)
            {
                _release = null;
                if (manual) Set(UpdateState.UpToDate, $"NotepadX {current} is the latest version.", show: true);
                else Set(UpdateState.Idle, "", show: false);
            }
            else if (!manual && Settings.SkippedVersion == release.DisplayVersion)
            {
                Set(UpdateState.Idle, "", show: false);
            }
            else
            {
                _release = release;
                Set(UpdateState.Available, $"NotepadX {release.DisplayVersion} is available. You have {current}.", show: true);
            }
        }
        catch (UpdateException ex)
        {
            // Being offline is not worth interrupting anybody for.
            if (manual) { _release = null; Set(UpdateState.Failed, "Could not check for updates. " + ex.Message, show: true); }
            else Set(before, _message, show: false);
        }
    }

    private void Skip()
    {
        if (_release is not null) Settings.SkippedVersion = _release.DisplayVersion;
        _release = null;
        Set(UpdateState.Idle, "", show: false);
    }

    // ------------------------------------------------------------------------ installing

    public async Task InstallAsync()
    {
        if (IsBusy || _release is not { } release) return;

        var kind = UpdateInstaller.Kind;
        string? name = UpdateClient.AssetName(release, RuntimeInformation.ProcessArchitecture, kind == InstallKind.Msi);
        if (kind == InstallKind.Unsupported || name is null || release.Find(name) is not { } asset)
        {
            Open(release.PageUrl);   // nothing this copy could replace itself with
            return;
        }

        _progress = 0;
        Set(UpdateState.Downloading, $"Downloading NotepadX {release.DisplayVersion}…", show: true);
        using var cts = _cts = new CancellationTokenSource();
        string? staged = null;
        bool handedOver = false;
        try
        {
            staged = UpdateInstaller.StagingPath(kind);
            var progress = new Progress<double>(f =>
            {
                if (_state != UpdateState.Downloading) return;
                _progress = f * 100;
                _message = $"Downloading NotepadX {release.DisplayVersion}… {(int)_progress}%";
                Notify();
            });

            using var client = new UpdateClient();
            await client.DownloadAsync(release, asset, staged, progress, cts.Token);
            await Task.Run(() => UpdateInstaller.Verify(staged, kind, release.Version));
            cts.Token.ThrowIfCancellationRequested();

            // From here on the download is there; only the user can still say no, when asked
            // about unsaved text.
            Set(UpdateState.Available, $"NotepadX {release.DisplayVersion} is available.", show: true);
            handedOver = App.ExitAll(restarting: true, afterExit: () => UpdateInstaller.Launch(staged, kind));
        }
        catch (OperationCanceledException)
        {
            Set(UpdateState.Available, $"NotepadX {release.DisplayVersion} is available.", show: true);
        }
        catch (UpdateException ex)
        {
            Set(UpdateState.Failed, "The update failed. " + ex.Message, show: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Set(UpdateState.Failed, "The update could not be saved. " + ex.Message, show: true);
        }
        finally
        {
            _cts = null;
            if (!handedOver && staged is not null)
            {
                try { File.Delete(staged); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
    }

    // ------------------------------------------------------------------------ notification

    private void Set(UpdateState state, string message, bool show)
    {
        _state = state;
        _message = message;
        _barDismissed = !show;
        Notify();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Notify()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));   // everything
        CommandManager.InvalidateRequerySuggested();
    }
}
