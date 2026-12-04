using BadPix.App.Icons;
using System.Windows;

namespace BadPix.Tests;

public class IconTests
{
    [Fact]
    public void Every_icon_reads_and_stays_on_its_grid()
    {
        var all = IconLibrary.All.ToList();
        Assert.True(all.Count >= 80, $"only {all.Count} icons embedded");
        foreach (var id in all)
        {
            var art = IconLibrary.Get(id);
            Assert.NotNull(art);
            Assert.NotEmpty(art!.Shapes);
            var box = Rect.Empty;
            foreach (var s in art.Shapes) box.Union(s.Geometry.Bounds);
            Assert.True(box.Left >= -0.5 && box.Top >= -0.5 && box.Right <= 24.5 && box.Bottom <= 24.5, $"{id}: drawn outside the grid ({box})");
            Assert.True(box.Width > 4 || box.Height > 4, $"{id}: suspiciously small ({box})");
        }
        foreach (var c in new[] { "cursor.move", "cursor.pick", "cursor.rotate", "cursor.crop" })
            Assert.NotNull(IconLibrary.Cursor(c)?.Hotspot);
    }

    [Fact]
    public void Every_tool_and_adjustment_has_its_icon()
    {
        foreach (var t in BadPix.App.ToolList.All) Assert.True(IconLibrary.Has("tool." + t.Id), "tool." + t.Id);
        foreach (var a in BadPix.Core.Adjustment.Defaults) Assert.True(IconLibrary.Has(BadPix.App.AdjustmentsPanel.IconOf(a)), a.Title);
    }

    [Fact]
    public void Every_toolbar_button_has_its_icon()
    {
        // Icons are named after their commands; a toolbar button without one would be an empty square.
        foreach (var id in BadPix.App.MainWindow.CommandBarItems.Where(i => i != "-")) Assert.True(IconLibrary.Has(id), id);
    }

    [Fact]
    public void Svg_path_data_quirks_are_read()
    {
        // Packed numbers, a relative arc with packed flags, implicit lines after M, S after C, close and continue.
        var g = PathData.Parse("M2 2l3-1.5.5.5a1 1 0 011 1C8 8 9 9 10 10s2 2 3 3zh2v2");
        Assert.InRange(g.Bounds.Right, 12.9, 14.1);
        Assert.Equal([1.5, -0.5, 0.25, 3], PathData.Numbers("1.5-.5.25,3"));
    }
}
