namespace BadPix.Core;

/// <summary>
/// Pixels are stored in square tiles (docs/ARCHITECTURE.md §5.2). A missing tile means "fully transparent", so empty
/// areas cost nothing. Tile data is immutable once created: painting makes new tiles, and the undo history simply keeps
/// references to the old ones.
/// </summary>
public static class Tile
{
    /// <summary>Tile edge in pixels. 256 for now; to be confirmed by measurement (ARCHITECTURE.md §5.2 [verify]).</summary>
    public const int Size = 256;
    /// <summary>Bytes per pixel of the increment-1 format: BGRA, 8 bits per channel, straight (not premultiplied) alpha.</summary>
    public const int BytesPerPixel = 4;
    public const int Stride = Size * BytesPerPixel;
    public const int ByteCount = Size * Stride;

    /// <summary>Number of tiles needed to cover <paramref name="pixels"/> pixels.</summary>
    public static int CountFor(int pixels) => (pixels + Size - 1) / Size;

    /// <summary>The tile column/row holding pixel <paramref name="px"/>, also left of / above the canvas (negative).</summary>
    public static int Of(int px) => px >= 0 ? px / Size : (px + 1) / Size - 1;
}

/// <summary>A pixel rectangle, <see cref="X1"/> and <see cref="Y1"/> exclusive.</summary>
public readonly record struct PixelRect(int X0, int Y0, int X1, int Y1)
{
    public static PixelRect Canvas(int w, int h) => new(0, 0, w, h);
    public bool Contains(int x, int y) => x >= X0 && y >= Y0 && x < X1 && y < Y1;
}

/// <summary>Position of a tile in the tile grid (not in pixels).</summary>
public readonly record struct TileKey(int X, int Y)
{
    public override string ToString() => $"({X},{Y})";
}

/// <summary>
/// One tile's pixels: <see cref="Tile.Size"/>² BGRA8 straight-alpha pixels, row by row. Immutable by contract: whoever
/// creates one hands over the array and never writes to it again.
/// </summary>
public sealed class TileData
{
    private readonly byte[] _pixels;

    private TileData(byte[] pixels) => _pixels = pixels;

    /// <summary>Takes ownership of <paramref name="pixels"/> (must be exactly <see cref="Tile.ByteCount"/> bytes).</summary>
    public static TileData Wrap(byte[] pixels)
    {
        if (pixels.Length != Tile.ByteCount) throw new ArgumentException($"A tile has {Tile.ByteCount} bytes, not {pixels.Length}.", nameof(pixels));
        return new TileData(pixels);
    }

    /// <summary>A tile filled with one colour (straight-alpha BGRA).</summary>
    public static TileData Solid(byte b, byte g, byte r, byte a)
    {
        var px = new byte[Tile.ByteCount];
        uint v = (uint)(b | g << 8 | r << 16 | a << 24);
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(px.AsSpan()).Fill(v);
        return new TileData(px);
    }

    public ReadOnlySpan<byte> Pixels => _pixels;

    /// <summary>True when every pixel has alpha 0 (such a tile can be dropped: missing = transparent).</summary>
    public bool IsFullyTransparent()
    {
        var px = _pixels;
        for (int i = 3; i < px.Length; i += 4) if (px[i] != 0) return false;
        return true;
    }

    /// <summary>True when every pixel is opaque white (a mask tile that reveals everything: missing = white).</summary>
    public bool IsOpaqueWhite()
    {
        foreach (uint v in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(_pixels.AsSpan()))
            if (v != 0xFFFFFFFF) return false;
        return true;
    }
}

/// <summary>
/// The tiles of one layer (or mask): a sparse map from <see cref="TileKey"/> to <see cref="TileData"/>. The map is
/// mutable (it is the layer's current state); the tiles in it are not. A missing tile means the default: transparent
/// for pixels, white ("show everything") for masks.
/// </summary>
public sealed class TileSet(bool whiteByDefault = false)
{
    private readonly Dictionary<TileKey, TileData> _tiles = [];

    /// <summary>Missing tiles are opaque white (masks) instead of transparent (pixels).</summary>
    public bool WhiteByDefault { get; } = whiteByDefault;
    public int Count => _tiles.Count;
    public IEnumerable<KeyValuePair<TileKey, TileData>> Tiles => _tiles;

    /// <summary>The tile at <paramref name="key"/>, or null when it holds the default (not stored).</summary>
    public TileData? Get(TileKey key) => _tiles.GetValueOrDefault(key);

    /// <summary>Stores a tile; null (or a tile that equals the default) removes it.</summary>
    public void Set(TileKey key, TileData? data)
    {
        if (data == null || (WhiteByDefault ? data.IsOpaqueWhite() : data.IsFullyTransparent())) _tiles.Remove(key);
        else _tiles[key] = data;
    }
}
