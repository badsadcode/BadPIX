using BadPix.Core;

namespace BadPix.Tests;

/// <summary>
/// 8-bit views of BadPIX's 16-bit pixels, for tests: most expectations are easiest to state in 0..255 BGRA (and were
/// written that way before increment 4b). Production code uses the 16-bit APIs.
/// </summary>
public static class Eight
{
    /// <summary>A layer's pixel as 8-bit BGRA.</summary>
    public static (byte B, byte G, byte R, byte A) PixelOf(Layer layer, int x, int y)
    {
        var (r, g, b, a) = Document.Pixel16(layer, x, y);
        return (Px.To8(b), Px.To8(g), Px.To8(r), Px.To8(a));
    }

    /// <summary>The visible pixel as 8-bit BGRA (transparent outside the canvas).</summary>
    public static (byte B, byte G, byte R, byte A) PixelAt(this Document doc, int x, int y)
    {
        var (r, g, b, a) = doc.ColorAt(x, y);
        return (Px.To8(Px.Q(b)), Px.To8(Px.Q(g)), Px.To8(Px.Q(r)), Px.To8(Px.Q(a)));
    }

    /// <summary>One layer as an 8-bit BGRA buffer of the canvas.</summary>
    public static byte[] LayerToBgra(this Document doc, Layer layer) => ReferenceCompositor.ToBgra8(doc.LayerToRgba16(layer));

    /// <summary>A mask value as 0..255.</summary>
    public static byte ValueAt(this LayerMask m, int x, int y) => Px.To8(Px.Q(m.Value(x, y)));

    /// <summary>A tile as 8-bit BGRA bytes (Tile.Size² × 4).</summary>
    public static byte[] Bgra(this TileData t) => ReferenceCompositor.ToBgra8(t.Values);

    /// <summary>A tile of one colour, given as 8-bit B, G, R, A (the order tests were written in).</summary>
    public static TileData Solid(byte b, byte g, byte r, byte a) => TileData.Solid(Px.From8(r), Px.From8(g), Px.From8(b), Px.From8(a));

    /// <summary>A tile from 8-bit BGRA bytes.</summary>
    public static TileData Tile8(byte[] bgra)
    {
        var v = new ushort[BadPix.Core.Tile.Values];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            v[i] = Px.From8(bgra[i + 2]); v[i + 1] = Px.From8(bgra[i + 1]); v[i + 2] = Px.From8(bgra[i]); v[i + 3] = Px.From8(bgra[i + 3]);
        }
        return TileData.Wrap(v);
    }

    /// <summary>Byte offset of pixel (x, y) in an 8-bit BGRA tile (what Tile.Stride used to be).</summary>
    public const int Stride = BadPix.Core.Tile.Size * 4;
}
