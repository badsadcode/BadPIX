using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace BadPix.App;

/// <summary>
/// The user's preferences, in %APPDATA%\BadPIX\settings.json next to the layout and shortcuts. Unknown or broken
/// values fall back to the defaults: a damaged file never stops BadPIX from starting.
/// </summary>
public sealed class AppSettings
{
    /// <summary>The accent colour as #RRGGBB.</summary>
    public string Accent { get; set; } = Theme.BadPixRed;
    public bool ColorManageDisplay { get; set; } = true;
    public bool PickLayerByClicking { get; set; } = true;
    /// <summary>Minutes between autosaves of unsaved work (crash recovery).</summary>
    public int AutosaveMinutes { get; set; } = 2;
    /// <summary>Undo memory per picture, in megabytes (oldest steps are forgotten beyond it).</summary>
    public int UndoMegabytes { get; set; } = 1024;
    /// <summary>Colour profile of new pictures: "srgb", "displayP3" or "adobeRgb".</summary>
    public string NewPictureProfile { get; set; } = "srgb";
    /// <summary>Opening a picture in another colour space: "keep" its own (default) or "convert" to the new-picture profile.</summary>
    public string OpenedProfile { get; set; } = "keep";
    /// <summary>Pen input: "ink" (Windows Ink) or "wintab".</summary>
    public string PenInput { get; set; } = "ink";
    /// <summary>How hard you need to press: "soft", "normal" or "firm".</summary>
    public string PressureResponse { get; set; } = "normal";

    public static readonly (string Id, string Name)[] ProfileChoices = [("srgb", "sRGB"), ("displayP3", "Display P3"), ("adobeRgb", "Adobe RGB (1998)")];

    public static BadPix.Core.ColorProfile ProfileFor(string id) => id switch
    {
        "displayP3" => BadPix.Core.ColorProfile.DisplayP3,
        "adobeRgb" => BadPix.Core.ColorProfile.AdobeRgb,
        _ => BadPix.Core.ColorProfile.Srgb,
    };

    /// <summary>The pressure curve exponent for <see cref="PressureResponse"/>.</summary>
    public float PressureGamma => PressureResponse switch { "soft" => 0.6f, "firm" => 1.6f, _ => 1f };

    public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BadPIX", "settings.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// The accent colour, changeable while BadPIX runs. The theme's Accent, AccentHover and AccentDim brushes are replaced
/// at the top of the application's resources (everything refers to them as DynamicResource); the two shades are made
/// from the accent, so any colour gets matching ones.
/// </summary>
public static class Theme
{
    public const string BadPixRed = "#E8343A";

    /// <summary>Ready-made accents (BadCUT's purple among them).</summary>
    public static readonly (string Name, string Hex)[] Presets =
    [
        ("BadPIX red", BadPixRed), ("BadCUT purple", "#8B6CFF"), ("Ocean blue", "#3D8BFF"), ("Mint", "#2FBF8F"),
        ("Sunset orange", "#FF8A3D"), ("Bubblegum pink", "#FF5FA2"), ("Lemon", "#E2C12F"),
    ];

    public static event Action? AccentChanged;
    public static Color Accent { get; private set; } = (Color)ColorConverter.ConvertFromString(BadPixRed);

    public static bool TryParse(string? hex, out Color c)
    {
        c = default;
        if (hex == null) return false;
        hex = hex.Trim();
        if (!hex.StartsWith('#')) hex = "#" + hex;
        if (hex.Length != 7) return false;
        try { c = (Color)ColorConverter.ConvertFromString(hex); return true; }
        catch (FormatException) { return false; }
    }

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    public static void Apply(Color accent)
    {
        var res = Application.Current.Resources;
        var bg = (Color)res["C.Bg0"];
        res["Accent"] = Frozen(accent);
        res["AccentHover"] = Frozen(Mix(accent, Colors.White, 0.3));
        res["AccentDim"] = Frozen(Mix(bg, accent, 0.33));
        Accent = accent;
        AccentChanged?.Invoke();
    }

    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
