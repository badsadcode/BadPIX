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
/// Pixels are read as 8-bit BGRA (a 16-bit or float file is reduced to 8 bits, and a note says so). Colour: an image keeps
/// the colour profile it was saved with (the document's <see cref="Document.Profile"/>; untagged images are sRGB), so no
/// colours are lost on opening. Profiles BadPIX can't read itself (look-up table profiles) are converted to sRGB by
/// Windows instead. Exports embed the document's profile (PNG, JPEG, TIFF); BMP can't hold one, so it gets sRGB pixels.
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
        IReadOnlyList<ColorContext>? contexts = null;
        try
        {
            using var fs = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0) throw new InvalidDataException("The file contains no image.");
            if (decoder.Frames.Count > 1) notes.Add($"The file holds {decoder.Frames.Count} images; opened the first.");
            frame = decoder.Frames[0];
            // Read now, while the file is open: some codecs (WebP) fetch the profile lazily.
            try { contexts = frame.ColorContexts; }
            catch (System.Runtime.InteropServices.COMException) { notes.Add("The codec couldn't report the image's colour profile; it was opened as sRGB."); }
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
        BitmapSource src = frame.Format == PixelFormats.Bgra32 ? frame : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var profile = ColorProfile.Srgb;
        if (contexts is { Count: > 0 })
        {
            try { profile = ReadProfile(contexts[0]); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or IOException)
            {
                // A profile we don't read ourselves: let Windows convert the pixels to sRGB.
                src = new ColorConvertedBitmap(src, contexts[0], new ColorContext(PixelFormats.Bgra32), PixelFormats.Bgra32);
                notes.Add($"Its colour profile is of a kind BadPIX doesn't read itself ({ex.Message.TrimEnd('.')}), so Windows converted the colours to sRGB.");
            }
        }
        var px = new byte[w * h * 4];
        src.CopyPixels(px, w * 4, 0);
        var doc = Document.FromBgra(w, h, px, Path.GetFileNameWithoutExtension(path));
        doc.Profile = profile;
        doc.ImagePath = path;
        return new LoadedImage(doc, notes);
    }

    /// <summary>The profile in a file's colour context; sRGB ones become the built-in sRGB (cheap to display).</summary>
    private static ColorProfile ReadProfile(ColorContext context)
    {
        using var stream = context.OpenProfileStream();
        var ms = new MemoryStream();
        stream.CopyTo(ms);
        var p = ColorProfile.Parse(ms.ToArray());
        return p.IsSrgb ? ColorProfile.Srgb : p;
    }

    /// <summary>
    /// Writes the canvas to a new image file. The format comes from the extension. JPEG and BMP have no transparency: those
    /// are flattened onto white. Writes to a temporary file first and only replaces <paramref name="path"/> when done.
    /// </summary>
    public static void Export(Document doc, string path, int jpegQuality = 92) =>
        Export(doc.Width, doc.Height, doc.ToBgra(), path, jpegQuality, doc.Profile);

    /// <summary>
    /// Writes an already composited image (BGRA8 straight alpha, in <paramref name="profile"/>; null = sRGB) to a new
    /// file, with the profile embedded where the format allows.
    /// </summary>
    public static void Export(int width, int height, byte[] bgra, string path, int jpegQuality = 92, ColorProfile? profile = null)
    {
        profile ??= ColorProfile.Srgb;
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
        bool embed = !profile.IsSrgb && encoder is not BmpBitmapEncoder;   // untagged means sRGB
        var px = flatten || (!profile.IsSrgb && !embed) ? (byte[])bgra.Clone() : bgra;
        if (!profile.IsSrgb && !embed) new ColorTransform(profile, ColorProfile.Srgb).ApplyBgra(px);   // BMP: no profiles
        if (flatten) FlattenOnWhite(px);
        var bmp = BitmapSource.Create(width, height, 96, 96, flatten ? PixelFormats.Bgr32 : PixelFormats.Bgra32, null, px, width * 4);

        string full = Path.GetFullPath(path);
        string temp = full + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        string? iccFile = null;
        try
        {
            if (embed)
            {
                // WPF only makes colour contexts from files.
                foreach (var old in Directory.GetFiles(Path.GetTempPath(), "badpix-*.icc")) TryDelete(old);
                iccFile = Path.Combine(Path.GetTempPath(), "badpix-" + Guid.NewGuid().ToString("N")[..8] + ".icc");
                File.WriteAllBytes(iccFile, profile.IccBytes);
                encoder.Frames.Add(BitmapFrame.Create(bmp, null, null, new System.Collections.ObjectModel.ReadOnlyCollection<ColorContext>([new ColorContext(new Uri(iccFile))])));
            }
            else encoder.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.WriteThrough))
                encoder.Save(fs);
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
            if (iccFile != null) TryDelete(iccFile);   // WPF may still hold it open: then the next export sweeps it up
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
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
