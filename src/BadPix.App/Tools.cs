using BadPix.Canvas;

namespace BadPix.App;

/// <summary>Which settings the options bar shows for a tool.</summary>
public enum ToolOptions { Brush, Selection, Wand, HintOnly }

/// <summary>
/// One tool, defined once: the toolbar, its shortcut command and the options bar are built from this list.
/// Tools sharing a <see cref="Key"/> are a family: pressing the key again switches between them (M: rectangle /
/// ellipse, L: lasso / polygon lasso).
/// </summary>
public sealed record ToolDef(
    CanvasTool Tool, string Id, string Name, string Icon, string? Key, ToolOptions Options, string Hint,
    bool SymbolFont = false, bool GroupStart = false);

public static class ToolList
{
    public static readonly IReadOnlyList<ToolDef> All =
    [
        new(CanvasTool.Brush, "brush", "Brush", "", "B", ToolOptions.Brush, "Paint · [ ] size · Shift+[ ] hardness · hold Alt to pick a colour"),
        new(CanvasTool.Eraser, "eraser", "Eraser", "", "E", ToolOptions.Brush, "Erase (or flip your pen)"),
        new(CanvasTool.Eyedropper, "pick", "Pick colour", "", "I", ToolOptions.HintOnly, "Click to pick a colour from the picture (also: hold Alt, or right-click)"),
        new(CanvasTool.Hand, "hand", "Hand", "", "H", ToolOptions.HintOnly, "Drag to move the view (also: hold Space, or the middle mouse button)"),
        new(CanvasTool.Rotate, "rotate", "Rotate view", "", null, ToolOptions.HintOnly, "Drag to turn the view (also: hold R, or Shift+wheel) · 5 resets"),
        new(CanvasTool.Move, "move", "Move", "✥", "V", ToolOptions.HintOnly,
            "Drag to move the layer (with a selection: the selected pixels) · arrow keys nudge, Shift+arrow 10 px · Ctrl+T free transform", SymbolFont: true, GroupStart: true),
        new(CanvasTool.Crop, "crop", "Crop", "", "C", ToolOptions.HintOnly, "Drag the part to keep · Enter crops · Esc cancels"),
        new(CanvasTool.SelectRect, "rect", "Rectangle selection", "⬚", "M", ToolOptions.Selection,
            "Shift adds, Alt subtracts, Shift+Alt intersects · a click without dragging deselects", SymbolFont: true, GroupStart: true),
        new(CanvasTool.SelectEllipse, "ellipse", "Ellipse selection", "◌", "M", ToolOptions.Selection,
            "Shift adds, Alt subtracts, Shift+Alt intersects · a click without dragging deselects", SymbolFont: true),
        new(CanvasTool.Lasso, "lasso", "Lasso", "➰", "L", ToolOptions.Selection, "Draw around something · Shift adds, Alt subtracts", SymbolFont: true),
        new(CanvasTool.PolygonLasso, "polygon", "Polygon lasso", "⬠", "L", ToolOptions.Selection,
            "Click corners · click the first one or Enter to close · Backspace: undo a point · Esc: cancel", SymbolFont: true),
        new(CanvasTool.MagicWand, "wand", "Magic wand", "✦", "W", ToolOptions.Wand, "Click a colour · Shift adds, Alt subtracts", SymbolFont: true),
    ];

    public static ToolDef For(CanvasTool t) => All.First(d => d.Tool == t);
}
