using System.Text.RegularExpressions;

namespace Agent42.Tests;

/// <summary>
/// The <c>/office/</c> page (ADR 0173). Its files live under <c>wwwroot/office/</c>, which no module-graph guard can see (they only know
/// <c>wwwroot/js/</c>), so they are read straight from the web root and served through the static host, never through the app script.
/// </summary>
public sealed class OfficePageAssetsTests(StaticAssetsServerFixture fixture) : IClassFixture<StaticAssetsServerFixture>
{
    private static readonly string Wwwroot = Path.Combine(StaticAssetsServerFixture.ResolveBackendDir(), "wwwroot");

    private static string Read(string relative) => File.ReadAllText(Path.Combine(Wwwroot, relative));

    [Theory]
    [InlineData("/office/", "text/html")]
    [InlineData("/office/office.js", "javascript")]
    [InlineData("/office/office-scene.js", "javascript")]
    [InlineData("/office/office.css", "text/css")]
    public async Task Assets_AreServed(string path, string type)
    {
        using var response = await fixture.Client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        Assert.Contains(type, response.Content.Headers.ContentType!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Page_UsesTheSharedShellAndTheFleetHead()
    {
        var html = Read("office/index.html");
        Assert.Contains("/shared/themes.css", html, StringComparison.Ordinal);
        Assert.Contains("/shared/shell.css", html, StringComparison.Ordinal);
        Assert.Contains("/shared/account.js", html, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"referrer\" content=\"same-origin\"", html, StringComparison.Ordinal);
        Assert.Contains("noindex", html, StringComparison.Ordinal);
        Assert.Contains("id=\"chatLink\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("office.css")]
    [InlineData("office-scene.js")]
    public void Source_HasNoColourLiterals(string file)
    {
        var source = Read("office/" + file);
        Assert.DoesNotMatch(new Regex(@"#[0-9a-fA-F]{3,8}\b"), source);
        Assert.DoesNotMatch(new Regex(@"\brgba?\("), source);
        Assert.DoesNotMatch(new Regex(@"(?<![-\w])(white|black|red|green|blue|yellow|orange|purple|gray|grey)(?![-\w])", RegexOptions.IgnoreCase), source);
    }

    [Fact]
    public void Css_DisablesMotionUnderReducedMotion()
    {
        var css = Read("office/office.css");
        var block = css[css.IndexOf("prefers-reduced-motion: reduce", StringComparison.Ordinal)..];
        Assert.Contains("transition: none", block, StringComparison.Ordinal);
        Assert.Contains("animation: none", block, StringComparison.Ordinal);
        Assert.Contains("reduced.matches", Read("office/office.js"), StringComparison.Ordinal);
    }

    [Fact]
    public void Page_HasAListViewAndALiveRegion()
    {
        var html = Read("office/index.html");
        Assert.Contains("id=\"viewList\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"listBody\"", html, StringComparison.Ordinal);
        Assert.Matches(new Regex("id=\"live\"[^>]*aria-live=\"polite\""), html);
        var js = Read("office/office.js");
        Assert.Contains("is waiting for you", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Links_AreSameOriginOnly_AndNothingIsInjectedAsHtml()
    {
        var js = Read("office/office.js");
        Assert.Contains("charAt(0) === \"/\" && s.ref.charAt(1) !== \"/\"", js, StringComparison.Ordinal);
        Assert.DoesNotContain("innerHTML", js, StringComparison.Ordinal);
        Assert.DoesNotContain("innerHTML", Read("office/office-scene.js"), StringComparison.Ordinal);
    }

    // ADR 0173 amendment (sub-actors): the hub's idle purge sends no signal, so the page must drop a silent canvas-actor avatar itself, and a
    // retired one (done) fades like a finished fleet avatar. A source-text guard: no C# test can run the page.
    [Fact]
    public void Page_DropsSilentCanvasActors_AndFadesRetiredOnes()
    {
        var js = Read("office/office.js");
        Assert.Contains("ACTOR_IDLE_MS", js, StringComparison.Ordinal);
        Assert.Contains("s.avatarKind === \"canvas-actor\" && s.state !== \"waiting\" && age > ACTOR_IDLE_MS", js, StringComparison.Ordinal);
        Assert.Contains("sig.avatarKind === \"canvas-actor\") && sig.state === \"done\") fadeOut", js, StringComparison.Ordinal);
        Assert.Contains("k-canvas-actor", Read("office/office.css"), StringComparison.Ordinal);
    }

    [Fact]
    public void Page_ClosesTheStreamOnlyThroughReconnect_AndWatchesForStalls()
    {
        var js = Read("office/office.js");
        Assert.Contains("addEventListener(\"ping\"", js, StringComparison.Ordinal);
        Assert.Contains("WATCHDOG_MS", js, StringComparison.Ordinal);
        Assert.Contains("addEventListener(\"resnapshot\"", js, StringComparison.Ordinal);
    }
}
