using System.Text.Json;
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
    [InlineData("/office/scene-proxy.js", "javascript")]
    [InlineData("/office/roster.js", "javascript")]
    [InlineData("/office/logbook.js", "javascript")]
    [InlineData("/office/scene/renderer.js", "javascript")]
    [InlineData("/office/scene/layout.js", "javascript")]
    [InlineData("/office/scene/furniture.js", "javascript")]
    [InlineData("/office/scene/characters.js", "javascript")]
    [InlineData("/office/scene/labels.js", "javascript")]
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

    // ADR 0183: the vendored three.js is built by tools/office-vendor and committed. The version is in the file name (cache busting) and in
    // the banner, both must equal the pin, and the licence ships with it.
    [Fact]
    public void VendorBundle_MatchesThePinnedVersion_AndShipsTheLicence()
    {
        var repo = Path.GetFullPath(Path.Combine(StaticAssetsServerFixture.ResolveBackendDir(), "..", ".."));
        using var package = JsonDocument.Parse(File.ReadAllText(Path.Combine(repo, "tools", "office-vendor", "package.json")));
        var version = package.RootElement.GetProperty("dependencies").GetProperty("three").GetString()!;

        var bundles = Directory.GetFiles(Path.Combine(Wwwroot, "office", "vendor"), "three-*.bundle.min.js");

        var bundle = Assert.Single(bundles);
        Assert.Equal($"three-{version}.bundle.min.js", Path.GetFileName(bundle));
        Assert.StartsWith($"/*! three {version} ", File.ReadAllText(bundle), StringComparison.Ordinal);
        Assert.Contains("MIT", Read("office/vendor/LICENSE"), StringComparison.Ordinal);
        // Every script imports exactly this file: an upgrade that leaves a reference behind would load nothing.
        var imports = Directory.GetFiles(Path.Combine(Wwwroot, "office", "scene"), "*.js")
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"\.\./vendor/(three-[^""]+)").Select(m => m.Groups[1].Value))
            .ToList();
        Assert.NotEmpty(imports);
        Assert.All(imports, name => Assert.Equal(Path.GetFileName(bundle), name));
    }

    // Every file of the page except the vendored bundle, so a new script cannot slip past the guards below.
    public static TheoryData<string> Sources() =>
        [.. Directory.EnumerateFiles(Path.Combine(Wwwroot, "office"), "*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".js", StringComparison.Ordinal) || f.EndsWith(".css", StringComparison.Ordinal))
                && !f.Contains("vendor", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(Path.Combine(Wwwroot, "office"), f).Replace('\\', '/'))];

    [Theory]
    [MemberData(nameof(Sources))]
    public void Source_HasNoColourLiterals_AndInjectsNoHtml(string file)
    {
        var source = Read("office/" + file);
        Assert.DoesNotContain("innerHTML", source, StringComparison.Ordinal);
        Assert.DoesNotContain("outerHTML", source, StringComparison.Ordinal);
        Assert.DoesNotContain("insertAdjacentHTML", source, StringComparison.Ordinal);
        if (file == "office.js")
        {
            return; // Its balloon phrases are English ("Needs more blue"), and it draws nothing.
        }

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
    public void Links_AreSameOriginOnly()
    {
        var js = Read("office/office.js");
        Assert.Contains("charAt(0) === \"/\" && s.ref.charAt(1) !== \"/\"", js, StringComparison.Ordinal);
        Assert.Contains("charAt(0) === \"/\" && s.ref.charAt(1) !== \"/\"", Read("office/roster.js"), StringComparison.Ordinal);
    }

    // ADR 0185: the logbook holds text agents wrote. It confirms a delete in the page, and links only to https or this site.
    [Fact]
    public void Logbook_IsLoaded_ConfirmsADelete_AndChecksItsLinks()
    {
        var js = Read("office/logbook.js");
        Assert.Contains("src=\"logbook.js\"", Read("office/index.html"), StringComparison.Ordinal);
        Assert.Contains("id=\"viewLogbook\"", Read("office/index.html"), StringComparison.Ordinal);
        Assert.Contains("window.OfficeLogbook(", Read("office/office.js"), StringComparison.Ordinal);
        Assert.Contains("link.url.charAt(0) === \"/\" && link.url.charAt(1) !== \"/\"", js, StringComparison.Ordinal);
        Assert.Contains("link.url.indexOf(\"https://\") !== 0) return", js, StringComparison.Ordinal);
        Assert.Contains("noopener noreferrer", js, StringComparison.Ordinal);
        Assert.DoesNotContain("window.confirm", js, StringComparison.Ordinal);
    }

    // ADR 0173 amendment (sub-actors): the hub's idle purge sends no signal, so the page must drop a silent canvas-actor avatar itself, and a
    // retired one (done) fades like a finished fleet avatar. A source-text guard: no C# test can run the page.
    // ADR 0185: the cabinets open the logbook, and the scene gets a count and never an entry.
    [Fact]
    public void Cabinets_OpenTheLogbook_AndCarryOnlyACount()
    {
        Assert.Contains("const LOGBOOK = \"furniture:logbook\"", Read("office/scene/renderer.js"), StringComparison.Ordinal);
        Assert.Contains("id === \"furniture:logbook\") { showView(\"logbook\")", Read("office/office.js"), StringComparison.Ordinal);
        Assert.Contains("onCount: function (text) { scene.setLogbook(text); }", Read("office/office.js"), StringComparison.Ordinal);
        Assert.Contains("cabinets: { label: \"Files\"", Read("office/scene/layout.js"), StringComparison.Ordinal);
    }

    // ADR 0185: a pinned entry is as visible as the canvas is.
    [Fact]
    public void Pin_ChecksTheShareLinkBeforeItCanBePressed()
    {
        var js = Read("office/logbook.js");
        Assert.Contains("\"/share\")", js, StringComparison.Ordinal);
        Assert.Contains("anyone with the link can read the entry", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Page_DropsSilentCanvasActors_AndFadesRetiredOnes()
    {
        var js = Read("office/office.js");
        Assert.Contains("ACTOR_IDLE_MS", js, StringComparison.Ordinal);
        Assert.Contains("s.avatarKind === \"canvas-actor\" && s.state !== \"waiting\" && age > ACTOR_IDLE_MS", js, StringComparison.Ordinal);
        Assert.Contains("sig.avatarKind === \"canvas-actor\") && sig.state === \"done\") fadeOut", js, StringComparison.Ordinal);
        Assert.Contains("k-canvas-actor", Read("office/office.css"), StringComparison.Ordinal);
    }

    // ADR 0184: the hub's session purge sends no signal either, so the page applies the same per-kind limits and lets a silent session go.
    [Fact]
    public void Page_AppliesTheSessionTimeouts_AndRemovesSilentSessions()
    {
        var js = Read("office/office.js");
        Assert.Contains("SESSION_THINKING_MS = 10 * 60000", js, StringComparison.Ordinal);
        Assert.Contains("SESSION_WORKING_MS = 30 * 60000", js, StringComparison.Ordinal);
        Assert.Contains("SESSION_IDLE_MS = 30 * 60000", js, StringComparison.Ordinal);
        Assert.Contains("SESSION_WAIT_MS = 2 * 3600000", js, StringComparison.Ordinal);
        Assert.Contains("CHANNEL_IDLE_MS = 10 * 60000", js, StringComparison.Ordinal);
        Assert.Contains("CHANNEL_WORK_MS = 60 * 60000", js, StringComparison.Ordinal);
        Assert.Contains("return (s.state === \"idle\" || s.state === \"alert\") && age > CHANNEL_IDLE_MS", js, StringComparison.Ordinal);
        Assert.Contains("(s.state === \"idle\" && age > SESSION_IDLE_MS) || (s.state === \"waiting\" && age > SESSION_WAIT_MS)", js, StringComparison.Ordinal);
        Assert.Contains("sig.avatarKind === \"session\" || sig.avatarKind === \"canvas-actor\") && sig.state === \"done\") fadeOut", js, StringComparison.Ordinal);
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
