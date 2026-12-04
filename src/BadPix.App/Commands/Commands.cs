// Adapted from BadCUT (github.com/badsadcode/BadCUT, src/BadCut.App/Services/CommandRegistry.cs @ 0f7e5bb), Bad Ideas Works.
using System.IO;
using System.Text.Json;
using System.Windows.Input;

namespace BadPix.App.Commands;

/// <summary>
/// One action of the app, defined once. Menus, the toolbar, the command palette, keyboard shortcuts and the shortcut
/// list are all generated from these, so they can't drift apart, and a new interface is mostly a new arrangement.
/// </summary>
public sealed class AppCommand
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Category { get; init; }
    public required Action Execute { get; init; }
    /// <summary>When false the command is greyed out in menus and its shortcut lets the key do something else.</summary>
    public Func<bool>? CanExecute { get; init; }
    /// <summary>For on/off commands (shown with a tick in menus).</summary>
    public Func<bool>? IsChecked { get; init; }
    /// <summary>
    /// Its icon in our set (Icons/*.svg). Icons are named after the commands they show, so this is only set when they
    /// differ; see <see cref="IconId"/>.
    /// </summary>
    public string? Icon { get; init; }
    public string IconId => Icon ?? Id;
    /// <summary>Longer explanation (tooltips, command palette).</summary>
    public string? Description { get; init; }
    public Shortcut? Gesture { get; set; }
    /// <summary>The shortcut BadPIX comes with (for "reset", and so the overrides file only holds real changes).</summary>
    public Shortcut? DefaultGesture { get; init; }
    /// <summary>Extra built-in keys for the same command (not shown in menus, not overridable), e.g. Ctrl+Y for redo.</summary>
    public List<Shortcut> AliasGestures { get; } = [];
    public string GestureText => Gesture?.ToString() ?? "";
    public bool Enabled => CanExecute?.Invoke() ?? true;
}

/// <summary>A key + modifiers. Unlike WPF's KeyGesture it allows plain letter keys (B for brush, M for marquee…).</summary>
public sealed record Shortcut(Key Key, ModifierKeys Modifiers)
{
    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        parts.Add(Key switch
        {
            Key.OemPlus => "+", Key.OemMinus => "-", Key.OemOpenBrackets => "[", Key.OemCloseBrackets => "]",
            Key.OemComma => ",", Key.OemPeriod => ".", Key.Back => "Backspace", Key.Delete => "Del", Key.Return => "Enter",
            Key.Escape => "Esc", Key.Left => "←", Key.Right => "→", Key.Up => "↑", Key.Down => "↓",
            >= Key.D0 and <= Key.D9 => Key.ToString()[1..],
            _ => Key.ToString(),
        });
        return string.Join("+", parts);
    }
}

/// <summary>
/// Every action lives here once. Shortcuts can be changed in %APPDATA%\BadPIX\keybindings.json
/// ({ "tool.brush": "B", "file.export": "Ctrl+Shift+E" }); "Help › Customise shortcuts" writes the full list there.
/// Several commands may share a key with different conditions (Enter closes a polygon, applies a transform or a crop):
/// the first one that can run right now gets it.
/// </summary>
public sealed class CommandRegistry
{
    private readonly List<AppCommand> _commands = [];
    private readonly Dictionary<string, AppCommand> _byId = [];

    public IReadOnlyList<AppCommand> All => _commands;

    public AppCommand Add(string id, string title, string category, string? gesture, Action execute,
        Func<bool>? canExecute = null, string? icon = null, Func<bool>? isChecked = null, string? description = null)
    {
        if (_byId.ContainsKey(id)) throw new InvalidOperationException($"Command '{id}' is defined twice.");
        var c = new AppCommand
        {
            Id = id, Title = title, Category = category, Execute = execute, CanExecute = canExecute, Icon = icon,
            IsChecked = isChecked, Description = description, Gesture = Parse(gesture), DefaultGesture = Parse(gesture),
        };
        _commands.Add(c);
        _byId[id] = c;
        return c;
    }

    public AppCommand this[string id] => _byId.TryGetValue(id, out var c) ? c : throw new KeyNotFoundException($"No command '{id}'.");
    public bool Contains(string id) => _byId.ContainsKey(id);

    public bool Run(string id)
    {
        if (!_byId.TryGetValue(id, out var c) || !c.Enabled) return false;
        c.Execute();
        return true;
    }

    /// <summary>The command a key press should run (the first that matches and can run now), or null.</summary>
    public AppCommand? Match(Key key, ModifierKeys mods)
    {
        foreach (var c in _commands)
            if (c.Gesture is { } g && g.Key == key && g.Modifiers == mods && c.Enabled) return c;
        foreach (var c in _commands)
            if (c.AliasGestures.Any(g => g.Key == key && g.Modifiers == mods) && c.Enabled) return c;
        return null;
    }

    /// <summary>Shortcuts that are claimed by more than one command with no condition to tell them apart.</summary>
    public IEnumerable<(Shortcut Key, string[] Ids)> Clashes() =>
        _commands.Where(c => c.Gesture != null && c.CanExecute == null)
            .GroupBy(c => c.Gesture!).Where(g => g.Count() > 1).Select(g => (g.Key, g.Select(c => c.Id).ToArray()));

    public static string SettingsFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BadPIX");
    public static string KeybindingsPath => Path.Combine(SettingsFolder, "keybindings.json");

    /// <summary>Applies the user's shortcut changes. Returns what couldn't be understood (shown, never fatal).</summary>
    public List<string> LoadOverrides(string? path = null)
    {
        path ??= KeybindingsPath;
        var problems = new List<string>();
        if (!File.Exists(path)) return problems;
        try
        {
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? [];
            foreach (var (id, g) in map)
            {
                if (!_byId.TryGetValue(id, out var c)) { problems.Add($"unknown command '{id}'"); continue; }
                var gesture = Parse(g);
                if (gesture == null && !string.IsNullOrWhiteSpace(g)) { problems.Add($"can't read the shortcut '{g}' for {id}"); continue; }
                c.Gesture = gesture;
            }
        }
        catch (Exception ex) { problems.Add("keybindings.json: " + ex.Message); }
        return problems;
    }

    /// <summary>
    /// Saves only the shortcuts that differ from BadPIX's own (an empty string means "no shortcut"), so new built-in
    /// shortcuts in later versions still arrive for everything you didn't change.
    /// </summary>
    public void SaveOverrides(string? path = null)
    {
        path ??= KeybindingsPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var map = _commands.Where(c => c.Gesture != c.DefaultGesture).ToDictionary(c => c.Id, c => c.Gesture?.ToString() ?? "");
        File.WriteAllText(path, JsonSerializer.Serialize(map, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    /// <summary>Every shortcut back to BadPIX's own.</summary>
    public void ResetShortcuts()
    {
        foreach (var c in _commands) c.Gesture = c.DefaultGesture;
    }

    /// <summary>Writes every command and its current shortcut, ready to edit.</summary>
    public void WriteKeybindings(string? path = null)
    {
        path ??= KeybindingsPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var map = _commands.Where(c => c.Gesture != null || c.Category != "Canvas").ToDictionary(c => c.Id, c => c.Gesture?.ToString() ?? "");
        File.WriteAllText(path, JsonSerializer.Serialize(map, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    public static Shortcut? Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        try
        {
            var parts = s.Split('+', StringSplitOptions.TrimEntries);
            string keyText = parts[^1].Length == 0 ? "OemPlus" : parts[^1];   // "Ctrl++": the plus key itself
            var mods = ModifierKeys.None;
            foreach (var m in parts[..^1])
                mods |= m.ToLowerInvariant() switch { "ctrl" => ModifierKeys.Control, "shift" => ModifierKeys.Shift, "alt" => ModifierKeys.Alt, "" => ModifierKeys.None, _ => throw new FormatException() };
            keyText = keyText switch
            {
                "-" => "OemMinus", "[" => "OemOpenBrackets", "]" => "OemCloseBrackets", "," => "OemComma", "." => "OemPeriod",
                "Del" => "Delete", "Backspace" => "Back", "Esc" => "Escape", "←" => "Left", "→" => "Right", "↑" => "Up", "↓" => "Down",
                _ => keyText,
            };
            var key = (Key)new KeyConverter().ConvertFromInvariantString(keyText)!;
            return new Shortcut(key, mods);
        }
        catch { return null; }
    }
}
