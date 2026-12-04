using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;

namespace BadPix.App.Icons;

/// <summary>One shape of an icon: its outline, and whether it is stroked and/or filled (in the icon's colour).</summary>
public sealed record IconShape(Geometry Geometry, bool Stroke, bool Fill, double StrokeWidth, double Opacity);

/// <summary>A parsed icon: shapes on a square grid of <see cref="GridSize"/> units (24 for icons, 32 for cursors).</summary>
public sealed record IconArt(IReadOnlyList<IconShape> Shapes, double GridSize, Point? Hotspot);

/// <summary>
/// Our icon set (docs/ICONS.md): SVG files embedded in the app ("icons/tool.brush.svg"), read on first use. WPF has no
/// SVG support, so this reads the plain subset the brief allows: path, circle, ellipse, rect, line, polyline, polygon,
/// in groups; fill/stroke "currentColor" or "none"; stroke-width; opacity. Anything else is an error, so a bad icon
/// shows up in the tests instead of as a blank button.
/// </summary>
public static class IconLibrary
{
    private static readonly Dictionary<string, IconArt?> Cache = [];

    /// <summary>Every icon id the app carries ("tool.brush", "layer.new"…).</summary>
    public static IEnumerable<string> All =>
        typeof(IconLibrary).Assembly.GetManifestResourceNames().Where(n => n.StartsWith("icons/")).Select(n => n[6..^4]);

    public static bool Has(string id) => Get(id) != null;

    /// <summary>The icon, or null when there is no such icon.</summary>
    public static IconArt? Get(string id) => Load("icons/" + id + ".svg");

    /// <summary>A cursor drawing ("cursor.rotate"), with its hotspot.</summary>
    public static IconArt? Cursor(string id) => Load("cursors/" + id + ".svg");

    private static IconArt? Load(string resource)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(resource, out var art)) return art;
            using var s = typeof(IconLibrary).Assembly.GetManifestResourceStream(resource);
            art = s == null ? null : Parse(XDocument.Load(s));
            Cache[resource] = art;
            return art;
        }
    }

    // ------------------------------------------------------------------ SVG subset

    private sealed record Style(bool Stroke, bool Fill, double StrokeWidth, double Opacity);

    public static IconArt Parse(XDocument doc)
    {
        var root = doc.Root ?? throw new FormatException("Empty SVG.");
        var vb = ((string?)root.Attribute("viewBox") ?? "0 0 24 24").Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).Select(Num).ToArray();
        if (vb.Length != 4 || vb[0] != 0 || vb[1] != 0 || vb[2] != vb[3]) throw new FormatException("The viewBox must be a square starting at 0 0.");
        var shapes = new List<IconShape>();
        Walk(root, Inherit(root, new Style(false, true, 1, 1)), shapes);
        Point? hot = root.Attribute("data-hotspot-x") is { } hx && root.Attribute("data-hotspot-y") is { } hy ? new Point(Num(hx.Value), Num(hy.Value)) : null;
        return new IconArt(shapes, vb[2], hot);
    }

    private static Style Inherit(XElement e, Style parent)
    {
        bool Paint(string name, bool current)
        {
            var v = (string?)e.Attribute(name);
            if (v == null) return current;
            v = v.Trim();
            // currentColor, or a literal colour (cursors are drawn white with a black outline: kept as "painted").
            return v != "none";
        }
        return new Style(
            Paint("stroke", parent.Stroke), Paint("fill", parent.Fill),
            e.Attribute("stroke-width") is { } w ? Num(w.Value) : parent.StrokeWidth,
            parent.Opacity * (e.Attribute("opacity") is { } o ? Num(o.Value) : 1));
    }

    private static void Walk(XElement parent, Style style, List<IconShape> shapes)
    {
        foreach (var e in parent.Elements())
        {
            var st = Inherit(e, style);
            Geometry? g = e.Name.LocalName switch
            {
                "g" => null,
                "path" => PathData.Parse((string?)e.Attribute("d") ?? ""),
                "circle" => new EllipseGeometry(new Point(A(e, "cx"), A(e, "cy")), A(e, "r"), A(e, "r")),
                "ellipse" => new EllipseGeometry(new Point(A(e, "cx"), A(e, "cy")), A(e, "rx"), A(e, "ry")),
                "rect" => new RectangleGeometry(new Rect(A(e, "x"), A(e, "y"), A(e, "width"), A(e, "height")),
                    e.Attribute("rx") != null ? A(e, "rx") : A(e, "ry"), e.Attribute("ry") != null ? A(e, "ry") : A(e, "rx")),
                "line" => new LineGeometry(new Point(A(e, "x1"), A(e, "y1")), new Point(A(e, "x2"), A(e, "y2"))),
                "polyline" => Poly((string?)e.Attribute("points") ?? "", false),
                "polygon" => Poly((string?)e.Attribute("points") ?? "", true),
                "title" or "desc" => null,
                var other => throw new FormatException($"<{other}> isn't allowed in icons (docs/ICONS.md)."),
            };
            if (e.Name.LocalName == "g") { Walk(e, st, shapes); continue; }
            if (g == null) continue;
            g.Freeze();
            shapes.Add(new IconShape(g, st.Stroke, st.Fill && e.Name.LocalName != "line", st.StrokeWidth, st.Opacity));
        }
    }

    private static double A(XElement e, string name) => e.Attribute(name) is { } a ? Num(a.Value) : 0;

    private static double Num(string s) => double.Parse(s.Trim().TrimEnd('x', 'p'), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static Geometry Poly(string points, bool closed)
    {
        var n = PathData.Numbers(points);
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            for (int i = 0; i + 1 < n.Count; i += 2)
            {
                var p = new Point(n[i], n[i + 1]);
                if (i == 0) c.BeginFigure(p, closed, closed); else c.LineTo(p, true, true);
            }
        }
        return g;
    }
}

/// <summary>
/// SVG path data ("M8 13.5C10 10 16.8 3.5 20.5 3c-.6 3.6-6.7 11-10 13.1Z") as WPF geometry. Written out rather than
/// handed to WPF's own path parser, which reads a similar but not identical language (packed arc flags, "-.6").
/// </summary>
public static class PathData
{
    public static Geometry Parse(string d)
    {
        var g = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var ctx = g.Open())
        {
            var r = new Reader(d);
            Point cur = default, start = default, lastCtrl = default;
            char cmd = ' ', prev = ' ';
            void Begin(Point p) { ctx.BeginFigure(p, true, false); start = p; }
            while (r.More())
            {
                if (r.PeekCommand() is char c) { cmd = c; r.Skip(); }
                else if (cmd == ' ') throw new FormatException("Path data must start with a command.");
                bool rel = char.IsLower(cmd);
                Point P(double x, double y) => rel ? new Point(cur.X + x, cur.Y + y) : new Point(x, y);
                switch (char.ToUpperInvariant(cmd))
                {
                    case 'M':
                        cur = P(r.Num(), r.Num()); Begin(cur);
                        cmd = rel ? 'l' : 'L';  // further pairs are lines
                        prev = 'M';
                        continue;
                    case 'L': cur = P(r.Num(), r.Num()); ctx.LineTo(cur, true, true); break;
                    case 'H': { double x = r.Num(); cur = new Point(rel ? cur.X + x : x, cur.Y); ctx.LineTo(cur, true, true); break; }
                    case 'V': { double y = r.Num(); cur = new Point(cur.X, rel ? cur.Y + y : y); ctx.LineTo(cur, true, true); break; }
                    case 'C':
                    {
                        var c1 = P(r.Num(), r.Num()); var c2 = P(r.Num(), r.Num()); var e = P(r.Num(), r.Num());
                        ctx.BezierTo(c1, c2, e, true, true); lastCtrl = c2; cur = e; break;
                    }
                    case 'S':
                    {
                        var c1 = char.ToUpperInvariant(prev) is 'C' or 'S' ? new Point(2 * cur.X - lastCtrl.X, 2 * cur.Y - lastCtrl.Y) : cur;
                        var c2 = P(r.Num(), r.Num()); var e = P(r.Num(), r.Num());
                        ctx.BezierTo(c1, c2, e, true, true); lastCtrl = c2; cur = e; break;
                    }
                    case 'Q':
                    {
                        var c1 = P(r.Num(), r.Num()); var e = P(r.Num(), r.Num());
                        ctx.QuadraticBezierTo(c1, e, true, true); lastCtrl = c1; cur = e; break;
                    }
                    case 'T':
                    {
                        var c1 = char.ToUpperInvariant(prev) is 'Q' or 'T' ? new Point(2 * cur.X - lastCtrl.X, 2 * cur.Y - lastCtrl.Y) : cur;
                        var e = P(r.Num(), r.Num());
                        ctx.QuadraticBezierTo(c1, e, true, true); lastCtrl = c1; cur = e; break;
                    }
                    case 'A':
                    {
                        double rx = r.Num(), ry = r.Num(), rot = r.Num();
                        bool large = r.Flag(), sweep = r.Flag();
                        var e = P(r.Num(), r.Num());
                        ctx.ArcTo(e, new Size(Math.Abs(rx), Math.Abs(ry)), rot, large, sweep ? SweepDirection.Clockwise : SweepDirection.Counterclockwise, true, true);
                        cur = e; break;
                    }
                    case 'Z':
                        ctx.LineTo(start, true, true);   // close: SVG joins back to the start point
                        cur = start;
                        // a following command without M starts a new figure at the same point
                        if (r.More() && r.PeekCommand() is char n && char.ToUpperInvariant(n) != 'M') Begin(cur);
                        prev = 'Z';
                        continue;
                    default: throw new FormatException($"Unknown path command '{cmd}'.");
                }
                prev = cmd;
            }
        }
        return g;
    }

    public static List<double> Numbers(string s)
    {
        var r = new Reader(s);
        var list = new List<double>();
        while (r.More()) list.Add(r.Num());
        return list;
    }

    private sealed class Reader(string s)
    {
        private int _i;

        private void SkipSeparators() { while (_i < s.Length && (char.IsWhiteSpace(s[_i]) || s[_i] == ',')) _i++; }
        public bool More() { SkipSeparators(); return _i < s.Length; }
        public void Skip() => _i++;

        public char? PeekCommand()
        {
            SkipSeparators();
            if (_i >= s.Length) return null;
            char c = s[_i];
            return char.IsLetter(c) && c is not ('e' or 'E') ? c : null;
        }

        /// <summary>Arc flags may be packed without separators ("a1 1 0 011 1").</summary>
        public bool Flag()
        {
            SkipSeparators();
            if (_i >= s.Length || s[_i] is not ('0' or '1')) throw new FormatException("Bad arc flag.");
            return s[_i++] == '1';
        }

        public double Num()
        {
            SkipSeparators();
            int b = _i;
            if (_i < s.Length && s[_i] is '+' or '-') _i++;
            bool dot = false;
            while (_i < s.Length && (char.IsDigit(s[_i]) || (s[_i] == '.' && !dot))) { if (s[_i] == '.') dot = true; _i++; }
            if (_i < s.Length && s[_i] is 'e' or 'E')
            {
                _i++;
                if (_i < s.Length && s[_i] is '+' or '-') _i++;
                while (_i < s.Length && char.IsDigit(s[_i])) _i++;
            }
            if (_i == b) throw new FormatException($"Expected a number at {b} in \"{s}\".");
            return double.Parse(s.AsSpan(b, _i - b), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
    }
}
