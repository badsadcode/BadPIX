using System.IO.Compression;
using System.Text;
using BadPix.Core;
using BadPix.Gpu;
using BadPix.ProjectIO;

namespace BadPix.Tests;

public class GroupMaskTests
{
    private static byte[] Pattern(int w, int h, int seed, bool alphaRamp)
    {
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int i = (y * w + x) * 4;
            px[i] = (byte)((x * 3 + seed * 40) & 255);
            px[i + 1] = (byte)((y * 2 + seed * 90) & 255);
            px[i + 2] = (byte)(((x ^ y) + seed * 17) & 255);
            px[i + 3] = alphaRamp ? (byte)((x + y + seed * 30) % 256) : (byte)255;
        }
        return px;
    }

    /// <summary>A grey ramp mask (left black → right white) with a hole, on a 300×300 canvas.</summary>
    private static LayerMask RampMask(int seed)
    {
        var m = new LayerMask();
        var px = new byte[300 * 300 * 4];
        for (int y = 0; y < 300; y++)
        for (int x = 0; x < 300; x++)
        {
            int i = (y * 300 + x) * 4;
            byte v = (byte)Math.Clamp((x + seed * 20) * 255 / 300, 0, 255);
            if (Math.Abs(x - 150) < 30 && Math.Abs(y - 150) < 30) v = 0;
            px[i] = px[i + 1] = px[i + 2] = v; px[i + 3] = 255;
        }
        Document.LayerFromBgra(m.Tiles, 300, 300, px);
        return m;
    }

    private static Layer Raster(string name, int seed, bool ramp, BlendMode blend = BlendMode.Normal, float opacity = 1)
    {
        var l = new Layer(name) { Blend = blend, Opacity = opacity };
        Document.LayerFromBgra(l.Tiles, 300, 300, Pattern(300, 300, seed, ramp));
        return l;
    }

    /// <summary>
    /// Background; an isolated Multiply group (with mask, 70 %) holding a masked layer and a nested pass-through group
    /// (60 %) with a Screen layer; a hidden group; a top layer with a disabled mask.
    /// </summary>
    private static Document Tree()
    {
        var doc = new Document(300, 300);
        doc.AddLayerRaw(Raster("bg", 1, false));

        var g = new Layer("multiply group", isGroup: true) { Blend = BlendMode.Multiply, Opacity = 0.7f, Mask = RampMask(0) };
        var masked = Raster("masked", 2, true, BlendMode.Overlay);
        masked.Mask = RampMask(3);
        Document.AddChildRaw(g, masked);
        var pass = new Layer("pass", isGroup: true) { Opacity = 0.6f };
        Document.AddChildRaw(pass, Raster("screen", 4, true, BlendMode.Screen, 0.8f));
        Document.AddChildRaw(g, pass);
        doc.AddLayerRaw(g);

        var hidden = new Layer("hidden", isGroup: true) { Visible = false };
        Document.AddChildRaw(hidden, Raster("never seen", 5, false));
        doc.AddLayerRaw(hidden);

        var top = Raster("top", 6, true, BlendMode.Difference, 0.5f);
        top.Mask = RampMask(1);
        top.MaskEnabled = false;
        doc.AddLayerRaw(top);
        return doc;
    }

    private static (GpuDevice, CanvasRenderer, DocumentGpu) Gpu(Document doc)
    {
        var dev = GpuDevice.TryCreate(out var reason, forceWarp: true) ?? throw new InvalidOperationException(reason);
        var r = new CanvasRenderer(dev);
        return (dev, r, new DocumentGpu(r, doc));
    }

    private static void AssertSame(byte[] expected, byte[] actual, string what)
    {
        int worst = 0, at = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            int d = Math.Abs(expected[i] - actual[i]);
            if (d > worst) { worst = d; at = i; }
        }
        Assert.True(worst <= 1, $"{what}: GPU differs by {worst} at pixel {at / 4 % 300},{at / 4 / 300} channel {at % 4}");
    }

    [Fact]
    public void Gpu_composites_groups_pass_through_and_masks_like_the_reference()
    {
        var doc = Tree();
        var (dev, r, g) = Gpu(doc);
        using (dev) using (r) using (g)
            AssertSame(ReferenceCompositor.Composite(doc), g.ReadComposite(), "tree");
    }

    [Fact]
    public void Gpu_follows_tree_edits()
    {
        var doc = Tree();
        var (dev, r, g) = Gpu(doc);
        using (dev) using (r) using (g)
        {
            g.ReadComposite();
            doc.Layers[3].MaskEnabled = true;                       // enable the top mask
            doc.Layers[1].Blend = BlendMode.PassThrough;            // the multiply group becomes pass-through
            doc.Layers[2].Visible = true;                           // show the hidden group
            doc.Layers[1].Children[0].Mask = null;                  // drop a mask
            g.SyncLayers();
            AssertSame(ReferenceCompositor.Composite(doc), g.ReadComposite(), "after edits");
        }
    }

    [Fact]
    public void Painting_a_mask_on_the_gpu_matches_the_reference()
    {
        var brush = new BrushSettings { Size = 50, Hardness = 0.4f, Flow = 0.6f, Opacity = 0.9f, Color = (0, 0, 0) };
        var dabs = new StrokeBuilder(brush);
        var all = Enumerable.Range(0, 120).SelectMany(i => dabs.Add(20 + i * 2.2, 60 + i, 0.3f + i / 200f, true)).ToList();

        var cpu = Tree();
        var cpuLayer = cpu.Layers[1];                                // the group's mask (partly white by default)
        var reference = new ReferenceStroke(cpu, cpuLayer, brush, mask: true);
        foreach (var d in all) reference.Apply(d);
        reference.Commit("Paint mask");

        var gpuDoc = Tree();
        var (dev, r, g) = Gpu(gpuDoc);
        using (dev) using (r) using (g)
        {
            var layer = gpuDoc.Layers[1];
            g.BeginStroke(brush, layer, mask: true);
            g.AddDabs(all);
            var (l, mask, tiles) = g.CommitStroke();
            Assert.True(mask);
            foreach (var (k, px) in tiles) l!.Mask!.Tiles.Set(k, TileData.FromBytes(px));
            for (int y = 0; y < 300; y += 7)
            for (int x = 0; x < 300; x += 7)
                Assert.InRange(layer.Mask!.ValueAt(x, y) - cpuLayer.Mask!.ValueAt(x, y), -1, 1);
            AssertSame(ReferenceCompositor.Composite(gpuDoc), g.ReadComposite(), "after mask stroke");
        }
    }

    [Fact]
    public void A_new_mask_on_an_empty_tile_starts_white()
    {
        var doc = Document.CreateBlank(512, 256, (255, 0, 0));
        doc.History.Push(LayerOps.AddMask(doc)!);
        Assert.True(doc.EditMask);
        var s = new ReferenceStroke(doc, new BrushSettings { Size = 20, Color = (0, 0, 0), Hardness = 1 });
        s.Apply(new Dab(400, 100, 10, 1, 1));
        s.Commit("Paint mask");
        Assert.Equal(0, doc.ActiveLayer.Mask!.ValueAt(400, 100));     // painted black: hidden
        Assert.Equal(255, doc.ActiveLayer.Mask!.ValueAt(300, 200));   // untouched part of that tile: white
        Assert.Equal(0, doc.PixelAt(400, 100).A);
        Assert.Equal(255, doc.PixelAt(300, 200).R);
    }

    [Fact]
    public void Group_ungroup_and_moving_in_and_out_of_groups_undo_exactly()
    {
        var doc = Document.CreateBlank(256, 256, (255, 255, 255));
        var target = new DocumentHistoryTarget(doc);
        var bg = doc.ActiveLayer;
        doc.History.Push(LayerOps.Add(doc, "A"));
        var a = doc.ActiveLayer;
        doc.History.Push(LayerOps.GroupActive(doc)!);
        var group = doc.ActiveLayer;
        Assert.True(group.IsGroup);
        Assert.Equal([bg, group], doc.Layers);
        Assert.Equal([a], group.Children);

        doc.History.Push(LayerOps.Add(doc, "B"));                    // active group is expanded: B goes inside, on top
        var b = doc.ActiveLayer;
        Assert.Equal([a, b], group.Children);
        doc.History.Push(LayerOps.Move(doc, +1)!);                   // B steps out of the top of the group
        Assert.Equal([bg, group, b], doc.Layers);
        doc.History.Push(LayerOps.Move(doc, -1)!);                   // and back in (the group is expanded)
        Assert.Equal([a, b], group.Children);

        doc.ActiveLayer = group;
        doc.History.Push(LayerOps.Ungroup(doc)!);
        Assert.Equal([bg, a, b], doc.Layers);

        while (doc.History.CanUndo) doc.History.Undo(target);
        Assert.Equal([bg], doc.Layers);
        while (doc.History.CanRedo) doc.History.Redo(target);
        Assert.Equal([bg, a, b], doc.Layers);
        Assert.DoesNotContain(group, doc.AllLayers()); // the group is gone again (its object is only kept by undo)
    }

    [Fact]
    public void Deleting_and_duplicating_a_group_takes_its_contents_along()
    {
        var doc = Tree();
        doc.ActiveLayer = doc.Layers[1];
        doc.History.Push(LayerOps.Duplicate(doc));
        var copy = doc.ActiveLayer;
        Assert.True(copy.IsGroup);
        Assert.Equal(doc.Layers[1].Children.Count, copy.Children.Count);
        Assert.NotSame(doc.Layers[1].Children[0], copy.Children[0]);
        Assert.Same(doc.Layers[1].Children[0].Tiles.Get(new TileKey(0, 0)), copy.Children[0].Tiles.Get(new TileKey(0, 0)));
        var before = ReferenceCompositor.Composite(doc);
        doc.History.Push(LayerOps.Delete(doc)!);
        Assert.DoesNotContain(copy, doc.AllLayers());
        doc.History.Undo(new DocumentHistoryTarget(doc));
        Assert.Equal(before, ReferenceCompositor.Composite(doc));
    }

    [Fact]
    public void Merge_down_applies_the_upper_mask_and_refuses_a_masked_lower_layer()
    {
        var doc = new Document(300, 300);
        doc.AddLayerRaw(Raster("low", 1, false));
        var up = Raster("up", 2, true, BlendMode.Multiply, 0.8f);
        up.Mask = RampMask(2);
        doc.AddLayerRaw(up);
        doc.ActiveLayer = up;
        var expected = ReferenceCompositor.Composite(doc);
        doc.History.Push(LayerOps.MergeDown(doc)!);
        Assert.Single(doc.Layers);
        var merged = ReferenceCompositor.Composite(doc);
        for (int i = 0; i < expected.Length; i++) Assert.InRange(merged[i] - expected[i], -1, 1);

        doc.History.Undo(new DocumentHistoryTarget(doc));
        doc.Layers[0].Mask = new LayerMask();
        Assert.False(LayerOps.CanMergeDown(doc, out var why));
        Assert.Contains("mask", why);
    }

    [Fact]
    public void Apply_mask_burns_it_into_transparency()
    {
        var doc = Document.CreateBlank(300, 300, (10, 200, 30));
        doc.ActiveLayer.Mask = RampMask(0);
        var expected = ReferenceCompositor.Composite(doc);
        doc.History.Push(LayerOps.ApplyMask(doc)!);
        Assert.Null(doc.ActiveLayer.Mask);
        var after = ReferenceCompositor.Composite(doc);
        for (int i = 0; i < expected.Length; i++) Assert.InRange(after[i] - expected[i], -1, 1);
    }

    [Fact]
    public void Groups_and_masks_survive_save_and_load()
    {
        var doc = Tree();
        doc.ActiveLayer = doc.Layers[1].Children[1];
        doc.Layers[1].Collapsed = true;
        var ms = new MemoryStream();
        ProjectFile.Write(ProjectSnapshot.Of(doc), ms);
        var back = ProjectFile.Read(new MemoryStream(ms.ToArray()));

        string Shape(Document d) => string.Join("|", d.AllLayers().Select(l =>
            $"{d.DepthOf(l)}:{l.Name}:{l.IsGroup}:{l.Visible}:{l.Opacity}:{l.Blend}:{l.Mask != null}:{l.MaskEnabled}:{l.Collapsed}"));
        Assert.Equal(Shape(doc), Shape(back));
        Assert.Equal("pass", back.ActiveLayer.Name);
        Assert.Equal(ReferenceCompositor.Composite(doc), ReferenceCompositor.Composite(back));
    }

    [Fact]
    public void Version_1_projects_still_open()
    {
        // Write a flat project, then turn it into a version-1 file (no "type", no "activeId", version 1).
        var doc = Document.CreateBlank(256, 256, (1, 2, 3));
        doc.History.Push(LayerOps.Add(doc, "Top"));
        var ms = new MemoryStream();
        ProjectFile.Write(ProjectSnapshot.Of(doc), ms);
        var src = new ZipArchive(new MemoryStream(ms.ToArray()), ZipArchiveMode.Read);
        var v1 = new MemoryStream();
        using (var dst = new ZipArchive(v1, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var e in src.Entries)
            {
                using var r = e.Open();
                using var w = dst.CreateEntry(e.FullName).Open();
                if (e.FullName != "document.json") { r.CopyTo(w); continue; }
                var json = System.Text.Json.Nodes.JsonNode.Parse(r)!;
                json["version"] = 1;
                json.AsObject().Remove("activeId");
                json["activeLayer"] = 0;
                foreach (var l in json["layers"]!.AsArray()) l!.AsObject().Remove("type");
                w.Write(Encoding.UTF8.GetBytes(json.ToJsonString()));
            }
        var back = ProjectFile.Read(new MemoryStream(v1.ToArray()));
        Assert.Equal(["Background", "Top"], back.Layers.Select(l => l.Name));
        Assert.Equal("Background", back.ActiveLayer.Name);
    }
}
