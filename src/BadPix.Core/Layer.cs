namespace BadPix.Core;

/// <summary>
/// A grayscale mask on a layer or group: white shows, black hides, greys are in between. Stored as RGBA16 tiles with
/// R = G = B = the mask value (simple: the same tiles, GPU pool and brush as pixels; costs 4× the memory of a true
/// 8-bit mask, noted in ARCHITECTURE.md). Missing tiles are white, so a new mask costs nothing.
/// </summary>
public sealed class LayerMask
{
    public TileSet Tiles { get; } = new(whiteByDefault: true);

    /// <summary>A copy that shares the (immutable) tiles.</summary>
    public LayerMask Duplicate()
    {
        var m = new LayerMask();
        foreach (var (k, t) in Tiles.Tiles) m.Tiles.Set(k, t);
        return m;
    }

    /// <summary>Mask value 0..1 at document coordinates (1 where no tile is stored).</summary>
    public float Value(int x, int y)
    {
        int tx = Tile.Of(x), ty = Tile.Of(y);
        var t = Tiles.Get(new TileKey(tx, ty));
        return t == null ? 1f : Px.F(t.Values[Tile.Index(x - tx * Tile.Size, y - ty * Tile.Size)]);
    }
}

/// <summary>
/// A node of the layer stack: a raster layer (pixels), a group (a folder of layers) or an adjustment layer (no pixels:
/// it recolours everything below it in its group, see <see cref="Adjustment"/>). Layer objects live as long as
/// anything refers to them, the undo history included: deleting a layer only takes it out of the tree, so undo can put
/// the very same object back.
/// </summary>
public sealed class Layer
{
    public Layer(string name, bool isGroup = false)
    {
        Name = name;
        IsGroup = isGroup;
        if (isGroup) Blend = BlendMode.PassThrough;
    }

    public Guid Id { get; init; } = Guid.NewGuid();
    public bool IsGroup { get; }
    /// <summary>Set on adjustment layers (null on raster layers and groups). Immutable settings: edits replace it.</summary>
    public Adjustment? Adjustment { get; set; }
    public bool IsAdjustment => Adjustment != null;
    /// <summary>A raster layer: it has pixels of its own (groups and adjustment layers don't).</summary>
    public bool HasPixels => !IsGroup && Adjustment == null;
    public string Name { get; set; }
    public bool Visible { get; set; } = true;
    /// <summary>0..1</summary>
    public float Opacity { get; set; } = 1;
    public BlendMode Blend { get; set; } = BlendMode.Normal;
    /// <summary>No painting at all on this layer (pixels or mask).</summary>
    public bool LockPixels { get; set; }
    /// <summary>Painting keeps the existing transparency ("alpha lock": paint only where there is already something).</summary>
    public bool LockAlpha { get; set; }
    /// <summary>Pixels (raster layers; always empty for groups).</summary>
    public TileSet Tiles { get; } = new();
    public LayerMask? Mask { get; set; }
    /// <summary>A disabled mask is kept but ignored.</summary>
    public bool MaskEnabled { get; set; } = true;
    /// <summary>Group folded up in the Layers panel (view state: saved, but not undoable).</summary>
    public bool Collapsed { get; set; }

    internal readonly List<Layer> ChildList = [];
    /// <summary>Children of a group, bottom first (empty for raster layers).</summary>
    public IReadOnlyList<Layer> Children => ChildList;

    public bool HasActiveMask => Mask != null && MaskEnabled;

    /// <summary>
    /// A copy that shares the (immutable) tiles: duplicating costs no pixel memory. Groups are copied with all their
    /// children.
    /// </summary>
    public Layer Duplicate(string name)
    {
        var copy = new Layer(name, IsGroup)
        {
            Visible = Visible, Opacity = Opacity, Blend = Blend, LockPixels = LockPixels, LockAlpha = LockAlpha, Adjustment = Adjustment,
            Mask = Mask?.Duplicate(), MaskEnabled = MaskEnabled, Collapsed = Collapsed,
        };
        foreach (var (k, t) in Tiles.Tiles) copy.Tiles.Set(k, t);
        foreach (var c in ChildList) copy.ChildList.Add(c.Duplicate(c.Name));
        return copy;
    }

    /// <summary>This node and everything inside it, depth first (parent before children).</summary>
    public IEnumerable<Layer> SelfAndDescendants()
    {
        yield return this;
        foreach (var c in ChildList)
            foreach (var d in c.SelfAndDescendants()) yield return d;
    }

    public override string ToString() => Name;
}

/// <summary>
/// Everything about the document except pixels (the layer tree and the selection): undo uses it to put things back
/// exactly as they were.
/// </summary>
public sealed record LayerStackState(IReadOnlyList<Layer> Root, IReadOnlyList<LayerState> Nodes, Guid ActiveId, bool EditMask,
    Selection? Selection = null, int Width = 0, int Height = 0, ColorProfile? Profile = null)
{
    public bool SameAs(LayerStackState o) =>
        Root.SequenceEqual(o.Root) && Nodes.Count == o.Nodes.Count && Nodes.Zip(o.Nodes).All(p => p.First.SameAs(p.Second)) &&
        Selection == o.Selection && Width == o.Width && Height == o.Height && ReferenceEquals(Profile, o.Profile);
}

public sealed record LayerState(Layer Layer, string Name, bool Visible, float Opacity, BlendMode Blend, bool LockPixels, bool LockAlpha,
    LayerMask? Mask, bool MaskEnabled, IReadOnlyList<Layer> Children, Adjustment? Adjustment = null)
{
    public static LayerState Of(Layer l) =>
        new(l, l.Name, l.Visible, l.Opacity, l.Blend, l.LockPixels, l.LockAlpha, l.Mask, l.MaskEnabled, l.ChildList.ToList(), l.Adjustment);

    public void ApplyTo(Layer l)
    {
        l.Name = Name; l.Visible = Visible; l.Opacity = Opacity; l.Blend = Blend; l.LockPixels = LockPixels; l.LockAlpha = LockAlpha;
        l.Mask = Mask; l.MaskEnabled = MaskEnabled; l.Adjustment = Adjustment;
        l.ChildList.Clear();
        l.ChildList.AddRange(Children);
    }

    public bool SameAs(LayerState o) =>
        Layer == o.Layer && Name == o.Name && Visible == o.Visible && Opacity == o.Opacity && Blend == o.Blend &&
        LockPixels == o.LockPixels && LockAlpha == o.LockAlpha && Mask == o.Mask && MaskEnabled == o.MaskEnabled && ReferenceEquals(Adjustment, o.Adjustment) &&
        Children.SequenceEqual(o.Children);
}
