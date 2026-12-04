using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BadPix.Core;

namespace BadPix.Imaging;

/// <summary>An opened image plus anything the user should know about how it was read.</summary>
public sealed record LoadedImage(Document Document, IReadOnlyList<string> Notes);

/// <summary>
/// Opening and exporting images through WIC, the codecs built into Windows (docs/ARCHITECTURE.md §9.2).
///
/// Increment-1 honesty: pixels are read as 8-bit BGRA. A 16-bit or float file is reduced to 8 bits (a note says so), and
/// embedded colour profiles are not applied yet: the numbers are kept as they are (colour management is increment 4).
/// </summary>
public static class ImageFiles
{
    public static readonly string[] OpenExtensions = [".png", ".jpg", ".jpeg", ".jpe", ".tif", ".tiff", ".bmp", ".gif", ".ico", ".jxr", ".wdp", ".webp", ".heic", ".heif", ".avif", ".dds"];
    public const string OpenFilter = "Images|*.png;*.jpg;*.jpeg;*.jpe;*.tif;*.tiff;*.bmp;*.gif;*.ico;*.jxr;*.wdp;*.webp;*.heic;*.heif;*.avif;*.dds|All files|*.*";
    public const string ExportFilter = "PNG image (keeps transparency)|*.png|JPEG image|*.jpg|TIFF image (keeps transparency)|*.tif|BMP image|*.bmp";

    public static LoadedImage Load(string path)
    {
        var notes = new List<string>();
        BitmapFrame frame;
        try
        {
            using var fs = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) throw new InvalidDataException("The file contains no image.");
            if (decoder.Frames.Count > 1) notes.Add($"The file holds {decoder.Frames.Count} images; opened the first.");
            frame = decoder.Frames[0];
        }
        catch (NotSupportedException ex)
        {
            throw new InvalidDataException($"Windows has no codec for '{Path.GetExtension(path)}' files on this PC " +
                "(WebP/HEIF/AVIF need the free extensions from the Microsoft Store).", ex);
        }
        catch (FileFormatException ex)
        {
            throw new InvalidDataException($"'{Path.GetFileName(path)}' is damaged or not an image: {ex.Message}", ex);
        }

        int w = frame.PixelWidth, h = frame.PixelHeight;
        if (w < 1 || h < 1 || w > Document.MaxEdge || h > Document.MaxEdge)
            throw new InvalidDataException($"The image is {w}×{h}; BadPIX handles up to {Document.MaxEdge}×{Document.MaxEdge}.");
        int bits = frame.Format.BitsPerPixel / Math.Max(1, frame.Format.Masks.Count);
        if (bits > 8) notes.Add($"This is a {bits}-bit-per-channel image; it was opened as 8-bit (16-bit editing arrives with layers).");
        if (frame.ColorContexts is { Count: > 0 }) notes.Add("The embedded colour profile isn't applied yet (colour management is coming); colours are shown as stored.");

        BitmapSource src = frame.Format == PixelFormats.Bgra32 ? frame : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var px = new byte[w * h * 4];
        src.CopyPixels(px, w * 4, 0);
        var doc = Document.FromBgra(w, h, px, Path.GetFileNameWithoutExtension(path));
        doc.ImagePath = path;
        return new LoadedImage(doc, notes);
    }

    /// <summary>
    /// Writes the canvas to a new image file. The format comes from the extension. JPEG and BMP have no transparency: those
    /// are flattened onto white. Writes to a temporary file first and only replaces <paramref name="path"/> when done.
    /// </summary>
    public static void Export(Document doc, string path, int jpegQuality = 92) =>
        Export(doc.Width, doc.Height, doc.ToBgra(), path, jpegQuality);

    /// <summary>Writes an already composited image (BGRA8 straight alpha) to a new file.</summary>
    public static void Export(int width, int height, byte[] bgra, string path, int jpegQuality = 92)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        BitmapEncoder encoder = ext switch
        {
            ".png" => new PngBitmapEncoder(),
            ".jpg" or ".jpeg" or ".jpe" => new JpegBitmapEncoder { QualityLevel = Math.Clamp(jpegQuality, 1, 100) },
            ".tif" or ".tiff" => new TiffBitmapEncoder { Compression = TiffCompressOption.Zip },
            ".bmp" => new BmpBitmapEncoder(),
            _ => throw new NotSupportedException($"BadPIX can't export '{ext}' files yet. Use PNG, JPEG, TIFF or BMP."),
        };
        bool flatten = encoder is JpegBitmapEncoder or BmpBitmapEncoder;
        var px = flatten ? (byte[])bgra.Clone() : bgra;
        if (flatten) FlattenOnWhite(px);
        var bmp = BitmapSource.Create(width, height, 96, 96, flatten ? PixelFormats.Bgr32 : PixelFormats.Bgra32, null, px, width * 4);
        encoder.Frames.Add(BitmapFrame.Create(bmp));

        string full = Path.GetFullPath(path);
        string temp = full + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.WriteThrough))
                encoder.Save(fs);
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>Straight-alpha BGRA composited over opaque white, in place.</summary>
    public static void FlattenOnWhite(byte[] bgra)
    {
        for (int i = 0; i < bgra.Length; i += 4)
        {
            int a = bgra[i + 3];
            if (a == 255) continue;
            for (int c = 0; c < 3; c++) bgra[i + c] = (byte)((bgra[i + c] * a + 255 * (255 - a) + 127) / 255);
            bgra[i + 3] = 255;
        }
    }
}
