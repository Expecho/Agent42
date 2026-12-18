using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>Canvas auto-placement (AC2): deterministic and non-overlapping; plus the shared range rule.</summary>
public sealed class CanvasLayoutTests
{
    private static CanvasRect Place(IReadOnlyList<CanvasRect> existing, CanvasWidgetKind kind, int? width = null, int? height = null)
        => CanvasLayout.AutoPlace(existing, kind, width, height) ?? throw new InvalidOperationException("AutoPlace returned null");

    [Fact]
    public void Empty_Canvas_Places_At_Origin_With_Default_Size()
    {
        var rect = Place([], CanvasWidgetKind.Markdown);

        Assert.Equal(new CanvasRect(0, 0, 6, 6), rect);
    }

    [Fact]
    public void Fills_The_Row_Before_Starting_A_New_One()
    {
        var first = Place([], CanvasWidgetKind.Markdown);
        var second = Place([first], CanvasWidgetKind.Markdown);

        Assert.Equal(new CanvasRect(6, 0, 6, 6), second);
        var third = Place([first, second], CanvasWidgetKind.Markdown);
        Assert.Equal(new CanvasRect(0, 6, 6, 6), third);
    }

    [Fact]
    public void Is_Deterministic()
    {
        var existing = new List<CanvasRect> { new(0, 0, 4, 3), new(4, 0, 8, 6), new(0, 3, 3, 2) };

        var a = Place(existing, CanvasWidgetKind.Chart);
        var b = Place(existing, CanvasWidgetKind.Chart);
        var reversed = Place(existing.AsEnumerable().Reverse().ToList(), CanvasWidgetKind.Chart);

        Assert.Equal(a, b);
        Assert.Equal(a, reversed);
    }

    [Fact]
    public void Reuses_A_Gap_Below_The_Top_When_It_Fits()
    {
        // A tall widget on the right leaves a hole at the left under a short one.
        var existing = new List<CanvasRect> { new(0, 0, 6, 2), new(6, 0, 6, 10) };

        var rect = Place(existing, CanvasWidgetKind.Status);

        Assert.Equal(new CanvasRect(0, 2, 3, 2), rect);
    }

    [Fact]
    public void Falls_Back_Below_The_Lowest_Widget_When_Full()
    {
        var existing = new List<CanvasRect> { new(0, 0, 12, 5), new(0, 5, 12, 3) };

        var rect = Place(existing, CanvasWidgetKind.Markdown);

        Assert.Equal(new CanvasRect(0, 8, 6, 6), rect);
    }

    [Fact]
    public void Requested_Size_Is_Honoured_And_Clamped()
    {
        var rect = Place([], CanvasWidgetKind.Text, width: 99, height: 99);

        Assert.Equal(CanvasLimits.MaxWidgetWidth, rect.W);
        Assert.Equal(CanvasLimits.MaxWidgetHeight, rect.H);
        Assert.Equal(new CanvasRect(0, 0, 5, 2), Place([], CanvasWidgetKind.Text, 5, 2));
        var tiny = Place([], CanvasWidgetKind.Text, 0, -3);
        Assert.Equal(1, tiny.W);
        Assert.Equal(1, tiny.H);
    }

    [Fact]
    public void Placement_Never_Leaves_The_Grid_Horizontally()
    {
        var existing = new List<CanvasRect> { new(0, 0, 8, 4) };

        var rect = Place(existing, CanvasWidgetKind.Table);

        Assert.True(rect.Right <= CanvasLimits.GridColumns);
        Assert.False(rect.Overlaps(existing[0]));
    }

    [Fact]
    public void Placing_Every_Kind_Repeatedly_Never_Overlaps()
    {
        var placed = new List<CanvasRect>();
        for (var i = 0; i < CanvasLimits.MaxWidgetsPerCanvas; i++)
        {
            var kind = CanvasWidgetKinds.All[i % CanvasWidgetKinds.All.Count];
            var rect = Place(placed, kind);

            Assert.True(rect.X >= 0 && rect.Y >= 0 && rect.Right <= CanvasLimits.GridColumns);
            Assert.DoesNotContain(placed, p => p.Overlaps(rect));
            placed.Add(rect);
        }
    }

    [Fact]
    public void Overlap_Detection_Treats_Touching_Edges_As_Free()
    {
        Assert.False(new CanvasRect(0, 0, 4, 4).Overlaps(new CanvasRect(4, 0, 4, 4)));
        Assert.False(new CanvasRect(0, 0, 4, 4).Overlaps(new CanvasRect(0, 4, 4, 4)));
        Assert.True(new CanvasRect(0, 0, 4, 4).Overlaps(new CanvasRect(3, 3, 4, 4)));
    }

    [Fact]
    public void AutoPlace_IgnoresFarWidgets_StaysInStrip()
    {
        // Widgets far left, far above and far right never pull the flow out of columns 0..11 or below row 0.
        var existing = new List<CanvasRect> { new(-50, 3, 6, 6), new(2, -40, 6, 6), new(500, 0, 6, 6) };

        var rect = Place(existing, CanvasWidgetKind.Markdown);

        Assert.True(rect.X >= 0 && rect.Y >= 0 && rect.Right <= CanvasLimits.GridColumns);
        Assert.DoesNotContain(existing, e => e.Overlaps(rect));
    }

    [Fact]
    public void AutoPlace_WiderThanStrip_FallsBackBelow()
    {
        var existing = new List<CanvasRect> { new(0, 0, 4, 4) };

        var rect = Place(existing, CanvasWidgetKind.Text, width: 30, height: 2);

        Assert.Equal(new CanvasRect(0, 4, 30, 2), rect);
    }

    [Fact]
    public void AutoPlace_PastTheCoordinateLimit_ReturnsNull()
    {
        var existing = new List<CanvasRect> { new(0, 0, CanvasLimits.GridColumns, CanvasLimits.MaxCoordinate + 1) };

        Assert.Null(CanvasLayout.AutoPlace(existing, CanvasWidgetKind.Markdown));
    }

    [Fact]
    public void Rect_AtExtremes_DoesNotOverflow()
    {
        var max = new CanvasRect(CanvasLimits.MaxCoordinate, CanvasLimits.MaxCoordinate, CanvasLimits.MaxWidgetWidth, CanvasLimits.MaxWidgetHeight);
        var min = new CanvasRect(-CanvasLimits.MaxCoordinate, -CanvasLimits.MaxCoordinate, 1, 1);

        Assert.Equal(CanvasLimits.MaxCoordinate + CanvasLimits.MaxWidgetWidth, max.Right);
        Assert.Equal(CanvasLimits.MaxCoordinate + CanvasLimits.MaxWidgetHeight, max.Bottom);
        Assert.True(max.IsWithinLimits());
        Assert.True(min.IsWithinLimits());
        Assert.False(max.Overlaps(min));
    }

    [Theory]
    [InlineData(0, 0, 1, 1, true)]
    [InlineData(-5, -7, 6, 6, true)]
    [InlineData(40, 3, 60, 60, true)]
    [InlineData(-10_001, 0, 1, 1, false)]
    [InlineData(0, 10_001, 1, 1, false)]
    [InlineData(0, -10_001, 1, 1, false)]
    [InlineData(10_001, 0, 1, 1, false)]
    [InlineData(0, 0, 0, 1, false)]
    [InlineData(0, 0, 1, 0, false)]
    [InlineData(0, 0, 61, 1, false)]
    [InlineData(0, 0, 1, 61, false)]
    public void IsWithinLimits_IsTheOneSharedRule(int x, int y, int w, int h, bool expected)
        => Assert.Equal(expected, new CanvasRect(x, y, w, h).IsWithinLimits());
}
