using System.IO;
using System.Text.Json;

namespace BadPix.App.Docking;

public enum DockZone { Right, Bottom, Left }

/// <summary>Panels shown together as tabs, one above the other (or side by side in the bottom zone).</summary>
public sealed class DockGroup
{
    public List<string> Panels { get; set; } = [];
    public string? Selected { get; set; }
    /// <summary>Share of the zone (star size).</summary>
    public double Size { get; set; } = 1;
}

public sealed class FloatingPanel
{
    public string Id { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 320;
    public double Height { get; set; } = 420;
    /// <summary>Where it goes back to when its window is closed.</summary>
    public DockZone ReturnZone { get; set; } = DockZone.Right;
}

/// <summary>
/// Where every panel is: docked in a zone (in a tab group), floating in its own window, or hidden. Plain data, saved to
/// %APPDATA%\BadPIX\layout.json between sessions; the <see cref="DockHost"/> builds the interface from it.
/// Unknown panels in a saved layout are dropped; panels the layout doesn't mention go to their default place, so new
/// panels appear after an update without wiping anyone's arrangement.
/// </summary>
public sealed class DockLayout
{
    public int Version { get; set; } = 1;
    public double LeftWidth { get; set; } = 260;
    public double RightWidth { get; set; } = 300;
    public double BottomHeight { get; set; } = 220;
    public List<DockGroup> Left { get; set; } = [];
    public List<DockGroup> Right { get; set; } = [];
    public List<DockGroup> Bottom { get; set; } = [];
    public List<FloatingPanel> Floating { get; set; } = [];
    public List<string> Hidden { get; set; } = [];

    public List<DockGroup> Zone(DockZone z) => z switch { DockZone.Left => Left, DockZone.Bottom => Bottom, _ => Right };

    public IEnumerable<string> AllPanels() =>
        Left.Concat(Right).Concat(Bottom).SelectMany(g => g.Panels).Concat(Floating.Select(f => f.Id)).Concat(Hidden);

    public bool IsVisible(string id) => !Hidden.Contains(id);
    public bool IsFloating(string id) => Floating.Any(f => f.Id == id);

    public (DockZone Zone, DockGroup Group)? Find(string id)
    {
        foreach (var z in Enum.GetValues<DockZone>())
            foreach (var g in Zone(z))
                if (g.Panels.Contains(id)) return (z, g);
        return null;
    }

    /// <summary>Takes a panel out of wherever it is.</summary>
    public void Remove(string id)
    {
        foreach (var z in Enum.GetValues<DockZone>())
        {
            foreach (var g in Zone(z)) { g.Panels.Remove(id); if (g.Selected == id) g.Selected = g.Panels.FirstOrDefault(); }
            Zone(z).RemoveAll(g => g.Panels.Count == 0);
        }
        Floating.RemoveAll(f => f.Id == id);
        Hidden.Remove(id);
    }

    /// <summary>Docks a panel into a zone: as a tab in the zone's last group, or as a group of its own.</summary>
    public void Dock(string id, DockZone zone, bool ownGroup = false)
    {
        Remove(id);
        var groups = Zone(zone);
        if (ownGroup || groups.Count == 0) groups.Add(new DockGroup { Panels = [id], Selected = id });
        else { groups[^1].Panels.Add(id); groups[^1].Selected = id; }
    }

    /// <summary>Docks a panel as a tab next to another panel.</summary>
    public void DockWith(string id, string neighbour)
    {
        if (id == neighbour || Find(neighbour) is not { } at) return;
        Remove(id);
        at.Group.Panels.Add(id);
        at.Group.Selected = id;
    }

    /// <summary>
    /// Drag and drop onto a group's tabs: the panel becomes a tab of <paramref name="target"/> at <paramref name="index"/>
    /// (counted before it leaves its old place, so dragging within the same group reorders its tabs).
    /// </summary>
    public void DockAsTab(string id, DockGroup target, int index)
    {
        index = Math.Clamp(index, 0, target.Panels.Count);
        int old = target.Panels.IndexOf(id);
        if (old >= 0)
        {
            if (index > old) index--;
            target.Panels.RemoveAt(old);
            target.Panels.Insert(index, id);
            target.Selected = id;
            return;
        }
        Remove(id);
        target.Panels.Insert(Math.Clamp(index, 0, target.Panels.Count), id);
        target.Selected = id;
    }

    /// <summary>
    /// Drag and drop onto the edge of a group: the panel gets a group of its own just before (above, or left of in the
    /// bottom zone) or after <paramref name="anchor"/>, which gives it half its space. Nothing happens when the panel is
    /// alone in <paramref name="anchor"/> already.
    /// </summary>
    public void DockBeside(string id, DockZone zone, DockGroup anchor, bool after)
    {
        if (anchor.Panels.Count == 1 && anchor.Panels[0] == id) return;
        Remove(id);
        var groups = Zone(zone);
        int at = groups.IndexOf(anchor);
        if (at < 0) { Dock(id, zone, ownGroup: true); return; }
        anchor.Size /= 2;
        groups.Insert(after ? at + 1 : at, new DockGroup { Panels = [id], Selected = id, Size = anchor.Size });
    }

    /// <summary>Drag and drop onto an edge of the window: a group of its own at the start or end of that zone.</summary>
    public void DockAtEdge(string id, DockZone zone, bool atStart)
    {
        var groups = Zone(zone);
        if (groups.Count == 1 && groups[0].Panels is [var only] && only == id) return;
        Remove(id);
        double size = groups.Count > 0 ? groups.Average(g => g.Size) : 1;
        var g = new DockGroup { Panels = [id], Selected = id, Size = size };
        if (atStart) groups.Insert(0, g); else groups.Add(g);
    }

    public void Float(string id, double x, double y, double w, double h)
    {
        var from = Find(id)?.Zone ?? DockZone.Right;
        Remove(id);
        Floating.Add(new FloatingPanel { Id = id, X = x, Y = y, Width = w, Height = h, ReturnZone = from });
    }

    public void Hide(string id)
    {
        Remove(id);
        Hidden.Add(id);
    }

    /// <summary>Makes sure exactly the given panels are placed, each once; missing ones go where <paramref name="home"/> says.</summary>
    public void Normalize(IReadOnlyList<string> known, Func<string, (DockZone Zone, bool OwnGroup)> home)
    {
        var set = known.ToHashSet();
        var seen = new HashSet<string>();
        foreach (var z in Enum.GetValues<DockZone>())
            foreach (var g in Zone(z))
            {
                g.Panels = g.Panels.Where(p => set.Contains(p) && seen.Add(p)).ToList();
                if (g.Selected == null || !g.Panels.Contains(g.Selected)) g.Selected = g.Panels.FirstOrDefault();
                if (!(g.Size > 0)) g.Size = 1;
            }
        foreach (var z in Enum.GetValues<DockZone>()) Zone(z).RemoveAll(g => g.Panels.Count == 0);
        Floating = Floating.Where(f => set.Contains(f.Id) && seen.Add(f.Id)).ToList();
        Hidden = Hidden.Where(h => set.Contains(h) && seen.Add(h)).ToList();
        foreach (var id in known.Where(k => !seen.Contains(k)))
        {
            var (zone, own) = home(id);
            Dock(id, zone, own);
        }
        RightWidth = Math.Clamp(RightWidth, 180, 900);
        LeftWidth = Math.Clamp(LeftWidth, 180, 900);
        BottomHeight = Math.Clamp(BottomHeight, 100, 800);
    }

    public string ToJson() => JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });

    public static DockLayout? FromJson(string json)
    {
        try { return JsonSerializer.Deserialize<DockLayout>(json); }
        catch (JsonException) { return null; }
    }

    public static string DefaultPath => Path.Combine(Commands.CommandRegistry.SettingsFolder, "layout.json");
}
