using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NotepadX.Interop;

namespace NotepadX.Tests;

public class UpdateMetadataTests
{
    private const string Hash = "b72b8a5121a31fc62376958b1760f138cec68014ed786cb94ec96f6f6a28ac76";

    private static string Release(string tag = "v1.8", string url = "https://github.com/yuuge7/NotepadX/releases/download/v1.8/NotepadX-v1.8-win-x64.exe", string? digest = "sha256:" + Hash) =>
        $$"""
        {"tag_name":"{{tag}}","html_url":"https://evil.example/","assets":[
          {"name":"NotepadX-v1.8-win-x64.exe","size":10,"browser_download_url":"{{url}}","digest":{{(digest is null ? "null" : $"\"{digest}\"")}}}]}
        """;

    [Theory]
    [InlineData("v1.8", 1, 8, 0)]
    [InlineData("v2.0", 2, 0, 0)]
    [InlineData("v1.10.3", 1, 10, 3)]
    public void ReleaseTagsAreUnderstood(string tag, int major, int minor, int build) =>
        Assert.Equal(new Version(major, minor, build), UpdateClient.ParseTag(tag));

    [Theory]
    [InlineData("1.8")]
    [InlineData("v1")]
    [InlineData("v1.8-beta")]
    [InlineData("v1.8/../..")]
    [InlineData("v99999999999.1")]
    [InlineData("")]
    [InlineData(null)]
    public void AnythingElseIsNotAVersion(string? tag) => Assert.Null(UpdateClient.ParseTag(tag));

    [Fact]
    public void TenIsNewerThanNineAndTheSameVersionIsNotNewer()
    {
        Assert.True(UpdateClient.IsNewer(new Version(1, 10, 0), new Version(1, 9, 0, 0)));
        Assert.False(UpdateClient.IsNewer(new Version(1, 8, 0), new Version(1, 8, 0, 0)));
        Assert.False(UpdateClient.IsNewer(new Version(1, 7, 0), new Version(1, 8, 0, 0)));
    }

    [Fact]
    public void AReleaseIsReadWithItsAssets()
    {
        var release = UpdateClient.ParseRelease(Release());

        Assert.Equal("1.8", release.DisplayVersion);
        Assert.Equal("https://github.com/yuuge7/NotepadX/releases/tag/v1.8", release.PageUrl);
        Assert.Equal(Hash.ToUpperInvariant(), Assert.Single(release.Assets).Sha256);
    }

    [Theory]
    [InlineData("http://github.com/yuuge7/NotepadX/releases/download/v1.8/a.exe")]
    [InlineData("https://github.com/someone/else/releases/download/v1.8/a.exe")]
    [InlineData("https://github.com/yuuge7/NotepadX/releases/download/../../../../evil/x/a.exe")]
    [InlineData("https://github.com.evil.example/yuuge7/NotepadX/releases/download/v1.8/a.exe")]
    [InlineData("file:///C:/a.exe")]
    public void AssetsFromAnywhereElseAreIgnored(string url) =>
        Assert.Empty(UpdateClient.ParseRelease(Release(url: url)).Assets);

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"tag_name":"v1.8"}""")]
    [InlineData("""{"tag_name":"nightly","assets":[]}""")]
    [InlineData("""{"tag_name":"v1.8","assets":[{"name":"a"}]}""")]
    public void AnUnexpectedAnswerIsReportedNotThrownRaw(string json) =>
        Assert.Throws<UpdateException>(() => UpdateClient.ParseRelease(json));

    [Fact]
    public void ChecksumsAreFoundByExactName()
    {
        string sums = $"{new string('A', 64)}  NotepadX-v1.8-win-arm64.exe\r\n{Hash}  NotepadX-v1.8-win-x64.exe\r\nshort  x.exe\r\n";

        Assert.Equal(Hash.ToUpperInvariant(), UpdateClient.FindChecksum(sums, "NotepadX-v1.8-win-x64.exe"));
        Assert.Null(UpdateClient.FindChecksum(sums, "x.exe"));
        Assert.Null(UpdateClient.FindChecksum(sums, "win-x64.exe"));
    }

    [Fact]
    public void TheAssetMatchesTheArchitectureAndTheWayItWasInstalled()
    {
        var release = UpdateClient.ParseRelease(Release());

        Assert.Equal("NotepadX-v1.8-win-x64.exe", UpdateClient.AssetName(release, Architecture.X64, msi: false));
        Assert.Equal("NotepadX-v1.8-win-x64.msi", UpdateClient.AssetName(release, Architecture.X64, msi: true));
        Assert.Equal("NotepadX-v1.8-win-arm64.exe", UpdateClient.AssetName(release, Architecture.Arm64, msi: false));
        Assert.Null(UpdateClient.AssetName(release, Architecture.X86, msi: false));
    }

    [Fact]
    public void ChecksHappenOnceADayAndOnlyWhenAllowed()
    {
        var now = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);

        Assert.True(UpdateManager.IsDue(new AppSettings(), now));
        Assert.False(UpdateManager.IsDue(new AppSettings { CheckForUpdates = false }, now));
        Assert.False(UpdateManager.IsDue(new AppSettings { LastUpdateCheckUtc = now.AddHours(-23) }, now));
        Assert.True(UpdateManager.IsDue(new AppSettings { LastUpdateCheckUtc = now.AddHours(-25) }, now));
        Assert.True(UpdateManager.IsDue(new AppSettings { LastUpdateCheckUtc = now.AddYears(1) }, now));
    }
}

public sealed class UpdateDownloadTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("npx-update-").FullName;
    private static readonly byte[] Payload = Encoding.ASCII.GetBytes("the new version");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Destination => Path.Combine(_dir, "download.exe");

    private sealed class FakeServer(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private static ReleaseInfo Release(string? sha, long size, bool sums = false)
    {
        const string root = "https://github.com/yuuge7/NotepadX/releases/download/v1.8/";
        var assets = new List<ReleaseAsset> { new("app.exe", new Uri(root + "app.exe"), size, sha) };
        if (sums) assets.Add(new("SHA256SUMS.txt", new Uri(root + "SHA256SUMS.txt"), 100, null));
        return new ReleaseInfo(new Version(1, 8, 0), "v1.8", assets);
    }

    private async Task Download(ReleaseInfo release, byte[] body, string sums = "")
    {
        using var client = new UpdateClient(new FakeServer(r =>
            Ok(r.RequestUri!.AbsolutePath.EndsWith(".txt") ? Encoding.ASCII.GetBytes(sums) : body)));
        await client.DownloadAsync(release, release.Assets[0], Destination, null, CancellationToken.None);
    }

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    [Fact]
    public async Task AMatchingDownloadIsKept()
    {
        await Download(Release(Sha(Payload), Payload.Length), Payload);
        Assert.Equal(Payload, File.ReadAllBytes(Destination));
    }

    [Fact]
    public async Task TheChecksumListIsUsedWhenTheApiGivesNoDigest()
    {
        await Download(Release(null, Payload.Length, sums: true), Payload, $"{Sha(Payload)}  app.exe");
        Assert.True(File.Exists(Destination));
    }

    [Fact]
    public async Task ADownloadWithoutAnyChecksumIsRefused()
    {
        await Assert.ThrowsAsync<UpdateException>(() => Download(Release(null, Payload.Length), Payload));
        Assert.False(File.Exists(Destination));
    }

    [Theory]
    [InlineData("the bad version")]          // same length, other content
    [InlineData("the new")]                  // cut short
    [InlineData("the new version and more")] // longer than announced
    public async Task AnythingElseIsRefusedAndRemoved(string body)
    {
        await Assert.ThrowsAsync<UpdateException>(() =>
            Download(Release(Sha(Payload), Payload.Length), Encoding.ASCII.GetBytes(body)));
        Assert.False(File.Exists(Destination));
    }

    [Fact]
    public async Task AServerErrorIsReportedAsOne()
    {
        using var client = new UpdateClient(new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)));
        var ex = await Assert.ThrowsAsync<UpdateException>(() => client.GetLatestAsync(CancellationToken.None));
        Assert.Contains("403", ex.Message);
    }

    [Fact]
    public async Task TheRequestSaysNothingAboutTheUser()
    {
        var server = new FakeServer(_ => Ok("""{"tag_name":"v1.8","assets":[]}"""u8.ToArray()));
        using var client = new UpdateClient(server);
        await client.GetLatestAsync(CancellationToken.None);

        var request = Assert.Single(server.Requests);
        Assert.Equal("https://api.github.com/repos/yuuge7/NotepadX/releases/latest", request.RequestUri!.AbsoluteUri);
        Assert.Equal("NotepadX", request.Headers.UserAgent.ToString());
        Assert.Equal(["Accept", "User-Agent"], request.Headers.Select(h => h.Key).Order());
    }
}

public sealed class UpdateInstallTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("npx-install-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Make(string name, string content)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void TheNewVersionTakesTheOldOnesPlace()
    {
        string source = Make("app.exe.update.exe", "new"), target = Make("app.exe", "old");

        UpdateInstaller.Replace(source, target);

        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal(2, Directory.GetFiles(_dir).Length);   // nothing else left lying around
    }

    [Fact]
    public void TheOldVersionSurvivesWhenItCannotBeReplaced()
    {
        string source = Make("app.exe.update.exe", "new"), target = Make("app.exe", "old");

        using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => UpdateInstaller.Replace(source, target));

        Assert.Equal("old", File.ReadAllText(target));
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
    }

    [Fact]
    public void AProgramIsNotReplacedWhileItRuns()
    {
        // Renaming it would work, and would pull the file out from under the running process.
        string source = Make("app.exe.update.exe", "new"), target = Path.Combine(_dir, "app.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), target);
        using var running = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target, "-n 60 127.0.0.1")
            { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            Assert.ThrowsAny<IOException>(() => UpdateInstaller.Replace(source, target));
            Assert.Equal(2, Directory.GetFiles(_dir).Length);
        }
        finally
        {
            running.Kill();
            running.WaitForExit();
        }
        UpdateInstaller.Replace(source, target);
        Assert.Equal("new", File.ReadAllText(target));
    }

    [Fact]
    public void LeftoversAreClearedAndNothingElseIs()
    {
        string target = Make("app.exe", "current"), notes = Make("notes.txt", "mine");
        Make("app.exe.update.exe", "");
        Make("app.exe.incoming", "");
        Make("app.exe.1a2b3c4d.replaced", "");
        string updates = Directory.CreateDirectory(Path.Combine(_dir, "updates")).FullName;
        File.WriteAllText(Path.Combine(updates, "NotepadX-update.msi"), "");

        Assert.True(UpdateInstaller.CleanUp(target, updates));

        Assert.Equal([target, notes], Directory.GetFileSystemEntries(_dir).Order());
    }

    [Fact]
    public void FinishingOnlyEverTouchesTheFileItWasStagedFor()
    {
        string victim = Make("victim.exe", "untouched");
        UpdateInstaller.Finish(["--finish-update", victim, "0"]);
        Assert.Equal("untouched", File.ReadAllText(victim));
    }

    [Fact]
    public void TheInstallerCommandKeepsPathsOutOfTheCommandLine()
    {
        var start = UpdateInstaller.MsiCommand(@"C:\a & calc\u.msi", @"C:\b & calc\NotepadX.exe");

        Assert.DoesNotContain("calc", start.Arguments);
        Assert.Equal(@"C:\a & calc\u.msi", start.Environment["NOTEPADX_UPDATE_MSI"]);
    }

    [Fact]
    public void ASignedAppOnlyAcceptsItsOwnPublisher()
    {
        // The test host stands in for "signed by somebody else"; this assembly for "unsigned".
        string signed = Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "System.Private.CoreLib.dll");
        string unsigned = typeof(UpdateInstallTests).Assembly.Location;

        Assert.True(Authenticode.IsSamePublisher(signed, signed));
        Assert.False(Authenticode.IsSamePublisher(unsigned, signed));
        Assert.True(Authenticode.IsSamePublisher(signed, unsigned));

        byte[] tampered = File.ReadAllBytes(signed);
        tampered[tampered.Length / 2] ^= 1;
        string copy = Path.Combine(_dir, "tampered.dll");
        File.WriteAllBytes(copy, tampered);
        Assert.False(Authenticode.IsSamePublisher(copy, signed));
    }
}
