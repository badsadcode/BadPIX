using BadPix.Core;
using BadPix.Imaging;
using BadPix.ProjectIO;

namespace BadPix.Tests;

/// <summary>Colour profiles going in and out of image files (WIC).</summary>
public class ColorFileTests
{
    private static string Temp(string ext) => Path.Combine(Path.GetTempPath(), "badpix-color-" + Guid.NewGuid().ToString("N")[..8] + ext);

    private static byte[] Pixels(int w, int h)
    {
        var px = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = (byte)(i / 4 % 256); px[i + 1] = (byte)(i / 16 % 256); px[i + 2] = 200; px[i + 3] = 255; }
        return px;
    }

    [Theory]
    [InlineData(".png")]
    [InlineData(".tif")]
    [InlineData(".jpg")]
    public void A_display_p3_picture_exports_with_its_profile_and_opens_with_it(string ext)
    {
        string path = Temp(ext);
        try
        {
            ImageFiles.Export(64, 32, Pixels(64, 32), path, 100, ColorProfile.DisplayP3);
            var back = ImageFiles.Load(path);
            Assert.True(back.Document.Profile.SameAs(ColorProfile.DisplayP3), $"{ext}: opened as {back.Document.Profile.Name}");
            if (ext != ".jpg")   // lossless: the numbers come back as stored (not converted)
                Assert.Equal(Pixels(64, 32), back.Document.ToBgra());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Srgb_pictures_stay_untagged_and_open_as_srgb()
    {
        string path = Temp(".png");
        try
        {
            ImageFiles.Export(16, 16, Pixels(16, 16), path);
            Assert.Same(ColorProfile.Srgb, ImageFiles.Load(path).Document.Profile);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Bmp_has_no_profiles_so_it_gets_converted_colours()
    {
        string path = Temp(".bmp");
        try
        {
            var px = Pixels(16, 16);
            ImageFiles.Export(16, 16, px, path, profile: ColorProfile.AdobeRgb);
            var back = ImageFiles.Load(path).Document;
            Assert.Same(ColorProfile.Srgb, back.Profile);
            var expected = (byte[])px.Clone();
            new ColorTransform(ColorProfile.AdobeRgb, ColorProfile.Srgb).ApplyBgra(expected);
            Assert.Equal(expected, back.ToBgra());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Nerahs_test_photos_open_as_srgb()
    {
        string dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "test-images"));
        if (!Directory.Exists(dir)) return;
        foreach (var f in Directory.GetFiles(dir, "nerah-*.webp"))
        {
            LoadedImage img;
            try { img = ImageFiles.Load(f); }
            catch (InvalidDataException ex) when (ex.Message.Contains("codec")) { return; }   // no WebP codec on this PC
            Assert.Same(ColorProfile.Srgb, img.Document.Profile);
        }
    }

    [Fact]
    public void Projects_keep_their_profile_and_srgb_ones_stay_as_before()
    {
        var doc = Document.CreateBlank(64, 64, (200, 120, 40));
        doc.Profile = ColorProfile.DisplayP3;
        var ms = new MemoryStream();
        ProjectFile.Write(ProjectSnapshot.Of(doc), ms);
        Assert.True(ProjectFile.Read(new MemoryStream(ms.ToArray())).Profile.SameAs(ColorProfile.DisplayP3));

        var plain = Document.CreateBlank(64, 64, null);
        var ms2 = new MemoryStream();
        ProjectFile.Write(ProjectSnapshot.Of(plain), ms2);
        Assert.Same(ColorProfile.Srgb, ProjectFile.Read(new MemoryStream(ms2.ToArray())).Profile);
    }

    [Fact]
    public void Converting_changes_the_numbers_assigning_does_not_and_both_undo()
    {
        var doc = Document.CreateBlank(300, 300, (200, 120, 40));
        var before = doc.ToBgra();
        doc.History.Push(ProfileOps.Convert(doc, ColorProfile.AdobeRgb)!);
        Assert.Same(ColorProfile.AdobeRgb, doc.Profile);
        var converted = doc.ToBgra();
        Assert.NotEqual(before, converted);
        var expected = (byte[])before.Clone();
        new ColorTransform(ColorProfile.Srgb, ColorProfile.AdobeRgb).ApplyBgra(expected);
        Assert.Equal(expected, converted);

        doc.History.Push(ProfileOps.Assign(doc, ColorProfile.DisplayP3)!);
        Assert.Equal(converted, doc.ToBgra());                       // assigning keeps the numbers
        var target = new UndoTarget(doc);
        doc.History.Undo(target);
        Assert.Same(ColorProfile.AdobeRgb, doc.Profile);
        doc.History.Undo(target);
        Assert.Same(ColorProfile.Srgb, doc.Profile);
        Assert.Equal(before, doc.ToBgra());
        Assert.Null(ProfileOps.Convert(doc, ColorProfile.Srgb));      // already there
    }

    private sealed class UndoTarget(Document doc) : IHistoryTarget
    {
        public void SetTile(Layer layer, TileKey key, TileData? tile, bool mask) => (mask ? layer.Mask!.Tiles : layer.Tiles).Set(key, tile);
        public void RestoreStack(LayerStackState state) => doc.RestoreStack(state);
    }
}
