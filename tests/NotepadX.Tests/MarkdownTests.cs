namespace NotepadX.Tests;

public class MarkdownBlockTests
{
    private static T Single<T>(string markdown) where T : MdBlock =>
        Assert.IsType<T>(Assert.Single(Markdown.Parse(markdown)));

    private static string Text(IEnumerable<MdInline> inlines) => Markdown.PlainText(inlines);

    [Fact]
    public void ReadsAtxHeadingsAndDropsTheClosingHashes()
    {
        var h = Single<MdHeading>("## Install ##");
        Assert.Equal(2, h.Level);
        Assert.Equal("Install", Text(h.Content));
    }

    [Fact]
    public void AHashWithoutASpaceIsNotAHeading()
    {
        Assert.IsType<MdParagraph>(Assert.Single(Markdown.Parse("#hashtag")));
    }

    [Fact]
    public void ReadsSetextHeadings()
    {
        var blocks = Markdown.Parse("Title\n=====\n\nSub\n---");
        Assert.Equal(1, Assert.IsType<MdHeading>(blocks[0]).Level);
        Assert.Equal(2, Assert.IsType<MdHeading>(blocks[1]).Level);
    }

    [Fact]
    public void JoinsWrappedLinesIntoOneParagraph()
    {
        var blocks = Markdown.Parse("one\ntwo\n\nthree");
        Assert.Equal(2, blocks.Count);
        Assert.Equal("one two", Text(Assert.IsType<MdParagraph>(blocks[0]).Content));
    }

    [Fact]
    public void KeepsFencedCodeVerbatimWithItsLanguage()
    {
        var code = Single<MdCodeBlock>("```csharp\nvar x = *not emphasis*;\n\n  indented\n```");
        Assert.Equal("csharp", code.Language);
        Assert.Equal("var x = *not emphasis*;\n\n  indented", code.Code);
    }

    [Fact]
    public void AnUnclosedFenceRunsToTheEnd()
    {
        Assert.Equal("a\nb", Single<MdCodeBlock>("~~~\na\nb").Code);
    }

    [Fact]
    public void ReadsIndentedCode()
    {
        Assert.Equal("line 1\n  line 2", Single<MdCodeBlock>("    line 1\n      line 2").Code);
    }

    [Theory]
    [InlineData("---")]
    [InlineData("***")]
    [InlineData("_ _ _")]
    public void ReadsThematicBreaks(string line)
    {
        Single<MdRule>(line);
    }

    [Fact]
    public void ReadsBulletListsAsTightWhenNothingSeparatesTheItems()
    {
        var list = Single<MdList>("- one\n- two\n- three");
        Assert.False(list.Ordered);
        Assert.True(list.Tight);
        Assert.Equal(3, list.Items.Count);
    }

    [Fact]
    public void BlankLinesBetweenItemsMakeTheListLoose()
    {
        Assert.False(Single<MdList>("- one\n\n- two").Tight);
    }

    [Fact]
    public void KeepsTheStartNumberOfAnOrderedList()
    {
        var list = Single<MdList>("3. three\n4. four");
        Assert.True(list.Ordered);
        Assert.Equal(3, list.Start);
    }

    [Fact]
    public void NestsListsByIndentation()
    {
        var outer = Single<MdList>("- parent\n  - child\n  - child 2\n- sibling");
        Assert.Equal(2, outer.Items.Count);
        var inner = Assert.IsType<MdList>(outer.Items[0].Blocks[1]);
        Assert.Equal(2, inner.Items.Count);
    }

    [Fact]
    public void ReadsTaskListCheckboxes()
    {
        var list = Single<MdList>("- [ ] todo\n- [x] done\n- plain");
        Assert.True(list.Items[0].Checked is false);
        Assert.True(list.Items[1].Checked is true);
        Assert.Null(list.Items[2].Checked);
        Assert.Equal("todo", Text(Assert.IsType<MdParagraph>(list.Items[0].Blocks[0]).Content));
    }

    [Fact]
    public void ANumberMidSentenceDoesNotStartAList()
    {
        Assert.IsType<MdParagraph>(Assert.Single(Markdown.Parse("The year was\n1984. It rained.")));
    }

    [Fact]
    public void ReadsBlockquotesWithLazyContinuation()
    {
        var quote = Single<MdQuote>("> first\nsecond");
        Assert.Equal(MdAlert.None, quote.Alert);
        Assert.Equal("first second", Text(Assert.IsType<MdParagraph>(Assert.Single(quote.Blocks)).Content));
    }

    [Fact]
    public void ReadsGitHubAlerts()
    {
        var quote = Single<MdQuote>("> [!WARNING]\n> Back up first.");
        Assert.Equal(MdAlert.Warning, quote.Alert);
        Assert.Equal("Back up first.", Text(Assert.IsType<MdParagraph>(Assert.Single(quote.Blocks)).Content));
    }

    [Fact]
    public void ReadsTablesWithAlignment()
    {
        var table = Single<MdTable>("| Key | Action | Count |\n|:----|:------:|------:|\n| `Ctrl+N` | New tab | 1 |\n| a \\| b | x |");
        Assert.Equal(new[] { MdAlign.Left, MdAlign.Center, MdAlign.Right }, table.Alignments);
        Assert.Equal("Action", Text(table.Header[1]));
        Assert.Equal(2, table.Rows.Count);
        Assert.IsType<MdCode>(Assert.Single(table.Rows[0][0]));
        Assert.Equal("a | b", Text(table.Rows[1][0]));
        Assert.Empty(table.Rows[1][2]);   // short rows are padded
    }

    [Fact]
    public void ADelimiterRowWithTheWrongCellCountIsNotATable()
    {
        Assert.DoesNotContain(Markdown.Parse("a | b\n---|---|---"), b => b is MdTable);
    }

    [Fact]
    public void ATableCanFollowAParagraphDirectly()
    {
        var blocks = Markdown.Parse("Shortcuts:\n| a | b |\n|---|---|\n| 1 | 2 |");
        Assert.IsType<MdParagraph>(blocks[0]);
        Assert.IsType<MdTable>(blocks[1]);
    }

    [Fact]
    public void HidesHtmlCommentsAndLayoutTags()
    {
        var blocks = Markdown.Parse("<!-- hidden\nstill hidden -->\n\n<div align=\"center\">\n\nText\n\n</div>");
        Assert.Equal("Text", Text(Assert.IsType<MdParagraph>(Assert.Single(blocks)).Content));
    }

    [Fact]
    public void AnHtmlHeadingStillReadsAsAHeading()
    {
        var h = Single<MdHeading>("<h1 align=\"center\">NotepadX</h1>");
        Assert.Equal(1, h.Level);
        Assert.Equal("NotepadX", Text(h.Content));
    }

    [Fact]
    public void ShowsFrontMatterAsCodeRatherThanHidingIt()
    {
        var blocks = Markdown.Parse("---\ntitle: Notes\ntags: [a]\n---\n# Body");
        Assert.Equal("title: Notes\ntags: [a]", Assert.IsType<MdCodeBlock>(blocks[0]).Code);
        Assert.IsType<MdHeading>(blocks[1]);
    }

    [Fact]
    public void AcceptsWindowsLineEndings()
    {
        var blocks = Markdown.Parse("# A\r\n\r\ntext\r\n");
        Assert.Equal(2, blocks.Count);
        Assert.Equal("text", Text(Assert.IsType<MdParagraph>(blocks[1]).Content));
    }

    [Fact]
    public void AnEmptyDocumentHasNoBlocks()
    {
        Assert.Empty(Markdown.Parse(""));
        Assert.Empty(Markdown.Parse("\n\n   \n"));
    }
}

public class MarkdownInlineTests
{
    private static IReadOnlyList<MdInline> Parse(string text) => Markdown.ParseInlines(text);

    [Fact]
    public void ReadsEmphasisAndStrongEmphasis()
    {
        var inlines = Parse("*a* **b** ***c***");
        Assert.Equal(MdStyle.Emphasis, Assert.IsType<MdStyled>(inlines[0]).Style);
        Assert.Equal(MdStyle.Strong, Assert.IsType<MdStyled>(inlines[2]).Style);
        var outer = Assert.IsType<MdStyled>(inlines[4]);
        Assert.IsType<MdStyled>(Assert.Single(outer.Content));
    }

    [Fact]
    public void UnderscoresInsideWordsStayLiteral()
    {
        Assert.Equal(new MdInline[] { new MdText("snake_case_name") }, Parse("snake_case_name"));
    }

    [Fact]
    public void ArithmeticWithSpacesIsNotEmphasis()
    {
        Assert.Equal(new MdInline[] { new MdText("2 * 3 * 4") }, Parse("2 * 3 * 4"));
    }

    [Fact]
    public void ReadsStrikethrough()
    {
        var s = Assert.IsType<MdStyled>(Assert.Single(Parse("~~gone~~")));
        Assert.Equal(MdStyle.Strikethrough, s.Style);
    }

    [Fact]
    public void CodeSpansKeepTheirContentLiteral()
    {
        Assert.Equal(new MdInline[] { new MdCode("*not* [a](b)") }, Parse("`*not* [a](b)`"));
        Assert.Equal(new MdInline[] { new MdCode("a ` b") }, Parse("`` a ` b ``"));
    }

    [Fact]
    public void AnUnmatchedBacktickIsText()
    {
        Assert.Equal(new MdInline[] { new MdText("a `b") }, Parse("a `b"));
    }

    [Fact]
    public void BackslashEscapesPunctuation()
    {
        Assert.Equal(new MdInline[] { new MdText("*not emphasis*") }, Parse(@"\*not emphasis\*"));
    }

    [Fact]
    public void ReadsInlineLinksWithTitles()
    {
        var link = Assert.IsType<MdLink>(Assert.Single(Parse("[NotepadX](https://example.com/a_(b) \"Home\")")));
        Assert.Equal("https://example.com/a_(b)", link.Url);
        Assert.Equal("Home", link.Title);
        Assert.Equal("NotepadX", Markdown.PlainText(link.Content));
    }

    [Fact]
    public void ResolvesReferenceLinksDefinedLaterInTheDocument()
    {
        var blocks = Markdown.Parse("See [the docs][Docs] and [Docs].\n\n[docs]: https://example.com/docs \"Docs\"");
        var p = Assert.IsType<MdParagraph>(Assert.Single(blocks));
        var links = p.Content.OfType<MdLink>().ToList();
        Assert.Equal(2, links.Count);
        Assert.All(links, l => Assert.Equal("https://example.com/docs", l.Url));
    }

    [Fact]
    public void BracketsWithoutATargetStayText()
    {
        Assert.Equal(new MdInline[] { new MdText("[not a link]") }, Parse("[not a link]"));
    }

    [Fact]
    public void ReadsImagesWithAltText()
    {
        var image = Assert.IsType<MdImage>(Assert.Single(Parse("![The *logo*](assets/logo.png)")));
        Assert.Equal("assets/logo.png", image.Url);
        Assert.Equal("The logo", image.Alt);
    }

    [Fact]
    public void ALinkCanWrapAnImage()
    {
        var link = Assert.IsType<MdLink>(Assert.Single(Parse("[![CI](badge.svg)](https://ci.example.com)")));
        Assert.IsType<MdImage>(Assert.Single(link.Content));
    }

    [Fact]
    public void ReadsAngleAutolinksAndEmail()
    {
        Assert.Equal("https://a.example", Assert.IsType<MdLink>(Assert.Single(Parse("<https://a.example>"))).Url);
        Assert.Equal("mailto:me@example.com", Assert.IsType<MdLink>(Assert.Single(Parse("<me@example.com>"))).Url);
    }

    [Fact]
    public void LinksBareUrlsWithoutTheSentencePunctuation()
    {
        var inlines = Parse("Go to https://example.com/x. Or (www.example.org).");
        var links = inlines.OfType<MdLink>().ToList();
        Assert.Equal("https://example.com/x", links[0].Url);
        Assert.Equal("http://www.example.org", links[1].Url);
        Assert.Equal("Go to https://example.com/x. Or (www.example.org).", Markdown.PlainText(inlines));
    }

    [Fact]
    public void TwoTrailingSpacesMakeAHardBreak()
    {
        var inlines = Parse("one  \ntwo\nthree");
        Assert.IsType<MdLineBreak>(inlines[1]);
        Assert.IsType<MdSoftBreak>(inlines[3]);
        Assert.Equal(new MdText("one"), inlines[0]);
    }

    [Fact]
    public void DecodesEntities()
    {
        Assert.Equal(new MdInline[] { new MdText("© & <tag>") }, Parse("&copy; &amp; &lt;tag&gt;"));
    }

    [Fact]
    public void InlineHtmlKeepsTextBreaksAndImages()
    {
        var inlines = Parse("<kbd>Ctrl</kbd><br><img src=\"a.png\" alt=\"A\">");
        Assert.Equal(new MdText("Ctrl"), inlines[0]);
        Assert.IsType<MdLineBreak>(inlines[1]);
        Assert.Equal("a.png", Assert.IsType<MdImage>(inlines[2]).Url);
    }
}

public class MarkdownHelperTests
{
    [Theory]
    [InlineData("Where your data lives", "where-your-data-lives")]
    [InlineData("On the 59 MB download", "on-the-59-mb-download")]
    [InlineData("C# & .NET: why?", "c--net-why")]
    [InlineData("  Trim me  ", "trim-me")]
    public void SlugsMatchGitHubAnchors(string heading, string slug)
    {
        Assert.Equal(slug, Markdown.Slug(heading));
    }

    [Theory]
    [InlineData("README.md", true)]
    [InlineData(@"C:\notes\todo.MARKDOWN", true)]
    [InlineData("notes.txt", false)]
    [InlineData("Untitled", false)]
    [InlineData(null, false)]
    public void RecognisesMarkdownFilesByExtension(string? path, bool expected)
    {
        Assert.Equal(expected, Markdown.IsMarkdownFile(path));
    }
}

public class MarkdownLinkTests
{
    private const string Base = @"C:\docs\project";

    [Fact]
    public void HashLinksPointAtHeadings()
    {
        Assert.Equal(new LinkTarget(LinkKind.Anchor, "where your data"), MarkdownLinks.Resolve("#where%20your%20data", Base));
    }

    [Theory]
    [InlineData("https://example.com/a")]
    [InlineData("http://example.com")]
    [InlineData("mailto:me@example.com")]
    public void WebLinksGoToTheBrowser(string url)
    {
        Assert.Equal(LinkKind.Web, MarkdownLinks.Resolve(url, Base).Kind);
    }

    [Fact]
    public void RelativeLinksResolveAgainstTheDocumentFolder()
    {
        var target = MarkdownLinks.Resolve("../other%20notes/setup.md#step-2", Base);
        Assert.Equal(LinkKind.File, target.Kind);
        Assert.Equal(@"C:\docs\other notes\setup.md", target.Value);
        Assert.Equal("step-2", target.Fragment);
    }

    [Fact]
    public void ALeadingSlashMeansTheDocumentFolder()
    {
        Assert.Equal(@"C:\docs\project\LICENSE", MarkdownLinks.Resolve("/LICENSE", Base).Value);
    }

    [Theory]
    [InlineData(@"\\attacker\share\x.md")]
    [InlineData("//attacker/share/x.md")]
    [InlineData("file://attacker/share/x.md")]
    [InlineData("%5C%5Cattacker%5Cshare")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ms-settings:privacy")]
    public void NetworkPathsAndOtherSchemesAreBlocked(string url)
    {
        Assert.Equal(LinkKind.Blocked, MarkdownLinks.Resolve(url, Base).Kind);
    }

    [Fact]
    public void RelativeLinksNeedASavedDocument()
    {
        Assert.Equal(LinkKind.Blocked, MarkdownLinks.Resolve("setup.md", baseDirectory: null).Kind);
    }

    [Fact]
    public void WebImagesAreNeverLoaded()
    {
        Assert.Null(MarkdownLinks.ResolveImage("https://img.shields.io/badge/x.png", Base));
    }

    [Fact]
    public void LocalImagesResolveButOnlyForImageTypes()
    {
        Assert.Equal(@"C:\docs\project\assets\logo.png", MarkdownLinks.ResolveImage("assets/logo.png", Base));
        Assert.Null(MarkdownLinks.ResolveImage("tools/setup.exe", Base));
        Assert.Null(MarkdownLinks.ResolveImage(@"\\server\share\logo.png", Base));
    }
}

public class BinarySniffTests
{
    [Fact]
    public void NulBytesMeanBinary()
    {
        Assert.True(TextFileIo.LooksBinary([0x4D, 0x5A, 0x90, 0x00, 0x03]));
        Assert.False(TextFileIo.LooksBinary("plain text"u8.ToArray()));
    }

    [Fact]
    public void Utf16TextIsNotMistakenForBinary()
    {
        Assert.False(TextFileIo.LooksBinary([0xFF, 0xFE, 0x41, 0x00]));
    }
}

public class MarkdownAbuseTests
{
    [Fact]
    public void DeeplyNestedQuotesDoNotExhaustTheStack()
    {
        var blocks = Markdown.Parse(new string('>', 20000) + " deep");
        Assert.IsType<MdQuote>(Assert.Single(blocks));
    }

    [Fact]
    public void DeeplyNestedListsDoNotExhaustTheStack()
    {
        var blocks = Markdown.Parse(string.Concat(Enumerable.Repeat("- ", 5000)) + "x");
        Assert.IsType<MdList>(Assert.Single(blocks));
    }

    [Fact]
    public void ThousandsOfDelimitersParseQuickly()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Markdown.Parse(string.Concat(Enumerable.Repeat("*a _b [c ` ", 3000)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }
}
