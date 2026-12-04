namespace BadPix.Core;

/// <summary>
/// Pixels are stored in square tiles (docs/ARCHITECTURE.md §5.2). A missing tile means "fully transparent", so empty
/// areas cost nothing. Tile data is immutable once created: painting makes new tiles, and the undo history simply keeps
/// references to the old ones.
///
/// Since increment 4b every tile is RGBA, 16 bits per channel (0..65535), straight (not premultiplied) alpha: what the GPU
/// calls R16G16B16A16_UNorm, so tiles go to and from the graphics card as they are. 8-bit only exists at the edges
/// (opening and exporting 8-bit files, the clipboard, thumbnails): <see cref="Px.From8"/> and <see cref="Px.To8"/>.
/// </summary>
public static class Tile
{
    /// <summary>Tile edge in pixels.</summary>
    public const int Size = 256;
    /// <summary>Values per pixel: R, G, B, A.</summary>
    public const int Channels = 4;
    /// <summary>Values (ushort) in one row of a tile.</summary>
    public const int RowValues = Size * Channels;
    /// <summary>Values (ushort) in a whole tile.</summary>
    public const int Values = Size * RowValues;
    /// <summary>Bytes in one row (for the GPU) and in a whole tile.</summary>
    public const int RowBytes = RowValues * 2, ByteCount = Values * 2;

    /// <summary>Number of tiles needed to cover <paramref name="pixels"/> pixels.</summary>
    public static int CountFor(int pixels) => (pixels + Size - 1) / Size;

    /// <summary>The tile column/row holding pixel <paramref name="px"/>, also left of / above the canvas (negative).</summary>
    public static int Of(int px) => px >= 0 ? px / Size : (px + 1) / Size - 1;

    /// <summary>Index of pixel (x, y) of a tile (0..255 each) in its values: R at +0, G +1, B +2, A +3.</summary>
    public static int Index(int x, int y) => y * RowValues + x * Channels;
}

/// <summary>Converting single channel values between 8-bit, 16-bit and 0..1 floats.</summary>
public static class Px
{
    public const ushort Max = 65535;
    /// <summary>8-bit → 16-bit, exactly (255 → 65535).</summary>
    public static ushort From8(byte v) => (ushort)(v * 257);
    /// <summary>16-bit → 8-bit, rounded.</summary>
    public static byte To8(ushort v) => (byte)((v * 255 + 32767) / 65535);
    /// <summary>0..1 → 16-bit, rounded and clamped.</summary>
    public static ushort Q(float v) => v <= 0 ? (ushort)0 : v >= 1 ? Max : (ushort)(v * 65535f + 0.5f);
    public static ushort Q(double v) => v <= 0 ? (ushort)0 : v >= 1 ? Max : (ushort)(v * 65535.0 + 0.5);
    public static float F(ushort v) => v * (1f / 65535f);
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
/// One tile's pixels: <see cref="Tile.Size"/>² RGBA16 straight-alpha pixels, row by row. Immutable by contract: whoever
/// creates one hands over the array and never writes to it again.
/// </summary>
public sealed class TileData
{
    private readonly ushort[] _v;

    private TileData(ushort[] values) => _v = values;

    /// <summary>Takes ownership of <paramref name="values"/> (exactly <see cref="Tile.Values"/> long).</summary>
    public static TileData Wrap(ushort[] values)
    {
        if (values.Length != Tile.Values) throw new ArgumentException($"A tile has {Tile.Values} values, not {values.Length}.", nameof(values));
        return new TileData(values);
    }

    /// <summary>From raw little-endian bytes (a file or the GPU), <see cref="Tile.ByteCount"/> long.</summary>
    public static TileData FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Tile.ByteCount) throw new ArgumentException($"A tile has {Tile.ByteCount} bytes, not {bytes.Length}.", nameof(bytes));
        var v = new ushort[Tile.Values];
        bytes.CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(v.AsSpan()));
        return new TileData(v);
    }

    /// <summary>A tile filled with one colour (straight-alpha RGBA16).</summary>
    public static TileData Solid(ushort r, ushort g, ushort b, ushort a)
    {
        var v = new ushort[Tile.Values];
        ulong pattern = r | (ulong)g << 16 | (ulong)b << 32 | (ulong)a << 48;
        System.Runtime.InteropServices.MemoryMarshal.Cast<ushort, ulong>(v.AsSpan()).Fill(pattern);
        return new TileData(v);
    }

    /// <summary>The pixels: R, G, B, A per pixel, rows of <see cref="Tile.RowValues"/>.</summary>
    public ReadOnlySpan<ushort> Values => _v;

    /// <summary>The same as raw little-endian bytes (for the GPU and files).</summary>
    public ReadOnlySpan<byte> Bytes => System.Runtime.InteropServices.MemoryMarshal.AsBytes(_v.AsSpan());

    /// <summary>True when every pixel has alpha 0 (such a tile can be dropped: missing = transparent).</summary>
    public bool IsFullyTransparent()
    {
        var v = _v;
        for (int i = 3; i < v.Length; i += 4) if (v[i] != 0) return false;
        return true;
    }

    /// <summary>True when every pixel is opaque white (a mask tile that reveals everything: missing = white).</summary>
    public bool IsOpaqueWhite()
    {
        foreach (ulong p in System.Runtime.InteropServices.MemoryMarshal.Cast<ushort, ulong>(_v.AsSpan()))
            if (p != ulong.MaxValue) return false;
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
