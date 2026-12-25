using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace NotepadX.Services;

/// <summary>
/// Decides who draws. Loading Direct3D and the graphics driver costs a quarter of a second
/// at startup and some 75 MB of memory, which plain text in a normal window does not need:
/// the processor draws that as smoothly. It stops keeping up somewhere above a full HD
/// window, so from there on the graphics card takes over.
/// </summary>
public static class Rendering
{
    private const double SoftwareLimitPixels = 1920 * 1080;

    private static bool _hardware;

    /// <summary>
    /// Connecting to the composition engine blocks for a good while the first time in a
    /// process. Doing that on a spare thread lets it overlap with loading the interface.
    /// </summary>
    public static void Start()
    {
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        // Most of that time goes into Windows listing the graphics adapters, which WPF asks
        // for even when it draws in software. It is quick once somebody has asked before, and
        // this thread can ask without waiting for any part of WPF to load.
        WarmUp(() =>
        {
            if (Direct3DCreate9Ex(D3DSdkVersion, out IntPtr direct3D) < 0) return;
            WindowShown.Wait();
            Marshal.Release(direct3D);
        });

        WarmUp(() =>
        {
            using var source = new HwndSource(0, 0, 0, 0, 0, "NotepadX warm-up", IntPtr.Zero);
            source.RootVisual = new DrawingVisual();

            // The engine shuts down with its last user, and would have to start all over
            // again if the UI thread had not got as far as connecting to it yet.
            WindowShown.Wait();
        });

        // The same goes for the text engine and the font cache.
        WarmUp(() =>
        {
            foreach (string font in new[] { "Segoe UI", "Consolas", "Segoe MDL2 Assets" })
                _ = new FormattedText("NotepadX", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                                      new Typeface(font), 12, Brushes.Black, 1).Width;
        });
    }

    /// <summary>Called once the first window is up and the head start has served its purpose.</summary>
    public static void Started() => WindowShown.Set();

    private static readonly ManualResetEventSlim WindowShown = new();

    private const uint D3DSdkVersion = 32;

    [DllImport("d3d9.dll", ExactSpelling = true)]
    private static extern int Direct3DCreate9Ex(uint sdkVersion, out IntPtr direct3D);

    /// <summary>Must not touch the application's resources, which the UI thread is loading.</summary>
    private static void WarmUp(Action action)
    {
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception)
            {
                // Only a head start. If it is a real problem, the first window will say so.
            }
            Dispatcher.FromThread(Thread.CurrentThread)?.InvokeShutdown();
        })
        { IsBackground = true, Name = "Warm-up" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>
    /// Called when a window changes size. Never goes back to software: the driver is loaded
    /// by then, and switching at every resize would flicker.
    /// </summary>
    public static void Adapt(Window window)
    {
        if (_hardware) return;
        var dpi = VisualTreeHelper.GetDpi(window);
        if (!NeedsHardware(window.ActualWidth * dpi.DpiScaleX, window.ActualHeight * dpi.DpiScaleY)) return;

        _hardware = true;
        RenderOptions.ProcessRenderMode = RenderMode.Default;
    }

    /// <param name="width">In physical pixels, like <paramref name="height"/>.</param>
    public static bool NeedsHardware(double width, double height) => width * height > SoftwareLimitPixels;
}
