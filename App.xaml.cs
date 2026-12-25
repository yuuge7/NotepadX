using System.Windows;
using System.Windows.Threading;
using NotepadX.Interop;
using NotepadX.Services;

namespace NotepadX;

public partial class App : Application
{
    private SingleInstance? _instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        // The freshly downloaded version, started to put itself in place of the old one.
        // Runs before settings, theme and session: none of that is this process's business.
        if (UpdateInstaller.IsFinishRequest(e.Args))
        {
            UpdateInstaller.Finish(e.Args);
            Shutdown();
            return;
        }

        var parsed = CommandLine.Parse(e.Args);
        var settings = AppSettings.Current;

        if (parsed.ShowHelp)
        {
            // A WinExe has no console attached, so the usage text goes in a dialog.
            MessageBox.Show(CommandLineArgs.Usage, "NotepadX", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        ThemeManager.Apply(settings.Theme);

        if (parsed.Print && parsed.Files.Count > 0)
        {
            PrintAndExit(parsed);
            return;
        }

        _instance = new SingleInstance(AppPaths.IsPortable ? AppPaths.Root : null);

        // There is only ever one process per session: it alone writes session.json and the
        // recovery buffers. A second launch hands its files over, as new tabs or, with "Open
        // in new window" or -n, as a new window of the running process.
        if (!_instance.IsFirstInstance)
        {
            var request = new InstanceRequest(
                NewWindow: parsed.NewWindow || settings.OpenFilesIn == OpenFilesIn.NewWindow,
                Files: parsed.Files.Select(CommandLine.ToAbsoluteArgument).ToList());

            NativeMethods.AllowForegroundHandover();
            if (_instance.HandOver(request))
            {
                Shutdown();
                return;
            }

            // Either the other process was just closing and this one took over, or it belongs
            // to an administrator and cannot be reached. In the second case this one runs
            // alongside it and keeps its hands off the saved session.
        }

        OwnsSession = _instance.IsFirstInstance;
        _instance.OnRequest = OnRequestedAsync;
        _instance.StartServer();

        MainWindow? window = null;

        if (OwnsSession)
        {
            var session = SessionStore.Load();
            if (settings.SessionMode != SessionMode.ContinuePrevious) session = SessionStore.OnlyUnsaved(session);

            foreach (var sw in session.Windows)
            {
                var w = new MainWindow(sw);
                window ??= w;
                w.Show();
            }
        }

        if (window is null)
        {
            window = new MainWindow(null);
            window.Show();
        }

        if (parsed.Files.Count > 0) window.OpenRequests(parsed.Files);
        MainWindow = window;

        if (OwnsSession)
        {
            UpdateInstaller.CleanUpAsync();
            UpdateManager.Instance.StartAutomaticChecks();
        }
    }

    /// <summary>
    /// "/p file" prints to the default printer and exits, which is what the shell's
    /// Print verb on a text file expects. No window is ever shown.
    /// </summary>
    private void PrintAndExit(CommandLineArgs parsed)
    {
        // Before anything is opened: a print run must not overwrite the saved session.
        SuspendPersist = true;
        SkipClosePrompts = true;

        var window = new MainWindow(null);
        try
        {
            foreach (var request in parsed.Files)
            {
                if (!File.Exists(request.Path))
                {
                    MessageBox.Show($"Cannot find {request.Path}", "NotepadX", MessageBoxButton.OK, MessageBoxImage.Warning);
                    continue;
                }

                // Null when it could not be opened, which has already been reported.
                if (window.OpenFiles([request.Path]) is { } tab) window.PrintTab(tab, prompt: false);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show("Printing failed:\n\n" + ex.Message,
                "NotepadX", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            window.Close();
            Shutdown();
        }
    }

    /// <summary>
    /// Called from the pipe. False when the app is on its way out, so that the new process
    /// opens the files itself instead of losing them.
    /// </summary>
    private async Task<bool> OnRequestedAsync(InstanceRequest request)
    {
        var handled = Dispatcher.InvokeAsync(() =>
        {
            if (SkipClosePrompts || Dispatcher.HasShutdownStarted) return false;

            var target = request.NewWindow ? null : NotepadX.MainWindow.LastActive;
            if (target is null)
            {
                target = new MainWindow(null);
                target.Show();
            }

            if (target.WindowState == WindowState.Minimized)
                target.WindowState = WindowState.Normal;
            target.Activate();

            if (request.Files.Count > 0)
                target.OpenRequests(request.Files.Select(CommandLine.ParseFile).ToList());
            return true;
        }).Task;

        // Opening can take a while, or stop at a question. The request is in good hands then.
        if (await Task.WhenAny(handled, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false) != handled) return true;
        return handled.IsCompletedSuccessfully && handled.Result;
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            "NotepadX hit an unexpected error:\n\n" + e.Exception.Message,
            "NotepadX", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;

        // Failing before the first window appears would leave a process nobody can see or close.
        if (!Windows.OfType<MainWindow>().Any()) Shutdown(1);
    }

    /// <summary>
    /// Signing out or shutting down. Windows are about to be closed one after another, and
    /// each would write a session without the ones before it, so the whole picture is saved
    /// now and left alone. Nothing needs asking: the text comes back with the session.
    /// </summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (e.Cancel || !SessionIsRestored || !PersistSession()) return;
        SuspendPersist = true;
        SkipClosePrompts = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instance?.Dispose();

        // Last of all, once the session is written and another instance may start.
        try { AfterExit?.Invoke(); }
        catch (Exception ex)
        {
            MessageBox.Show("The update could not be started:\n\n" + ex.Message,
                "NotepadX", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        base.OnExit(e);
    }

    // ==================================================================== session

    /// <summary>
    /// False in a process running next to one it could not reach. Such a process neither
    /// restores nor writes the session, so it has to ask before unsaved text is dropped.
    /// </summary>
    public static bool OwnsSession { get; private set; }

    /// <summary>Whether text left unsaved now is there again at the next start.</summary>
    public static bool SessionIsRestored =>
        OwnsSession && AppSettings.Current.SessionMode == SessionMode.ContinuePrevious;

    /// <summary>
    /// Set right before a deliberate quit so the snapshot taken at that moment is not
    /// eroded as each window closes one after another.
    /// </summary>
    public static bool SuspendPersist { get; private set; }

    /// <summary>Set once every question about unsaved text has been answered.</summary>
    public static bool SkipClosePrompts { get; private set; }

    /// <summary>Runs after the last window is gone and the session has been released.</summary>
    private static Action? AfterExit { get; set; }

    /// <summary>
    /// Rebuilds session.json from every open window. Called on any structural change.
    /// Returns false when not all of it could be written.
    /// </summary>
    public static bool PersistSession()
    {
        if (Current is null || SuspendPersist || !OwnsSession) return false;

        var state = new SessionState();
        bool complete = true;
        foreach (var w in Current.Windows.OfType<MainWindow>())
            state.Windows.Add(w.CaptureSession(ref complete));

        // Only drop old text once the session that no longer mentions it is safely down.
        if (SessionStore.Save(state)) SessionStore.PruneOrphanBuffers(state);
        else complete = false;
        return complete;
    }

    /// <summary>
    /// Closes every window. All questions are asked up front, so cancelling one leaves
    /// everything exactly as it was. Returns false when the user cancelled.
    /// </summary>
    /// <param name="restarting">The app comes straight back, so text that will be restored is not asked about.</param>
    /// <param name="afterExit">Runs once everything is closed.</param>
    public static bool ExitAll(bool restarting = false, Action? afterExit = null)
    {
        var windows = Current.Windows.OfType<MainWindow>().ToList();

        // The text must be known to be on disk, not just expected to be.
        bool safe = SessionIsRestored && PersistSession();

        if (!restarting || !safe)
        {
            var discarded = new List<Models.DocumentTab>();
            foreach (var w in windows)
            {
                if (w.ConfirmClose(safe) is not { } tabs) return false;
                discarded.AddRange(tabs);
            }
            NotepadX.MainWindow.Discard(discarded);
        }

        PersistSession();
        SuspendPersist = true;
        SkipClosePrompts = true;
        AfterExit = afterExit;
        foreach (var w in windows) w.Close();
        return true;
    }
}
