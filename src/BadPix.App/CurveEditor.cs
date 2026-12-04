using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BadPix.Core;

namespace BadPix.App;

/// <summary>
/// A square curve you shape by hand: drag a point to move it, click the line to add one, drag a point out of the box
/// (or right-click it) to remove it. The two end points stay but can move. Draws with the same spline the adjustment
/// uses (<see cref="AdjustmentMath.Spline"/>), so what you see is what you get.
/// </summary>
public sealed class CurveEditor : System.Windows.Controls.Canvas
{
    private const double Size = 220, Hit = 9;
    private List<CurvePoint> _points = [.. CurvesAdjustment.Straight];
    private int _dragging = -1;
    private bool _outside;
    private Color _lineColor = Colors.White;

    /// <summary>Raised while dragging (live) with the new points, sorted by X.</summary>
    public event Action<IReadOnlyList<CurvePoint>>? Changed;

    public CurveEditor()
    {
        Width = Size;
        Height = Size;
        ClipToBounds = false;
        Background = (Brush)Application.Current.FindResource("Bg0");
        Cursor = Cursors.Cross;
        Redraw();
    }

    public void SetPoints(IReadOnlyList<CurvePoint>? points, Color line)
    {
        if (_dragging >= 0) return; // don't fight the hand
        _points = [.. (points ?? CurvesAdjustment.Straight).OrderBy(p => p.X)];
        _lineColor = line;
        Redraw();
    }

    private static Point ToScreen(CurvePoint p) => new(p.X * Size, (1 - p.Y) * Size);
    private static CurvePoint FromScreen(Point s) => new((float)Math.Clamp(s.X / Size, 0, 1), (float)Math.Clamp(1 - s.Y / Size, 0, 1));

    private int PointAt(Point s)
    {
        for (int i = 0; i < _points.Count; i++)
            if ((ToScreen(_points[i]) - s).Length <= Hit) return i;
        return -1;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var s = e.GetPosition(this);
        int i = PointAt(s);
        if (i < 0)
        {
            var p = FromScreen(s);
            if (_points.Any(q => Math.Abs(q.X - p.X) < 0.01f)) return;   // too close to another point
            _points.Add(p);
            _points.Sort((a, b) => a.X.CompareTo(b.X));
            i = _points.IndexOf(p);
        }
        _dragging = i;
        _outside = false;
        CaptureMouse();
        Moved(s);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragging >= 0) Moved(e.GetPosition(this));
        else Cursor = PointAt(e.GetPosition(this)) >= 0 ? Cursors.SizeAll : Cursors.Cross;
    }

    private void Moved(Point s)
    {
        bool end = _dragging == 0 || _dragging == _points.Count - 1;
        _outside = !end && _points.Count > 2 && (s.X < -20 || s.X > Size + 20 || s.Y < -20 || s.Y > Size + 20);
        var p = FromScreen(s);
        // A point stays between its neighbours (no swapping places mid-drag).
        float lo = _dragging > 0 ? _points[_dragging - 1].X + 0.01f : 0, hi = _dragging < _points.Count - 1 ? _points[_dragging + 1].X - 0.01f : 1;
        _points[_dragging] = new CurvePoint(Math.Clamp(p.X, lo, Math.Max(lo, hi)), p.Y);
        Redraw();
        Changed?.Invoke(Current());
    }

    private List<CurvePoint> Current() => _outside ? [.. _points.Where((_, i) => i != _dragging)] : [.. _points];

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_dragging < 0) return;
        if (_outside) _points.RemoveAt(_dragging);
        _dragging = -1;
        _outside = false;
        ReleaseMouseCapture();
        Redraw();
        Changed?.Invoke(Current());
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        int i = PointAt(e.GetPosition(this));
        if (i <= 0 || i >= _points.Count - 1) return;
        _points.RemoveAt(i);
        Redraw();
        Changed?.Invoke(Current());
        e.Handled = true;
    }

    private void Redraw()
    {
        Children.Clear();
        var grid = (Brush)Application.Current.FindResource("BorderBrush");
        for (int k = 1; k < 4; k++)
        {
            Children.Add(new Line { X1 = Size * k / 4, Y1 = 0, X2 = Size * k / 4, Y2 = Size, Stroke = grid, StrokeThickness = 1 });
            Children.Add(new Line { X1 = 0, Y1 = Size * k / 4, X2 = Size, Y2 = Size * k / 4, Stroke = grid, StrokeThickness = 1 });
        }
        Children.Add(new Line { X1 = 0, Y1 = Size, X2 = Size, Y2 = 0, Stroke = grid, StrokeThickness = 1, StrokeDashArray = [3, 3] });
        var shown = Current();
        var f = AdjustmentMath.Spline(shown);
        var line = new Polyline { Stroke = new SolidColorBrush(_lineColor), StrokeThickness = 2 };
        for (int x = 0; x <= Size; x += 2) line.Points.Add(new Point(x, (1 - Math.Clamp(f((float)(x / Size)), 0, 1)) * Size));
        Children.Add(line);
        for (int i = 0; i < _points.Count; i++)
        {
            bool gone = _outside && i == _dragging;
            var s = ToScreen(_points[i]);
            var dot = new Ellipse
            {
                Width = 10, Height = 10, Fill = i == _dragging ? new SolidColorBrush(_lineColor) : (Brush)Application.Current.FindResource("Bg1"),
                Stroke = new SolidColorBrush(_lineColor), StrokeThickness = 2, Opacity = gone ? 0.3 : 1,
            };
            SetLeft(dot, s.X - 5);
            SetTop(dot, s.Y - 5);
            Children.Add(dot);
        }
    }
}
