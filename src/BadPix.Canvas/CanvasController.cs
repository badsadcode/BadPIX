using System.Diagnostics;
using System.Numerics;
using BadPix.Core;
using BadPix.Gpu;
using Vortice.Direct3D11;

namespace BadPix.Canvas;

public enum CanvasTool { Brush, Eraser, Hand, Rotate, Eyedropper, SelectRect, SelectEllipse, Lasso, PolygonLasso, MagicWand, Move, Crop }

/// <summary>
/// Turns canvas input into edits and view changes: painting, erasing, panning, rotating, zooming, colour picking.
/// Owns the document's GPU copy and keeps it in step with the CPU tiles (the truth: undo, export).
/// </summary>
public sealed partial class CanvasController : ICanvasInput, IHistoryTarget, IDisposable
{
    private readonly CanvasHost _host;
    private readonly CanvasRenderer _renderer;
    private DocumentGpu? _gpu;
    private bool _fitPending = true;

    // the drag in progress
    private enum Drag { None, Stroke, Pan, Rotate, Pick, SelectShape, Lasso, Move, Transform, Crop }
    private Drag _drag;
    private PointerButton _dragButton;
    private StrokeBuilder? _stroke;
    private Vector2 _last;
    private Vector2? _hover;

    public CanvasController(CanvasHost host, CanvasRenderer renderer, Document doc)
    {
        _host = host;
        _renderer = renderer;
        Document = doc;
        _gpu = new DocumentGpu(renderer, doc);
        host.Input = this;
        host.RenderFrame = Render;
        host.CursorProvider = () => CanvasHost.CursorFor(CurrentCursor);
        host.SizeChanged += () => { if (_fitPending) Fit(); };
        InitSelectionTools();
        View.Changed += () => { _host.Invalidate(); ViewChanged?.Invoke(); };
    }

    public Document Document { get; private set; }
    public ViewTransform View { get; } = new();
    public BrushSettings Brush { get; set; } = new();
    public CanvasTool Tool { get; set; } = CanvasTool.Brush;
    /// <summary>Held-key tool (Space = hand, R = rotate, Alt = eyedropper); wins over <see cref="Tool"/> while set.</summary>
    public CanvasTool? TemporaryTool
    {
        get => _temp;
        set { _temp = value; _host.Invalidate(); }
    }
    private CanvasTool? _temp;
    public CanvasTool EffectiveTool => _temp ?? Tool;

    /// <summary>Document coordinates under the pointer (null when it's outside the canvas window).</summary>
    public Vector2? PointerDoc => _hover is { } h ? View.ToDoc(h) : null;

    /// <summary>Layer tiles on the GPU (all layers and masks), for diagnostics.</summary>
    public int GpuTilesInUse => _gpu?.UsedSlots ?? 0;

    /// <summary>Milliseconds the last stroke took to merge and read back (shown in diagnostics).</summary>
    public double LastCommitMs { get; private set; }

    public event Action? ViewChanged;
    public event Action? PointerMoved;
    public event Action? DocumentEdited;
    public event Action<(byte R, byte G, byte B)>? ColorPicked;
    /// <summary>Layers were added, removed, reordered or changed (name, visibility, opacity, blend, locks, active layer).</summary>
    public event Action? LayersChanged;
    /// <summary>Something the user should know, e.g. why a stroke didn't start ("this layer is hidden").</summary>
    public event Action<string>? Notice;
    /// <summary>The window moved to a monitor with another colour profile (or colour management was switched).</summary>
    public event Action? DisplayChanged;

    // ------------------------------------------------------------------ colour management for the screen

    private nint _monitor = -1;
    private ColorTransform? _displayTransform;

    /// <summary>The colour profile of the monitor the canvas is on (sRGB when it has none).</summary>
    public ColorProfile DisplayProfile { get; private set; } = ColorProfile.Srgb;

    /// <summary>Pen pressure curve (Settings › Pen): 1 linear, below 1 a light touch gives more, above 1 needs a firmer press.</summary>
    public float PressureGamma { get; set; } = 1f;

    /// <summary>Convert the picture's colours to the monitor's (View menu). On by default.</summary>
    public bool ColorManageDisplay
    {
        get => _colorManage;
        set { _colorManage = value; _host.Invalidate(); DisplayChanged?.Invoke(); }
    }
    private bool _colorManage = true;

    /// <summary>Looks up the monitor and its profile again: call when the window may have moved to another monitor.</summary>
    public void CheckDisplay(bool force = false)
    {
        if (_host.Handle == 0) return;
        var info = DisplayProfiles.ForWindow(_host.Handle);
        if (!force && info.Monitor == _monitor && info.Profile.SameAs(DisplayProfile)) return;
        _monitor = info.Monitor;
        DisplayProfile = info.Profile;
        if (info.Problem != null) Notice?.Invoke(info.Problem);
        _host.Invalidate();
        DisplayChanged?.Invoke();
    }

    /// <summary>Picture → monitor, rebuilt when either side changes; null when nothing needs converting.</summary>
    private ColorTransform? DisplayTransform()
    {
        if (!_colorManage) return null;
        var t = _displayTransform;
        if (t == null || !ReferenceEquals(t.From, Document.Profile) || !ReferenceEquals(t.To, DisplayProfile))
            _displayTransform = t = new ColorTransform(Document.Profile, DisplayProfile);
        return t.IsIdentity ? null : t;
    }

    /// <summary>
    /// Shows another document (opening a file, switching tabs). Anything half-done on the old one (a stroke, a
    /// transform, a crop) is cancelled first. <paramref name="view"/>: where to look (a tab's remembered view); null fits.
    /// </summary>
    public void SetDocument(Document doc, ViewTransform.State? view = null)
    {
        CancelStroke();
        if (_transform != null) CancelTransform();
        if (CropPending) CancelCrop();
        CancelSelectionDrag();
        _gpu?.Dispose();
        Document = doc;
        _gpu = new DocumentGpu(_renderer, doc);
        _gpu.SetSelection(doc.Selection);
        _polygon.Clear();
        if (view is { } v) View.Restore(v); else Fit();
        LayersChanged?.Invoke();
        DocumentEdited?.Invoke();
    }

    // ------------------------------------------------------------------ view commands

    public void Fit()
    {
        if (_host.PixelWidth < 2) { _fitPending = true; return; }
        _fitPending = false;
        View.Fit(Document.Width, Document.Height, _host.PixelWidth, _host.PixelHeight);
    }

    private Vector2 ViewCenter => new(_host.PixelWidth / 2f, _host.PixelHeight / 2f);
    public void ActualPixels() => View.ActualPixels(ViewCenter);
    public void ZoomBy(double factor) => View.ZoomAround(ViewCenter, factor);
    /// <summary>A given zoom (1 = 100 %), around the middle of the view.</summary>
    public void ZoomTo(double zoom) => View.SetZoom(zoom, ViewCenter);
    public void RotateBy(double degrees) => View.RotateAround(ViewCenter, degrees * Math.PI / 180);
    public void ResetRotation() => View.SetAngle(0, ViewCenter);
    public void ToggleMirror() => View.ToggleMirror(ViewCenter);

    // ------------------------------------------------------------------ edit commands

    public bool Undo() => ApplyHistory(Document.History.Undo);
    public bool Redo() => ApplyHistory(Document.History.Redo);

    private bool ApplyHistory(Func<IHistoryTarget, HistoryStep?> op)
    {
        if (_drag != Drag.None) return false;
        if (_transform != null) CancelTransform();
        if (CropPending) CancelCrop();
        var step = op(this);
        if (step == null) return false;
        if (step.StackBefore != null)
        {
            if (!EnsureGpuSize()) { _gpu!.SyncLayers(); _gpu.SetSelection(Document.Selection); }
            LayersChanged?.Invoke();
        }
        _host.Invalidate();
        DocumentEdited?.Invoke();
        return true;
    }

    // Undo/redo come through here, so the GPU copy changes together with the document.
    void IHistoryTarget.SetTile(Layer layer, TileKey key, TileData? tile, bool mask)
    {
        var target = mask ? layer.Mask?.Tiles : layer.Tiles;
        if (target == null) return; // the mask this change was made on is gone (a later step removed it)
        target.Set(key, tile);
        _gpu!.Upload(layer, key, target.Get(key), mask);
    }

    void IHistoryTarget.RestoreStack(LayerStackState state) => Document.RestoreStack(state);

    // ------------------------------------------------------------------ layer commands

    /// <summary>Applies a layer edit (a <see cref="LayerOps"/> call), records it, and refreshes the GPU copy.</summary>
    public bool Apply(HistoryStep? step)
    {
        if (step == null) return false;
        Document.History.Push(step);
        if (EnsureGpuSize()) { _host.Invalidate(); LayersChanged?.Invoke(); DocumentEdited?.Invoke(); return true; }
        _gpu!.SyncLayers();
        _gpu.SetSelection(Document.Selection);
        foreach (var t in step.Tiles) if (t.Target is { } ts) _gpu.Upload(t.Layer, t.Key, ts.Get(t.Key), t.Mask);
        _host.Invalidate();
        LayersChanged?.Invoke();
        DocumentEdited?.Invoke();
        return true;
    }

    /// <summary>Makes <paramref name="layer"/> active; <paramref name="mask"/> picks what brushes paint: its mask or its pixels.</summary>
    /// <summary>
    /// After crop / canvas size / image size / rotate (or undoing one) the canvas has a new size: the GPU copy is
    /// rebuilt for it and the view refitted. Returns true when that happened.
    /// </summary>
    private bool EnsureGpuSize()
    {
        if (_gpu == null || _gpu.Size == (Document.Width, Document.Height)) return false;
        _gpu.Dispose();
        _gpu = new DocumentGpu(_renderer, Document);
        _gpu.SetSelection(Document.Selection);
        Fit();
        return true;
    }

    public void SelectLayer(Layer layer, bool mask = false)
    {
        if (_drag == Drag.Stroke) return;
        mask &= layer.Mask != null;
        if (Document.ActiveLayer == layer && Document.EditMask == mask) return;
        Document.ActiveLayer = layer;
        Document.EditMask = mask;
        LayersChanged?.Invoke();
    }

    /// <summary>Selects the layer above (+1) or below (−1) the active one, as listed in the Layers panel.</summary>
    public void SelectRelative(int delta)
    {
        var order = PanelOrder().ToList(); // bottom first, through expanded groups
        int i = order.IndexOf(Document.ActiveLayer) + delta;
        if (i >= 0 && i < order.Count) SelectLayer(order[i]);
    }

    private IEnumerable<Layer> PanelOrder()
    {
        IEnumerable<Layer> Walk(IReadOnlyList<Layer> list)
        {
            foreach (var l in list)
            {
                if (l.IsGroup && !l.Collapsed) foreach (var c in Walk(l.Children)) yield return c;
                yield return l;
            }
        }
        return Walk(Document.Layers);
    }

    /// <summary>The full composited image (BGRA8 straight alpha) from the GPU: for export and project previews.</summary>
    public byte[] ReadComposite() => _gpu!.ReadComposite();

    /// <summary>A small copy of the picture for panels (from the GPU's mipmaps): 8-bit BGRA and its size.</summary>
    public (byte[] Bgra, int Width, int Height) ReadPreview(int maxWidth) => _gpu!.ReadPreview(maxWidth);

    /// <summary>The canvas area in window pixels.</summary>
    public (int Width, int Height) ViewSize => (_host.PixelWidth, _host.PixelHeight);

    /// <summary>Scrolls the view so <paramref name="doc"/> (a document point) is in the middle.</summary>
    public void CenterOn(Vector2 doc) => View.PanBy(ViewCenter - View.ToScreen(doc));

    /// <summary>The full composited image as 16-bit RGBA straight alpha (export, flatten, copy merged).</summary>
    public ushort[] ReadComposite16() => _gpu!.ReadComposite16();

    public void CancelStroke()
    {
        if (_drag == Drag.Stroke) _gpu?.CancelStroke();
        _drag = Drag.None;
        _stroke = null;
        _host.Invalidate();
    }

    // ------------------------------------------------------------------ input

    void ICanvasInput.PointerDown(InputSample s, PointerButton button)
    {
        if (_drag != Drag.None) return;
        var p = new Vector2((float)s.X, (float)s.Y);
        _last = p;
        _hover = p;
        _dragButton = button;
        if (_transform != null && button == PointerButton.Primary) { TransformDown(s); return; }
        var tool = button switch
        {
            PointerButton.Middle => CanvasTool.Hand,
            PointerButton.Secondary => CanvasTool.Eyedropper, // right mouse button or pen barrel button: pick a colour
            _ => s.Kind == PointerKind.Eraser ? CanvasTool.Eraser : EffectiveTool,  // the pen's eraser end erases
        };
        switch (tool)
        {
            case CanvasTool.Brush or CanvasTool.Eraser:
            {
                var layer = Document.ActiveLayer;
                bool onMask = Document.EditMask;
                if (!Document.IsEffectivelyVisible(layer)) { Notice?.Invoke($"\"{layer.Name}\" is hidden: show it to paint on it."); break; }
                if (layer.LockPixels) { Notice?.Invoke($"\"{layer.Name}\" is locked: unlock it to paint on it."); break; }
                if (!layer.HasPixels && !onMask)
                {
                    Notice?.Invoke(layer.IsAdjustment
                        ? "An adjustment layer has no pixels: paint its mask to choose where it applies."
                        : "A group has no pixels of its own: pick a layer inside it, or paint the group's mask.");
                    break;
                }
                _drag = Drag.Stroke;
                var brush = Brush with { Mode = tool == CanvasTool.Eraser ? BrushMode.Erase : BrushMode.Paint };
                if (onMask)
                {
                    // Masks are grey: the brush colour becomes its brightness, and the eraser paints black (hides).
                    byte g = tool == CanvasTool.Eraser ? (byte)0 : MaskGrey(Brush.Color);
                    brush = brush with { Mode = BrushMode.Paint, Color = (g, g, g) };
                }
                _stroke = new StrokeBuilder(brush with { PressureGamma = PressureGamma });
                _gpu!.BeginStroke(brush, layer, onMask);
                AddToStroke(s);
                break;
            }
            case CanvasTool.Hand: _drag = Drag.Pan; break;
            case CanvasTool.Rotate: _drag = Drag.Rotate; break;
            case CanvasTool.Eyedropper: _drag = Drag.Pick; Pick(p); break;
            case CanvasTool.SelectRect or CanvasTool.SelectEllipse or CanvasTool.Lasso or CanvasTool.PolygonLasso or CanvasTool.MagicWand:
                SelectionDown(tool, s);
                break;
            case CanvasTool.Move: MoveDown(s); break;
            case CanvasTool.Crop: CropDown(s); break;
        }
    }

    void ICanvasInput.PointerMove(InputSample s, bool pressed)
    {
        var p = new Vector2((float)s.X, (float)s.Y);
        _hover = p;
        switch (_drag)
        {
            case Drag.Stroke: AddToStroke(s); break;
            case Drag.Pan: View.PanBy(p - _last); break;
            case Drag.Rotate:
            {
                var c = ViewCenter;
                double a0 = Math.Atan2(_last.Y - c.Y, _last.X - c.X), a1 = Math.Atan2(p.Y - c.Y, p.X - c.X);
                View.RotateAround(c, a1 - a0);
                break;
            }
            case Drag.Pick: Pick(p); break;
            case Drag.SelectShape or Drag.Lasso: SelectionMove(s); break;
            case Drag.Move: MoveDrag(s); break;
            case Drag.Transform: TransformDrag(s); break;
            case Drag.Crop: CropDrag(s); break;
            default: _host.Invalidate(); break; // brush outline follows the pointer
        }
        _last = p;
        PointerMoved?.Invoke();
    }

    void ICanvasInput.PointerUp(InputSample s, PointerButton button)
    {
        if (button != _dragButton) return;
        if (_drag is Drag.SelectShape or Drag.Lasso) SelectionUp(s);
        if (_drag == Drag.Move) MoveUp();
        if (_drag == Drag.Stroke)
        {
            AddToStroke(s);
            try { Commit(); }
            catch (GpuTileBudgetException ex) { _gpu!.CancelStroke(); Notice?.Invoke(ex.Message); }
        }
        _drag = Drag.None;
        _stroke = null;
        _host.Invalidate();
    }

    void ICanvasInput.PointerLeave()
    {
        _hover = null;
        _host.Invalidate();
        PointerMoved?.Invoke();
    }

    void ICanvasInput.Wheel(double x, double y, int delta, bool ctrl, bool shift)
    {
        var anchor = new Vector2((float)x, (float)y);
        if (shift) View.RotateAround(anchor, Math.Sign(delta) * 15 * Math.PI / 180);
        else View.ZoomAround(anchor, Math.Pow(1.2, delta / 120.0));
    }

    void ICanvasInput.Cancel()
    {
        CancelStroke();
        CancelSelectionDrag();
        if (_drag == Drag.Move) MoveUp();
        if (_drag is Drag.Transform or Drag.Crop) _drag = Drag.None;
    }

    private void AddToStroke(InputSample s)
    {
        if (_stroke == null) return;
        var (dx, dy) = View.ToDoc(s.X, s.Y);
        var dabs = _stroke.Add(dx, dy, s.Pressure, s.HasPressure);
        if (dabs.Count > 0) { _gpu!.AddDabs(dabs); _host.Invalidate(); }
    }

    private void Commit()
    {
        long t0 = Stopwatch.GetTimestamp();
        var (layer, mask, tiles) = _gpu!.CommitStroke();
        if (layer == null || tiles.Count == 0) return;
        var target = mask ? layer.Mask?.Tiles : layer.Tiles;
        if (target == null) return;
        var changes = new List<TileChange>();
        foreach (var (k, px) in tiles)
        {
            var before = target.Get(k);
            target.Set(k, TileData.FromBytes(px));
            var after = target.Get(k);
            if (after == null) _gpu.Upload(layer, k, null, mask); // back to the default (empty / white): free the GPU slot
            changes.Add(new TileChange(layer, k, before, after, mask));
        }
        string label = mask ? "Paint mask" : _stroke?.Brush.Mode == BrushMode.Erase ? "Eraser" : "Brush";
        Document.History.Push(new HistoryStep(label, changes));
        LastCommitMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        DocumentEdited?.Invoke();
    }

    /// <summary>The grey a colour paints on a mask: its brightness (Rec. 709 weights on the stored values).</summary>
    public static byte MaskGrey((byte R, byte G, byte B) c) => (byte)Math.Round(0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B);

    private void Pick(Vector2 screen)
    {
        var d = View.ToDoc(screen);
        var (r, g, b, a) = Document.ColorAt((int)MathF.Floor(d.X), (int)MathF.Floor(d.Y));
        if (a <= 0) return; // nothing there to pick
        ColorPicked?.Invoke((BrushMath.ToByte(r), BrushMath.ToByte(g), BrushMath.ToByte(b)));   // the colour picker is 8-bit
    }

    // ------------------------------------------------------------------ drawing

    private bool ShowsOutline => _transform == null && (EffectiveTool is CanvasTool.Brush or CanvasTool.Eraser) && _drag is Drag.None or Drag.Stroke;

    private CanvasCursor CurrentCursor => _drag switch
    {
        Drag.Pan => CanvasCursor.Move,
        Drag.Rotate => CanvasCursor.Rotate,
        Drag.Pick => CanvasCursor.Pick,
        Drag.Move => CanvasCursor.Move,
        Drag.Transform => TransformCursor(_transform!.Handle),
        _ => EffectiveTool switch
        {
            _ when _transform != null => TransformCursor(_hover is { } h ? HandleAt(_transform, h) : 8),
            CanvasTool.Brush or CanvasTool.Eraser => Brush.Size * View.Zoom >= 6 ? CanvasCursor.None : CanvasCursor.Cross,
            CanvasTool.Hand => CanvasCursor.Hand,
            CanvasTool.Rotate => CanvasCursor.Rotate,
            CanvasTool.Eyedropper => CanvasCursor.Pick,
            CanvasTool.Crop => CanvasCursor.Crop,
            CanvasTool.SelectRect or CanvasTool.SelectEllipse or CanvasTool.Lasso or CanvasTool.PolygonLasso or CanvasTool.MagicWand => CanvasCursor.Cross,
            CanvasTool.Move => CanvasCursor.Move,
            _ => CanvasCursor.Arrow,
        },
    };

    private void Render(ID3D11RenderTargetView target, int width, int height)
    {
        if (_fitPending) Fit();
        float radius = (float)(Brush.Size * 0.5 * View.Zoom);
        var cursor = ShowsOutline && radius >= 3 ? _hover : null;
        var (outlines, closed) = SelectionOutlines();
        if (TransformOutlines() is { } t) { outlines = t; closed = true; }
        _gpu?.Render(target, new DisplayState(View, width, height, cursor, radius, (0.12f, 0.115f, 0.14f), _antPhase, outlines, closed, CropOverlay(),
            HoverOutline(), DisplayTransform()));
    }

    public void Dispose()
    {
        _gpu?.Dispose();
        _gpu = null;
    }
}
