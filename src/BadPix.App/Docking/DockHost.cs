using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace BadPix.App.Docking;

/// <summary>A panel the dock host can place: an id, a title and its content.</summary>
/// <summary>
/// A dockable panel. Where it goes when it first appears (or is shown again): its home zone, in a group of its own or
/// as a tab in the zone's last group, or, with <see cref="HomeWith"/>, as a tab next to that panel when it's docked.
/// </summary>
public sealed record PanelDef(string Id, string Title, FrameworkElement Content, DockZone HomeZone, bool HomeOwnGroup = true, string? HomeWith = null);

/// <summary>
/// The docking area around the canvas: zones on the left, right and bottom, each a stack of tab groups with splitters.
/// Panels move with their tab's right-click menu (dock left / right / bottom, make a group of their own, float, hide)
/// or by dragging a tab out of the window area (it floats where you drop it). Closing a floating panel's window docks it
/// again. The arrangement lives in a <see cref="DockLayout"/>, so it can be saved, restored and reset.
/// </summary>
public sealed class DockHost : Grid
{
    private readonly Dictionary<string, PanelDef> _panels = [];
    private readonly Dictionary<string, PanelWindow> _windows = [];
    private readonly FrameworkElement _center;
    private readonly Window _owner;
    private readonly Action<KeyEventArgs> _forwardKey;
    private bool _closing;

    public DockLayout Layout { get; private set; }

    /// <summary>Raised after any change of arrangement (for menus that show panel state).</summary>
    public event Action? LayoutChanged;

    public DockHost(Window owner, FrameworkElement center, IEnumerable<PanelDef> panels, DockLayout? saved, Action<KeyEventArgs> forwardKey)
    {
        _owner = owner;
        _center = center;
        _forwardKey = forwardKey;
        foreach (var p in panels) _panels[p.Id] = p;
        Layout = saved ?? new DockLayout();
        var placed = Layout.AllPanels().ToHashSet();
        Layout.Normalize(_panels.Keys.ToList(), Home);
        // Panels new to a saved layout (added in a newer BadPIX) join their neighbour, without taking its place on screen.
        foreach (var p in _panels.Values.Where(p => !placed.Contains(p.Id))) PlaceNextToNeighbour(p.Id, keepNeighbourInFront: true);
        owner.Closing += (_, _) => _closing = true;
        Rebuild();
        owner.Loaded += (_, _) => { foreach (var f in Layout.Floating.ToList()) OpenWindow(f); };
    }

    public IEnumerable<PanelDef> Panels => _panels.Values;

    private (DockZone, bool) Home(string id) => (_panels[id].HomeZone, _panels[id].HomeOwnGroup);

    /// <summary>Back to the factory arrangement.</summary>
    public void Reset(DockLayout fresh)
    {
        foreach (var w in _windows.Values.ToList()) { w.Release(); w.CloseQuietly(); }
        _windows.Clear();
        Layout = fresh;
        Layout.Normalize(_panels.Keys.ToList(), Home);
        Rebuild();
    }

    public void Toggle(string id)
    {
        if (Layout.IsVisible(id)) Hide(id); else Show(id);
    }

    public void Show(string id)
    {
        if (Layout.IsVisible(id)) { Focus(id); return; }
        Layout.Hidden.Remove(id);
        var (zone, own) = Home(id);
        Layout.Dock(id, zone, own);
        PlaceNextToNeighbour(id, keepNeighbourInFront: false);
        Rebuild();
    }

    private void PlaceNextToNeighbour(string id, bool keepNeighbourInFront)
    {
        if (_panels[id].HomeWith is not { } with || Layout.Find(with) is not { } at) return;
        var front = at.Group.Selected;
        Layout.DockWith(id, with);
        if (keepNeighbourInFront) Layout.Find(with)!.Value.Group.Selected = front;
    }

    public void Hide(string id)
    {
        CloseWindow(id);
        Layout.Hide(id);
        Rebuild();
    }

    /// <summary>Brings a panel to the front (selects its tab, or activates its window).</summary>
    public void Focus(string id)
    {
        if (_windows.TryGetValue(id, out var w)) { w.Activate(); return; }
        if (Layout.Find(id) is { } at) { at.Group.Selected = id; Rebuild(); }
    }

    private void Dock(string id, DockZone zone, bool own)
    {
        CloseWindow(id);
        Layout.Dock(id, zone, own);
        Rebuild();
    }

    private void Float(string id, Point screen)
    {
        var size = _panels[id].Content.ActualWidth > 50 ? new Size(_panels[id].Content.ActualWidth + 20, Math.Max(200, _panels[id].Content.ActualHeight + 50)) : new Size(320, 420);
        var dip = DipFromScreen(screen);
        Layout.Float(id, dip.X - 40, dip.Y - 15, size.Width, size.Height);
        Rebuild();
        OpenWindow(Layout.Floating.First(f => f.Id == id));
    }

    // ------------------------------------------------------------------ building

    /// <summary>Rebuilds the zones from the layout (cheap: a few grids and tab controls; panel contents are reused).</summary>
    public void Rebuild()
    {
        // Floating panels stay in their windows. The canvas is never removed: it is a native window, and taking it out
        // of the tree would destroy and rebuild it (swap chain and all).
        foreach (var p in _panels.Values) if (!Layout.IsFloating(p.Id)) Detach(p.Content);
        for (int i = Children.Count - 1; i >= 0; i--) if (Children[i] != _center) Children.RemoveAt(i);
        RowDefinitions.Clear();
        ColumnDefinitions.Clear();
        bool left = Layout.Left.Count > 0, right = Layout.Right.Count > 0, bottom = Layout.Bottom.Count > 0;

        ColumnDefinitions.Add(new ColumnDefinition { Width = left ? new GridLength(Layout.LeftWidth) : new GridLength(0) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = left ? new GridLength(4) : new GridLength(0) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 200 });
        ColumnDefinitions.Add(new ColumnDefinition { Width = right ? new GridLength(4) : new GridLength(0) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = right ? new GridLength(Layout.RightWidth) : new GridLength(0) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 150 });
        RowDefinitions.Add(new RowDefinition { Height = bottom ? new GridLength(4) : new GridLength(0) });
        RowDefinitions.Add(new RowDefinition { Height = bottom ? new GridLength(Layout.BottomHeight) : new GridLength(0) });

        if (!Children.Contains(_center)) Add(_center, 0, 2);
        if (left) { Add(Zone(DockZone.Left, vertical: true), 0, 0, rowSpan: 3); Add(Splitter(vertical: true, () => Layout.LeftWidth = ColumnDefinitions[0].ActualWidth), 0, 1, rowSpan: 3); }
        if (right) { Add(Zone(DockZone.Right, vertical: true), 0, 4, rowSpan: 3); Add(Splitter(vertical: true, () => Layout.RightWidth = ColumnDefinitions[4].ActualWidth), 0, 3, rowSpan: 3); }
        if (bottom) { Add(Zone(DockZone.Bottom, vertical: false), 2, 2); Add(Splitter(vertical: false, () => Layout.BottomHeight = RowDefinitions[2].ActualHeight), 1, 2); }
        LayoutChanged?.Invoke();
    }

    private void Add(UIElement e, int row, int col, int rowSpan = 1)
    {
        SetRow(e, row); SetColumn(e, col); SetRowSpan(e, rowSpan);
        Children.Add(e);
    }

    private static void Detach(FrameworkElement e)
    {
        switch (e.Parent)
        {
            case Panel p: p.Children.Remove(e); break;
            case ContentControl c: c.Content = null; break;
            case Decorator d: d.Child = null; break;
        }
    }

    private GridSplitter Splitter(bool vertical, Action saved)
    {
        var s = new GridSplitter
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            ResizeDirection = vertical ? GridResizeDirection.Columns : GridResizeDirection.Rows,
            Background = (Brush)Application.Current.FindResource("Bg0"), Focusable = false,
        };
        s.DragCompleted += (_, _) => saved();
        return s;
    }

    /// <summary>A zone: its groups stacked (vertically for side zones, horizontally for the bottom) with splitters.</summary>
    private FrameworkElement Zone(DockZone zone, bool vertical)
    {
        var groups = Layout.Zone(zone);
        var grid = new Grid { Background = (Brush)Application.Current.FindResource("Bg1") };
        for (int i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            if (vertical) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(g.Size, GridUnitType.Star), MinHeight = 60 });
            else grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(g.Size, GridUnitType.Star), MinWidth = 120 });
            var tabs = Group(zone, g);
            if (vertical) SetRow(tabs, i); else SetColumn(tabs, i);
            if (i > 0) tabs.Margin = vertical ? new Thickness(0, 5, 0, 0) : new Thickness(5, 0, 0, 0);
            grid.Children.Add(tabs);
            if (i > 0)
            {
                // A splitter on the shared edge; remembers the groups' sizes when released.
                var s = new GridSplitter
                {
                    Height = vertical ? 5 : double.NaN, Width = vertical ? double.NaN : 5,
                    HorizontalAlignment = vertical ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
                    VerticalAlignment = vertical ? VerticalAlignment.Top : VerticalAlignment.Stretch,
                    ResizeDirection = vertical ? GridResizeDirection.Rows : GridResizeDirection.Columns,
                    ResizeBehavior = GridResizeBehavior.PreviousAndCurrent, Background = (Brush)Application.Current.FindResource("Bg0"), Focusable = false,
                };
                if (vertical) SetRow(s, i); else SetColumn(s, i);
                s.DragCompleted += (_, _) =>
                {
                    for (int k = 0; k < groups.Count; k++)
                        groups[k].Size = vertical ? grid.RowDefinitions[k].ActualHeight : grid.ColumnDefinitions[k].ActualWidth;
                };
                grid.Children.Add(s);
            }
        }
        return grid;
    }

    private TabControl Group(DockZone zone, DockGroup g)
    {
        var tabs = new TabControl { Padding = new Thickness(0) };
        foreach (var id in g.Panels)
        {
            var def = _panels[id];
            var header = new TextBlock { Text = def.Title.ToUpperInvariant(), FontSize = 11, FontWeight = FontWeights.SemiBold };
            var tab = new TabItem
            {
                Header = header, Tag = id,
                Content = new ScrollViewer { Content = def.Content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(12, 10, 12, 12) },
                ContextMenu = TabMenu(id, zone),
            };
            AttachDragOut(tab, id);
            tabs.Items.Add(tab);
            if (id == g.Selected) tabs.SelectedItem = tab;
        }
        tabs.SelectionChanged += (_, e) => { if (e.OriginalSource == tabs && tabs.SelectedItem is TabItem { Tag: string sel }) g.Selected = sel; };
        return tabs;
    }

    private ContextMenu TabMenu(string id, DockZone zone)
    {
        var m = new ContextMenu();
        void Item(string text, Action a, bool enabled = true)
        {
            var mi = new MenuItem { Header = text, IsEnabled = enabled };
            mi.Click += (_, _) => a();
            m.Items.Add(mi);
        }
        Item("Float in its own window", () => Float(id, PointToScreen(new Point(ActualWidth / 2, 80))));
        m.Items.Add(new Separator());
        Item("Dock on the left", () => Dock(id, DockZone.Left, own: true), zone != DockZone.Left);
        Item("Dock on the right", () => Dock(id, DockZone.Right, own: true), zone != DockZone.Right);
        Item("Dock at the bottom", () => Dock(id, DockZone.Bottom, own: true), zone != DockZone.Bottom);
        Item("Make a group of its own", () => Dock(id, zone, own: true), Layout.Find(id) is { } at && at.Group.Panels.Count > 1);
        m.Items.Add(new Separator());
        Item("Hide (Window menu shows it again)", () => Hide(id));
        return m;
    }

    /// <summary>Dragging a tab well away from the docking area floats the panel at the pointer.</summary>
    private void AttachDragOut(TabItem tab, string id)
    {
        Point? start = null;
        tab.PreviewMouseLeftButtonDown += (_, e) => start = e.GetPosition(this);
        tab.PreviewMouseLeftButtonUp += (_, _) => start = null;
        tab.PreviewMouseMove += (_, e) =>
        {
            if (start is not { } s || e.LeftButton != MouseButtonState.Pressed) return;
            var p = e.GetPosition(this);
            bool outside = p.X < -20 || p.Y < -20 || p.X > ActualWidth + 20 || p.Y > ActualHeight + 20;
            if ((p - s).Length > 60 && outside)
            {
                start = null;
                Float(id, PointToScreen(p));
            }
        };
    }

    // ------------------------------------------------------------------ floating windows

    private void OpenWindow(FloatingPanel f)
    {
        if (_windows.ContainsKey(f.Id) || !_panels.TryGetValue(f.Id, out var def)) return;
        Detach(def.Content);
        var w = new PanelWindow(_owner, def.Title, new ScrollViewer { Content = def.Content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(12) }, _forwardKey)
        {
            Left = f.X, Top = f.Y, Width = f.Width, Height = f.Height,
        };
        KeepOnScreen(w);
        w.LocationChanged += (_, _) => { f.X = w.Left; f.Y = w.Top; };
        w.SizeChanged += (_, _) => { f.Width = w.ActualWidth; f.Height = w.ActualHeight; };
        w.Closed += (_, _) =>
        {
            _windows.Remove(f.Id);
            if (_closing || w.Quiet) return;     // app closing: keep it floating for next time
            w.Release();
            Layout.Dock(f.Id, f.ReturnZone, ownGroup: true);
            Rebuild();
        };
        _windows[f.Id] = w;
        w.Show();
    }

    private void CloseWindow(string id)
    {
        if (!_windows.TryGetValue(id, out var w)) return;
        _windows.Remove(id);
        w.Release();
        w.CloseQuietly();
    }

    /// <summary>A window whose monitor is gone comes back on the main screen.</summary>
    private static void KeepOnScreen(Window w)
    {
        double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
        double vr = vl + SystemParameters.VirtualScreenWidth, vb = vt + SystemParameters.VirtualScreenHeight;
        if (w.Left + 60 > vr || w.Left + w.Width - 60 < vl || w.Top < vt || w.Top + 40 > vb)
        {
            w.Left = SystemParameters.WorkArea.Left + 120;
            w.Top = SystemParameters.WorkArea.Top + 120;
        }
    }

    private Point DipFromScreen(Point p)
    {
        var src = PresentationSource.FromVisual(this);
        return src?.CompositionTarget != null ? src.CompositionTarget.TransformFromDevice.Transform(p) : p;
    }
}

/// <summary>
/// A panel in its own window (for a second monitor). Closing it docks the panel again. Shortcuts typed here act on the
/// editor (text boxes keep their keys). Adapted from BadCUT's PanelWindow.
/// </summary>
public sealed class PanelWindow : Window
{
    public bool Quiet { get; private set; }

    public PanelWindow(Window owner, string title, UIElement content, Action<KeyEventArgs> forwardKey)
    {
        Owner = owner;
        Title = $"{title} — BadPIX";
        Icon = owner.Icon;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SetResourceReference(BackgroundProperty, "Bg1");
        SetResourceReference(ForegroundProperty, "Text");
        Content = content;
        PreviewKeyDown += (_, e) => { if (e.OriginalSource is not TextBox) forwardKey(e); };
        SourceInitialized += (_, _) => DarkTitleBar(this);
    }

    /// <summary>Takes the panel's content out of the window (before it is docked elsewhere).</summary>
    public void Release()
    {
        if (Content is ScrollViewer sv) sv.Content = null;
        Content = null;
    }

    public void CloseQuietly()
    {
        Quiet = true;
        Close();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Windows 10 2004+ / 11: a dark title bar to match the editor (ignored where unsupported).</summary>
    public static void DarkTitleBar(Window w)
    {
        try
        {
            int on = 1;
            var h = new WindowInteropHelper(w).Handle;
            if (DwmSetWindowAttribute(h, 20, ref on, sizeof(int)) != 0) DwmSetWindowAttribute(h, 19, ref on, sizeof(int));
        }
        catch { /* older Windows: light title bar, still works */ }
    }
}
