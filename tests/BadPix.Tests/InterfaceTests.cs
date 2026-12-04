using System.Windows.Input;
using BadPix.App;
using BadPix.App.Commands;
using BadPix.App.Docking;

namespace BadPix.Tests;

public class InterfaceTests
{
    [Theory]
    [InlineData("Ctrl+Shift+Z")]
    [InlineData("Ctrl++")]
    [InlineData("Ctrl+-")]
    [InlineData("Alt+[")]
    [InlineData("Ctrl+]")]
    [InlineData("Del")]
    [InlineData("Alt+Backspace")]
    [InlineData("Enter")]
    [InlineData("Esc")]
    [InlineData("Shift+←")]
    [InlineData("4")]
    [InlineData("Shift+F6")]
    [InlineData("B")]
    public void Shortcuts_read_back_the_way_they_are_written(string text)
    {
        var s = CommandRegistry.Parse(text);
        Assert.NotNull(s);
        Assert.Equal(s, CommandRegistry.Parse(s!.ToString()));
    }

    [Fact]
    public void The_first_command_that_can_run_gets_a_shared_key()
    {
        var r = new CommandRegistry();
        bool polygon = false, transform = false;
        string? ran = null;
        r.Add("a", "Close polygon", "Canvas", "Enter", () => ran = "a", () => polygon);
        r.Add("b", "Apply transform", "Canvas", "Enter", () => ran = "b", () => transform);
        Assert.Null(r.Match(Key.Enter, ModifierKeys.None));      // neither applies: the key is left alone
        transform = true;
        r.Match(Key.Enter, ModifierKeys.None)!.Execute();
        Assert.Equal("b", ran);
        polygon = true;
        r.Match(Key.Enter, ModifierKeys.None)!.Execute();
        Assert.Equal("a", ran);
        Assert.Empty(r.Clashes());                                 // conditional: not a clash
        r.Add("c", "Something", "X", "Q", () => { });
        r.Add("d", "Something else", "X", "Q", () => { });
        Assert.Single(r.Clashes());
    }

    [Fact]
    public void Shortcut_overrides_come_from_a_file_and_bad_entries_are_reported()
    {
        var r = new CommandRegistry();
        r.Add("tool.brush", "Brush", "Tools", "B", () => { });
        r.Add("file.save", "Save", "File", "Ctrl+S", () => { });
        string path = Path.Combine(Path.GetTempPath(), "badpix-keys-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        try
        {
            r.WriteKeybindings(path);
            Assert.Contains("\"Ctrl+S\"", File.ReadAllText(path));
            File.WriteAllText(path, "{ \"tool.brush\": \"P\", \"file.save\": \"\", \"nope\": \"X\", \"file.save2\": \"Ctrl+Banana\" }");
            var problems = r.LoadOverrides(path);
            Assert.Equal(Key.P, r["tool.brush"].Gesture!.Key);
            Assert.Null(r["file.save"].Gesture);                    // emptied on purpose: no shortcut
            Assert.Equal(2, problems.Count);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Settings_saves_only_changed_shortcuts_and_reset_brings_back_the_defaults()
    {
        CommandRegistry Make()
        {
            var r = new CommandRegistry();
            r.Add("tool.brush", "Brush", "Tools", "B", () => { });
            r.Add("file.save", "Save", "File", "Ctrl+S", () => { });
            r.Add("edit.undo", "Undo", "Edit", "Ctrl+Z", () => { });
            return r;
        }
        string path = Path.Combine(Path.GetTempPath(), "badpix-keys-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        try
        {
            var r = Make();
            r["tool.brush"].Gesture = CommandRegistry.Parse("P");
            r["file.save"].Gesture = null;   // Backspace in Settings: no shortcut
            r.SaveOverrides(path);
            var text = File.ReadAllText(path);
            Assert.DoesNotContain("edit.undo", text);   // untouched: not written, so a later default still arrives

            var again = Make();
            Assert.Empty(again.LoadOverrides(path));
            Assert.Equal(Key.P, again["tool.brush"].Gesture!.Key);
            Assert.Null(again["file.save"].Gesture);
            Assert.Equal(Key.Z, again["edit.undo"].Gesture!.Key);

            again.ResetShortcuts();
            Assert.Equal(Key.B, again["tool.brush"].Gesture!.Key);
            Assert.Equal(Key.S, again["file.save"].Gesture!.Key);
            again.SaveOverrides(path);
            Assert.Equal("{}", File.ReadAllText(path).Trim());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Every_tool_has_a_unique_id_and_families_share_keys_on_purpose()
    {
        Assert.Equal(ToolList.All.Count, ToolList.All.Select(t => t.Id).Distinct().Count());
        Assert.Equal(ToolList.All.Count, ToolList.All.Select(t => t.Tool).Distinct().Count());
        var shared = ToolList.All.Where(t => t.Key != null).GroupBy(t => t.Key).Where(g => g.Count() > 1).Select(g => g.Key).OrderBy(k => k);
        Assert.Equal(["L", "M"], shared);
    }

    [Fact]
    public void Tool_families_share_one_button_in_list_order()
    {
        var slots = ToolList.Slots();
        Assert.Equal(ToolList.All.Count, slots.Sum(s => s.Count));                       // every tool exactly once
        Assert.Equal(["rect", "ellipse"], slots.Single(s => s[0].Id == "rect").Select(t => t.Id));
        Assert.Equal(["lasso", "polygon"], slots.Single(s => s[0].Id == "lasso").Select(t => t.Id));
        Assert.All(slots.Where(s => s.Count == 1), s => Assert.True(s[0].Key == null || ToolList.All.Count(t => t.Key == s[0].Key) == 1));
    }

    private static readonly string[] Panels = ["colour", "layers", "pen"];

    private static (DockZone, bool) Home(string id) => (DockZone.Right, true);

    [Fact]
    public void Layout_moves_panels_between_zones_windows_and_hidden()
    {
        var l = new DockLayout();
        l.Normalize(Panels, Home);
        Assert.Equal(3, l.Right.Count);                            // each in its own group at home
        l.DockWith("pen", "layers");
        Assert.Equal(["layers", "pen"], l.Find("pen")!.Value.Group.Panels);
        l.Dock("colour", DockZone.Bottom);
        Assert.Equal(DockZone.Bottom, l.Find("colour")!.Value.Zone);
        l.Float("layers", 10, 20, 300, 400);
        Assert.True(l.IsFloating("layers"));
        Assert.Null(l.Find("layers"));
        l.Hide("pen");
        Assert.False(l.IsVisible("pen"));
        Assert.Empty(l.Right);                                     // empty groups and zones disappear
        Assert.Equal(Panels.OrderBy(p => p), l.AllPanels().OrderBy(p => p)); // every panel exactly once
    }

    [Fact]
    public void Saved_layouts_survive_json_and_unknown_or_new_panels_are_handled()
    {
        var l = new DockLayout { RightWidth = 333 };
        l.Normalize(Panels, Home);
        l.Float("pen", 1, 2, 3, 4);
        var back = DockLayout.FromJson(l.ToJson())!;
        Assert.Equal(333, back.RightWidth);
        Assert.True(back.IsFloating("pen"));

        // A newer BadPIX has a "history" panel and no longer has "pen"; an old layout names a panel that's gone.
        back.Right[0].Panels.Add("retired-panel");
        back.Normalize(["colour", "layers", "history"], Home);
        Assert.DoesNotContain("retired-panel", back.AllPanels());
        Assert.DoesNotContain("pen", back.AllPanels());
        Assert.Contains("history", back.AllPanels());
        Assert.Null(DockLayout.FromJson("{ not json"));
    }
}
