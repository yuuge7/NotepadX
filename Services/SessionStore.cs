using System.Text.Json;
using System.Text.Json.Serialization;

namespace NotepadX.Services;

public sealed class SessionTab
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? FilePath { get; set; }
    public string Title { get; set; } = "Untitled";
    public bool HasUnsavedBuffer { get; set; }
    public string EncodingName { get; set; } = "UTF-8";
    public LineEnding LineEnding { get; set; } = LineEnding.Crlf;
    public int CaretIndex { get; set; }
    public double ScrollOffset { get; set; }
    public bool Preview { get; set; }

    /// <summary>
    /// The version of the file the unsaved text was based on, so an edit made by another
    /// program while NotepadX was closed is still noticed. Null in sessions from older builds.
    /// </summary>
    public DateTime? DiskWriteTimeUtc { get; set; }
    public long? DiskLength { get; set; }
}

public sealed class SessionWindow
{
    public List<SessionTab> Tabs { get; set; } = new();
    public int ActiveIndex { get; set; }
    public double Left { get; set; } = double.NaN;
    public double Top { get; set; } = double.NaN;
    public double Width { get; set; } = 1000;
    public double Height { get; set; } = 700;
    public bool Maximized { get; set; }
}

public sealed class SessionState
{
    public List<SessionWindow> Windows { get; set; } = new();
}

/// <summary>
/// Persists open tabs and their unsaved text so closing the app never loses work.
/// Buffers are plain UTF-8 files on this machine only.
/// </summary>
public static class SessionStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        // A window that was never shown has no position, and NaN is not valid plain JSON.
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };
    private static readonly object Gate = new();

    public static SessionState Load()
    {
        SessionState? state = null;
        bool exists = false;
        try
        {
            exists = File.Exists(AppPaths.SessionFile);
            if (exists) state = Parse(File.ReadAllText(AppPaths.SessionFile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        if (exists && state is null)
        {
            // Keep the evidence; the unsaved text itself is recovered from the buffers below.
            try { File.Copy(AppPaths.SessionFile, AppPaths.SessionFile + ".bad", overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        state ??= new SessionState();
        AdoptOrphanBuffers(state, AppPaths.BufferDir);
        return state;
    }

    public static string Serialize(SessionState state) => JsonSerializer.Serialize(state, Options);

    /// <summary>Null when the text is not a session at all. Anything merely odd in it is repaired.</summary>
    public static SessionState? Parse(string json)
    {
        SessionState? state;
        try { state = JsonSerializer.Deserialize<SessionState>(json, Options); }
        catch (JsonException) { return null; }
        if (state is null) return null;

        // The file can be hand-edited or half-synced; explicit nulls must not stop startup.
        state.Windows = (state.Windows ?? []).Where(w => w is not null).ToList();
        foreach (var window in state.Windows)
        {
            window.Tabs = (window.Tabs ?? []).Where(t => t is not null).ToList();
            foreach (var tab in window.Tabs)
            {
                tab.Title = string.IsNullOrEmpty(tab.Title) ? "Untitled" : tab.Title;
                if (string.IsNullOrWhiteSpace(tab.FilePath)) tab.FilePath = null;
                if (!Enum.IsDefined(tab.LineEnding)) tab.LineEnding = LineEnding.Crlf;
                if (!double.IsFinite(tab.ScrollOffset)) tab.ScrollOffset = 0;
            }
        }
        return state;
    }

    /// <summary>
    /// Unsaved text no tab refers to is what is left after a crash between writing the text
    /// and writing the session, or after the session file itself was damaged. It is the only
    /// copy, so it comes back as untitled tabs instead of being swept away.
    /// </summary>
    public static void AdoptOrphanBuffers(SessionState state, string bufferDir)
    {
        try
        {
            var known = state.Windows.SelectMany(w => w.Tabs).Select(t => t.Id).ToHashSet();
            var orphans = new DirectoryInfo(bufferDir).EnumerateFiles("*.txt")
                .OrderBy(f => f.LastWriteTimeUtc)
                .Where(f => f.Length > 0)
                .Select(f => Guid.TryParseExact(Path.GetFileNameWithoutExtension(f.Name), "N", out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty && !known.Contains(id))
                .ToList();
            if (orphans.Count == 0) return;

            if (state.Windows.Count == 0) state.Windows.Add(new SessionWindow());
            foreach (var id in orphans)
                state.Windows[0].Tabs.Add(new SessionTab { Id = id, Title = "Recovered", HasUnsavedBuffer = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// What to bring back when the user asked to start with a new tab. A normal close leaves
    /// no unsaved text behind in that mode, so any there is survived a crash or a power cut.
    /// </summary>
    public static SessionState OnlyUnsaved(SessionState state) => new()
    {
        Windows = state.Windows
            .Select(w => new SessionWindow
            {
                Tabs = w.Tabs.Where(t => t.HasUnsavedBuffer).ToList(),
                Left = w.Left, Top = w.Top, Width = w.Width, Height = w.Height, Maximized = w.Maximized
            })
            .Where(w => w.Tabs.Count > 0)
            .ToList()
    };

    /// <summary>False when the session could not be written.</summary>
    public static bool Save(SessionState state)
    {
        lock (Gate)
        {
            try
            {
                AtomicFile.WriteAllText(AppPaths.SessionFile, Serialize(state));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>False when the text could not be written.</summary>
    public static bool WriteBuffer(Guid id, string text)
    {
        try
        {
            AtomicFile.WriteAllText(AppPaths.BufferFor(id), text);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public static string? ReadBuffer(Guid id)
    {
        try
        {
            var p = AppPaths.BufferFor(id);
            return File.Exists(p) ? File.ReadAllText(p, System.Text.Encoding.UTF8) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static void DeleteBuffer(Guid id)
    {
        try
        {
            var p = AppPaths.BufferFor(id);
            if (File.Exists(p)) File.Delete(p);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Removes buffer files that no live session tab refers to.</summary>
    public static void PruneOrphanBuffers(SessionState state)
    {
        try
        {
            var live = state.Windows.SelectMany(w => w.Tabs).Select(t => t.Id.ToString("N")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(AppPaths.BufferDir, "*.txt"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!live.Contains(name))
                {
                    try { File.Delete(file); } catch (IOException) { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
