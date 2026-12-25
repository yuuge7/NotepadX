using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NotepadX.Services;

public sealed record ReleaseAsset(string Name, Uri Url, long Size, string? Sha256);

public sealed record ReleaseInfo(Version Version, string Tag, IReadOnlyList<ReleaseAsset> Assets)
{
    /// <summary>"1.8", or "1.8.1" when there is a third part worth showing.</summary>
    public string DisplayVersion => UpdateClient.Display(Version);

    /// <summary>Built from the tag rather than taken from the response.</summary>
    public string PageUrl => UpdateClient.RepositoryUrl + "/releases/tag/" + Tag;

    public ReleaseAsset? Find(string name) =>
        Assets.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Something about a release or a download is not as it should be. The message is shown to the user.</summary>
public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Talks to the project's GitHub releases, and to nothing else. This is the only network
/// code in the app. A request carries no identifier, no version and no settings: GitHub
/// sees what it would see if the releases page were opened in a browser.
/// </summary>
public sealed partial class UpdateClient : IDisposable
{
    public const string RepositoryUrl = "https://github.com/yuuge7/NotepadX";
    private const string LatestReleaseApi = "https://api.github.com/repos/yuuge7/NotepadX/releases/latest";
    private const string DownloadPrefix = RepositoryUrl + "/releases/download/";
    private const string ChecksumFile = "SHA256SUMS.txt";

    private const int MaxMetadataBytes = 2 * 1024 * 1024;
    private const long MaxDownloadBytes = 500L * 1024 * 1024;
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;

    /// <param name="handler">Replaces the network in tests.</param>
    public UpdateClient(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler()) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("NotepadX", null));   // GitHub refuses requests without one
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json, */*;q=0.5");
    }

    public void Dispose() => _http.Dispose();

    // ------------------------------------------------------------------------ versions

    [GeneratedRegex(@"^v(\d{1,5})\.(\d{1,5})(?:\.(\d{1,5}))?$", RegexOptions.CultureInvariant)]
    private static partial Regex TagRegex();

    public static Version? ParseTag(string? tag)
    {
        var m = TagRegex().Match(tag ?? "");
        return m.Success
            ? new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value),
                          m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0)
            : null;
    }

    public static string Display(Version v) => v.Build > 0 ? v.ToString(3) : v.ToString(2);

    /// <summary>Compares the first three parts only: a file version has a fourth, a tag does not.</summary>
    public static bool IsNewer(Version candidate, Version current) => Trim(candidate) > Trim(current);

    public static Version Trim(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    // ------------------------------------------------------------------------ release metadata

    public async Task<ReleaseInfo> GetLatestAsync(CancellationToken token)
    {
        string json = await GetTextAsync(new Uri(LatestReleaseApi), token).ConfigureAwait(false);
        return ParseRelease(json);
    }

    public static ReleaseInfo ParseRelease(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string? tag = root.GetProperty("tag_name").GetString();
            if (ParseTag(tag) is not { } version) throw new UpdateException("The latest release has a version NotepadX does not understand.");

            var assets = new List<ReleaseAsset>();
            foreach (var a in root.GetProperty("assets").EnumerateArray())
            {
                string? name = a.GetProperty("name").GetString();
                string? url = a.GetProperty("browser_download_url").GetString();

                // Only files attached to this project's releases, over https.
                if (string.IsNullOrEmpty(name) || url is null ||
                    !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    !uri.AbsoluteUri.StartsWith(DownloadPrefix, StringComparison.OrdinalIgnoreCase)) continue;

                string? digest = a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                assets.Add(new ReleaseAsset(name, uri, a.GetProperty("size").GetInt64(), ParseDigest(digest)));
            }
            return new ReleaseInfo(version, tag!, assets);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new UpdateException("GitHub sent an answer NotepadX does not understand.", ex);
        }
    }

    private static string? ParseDigest(string? digest)
    {
        const string prefix = "sha256:";
        if (digest is null || !digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        string hex = digest[prefix.Length..];
        return IsSha256(hex) ? hex.ToUpperInvariant() : null;
    }

    private static bool IsSha256(string hex) => hex.Length == 64 && hex.All(char.IsAsciiHexDigit);

    /// <summary>Finds a file in the "HASH  name" list every release carries.</summary>
    public static string? FindChecksum(string sums, string fileName)
    {
        foreach (var line in sums.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && IsSha256(parts[0]) &&
                string.Equals(parts[1].TrimStart('*'), fileName, StringComparison.OrdinalIgnoreCase))
                return parts[0].ToUpperInvariant();
        }
        return null;
    }

    /// <summary>The name the release workflow gives the file for this kind of install, or null when none is published.</summary>
    public static string? AssetName(ReleaseInfo release, Architecture architecture, bool msi)
    {
        string? arch = architecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null
        };
        return arch is null ? null : $"NotepadX-{release.Tag}-win-{arch}.{(msi ? "msi" : "exe")}";
    }

    // ------------------------------------------------------------------------ download

    /// <summary>
    /// Downloads an asset and checks it against its published SHA-256. The file is removed
    /// again unless every byte is accounted for.
    /// </summary>
    /// <param name="progress">Receives the fraction done, from 0 to 1.</param>
    public async Task DownloadAsync(ReleaseInfo release, ReleaseAsset asset, string destination,
        IProgress<double>? progress, CancellationToken token)
    {
        if (asset.Size is <= 0 or > MaxDownloadBytes) throw new UpdateException("The download has an implausible size.");

        string? expected = asset.Sha256;
        if (expected is null && release.Find(ChecksumFile) is { } sums)
            expected = FindChecksum(await GetTextAsync(sums.Url, token).ConfigureAwait(false), asset.Name);
        if (expected is null) throw new UpdateException("The release does not publish a checksum for this download.");

        bool done = false;
        try
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
            stall.CancelAfter(StallTimeout);

            using var response = await _http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
            EnsureSuccess(response);

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;

            var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            await using (file.ConfigureAwait(false))
            {
                var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                await using (source.ConfigureAwait(false))
                {
                    var buffer = new byte[1 << 16];
                    int lastPercent = -1;
                    while (true)
                    {
                        stall.CancelAfter(StallTimeout);   // counts from the last byte, not from the start
                        int read;
                        try { read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false); }
                        catch (IOException ex) { throw new UpdateException("The connection was interrupted.", ex); }
                        if (read == 0) break;

                        total += read;
                        if (total > asset.Size) throw new UpdateException("The download is larger than announced.");

                        hash.AppendData(buffer, 0, read);
                        await file.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);

                        int percent = (int)(total * 100 / asset.Size);
                        if (percent != lastPercent) { lastPercent = percent; progress?.Report((double)total / asset.Size); }
                    }
                }
                await file.FlushAsync(token).ConfigureAwait(false);
            }

            if (total != asset.Size) throw new UpdateException("The download was cut short.");
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("The download does not match its published checksum.");
            done = true;
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new UpdateException("The connection stopped responding.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new UpdateException("GitHub could not be reached.", ex);
        }
        finally
        {
            if (!done)
            {
                try { File.Delete(destination); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private async Task<string> GetTextAsync(Uri url, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(MetadataTimeout);
        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            EnsureSuccess(response);

            var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using var text = new MemoryStream();
                var buffer = new byte[1 << 14];
                int read;
                while ((read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (text.Length + read > MaxMetadataBytes) throw new UpdateException("GitHub sent far more than expected.");
                    text.Write(buffer, 0, read);
                }
                return System.Text.Encoding.UTF8.GetString(text.GetBuffer(), 0, (int)text.Length);
            }
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            throw new UpdateException("GitHub did not answer in time.", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new UpdateException("GitHub could not be reached.", ex);
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new UpdateException($"GitHub answered with an error ({(int)response.StatusCode}). Try again later.");
    }
}
