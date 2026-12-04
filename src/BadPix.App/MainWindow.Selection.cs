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
    private const string ClipMarker = "BadPIX.ClipPosition";

    private Document Doc => _canvas.Document;

    private void SelectAll_Click(object sender, RoutedEventArgs e) => Run(LayerOps.Select(Doc, Selection.All(Doc.Width, Doc.Height), "Select all"));
    private void Deselect_Click(object sender, RoutedEventArgs e) => Run(LayerOps.Select(Doc, null, "Deselect"));
    private void SelectInvert_Click(object sender, RoutedEventArgs e) => Run(LayerOps.Select(Doc, Selection.Invert(Doc.Selection, Doc.Width, Doc.Height), "Invert selection"));

    private void Feather_Click(object sender, RoutedEventArgs e) =>
        Reshape("Feather selection", "Soften the edge by (pixels):", 8, 0.5, 250, (s, v) => SelectionOps.Feather(s, v));
    private void Grow_Click(object sender, RoutedEventArgs e) =>
        Reshape("Grow selection", "Grow by (pixels):", 4, 1, 500, (s, v) => SelectionOps.GrowShrink(s, (int)v));
    private void Shrink_Click(object sender, RoutedEventArgs e) =>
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

    private void DeleteSel_Click(object sender, RoutedEventArgs e) =>
        Run(PixelOps.DeleteSelected(Doc), Doc.Selection == null ? "Select something to delete (Ctrl+A selects everything)." : "Nothing to delete there (or the layer is locked / a group).");

    private void Fill_Click(object sender, RoutedEventArgs e)
    {
        var c = _canvas.Brush.Color;
        Run(PixelOps.Fill(Doc, c), "Can't fill here (the layer is locked, or it's a group: pick a layer or its mask).");
    }

    // ------------------------------------------------------------------ clipboard

    private void Copy_Click(object sender, RoutedEventArgs e) => CopyToClipboard(merged: false);
    private void CopyMerged_Click(object sender, RoutedEventArgs e) => CopyToClipboard(merged: true);

    private void Cut_Click(object sender, RoutedEventArgs e)
    {
        if (Doc.Selection == null) { ShowNotice("Select something to cut."); return; }
        if (CopyToClipboard(merged: false)) Run(PixelOps.DeleteSelected(Doc));
    }

    private bool CopyToClipboard(bool merged)
    {
        var clip = PixelOps.Copy(Doc, merged ? _canvas.ReadComposite() : null);
        if (clip == null) { ShowNotice("Nothing to copy there."); return false; }
        _clip = clip;
        // PNG keeps transparency for apps that read it; the plain bitmap is for everything else.
        var bmp = BitmapSource.Create(clip.Width, clip.Height, 96, 96, PixelFormats.Bgra32, null, clip.Bgra, clip.Width * 4);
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

    private void Paste_Click(object sender, RoutedEventArgs e)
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
        Run(PixelOps.PasteAsLayer(Doc, img));
        ShowNotice($"Pasted {img.Width} × {img.Height} px as a new layer.");
    }

    /// <summary>An image from another program, centred on the canvas.</summary>
    private ClipImage FromBitmap(BitmapSource src)
    {
        if (src.Format != PixelFormats.Bgra32) src = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = src.PixelWidth, h = src.PixelHeight;
        var px = new byte[w * h * 4];
        src.CopyPixels(px, w * 4, 0);
        return new ClipImage((Doc.Width - w) / 2, (Doc.Height - h) / 2, w, h, px);
    }
}

/// <summary>Image menu: crop, canvas size, image size, rotate and flip the canvas; Edit › Free transform.</summary>
public partial class MainWindow
{
    private void Transform_Click(object sender, RoutedEventArgs e) => _canvas.BeginTransform();

    private void CropToSel_Click(object sender, RoutedEventArgs e) =>
        Run(CanvasOps.CropToSelection(Doc), "Select the part to keep first (or use the crop tool, C).");

    private void CanvasSize_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SizeDialog(canvas: true, Doc.Width, Doc.Height) { Owner = this };
        if (dlg.ShowDialog() == true) Busy(() => Run(CanvasOps.CanvasSize(Doc, dlg.PixelWidth, dlg.PixelHeight, dlg.Anchor)));
    }

    private void ImageSize_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SizeDialog(canvas: false, Doc.Width, Doc.Height) { Owner = this };
        if (dlg.ShowDialog() == true) Busy(() => Run(CanvasOps.ImageSize(Doc, dlg.PixelWidth, dlg.PixelHeight)));
    }

    private void RotCanvasRight_Click(object sender, RoutedEventArgs e) => Busy(() => Run(CanvasOps.Turn(Doc, CanvasTurn.Rotate90Right)));
    private void RotCanvasLeft_Click(object sender, RoutedEventArgs e) => Busy(() => Run(CanvasOps.Turn(Doc, CanvasTurn.Rotate90Left)));
    private void RotCanvas180_Click(object sender, RoutedEventArgs e) => Busy(() => Run(CanvasOps.Turn(Doc, CanvasTurn.Rotate180)));
    private void FlipCanvasH_Click(object sender, RoutedEventArgs e) => Busy(() => Run(CanvasOps.Turn(Doc, CanvasTurn.FlipHorizontal)));
    private void FlipCanvasV_Click(object sender, RoutedEventArgs e) => Busy(() => Run(CanvasOps.Turn(Doc, CanvasTurn.FlipVertical)));

    /// <summary>Whole-image operations take a moment on big canvases: show the wait cursor meanwhile.</summary>
    private static void Busy(Action work)
    {
        System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
        try { work(); }
        finally { System.Windows.Input.Mouse.OverrideCursor = null; }
    }
}
