using System.Diagnostics;
using System.Numerics;
using System.Windows.Threading;
using BadPix.Core;

namespace BadPix.Canvas;

/// <summary>
/// Selection tools on the canvas: rectangle and ellipse (drag; Shift held while dragging makes a square/circle),
/// lasso (drag a free shape), polygon lasso (click corners; click the first point, double-click or Enter to close;
/// Backspace removes the last point; Esc cancels), magic wand (click).
/// How the new shape combines with the selection: the options bar's mode, or held keys when you start:
/// Shift adds, Alt subtracts, Shift+Alt intersects. A click without dragging (rectangle/ellipse) deselects.
/// </summary>
public sealed partial class CanvasController
{
    private readonly DispatcherTimer _ants = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private uint _antPhase;
    private SelectionMode _dragMode;
    private CanvasTool _dragTool;
    private Vector2 _shapeStart, _shapeEnd;        // document coordinates
    private readonly List<Vector2> _lasso = [];     // document coordinates
    private readonly List<Vector2> _polygon = [];   // document coordinates, polygon lasso in progress
    private SelectionMode _polygonMode;
    private long _lastPolygonClick;

    /// <summary>How new shapes combine with the selection when no modifier key is held.</summary>
    public SelectionMode DefaultSelectionMode { get; set; } = SelectionMode.Replace;
    /// <summary>Magic wand: how different (0..255 per channel) a pixel may be and still be selected.</summary>
    public int WandTolerance { get; set; } = 32;
    /// <summary>Magic wand: only pixels connected to the one clicked.</summary>
    public bool WandContiguous { get; set; } = true;
    /// <summary>Magic wand: look at the visible image instead of the active layer.</summary>
    public bool WandSampleMerged { get; set; }

    /// <summary>True while a polygon lasso is being drawn (Enter closes it, Esc cancels).</summary>
    public bool PolygonInProgress => _polygon.Count > 0;

    private void InitSelectionTools()
    {
        _ants.Tick += (_, _) =>
        {
            if (Document.Selection == null && _drag is not (Drag.SelectShape or Drag.Lasso) && _polygon.Count == 0) return;
            _antPhase++;
            _host.Invalidate();
        };
        _ants.Start();
    }

    private static SelectionMode ModeFromKeys(SelectionMode fallback)
    {
        bool shift = Native.GetKeyState(0x10) < 0, alt = Native.GetKeyState(0x12) < 0;
        return (shift, alt) switch
        {
            (true, true) => SelectionMode.Intersect,
            (true, false) => SelectionMode.Add,
            (false, true) => SelectionMode.Subtract,
            _ => fallback,
        };
    }

    private Vector2 DocPoint(InputSample s)
    {
        var (x, y) = View.ToDoc(s.X, s.Y);
        return new Vector2((float)x, (float)y);
    }

    private void SelectionDown(CanvasTool tool, InputSample s)
    {
        var p = DocPoint(s);
        switch (tool)
        {
            case CanvasTool.SelectRect or CanvasTool.SelectEllipse:
                _drag = Drag.SelectShape;
                _dragTool = tool;
                _dragMode = ModeFromKeys(DefaultSelectionMode);
                _shapeStart = _shapeEnd = p;
                break;
            case CanvasTool.Lasso:
                _drag = Drag.Lasso;
                _dragMode = ModeFromKeys(DefaultSelectionMode);
                _lasso.Clear();
                _lasso.Add(p);
                break;
            case CanvasTool.PolygonLasso:
                PolygonClick(p);
                break;
            case CanvasTool.MagicWand:
                Wand(p, ModeFromKeys(DefaultSelectionMode));
                break;
        }
        _host.Invalidate();
    }

    private void SelectionMove(InputSample s)
    {
        var p = DocPoint(s);
        if (_drag == Drag.SelectShape)
        {
            if (Native.GetKeyState(0x10) < 0 && _dragMode != SelectionMode.Add)
            {   // Shift held while dragging: square / circle
                var d = p - _shapeStart;
                float m = Math.Max(Math.Abs(d.X), Math.Abs(d.Y));
                p = _shapeStart + new Vector2(Math.Sign(d.X) * m, Math.Sign(d.Y) * m);
            }
            _shapeEnd = p;
        }
        else if (_lasso.Count == 0 || Vector2.Distance(_lasso[^1], p) * View.Zoom >= 1.5) _lasso.Add(p);
        _host.Invalidate();
    }

    private void SelectionUp(InputSample s)
    {
        SelectionMove(s);
        if (_drag == Drag.SelectShape)
        {
            var screenSize = (_shapeEnd - _shapeStart) * (float)View.Zoom;
            if (Math.Abs(screenSize.X) < 3 && Math.Abs(screenSize.Y) < 3)
            {   // a click, not a drag: deselect (in replace mode)
                if (_dragMode == SelectionMode.Replace) Apply(LayerOps.Select(Document, null, "Deselect"));
            }
            else
            {
                var shape = _dragTool == CanvasTool.SelectRect
                    ? SelectionOps.Rectangle(Document.Width, Document.Height, _shapeStart.X, _shapeStart.Y, _shapeEnd.X, _shapeEnd.Y)
                    : SelectionOps.Ellipse(Document.Width, Document.Height, _shapeStart.X, _shapeStart.Y, _shapeEnd.X, _shapeEnd.Y);
                Commit(shape, _dragMode, _dragTool == CanvasTool.SelectRect ? "Rectangle selection" : "Ellipse selection");
            }
        }
        else if (_drag == Drag.Lasso)
        {
            if (_lasso.Count >= 3)
                Commit(SelectionOps.Polygon(Document.Width, Document.Height, _lasso.Select(v => ((double)v.X, (double)v.Y)).ToList()), _dragMode, "Lasso selection");
            _lasso.Clear();
        }
        _drag = Drag.None;
        _host.Invalidate();
    }

    private void PolygonClick(Vector2 p)
    {
        long now = Stopwatch.GetTimestamp();
        bool doubleClick = _polygon.Count > 0 && (now - _lastPolygonClick) * 1000.0 / Stopwatch.Frequency < 400 &&
                           Vector2.Distance(_polygon[^1], p) * View.Zoom < 6;
        _lastPolygonClick = now;
        if (_polygon.Count == 0) _polygonMode = ModeFromKeys(DefaultSelectionMode);
        bool closesOnStart = _polygon.Count >= 3 && Vector2.Distance(_polygon[0], p) * View.Zoom < 8;
        if (doubleClick || closesOnStart) { FinishPolygon(); return; }
        _polygon.Add(p);
    }

    /// <summary>Closes the polygon lasso (Enter, double-click, or a click on the first point).</summary>
    public void FinishPolygon()
    {
        if (_polygon.Count >= 3)
            Commit(SelectionOps.Polygon(Document.Width, Document.Height, _polygon.Select(v => ((double)v.X, (double)v.Y)).ToList()), _polygonMode, "Polygon selection");
        _polygon.Clear();
        _host.Invalidate();
    }

    /// <summary>Takes back the last polygon-lasso point (Backspace).</summary>
    public void UndoPolygonPoint()
    {
        if (_polygon.Count > 0) _polygon.RemoveAt(_polygon.Count - 1);
        _host.Invalidate();
    }

    public void CancelSelectionDrag()
    {
        if (_drag is Drag.SelectShape or Drag.Lasso) _drag = Drag.None;
        _lasso.Clear();
        _polygon.Clear();
        _host.Invalidate();
    }

    private void Wand(Vector2 p, SelectionMode mode)
    {
        int x = (int)MathF.Floor(p.X), y = (int)MathF.Floor(p.Y);
        if (x < 0 || y < 0 || x >= Document.Width || y >= Document.Height) return;
        Func<int, int, (byte B, byte G, byte R, byte A)> pixel;
        if (WandSampleMerged)
        {
            var merged = ReadComposite();
            int w = Document.Width;
            pixel = (px, py) => { int i = (py * w + px) * 4; return (merged[i], merged[i + 1], merged[i + 2], merged[i + 3]); };
        }
        else
        {
            var layer = Document.ActiveLayer;
            if (!layer.HasPixels) { Notice?.Invoke("The magic wand looks at a layer's pixels: pick a layer, or tick \"All layers\"."); return; }
            pixel = (px, py) =>   // the wand's tolerance is in 8-bit steps
            {
                var (r, g, b, a) = Document.Pixel16(layer, px, py);
                return (Px.To8(b), Px.To8(g), Px.To8(r), Px.To8(a));
            };
        }
        var shape = SelectionOps.MagicWand(Document.Width, Document.Height, pixel, x, y, WandTolerance, WandContiguous);
        Commit(shape, mode, "Magic wand");
    }

    private void Commit(Selection shape, SelectionMode mode, string label)
    {
        var combined = Selection.Combine(Document.Selection, shape, mode);
        Apply(LayerOps.Select(Document, combined, label));
    }

    /// <summary>Screen-space outlines of what's being drawn, and whether to close them.</summary>
    private (IReadOnlyList<IReadOnlyList<Vector2>>? Lines, bool Closed) SelectionOutlines()
    {
        if (_drag == Drag.SelectShape)
        {
            IEnumerable<Vector2> pts = _dragTool == CanvasTool.SelectRect
                ? [_shapeStart, new(_shapeEnd.X, _shapeStart.Y), _shapeEnd, new(_shapeStart.X, _shapeEnd.Y)]
                : SelectionOps.EllipsePoints(_shapeStart.X, _shapeStart.Y, _shapeEnd.X, _shapeEnd.Y).Select(t => new Vector2((float)t.X, (float)t.Y));
            return ([pts.Select(View.ToScreen).ToList()], true);
        }
        if (_drag == Drag.Lasso && _lasso.Count > 1) return ([_lasso.Select(View.ToScreen).ToList()], false);
        if (_polygon.Count > 0)
        {
            var pts = _polygon.Select(View.ToScreen).ToList();
            if (_hover is { } h) pts.Add(h); // the edge that follows the pointer
            return ([pts], false);
        }
        return (null, false);
    }
}
