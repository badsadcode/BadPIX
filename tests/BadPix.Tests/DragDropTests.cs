using BadPix.App.Docking;
using BadPix.Core;

namespace BadPix.Tests;

/// <summary>Drag and drop: panels between tab groups, and layers in the layer tree.</summary>
public class DragDropTests
{
    private static DockLayout Layout() => new()
    {
        Left = [new DockGroup { Panels = ["brushes"], Selected = "brushes" }, new DockGroup { Panels = ["navigator", "histogram"], Selected = "navigator", Size = 1 }],
        Right = [new DockGroup { Panels = ["colour", "adjustments"], Selected = "colour" }, new DockGroup { Panels = ["layers", "pen"], Selected = "layers" }],
    };

    [Fact]
    public void A_panel_dropped_on_tabs_joins_them_and_its_old_group_disappears_when_empty()
    {
        var l = Layout();
        l.DockAsTab("brushes", l.Right[1], 1);
        Assert.Equal(["layers", "brushes", "pen"], l.Right[1].Panels);
        Assert.Equal("brushes", l.Right[1].Selected);
        Assert.Single(l.Left);                                    // the empty brushes group went away
        Assert.Equal(new[] { "brushes", "navigator", "histogram", "colour", "adjustments", "layers", "pen" }.Order(), l.AllPanels().Order());
    }

    [Fact]
    public void Dragging_a_tab_along_its_own_strip_reorders()
    {
        var l = Layout();
        l.DockAsTab("colour", l.Right[0], 2);                     // past "adjustments"
        Assert.Equal(["adjustments", "colour"], l.Right[0].Panels);
        l.DockAsTab("colour", l.Right[0], 0);
        Assert.Equal(["colour", "adjustments"], l.Right[0].Panels);
    }

    [Fact]
    public void A_panel_dropped_on_a_group_edge_gets_its_own_group_there()
    {
        var l = Layout();
        l.Right[0].Size = 2;
        l.DockBeside("histogram", DockZone.Right, l.Right[0], after: true);
        Assert.Equal(3, l.Right.Count);
        Assert.Equal(["histogram"], l.Right[1].Panels);
        Assert.Equal(1, l.Right[0].Size);                         // shares the space it was dropped on
        Assert.Equal(1, l.Right[1].Size);
        Assert.Equal(["navigator"], l.Left[1].Panels);

        l.DockBeside("histogram", DockZone.Right, l.Right[1], after: false);   // onto itself: nothing changes
        Assert.Equal(3, l.Right.Count);

        l.DockAtEdge("pen", DockZone.Bottom, atStart: false);
        Assert.Equal(["pen"], Assert.Single(l.Bottom).Panels);
        Assert.Equal(["layers"], l.Right[2].Panels);
    }

    [Fact]
    public void A_floating_panel_docks_back_by_dropping_it()
    {
        var l = Layout();
        l.Float("navigator", 100, 100, 300, 300);
        Assert.True(l.IsFloating("navigator"));
        l.DockAsTab("navigator", l.Right[0], 0);
        Assert.False(l.IsFloating("navigator"));
        Assert.Equal(["navigator", "colour", "adjustments"], l.Right[0].Panels);
    }

    private static (Document Doc, Layer Bottom, Layer Mid, Layer Group, Layer Inner) Tree()
    {
        var doc = Document.CreateBlank(64, 64, null);
        var bottom = doc.ActiveLayer;
        doc.History.Push(LayerOps.Add(doc));
        var mid = doc.ActiveLayer;
        doc.History.Push(LayerOps.Add(doc));
        var inner = doc.ActiveLayer;
        doc.History.Push(LayerOps.GroupActive(doc)!);
        var group = doc.ActiveLayer;
        return (doc, bottom, mid, group, inner);     // top level, bottom first: bottom, mid, group[inner]
    }

    [Fact]
    public void Layers_can_be_dropped_anywhere_in_the_tree_and_undone()
    {
        var (doc, bottom, mid, group, inner) = Tree();
        var step = LayerOps.MoveTo(doc, bottom, group, 1);       // into the group, above "inner"
        Assert.NotNull(step);
        doc.History.Push(step!);
        Assert.Equal([mid, group], doc.Layers);
        Assert.Equal([inner, bottom], group.Children);
        Assert.Same(bottom, doc.ActiveLayer);

        doc.History.Push(LayerOps.MoveTo(doc, inner, null, 0)!);  // out of the group, to the very bottom
        Assert.Equal([inner, mid, group], doc.Layers);

        var target = new DocumentHistoryTarget(doc);
        doc.History.Undo(target); doc.History.Undo(target);
        Assert.Equal([bottom, mid, group], doc.Layers);
        Assert.Equal([inner], group.Children);
    }

    [Fact]
    public void Moving_within_the_same_list_counts_from_before_the_move()
    {
        var (doc, bottom, mid, group, _) = Tree();
        doc.History.Push(LayerOps.MoveTo(doc, bottom, null, 3)!);  // to the top (index after the last)
        Assert.Equal([mid, group, bottom], doc.Layers);
        Assert.Null(LayerOps.MoveTo(doc, bottom, null, 3));      // already there
        Assert.Null(LayerOps.MoveTo(doc, mid, null, 1));         // dropped just above itself: same place
        Assert.Null(LayerOps.MoveTo(doc, group, group, 0));      // a group into itself
    }
}
