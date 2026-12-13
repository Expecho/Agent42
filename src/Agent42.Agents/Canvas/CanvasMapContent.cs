using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Agent42.Agents;

/// <summary>One point of a map widget, in decimal degrees.</summary>
public readonly record struct CanvasMapPoint(double Lat, double Lng);

/// <summary>A marker: a point and an optional one-character label (A-Z, 0-9).</summary>
public readonly record struct CanvasMapMarker(CanvasMapPoint Point, char? Label);

/// <summary>
/// The parsed content of a <c>map</c> widget (ADR 0167): JSON <c>{"center":{"lat","lng"},"zoom":12,"type":"roadmap","markers":[...],"path":[...]}</c>.
/// It is the ONLY thing the server turns into a Google Static Maps request, from numbers alone: the host is fixed by the HTTP client,
/// the path is a constant, and every value is formatted and escaped here, so an agent can put no URL part, host or free text into it.
/// The URL it builds never contains the key (the renderer appends that).
/// </summary>
public sealed record CanvasMapSpec(
    CanvasMapPoint? Center, int? Zoom, string Type, IReadOnlyList<CanvasMapMarker> Markers, IReadOnlyList<CanvasMapPoint> Path)
{
    /// <summary>The longest URL we will build (the limit of Google is 16384 characters; the bounds on markers and points stay far below it).</summary>
    public const int MaxUrlLength = 12000;

    private const string Shape =
        "map content must be {\"center\":{\"lat\":52.37,\"lng\":4.89},\"zoom\":12,\"type\":\"roadmap\",\"markers\":[{\"lat\":52.37,\"lng\":4.89,\"label\":\"A\"}],\"path\":[{\"lat\":52.37,\"lng\":4.89}]} " +
        "(center and zoom are optional only when there is at least one marker; type is roadmap, satellite, terrain or hybrid).";

    private static readonly HashSet<string> Types = new(StringComparer.Ordinal) { "roadmap", "satellite", "terrain", "hybrid" };

    /// <summary>Parses and bounds-checks the content; on failure <paramref name="error"/> says why.</summary>
    public static bool TryParse(string content, out CanvasMapSpec? spec, out string error)
    {
        spec = null;
        error = Shape;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException)
        {
            return false;
        }

        using (doc)
        {
            return doc.RootElement.ValueKind == JsonValueKind.Object && TryRead(doc.RootElement, out spec, out error);
        }
    }

    private static bool TryRead(JsonElement root, out CanvasMapSpec? spec, out string error)
    {
        spec = null;
        error = Shape;
        CanvasMapPoint? center = null;
        if (HasValue(root, "center"))
        {
            if (!TryPoint(root.GetProperty("center"), out var c, out error))
            {
                return false;
            }

            center = c;
        }

        if (!TryZoom(root, out var zoom, out error) || !TryType(root, out var type, out error)
            || !TryMarkers(root, out var markers, out error) || !TryPath(root, out var path, out error))
        {
            return false;
        }

        if (markers.Count == 0 && (center is null || zoom is null))
        {
            error = "a map without markers needs a center and a zoom. " + Shape;
            return false;
        }

        spec = new CanvasMapSpec(center, zoom, type, markers, path);
        error = "";
        return true;
    }

    private static bool HasValue(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null;

    private static bool TryZoom(JsonElement root, out int? zoom, out string error)
    {
        zoom = null;
        error = "";
        if (!HasValue(root, "zoom"))
        {
            return true;
        }

        var element = root.GetProperty("zoom");
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var z) && z is >= 0 and <= CanvasLimits.MaxMapZoom)
        {
            zoom = z;
            return true;
        }

        error = $"map zoom must be a whole number from 0 to {CanvasLimits.MaxMapZoom}.";
        return false;
    }

    private static bool TryType(JsonElement root, out string type, out string error)
    {
        type = "roadmap";
        error = "";
        if (!HasValue(root, "type"))
        {
            return true;
        }

        var t = root.GetProperty("type");
        if (t.ValueKind == JsonValueKind.String && Types.Contains(t.GetString()!))
        {
            type = t.GetString()!;
            return true;
        }

        error = "map type must be roadmap, satellite, terrain or hybrid.";
        return false;
    }

    private static bool TryMarkers(JsonElement root, out List<CanvasMapMarker> markers, out string error)
    {
        markers = [];
        error = "";
        if (!HasValue(root, "markers"))
        {
            return true;
        }

        var list = root.GetProperty("markers");
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > CanvasLimits.MaxMapMarkers)
        {
            error = $"map markers must be an array of at most {CanvasLimits.MaxMapMarkers}.";
            return false;
        }

        foreach (var item in list.EnumerateArray())
        {
            if (!TryPoint(item, out var point, out error) || !TryLabel(item, out var label, out error))
            {
                return false;
            }

            markers.Add(new CanvasMapMarker(point, label));
        }

        return true;
    }

    private static bool TryLabel(JsonElement item, out char? label, out string error)
    {
        label = null;
        error = "";
        if (!HasValue(item, "label"))
        {
            return true;
        }

        var l = item.GetProperty("label");
        if (l.ValueKind == JsonValueKind.String && l.GetString() is { Length: 1 } s && (s[0] is >= 'A' and <= 'Z' or >= '0' and <= '9'))
        {
            label = s[0];
            return true;
        }

        error = "a marker label must be one character, A-Z or 0-9.";
        return false;
    }

    private static bool TryPath(JsonElement root, out List<CanvasMapPoint> path, out string error)
    {
        path = [];
        error = "";
        if (!HasValue(root, "path"))
        {
            return true;
        }

        var list = root.GetProperty("path");
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > CanvasLimits.MaxMapPathPoints)
        {
            error = $"map path must be an array of at most {CanvasLimits.MaxMapPathPoints} points.";
            return false;
        }

        foreach (var item in list.EnumerateArray())
        {
            if (!TryPoint(item, out var point, out error))
            {
                return false;
            }

            path.Add(point);
        }

        return true;
    }

    private static bool TryPoint(JsonElement e, out CanvasMapPoint point, out string error)
    {
        point = default;
        error = "a map point needs finite numbers lat (-90 to 90) and lng (-180 to 180).";
        if (e.ValueKind != JsonValueKind.Object || !Coordinate(e, "lat", 90, out var lat) || !Coordinate(e, "lng", 180, out var lng))
        {
            return false;
        }

        point = new CanvasMapPoint(lat, lng);
        error = "";
        return true;
    }

    private static bool Coordinate(JsonElement e, string name, double bound, out double value)
    {
        value = 0;
        return e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out value)
            && double.IsFinite(value) && Math.Abs(value) <= bound;
    }

    /// <summary>
    /// The Static Maps request path and query WITHOUT the key, or null when it would pass <see cref="MaxUrlLength"/>. Numbers are
    /// formatted invariantly to six decimals; separators are percent-encoded by us. Only whitelisted parameters appear.
    /// </summary>
    public string? BuildRequestUri()
    {
        var sb = new StringBuilder("maps/api/staticmap?size=640x640&scale=2&maptype=").Append(Type);
        if (Center is { } c)
        {
            sb.Append("&center=").Append(Pair(c));
        }

        if (Zoom is { } z)
        {
            sb.Append("&zoom=").Append(z.ToString(CultureInfo.InvariantCulture));
        }

        foreach (var m in Markers)
        {
            sb.Append("&markers=");
            if (m.Label is { } l)
            {
                sb.Append("label%3A").Append(l).Append("%7C");
            }

            sb.Append(Pair(m.Point));
        }

        if (Path.Count > 0)
        {
            sb.Append("&path=weight%3A3%7Ccolor%3A0x3b82f6ff");
            foreach (var p in Path)
            {
                sb.Append("%7C").Append(Pair(p));
            }
        }

        return sb.Length > MaxUrlLength ? null : sb.ToString();
    }

    private static string Pair(CanvasMapPoint p) => $"{Num(p.Lat)}%2C{Num(p.Lng)}";

    private static string Num(double v)
    {
        var s = Math.Round(v, 6).ToString("0.######", CultureInfo.InvariantCulture);
        return s == "-0" ? "0" : s;
    }
}
