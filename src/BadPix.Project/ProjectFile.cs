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
    public required int ActiveIndex { get; init; }
    public required IReadOnlyList<LayerSnapshot> Layers { get; init; }
    /// <summary>Optional PNG previews (made from the composite): shown by other tools, never read back by BadPIX.</summary>
    public byte[]? MergedPng { get; set; }
    public byte[]? ThumbPng { get; set; }

    public static ProjectSnapshot Of(Document doc) => new()
    {
        Id = doc.Id, Width = doc.Width, Height = doc.Height, ActiveIndex = doc.IndexOf(doc.ActiveLayer),
        Layers = doc.Layers.Select(l => new LayerSnapshot(l.Id, l.Name, l.Visible, l.Opacity, l.Blend, l.LockPixels, l.LockAlpha,
            l.Tiles.Tiles.ToList())).ToList(),
    };
}

public sealed record LayerSnapshot(Guid Id, string Name, bool Visible, float Opacity, BlendMode Blend, bool LockPixels, bool LockAlpha,
    IReadOnlyList<KeyValuePair<TileKey, TileData>> Tiles);

/// <summary>
/// The native .badpix project file (docs/ARCHITECTURE.md §9.1): a ZIP that standard tools can open.
///
///   mimetype                 "application/x-badpix" (first, uncompressed, like OpenRaster)
///   document.json            versioned description: size, layers bottom first, which file holds each layer's tiles
///   tiles/&lt;layer-id&gt;.bin     "BPXT" header, then each non-empty tile: x, y, length, zlib-compressed BGRA8 pixels
///   preview/merged.png       flattened preview (at most 2048 px), preview/thumb.png (256 px)
///
/// Saving is atomic: a temporary file is written, read back and checked, then swapped in, keeping backups.
/// Loading checks everything it reads and refuses files from a newer BadPIX instead of losing what it doesn't know.
/// </summary>
public static class ProjectFile
{
    public const string Extension = ".badpix";
    public const string MimeType = "application/x-badpix";
    public const int FormatVersion = 1;
    public const int BackupCount = 2;
    public const int MaxLayers = 1000;
    private static readonly byte[] TileMagic = "BPXT"u8.ToArray();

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

        var layers = new JsonArray();
        foreach (var l in snap.Layers)
        {
            string tileFile = $"tiles/{l.Id:N}.bin";
            layers.Add(new JsonObject
            {
                ["id"] = l.Id.ToString("N"), ["name"] = l.Name, ["visible"] = l.Visible, ["opacity"] = Math.Round(l.Opacity, 4),
                ["blend"] = BlendName(l.Blend), ["lockPixels"] = l.LockPixels, ["lockAlpha"] = l.LockAlpha, ["tiles"] = tileFile,
            });
            // Tiles are already compressed: store the entry as is.
            using var ts = zip.CreateEntry(tileFile, CompressionLevel.NoCompression).Open();
            WriteTiles(l.Tiles, ts);
        }
        var doc = new JsonObject
        {
            ["format"] = "badpix", ["version"] = FormatVersion,
            ["app"] = "BadPIX " + typeof(ProjectFile).Assembly.GetName().Version?.ToString(3),
            ["id"] = snap.Id.ToString("N"), ["width"] = snap.Width, ["height"] = snap.Height,
            ["depth"] = "u8", ["tileSize"] = Tile.Size, ["activeLayer"] = snap.ActiveIndex, ["layers"] = layers,
        };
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
        w.Write(1);                 // tile chunk version
        w.Write(Tile.Size);
        w.Write(tiles.Count);
        var buffer = new MemoryStream();
        foreach (var (key, tile) in tiles)
        {
            buffer.SetLength(0);
            using (var z = new ZLibStream(buffer, CompressionLevel.Fastest, leaveOpen: true)) z.Write(tile.Pixels);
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
        if ((json["depth"]?.GetValue<string>() ?? "u8") != "u8") throw new InvalidDataException("Unsupported colour depth.");

        var doc = new Document(width, height) { Id = Guid.TryParse(json["id"]?.GetValue<string>(), out var id) ? id : Guid.NewGuid() };
        var layers = json["layers"]?.AsArray() ?? throw new InvalidDataException("document.json lists no layers.");
        if (layers.Count == 0 || layers.Count > MaxLayers) throw new InvalidDataException($"A project needs 1 to {MaxLayers} layers; this one has {layers.Count}.");
        foreach (var node in layers)
        {
            var l = new Layer(node!["name"]?.GetValue<string>() ?? "Layer")
            {
                Id = Guid.TryParse(node["id"]?.GetValue<string>(), out var lid) ? lid : Guid.NewGuid(),
                Visible = node["visible"]?.GetValue<bool>() ?? true,
                Opacity = Math.Clamp(node["opacity"]?.GetValue<float>() ?? 1f, 0f, 1f),
                Blend = ParseBlend(node["blend"]?.GetValue<string>()),
                LockPixels = node["lockPixels"]?.GetValue<bool>() ?? false,
                LockAlpha = node["lockAlpha"]?.GetValue<bool>() ?? false,
            };
            string tileFile = node["tiles"]?.GetValue<string>() ?? throw new InvalidDataException($"Layer '{l.Name}' names no tile file.");
            var entry = zip.GetEntry(tileFile) ?? throw new InvalidDataException($"Layer '{l.Name}': '{tileFile}' is missing from the project.");
            using (var ts = entry.Open()) ReadTiles(ts, l.Tiles, doc, l.Name);
            doc.AddLayerRaw(l);
        }
        int active = json["activeLayer"]?.GetValue<int>() ?? doc.Layers.Count - 1;
        doc.ActiveLayer = doc.Layers[Math.Clamp(active, 0, doc.Layers.Count - 1)];
        return doc;
    }

    private static void ReadTiles(Stream s, TileSet tiles, Document doc, string layerName)
    {
        using var r = new BinaryReader(s, Encoding.UTF8, leaveOpen: true);
        if (!r.ReadBytes(4).AsSpan().SequenceEqual(TileMagic)) throw new InvalidDataException($"Layer '{layerName}': damaged tile data.");
        int chunkVersion = r.ReadInt32();
        if (chunkVersion != 1) throw new InvalidDataException($"Layer '{layerName}': unknown tile data version {chunkVersion}.");
        if (r.ReadInt32() != Tile.Size) throw new InvalidDataException($"Layer '{layerName}': unsupported tile size.");
        int count = r.ReadInt32();
        if (count < 0 || count > doc.TilesX * doc.TilesY) throw new InvalidDataException($"Layer '{layerName}': {count} tiles can't fit this canvas.");
        for (int i = 0; i < count; i++)
        {
            var key = new TileKey(r.ReadInt32(), r.ReadInt32());
            int len = r.ReadInt32();
            if (!doc.Contains(key)) throw new InvalidDataException($"Layer '{layerName}': tile {key} is outside the canvas.");
            if (len <= 0 || len > Tile.ByteCount * 2) throw new InvalidDataException($"Layer '{layerName}': tile {key} has an impossible size.");
            var compressed = r.ReadBytes(len);
            if (compressed.Length != len) throw new InvalidDataException($"Layer '{layerName}': the file ends in the middle of tile {key}.");
            var px = new byte[Tile.ByteCount];
            using (var z = new ZLibStream(new MemoryStream(compressed), CompressionMode.Decompress))
            {
                int read = 0, n;
                while (read < px.Length && (n = z.Read(px, read, px.Length - read)) > 0) read += n;
                if (read != px.Length || z.ReadByte() != -1) throw new InvalidDataException($"Layer '{layerName}': tile {key} has the wrong amount of pixels.");
            }
            tiles.Set(key, TileData.Wrap(px));
        }
    }

    // Blend modes are saved by name (readable, and safe if the enum is ever reordered by mistake).
    private static string BlendName(BlendMode m) => JsonNamingPolicy.CamelCase.ConvertName(m.ToString());

    private static BlendMode ParseBlend(string? name) =>
        name != null && Enum.TryParse<BlendMode>(name, ignoreCase: true, out var m) ? m : BlendMode.Normal;

    public static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }
}
