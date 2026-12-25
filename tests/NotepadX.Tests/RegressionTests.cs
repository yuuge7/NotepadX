using System.Diagnostics;
using System.Threading;
using System.Windows.Media;
using NotepadX.Controls;
using NotepadX.Models;

namespace NotepadX.Tests;

/// <summary>Each of these failed, or took the process down, before it was fixed.</summary>
public sealed class FileRegressionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("npx-file-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void AFileAnotherProgramIsWritingCanBeOpened()
    {
        string path = Path.Combine(_dir, "live.log");
        using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        writer.Write("line"u8);
        writer.Flush();

        Assert.Equal("line", TextFileIo.Load(path).Text);
    }

    [Fact]
    public void SavingLeavesOnlyTheFileAndWorksForVeryLongNames()
    {
        string path = Path.Combine(_dir, new string('n', 251) + ".txt");
        if (path.Length > 32000) return;

        TextFileIo.Save(path, "one, and longer", TextFileIo.Utf8, LineEnding.Lf);
        TextFileIo.Save(path, "two", TextFileIo.Utf8, LineEnding.Lf);

        Assert.Equal("two", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public void SavingThroughASymbolicLinkKeepsTheLink()
    {
        string target = Path.Combine(_dir, "target.txt"), link = Path.Combine(_dir, "link.txt");
        File.WriteAllText(target, "old");
        try { File.CreateSymbolicLink(link, target); }
        catch (IOException) { return; }   // needs Developer Mode or administrator rights

        TextFileIo.Save(link, "new", TextFileIo.Utf8, LineEnding.Lf);

        Assert.Equal("new", File.ReadAllText(target));
        Assert.NotNull(new FileInfo(link).LinkTarget);
    }

    [Fact]
    public void AReadOnlyFileIsNotOverwritten()
    {
        string path = Path.Combine(_dir, "ro.txt");
        File.WriteAllText(path, "keep");
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => TextFileIo.Save(path, "x", TextFileIo.Utf8, LineEnding.Lf));
            Assert.Equal("keep", File.ReadAllText(path));
            Assert.Single(Directory.GetFiles(_dir));
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }

    [Fact]
    public void AnEditMadeWhileTheAppWasClosedIsNoticed() => Sta.Run(() =>
    {
        string path = Path.Combine(_dir, "a.txt");
        File.WriteAllText(path, "as it was");
        var before = new FileInfo(path);
        var (time, length) = (before.LastWriteTimeUtc, before.Length);
        File.WriteAllText(path, "changed by someone else");

        var tab = new DocumentTab { FilePath = path };
        tab.RestoreSyncPoint(time, length);

        Assert.True(tab.HasChangedOnDisk());
        tab.MarkSynchronized();
        Assert.False(tab.HasChangedOnDisk());
    });

    [Fact]
    public void AFileThatAppearsWhereANewOneWasGoingToBeIsNoticed() => Sta.Run(() =>
    {
        var tab = new DocumentTab { FilePath = Path.Combine(_dir, "new.txt") };
        Assert.False(tab.HasChangedOnDisk());
        File.WriteAllText(tab.FilePath!, "not ours");
        Assert.True(tab.HasChangedOnDisk());
    });

    [Fact]
    public void ARestoredTabReadsItsFileWhenItIsFirstLookedAt() => Sta.Run(() =>
    {
        string path = Path.Combine(_dir, "later.txt");
        File.WriteAllText(path, "old");
        var tab = new DocumentTab { FilePath = path };
        tab.MarkSynchronized();
        int loads = 0;
        tab.LoadWhenNeeded(7, () =>
        {
            loads++;
            tab.SetTextSilently(TextFileIo.Load(path).Text);
            tab.MarkSynchronized();
        });

        // Saving the session and coming back to the window must not load it.
        tab.ApplyOptions(new AppSettings(), 1);
        Assert.Equal(7, tab.CaretIndex);
        File.WriteAllText(path, "changed meanwhile");
        Assert.False(tab.HasChangedOnDisk());
        Assert.False(tab.IsLoaded);
        Assert.Equal(0, loads);

        Assert.Equal("changed meanwhile", tab.Editor.Text);
        Assert.Equal(7, tab.Editor.CaretIndex);
        Assert.Equal(1, loads);
        Assert.True(tab.IsLoaded);
        Assert.False(tab.IsDirty);

        File.WriteAllText(path, "and again, by another program");
        Assert.True(tab.HasChangedOnDisk());
    });

    [Fact]
    public void ATabThatCannotBeReadNeverPassesForAnEmptyOne() => Sta.Run(() =>
    {
        string path = Path.Combine(_dir, "gone.txt");
        var tab = new DocumentTab { FilePath = path };
        tab.LoadWhenNeeded(3, () => tab.SetTextSilently(TextFileIo.Load(path).Text));

        Assert.ThrowsAny<IOException>(() => tab.Editor);
        Assert.ThrowsAny<IOException>(() => tab.Editor);
        Assert.False(tab.IsLoaded);
        Assert.Equal(3, tab.CaretIndex);

        File.WriteAllText(path, "back");   // and the caret does not end up outside the text
        Assert.Equal("back", tab.Editor.Text);
        Assert.Equal(3, tab.Editor.CaretIndex);
    });

    [Fact]
    public void AFileInUseIsReadableUnlessItIsLocked()
    {
        string path = Path.Combine(_dir, "log.txt");
        Assert.False(TextFileIo.IsReadable(path));

        using (var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            writer.Write("so far"u8);
            writer.Flush();
            Assert.True(TextFileIo.IsReadable(path));
            Assert.Equal("so far", TextFileIo.Load(path).Text);
        }

        using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.False(TextFileIo.IsReadable(path));
    }

    [Fact]
    public void EnterInsertsTheSameLineBreakTheRestOfTheTextHas() => Sta.Run(() =>
    {
        var editor = new DocumentTab().Editor;
        editor.Text = "foobar";
        editor.CaretIndex = 3;

        DocumentTab.InsertLineBreak(editor, "  ");

        Assert.Equal("foo\n  bar", editor.Text);
        Assert.Equal(6, editor.CaretIndex);
    });

    [Theory]
    [InlineData("bad.png", new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 })]
    [InlineData("bad.ico", new byte[] { 0, 0, 1, 0, 1, 0, 255, 255 })]
    [InlineData("empty.gif", new byte[0])]
    public void ADamagedImageShowsItsDescription(string name, byte[] content) => Sta.Run(() =>
    {
        File.WriteAllBytes(Path.Combine(_dir, name), content);
        MarkdownDocumentBuilder.Build(Markdown.Parse($"![alt]({name})"), _dir, _ => Brushes.Black, null);
    });
}

public class TextRegressionTests
{
    [Fact]
    public void LinesThatOnlyLookAlikeAreNotDuplicates()
    {
        const string text = "ab\na\u200Db\na\u00ADb\ncaf\u00E9\ncafe\u0301";
        Assert.Equal(text, TextTools.RemoveDuplicateLines(text));
    }

    [Theory]
    [InlineData("don\u2019t stop", "Don\u2019t Stop")]
    [InlineData("the 1st and 3rd", "The 1st And 3rd")]
    [InlineData("re\u0301sume\u0301 file", "Re\u0301sume\u0301 File")]
    public void TitleCaseKnowsWhatBelongsToAWord(string input, string expected) =>
        Assert.Equal(expected, TextTools.ToTitleCase(input));
}

public class MarkdownRegressionTests
{
    private static string Repeat(string s, int n) => string.Concat(Enumerable.Repeat(s, n));

    public static TheoryData<string> Hostile => new()
    {
        new string('*', 50_000) + "a" + new string('*', 50_000),   // overflowed the stack: no exception, just gone
        Repeat("*a _b ", 50_000) + Repeat("c_ d* ", 50_000),       // the same, by nesting
        new string('&', 200_000),                                   // scanned to the end once per character
        Repeat("a* ", 50_000),
        Repeat("*a* ", 50_000),
        Repeat("[a](", 50_000),
        new string('[', 30_000) + "a" + new string(']', 30_000),
        "http://a.b/" + new string(')', 100_000)
    };

    [Theory]
    [MemberData(nameof(Hostile))]
    public void AHostileDocumentNeitherCrashesNorHangs(string text)
    {
        var watch = Stopwatch.StartNew();
        foreach (var block in Markdown.Parse(text))
            if (block is MdParagraph p) Markdown.PlainText(p.Content);

        // Generous on purpose: these take well under a second, and took minutes or forever.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"took {watch.Elapsed}");
    }

    [Fact]
    public void AnInnerPairDoesNotHideAnOuterOpener()
    {
        var p = Assert.IsType<MdParagraph>(Assert.Single(Markdown.Parse("a* *b _c_ d* *e*")));
        Assert.Equal("a* b c d e", Markdown.PlainText(p.Content));
    }

    [Theory]
    [InlineData("file:///%5C%5Cserver/share/a.png")]
    [InlineData("file:///%2F%2Fserver/share/a.png")]
    [InlineData("file:///%5C%5C%3F%5CUNC%5Cserver%5Cshare%5Ca.png")]
    [InlineData("file:///C:/a%00.png")]
    public void AnEncodedNetworkPathIsStillANetworkPath(string url)
    {
        Assert.Equal(LinkKind.Blocked, MarkdownLinks.Resolve(url, @"C:\docs").Kind);
        Assert.Null(MarkdownLinks.ResolveImage(url, @"C:\docs"));
    }
}

/// <summary>WPF controls insist on a single-threaded apartment, which xUnit threads are not.</summary>
internal static class Sta
{
    public static void Run(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
