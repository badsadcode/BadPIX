using System.Numerics;
using BadPix.Core;

namespace BadPix.Tests;

public class CoreTests
{
    [Fact]
    public void Dabs_are_evenly_spaced_however_the_samples_arrive()
    {
        var brush = new BrushSettings { Size = 20, Spacing = 0.25f }; // 5 px apart
        // The same 100 px line, delivered in 3 samples and in 37 samples.
        List<Dab> Draw(int n)
        {
            var b = new StrokeBuilder(brush);
            return Enumerable.Range(0, n + 1).SelectMany(i => b.Add(i * 100.0 / n, 10, 1, hasPressure: false)).ToList();
        }
        var few = Draw(3);
        var many = Draw(37);
        Assert.Equal(21, few.Count); // 0, 5, ..., 100
        Assert.Equal(few.Count, many.Count);
        for (int i = 0; i < few.Count; i++)
        {
            Assert.Equal(i * 5f, few[i].X, 3);
            Assert.Equal(few[i].X, many[i].X, 3);
        }
    }

    [Fact]
    public void Pressure_scales_the_size_between_minimum_and_full()
    {
        var brush = new BrushSettings { Size = 100, MinSizeFraction = 0.1f };
        Assert.Equal(5f, new StrokeBuilder(brush).Add(0, 0, 0f, true)[0].Radius, 3);   // 10 % of 100, halved
        Assert.Equal(50f, new StrokeBuilder(brush).Add(0, 0, 1f, true)[0].Radius, 3);
        Assert.Equal(50f, new StrokeBuilder(brush).Add(0, 0, 0f, false)[0].Radius, 3); // a mouse has no pressure: full size
    }

    [Fact]
    public void Coverage_is_full_inside_zero_outside_and_soft_in_between()
    {
        Assert.Equal(1f, BrushMath.Coverage(0, 10, 1));
        Assert.Equal(0f, BrushMath.Coverage(11, 10, 1));
        Assert.Equal(0.5f, BrushMath.Coverage(10, 10, 1), 3);          // the anti-aliased edge
        float mid = BrushMath.Coverage(7, 10, 0.5f);
        Assert.InRange(mid, 0.1f, 0.9f);
        Assert.True(BrushMath.Coverage(4, 10, 0.5f) > mid);
    }

    [Fact]
    public void Paint_merge_is_source_over_in_straight_alpha()
    {
        // Half-transparent red over opaque white = pink, still opaque.
        var (r, g, b, a) = BrushMath.Merge(1, 1, 1, 1, 0.5f, BrushMode.Paint, 1, 0, 0);
        Assert.Equal((1f, 0.5f, 0.5f, 1f), (r, g, b, a));
        // Over nothing: the brush colour itself, half transparent (not darkened by "black transparent").
        (r, g, b, a) = BrushMath.Merge(0, 0, 0, 0, 0.5f, BrushMode.Paint, 1, 0, 0);
        Assert.Equal((1f, 0f, 0f, 0.5f), (r, g, b, a));
    }

    [Fact]
    public void Undo_and_redo_restore_exactly_the_touched_tiles()
    {
        var doc = Document.CreateBlank(600, 300, (255, 255, 255));
        var untouched = doc.ActiveLayer.Tiles.Get(new TileKey(2, 1));
        var stroke = new ReferenceStroke(doc, new BrushSettings { Size = 10, Color = (0, 0, 0) });
        stroke.Apply(new Dab(100, 100, 5, 1, 1));
        var step = stroke.Commit("Brush");
        doc.History.Push(step);
        Assert.Equal(0, doc.PixelAt(100, 100).R);

        doc.History.Undo(new DocumentHistoryTarget(doc));
        Assert.Equal(255, doc.PixelAt(100, 100).R);
        Assert.Same(untouched, doc.ActiveLayer.Tiles.Get(new TileKey(2, 1)));
        Assert.Single(step.Tiles); // one tile touched, one tile stored

        doc.History.Redo(new DocumentHistoryTarget(doc));
        Assert.Equal(0, doc.PixelAt(100, 100).R);
    }

    [Fact]
    public void History_drops_the_oldest_steps_when_over_budget()
    {
        var doc = Document.CreateBlank(256, 256, (255, 255, 255));
        doc.History.BudgetBytes = Tile.ByteCount * 5; // room for two steps (each keeps a before and an after tile)
        for (int i = 0; i < 4; i++)
        {
            var s = new ReferenceStroke(doc, new BrushSettings { Color = ((byte)i, 0, 0) });
            s.Apply(new Dab(10, 10, 3, 1, 1));
            doc.History.Push(s.Commit($"Brush {i}"));
        }
        Assert.Equal(2, doc.History.UndoCount);
        Assert.Equal("Brush 3", doc.History.UndoLabel);
    }

    [Fact]
    public void Transparent_tiles_are_not_stored()
    {
        var doc = Document.CreateBlank(1000, 1000, null);
        Assert.Equal(0, doc.ActiveLayer.Tiles.Count);
        doc.ActiveLayer.Tiles.Set(new TileKey(0, 0), TileData.Solid(1, 2, 3, 0));
        Assert.Equal(0, doc.ActiveLayer.Tiles.Count);
    }

    [Fact]
    public void Edge_tiles_are_filled_only_inside_the_canvas()
    {
        var doc = Document.CreateBlank(300, 300, (255, 0, 0));
        Assert.Equal(255, doc.PixelAt(299, 299).A);
        var edge = doc.ActiveLayer.Tiles.Get(new TileKey(1, 1))!.Pixels;
        Assert.Equal(0, edge[(50 * Tile.Size + 50) * 4 + 3]); // pixel (306, 306): outside
    }

    [Fact]
    public void Bgra_round_trip_is_lossless()
    {
        var rnd = new Random(42);
        var px = new byte[513 * 257 * 4];
        rnd.NextBytes(px);
        var doc = Document.FromBgra(513, 257, px);
        Assert.Equal(px, doc.LayerToBgra(doc.ActiveLayer));
    }

    [Fact]
    public void View_transform_round_trips_with_zoom_rotation_and_mirror()
    {
        var v = new ViewTransform();
        v.Fit(4000, 3000, 1600, 900);
        v.ZoomAround(new Vector2(300, 200), 3.7);
        v.RotateAround(new Vector2(800, 450), 0.6);
        v.ToggleMirror(new Vector2(800, 450));
        var docPt = new Vector2(1234.5f, 987.25f);
        var back = v.ToDoc(v.ToScreen(docPt));
        Assert.Equal(docPt.X, back.X, 2);
        Assert.Equal(docPt.Y, back.Y, 2);
        var s = v.ToScreen(docPt);
        var (dx, dy) = v.ToDoc(s.X, s.Y);
        Assert.Equal(docPt.X, dx, 2);
        Assert.Equal(docPt.Y, dy, 2);
    }

    [Fact]
    public void Zooming_keeps_the_point_under_the_cursor_still()
    {
        var v = new ViewTransform();
        v.Fit(2000, 1000, 1000, 600);
        var anchor = new Vector2(321, 123);
        var before = v.ToDoc(anchor);
        v.ZoomAround(anchor, 2.5);
        var after = v.ToDoc(anchor);
        Assert.Equal(before.X, after.X, 2);
        Assert.Equal(before.Y, after.Y, 2);
    }
}
