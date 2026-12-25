namespace NotepadX.Services;

public enum LinkKind
{
    /// <summary>Not followed: an unknown scheme, a network path, or nothing to resolve against.</summary>
    Blocked,
    /// <summary>A heading in the same document, <c>#like-this</c>.</summary>
    Anchor,
    /// <summary>http, https or mailto, handed to the default browser or mail client.</summary>
    Web,
    /// <summary>A file on this PC, opened in a NotepadX tab rather than executed.</summary>
    File
}

public readonly record struct LinkTarget(LinkKind Kind, string Value, string? Fragment = null);

/// <summary>
/// Decides what a link or image in a Markdown document may point at. A preview must not
/// become a way to run programs or reach the network: nothing here launches a local file,
/// remote images are never fetched, and \\server paths are refused outright because merely
/// opening one sends the Windows sign-in hash to that server.
/// </summary>
public static class MarkdownLinks
{
    private static readonly string[] ImageExtensions =
        [".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".tif", ".tiff"];

    public static LinkTarget Resolve(string url, string? baseDirectory)
    {
        url = url.Trim();
        if (url.Length == 0) return new LinkTarget(LinkKind.Blocked, url);

        if (url.StartsWith('#')) return new LinkTarget(LinkKind.Anchor, Decode(url[1..]));

        if (IsNetworkPath(url)) return new LinkTarget(LinkKind.Blocked, url);

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme is "http" or "https" or "mailto") return new LinkTarget(LinkKind.Web, uri.AbsoluteUri);
            if (!uri.IsFile || uri.IsUnc) return new LinkTarget(LinkKind.Blocked, url);

            // LocalPath is unescaped, so file:///%5C%5Cserver/share only shows its real shape here.
            string local = uri.LocalPath;
            if (IsNetworkPath(local) || local.Contains('\0')) return new LinkTarget(LinkKind.Blocked, url);

            string fragment = uri.Fragment.Length > 1 ? Decode(uri.Fragment[1..]) : "";
            return new LinkTarget(LinkKind.File, local, fragment.Length > 0 ? fragment : null);
        }

        if (baseDirectory is null) return new LinkTarget(LinkKind.Blocked, url);

        string path = url, anchor = "";
        int hash = url.IndexOf('#');
        if (hash >= 0) { path = url[..hash]; anchor = Decode(url[(hash + 1)..]); }
        int query = path.IndexOf('?');
        if (query >= 0) path = path[..query];
        if (path.Length == 0) return new LinkTarget(LinkKind.Anchor, anchor);

        path = Decode(path).Replace('/', Path.DirectorySeparatorChar);
        if (IsNetworkPath(path)) return new LinkTarget(LinkKind.Blocked, url);

        try
        {
            // A leading slash means the root of the folder the document sits in, as on GitHub.
            string full = Path.GetFullPath(Path.Combine(baseDirectory, path.TrimStart(Path.DirectorySeparatorChar)));
            return new LinkTarget(LinkKind.File, full, anchor.Length > 0 ? anchor : null);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new LinkTarget(LinkKind.Blocked, url);
        }
    }

    /// <summary>
    /// The local file an image may be loaded from, or null. Web images are deliberately
    /// never downloaded: the preview shows their description instead.
    /// </summary>
    public static string? ResolveImage(string source, string? baseDirectory)
    {
        var target = Resolve(source, baseDirectory);
        if (target.Kind != LinkKind.File) return null;

        string ext = Path.GetExtension(target.Value);
        if (!ImageExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) return null;
        return target.Value;
    }

    /// <summary>
    /// \\server\share, //server/share and \\?\UNC\ forms. A relative path under a document
    /// that was itself opened from a share still works, since it resolves against that folder.
    /// </summary>
    private static bool IsNetworkPath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) ||
        path.StartsWith("//", StringComparison.Ordinal) ||
        path.StartsWith(@"\/", StringComparison.Ordinal) ||
        path.StartsWith(@"/\", StringComparison.Ordinal);

    private static string Decode(string s)
    {
        try { return Uri.UnescapeDataString(s); }
        catch (UriFormatException) { return s; }
    }
}
