using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>The parser and URL builder of the map widget (ADR 0167): every bound, the label rule, and a URL made of numbers only.</summary>
public sealed class CanvasMapContentTests
{
    private static CanvasMapSpec Parse(string json)
    {
        Assert.True(CanvasMapSpec.TryParse(json, out var spec, out var error), error);
        return spec!;
    }

    [Fact]
    public void Url_HasOnlyWhitelistedParameters_AndNeverAKey()
    {
        var spec = Parse("""
            {"center":{"lat":52.3676,"lng":4.9041},"zoom":12,"type":"terrain",
             "markers":[{"lat":52.37,"lng":4.89,"label":"A"},{"lat":-1.5,"lng":-2}],
             "path":[{"lat":1,"lng":2},{"lat":3,"lng":4}]}
            """);

        var uri = spec.BuildRequestUri()!;

        Assert.Equal(
            "maps/api/staticmap?size=640x640&scale=2&maptype=terrain&center=52.3676%2C4.9041&zoom=12"
            + "&markers=label%3AA%7C52.37%2C4.89&markers=-1.5%2C-2&path=weight%3A3%7Ccolor%3A0x3b82f6ff%7C1%2C2%7C3%2C4",
            uri);
        var names = uri[(uri.IndexOf('?') + 1)..].Split('&').Select(p => p[..p.IndexOf('=')]).Distinct().Order();
        Assert.Equal(["center", "maptype", "markers", "path", "scale", "size", "zoom"], names);
        Assert.DoesNotContain("key", uri, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("maps/api/staticmap?", uri, StringComparison.Ordinal);   // a relative path: the host is the client's, never the agent's
    }

    [Fact]
    public void Numbers_AreInvariantCulture_AndRoundedToSixDecimals()
    {
        var previous = Thread.CurrentThread.CurrentCulture;
        Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("nl-NL");
        try
        {
            var uri = Parse("""{"markers":[{"lat":52.123456789,"lng":-0.0000001}]}""").BuildRequestUri()!;

            Assert.Contains("markers=52.123457%2C0", uri, StringComparison.Ordinal);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }
    }

    [Fact]
    public void ExtraAgentText_CannotReachTheUrl()
    {
        var spec = Parse("""{"markers":[{"lat":1,"lng":2,"label":"B","url":"https://evil.example/&key=x","host":"evil"}],"center":{"lat":0,"lng":0,"x":"&"},"zoom":3,"host":"evil.example"}""");

        var uri = spec.BuildRequestUri()!;

        Assert.DoesNotContain("evil", uri, StringComparison.Ordinal);
        Assert.DoesNotContain("https", uri, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"markers":[{"lat":0,"lng":0,"label":"A"}]}""", true)]
    [InlineData("""{"markers":[{"lat":0,"lng":0,"label":"9"}]}""", true)]
    [InlineData("""{"markers":[{"lat":0,"lng":0,"label":"a"}]}""", false)]
    [InlineData("""{"markers":[{"lat":0,"lng":0,"label":""}]}""", false)]
    [InlineData("""{"markers":[{"lat":0,"lng":0,"label":"%"}]}""", false)]
    [InlineData("""{"markers":[{"lat":0,"lng":0,"label":"A|0,0"}]}""", false)]
    [InlineData("""{"center":{"lat":0,"lng":0},"zoom":0}""", true)]
    [InlineData("""{"center":{"lat":0,"lng":0},"zoom":21}""", true)]
    [InlineData("""{"center":{"lat":0,"lng":0},"zoom":-1}""", false)]
    [InlineData("""{"center":{"lat":90,"lng":-180},"zoom":1}""", true)]
    [InlineData("""{"center":{"lat":90.0001,"lng":0},"zoom":1}""", false)]
    [InlineData("""{"center":{"lat":0,"lng":1e999},"zoom":1}""", false)]
    [InlineData("""{"markers":[]}""", false)]
    [InlineData("not json", false)]
    public void Bounds(string json, bool valid) => Assert.Equal(valid, CanvasMapSpec.TryParse(json, out _, out _));

    [Fact]
    public void Limits_AreExactlyTheStatedBounds()
    {
        string Markers(int n) => "{\"markers\":[" + string.Join(',', Enumerable.Repeat("{\"lat\":1,\"lng\":1}", n)) + "]}";
        string Path(int n) => "{\"center\":{\"lat\":0,\"lng\":0},\"zoom\":1,\"path\":[" + string.Join(',', Enumerable.Repeat("{\"lat\":1,\"lng\":1}", n)) + "]}";

        Assert.True(CanvasMapSpec.TryParse(Markers(CanvasLimits.MaxMapMarkers), out var spec, out _));
        Assert.NotNull(spec!.BuildRequestUri());
        Assert.False(CanvasMapSpec.TryParse(Markers(CanvasLimits.MaxMapMarkers + 1), out _, out _));
        Assert.True(CanvasMapSpec.TryParse(Path(CanvasLimits.MaxMapPathPoints), out var path, out _));
        Assert.NotNull(path!.BuildRequestUri());
        Assert.False(CanvasMapSpec.TryParse(Path(CanvasLimits.MaxMapPathPoints + 1), out _, out _));
    }

    [Fact]
    public void TheLongestAllowedWidget_StaysUnderTheUrlGuard()
    {
        var markers = string.Join(',', Enumerable.Range(0, CanvasLimits.MaxMapMarkers).Select(_ => "{\"lat\":-89.123456,\"lng\":-179.123456,\"label\":\"Z\"}"));
        var path = string.Join(',', Enumerable.Range(0, CanvasLimits.MaxMapPathPoints).Select(_ => "{\"lat\":-89.123456,\"lng\":-179.123456}"));

        var uri = Parse($"{{\"markers\":[{markers}],\"path\":[{path}]}}").BuildRequestUri();

        Assert.NotNull(uri);
        Assert.True(uri.Length < CanvasMapSpec.MaxUrlLength, uri.Length.ToString());
    }
}
