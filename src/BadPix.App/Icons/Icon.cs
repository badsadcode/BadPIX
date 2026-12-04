using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace BadPix.App.Icons;

/// <summary>
/// Shows one icon of our set (<see cref="IconLibrary"/>) in the current text colour, so it follows the theme, greys
/// out with a disabled button, and turns accent-coloured where the style says so. Default size 18 px.
/// <code>new Icon("tool.brush")</code>, or in XAML <c>&lt;icons:Icon Id="ui.close" Size="12"/&gt;</c>.
/// </summary>
public sealed class Icon : FrameworkElement
{
    public static readonly DependencyProperty IdProperty = DependencyProperty.Register(nameof(Id), typeof(string), typeof(Icon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(nameof(Size), typeof(double), typeof(Icon),
        new FrameworkPropertyMetadata(18.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Inherited like text colour: a button's Foreground colours its icon.</summary>
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(Icon),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public Icon() { }

    public Icon(string id, double size = 18)
    {
        Id = id;
        Size = size;
    }

    public string? Id { get => (string?)GetValue(IdProperty); set => SetValue(IdProperty, value); }
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override Size MeasureOverride(Size available) => new(Size, Size);

    protected override void OnRender(DrawingContext dc)
    {
        if (Id is not { } id || IconLibrary.Get(id) is not { } art) return;
        Draw(dc, art, Foreground, Size);   // disabled: the button's style dims the colour
    }

    /// <summary>Draws icon art at <paramref name="size"/> pixels in one brush.</summary>
    public static void Draw(DrawingContext dc, IconArt art, Brush brush, double size, double opacity = 1)
    {
        double k = size / art.GridSize;
        dc.PushTransform(new ScaleTransform(k, k));
        if (opacity < 1) dc.PushOpacity(opacity);
        foreach (var s in art.Shapes)
        {
            if (s.Opacity < 1) dc.PushOpacity(s.Opacity);
            var pen = s.Stroke ? new Pen(brush, s.StrokeWidth) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round } : null;
            dc.DrawGeometry(s.Fill ? brush : null, pen, s.Geometry);
            if (s.Opacity < 1) dc.Pop();
        }
        if (opacity < 1) dc.Pop();
        dc.Pop();
    }
}
