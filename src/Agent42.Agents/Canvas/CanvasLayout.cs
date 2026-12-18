namespace Agent42.Agents;

/// <summary>A widget rectangle in grid units. Unbounded in both directions within <see cref="CanvasLimits.MaxCoordinate"/>.</summary>
public readonly record struct CanvasRect(int X, int Y, int W, int H)
{
    /// <summary>The first row below this rectangle.</summary>
    public int Bottom => Y + H;

    /// <summary>The first column right of this rectangle.</summary>
    public int Right => X + W;

    /// <summary>
    /// The one range rule the grain and the service both apply: X and Y within +/-<see cref="CanvasLimits.MaxCoordinate"/>,
    /// width 1..<see cref="CanvasLimits.MaxWidgetWidth"/>, height 1..<see cref="CanvasLimits.MaxWidgetHeight"/>.
    /// </summary>
    public bool IsWithinLimits()
        => X is >= -CanvasLimits.MaxCoordinate and <= CanvasLimits.MaxCoordinate
           && Y is >= -CanvasLimits.MaxCoordinate and <= CanvasLimits.MaxCoordinate
           && W is >= 1 and <= CanvasLimits.MaxWidgetWidth
           && H is >= 1 and <= CanvasLimits.MaxWidgetHeight;

    /// <summary>True when the two rectangles share at least one grid cell.</summary>
    public bool Overlaps(CanvasRect o) => X < o.Right && o.X < Right && Y < o.Bottom && o.Y < Bottom;
}

/// <summary>Deterministic widget placement for widgets added without an explicit position.</summary>
public static class CanvasLayout
{
    /// <summary>
    /// Places a widget of the requested size (or the kind's default) at the first free row-major position
    /// (top to bottom, left to right) that overlaps nothing in <paramref name="existing"/>, inside the
    /// flow strip (columns 0..11, never negative). Falls back to column 0 below the lowest widget; null when that
    /// lies outside <see cref="CanvasLimits.MaxCoordinate"/>. Same input, same output: no randomness, no clock.
    /// </summary>
    public static CanvasRect? AutoPlace(IReadOnlyList<CanvasRect> existing, CanvasWidgetKind kind, int? width = null, int? height = null)
    {
        var (dw, dh) = CanvasWidgetKinds.DefaultSize(kind);
        var w = Math.Clamp(width ?? dw, 1, CanvasLimits.MaxWidgetWidth);
        var h = Math.Clamp(height ?? dh, 1, CanvasLimits.MaxWidgetHeight);

        // A first-fit position always touches the top edge, the left edge or another widget, so only those
        // coordinates need testing: O(n^2) candidates instead of scanning every cell.
        var ys = existing.Select(r => r.Bottom).Append(0).Distinct().Where(y => y >= 0).OrderBy(y => y).ToList();
        var xs = existing.Select(r => r.Right).Append(0).Distinct().Where(x => x >= 0 && x + w <= CanvasLimits.GridColumns).OrderBy(x => x).ToList();
        foreach (var y in ys)
        {
            foreach (var x in xs)
            {
                var candidate = new CanvasRect(x, y, w, h);
                if (!existing.Any(r => r.Overlaps(candidate)))
                {
                    // Candidates ascend in y, so the first fit being out of range means every later one is too.
                    return candidate.IsWithinLimits() ? candidate : null;
                }
            }
        }

        var fallback = new CanvasRect(0, existing.Count == 0 ? 0 : Math.Max(0, existing.Max(r => r.Bottom)), w, h);
        return fallback.IsWithinLimits() ? fallback : null;
    }
}
