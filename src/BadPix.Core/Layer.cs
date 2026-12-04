namespace BadPix.Core;

/// <summary>
/// A raster layer: its pixels (a sparse <see cref="TileSet"/>) and how it is composited. Increment 2a; groups and
/// masks come next. Layer objects live as long as anything refers to them, the undo history included: deleting a
/// layer only takes it out of the document's list, so undo can put the very same object back.
/// </summary>
public sealed class Layer
{
    public Layer(string name) => Name = name;

    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; set; }
    public bool Visible { get; set; } = true;
    /// <summary>0..1</summary>
    public float Opacity { get; set; } = 1;
    public BlendMode Blend { get; set; } = BlendMode.Normal;
    /// <summary>No painting at all on this layer.</summary>
    public bool LockPixels { get; set; }
    /// <summary>Painting keeps the existing transparency ("alpha lock": paint only where there is already something).</summary>
    public bool LockAlpha { get; set; }
    public TileSet Tiles { get; } = new();

    /// <summary>A copy that shares the (immutable) tiles: duplicating a layer costs no pixel memory.</summary>
    public Layer Duplicate(string name)
    {
        var copy = new Layer(name) { Visible = Visible, Opacity = Opacity, Blend = Blend, LockPixels = LockPixels, LockAlpha = LockAlpha };
        foreach (var (k, t) in Tiles.Tiles) copy.Tiles.Set(k, t);
        return copy;
    }

    public override string ToString() => Name;
}

/// <summary>Everything about the layer stack except pixels: used by undo to put the stack back exactly as it was.</summary>
public sealed record LayerStackState(IReadOnlyList<LayerState> Layers, Guid ActiveId);

public sealed record LayerState(Layer Layer, string Name, bool Visible, float Opacity, BlendMode Blend, bool LockPixels, bool LockAlpha)
{
    public static LayerState Of(Layer l) => new(l, l.Name, l.Visible, l.Opacity, l.Blend, l.LockPixels, l.LockAlpha);

    public void ApplyTo(Layer l)
    {
        l.Name = Name; l.Visible = Visible; l.Opacity = Opacity; l.Blend = Blend; l.LockPixels = LockPixels; l.LockAlpha = LockAlpha;
    }
}
