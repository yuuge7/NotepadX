namespace NotepadX.Tests;

public sealed class SessionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("npx-session-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void AWindowThatWasNeverShownCanStillBeSaved()
    {
        // Its position is NaN, which plain JSON cannot hold.
        var state = new SessionState { Windows = { new SessionWindow() } };
        Assert.True(double.IsNaN(SessionStore.Parse(SessionStore.Serialize(state))!.Windows[0].Left));
    }

    [Fact]
    public void TheDiskStampSurvivesARoundTrip()
    {
        var stamp = new DateTime(2026, 5, 4, 3, 2, 1, DateTimeKind.Utc).AddTicks(1234567);
        var state = new SessionState { Windows = { new SessionWindow { Tabs = { new SessionTab { DiskWriteTimeUtc = stamp, DiskLength = 42 } } } } };

        var tab = SessionStore.Parse(SessionStore.Serialize(state))!.Windows[0].Tabs[0];

        Assert.Equal(stamp, tab.DiskWriteTimeUtc);
        Assert.Equal(42, tab.DiskLength);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("""{"Windows":5}""")]
    public void ADamagedSessionIsRecognisedAsSuch(string json) => Assert.Null(SessionStore.Parse(json));

    [Fact]
    public void NullsInsideASessionDoNotStopIt()
    {
        var state = SessionStore.Parse("""{"Windows":[null,{"Tabs":null},{"Tabs":[null,{"Title":null,"LineEnding":99}]}]}""")!;

        Assert.Equal(2, state.Windows.Count);
        var tab = Assert.Single(state.Windows[1].Tabs);
        Assert.Equal("Untitled", tab.Title);
        Assert.Equal(LineEnding.Crlf, tab.LineEnding);
        Assert.Empty(SessionStore.Parse("""{"Windows":null}""")!.Windows);
    }

    [Fact]
    public void UnsavedTextNoTabRefersToIsBroughtBack()
    {
        Guid known = Guid.NewGuid(), lost = Guid.NewGuid();
        File.WriteAllText(Path.Combine(_dir, known.ToString("N") + ".txt"), "a");
        File.WriteAllText(Path.Combine(_dir, lost.ToString("N") + ".txt"), "b");
        File.WriteAllText(Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".txt"), "");
        File.WriteAllText(Path.Combine(_dir, "stray.txt"), "c");
        var state = new SessionState { Windows = { new SessionWindow { Tabs = { new SessionTab { Id = known, HasUnsavedBuffer = true } } } } };

        SessionStore.AdoptOrphanBuffers(state, _dir);
        Assert.Equal([known, lost], state.Windows[0].Tabs.Select(t => t.Id));
        Assert.True(state.Windows[0].Tabs[1].HasUnsavedBuffer);

        var fromNothing = new SessionState();
        SessionStore.AdoptOrphanBuffers(fromNothing, _dir);
        Assert.Equal(2, Assert.Single(fromNothing.Windows).Tabs.Count);
    }

    [Fact]
    public void StartingWithANewTabStillBringsBackUnsavedText()
    {
        var state = new SessionState
        {
            Windows =
            {
                new SessionWindow { Tabs = { new SessionTab { FilePath = @"C:\a.txt" } } },
                new SessionWindow { Tabs = { new SessionTab { FilePath = @"C:\b.txt" }, new SessionTab { Title = "keep", HasUnsavedBuffer = true } } }
            }
        };

        Assert.Equal("keep", Assert.Single(Assert.Single(SessionStore.OnlyUnsaved(state).Windows).Tabs).Title);
    }
}

public class SettingsTests
{
    [Fact]
    public void ValuesThatWouldBreakTheWindowAreRepaired()
    {
        var s = AppSettings.Parse("""{"FontFamily":null,"FontSize":0,"Zoom":1e9,"DefaultEncoding":"nonsense","FindHistory":[null,"a",""],"Theme":"Dark"}""");

        Assert.Equal("Consolas", s.FontFamily);
        Assert.Equal(11, s.FontSize);
        Assert.Equal(5, s.Zoom);
        Assert.Equal("UTF-8", s.DefaultEncoding);
        Assert.Equal(["a"], s.FindHistory);
        Assert.Equal(AppTheme.Dark, s.Theme);
    }

    [Fact]
    public void ResetCoversEveryPreference()
    {
        // Changes every simple property away from its default, so one added later and
        // forgotten in Reset fails here.
        string[] notPreferences = [nameof(AppSettings.LastUpdateCheckUtc), nameof(AppSettings.FindHistory)];
        var defaults = new AppSettings();
        var s = new AppSettings();
        var properties = typeof(AppSettings).GetProperties()
            .Where(p => p.CanWrite && p.GetMethod is { IsStatic: false } && !notPreferences.Contains(p.Name)).ToList();

        foreach (var p in properties)
        {
            object? other = p.GetValue(s) switch
            {
                bool b => !b,
                double d => d + 1,
                int i => i + 1,
                Enum e => Enum.GetValues(e.GetType()).Cast<object>().First(v => !v.Equals(e)),
                _ => "changed"
            };
            p.SetValue(s, other);
        }
        s.Reset();

        foreach (var p in properties) Assert.Equal((p.Name, p.GetValue(defaults)), (p.Name, p.GetValue(s)));
    }
}

public class StoredFormatTests
{
    // The serialisers are generated. What earlier versions wrote has to stay readable, and
    // what this one writes has to stay readable to them.

    [Fact]
    public void SettingsKeepTheirFormat()
    {
        string json = System.Text.Json.JsonSerializer.Serialize(
            new AppSettings { Theme = AppTheme.Dark, OpenFilesIn = OpenFilesIn.NewWindow, FindHistory = ["a"] }, SettingsJson.Default.AppSettings);

        Assert.Contains("\"Theme\": \"Dark\"", json);
        Assert.Contains("\"OpenFilesIn\": \"NewWindow\"", json);
        Assert.DoesNotContain("Current", json);

        var back = AppSettings.Parse(json);
        Assert.Equal(OpenFilesIn.NewWindow, back.OpenFilesIn);
        Assert.Equal(["a"], back.FindHistory);
    }

    [Fact]
    public void SessionsKeepTheirFormat()
    {
        const string written = """
            {"Windows":[{"Tabs":[{"Id":"0f8fad5b-d9cb-469f-a165-70867728950e","FilePath":null,"Title":"T","HasUnsavedBuffer":true,
            "EncodingName":"UTF-8","LineEnding":1,"CaretIndex":3,"ScrollOffset":1.5,"Preview":true}],"ActiveIndex":0,"Left":"NaN","Top":5,"Width":900,"Height":600,"Maximized":true}]}
            """;

        var window = Assert.Single(SessionStore.Parse(written)!.Windows);
        var tab = Assert.Single(window.Tabs);
        Assert.True(double.IsNaN(window.Left));
        Assert.True(window.Maximized);
        Assert.Equal((LineEnding.Lf, 3, 1.5, true), (tab.LineEnding, tab.CaretIndex, tab.ScrollOffset, tab.Preview));

        string json = SessionStore.Serialize(new SessionState { Windows = { window } });
        Assert.Contains("\"LineEnding\": 1", json);
        Assert.Contains("\"Left\": \"NaN\"", json);
    }

    [Theory]
    [InlineData(1040, 720, false)]
    [InlineData(1920, 1040, false)]
    [InlineData(2560, 1400, true)]
    [InlineData(3840, 2100, true)]
    public void OnlyLargeWindowsUseTheGraphicsCard(double width, double height, bool expected) =>
        Assert.Equal(expected, Rendering.NeedsHardware(width, height));
}

public class InstanceTests
{
    [Fact]
    public void ARequestSurvivesTheTrip()
    {
        var decoded = InstanceRequest.Decode(new InstanceRequest(true, [@"C:\a b.txt:42", @"C:\c.txt"]).Encode());

        Assert.True(decoded.NewWindow);
        Assert.Equal([@"C:\a b.txt:42", @"C:\c.txt"], decoded.Files);
        Assert.Empty(InstanceRequest.Decode(new InstanceRequest(false, []).Encode()).Files);
    }

    [Fact]
    public void AFileCalledFocusIsStillAFile()
    {
        string sent = CommandLine.ToAbsoluteArgument(CommandLine.ParseFile("focus:7"));
        Assert.Equal(Path.GetFullPath("focus") + ":7", sent);
        Assert.Single(InstanceRequest.Decode(new InstanceRequest(false, [sent]).Encode()).Files);
    }

    [Fact]
    public void ASecondInstanceHandsOverAndTakesOverOnceTheFirstIsLeaving()
    {
        string scope = Guid.NewGuid().ToString();
        var received = new List<InstanceRequest>();
        bool leaving = false;
        var ready = new System.Threading.ManualResetEventSlim();
        var stop = new System.Threading.ManualResetEventSlim();

        // Its own thread, because a mutex belongs to the thread that took it.
        var owner = new System.Threading.Thread(() =>
        {
            using var first = new SingleInstance(scope);
            Assert.True(first.IsFirstInstance);
            first.OnRequest = request =>
            {
                if (leaving) { stop.Set(); return System.Threading.Tasks.Task.FromResult(false); }
                received.Add(request);
                return System.Threading.Tasks.Task.FromResult(true);
            };
            first.StartServer();
            ready.Set();
            stop.Wait();
        });
        owner.Start();
        ready.Wait();

        bool wasFirst = true, sent = false, sentLate = true, tookOver = false;
        var other = new System.Threading.Thread(() =>
        {
            using var second = new SingleInstance(scope);
            wasFirst = second.IsFirstInstance;
            sent = second.HandOver(new InstanceRequest(false, [@"C:\x.txt"]));
            leaving = true;
            sentLate = second.HandOver(new InstanceRequest(false, [@"C:\y.txt"]));
            tookOver = second.IsFirstInstance;
        });
        other.Start();
        other.Join();
        owner.Join();

        Assert.False(wasFirst);
        Assert.True(sent);
        Assert.False(sentLate);   // not lost: the second process opens it itself
        Assert.True(tookOver);
        Assert.Equal([@"C:\x.txt"], Assert.Single(received).Files);
    }
}
