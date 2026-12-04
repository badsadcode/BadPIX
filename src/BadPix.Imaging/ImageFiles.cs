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
/// Pixels are read at 16 bits per channel (8-bit files are expanded exactly). Colour: an image keeps
/// the colour profile it was saved with (the document's <see cref="Document.Profile"/>; untagged images are sRGB), so no
/// colours are lost on opening. Profiles BadPIX can't read itself (look-up table profiles) are converted to sRGB by
/// Windows instead. Exports embed the document's profile (PNG, JPEG, TIFF); BMP can't hold one, so it gets sRGB pixels.
/// </summary>
public static class ImageFiles
{
    public static readonly string[] OpenExtensions = [".png", ".jpg", ".jpeg", ".jpe", ".tif", ".tiff", ".bmp", ".gif", ".ico", ".jxr", ".wdp", ".webp", ".heic", ".heif", ".avif", ".dds"];
    public const string OpenFilter = "Images|*.png;*.jpg;*.jpeg;*.jpe;*.tif;*.tiff;*.bmp;*.gif;*.ico;*.jxr;*.wdp;*.webp;*.heic;*.heif;*.avif;*.dds|All files|*.*";
    public const string ExportFilter = "PNG image (keeps transparency)|*.png|PNG, 16 bits per channel|*.png|JPEG image|*.jpg|" +
        "TIFF image (keeps transparency)|*.tif|TIFF, 16 bits per channel|*.tif|BMP image|*.bmp";

    /// <summary>Whether the save dialog's chosen type (1-based <c>FilterIndex</c> of <see cref="ExportFilter"/>) is 16-bit.</summary>
    public static bool IsSixteenBitChoice(int filterIndex) => filterIndex is 2 or 5;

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
        bool deep = bits > 8;   // 16-bit (or float) files are read at 16 bits; 8-bit ones are expanded exactly here
        var format = deep ? PixelFormats.Rgba64 : PixelFormats.Bgra32;
        BitmapSource src = frame.Format == format ? frame : new FormatConvertedBitmap(frame, format, null, 0);
        var profile = ColorProfile.Srgb;
        if (contexts is { Count: > 0 })
        {
            try { profile = ReadProfile(contexts[0]); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or IOException)
            {
                // A profile we don't read ourselves: let Windows convert the pixels to sRGB.
                src = new ColorConvertedBitmap(src, contexts[0], new ColorContext(format), format);
                notes.Add($"Its colour profile is of a kind BadPIX doesn't read itself ({ex.Message.TrimEnd('.')}), so Windows converted the colours to sRGB.");
            }
        }
        Document doc;
        if (deep)
        {
            var px = new ushort[w * h * 4];
            src.CopyPixels(px, w * 8, 0);
            doc = Document.FromRgba16(w, h, px, Path.GetFileNameWithoutExtension(path));
        }
        else
        {
            var px = new byte[w * h * 4];
            src.CopyPixels(px, w * 4, 0);
            doc = Document.FromBgra(w, h, px, Path.GetFileNameWithoutExtension(path));
        }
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
    public static void Export(Document doc, string path, int jpegQuality = 92, bool sixteenBit = false) =>
        Export(doc.Width, doc.Height, doc.ToRgba16(), path, jpegQuality, doc.Profile, sixteenBit);

    /// <summary>An 8-bit BGRA image (tests, small jobs): expanded and written like a 16-bit one.</summary>
    public static void Export(int width, int height, byte[] bgra, string path, int jpegQuality = 92, ColorProfile? profile = null)
    {
        var rgba = new ushort[bgra.Length];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            rgba[i] = Px.From8(bgra[i + 2]); rgba[i + 1] = Px.From8(bgra[i + 1]); rgba[i + 2] = Px.From8(bgra[i]); rgba[i + 3] = Px.From8(bgra[i + 3]);
        }
        Export(width, height, rgba, path, jpegQuality, profile);
    }

    /// <summary>
    /// Writes an already composited image (RGBA16 straight alpha, in <paramref name="profile"/>; null = sRGB) to a new
    /// file, with the profile embedded where the format allows. <paramref name="sixteenBit"/>: PNG and TIFF keep 16 bits
    /// per channel; everything else is rounded to 8 (colours converted first, where needed, so nothing is lost twice).
    /// </summary>
    public static void Export(int width, int height, ushort[] rgba, string path, int jpegQuality = 92, ColorProfile? profile = null, bool sixteenBit = false)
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
        bool deep = sixteenBit && (encoder is PngBitmapEncoder || encoder is TiffBitmapEncoder);
        if (!profile.IsSrgb && !embed) { rgba = (ushort[])rgba.Clone(); new ColorTransform(profile, ColorProfile.Srgb).ApplyRgba16(rgba); }   // BMP: no profiles
        BitmapSource bmp;
        if (deep) bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgba64, null, rgba, width * 8);
        else
        {
            var px = ReferenceCompositor.ToBgra8(rgba);
            if (flatten) FlattenOnWhite(px);
            bmp = BitmapSource.Create(width, height, 96, 96, flatten ? PixelFormats.Bgr32 : PixelFormats.Bgra32, null, px, width * 4);
        }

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
