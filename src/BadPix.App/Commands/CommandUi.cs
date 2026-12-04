using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace BadPix.App.Commands;

/// <summary>A menu described by command ids: "-" is a separator, a <see cref="MenuSpec"/> is a submenu.</summary>
public sealed record MenuSpec(string Header, params object[] Items);

/// <summary>Builds menus, toolbars and the command palette from the <see cref="CommandRegistry"/>.</summary>
public static class CommandUi
{
    public static FontFamily IconFont => (FontFamily)Application.Current.FindResource("IconFont");

    /// <summary>Fills a menu bar. Enabled/ticked states are refreshed every time a menu opens.</summary>
    public static void BuildMenu(Menu menu, CommandRegistry registry, IEnumerable<MenuSpec> specs)
    {
        menu.Items.Clear();
        foreach (var spec in specs) menu.Items.Add(BuildItem(registry, spec));
    }

    private static MenuItem BuildItem(CommandRegistry registry, MenuSpec spec)
    {
        var item = new MenuItem { Header = spec.Header };
        foreach (var entry in spec.Items)
        {
            switch (entry)
            {
                case "-": item.Items.Add(new Separator()); break;
                case MenuSpec sub: item.Items.Add(BuildItem(registry, sub)); break;
                case string id:
                {
                    var c = registry[id];
                    var mi = new MenuItem { Header = c.Title, InputGestureText = c.GestureText, Tag = c, ToolTip = c.Description };
                    if (c.IsChecked == null && Icons.IconLibrary.Has(c.IconId)) mi.Icon = new Icons.Icon(c.IconId, 16);   // ticks use that spot
                    mi.Click += (_, _) => registry.Run(c.Id);
                    item.Items.Add(mi);
                    break;
                }
            }
        }
        item.SubmenuOpened += (_, e) =>
        {
            if (e.OriginalSource != item) return;
            foreach (var mi in item.Items.OfType<MenuItem>())
            {
                if (mi.Tag is not AppCommand c) continue;
                mi.IsEnabled = c.Enabled;
                mi.InputGestureText = c.GestureText;
                if (c.IsChecked != null) { mi.IsCheckable = true; mi.IsChecked = c.IsChecked(); }
            }
        };
        return item;
    }

    /// <summary>An icon button for a command, with its title and shortcut as tooltip; greys out when it can't run.</summary>
    public static Button ToolbarButton(CommandRegistry registry, string id)
    {
        var c = registry[id];
        var b = new Button
        {
            Content = new Icons.Icon(c.IconId, 18),
            ToolTip = c.GestureText.Length > 0 ? $"{c.Title} ({c.GestureText})" : c.Title,
            Width = 34, Height = 30, Margin = new Thickness(1, 0, 1, 0), Focusable = false, Tag = c,
        };
        b.Click += (_, _) => registry.Run(c.Id);
        return b;
    }

    /// <summary>Re-checks which toolbar buttons can run (cheap; called when the document changes).</summary>
    public static void RefreshToolbar(Panel toolbar)
    {
        foreach (var b in toolbar.Children.OfType<Button>())
            if (b.Tag is AppCommand c) b.IsEnabled = c.Enabled;
    }

    public static FrameworkElement ToolbarSeparator() =>
        new Border { Width = 1, Height = 20, Margin = new Thickness(6, 0, 6, 0), Background = (Brush)Application.Current.FindResource("BorderBrush") };
}

/// <summary>Searchable list of every command (Ctrl+Shift+P): type a few letters, Enter runs it.</summary>
public sealed class CommandPalette : Window
{
    private readonly ListBox _list = new() { Height = 360, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBox _box = new() { Padding = new Thickness(8, 6, 8, 6), FontSize = 14 };
    private readonly List<AppCommand> _all;
    public AppCommand? Chosen { get; private set; }

    public CommandPalette(Window owner, IEnumerable<AppCommand> commands)
    {
        Owner = owner;
        Title = "Command palette";
        Width = 600;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = owner.Left + (owner.ActualWidth - 600) / 2;
        Top = owner.Top + 80;
        SetResourceReference(BackgroundProperty, "Bg1");
        SetResourceReference(ForegroundProperty, "Text");
        SourceInitialized += (_, _) => Docking.PanelWindow.DarkTitleBar(this);
        _all = commands.ToList();
        var sp = new StackPanel { Margin = new Thickness(12) };
        sp.Children.Add(_box);
        sp.Children.Add(_list);
        Content = sp;
        _box.TextChanged += (_, _) => Filter(_box.Text);
        _box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Down) { Move(+1); e.Handled = true; }
            else if (e.Key == Key.Up) { Move(-1); e.Handled = true; }
            else if (e.Key == Key.Enter) { Choose(); e.Handled = true; }
            else if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        };
        _list.MouseDoubleClick += (_, _) => Choose();
        Deactivated += (_, _) => { if (IsVisible && Chosen == null) Close(); };
        Filter("");
        Loaded += (_, _) => _box.Focus();
    }

    private void Move(int d)
    {
        if (_list.Items.Count == 0) return;
        _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + d, 0, _list.Items.Count - 1);
        _list.ScrollIntoView(_list.SelectedItem);
    }

    /// <summary>Every word typed must appear in the title or category (any order, any case).</summary>
    private void Filter(string text)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        _list.Items.Clear();
        foreach (var c in _all.Where(c => words.All(w => $"{c.Category} {c.Title}".Contains(w, StringComparison.OrdinalIgnoreCase))))
        {
            var row = new DockPanel { Tag = c };
            var key = new TextBlock { Text = c.GestureText, Opacity = 0.6, Margin = new Thickness(12, 0, 0, 0) };
            DockPanel.SetDock(key, Dock.Right);
            row.Children.Add(key);
            row.Children.Add(new TextBlock { Text = $"{c.Category}: {c.Title}", Opacity = c.Enabled ? 1 : 0.4 });
            _list.Items.Add(new ListBoxItem { Content = row, Tag = c, IsEnabled = c.Enabled });
        }
        _list.SelectedIndex = _list.Items.Cast<ListBoxItem>().ToList().FindIndex(i => i.IsEnabled);
    }

    private void Choose()
    {
        if (_list.SelectedItem is not ListBoxItem { Tag: AppCommand c } || !c.Enabled) return;
        Chosen = c;
        Close();
    }
}
