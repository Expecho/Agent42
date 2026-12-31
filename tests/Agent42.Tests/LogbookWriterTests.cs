using System.Diagnostics;
using Agent42.Agents;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agent42.Tests;

/// <summary>The logbook writer (ADR 0185) never fails or holds up the work it describes, and its text rules.</summary>
public sealed class LogbookWriterTests
{
    private static readonly LogbookWork Work = new(LogbookKinds.Fleet, "fleet:t1", "fleet", "Fleet", "Title", "Summary", LogbookOutcomes.Done);

    private static LogbookWriter Writer(Func<Task<DateTimeOffset?>> answer)
        => new(BrokenGrainFactory.Create(answer), NullLogger<LogbookWriter>.Instance, timeout: TimeSpan.FromMilliseconds(100));

    [Fact]
    public async Task AThrowingGrain_LosesTheEntry_AndNothingElse()
    {
        var asked = 0;
        Assert.Null(await Writer(() => { asked++; throw new InvalidOperationException("no silo"); }).WriteAsync("u", Work));
        Assert.Null(await Writer(() => { asked++; return Task.FromException<DateTimeOffset?>(new TimeoutException()); }).WriteAsync("u", Work));
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task AHangingGrain_IsGivenUpOn()
    {
        var watch = Stopwatch.StartNew();

        var asked = 0;
        Assert.Null(await Writer(() => { asked++; return new TaskCompletionSource<DateTimeOffset?>().Task; }).WriteAsync("u", Work));
        Assert.Equal(1, asked);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("https://example.com/a?b=1", true)]
    [InlineData("/fleet/?task=1", true)]
    [InlineData("/", true)]
    [InlineData("http://example.com", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("data:text/html,x", false)]
    [InlineData("//evil.example", false)]
    [InlineData("/\\evil.example", false)]
    [InlineData("/\t/evil.example", false)]
    [InlineData("relative/path", false)]
    [InlineData("", false)]
    public void OnlyHttpsAndPathsOnThisSite_AreLinks(string url, bool allowed) => Assert.Equal(allowed, LogbookLimits.IsAllowedUrl(url));

    [Fact]
    public void Text_IsCutWithoutBreakingACharacter_AndLosesControlCharacters()
    {
        Assert.Equal("abc", LogbookLimits.Cut(" a\0b\u001bc ", 10));
        Assert.Equal("abc…", LogbookLimits.Cut("abcdef", 4));
        Assert.Equal("ab…", LogbookLimits.Cut("ab\U0001F600def", 4));
        Assert.Equal("first", LogbookLimits.FirstLine("\r\n  \r\nfirst\r\nsecond", 20));
        Assert.Equal("", LogbookLimits.FirstLine(null, 20));
    }

    [Theory]
    [InlineData("202612-0123456789abcdef0123456789abcdef", "2026-12")]
    [InlineData("202612-0123456789ABCDEF0123456789abcdef", null)]
    [InlineData("2026/2-0123456789abcdef0123456789abcdef", null)]
    [InlineData("nope", null)]
    public void AnId_NamesItsMonth(string id, string? month) => Assert.Equal(month, LogbookMonths.OfId(id));
}
