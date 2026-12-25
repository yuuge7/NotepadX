using System.Windows.Threading;

namespace NotepadX.Services;

/// <summary>
/// Starting up and opening or closing files leaves garbage behind. The runtime only cleans up
/// when it needs room, which in a text editor may be never, so it keeps tens of megabytes
/// that nothing uses. This gives them back to Windows once things have calmed down.
/// </summary>
public static class SpareMemory
{
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(3);
    private static DispatcherTimer? _timer;

    /// <summary>Call on the UI thread. Repeated calls put it off, so a burst is cleaned up after once.</summary>
    public static void ReleaseSoon()
    {
        if (_timer is null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = Pause };
            _timer.Tick += (_, _) =>
            {
                _timer.Stop();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            };
        }
        _timer.Stop();
        _timer.Start();
    }
}
