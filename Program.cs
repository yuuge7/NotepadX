using System.Runtime.CompilerServices;
using System.Windows;
using NotepadX.Interop;
using NotepadX.Services;

namespace NotepadX;

/// <summary>
/// The real entry point. Whatever does not need a window is settled here, before WPF is
/// loaded: opening a file while NotepadX is already running costs a small fraction of a start.
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        CommandLineArgs parsed;
        SingleInstance? instance = null;
        try
        {
            // The freshly downloaded version, started to put itself in place of the old one.
            // Settings, theme and session are none of that process's business.
            if (UpdateInstaller.IsFinishRequest(args))
            {
                UpdateInstaller.Finish(args);
                return 0;
            }

            parsed = CommandLine.Parse(args);
            if (!parsed.ShowHelp && !parsed.IsPrintRun)
            {
                instance = new SingleInstance(AppPaths.IsPortable ? AppPaths.Root : null);
                if (!instance.IsFirstInstance && HandOver(instance, parsed)) return 0;
            }
        }
        catch (Exception ex)
        {
            ReportFailure(ex);
            return 1;
        }

        Rendering.Start();
        return RunApp(parsed, instance);
    }

    /// <summary>
    /// There is only ever one process per session: it alone writes session.json and the
    /// recovery buffers. A second launch hands its files over, as new tabs or, with "Open in
    /// new window" or -n, as a new window of the running process.
    ///
    /// False means either that the other process was just closing and this one took over, or
    /// that it belongs to an administrator and cannot be reached. In the second case this one
    /// runs alongside it and keeps its hands off the saved session.
    /// </summary>
    private static bool HandOver(SingleInstance instance, CommandLineArgs parsed)
    {
        NativeMethods.AllowForegroundHandover();
        return instance.HandOver(new InstanceRequest(
            NewWindow: parsed.NewWindow || AppSettings.Current.OpenFilesIn == OpenFilesIn.NewWindow,
            Files: parsed.Files.Select(CommandLine.ToAbsoluteArgument).ToList()));
    }

    // Kept apart so that the WPF assemblies are not loaded just to compile Main.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunApp(CommandLineArgs parsed, SingleInstance? instance)
    {
        var app = new App { Arguments = parsed, Instance = instance };
        app.InitializeComponent();
        return app.Run();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReportFailure(Exception ex) =>
        MessageBox.Show("NotepadX could not start:\n\n" + ex.Message, "NotepadX", MessageBoxButton.OK, MessageBoxImage.Error);
}
