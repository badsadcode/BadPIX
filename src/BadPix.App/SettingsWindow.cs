using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BadPix.App.Commands;

namespace BadPix.App;

/// <summary>
/// Edit › Settings (Ctrl+,): sections on the left, a search box over all of them, the chosen page on the right.
/// Every change applies at once and is saved; there's no OK/Cancel to forget. Only real settings live here.
/// </summary>
public sealed class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly CommandRegistry _commands;
    private readonly Action<string> _runCommand;
    private readonly ListBox _sections = new() { Width = 170, BorderThickness = new Thickness(0) };
    private readonly TextBox _search = new() { Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(6, 4, 6, 4) };
    private readonly TextBlock _pageTitle = new() { FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) };
    private readonly StackPanel _page = new();
    private readonly List<(string Section, string Text, FrameworkElement Row)> _rows = [];
    private static readonly string[] Sections = ["General", "User interface", "Colour", "Tools", "Pen", "Shortcuts"];

    /// <summary>Something changed (already saved): the main window applies it.</summary>
    public event Action? Changed;

    public SettingsWindow(Window? owner, AppSettings settings, CommandRegistry commands, Action<string> runCommand)
    {
        _settings = settings;
        _commands = commands;
        _runCommand = runCommand;
        if (owner != null) Owner = owner;
        Title = "Settings";
        Width = 820;
        Height = 620;
        MinWidth = 640;
        MinHeight = 420;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "Bg1");
        SetResourceReference(ForegroundProperty, "Text");
        SourceInitialized += (_, _) => Docking.PanelWindow.DarkTitleBar(this);

        BuildRows();

        // Left: search and sections.
        var left = new DockPanel { Margin = new Thickness(10, 12, 0, 12) };
        var searchBox = new Grid();
        searchBox.Children.Add(_search);
        var hint = new TextBlock { Text = "Search settings", IsHitTestVisible = false, Margin = new Thickness(9, 5, 0, 0), FontSize = 12 };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        searchBox.Children.Add(hint);
        DockPanel.SetDock(searchBox, Dock.Top);
        left.Children.Add(searchBox);
        left.Children.Add(_sections);
        _sections.SetResourceReference(BackgroundProperty, "Bg1");
        foreach (var s in Sections) _sections.Items.Add(new ListBoxItem { Content = s, Padding = new Thickness(8, 6, 8, 6) });
        _sections.SelectionChanged += (_, _) => { if (_sections.SelectedIndex >= 0) { _search.Text = ""; ShowSection(Sections[_sections.SelectedIndex]); } };
        _search.TextChanged += (_, _) =>
        {
            hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_search.Text.Trim().Length > 0) { _sections.SelectedIndex = -1; ShowSearch(_search.Text.Trim()); }
            else if (_sections.SelectedIndex < 0) _sections.SelectedIndex = 0;
        };

        // Right: the page, and Close.
        var right = new DockPanel { Margin = new Thickness(18, 12, 18, 12) };
        var close = new Button { Content = "Close", Width = 90, IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Bottom);
        right.Children.Add(close);
        DockPanel.SetDock(_pageTitle, Dock.Top);
        right.Children.Add(_pageTitle);
        var pageFrame = new Border { Padding = new Thickness(18, 14, 18, 14), CornerRadius = new CornerRadius(6), Child = new ScrollViewer { Content = _page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        pageFrame.SetResourceReference(Border.BackgroundProperty, "Bg2");
        right.Children.Add(pageFrame);

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var leftFrame = new Border { Child = left, BorderThickness = new Thickness(0, 0, 1, 0) };
        leftFrame.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        root.Children.Add(leftFrame);
        Grid.SetColumn(right, 1);
        root.Children.Add(right);
        Content = root;
        _sections.SelectedIndex = 0;
        Loaded += (_, _) => _search.Focus();
    }

    // ------------------------------------------------------------------ the settings

    private void BuildRows()
    {
        // General
        Add("General", "Autosave unsaved work every … minutes (crash recovery)",
            Choice("Autosave unsaved work every", [1, 2, 5, 10, 15, 30], _settings.AutosaveMinutes, v => $"{v} min", v => _settings.AutosaveMinutes = v,
                "If BadPIX crashes, it offers this work back next time."));
        Add("General", "Undo memory per picture (history)",
            Choice("Undo memory per picture", [256, 512, 1024, 2048, 4096], _settings.UndoMegabytes, v => v >= 1024 ? $"{v / 1024} GB" : $"{v} MB", v => _settings.UndoMegabytes = v,
                "Beyond this, the oldest steps are forgotten. More memory, more undo."));

        // User interface
        Add("User interface", "Accent colour theme highlight", AccentRow());
        Add("User interface", "Panel layout reset", ButtonRow("Panel layout", "Reset layout", "Puts every panel back where it started.", () => _runCommand("window.resetLayout")));

        // Colour
        Add("Colour", "Colour-correct the screen monitor profile display",
            Check("Colour-correct the screen for each monitor's colour profile", _settings.ColorManageDisplay, v => _settings.ColorManageDisplay = v));
        Add("Colour", "Colour profile for new pictures sRGB Display P3 Adobe RGB",
            Choice("Colour profile for new pictures", AppSettings.ProfileChoices.Select(p => p.Id).ToArray(), _settings.NewPictureProfile,
                id => AppSettings.ProfileChoices.First(p => p.Id == id).Name, v => _settings.NewPictureProfile = v, null));
        Add("Colour", "Opening a picture in another colour space keep convert",
            Choice("Opening a picture in another colour space", ["keep", "convert"], _settings.OpenedProfile,
                v => v == "keep" ? "Keep its own (no colours lost)" : "Convert to the new-picture profile", v => _settings.OpenedProfile = v,
                "Converting happens as an undoable step, so Ctrl+Z gets the original back."));

        // Tools
        Add("Tools", "Move tool pick layer by clicking",
            Check("Move tool: clicking picks the layer under the pointer", _settings.PickLayerByClicking, v => _settings.PickLayerByClicking = v));

        // Pen
        Add("Pen", "Pen input Windows Ink WinTab tablet driver",
            Choice("Pen input", ["ink", "wintab"], _settings.PenInput, v => v == "ink" ? "Windows Ink" : "WinTab (experimental)", v => _settings.PenInput = v,
                "Windows Ink works with most pens. WinTab is for tablets whose driver only speaks WinTab."));
        Add("Pen", "Pressure response soft normal firm pen",
            Choice("Pressure response", ["soft", "normal", "firm"], _settings.PressureResponse,
                v => v switch { "soft" => "Soft: a light touch gives more", "firm" => "Firm: press harder for full size", _ => "Normal" },
                v => _settings.PressureResponse = v, null));

        // Shortcuts
        foreach (var c in _commands.All.Where(c => c.Category != "Canvas").OrderBy(c => c.Category).ThenBy(c => c.Title))
            Add("Shortcuts", $"{c.Title} {c.Category} {c.GestureText} shortcut key", ShortcutRow(c));
        Add("Shortcuts", "Reset all shortcuts", ButtonRow("All shortcuts", "Reset to BadPIX's own", "Undoes every change you made to shortcuts.", () =>
        {
            _commands.ResetShortcuts();
            _commands.SaveOverrides();
            Rebuild();
        }));
    }

    private void Add(string section, string text, FrameworkElement row) => _rows.Add((section, text + " " + section, row));

    private void Rebuild()
    {
        _rows.Clear();
        BuildRows();
        if (_search.Text.Trim().Length > 0) ShowSearch(_search.Text.Trim());
        else ShowSection(Sections[Math.Max(0, _sections.SelectedIndex)]);
        Changed?.Invoke();
    }

    private void ShowSection(string section)
    {
        _pageTitle.Text = section;
        _page.Children.Clear();
        if (section == "Shortcuts")
            _page.Children.Add(Note("Click a shortcut, then press the new keys. Backspace removes it, Esc keeps it as it was. Changes are saved at once."));
        foreach (var r in _rows.Where(r => r.Section == section)) _page.Children.Add(r.Row);
    }

    private void ShowSearch(string text)
    {
        _pageTitle.Text = $"Search: {text}";
        _page.Children.Clear();
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string? last = null;
        foreach (var r in _rows.Where(r => words.All(w => r.Text.Contains(w, StringComparison.OrdinalIgnoreCase))))
        {
            if (r.Section != last)
            {
                var head = new TextBlock { Text = r.Section, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, last == null ? 0 : 14, 0, 4) };
                head.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
                _page.Children.Add(head);
                last = r.Section;
            }
            _page.Children.Add(r.Row);
        }
        if (last == null) _page.Children.Add(Note("Nothing matches."));
    }

    /// <summary>Types into the search box (also for tests). Returns the titles of the sections whose rows show.</summary>
    public IReadOnlyList<string> Search(string text)
    {
        _search.Text = text;
        return _page.Children.OfType<TextBlock>().Where(t => t.FontWeight == FontWeights.SemiBold).Select(t => t.Text).ToList();
    }

    /// <summary>How many rows the page shows now (notes not counted).</summary>
    public int ShownRows => _page.Children.OfType<FrameworkElement>().Count(e => _rows.Any(r => r.Row == e));

    /// <summary>Picks a section by name, as clicking it in the list does.</summary>
    public void ShowPage(string section) => _sections.SelectedIndex = Array.IndexOf(Sections, section);

    private void Save()
    {
        _settings.Save();
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ row builders

    private FrameworkElement Choice<T>(string label, T[] values, T current, Func<T, string> name, Action<T> set, string? note)
    {
        var combo = new ComboBox { Width = 260, Focusable = false, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var v in values) combo.Items.Add(new ComboBoxItem { Content = name(v), Tag = v });
        combo.SelectedIndex = Math.Max(0, Array.IndexOf(values, current));
        combo.SelectionChanged += (_, _) => { if (combo.SelectedItem is ComboBoxItem { Tag: T v }) { set(v); Save(); } };
        return Labelled(label, combo, note);
    }

    private FrameworkElement Check(string text, bool value, Action<bool> set)
    {
        var c = new CheckBox { Content = text, IsChecked = value, Margin = new Thickness(0, 4, 0, 8), Focusable = false };
        c.Click += (_, _) => { set(c.IsChecked == true); Save(); };
        return c;
    }

    private FrameworkElement ButtonRow(string label, string button, string note, Action click)
    {
        var b = new Button { Content = button, Padding = new Thickness(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Left, Focusable = false };
        b.Click += (_, _) => click();
        return Labelled(label, b, note);
    }

    private FrameworkElement Labelled(string label, FrameworkElement control, string? note)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 12, 0) };
        l.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        grid.Children.Add(l);
        var right = new StackPanel();
        right.Children.Add(control);
        if (note != null) right.Children.Add(Note(note));
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }

    private static TextBlock Note(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 6) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        return t;
    }

    private FrameworkElement AccentRow()
    {
        var swatches = new WrapPanel();
        var hex = new TextBox { Width = 90, Margin = new Thickness(0, 6, 8, 0), Text = _settings.Accent, FontFamily = new FontFamily("Consolas") };
        void Paint()
        {
            swatches.Children.Clear();
            Theme.TryParse(_settings.Accent, out var current);
            foreach (var (name, h) in Theme.Presets)
            {
                Theme.TryParse(h, out var c);
                var b = new Button
                {
                    Width = 40, Height = 30, Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(0), ToolTip = name, Focusable = false,
                    Content = new Border { Width = 28, Height = 18, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(c) },
                    BorderThickness = new Thickness(2), BorderBrush = c == current ? Brushes.White : Brushes.Transparent,
                };
                b.Click += (_, _) => { hex.Text = h; };
                swatches.Children.Add(b);
            }
        }
        hex.TextChanged += (_, _) =>
        {
            if (!Theme.TryParse(hex.Text, out var c)) return;
            _settings.Accent = Theme.ToHex(c);
            Theme.Apply(c);
            Paint();
            Save();
        };
        Paint();
        var stack = new StackPanel();
        stack.Children.Add(swatches);
        var own = new StackPanel { Orientation = Orientation.Horizontal };
        own.Children.Add(hex);
        own.Children.Add(Note("or your own, like #E8343A"));
        stack.Children.Add(own);
        return Labelled("Accent colour", stack, "Sliders, the active tool, selected layers and tabs.");
    }

    /// <summary>A command and its shortcut; click the shortcut, then press the new keys.</summary>
    private FrameworkElement ShortcutRow(AppCommand c)
    {
        var key = new Button { MinWidth = 130, Padding = new Thickness(10, 3, 10, 3), HorizontalAlignment = HorizontalAlignment.Left, Focusable = true,
            Content = c.GestureText.Length > 0 ? c.GestureText : "—", ToolTip = c.Description };
        key.SetResourceReference(Control.FontFamilyProperty, "MonoFont");
        bool listening = false;
        key.Click += (_, _) => { listening = true; key.Content = "press keys…"; key.Focus(); };
        key.LostKeyboardFocus += (_, _) => { if (listening) { listening = false; key.Content = c.GestureText.Length > 0 ? c.GestureText : "—"; } };
        key.PreviewKeyDown += (_, e) =>
        {
            if (!listening) return;
            e.Handled = true;
            var k = e.Key == Key.System ? e.SystemKey : e.Key;
            if (k is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) return;
            listening = false;
            if (k == Key.Escape) { key.Content = c.GestureText.Length > 0 ? c.GestureText : "—"; return; }
            c.Gesture = k == Key.Back && Keyboard.Modifiers == ModifierKeys.None ? null : new Shortcut(k, Keyboard.Modifiers);
            _commands.SaveOverrides();
            Rebuild();
        };
        string? clash = c.Gesture != null ? _commands.All.Where(o => o != c && o.Gesture == c.Gesture).Select(o => o.Title).FirstOrDefault() : null;
        return Labelled($"{c.Title}   ({c.Category})", key, clash != null ? $"Also used by \"{clash}\": only one of them will work." : null);
    }
}
