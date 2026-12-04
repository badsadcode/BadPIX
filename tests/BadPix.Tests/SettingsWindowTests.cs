using System.Runtime.ExceptionServices;
using System.Windows.Input;
using BadPix.App;
using BadPix.App.Commands;

namespace BadPix.Tests;

/// <summary>The Settings window, built without showing it (WPF needs its own STA thread).</summary>
public class SettingsWindowTests
{
    private static void OnSta(Action body)
    {
        ExceptionDispatchInfo? error = null;
        var t = new Thread(() => { try { body(); } catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        error?.Throw();
    }

    private static CommandRegistry Commands()
    {
        var r = new CommandRegistry();
        r.Add("tool.brush", "Brush", "Tools", "B", () => { });
        r.Add("file.save", "Save", "File", "Ctrl+S", () => { });
        r.Add("view.zoomIn", "Zoom in", "View", "Ctrl+Plus", () => { });
        return r;
    }

    [Fact]
    public void Every_section_has_rows_and_search_finds_settings_across_sections() => OnSta(() =>
    {
        var w = new SettingsWindow(null, new AppSettings(), Commands(), _ => { });
        foreach (var s in new[] { "General", "User interface", "Colour", "Tools", "Pen", "Shortcuts" })
        {
            w.ShowPage(s);
            Assert.True(w.ShownRows > 0, $"{s} is empty");
        }
        w.ShowPage("Shortcuts");
        Assert.Equal(4, w.ShownRows);                                   // three commands and "reset all"

        Assert.Equal(["Pen"], w.Search("pressure"));
        Assert.Equal(["General"], w.Search("undo"));
        Assert.Contains("Shortcuts", w.Search("save"));                 // the Save command's shortcut
        Assert.Contains("Colour", w.Search("profile"));
        Assert.Empty(w.Search("banana"));
        Assert.Single(w.Search("zoom in"));                    // every word must match
        w.Close();
    });

    [Fact]
    public void Pressure_response_reaches_the_brush_curve()
    {
        var s = new AppSettings();
        Assert.Equal(1f, s.PressureGamma);
        s.PressureResponse = "soft";
        Assert.True(s.PressureGamma < 1);
        s.PressureResponse = "firm";
        Assert.True(s.PressureGamma > 1);
        Assert.Same(BadPix.Core.ColorProfile.DisplayP3, AppSettings.ProfileFor("displayP3"));
        Assert.Same(BadPix.Core.ColorProfile.Srgb, AppSettings.ProfileFor("nonsense"));
    }
}
