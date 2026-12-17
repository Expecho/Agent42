using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>Widget tag normalisation (ADR 0166 amendment): trim, lower-case, dedupe in order, refuse over-cap or odd input, never truncate.</summary>
public sealed class CanvasTagsTests
{
    [Fact]
    public void Normalize_Trims_LowerCases_And_KeepsOrder()
    {
        var tags = CanvasTags.Normalize(["  Ops ", "Build:CI", "a/b.c_d"], out var refusal);

        Assert.Null(refusal);
        Assert.Equal(["ops", "build:ci", "a/b.c_d"], tags);
    }

    [Fact]
    public void Normalize_WhitespaceRuns_BecomeOneDash()
    {
        var tags = CanvasTags.Normalize(["Release   Notes\tQ4"], out var refusal);

        Assert.Null(refusal);
        Assert.Equal(["release-notes-q4"], tags);
    }

    [Fact]
    public void Normalize_Drops_Empties_And_Duplicates_KeepingTheFirst()
    {
        var tags = CanvasTags.Normalize(["b", "", "  ", "a", "B", "a"], out var refusal);

        Assert.Null(refusal);
        Assert.Equal(["b", "a"], tags);
    }

    [Fact]
    public void Normalize_Null_IsEmpty()
    {
        Assert.Empty(CanvasTags.Normalize(null, out var refusal)!);
        Assert.Null(refusal);
    }

    [Fact]
    public void Normalize_Refuses_MoreThanEight_NeverTruncates()
    {
        var nine = Enumerable.Range(1, CanvasLimits.MaxTagsPerWidget + 1).Select(i => $"t{i}");

        Assert.Null(CanvasTags.Normalize(nine, out var refusal));
        Assert.Contains("at most 8", refusal);
        Assert.Equal(CanvasLimits.MaxTagsPerWidget, CanvasTags.Normalize(nine.Take(CanvasLimits.MaxTagsPerWidget), out _)!.Count);
    }

    [Fact]
    public void Normalize_DuplicatesDoNotCountTowardsTheCap()
    {
        var tags = CanvasTags.Normalize(Enumerable.Repeat("same", 20), out var refusal);

        Assert.Null(refusal);
        Assert.Equal(["same"], tags);
    }

    [Fact]
    public void Normalize_Refuses_ATagOverThirtyTwoCharacters()
    {
        Assert.NotNull(CanvasTags.Normalize([new string('a', CanvasLimits.MaxTagChars)], out var ok));
        Assert.Null(ok);

        Assert.Null(CanvasTags.Normalize([new string('a', CanvasLimits.MaxTagChars + 1)], out var refusal));
        Assert.Contains("32 characters", refusal);
    }

    [Theory]
    [InlineData("<b>")]
    [InlineData("a,b")]
    [InlineData("quo\"te")]
    [InlineData("semi;colon")]
    [InlineData("#hash")]
    public void Normalize_Refuses_OtherCharacters(string tag)
    {
        Assert.Null(CanvasTags.Normalize([tag], out var refusal));
        Assert.Contains("letters, digits", refusal);
    }
}
