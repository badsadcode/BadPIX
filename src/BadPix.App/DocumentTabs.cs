using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BadPix.Core;

namespace BadPix.App;

/// <summary>One open picture and what BadPIX remembers about it besides the document itself.</summary>
public sealed class OpenDocument(Document doc)
{
    public Document Doc { get; } = doc;
    /// <summary>History revision at the last save (−1: never saved, e.g. recovered work).</summary>
    public long SavedRevision { get; set; } = doc.History.Revision;
    public long AutosavedRevision { get; set; } = doc.History.Revision;
    /// <summary>The view (zoom, rotation, scroll) to come back to when this tab is picked again.</summary>
    public ViewTransform.State? View { get; set; }
    /// <summary>An autosave of a crashed session this came from: deleted once this work is saved or autosaved again.</summary>
    public string? RecoveredFrom { get; set; }
    /// <summary>The empty picture BadPIX starts with: opening a file replaces it while nothing was done to it.</summary>
    public bool StartBlank { get; set; }

    public bool IsDirty => Doc.History.Revision != SavedRevision;
    public bool IsUntouchedStartBlank => StartBlank && !IsDirty && Doc.ProjectPath == null && Doc.ImagePath == null;
}

/// <summary>The row of tabs above the canvas, one per open picture (as in the concept art), plus "+" for a new one.</summary>
public sealed class DocumentTabs : Border
{
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal };

    public event Action<OpenDocument>? Picked;
    public event Action<OpenDocument>? CloseRequested;
    public event Action? NewRequested;

    public DocumentTabs()
    {
        Height = 32;
        BorderThickness = new Thickness(0, 0, 0, 1);
        SetResourceReference(BackgroundProperty, "Bg0");
        SetResourceReference(BorderBrushProperty, "BorderBrush");
        Child = new ScrollViewer { Content = _row, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    public void Show(IReadOnlyList<OpenDocument> docs, OpenDocument current)
    {
        _row.Children.Clear();
        foreach (var d in docs) _row.Children.Add(Tab(d, d == current));
        var plus = new Button { Content = new Icons.Icon("file.new", 14), Width = 30, Height = 26, Margin = new Thickness(4, 2, 0, 2), Focusable = false, ToolTip = "New picture (Ctrl+N)" };
        plus.Click += (_, _) => NewRequested?.Invoke();
        _row.Children.Add(plus);
    }

    private FrameworkElement Tab(OpenDocument d, bool active)
    {
        var name = new TextBlock { Text = (d.IsDirty ? "● " : "") + d.Doc.Title, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis };
        name.SetResourceReference(TextBlock.ForegroundProperty, active ? "Text" : "TextDim");
        var close = new Button { Content = new Icons.Icon("ui.close", 12), Width = 22, Height = 22, Padding = new Thickness(0), Margin = new Thickness(8, 0, 0, 0), Focusable = false, ToolTip = "Close (Ctrl+W)" };
        close.Click += (_, e) => { e.Handled = true; CloseRequested?.Invoke(d); };
        var stack = new StackPanel { Orientation = Orientation.Horizontal };
        stack.Children.Add(name);
        stack.Children.Add(close);
        var tab = new Border
        {
            Child = stack, Padding = new Thickness(12, 0, 6, 0), BorderThickness = new Thickness(0, 0, 0, 2), Cursor = Cursors.Hand,
            ToolTip = d.Doc.ProjectPath ?? d.Doc.ImagePath ?? "Not saved yet",
        };
        tab.SetResourceReference(BackgroundProperty, active ? "Bg2" : "Bg0");
        if (active) tab.SetResourceReference(BorderBrushProperty, "Accent"); else tab.BorderBrush = Brushes.Transparent;
        tab.MouseLeftButtonDown += (_, _) => Picked?.Invoke(d);
        tab.MouseDown += (_, e) => { if (e.ChangedButton == MouseButton.Middle) { e.Handled = true; CloseRequested?.Invoke(d); } };   // middle click closes, like browsers
        return tab;
    }
}
