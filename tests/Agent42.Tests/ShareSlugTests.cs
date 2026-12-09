using Agent42.Backend;

namespace Agent42.Tests;

public class ShareSlugTests
{
    [Theory]
    [InlineData("Share me", "share-me")]
    [InlineData("  Café — déjà vu?! ", "cafe-deja-vu")]
    [InlineData("<script>alert(1)</script>", "script-alert-1-script")]
    public void From_ProducesLowerAsciiHyphenWords(string title, string expected)
        => Assert.Equal(expected, ShareSlug.From(title));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("日本語")]
    [InlineData("?!?")]
    public void From_ReturnsNullWithoutUsableLetters(string? title) => Assert.Null(ShareSlug.From(title));

    [Fact]
    public void From_CapsLengthOnAWordBoundary()
    {
        var slug = ShareSlug.From(string.Join(' ', Enumerable.Repeat("wordy", 40)));
        Assert.NotNull(slug);
        Assert.InRange(slug!.Length, 1, ShareSlug.MaxLength);
        Assert.False(slug.EndsWith('-'));
        Assert.Matches(ShareSlug.Pattern, slug);
    }

    [Theory]
    [InlineData("my-chat-about-x", "My chat about x")]
    [InlineData("42", "42")]
    public void ToTitle_RoundTripsAValidSlug(string slug, string title) => Assert.Equal(title, ShareSlug.ToTitle(slug));

    [Theory]
    [InlineData("Bad_Slug")]
    [InlineData("-lead")]
    [InlineData("a--b")]
    [InlineData("<b>")]
    [InlineData("")]
    public void ToTitle_RejectsAnythingThatIsNotASlug(string slug) => Assert.Null(ShareSlug.ToTitle(slug));
}

public class SharedViewerPreviewTests
{
    [Fact]
    public void Snippet_CollapsesWhitespaceAndCutsWithAnEllipsis()
    {
        Assert.Equal("a b c", SharedViewerPreview.Snippet("  a\n\n b\t c "));
        Assert.Null(SharedViewerPreview.Snippet("  \n "));
        var cut = SharedViewerPreview.Snippet(new string('x', 500));
        Assert.Equal(SharedViewerPreview.DescriptionLength, cut!.Length);
        Assert.EndsWith("…", cut);
    }
}
