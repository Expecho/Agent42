using Agent42.Agents;

namespace Agent42.Tests;

/// <summary>Canvas auto-placement (AC2): deterministic and non-overlapping.</summary>
public sealed class CanvasLayoutTests
{
    [Fact]
    public void Empty_Canvas_Places_At_Origin_With_Default_Size()
    {
        var rect = CanvasLayout.AutoPlace([], CanvasWidgetKind.Markdown);

        Assert.Equal(new CanvasRect(0, 0, 6, 6), rect);
    }

    [Fact]
    public void Fills_The_Row_Before_Starting_A_New_One()
    {
        var first = CanvasLayout.AutoPlace([], CanvasWidgetKind.Markdown);
        var second = CanvasLayout.AutoPlace([first], CanvasWidgetKind.Markdown);

        Assert.Equal(new CanvasRect(6, 0, 6, 6), second);
        var third = CanvasLayout.AutoPlace([first, second], CanvasWidgetKind.Markdown);
        Assert.Equal(new CanvasRect(0, 6, 6, 6), third);
    }

    [Fact]
    public void Is_Deterministic()
    {
        var existing = new List<CanvasRect> { new(0, 0, 4, 3), new(4, 0, 8, 6), new(0, 3, 3, 2) };

        var a = CanvasLayout.AutoPlace(existing, CanvasWidgetKind.Chart);
        var b = CanvasLayout.AutoPlace(existing, CanvasWidgetKind.Chart);
        var reversed = CanvasLayout.AutoPlace(existing.AsEnumerable().Reverse().ToList(), CanvasWidgetKind.Chart);

        Assert.Equal(a, b);
        Assert.Equal(a, reversed);
    }

    [Fact]
    public void Reuses_A_Gap_Below_The_Top_When_It_Fits()
    {
        // A tall widget on the right leaves a hole at the left under a short one.
        var existing = new List<CanvasRect> { new(0, 0, 6, 2), new(6, 0, 6, 10) };

        var rect = CanvasLayout.AutoPlace(existing, CanvasWidgetKind.Status);

        Assert.Equal(new CanvasRect(0, 2, 3, 2), rect);
    }

    [Fact]
    public void Falls_Back_Below_The_Lowest_Widget_When_Full()
    {
        var existing = new List<CanvasRect> { new(0, 0, 12, 5), new(0, 5, 12, 3) };

        var rect = CanvasLayout.AutoPlace(existing, CanvasWidgetKind.Markdown);

        Assert.Equal(new CanvasRect(0, 8, 6, 6), rect);
    }

    [Fact]
    public void Requested_Size_Is_Honoured_And_Clamped()
    {
        var rect = CanvasLayout.AutoPlace([], CanvasWidgetKind.Text, width: 99, height: 99);

        Assert.Equal(CanvasLimits.GridColumns, rect.W);
        Assert.Equal(CanvasLimits.MaxWidgetHeight, rect.H);
        Assert.Equal(new CanvasRect(0, 0, 5, 2), CanvasLayout.AutoPlace([], CanvasWidgetKind.Text, 5, 2));
        var tiny = CanvasLayout.AutoPlace([], CanvasWidgetKind.Text, 0, -3);
        Assert.Equal(1, tiny.W);
        Assert.Equal(1, tiny.H);
    }

    [Fact]
    public void Placement_Never_Leaves_The_Grid_Horizontally()
    {
        var existing = new List<CanvasRect> { new(0, 0, 8, 4) };

        var rect = CanvasLayout.AutoPlace(existing, CanvasWidgetKind.Table);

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
            var rect = CanvasLayout.AutoPlace(placed, kind);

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
}
