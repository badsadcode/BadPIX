using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using BadPix.App.Commands;
using BadPix.Canvas;
using BadPix.Core;

namespace BadPix.App;

/// <summary>
/// Every action of BadPIX, registered once. The menus, the command toolbar, the command palette (Ctrl+Shift+P), the
/// keyboard and the shortcut list are all generated from here: to add a feature, add a command; to change the
/// interface, change the lists at the bottom.
/// </summary>
public partial class MainWindow
{
    private Document D => _canvas.Document;

    private void RegisterCommands()
    {
        var c = _commands;
        bool NoTransform() => !_canvas.TransformActive;

        // ---- File
        c.Add("file.new", "New…", "File", "Ctrl+N", CmdNew);
        c.Add("file.open", "Open…", "File", "Ctrl+O", CmdOpen);
        c.Add("file.save", "Save", "File", "Ctrl+S", CmdSave);
        c.Add("file.saveAs", "Save as…", "File", "Ctrl+Shift+S", CmdSaveAs);
        c.Add("file.export", "Export image…", "File", "Ctrl+Shift+E", CmdExport, description: "A flat PNG / JPEG / TIFF / BMP (the project keeps the layers)");
        c.Add("file.exit", "Exit", "File", null, Close);

        // ---- Edit
        c.Add("edit.undo", "Undo", "Edit", "Ctrl+Z", () => _canvas.Undo(), () => D.History.CanUndo);
        c["edit.undo"].AliasGestures.Add(new Shortcut(System.Windows.Input.Key.Z, System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Alt));
        c.Add("edit.redo", "Redo", "Edit", "Ctrl+Shift+Z", () => _canvas.Redo(), () => D.History.CanRedo);
        c["edit.redo"].AliasGestures.Add(new Shortcut(System.Windows.Input.Key.Y, System.Windows.Input.ModifierKeys.Control));
        c.Add("edit.cut", "Cut", "Edit", "Ctrl+X", CmdCut, () => D.Selection != null);
        c.Add("edit.copy", "Copy", "Edit", "Ctrl+C", CmdCopy);
        c.Add("edit.copyMerged", "Copy merged", "Edit", "Ctrl+Shift+C", CmdCopyMerged, description: "Copies what you see, all layers together");
        c.Add("edit.paste", "Paste as new layer", "Edit", "Ctrl+V", CmdPaste);
        c.Add("edit.delete", "Delete selected", "Edit", "Del", CmdDeleteSel, () => D.Selection != null);
        c.Add("edit.fill", "Fill with colour", "Edit", "Alt+Backspace", CmdFill);
        c.Add("app.settings", "Settings…", "Edit", "Ctrl+,", ShowSettings, icon: "ui.settings", description: "Accent colour, screen colour correction and more");
        c.Add("edit.transform", "Free transform", "Edit", "Ctrl+T", CmdTransform, NoTransform,
            description: "Scale, rotate, stretch, perspective: Enter applies, Esc cancels");

        // ---- Image
        c.Add("image.cropToSelection", "Crop to selection", "Image", null, CmdCropToSel, () => D.Selection != null);
        c.Add("image.canvasSize", "Canvas size…", "Image", "Ctrl+Alt+C", CmdCanvasSize);
        c.Add("image.imageSize", "Image size…", "Image", "Ctrl+Alt+I", CmdImageSize);
        c.Add("image.rotateRight", "Rotate canvas 90° right", "Image", null, CmdRotCanvasRight);
        c.Add("image.rotateLeft", "Rotate canvas 90° left", "Image", null, CmdRotCanvasLeft);
        c.Add("image.rotate180", "Rotate canvas 180°", "Image", null, CmdRotCanvas180);
        c.Add("image.flipH", "Flip canvas horizontally", "Image", null, CmdFlipCanvasH);
        c.Add("image.flipV", "Flip canvas vertically", "Image", null, CmdFlipCanvasV);
        foreach (var p in ColorProfile.BuiltIn)
        {
            c.Add("image.convert." + ProfileId(p), "Convert to " + p.Name, "Image", null, () => ConvertProfile(p), isChecked: () => D.Profile.SameAs(p),
                description: "Changes the numbers so the picture looks the same in " + p.Name);
            c.Add("image.assign." + ProfileId(p), "Assign " + p.Name, "Image", null, () => Run(ProfileOps.Assign(D, p), $"The picture is already in {p.Name}."),
                isChecked: () => D.Profile.SameAs(p), description: "Keeps the numbers and says they are " + p.Name + " (the picture looks different)");
        }

        // ---- Select
        c.Add("select.all", "Select all", "Select", "Ctrl+A", CmdSelectAll);
        c.Add("select.none", "Deselect", "Select", "Ctrl+D", CmdDeselect, () => D.Selection != null);
        c.Add("select.invert", "Invert selection", "Select", "Ctrl+Shift+I", CmdSelectInvert);
        c.Add("select.feather", "Feather…", "Select", "Shift+F6", CmdFeather, () => D.Selection != null);
        c.Add("select.grow", "Grow…", "Select", null, CmdGrow, () => D.Selection != null);
        c.Add("select.shrink", "Shrink…", "Select", null, CmdShrink, () => D.Selection != null);
        c.Add("select.toMask", "Mask from selection", "Select", null, LayerAddMask, () => D.Selection != null && D.ActiveLayer.Mask == null);

        // ---- Layer
        c.Add("layer.new", "New layer", "Layer", "Ctrl+Shift+N", () => Run(LayerOps.Add(D)));
        c.Add("layer.newGroup", "New group", "Layer", null, () => Run(LayerOps.AddGroup(D)));
        foreach (var a in Adjustment.Defaults)
            c.Add(AdjustmentCommand(a), a.Title, "Adjustment layer", null, () => AddAdjustmentLayer(a), description: AdjustmentsPanel.Describe(a));
        c.Add("layer.duplicate", "Duplicate layer", "Layer", "Ctrl+J", () => Run(LayerOps.Duplicate(D)));
        c.Add("layer.delete", "Delete layer", "Layer", null, () => Run(LayerOps.Delete(D), "An image always keeps at least one layer."));
        c.Add("layer.group", "Group layer", "Layer", "Ctrl+G", () => Run(LayerOps.GroupActive(D), $"Groups can be nested up to {Document.MaxDepth} deep."));
        c.Add("layer.ungroup", "Ungroup", "Layer", "Ctrl+Shift+G", () => Run(LayerOps.Ungroup(D)), () => D.ActiveLayer.IsGroup);
        c.Add("layer.addMask", "Add mask", "Layer", null, LayerAddMask, () => D.ActiveLayer.Mask == null);
        c.Add("layer.toggleMask", "Mask on / off", "Layer", null, () => Run(LayerOps.ToggleMaskEnabled(D)), () => D.ActiveLayer.Mask != null);
        c.Add("layer.applyMask", "Apply mask", "Layer", null, () => Run(LayerOps.ApplyMask(D)), () => D.ActiveLayer.Mask != null && D.ActiveLayer.HasPixels);
        c.Add("layer.deleteMask", "Delete mask", "Layer", null, () => Run(LayerOps.DeleteMask(D)), () => D.ActiveLayer.Mask != null);
        c.Add("layer.mergeDown", "Merge down", "Layer", "Ctrl+E", LayerMergeDown);
        c.Add("layer.flatten", "Flatten image", "Layer", null, () => Run(LayerOps.Flatten(D, _canvas.ReadComposite16())));
        c.Add("layer.moveUp", "Move layer up", "Layer", "Ctrl+]", () => Run(LayerOps.Move(D, +1)));
        c.Add("layer.moveDown", "Move layer down", "Layer", "Ctrl+[", () => Run(LayerOps.Move(D, -1)));
        c.Add("layer.selectAbove", "Select layer above", "Layer", "Alt+]", () => _canvas.SelectRelative(+1));
        c.Add("layer.selectBelow", "Select layer below", "Layer", "Alt+[", () => _canvas.SelectRelative(-1));

        // ---- View
        c.Add("view.fit", "Fit on screen", "View", "Ctrl+0", () => _canvas.Fit());
        c.Add("view.actual", "Actual pixels (100 %)", "View", "Ctrl+1", () => _canvas.ActualPixels());
        c.Add("view.zoomIn", "Zoom in", "View", "Ctrl++", () => _canvas.ZoomBy(1.25));
        c.Add("view.zoomOut", "Zoom out", "View", "Ctrl+-", () => _canvas.ZoomBy(0.8));
        c.Add("view.rotateLeft", "Rotate view left 15°", "View", "4", () => _canvas.RotateBy(-15));
        c.Add("view.rotateRight", "Rotate view right 15°", "View", "6", () => _canvas.RotateBy(15));
        c.Add("view.resetRotation", "Reset view rotation", "View", "5", () => _canvas.ResetRotation(), icon: "ui.reset");
        c.Add("view.mirror", "Mirror view", "View", "Shift+M", () => _canvas.ToggleMirror(), isChecked: () => _canvas.View.Mirror);
        c.Add("view.colorManage", "Colour-correct the screen", "View", null, () =>
            {
                _canvas.ColorManageDisplay = _settings.ColorManageDisplay = !_canvas.ColorManageDisplay;
                _settings.Save();
            },
            isChecked: () => _canvas.ColorManageDisplay, description: "Converts the picture's colours to this monitor's colour profile (switch off to compare)");

        // ---- Window (panels and layout)
        foreach (var p in _dock.Panels)
        {
            string id = p.Id;
            c.Add($"window.{id}", p.Title, "Window", null, () => _dock.Toggle(id), isChecked: () => _dock.Layout.IsVisible(id));
        }
        c.Add("file.close", "Close picture", "File", "Ctrl+W", () => CloseDocument(_current), description: "Closes this tab (asks about unsaved changes)");
        c.Add("window.nextDoc", "Next picture", "Window", "Ctrl+Tab", () => CmdNextDocument(+1));
        c.Add("window.prevDoc", "Previous picture", "Window", "Ctrl+Shift+Tab", () => CmdNextDocument(-1));
        c.Add("window.resetLayout", "Reset layout", "Window", null, () => _dock.Reset(DefaultLayout()), description: "Puts every panel back where it started");
        c.Add("window.palette", "Command palette…", "Window", "Ctrl+Shift+P", ShowPalette);

        // ---- Pen
        c.Add("pen.ink", "Windows Ink", "Pen", null, () => { _host.UseWinTab(false); SavePenInput(); }, isChecked: () => _host.PenBackend == InputBackend.WindowsInk);
        c.Add("pen.wintab", "WinTab (experimental)", "Pen", null, UseWinTab, isChecked: () => _host.PenBackend == InputBackend.WinTab);

        // ---- Help
        c.Add("help.shortcuts", "Keyboard shortcuts", "Help", "F1", ShowShortcuts);
        c.Add("help.customise", "Customise shortcuts…", "Help", null, CustomiseShortcuts, description: "Opens keybindings.json; change keys, save, then Help › Reload shortcuts");
        c.Add("help.reload", "Reload shortcuts", "Help", null, ReloadShortcuts);
        c.Add("help.about", "About BadPIX", "Help", null, ShowAbout);

        // ---- Tools (from ToolList): one key per tool, or per family of tools sharing a key (pressing it again cycles)
        foreach (var family in ToolList.All.Where(t => t.Key != null).GroupBy(t => t.Key!))
        {
            if (family.Count() == 1) { var t = family.First(); c.Add($"tool.{t.Id}", t.Name, "Tools", t.Key, () => SetTool(t.Tool)); }
            else
            {
                string k = family.Key;
                c.Add($"tool.cycle{k}", string.Join(" / ", family.Select(t => t.Name)), "Tools", k, () => CycleTools(k));
                foreach (var t in family) c.Add($"tool.{t.Id}", t.Name, "Tools", null, () => SetTool(t.Tool));
            }
        }
        foreach (var t in ToolList.All.Where(t => t.Key == null)) c.Add($"tool.{t.Id}", t.Name, "Tools", null, () => SetTool(t.Tool));

        // ---- Brush
        c.Add("brush.smaller", "Brush smaller", "Brush", "[", () => Option(b => b with { Size = Math.Max(SizeMin, MathF.Round(b.Size / 1.15f, 1)) }));
        c.Add("brush.bigger", "Brush bigger", "Brush", "]", () => Option(b => b with { Size = Math.Min(SizeMax, MathF.Round(b.Size * 1.15f + 0.5f, 1)) }));
        c.Add("brush.softer", "Brush softer", "Brush", "Shift+[", () => Option(b => b with { Hardness = Math.Max(0, b.Hardness - 0.1f) }));
        c.Add("brush.harder", "Brush harder", "Brush", "Shift+]", () => Option(b => b with { Hardness = Math.Min(1, b.Hardness + 0.1f) }));

        // ---- Canvas: keys that mean something only in a situation (registered before anything else on the same key)
        c.Add("canvas.finishPolygon", "Close the polygon selection", "Canvas", "Enter", () => _canvas.FinishPolygon(), () => _canvas.PolygonInProgress);
        c.Add("canvas.applyTransform", "Apply the transform", "Canvas", "Enter", () => _canvas.ApplyTransform(), () => _canvas.TransformActive);
        c.Add("canvas.applyCrop", "Apply the crop", "Canvas", "Enter", () => _canvas.ApplyCrop(), () => _canvas.CropPending);
        c.Add("canvas.undoPoint", "Take back the last polygon point", "Canvas", "Backspace", () => _canvas.UndoPolygonPoint(), () => _canvas.PolygonInProgress);
        c.Add("canvas.cancel", "Cancel (stroke, selection shape, transform, crop)", "Canvas", "Esc", () =>
        {
            _canvas.CancelStroke(); _canvas.CancelSelectionDrag(); _canvas.CancelTransform(); _canvas.CancelCrop();
        });
        bool Moving() => _canvas.Tool == CanvasTool.Move;
        c.Add("canvas.nudgeLeft", "Nudge left", "Canvas", "Left", () => _canvas.Nudge(-1, 0), Moving);
        c.Add("canvas.nudgeRight", "Nudge right", "Canvas", "Right", () => _canvas.Nudge(1, 0), Moving);
        c.Add("canvas.nudgeUp", "Nudge up", "Canvas", "Up", () => _canvas.Nudge(0, -1), Moving);
        c.Add("canvas.nudgeDown", "Nudge down", "Canvas", "Down", () => _canvas.Nudge(0, 1), Moving);
        c.Add("canvas.nudgeLeft10", "Nudge left 10 px", "Canvas", "Shift+Left", () => _canvas.Nudge(-10, 0), Moving);
        c.Add("canvas.nudgeRight10", "Nudge right 10 px", "Canvas", "Shift+Right", () => _canvas.Nudge(10, 0), Moving);
        c.Add("canvas.nudgeUp10", "Nudge up 10 px", "Canvas", "Shift+Up", () => _canvas.Nudge(0, -10), Moving);
        c.Add("canvas.nudgeDown10", "Nudge down 10 px", "Canvas", "Shift+Down", () => _canvas.Nudge(0, 10), Moving);
    }

    // ------------------------------------------------------------------ what the menus and toolbar show

    private IEnumerable<MenuSpec> MenuSpecs() =>
    [
        new("_File", "file.new", "file.open", "file.save", "file.saveAs", "-", "file.export", "-", "file.close", "file.exit"),
        new("_Edit", "edit.undo", "edit.redo", "-", "edit.cut", "edit.copy", "edit.copyMerged", "edit.paste", "-", "edit.delete", "edit.fill", "-", "edit.transform", "-", "app.settings"),
        new("_Image", "image.cropToSelection", "image.canvasSize", "image.imageSize", "-", "image.rotateRight", "image.rotateLeft", "image.rotate180", "image.flipH", "image.flipV", "-",
            new MenuSpec("Convert to profile", [.. ColorProfile.BuiltIn.Select(p => (object)("image.convert." + ProfileId(p)))]),
            new MenuSpec("Assign profile", [.. ColorProfile.BuiltIn.Select(p => (object)("image.assign." + ProfileId(p)))])),
        new("_Select", "select.all", "select.none", "select.invert", "-", "select.feather", "select.grow", "select.shrink", "-", "select.toMask"),
        new("_Layer", "layer.new", new MenuSpec("New adjustment layer", [.. Adjustment.Defaults.Select(a => (object)AdjustmentCommand(a))]),
            "layer.duplicate", "layer.delete", "-", "layer.newGroup", "layer.group", "layer.ungroup", "-",
            "layer.addMask", "layer.toggleMask", "layer.applyMask", "layer.deleteMask", "-", "layer.mergeDown", "layer.flatten", "-",
            "layer.moveUp", "layer.moveDown", "layer.selectAbove", "layer.selectBelow"),
        new("_View", "view.fit", "view.actual", "view.zoomIn", "view.zoomOut", "-", "view.rotateLeft", "view.rotateRight", "view.resetRotation", "view.mirror", "-", "view.colorManage"),
        new("_Window", [.. _dock.Panels.Select(p => (object)$"window.{p.Id}"), "-", "window.resetLayout", "-", "window.nextDoc", "window.prevDoc", "-", "window.palette"]),
        new("_Pen", "pen.ink", "pen.wintab"),
        new("_Help", "help.shortcuts", "help.customise", "help.reload", "-", "help.about"),
    ];

    private static string ProfileId(ColorProfile p) =>
        p == ColorProfile.Srgb ? "srgb" : p == ColorProfile.DisplayP3 ? "displayP3" : p == ColorProfile.AdobeRgb ? "adobeRgb" : "other";

    private void ConvertProfile(ColorProfile p)
    {
        if (D.Profile.SameAs(p)) { ShowNotice($"The picture is already in {p.Name}."); return; }
        System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
        try { Run(ProfileOps.Convert(D, p)); }
        finally { System.Windows.Input.Mouse.OverrideCursor = null; }
        ShowNotice($"Converted to {p.Name}. Colours it can't show were moved to the nearest it can.");
    }

    /// <summary>"adjust.levels", "adjust.hueSaturation"…: the same names project files use.</summary>
    private static string AdjustmentCommand(Adjustment a) => AdjustmentsPanel.IconOf(a);

    public static readonly string[] CommandBarItems =
    [
        "file.new", "file.open", "file.save", "-", "edit.undo", "edit.redo", "-", "edit.cut", "edit.copy", "edit.paste", "-",
        "edit.transform", "-", "view.fit", "view.actual", "view.zoomOut", "view.zoomIn", "view.rotateLeft", "view.mirror", "-", "file.export",
    ];

    private void BuildMenus() => CommandUi.BuildMenu(MainMenu, _commands, MenuSpecs());

    private void BuildCommandBar()
    {
        CommandBar.Children.Clear();
        foreach (var id in CommandBarItems)
            CommandBar.Children.Add(id == "-" ? CommandUi.ToolbarSeparator() : CommandUi.ToolbarButton(_commands, id));
        CommandUi.RefreshToolbar(CommandBar);
    }

    // ------------------------------------------------------------------ command implementations that live here

    private void LayerAddMask()
    {
        if (_canvas.Apply(LayerOps.AddMask(D)))
            ShowNotice("Painting the mask now: black hides, white shows. Click the layer's picture to paint pixels again.");
    }

    private void LayerMergeDown()
    {
        if (!LayerOps.CanMergeDown(D, out var why)) { ShowNotice(why); return; }
        Run(LayerOps.MergeDown(D));
    }

    private void UseWinTab()
    {
        if (!_host.UseWinTab(true)) MessageBox.Show(this, _host.WinTabStatus, "WinTab", MessageBoxButton.OK, MessageBoxImage.Information);
        SavePenInput();
    }

    /// <summary>The Pen menu and Settings › Pen are the same setting.</summary>
    private void SavePenInput()
    {
        _settings.PenInput = _host.PenBackend == InputBackend.WinTab ? "wintab" : "ink";
        _settings.Save();
    }

    private void ShowPalette()
    {
        var p = new CommandPalette(this, _commands.All.Where(c => c.Category != "Canvas"));
        p.ShowDialog();
        if (p.Chosen is { } c) { c.Execute(); CommandUi.RefreshToolbar(CommandBar); }
    }

    /// <summary>Every shortcut, generated from the commands (so it's never out of date).</summary>
    private void ShowShortcuts()
    {
        var lines = new List<string>
        {
            "Hold Space: move the view · hold R: rotate the view · hold Alt while painting: pick a colour",
            "Mouse wheel: zoom at the cursor · Shift+wheel: rotate · middle button: move the view · right-click: pick a colour",
            "",
        };
        foreach (var group in _commands.All.Where(c => c.Gesture != null).GroupBy(c => c.Category))
        {
            lines.Add(group.Key.ToUpperInvariant());
            foreach (var c in group) lines.Add($"    {c.GestureText,-16} {c.Title}");
            lines.Add("");
        }
        lines.Add($"Change them: Help › Customise shortcuts ({CommandRegistry.KeybindingsPath})");
        var box = new TextBox
        {
            Text = string.Join(Environment.NewLine, lines), IsReadOnly = true, FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont"),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, BorderThickness = new Thickness(0), Padding = new Thickness(14),
        };
        box.SetResourceReference(BackgroundProperty, "Bg1");
        box.SetResourceReference(ForegroundProperty, "Text");
        var w = new Window { Owner = this, Title = "Keyboard shortcuts", Width = 760, Height = 640, Content = box, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        w.SourceInitialized += (_, _) => Docking.PanelWindow.DarkTitleBar(w);
        w.ShowDialog();
    }

    private void CustomiseShortcuts()
    {
        if (!File.Exists(CommandRegistry.KeybindingsPath)) _commands.WriteKeybindings();
        try { Process.Start(new ProcessStartInfo(CommandRegistry.KeybindingsPath) { UseShellExecute = true }); }
        catch (Exception ex) { ShowNotice($"Couldn't open {CommandRegistry.KeybindingsPath}: {ex.Message}"); return; }
        ShowNotice("Edit the shortcuts, save the file, then Help › Reload shortcuts.");
    }

    private void ReloadShortcuts()
    {
        var problems = _commands.LoadOverrides();
        BuildMenus();
        BuildCommandBar();
        BuildTools();
        SetTool(_canvas.Tool);
        ShowNotice(problems.Count == 0 ? "Shortcuts reloaded." : "Shortcuts reloaded, with problems: " + string.Join("; ", problems));
    }

    private void ShowAbout() => MessageBox.Show(this,
        $"BadPIX {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)} (pre-alpha)\nEdit light. Paint worlds.\n\n" +
        "A Bad Ideas Works production.\nhttps://github.com/badsadcode/BadPIX",
        "About BadPIX", MessageBoxButton.OK, MessageBoxImage.None);
}
