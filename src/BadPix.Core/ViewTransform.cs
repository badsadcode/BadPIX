using System.Numerics;

namespace BadPix.Core;

/// <summary>
/// How the document is shown in the canvas window: zoom, rotation, mirror and pan. Maps document coordinates to
/// window pixels and back:  screen = Pan + Rotate(Angle) · Scale(±Zoom, Zoom) · doc.
/// Mirroring is a view-only flip (the pixels don't change), handy for checking a drawing with fresh eyes.
/// </summary>
public sealed class ViewTransform
{
    public const double MinZoom = 0.01, MaxZoom = 64;

    public double Zoom { get; private set; } = 1;
    /// <summary>Rotation in radians, clockwise on screen.</summary>
    public double Angle { get; private set; }
    public bool Mirror { get; private set; }
    public Vector2 Pan { get; private set; }

    public event Action? Changed;

    /// <summary>The whole view, to put back later (each open picture remembers its own).</summary>
    public readonly record struct State(double Zoom, double Angle, bool Mirror, Vector2 Pan);

    public State Capture() => new(Zoom, Angle, Mirror, Pan);

    public void Restore(State s)
    {
        Zoom = Math.Clamp(s.Zoom, MinZoom, MaxZoom); Angle = s.Angle; Mirror = s.Mirror; Pan = s.Pan;
        Changed?.Invoke();
    }

    private Matrix3x2 Linear => Matrix3x2.CreateScale((float)(Mirror ? -Zoom : Zoom), (float)Zoom) * Matrix3x2.CreateRotation((float)Angle);

    /// <summary>Document → window pixels.</summary>
    public Matrix3x2 DocToScreen => Linear * Matrix3x2.CreateTranslation(Pan);

    public Matrix3x2 ScreenToDoc
    {
        get
        {
            Matrix3x2.Invert(DocToScreen, out var inv);
            return inv;
        }
    }

    public Vector2 ToDoc(Vector2 screen) => Vector2.Transform(screen, ScreenToDoc);
    public Vector2 ToScreen(Vector2 doc) => Vector2.Transform(doc, DocToScreen);

    /// <summary>Double-precision screen → document, for input samples (sub-pixel pen positions matter).</summary>
    public (double X, double Y) ToDoc(double sx, double sy)
    {
        double c = Math.Cos(Angle), s = Math.Sin(Angle);
        double x = sx - Pan.X, y = sy - Pan.Y;
        double ux = (x * c + y * s) / Zoom, uy = (-x * s + y * c) / Zoom;
        return (Mirror ? -ux : ux, uy);
    }

    /// <summary>Zooms by <paramref name="factor"/> keeping the document point under <paramref name="anchor"/> still.</summary>
    public void ZoomAround(Vector2 anchor, double factor) => SetZoom(Zoom * factor, anchor);

    public void SetZoom(double zoom, Vector2 anchor)
    {
        var d = ToDoc(anchor);
        Zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        Pan += anchor - ToScreen(d);
        Changed?.Invoke();
    }

    public void PanBy(Vector2 delta)
    {
        Pan += delta;
        Changed?.Invoke();
    }

    /// <summary>Rotates by <paramref name="radians"/> around a window point.</summary>
    public void RotateAround(Vector2 anchor, double radians) => SetAngle(Angle + radians, anchor);

    public void SetAngle(double radians, Vector2 anchor)
    {
        var d = ToDoc(anchor);
        Angle = Math.IEEERemainder(radians, 2 * Math.PI);
        Pan += anchor - ToScreen(d);
        Changed?.Invoke();
    }

    public void ToggleMirror(Vector2 anchor)
    {
        var d = ToDoc(anchor);
        Mirror = !Mirror;
        Pan += anchor - ToScreen(d);
        Changed?.Invoke();
    }

    /// <summary>Shows the whole document centred in a window of the given size, unrotated, unmirrored.</summary>
    public void Fit(int docWidth, int docHeight, double viewWidth, double viewHeight, double margin = 24)
    {
        Angle = 0;
        Mirror = false;
        double z = Math.Min((viewWidth - 2 * margin) / docWidth, (viewHeight - 2 * margin) / docHeight);
        Zoom = Math.Clamp(z > 0 ? z : 1, MinZoom, MaxZoom);
        Pan = new Vector2((float)((viewWidth - docWidth * Zoom) / 2), (float)((viewHeight - docHeight * Zoom) / 2));
        Changed?.Invoke();
    }

    /// <summary>100 % zoom, keeping the document point at <paramref name="anchor"/> still.</summary>
    public void ActualPixels(Vector2 anchor) => SetZoom(1, anchor);
}
