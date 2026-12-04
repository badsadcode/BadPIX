using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BadPix.Core;

namespace BadPix.App;

/// <summary>Select menu, Edit › cut/copy/paste/delete/fill, and the clipboard (with transparency, between apps too).</summary>
public partial class MainWindow
{
    /// <summary>What we last copied, with where it came from (paste puts it back in place). Null after copying elsewhere.</summary>
    private ClipImage? _clip;
    /// <summary>The colour space <see cref="_clip"/> is in (the document it was copied from).</summary>
    private ColorProfile _clipProfile = ColorProfile.Srgb;
    private const string ClipMarker = "BadPIX.ClipPosition";

    private Document Doc => _canvas.Document;

    private void CmdSelectAll() => Run(LayerOps.Select(Doc, Selection.All(Doc.Width, Doc.Height), "Select all"));
    private void CmdDeselect() => Run(LayerOps.Select(Doc, null, "Deselect"));
    private void CmdSelectInvert() => Run(LayerOps.Select(Doc, Selection.Invert(Doc.Selection, Doc.Width, Doc.Height), "Invert selection"));

    private void CmdFeather() =>
        Reshape("Feather selection", "Soften the edge by (pixels):", 8, 0.5, 250, (s, v) => SelectionOps.Feather(s, v));
    private void CmdGrow() =>
        Reshape("Grow selection", "Grow by (pixels):", 4, 1, 500, (s, v) => SelectionOps.GrowShrink(s, (int)v));
    private void CmdShrink() =>
        Reshape("Shrink selection", "Shrink by (pixels):", 4, 1, 500, (s, v) => SelectionOps.GrowShrink(s, -(int)v));

    private void Reshape(string label, string prompt, double initial, double min, double max, Func<Selection, double, Selection?> op)
    {
        if (Doc.Selection is not { } sel) { ShowNotice("Select something first."); return; }
        var dlg = new NumberDialog(label, prompt, initial, min, max) { Owner = this };
        if (dlg.ShowDialog() != true) return;
        System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
        try { Run(LayerOps.Select(Doc, op(sel, dlg.Value), label)); }
        finally { System.Windows.Input.Mouse.OverrideCursor = null; }
    }

    private void CmdDeleteSel() =>
        Run(PixelOps.DeleteSelected(Doc), Doc.Selection == null ? "Select something to delete (Ctrl+A selects everything)." : "Nothing to delete there (or the layer is locked / a group).");

    private void CmdFill()
    {
        var c = _canvas.Brush.Color;
        Run(PixelOps.Fill(Doc, c), "Can't fill here (the layer is locked, or it's a group: pick a layer or its mask).");
    }

    // ------------------------------------------------------------------ clipboard

    private void CmdCopy() => CopyToClipboard(merged: false);
    private void CmdCopyMerged() => CopyToClipboard(merged: true);

    private void CmdCut()
    {
        if (Doc.Selection == null) { ShowNotice("Select something to cut."); return; }
        if (CopyToClipboard(merged: false)) Run(PixelOps.DeleteSelected(Doc));
    }

    private bool CopyToClipboard(bool merged)
    {
        var clip = PixelOps.Copy(Doc, merged ? _canvas.ReadComposite16() : null);
        if (clip == null) { ShowNotice("Nothing to copy there."); return false; }
        _clip = clip;
        _clipProfile = Doc.Profile;
        // Other programs expect sRGB. PNG keeps transparency for apps that read it; the plain bitmap is for everything else.
        // Converted before rounding to 8 bits, so nothing is lost twice.
        var rgba = clip.Rgba;
        if (!Doc.Profile.IsSrgb) { rgba = (ushort[])clip.Rgba.Clone(); new ColorTransform(Doc.Profile, ColorProfile.Srgb).ApplyRgba16(rgba); }
        var outside = ReferenceCompositor.ToBgra8(rgba);
        var bmp = BitmapSource.Create(clip.Width, clip.Height, 96, 96, PixelFormats.Bgra32, null, outside, clip.Width * 4);
        var png = new MemoryStream();
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        enc.Save(png);
        var data = new DataObject();
        data.SetImage(bmp);
        data.SetData("PNG", png);
        data.SetData(ClipMarker, $"{clip.X},{clip.Y},{clip.Width},{clip.Height}");
        try { Clipboard.SetDataObject(data, copy: true); }
        catch (System.Runtime.InteropServices.COMException) { /* clipboard busy: our own paste still works */ }
        ShowNotice($"Copied {clip.Width} × {clip.Height} px{(merged ? " of the visible image" : "")}.");
        return true;
    }

    private void CmdPaste()
    {
        ClipImage? img = null;
        try
        {
            if (Clipboard.ContainsData(ClipMarker) && _clip != null) img = _clip;  // ours: paste in place
            else if (Clipboard.GetData("PNG") is MemoryStream png) img = FromBitmap(BitmapFrame.Create(png, BitmapCreateOptions.None, BitmapCacheOption.OnLoad));
            else if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } bmp) img = FromBitmap(bmp);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or NotSupportedException or FileFormatException)
        {
            ShowNotice("The clipboard has an image BadPIX can't read.");
            return;
        }
        if (img == null) { ShowNotice("There's no image on the clipboard."); return; }
        // Into this picture's colours: our own copies come from a document's profile, other programs' images are sRGB.
        var from = img == _clip ? _clipProfile : ColorProfile.Srgb;
        if (!from.SameAs(Doc.Profile))
        {
            var px = (ushort[])img.Rgba.Clone();
            new ColorTransform(from, Doc.Profile).ApplyRgba16(px);
            img = img with { Rgba = px };
        }
        Run(PixelOps.PasteAsLayer(Doc, img));
        ShowNotice(img.Width > Doc.Width || img.Height > Doc.Height
            ? $"Pasted {img.Width} × {img.Height} px as a new layer. It's bigger than the canvas: the rest waits past the edges. " +
              "Move it, scale it down (Ctrl+T), or grow the canvas (Image › Canvas size)."
            : $"Pasted {img.Width} × {img.Height} px as a new layer.");
    }

    /// <summary>An image from another program, centred on the canvas.</summary>
    private ClipImage FromBitmap(BitmapSource src)
    {
        if (src.Format != PixelFormats.Bgra32) src = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = src.PixelWidth, h = src.PixelHeight;
        var px = new byte[w * h * 4];
        src.CopyPixels(px, w * 4, 0);
        return ClipImage.FromBgra8((Doc.Width - w) / 2, (Doc.Height - h) / 2, w, h, px);
    }
}

/// <summary>Image menu: crop, canvas size, image size, rotate and flip the canvas; Edit › Free transform.</summary>
public partial class MainWindow
{
    private void CmdTransform() => _canvas.BeginTransform();

    private void CmdCropToSel() =>
        Run(CanvasOps.CropToSelection(Doc), "Select the part to keep first (or use the crop tool, C).");

    private void CmdCanvasSize()
    {
        var dlg = new SizeDialog(canvas: true, Doc.Width, Doc.Height) { Owner = this };
        if (dlg.ShowDialog() == true) Busy(() => Run(CanvasOps.CanvasSize(Doc, dlg.PixelWidth, dlg.PixelHeight, dlg.Anchor)));
    }

    private void CmdImageSize()
    {
        var dlg = new SizeDialog(canvas: false, Doc.Width, Doc.Height) { Owner = this };
        if (dlg.ShowDialog() == true) Busy(() => Run(CanvasOps.ImageSize(Doc, dlg.PixelWidth, dlg.PixelHeight)));
    }

    private void CmdRotCanvasRight() => Busy(() => Run(CanvasOps.Turn(Doc, CanvasTurn.Rotate90Right)));
    private void CmdRotCanvasLeft() => Busy(() => Run(CanvasOps.Turn(Doc, CanvasTurn.Rotate90Left)));
    private void CmdRotCanvas180() => Busy(() => Run(CanvasOps.Turn(Doc, CanvasTurn.Rotate180)));
    private void CmdFlipCanvasH() => Busy(() => Run(CanvasOps.Turn(Doc, CanvasTurn.FlipHorizontal)));
    private void CmdFlipCanvasV() => Busy(() => Run(CanvasOps.Turn(Doc, CanvasTurn.FlipVertical)));

    /// <summary>Whole-image operations take a moment on big canvases: show the wait cursor meanwhile.</summary>
    private static void Busy(Action work)
    {
        System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
        try { work(); }
        finally { System.Windows.Input.Mouse.OverrideCursor = null; }
    }
}
