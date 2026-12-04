using System.Numerics;
using BadPix.Core;

namespace BadPix.Canvas;

/// <summary>
/// Move tool, free transform and crop tool.
///
/// Move (V): click picks the layer under the pointer (<see cref="AutoSelectLayer"/>), then drag moves it (a group moves
/// everything inside); with a selection, the active layer's selected pixels are lifted and moved instead. Hold Ctrl to
/// keep to one axis, Alt to move at quarter speed (precise). Arrow keys nudge (Shift: 10 px). What goes past the canvas
/// edge is kept (within <see cref="Document.Reach"/>), so it can be moved back.
/// Free transform (Ctrl+T): corners scale (Shift keeps proportions), edge handles stretch, drag inside to move (Ctrl: one
/// axis, Alt: precise), outside to rotate (Shift: 15° steps). Alt on a corner or edge works from the centre. Ctrl+corner
/// distorts, Ctrl+Alt+corner distorts symmetrically, Ctrl+Shift+Alt+corner makes perspective, Ctrl+edge skews.
/// Enter or double-click applies, Esc cancels. Each handle shows a matching cursor.
/// Crop (C): drag the part to keep; Enter crops, Esc cancels.
/// The preview is drawn by the GPU through the transform; applying resamples the pixels once (BadPix.Core).
/// </summary>
public sealed partial class CanvasController
{
    // --- move tool
    private List<Layer> _moveTargets = [];
    private TransformOps.Floating? _floating;
    private Vector2 _moveLast, _moveAcc;   // pointer last seen, and the accumulated move (Alt adds a quarter)
    private Homography _moveTransform = Homography.Identity;

    // --- free transform session
    private sealed class TransformSession
    {
        public required List<Layer> Targets;
        public TransformOps.Floating? Floating;
        public required (double X0, double Y0, double X1, double Y1) Source;   // document rectangle being transformed
        public required Vector2[] Quad;                                       // where its corners are now (TL, TR, BR, BL)
        public Vector2[] DragStartQuad = [];
        public int Handle = -1;                                               // 0..3 corners, 4..7 edges, 8 move, 9 rotate
        public Vector2 DragStart, Last, Acc;                                  // where the drag began, pointer last seen, move so far
        public bool Perspective;
        public long LastClick;
    }
    private TransformSession? _transform;

    // --- crop
    private Vector2? _cropA, _cropB;

    public bool TransformActive => _transform != null;
    public bool CropPending => _cropA != null && _cropB != null;

    // ------------------------------------------------------------------ move tool

    /// <summary>Move tool: a click picks the layer whose pixels are under the pointer (no selection only).</summary>
    public bool AutoSelectLayer { get; set; } = true;

    private void MoveDown(InputSample s)
    {
        if (AutoSelectLayer && Document.Selection == null)
        {
            var at = DocPoint(s);
            if (Document.LayerAt((int)MathF.Floor(at.X), (int)MathF.Floor(at.Y)) is { } hit && (hit != Document.ActiveLayer || Document.EditMask))
            {
                Document.ActiveLayer = hit;
                Document.EditMask = false;
                LayersChanged?.Invoke();
            }
        }
        var layer = Document.ActiveLayer;
        if (!Document.IsEffectivelyVisible(layer)) { Notice?.Invoke($"\"{layer.Name}\" is hidden: show it to move it."); return; }
        if (Document.EditMask) { Notice?.Invoke("Moving works on the layer's pixels: click its picture in the Layers panel first."); return; }
        if (Document.Selection != null && layer.HasPixels)
        {
            _floating = TransformOps.Lift(Document, layer);
            if (_floating == null) return;
            AfterLift(_floating);
            _moveTargets = [_floating.Layer];
        }
        else _moveTargets = TransformOps.Targets(layer);
        if (_moveTargets.Count == 0) return;
        _drag = Drag.Move;
        _moveLast = DocPoint(s);
        _moveAcc = Vector2.Zero;
        _moveTransform = Homography.Identity;
    }

    private readonly Dictionary<Layer, (long Revision, (int X0, int Y0, int X1, int Y1)? Box)> _boundsCache = [];

    /// <summary>
    /// Move tool, pointer hovering: the outline (screen pixels) of the layer a click would pick, like Affinity Photo.
    /// Bounds are cached per layer and document state, so hovering costs a lookup.
    /// </summary>
    private IReadOnlyList<Vector2>? HoverOutline()
    {
        if (EffectiveTool != CanvasTool.Move || _drag != Drag.None || _transform != null || !AutoSelectLayer || Document.Selection != null) return null;
        if (_hover is not { } h) return null;
        var d = View.ToDoc(h);
        if (Document.LayerAt((int)MathF.Floor(d.X), (int)MathF.Floor(d.Y)) is not { } layer) return null;
        long rev = Document.History.Revision;
        if (!_boundsCache.TryGetValue(layer, out var c) || c.Revision != rev)
        {
            if (_boundsCache.Count > 64) _boundsCache.Clear();
            _boundsCache[layer] = c = (rev, Resample.OpaqueBounds(layer.Tiles, Document.Reach));
        }
        if (c.Box is not { } b) return null;
        return [View.ToScreen(new(b.X0, b.Y0)), View.ToScreen(new(b.X1 + 1, b.Y0)), View.ToScreen(new(b.X1 + 1, b.Y1 + 1)), View.ToScreen(new(b.X0, b.Y1 + 1))];
    }

    /// <summary>Keeps only the larger component: horizontal or vertical.</summary>
    private static Vector2 Axis(Vector2 d) => Math.Abs(d.X) >= Math.Abs(d.Y) ? new Vector2(d.X, 0) : new Vector2(0, d.Y);

    private void AfterLift(TransformOps.Floating f)
    {
        foreach (var c in f.Lift) _gpu!.Upload(c.Layer, c.Key, c.Layer.Tiles.Get(c.Key));
        _gpu!.SyncLayers();
        _gpu.SetSelection(null);   // the ants would stay behind while the pixels move: hide them until done
    }

    private void MoveDrag(InputSample s)
    {
        var p = DocPoint(s);
        _moveAcc += (p - _moveLast) * (Native.GetKeyState(0x12) < 0 ? 0.25f : 1f);   // Alt: precise
        _moveLast = p;
        var d = Native.GetKeyState(0x11) < 0 ? Axis(_moveAcc) : _moveAcc;            // Ctrl: one axis
        _moveTransform = Homography.Translation(Math.Round(d.X), Math.Round(d.Y));
        _gpu!.SetPreviewTransform(_moveTargets, _moveTransform);
        _host.Invalidate();
    }

    private void MoveUp()
    {
        _gpu!.SetPreviewTransform(null, Homography.Identity);
        bool moved = _moveTransform != Homography.Identity;
        if (_floating != null)
        {
            if (moved) ApplyAfterFloating(TransformOps.Drop(Document, _floating, _moveTransform, "Move selection"));
            else { CancelFloating(_floating); }
            _floating = null;
        }
        else if (moved) Apply(TransformOps.Transform(Document, _moveTargets, _moveTransform, "Move", moveSelection: false));
        _moveTargets = [];
        _drag = Drag.None;
        _host.Invalidate();
    }

    private void ApplyAfterFloating(HistoryStep step)
    {
        Apply(step);
        foreach (var t in step.Tiles) if (t.Target is { } ts) _gpu!.Upload(t.Layer, t.Key, ts.Get(t.Key), t.Mask);
    }

    private void CancelFloating(TransformOps.Floating f)
    {
        TransformOps.Cancel(Document, f);
        foreach (var c in f.Lift) _gpu!.Upload(c.Layer, c.Key, c.Layer.Tiles.Get(c.Key));
        _gpu!.SyncLayers();
        _gpu.SetSelection(Document.Selection);
        LayersChanged?.Invoke();
    }

    /// <summary>Arrow keys with the move tool: shift the active layer (or the selected pixels) by a few pixels.</summary>
    public void Nudge(int dx, int dy)
    {
        if (_drag != Drag.None || _transform != null) return;
        var layer = Document.ActiveLayer;
        if (Document.EditMask || !Document.IsEffectivelyVisible(layer)) return;
        var move = Homography.Translation(dx, dy);
        if (Document.Selection != null && layer.HasPixels)
        {
            if (TransformOps.Lift(Document, layer) is { } f) { AfterLift(f); ApplyAfterFloating(TransformOps.Drop(Document, f, move, "Nudge")); }
        }
        else Apply(TransformOps.Transform(Document, TransformOps.Targets(layer), move, "Nudge", moveSelection: false));
    }

    // ------------------------------------------------------------------ free transform

    /// <summary>Ctrl+T: puts handles around the active layer's content (or the selected pixels).</summary>
    public void BeginTransform()
    {
        if (_transform != null || _drag != Drag.None) return;
        var layer = Document.ActiveLayer;
        if (Document.EditMask) { Notice?.Invoke("Free transform works on the layer's pixels: click its picture in the Layers panel first."); return; }
        if (!Document.IsEffectivelyVisible(layer)) { Notice?.Invoke($"\"{layer.Name}\" is hidden: show it to transform it."); return; }
        TransformOps.Floating? floating = null;
        List<Layer> targets;
        (int X0, int Y0, int X1, int Y1)? box;
        if (Document.Selection != null && layer.HasPixels)
        {
            box = Document.Selection.Bounds();
            floating = TransformOps.Lift(Document, layer);
            if (floating == null) return;
            AfterLift(floating);
            targets = [floating.Layer];
        }
        else
        {
            targets = TransformOps.Targets(layer);
            box = TransformOps.ContentBounds(Document, targets);
        }
        if (box is not { } b) { if (floating != null) CancelFloating(floating); Notice?.Invoke("There's nothing on this layer to transform."); return; }
        var src = ((double)b.X0, (double)b.Y0, (double)b.X1 + 1, (double)b.Y1 + 1);
        _transform = new TransformSession
        {
            Targets = targets, Floating = floating, Source = src,
            Quad = [new((float)src.Item1, (float)src.Item2), new((float)src.Item3, (float)src.Item2), new((float)src.Item3, (float)src.Item4), new((float)src.Item1, (float)src.Item4)],
        };
        UpdateTransformPreview();
        Notice?.Invoke("Transform: corners scale (Shift: keep proportions), outside rotates (Shift: 15°), Alt: from the centre, " +
            "Ctrl: distort / skew, Ctrl+Alt+Shift: perspective. Enter applies, Esc cancels.");
    }

    private Homography CurrentTransform(TransformSession t) =>
        Homography.RectToQuad(t.Source, t.Quad.Select(v => ((double)v.X, (double)v.Y)).ToArray());

    private void UpdateTransformPreview()
    {
        if (_transform is not { } t) return;
        try { _gpu!.SetPreviewTransform(t.Targets, CurrentTransform(t)); }
        catch (InvalidOperationException) { /* squashed flat for a moment: keep the last good preview */ }
        _host.Invalidate();
    }

    public void ApplyTransform()
    {
        if (_transform is not { } t) return;
        _transform = null;
        _gpu!.SetPreviewTransform(null, Homography.Identity);
        Homography h;
        try { h = CurrentTransform(t); }
        catch (InvalidOperationException ex) { Notice?.Invoke(ex.Message); CancelTransformSession(t); return; }
        if (t.Floating != null) ApplyAfterFloating(TransformOps.Drop(Document, t.Floating, h, "Transform selection"));
        else Apply(TransformOps.Transform(Document, t.Targets, h, "Free transform", moveSelection: false));
        _host.Invalidate();
    }

    public void CancelTransform()
    {
        if (_transform is not { } t) return;
        _transform = null;
        CancelTransformSession(t);
    }

    private void CancelTransformSession(TransformSession t)
    {
        _gpu!.SetPreviewTransform(null, Homography.Identity);
        if (t.Floating != null) CancelFloating(t.Floating);
        _host.Invalidate();
    }

    private Vector2[] ScreenQuad(TransformSession t) => t.Quad.Select(View.ToScreen).ToArray();

    private static Vector2 Mid(Vector2 a, Vector2 b) => (a + b) / 2;

    /// <summary>Which handle is under a window point: 0..3 corners, 4..7 edges, 8 inside (move), 9 outside (rotate).</summary>
    private int HandleAt(TransformSession t, Vector2 screen)
    {
        var q = ScreenQuad(t);
        for (int i = 0; i < 4; i++) if (Vector2.Distance(q[i], screen) < 9) return i;
        for (int i = 0; i < 4; i++) if (Vector2.Distance(Mid(q[i], q[(i + 1) % 4]), screen) < 9) return 4 + i;
        return Inside(q, screen) ? 8 : 9;
    }

    /// <summary>
    /// The cursor for a transform handle: inside moves, outside rotates, and corners and edges get the resize arrow
    /// that points the way the handle sits from the centre (so it turns with a rotated box).
    /// </summary>
    private CanvasCursor TransformCursor(int handle)
    {
        if (handle == 8) return CanvasCursor.Move;
        if (handle is < 0 or 9 || _transform is not { } t) return CanvasCursor.Rotate;
        var q = ScreenQuad(t);
        var c = (q[0] + q[1] + q[2] + q[3]) / 4;
        var at = handle < 4 ? q[handle] : Mid(q[handle - 4], q[(handle - 3) % 4]);
        double deg = Math.Atan2(at.Y - c.Y, at.X - c.X) * 180 / Math.PI;
        deg = ((deg % 180) + 180) % 180;                     // a line, not a direction: 0..180
        return ((int)Math.Round(deg / 45) % 4) switch
        {
            0 => CanvasCursor.SizeWE,
            1 => CanvasCursor.SizeNWSE,                       // screen y points down: 45° is ↘
            2 => CanvasCursor.SizeNS,
            _ => CanvasCursor.SizeNESW,
        };
    }

    private static bool Inside(Vector2[] q, Vector2 p)
    {
        bool inside = false;
        for (int i = 0, j = 3; i < 4; j = i++)
            if ((q[i].Y > p.Y) != (q[j].Y > p.Y) && p.X < (q[j].X - q[i].X) * (p.Y - q[i].Y) / (q[j].Y - q[i].Y) + q[i].X) inside = !inside;
        return inside;
    }

    private void TransformDown(InputSample s)
    {
        var t = _transform!;
        var screen = new Vector2((float)s.X, (float)s.Y);
        t.Handle = HandleAt(t, screen);
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (t.Handle == 8 && (now - t.LastClick) * 1000.0 / System.Diagnostics.Stopwatch.Frequency < 400) { ApplyTransform(); return; }
        t.LastClick = now;
        t.DragStart = t.Last = DocPoint(s);
        t.Acc = Vector2.Zero;
        t.DragStartQuad = (Vector2[])t.Quad.Clone();
        _drag = Drag.Transform;
    }

    private void TransformDrag(InputSample s)
    {
        var t = _transform!;
        var p = DocPoint(s);
        bool shift = Native.GetKeyState(0x10) < 0, ctrl = Native.GetKeyState(0x11) < 0, alt = Native.GetKeyState(0x12) < 0;
        // Inside the box Alt means "precise" (quarter speed); on handles it means "from the centre".
        t.Acc += (p - t.Last) * (t.Handle == 8 && alt ? 0.25f : 1f);
        t.Last = p;
        var d = t.Acc;
        var q0 = t.DragStartQuad;
        var q = (Vector2[])q0.Clone();
        var c = (q0[0] + q0[1] + q0[2] + q0[3]) / 4;
        switch (t.Handle)
        {
            case 8:
                if (ctrl) d = Axis(d);                                     // Ctrl: one axis
                for (int i = 0; i < 4; i++) q[i] = q0[i] + d;
                break;
            case 9:
            {
                var now = t.DragStart + d;
                double a = Math.Atan2(now.Y - c.Y, now.X - c.X) - Math.Atan2(t.DragStart.Y - c.Y, t.DragStart.X - c.X);
                if (shift) a = Math.Round(a / (Math.PI / 12)) * (Math.PI / 12);   // Shift: 15° steps
                var rot = Matrix3x2.CreateRotation((float)a, c);
                for (int i = 0; i < 4; i++) q[i] = Vector2.Transform(q0[i], rot);
                break;
            }
            case >= 0 and <= 3 when ctrl && shift && alt:
            {
                // Perspective: the corner and its neighbour along the edge you drag along move in opposite directions.
                int k = t.Handle, n1 = (k + 1) % 4, n2 = (k + 3) % 4;
                var e1 = Vector2.Normalize(q0[n1] - q0[k]); var e2 = Vector2.Normalize(q0[n2] - q0[k]);
                bool first = Math.Abs(Vector2.Dot(d, e1)) >= Math.Abs(Vector2.Dot(d, e2));
                var e = first ? e1 : e2; int n = first ? n1 : n2;
                var along = Vector2.Dot(d, e) * e;
                q[k] = q0[k] + along;
                q[n] = q0[n] - along;
                t.Perspective = true;
                break;
            }
            case >= 0 and <= 3 when ctrl && alt:
                q[t.Handle] = q0[t.Handle] + d;                            // symmetric distort: the opposite corner mirrors it
                q[(t.Handle + 2) % 4] = q0[(t.Handle + 2) % 4] - d;
                t.Perspective = true;
                break;
            case >= 0 and <= 3 when ctrl || t.Perspective:
                t.Perspective = true;
                q[t.Handle] = q0[t.Handle] + d;   // distort: just that corner
                break;
            case >= 0 and <= 3:
            {
                // Scale the parallelogram along its own edge directions: from the opposite corner, or (Alt) the centre.
                int k = t.Handle, o = (k + 2) % 4;
                var e1 = q0[(o + 1) % 4] - q0[o];     // edges leaving the opposite corner
                var e2 = q0[(o + 3) % 4] - q0[o];
                var origin = alt ? c : q0[o];
                if (alt) { e1 /= 2; e2 /= 2; }
                var target = q0[k] + d - origin;
                // Solve target = a·e1 + b·e2 for the corner (a = b = 1 now).
                float det = e1.X * e2.Y - e1.Y * e2.X;
                if (Math.Abs(det) < 1e-6) break;
                float a = (target.X * e2.Y - target.Y * e2.X) / det, b = (e1.X * target.Y - e1.Y * target.X) / det;
                if (shift) { float m = Math.Abs(a) > Math.Abs(b) ? a : b; a = Math.Sign(a) * Math.Abs(m); b = Math.Sign(b) * Math.Abs(m); }
                if (alt)
                {
                    q[k] = c + a * e1 + b * e2;
                    q[o] = c - a * e1 - b * e2;
                    q[(o + 1) % 4] = c + a * e1 - b * e2;   // corners relative to the centre: ±a·e1 ±b·e2 (half edges)
                    q[(o + 3) % 4] = c - a * e1 + b * e2;
                }
                else
                {
                    q[o] = q0[o];
                    q[(o + 1) % 4] = q0[o] + a * e1;
                    q[k] = q0[o] + a * e1 + b * e2;
                    q[(o + 3) % 4] = q0[o] + b * e2;
                }
                break;
            }
            case >= 4 and <= 7:
            {
                int i = t.Handle - 4, j = (i + 1) % 4, i2 = (i + 2) % 4, j2 = (i + 3) % 4;   // this edge: i→j; opposite: i2→j2
                if (ctrl)
                {
                    // Skew: slide the edge along itself (Alt: the opposite edge slides the other way).
                    var dir = q0[j] - q0[i];
                    if (dir.Length() < 1e-3) break;
                    dir = Vector2.Normalize(dir);
                    var slide = Vector2.Dot(d, dir) * dir;
                    q[i] = q0[i] + slide; q[j] = q0[j] + slide;
                    if (alt) { q[i2] = q0[i2] - slide; q[j2] = q0[j2] - slide; }
                    break;
                }
                // Stretch: move the edge's two corners along the direction of the neighbouring edge (Alt: both edges).
                var across = q0[(j + 1) % 4] - q0[j];          // from this edge towards the opposite one
                float len = across.Length();
                if (len < 1e-3) break;
                var nrm = -across / len;                         // outwards
                var by = Vector2.Dot(d, nrm) * nrm;
                q[i] = q0[i] + by; q[j] = q0[j] + by;
                if (alt) { q[i2] = q0[i2] - by; q[j2] = q0[j2] - by; }
                break;
            }
        }
        t.Quad = q;
        UpdateTransformPreview();
    }

    // ------------------------------------------------------------------ crop

    private void CropDown(InputSample s)
    {
        _cropA = _cropB = DocPoint(s);
        _drag = Drag.Crop;
    }

    private void CropDrag(InputSample s)
    {
        var p = DocPoint(s);
        _cropB = new Vector2(Math.Clamp(p.X, 0, Document.Width), Math.Clamp(p.Y, 0, Document.Height));
        _host.Invalidate();
    }

    private (int X, int Y, int W, int H)? CropRect()
    {
        if (_cropA is not { } a || _cropB is not { } b) return null;
        int x0 = (int)Math.Round(Math.Clamp(Math.Min(a.X, b.X), 0, Document.Width)), y0 = (int)Math.Round(Math.Clamp(Math.Min(a.Y, b.Y), 0, Document.Height));
        int x1 = (int)Math.Round(Math.Clamp(Math.Max(a.X, b.X), 0, Document.Width)), y1 = (int)Math.Round(Math.Clamp(Math.Max(a.Y, b.Y), 0, Document.Height));
        return x1 - x0 < 1 || y1 - y0 < 1 ? null : (x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>Enter with the crop tool: keeps only the dragged rectangle.</summary>
    public void ApplyCrop()
    {
        if (CropRect() is not { } r) return;
        _cropA = _cropB = null;
        Apply(CanvasOps.Crop(Document, r.X, r.Y, r.W, r.H));
    }

    public void CancelCrop()
    {
        _cropA = _cropB = null;
        _host.Invalidate();
    }

    // ------------------------------------------------------------------ overlays

    private IReadOnlyList<IReadOnlyList<Vector2>>? TransformOutlines()
    {
        if (_transform is { } t)
        {
            var q = ScreenQuad(t);
            var list = new List<IReadOnlyList<Vector2>> { q };
            var handles = q.Concat(Enumerable.Range(0, 4).Select(i => Mid(q[i], q[(i + 1) % 4])));
            foreach (var h in handles)
                list.Add([h + new Vector2(-4, -4), h + new Vector2(4, -4), h + new Vector2(4, 4), h + new Vector2(-4, 4)]);
            return list;
        }
        if (CropRect() is { } r)
        {
            var c = new[] { new Vector2(r.X, r.Y), new Vector2(r.X + r.W, r.Y), new Vector2(r.X + r.W, r.Y + r.H), new Vector2(r.X, r.Y + r.H) };
            return [c.Select(View.ToScreen).ToList()];
        }
        return null;
    }

    private (float, float, float, float)? CropOverlay() =>
        CropRect() is { } r ? (r.X, r.Y, r.X + r.W, r.Y + r.H) : null;
}
