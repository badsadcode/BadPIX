using System.IO.Compression;
using System.Text;
using BadPix.Core;
using BadPix.ProjectIO;

namespace BadPix.Tests;

public class ProjectTests
{
    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "badpix-proj-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return d;
    }

    private static Document Sample()
    {
        var doc = Document.CreateBlank(600, 300, (250, 240, 230));
        doc.History.Push(LayerOps.Add(doc, "Ink"));
        var s = new ReferenceStroke(doc, new BrushSettings { Size = 30, Color = (10, 20, 200), Hardness = 0.4f, Opacity = 0.7f });
        for (int x = 20; x < 580; x += 3) s.Apply(new Dab(x, 150 + MathF.Sin(x / 40f) * 80, 15, 0.4f, 0.5f));
        doc.History.Push(s.Commit("Brush"));
        var ink = doc.ActiveLayer;
        ink.Blend = BlendMode.Multiply; ink.Opacity = 0.65f; ink.LockAlpha = true;
        doc.History.Push(LayerOps.Add(doc, "Hidden ideas"));
        doc.ActiveLayer.Visible = false;
        doc.ActiveLayer.Tiles.Set(new TileKey(2, 1), TileData.Solid(1, 2, 3, 200));
        doc.ActiveLayer = ink;
        return doc;
    }

    [Fact]
    public void Project_round_trip_keeps_layers_pixels_and_properties()
    {
        var dir = TempDir();
        try
        {
            var doc = Sample();
            string path = Path.Combine(dir, "test.badpix");
            ProjectFile.Save(ProjectSnapshot.Of(doc), path);
            var back = ProjectFile.Load(path);

            Assert.Equal(doc.Id, back.Id);
            Assert.Equal((600, 300), (back.Width, back.Height));
            Assert.Equal(doc.Layers.Select(l => (l.Id, l.Name, l.Visible, l.Opacity, l.Blend, l.LockPixels, l.LockAlpha)),
                         back.Layers.Select(l => (l.Id, l.Name, l.Visible, l.Opacity, l.Blend, l.LockPixels, l.LockAlpha)));
            Assert.Equal("Ink", back.ActiveLayer.Name);
            for (int i = 0; i < doc.Layers.Count; i++)
                Assert.Equal(doc.LayerToBgra(doc.Layers[i]), back.LayerToBgra(back.Layers[i]));
            Assert.Equal(path, back.ProjectPath);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Saving_over_a_project_keeps_backups_and_leaves_no_temp_files()
    {
        var dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "art.badpix");
            var doc = Sample();
            ProjectFile.Save(ProjectSnapshot.Of(doc), path);
            doc.History.Push(LayerOps.Add(doc, "Second save"));
            ProjectFile.Save(ProjectSnapshot.Of(doc), path);
            doc.History.Push(LayerOps.Add(doc, "Third save"));
            ProjectFile.Save(ProjectSnapshot.Of(doc), path);

            Assert.Equal(5, ProjectFile.Load(path).Layers.Count);
            Assert.Equal(4, ProjectFile.Load(ProjectFile.BackupPath(path, 1)).Layers.Count);
            Assert.Equal(3, ProjectFile.Load(ProjectFile.BackupPath(path, 2)).Layers.Count);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_failed_save_never_damages_the_existing_project()
    {
        var dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "safe.badpix");
            ProjectFile.Save(ProjectSnapshot.Of(Sample()), path);
            byte[] good = File.ReadAllBytes(path);
            // A snapshot whose tiles can't be written (a tile outside the canvas fails the read-back check).
            var bad = ProjectSnapshot.Of(Sample());
            var broken = new ProjectSnapshot
            {
                Id = bad.Id, Width = 10, Height = 10, ActiveId = bad.ActiveId, Layers = bad.Layers,
            };
            Assert.ThrowsAny<Exception>(() => ProjectFile.Save(broken, path));
            Assert.Equal(good, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp-*"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Files_from_a_newer_badpix_are_refused_with_an_explanation()
    {
        var ms = new MemoryStream();
        ProjectFile.Write(ProjectSnapshot.Of(Sample()), ms);
        var patched = RewriteDocumentJson(ms.ToArray(), j => j.Replace($"\"version\": {ProjectFile.FormatVersion}", "\"version\": 99"));
        var ex = Assert.Throws<InvalidDataException>(() => ProjectFile.Read(new MemoryStream(patched)));
        Assert.Contains("newer BadPIX", ex.Message);
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("garbage")]
    [InlineData("missing-tiles")]
    public void Damaged_projects_are_refused_not_half_loaded(string damage)
    {
        var ms = new MemoryStream();
        ProjectFile.Write(ProjectSnapshot.Of(Sample()), ms);
        byte[] bytes = ms.ToArray();
        bytes = damage switch
        {
            "truncated" => bytes[..(bytes.Length / 2)],
            "garbage" => Encoding.ASCII.GetBytes("definitely not a zip file"),
            _ => RemoveEntries(bytes, e => e.StartsWith("tiles/")),
        };
        Assert.ThrowsAny<Exception>(() => ProjectFile.Read(new MemoryStream(bytes)));
    }

    [Fact]
    public void Autosaves_of_crashed_sessions_are_offered_but_running_ones_are_not()
    {
        var dir = TempDir();
        try
        {
            var doc = Sample();
            string crashedPath;
            using (var crashed = new Recovery(dir))
            {
                crashed.Autosave(ProjectSnapshot.Of(doc), @"C:\art\dragon.badpix", "dragon.badpix");
                crashedPath = crashed.AutosavePathFor(doc.Id);
                using var running = new Recovery(dir);
                Assert.Empty(running.FindCandidates()); // the first session is still alive
            }   // the first session "crashes" (its lock is released)

            using var next = new Recovery(dir);
            var c = Assert.Single(next.FindCandidates());
            Assert.Equal(crashedPath, c.AutosavePath);
            Assert.Equal(@"C:\art\dragon.badpix", c.ProjectPath);
            Assert.Equal("dragon.badpix", c.Title);
            Assert.Equal(3, ProjectFile.Load(c.AutosavePath).Layers.Count);

            Recovery.Delete(c.AutosavePath);
            Assert.Empty(next.FindCandidates());
        }
        finally { Directory.Delete(dir, true); }
    }

    private static byte[] RewriteDocumentJson(byte[] zipBytes, Func<string, string> change)
    {
        var src = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        var outMs = new MemoryStream();
        using (var dst = new ZipArchive(outMs, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var e in src.Entries)
            {
                using var r = e.Open();
                using var w = dst.CreateEntry(e.FullName).Open();
                if (e.FullName == "document.json")
                {
                    var text = change(new StreamReader(r).ReadToEnd());
                    w.Write(Encoding.UTF8.GetBytes(text));
                }
                else r.CopyTo(w);
            }
        return outMs.ToArray();
    }

    private static byte[] RemoveEntries(byte[] zipBytes, Func<string, bool> remove)
    {
        var src = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        var outMs = new MemoryStream();
        using (var dst = new ZipArchive(outMs, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var e in src.Entries.Where(e => !remove(e.FullName)))
            {
                using var r = e.Open();
                using var w = dst.CreateEntry(e.FullName).Open();
                r.CopyTo(w);
            }
        return outMs.ToArray();
    }
}
