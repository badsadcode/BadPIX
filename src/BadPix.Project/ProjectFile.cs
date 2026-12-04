using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BadPix.Core;

namespace BadPix.ProjectIO;

/// <summary>
/// Everything a save needs, captured on the UI thread in a moment: layer properties plus references to the (immutable)
/// tiles. Writing it can then take as long as it likes on a background thread while the user keeps painting.
/// </summary>
public sealed class ProjectSnapshot
{
    public required Guid Id { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required IReadOnlyList<LayerSnapshot> Layers { get; init; }
    /// <summary>Optional PNG previews (made from the composite): shown by other tools, never read back by BadPIX.</summary>
    public byte[]? MergedPng { get; set; }
    public byte[]? ThumbPng { get; set; }

    /// <summary>Id of the active layer or group.</summary>
    public required Guid ActiveId { get; init; }

    /// <summary>The colour space of the pixels.</summary>
    public ColorProfile Profile { get; init; } = ColorProfile.Srgb;

    public static ProjectSnapshot Of(Document doc) => new()
    {
        Id = doc.Id, Width = doc.Width, Height = doc.Height, ActiveId = doc.ActiveLayer.Id, Profile = doc.Profile,
        Layers = doc.Layers.Select(LayerSnapshot.Of).ToList(),
    };
}

public sealed record LayerSnapshot(Guid Id, string Name, bool IsGroup, bool Visible, float Opacity, BlendMode Blend, bool LockPixels, bool LockAlpha,
    bool Collapsed, IReadOnlyList<KeyValuePair<TileKey, TileData>> Tiles,
    IReadOnlyList<KeyValuePair<TileKey, TileData>>? Mask, bool MaskEnabled, IReadOnlyList<LayerSnapshot> Children, Adjustment? Adjustment = null)
{
    public static LayerSnapshot Of(Layer l) => new(l.Id, l.Name, l.IsGroup, l.Visible, l.Opacity, l.Blend, l.LockPixels, l.LockAlpha,
        l.Collapsed, l.Tiles.Tiles.ToList(), l.Mask?.Tiles.Tiles.ToList(), l.MaskEnabled, l.Children.Select(Of).ToList(), l.Adjustment);
}

/// <summary>
/// The native .badpix project file (docs/ARCHITECTURE.md §9.1): a ZIP that standard tools can open.
///
///   mimetype                 "application/x-badpix" (first, uncompressed, like OpenRaster)
///   document.json            versioned description: size, the layer tree (bottom first, groups with children),
///                            which file holds each layer's tiles and mask
///                            (adjustment layers have no tiles: their settings are stored inline, "adjustment")
///   tiles/&lt;layer-id&gt;.bin     "BPXT" header (chunk version 2: RGBA16 little-endian; 1, before format 5: BGRA8), then each non-empty tile: x, y, length, zlib-compressed BGRA8 pixels
///   masks/&lt;layer-id&gt;.bin     the same for masks (grey in R=G=B; missing tiles are white)
///   profile.icc              the colour profile of the pixels, when it isn't sRGB ("colorProfile" in document.json)
///   preview/merged.png       flattened preview (at most 2048 px), preview/thumb.png (256 px)
///
/// Saving is atomic: a temporary file is written, read back and checked, then swapped in, keeping backups.
/// Loading checks everything it reads and refuses files from a newer BadPIX instead of losing what it doesn't know.
/// </summary>
public static class ProjectFile
{
    public const string Extension = ".badpix";
    public const string MimeType = "application/x-badpix";
    /// <summary>1: flat list of raster layers. 2: groups (nested "children") and masks. 3: adjustment layers, and tiles
    /// beyond the canvas edge (negative or past the size, within <see cref="Document.Reach"/>). 4: a colour profile
    /// (older versions would show the colours wrong, so they must refuse). 5: 16 bits per channel ("depth": "u16").</summary>
    public const int FormatVersion = 5;
    public const int BackupCount = 2;
    public const int MaxLayers = 1000;
    private static readonly byte[] TileMagic = "BPXT"u8.ToArray();
    private static readonly JsonSerializerOptions AdjustmentJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // ------------------------------------------------------------------ saving

    public static void Save(ProjectSnapshot snap, string path)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.WriteThrough))
            {
                Write(snap, fs);
                fs.Flush(true);
            }
            // What we wrote must load back before it replaces a good file.
            Load(temp);

            if (File.Exists(path))
            {
                RotateBackups(path);
                try { File.Replace(temp, path, BackupPath(path, 1), ignoreMetadataErrors: true); }
                catch (PlatformNotSupportedException)
                {
                    File.Copy(path, BackupPath(path, 1), overwrite: true);
                    File.Move(temp, path, overwrite: true);
                }
            }
            else File.Move(temp, path);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    public static string BackupPath(string path, int n) => $"{path}.bak{n}";

    private static void RotateBackups(string path)
    {
        for (int i = BackupCount; i >= 2; i--)
        {
            string from = BackupPath(path, i - 1), to = BackupPath(path, i);
            if (File.Exists(from)) File.Move(from, to, overwrite: true);
        }
    }

    public static void Write(ProjectSnapshot snap, Stream output)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        using (var s = zip.CreateEntry("mimetype", CompressionLevel.NoCompression).Open())
            s.Write(Encoding.ASCII.GetBytes(MimeType));

        JsonArray Nodes(IReadOnlyList<LayerSnapshot> list)
        {
            var arr = new JsonArray();
            foreach (var l in list)
            {
                var node = new JsonObject
                {
                    ["type"] = l.IsGroup ? "group" : l.Adjustment != null ? "adjustment" : "layer",
                    ["id"] = l.Id.ToString("N"), ["name"] = l.Name, ["visible"] = l.Visible, ["opacity"] = Math.Round(l.Opacity, 4),
                    ["blend"] = BlendName(l.Blend), ["lockPixels"] = l.LockPixels, ["lockAlpha"] = l.LockAlpha,
                };
                if (l.IsGroup)
                {
                    node["collapsed"] = l.Collapsed;
                    node["children"] = Nodes(l.Children);
                }
                else if (l.Adjustment != null)
                {
                    node["adjustment"] = JsonSerializer.SerializeToNode(l.Adjustment, AdjustmentJson);
                }
                else
                {
                    string tileFile = $"tiles/{l.Id:N}.bin";
                    node["tiles"] = tileFile;
                    using var ts = zip.CreateEntry(tileFile, CompressionLevel.NoCompression).Open(); // already compressed
                    WriteTiles(l.Tiles, ts);
                }
                if (l.Mask != null)
                {
                    string maskFile = $"masks/{l.Id:N}.bin";
                    node["mask"] = new JsonObject { ["tiles"] = maskFile, ["enabled"] = l.MaskEnabled };
                    using var ms = zip.CreateEntry(maskFile, CompressionLevel.NoCompression).Open();
                    WriteTiles(l.Mask, ms);
                }
                arr.Add(node);
            }
            return arr;
        }
        var layers = Nodes(snap.Layers);
        var doc = new JsonObject
        {
            ["format"] = "badpix", ["version"] = FormatVersion,
            ["app"] = "BadPIX " + typeof(ProjectFile).Assembly.GetName().Version?.ToString(3),
            ["id"] = snap.Id.ToString("N"), ["width"] = snap.Width, ["height"] = snap.Height,
            ["depth"] = "u16", ["tileSize"] = Tile.Size, ["activeId"] = snap.ActiveId.ToString("N"), ["layers"] = layers,
        };
        if (!snap.Profile.IsSrgb)
        {
            doc["colorProfile"] = new JsonObject { ["file"] = "profile.icc", ["name"] = snap.Profile.Name };
            using var ps = zip.CreateEntry("profile.icc", CompressionLevel.Optimal).Open();
            ps.Write(snap.Profile.IccBytes);
        }
        using (var s = zip.CreateEntry("document.json", CompressionLevel.Optimal).Open())
        using (var w = new Utf8JsonWriter(s, new JsonWriterOptions { Indented = true }))
            doc.WriteTo(w);
        if (snap.MergedPng != null) using (var s = zip.CreateEntry("preview/merged.png", CompressionLevel.NoCompression).Open()) s.Write(snap.MergedPng);
        if (snap.ThumbPng != null) using (var s = zip.CreateEntry("preview/thumb.png", CompressionLevel.NoCompression).Open()) s.Write(snap.ThumbPng);
    }

    private static void WriteTiles(IReadOnlyList<KeyValuePair<TileKey, TileData>> tiles, Stream s)
    {
        using var w = new BinaryWriter(s, Encoding.UTF8, leaveOpen: true);
        w.Write(TileMagic);
        w.Write(2);                 // tile chunk version: 2 = RGBA16
        w.Write(Tile.Size);
        w.Write(tiles.Count);
        var buffer = new MemoryStream();
        foreach (var (key, tile) in tiles)
        {
            buffer.SetLength(0);
            using (var z = new ZLibStream(buffer, CompressionLevel.Fastest, leaveOpen: true)) z.Write(tile.Bytes);
            w.Write(key.X); w.Write(key.Y); w.Write((int)buffer.Length);
            w.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
    }

    // ------------------------------------------------------------------ loading

    public static Document Load(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var doc = Read(fs);
            doc.ProjectPath = path;
            return doc;
        }
        catch (InvalidDataException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw; }
        catch (Exception ex)
        {
            throw new InvalidDataException($"'{Path.GetFileName(path)}' is not a valid BadPIX project: {ex.Message}", ex);
        }
    }

    public static Document Read(Stream input)
    {
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        var mime = zip.GetEntry("mimetype") ?? throw new InvalidDataException("Not a BadPIX project (no mimetype).");
        using (var r = new StreamReader(mime.Open(), Encoding.ASCII))
            if (r.ReadToEnd().Trim() != MimeType) throw new InvalidDataException("Not a BadPIX project (wrong mimetype).");

        var docEntry = zip.GetEntry("document.json") ?? throw new InvalidDataException("The project has no document.json.");
        if (docEntry.Length > 16 << 20) throw new InvalidDataException("document.json is unreasonably large.");
        JsonNode json;
        using (var s = docEntry.Open()) json = JsonNode.Parse(s) ?? throw new InvalidDataException("document.json is empty.");

        int version = json["version"]?.GetValue<int>() ?? throw new InvalidDataException("document.json has no version.");
        if (version > FormatVersion)
            throw new InvalidDataException($"This project was made by a newer BadPIX (format {version}; this one reads up to {FormatVersion}). " +
                "Update BadPIX to open it: opening it here could lose what this version doesn't understand.");
        int width = json["width"]!.GetValue<int>(), height = json["height"]!.GetValue<int>();
        if ((json["tileSize"]?.GetValue<int>() ?? Tile.Size) != Tile.Size) throw new InvalidDataException("Unsupported tile size.");
        if ((json["depth"]?.GetValue<string>() ?? "u8") is not ("u8" or "u16")) throw new InvalidDataException("Unsupported colour depth.");

        var doc = new Document(width, height) { Id = Guid.TryParse(json["id"]?.GetValue<string>(), out var id) ? id : Guid.NewGuid() };
        if (json["colorProfile"] is JsonObject cp)
        {
            string file = cp["file"]?.GetValue<string>() ?? throw new InvalidDataException("The colour profile names no file.");
            var entry = zip.GetEntry(file) ?? throw new InvalidDataException($"The colour profile '{file}' is missing from the project.");
            if (entry.Length > 4 << 20) throw new InvalidDataException("The colour profile is unreasonably large.");
            using var ps = entry.Open();
            var bytes = new MemoryStream();
            ps.CopyTo(bytes);
            try { doc.Profile = ColorProfile.Parse(bytes.ToArray()); }
            catch (NotSupportedException ex) { throw new InvalidDataException("The project's colour profile can't be read: " + ex.Message); }
        }
        var layers = json["layers"]?.AsArray() ?? throw new InvalidDataException("document.json lists no layers.");
        int total = 0;
        Layer ReadNode(JsonNode node, int depth)
        {
            if (++total > MaxLayers) throw new InvalidDataException($"A project can have up to {MaxLayers} layers and groups.");
            string type = node["type"]?.GetValue<string>() ?? "layer";
            bool isGroup = type == "group";
            var l = new Layer(node["name"]?.GetValue<string>() ?? (isGroup ? "Group" : "Layer"), isGroup)
            {
                Id = Guid.TryParse(node["id"]?.GetValue<string>(), out var lid) ? lid : Guid.NewGuid(),
                Visible = node["visible"]?.GetValue<bool>() ?? true,
                Opacity = Math.Clamp(node["opacity"]?.GetValue<float>() ?? 1f, 0f, 1f),
                LockPixels = node["lockPixels"]?.GetValue<bool>() ?? false,
                LockAlpha = node["lockAlpha"]?.GetValue<bool>() ?? false,
                Collapsed = node["collapsed"]?.GetValue<bool>() ?? false,
            };
            var blend = ParseBlend(node["blend"]?.GetValue<string>(), isGroup);
            l.Blend = blend;
            if (isGroup)
            {
                if (depth >= Document.MaxDepth) throw new InvalidDataException($"Groups are nested more than {Document.MaxDepth} deep.");
                foreach (var c in node["children"]?.AsArray() ?? []) Document.AddChildRaw(l, ReadNode(c!, depth + 1));
            }
            else if (type == "adjustment")
            {
                try { l.Adjustment = node["adjustment"].Deserialize<Adjustment>(AdjustmentJson); }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    throw new InvalidDataException($"Adjustment layer '{l.Name}' has settings this BadPIX doesn't understand: {ex.Message}");
                }
                if (l.Adjustment == null) throw new InvalidDataException($"Adjustment layer '{l.Name}' has no settings.");
            }
            else
            {
                string tileFile = node["tiles"]?.GetValue<string>() ?? throw new InvalidDataException($"Layer '{l.Name}' names no tile file.");
                var entry = zip.GetEntry(tileFile) ?? throw new InvalidDataException($"Layer '{l.Name}': '{tileFile}' is missing from the project.");
                using var ts = entry.Open();
                ReadTiles(ts, l.Tiles, doc, l.Name);
            }
            if (node["mask"] is JsonObject m)
            {
                string maskFile = m["tiles"]?.GetValue<string>() ?? throw new InvalidDataException($"'{l.Name}': the mask names no tile file.");
                var entry = zip.GetEntry(maskFile) ?? throw new InvalidDataException($"'{l.Name}': '{maskFile}' is missing from the project.");
                l.Mask = new LayerMask();
                l.MaskEnabled = m["enabled"]?.GetValue<bool>() ?? true;
                using var ms = entry.Open();
                ReadTiles(ms, l.Mask.Tiles, doc, l.Name + " (mask)");
            }
            return l;
        }
        foreach (var node in layers) doc.AddLayerRaw(ReadNode(node!, 0));
        if (!doc.RasterLayers().Any()) throw new InvalidDataException("The project has no layers with pixels.");
        var activeId = Guid.TryParse(json["activeId"]?.GetValue<string>(), out var aid) ? aid : Guid.Empty;
        doc.ActiveLayer = doc.AllLayers().FirstOrDefault(l => l.Id == activeId)
            ?? (json["activeLayer"]?.GetValue<int>() is int ai && ai >= 0 && ai < doc.Layers.Count ? doc.Layers[ai] : doc.Layers[^1]); // version 1
        return doc;
    }

    private static void ReadTiles(Stream s, TileSet tiles, Document doc, string layerName)
    {
        using var r = new BinaryReader(s, Encoding.UTF8, leaveOpen: true);
        if (!r.ReadBytes(4).AsSpan().SequenceEqual(TileMagic)) throw new InvalidDataException($"Layer '{layerName}': damaged tile data.");
        int chunkVersion = r.ReadInt32();
        if (chunkVersion is not (1 or 2)) throw new InvalidDataException($"Layer '{layerName}': unknown tile data version {chunkVersion}.");
        int tileBytes = chunkVersion == 1 ? Tile.Size * Tile.Size * 4 : Tile.ByteCount;   // 1: BGRA8, 2: RGBA16
        if (r.ReadInt32() != Tile.Size) throw new InvalidDataException($"Layer '{layerName}': unsupported tile size.");
        int count = r.ReadInt32();
        if (count < 0 || count > 9 * doc.TilesX * doc.TilesY) throw new InvalidDataException($"Layer '{layerName}': {count} tiles can't fit this canvas.");
        for (int i = 0; i < count; i++)
        {
            var key = new TileKey(r.ReadInt32(), r.ReadInt32());
            int len = r.ReadInt32();
            if (!doc.InReach(key)) throw new InvalidDataException($"Layer '{layerName}': tile {key} is too far outside the canvas.");
            if (len <= 0 || len > tileBytes * 2) throw new InvalidDataException($"Layer '{layerName}': tile {key} has an impossible size.");
            var compressed = r.ReadBytes(len);
            if (compressed.Length != len) throw new InvalidDataException($"Layer '{layerName}': the file ends in the middle of tile {key}.");
            var px = new byte[tileBytes];
            using (var z = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress))
            {
                int read = 0, n;
                while (read < px.Length && (n = z.Read(px, read, px.Length - read)) > 0) read += n;
                if (read != px.Length || z.ReadByte() != -1) throw new InvalidDataException($"Layer '{layerName}': tile {key} has the wrong amount of pixels.");
            }
            tiles.Set(key, chunkVersion == 2 ? TileData.FromBytes(px) : FromBgra8(px));
        }
    }

    /// <summary>An 8-bit BGRA tile (projects before format 5) as RGBA16, expanded exactly.</summary>
    private static TileData FromBgra8(byte[] px)
    {
        var v = new ushort[Tile.Values];
        for (int i = 0; i < px.Length; i += 4)
        {
            v[i] = Px.From8(px[i + 2]); v[i + 1] = Px.From8(px[i + 1]); v[i + 2] = Px.From8(px[i]); v[i + 3] = Px.From8(px[i + 3]);
        }
        return TileData.Wrap(v);
    }

    // Blend modes are saved by name (readable, and safe if the enum is ever reordered by mistake).
    private static string BlendName(BlendMode m) => JsonNamingPolicy.CamelCase.ConvertName(m.ToString());

    private static BlendMode ParseBlend(string? name, bool isGroup)
    {
        var m = name != null && Enum.TryParse<BlendMode>(name, ignoreCase: true, out var b) ? b : isGroup ? BlendMode.PassThrough : BlendMode.Normal;
        return m == BlendMode.PassThrough && !isGroup ? BlendMode.Normal : m; // pass through only means something for groups
    }

    public static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }
}
