using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BadPix.Core;
using BadPix.Imaging;
using BadPix.ProjectIO;
using Microsoft.Win32;

namespace BadPix.App;

/// <summary>
/// Files: new, open (images and .badpix projects), save / save as (in the background, from a snapshot), export,
/// autosave every two minutes, and crash recovery at start-up.
/// </summary>
public partial class MainWindow
{
    private readonly Recovery _recovery = new();
    // Every two minutes. BADPIX_AUTOSAVE_SECONDS shortens it for testing crash recovery.
    private readonly DispatcherTimer _autosaveTimer = new()
    {
        Interval = int.TryParse(Environment.GetEnvironmentVariable("BADPIX_AUTOSAVE_SECONDS"), out var sec) && sec > 0
            ? TimeSpan.FromSeconds(sec) : TimeSpan.FromMinutes(2),
    };
    /// <summary>Every open picture (a tab each) and the one on the canvas.</summary>
    private readonly List<OpenDocument> _docs = [];
    private OpenDocument _current = null!;
    private readonly DocumentTabs _tabs = new();
    private Task _saving = Task.CompletedTask;

    private const string ProjectFilter = "BadPIX project|*.badpix";
    private static readonly string OpenFilter = "BadPIX projects and images|*.badpix;" + ImageFiles.OpenFilter[(ImageFiles.OpenFilter.IndexOf('|') + 1)..];

    private void WireFiles()
    {
        _autosaveTimer.Tick += (_, _) => Autosave();
        _autosaveTimer.Start();
        _tabs.Picked += SwitchTo;
        _tabs.CloseRequested += d => CloseDocument(d);
        _tabs.NewRequested += CmdNew;
    }

    private bool IsDirty => _current.IsDirty;

    private OpenDocument? Find(Document d) => _docs.FirstOrDefault(o => o.Doc == d);

    // ------------------------------------------------------------------ tabs

    /// <summary>Shows another open picture, remembering where we were looking in this one.</summary>
    private void SwitchTo(OpenDocument d)
    {
        if (d == _current) return;
        _current.View = _canvas.View.Capture();
        try { _canvas.SetDocument(d.Doc, d.View); }
        catch (NotSupportedException ex) { MessageBox.Show(this, ex.Message, "Canvas too large", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        _current = d;
        StatusMessage.Text = "";
        OnDocumentEdited();
    }

    private void CmdNextDocument(int step)
    {
        if (_docs.Count < 2) return;
        int i = (_docs.IndexOf(_current) + step + _docs.Count) % _docs.Count;
        SwitchTo(_docs[i]);
    }

    /// <summary>Asks about unsaved changes in <paramref name="d"/> (showing it first). False: the user cancelled.</summary>
    private bool ConfirmDiscard(OpenDocument d)
    {
        if (!d.IsDirty) return true;
        SwitchTo(d);
        var r = MessageBox.Show(this, $"\"{d.Doc.Title}\" has unsaved changes. Save them first?",
            "BadPIX", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (r == MessageBoxResult.Cancel) return false;
        return r == MessageBoxResult.No || SaveNow(saveAs: false);
    }

    /// <summary>Closes a tab (asking about unsaved changes). The last one is replaced by an empty picture.</summary>
    private bool CloseDocument(OpenDocument d)
    {
        if (!ConfirmDiscard(d)) return false;
        _recovery.Discard(d.Doc.Id);
        int i = _docs.IndexOf(d);
        _docs.Remove(d);
        if (_docs.Count == 0) AddDocument(NewBlank(2560, 1440, false), [], startBlank: true);
        else if (d == _current)
        {
            _current = _docs[Math.Min(i, _docs.Count - 1)];
            _canvas.SetDocument(_current.Doc, _current.View);
            OnDocumentEdited();
        }
        else OnDocumentEdited();
        return true;
    }

    /// <summary>Opens a picture in a new tab (replacing the untouched start-up blank) and shows it.</summary>
    private OpenDocument? AddDocument(Document doc, IReadOnlyList<string> notes, bool dirty = false, bool startBlank = false)
    {
        var replace = _docs.Count == 1 && _current.IsUntouchedStartBlank ? _current : null;
        if (_docs.Count > 0) _current.View = _canvas.View.Capture();
        try { _canvas.SetDocument(doc); }
        catch (NotSupportedException ex)
        {
            MessageBox.Show(this, ex.Message, "Canvas too large", MessageBoxButton.OK, MessageBoxImage.Warning);
            if (_docs.Count > 0) _canvas.SetDocument(_current.Doc, _current.View);
            return null;
        }
        doc.History.BudgetBytes = UndoBudget;
        var d = new OpenDocument(doc) { StartBlank = startBlank };
        if (dirty) d.SavedRevision = -1;
        if (replace != null) { _docs[_docs.IndexOf(replace)] = d; _recovery.Discard(replace.Doc.Id); }
        else _docs.Add(d);
        _current = d;
        StatusMessage.Text = string.Join("  ", notes);
        OnDocumentEdited();
        return d;
    }

    // ------------------------------------------------------------------ new / open

    private void CmdNew()
    {
        var dlg = new NewDocumentWindow { Owner = this };
        if (dlg.ShowDialog() != true) return;
        AddDocument(NewBlank(dlg.PixelWidth, dlg.PixelHeight, dlg.Transparent), []);
    }

    /// <summary>A new empty picture in the colour profile chosen in Settings.</summary>
    private Document NewBlank(int w, int h, bool transparent)
    {
        var doc = Document.CreateBlank(w, h, transparent ? null : (255, 255, 255));
        doc.Profile = AppSettings.ProfileFor(_settings.NewPictureProfile);   // empty: nothing to convert
        return doc;
    }

    /// <summary>Settings › Colour › "Convert to the new-picture profile": an undoable step right after opening.</summary>
    private void ApplyOpenedProfilePolicy(OpenDocument? d)
    {
        if (d == null || _settings.OpenedProfile != "convert") return;
        var target = AppSettings.ProfileFor(_settings.NewPictureProfile);
        if (d.Doc.Profile.SameAs(target)) return;
        try { Run(ProfileOps.Convert(d.Doc, target)); }
        catch (NotSupportedException ex) { ShowNotice(ex.Message); }
    }

    private void CmdOpen()
    {
        var dlg = new OpenFileDialog { Filter = OpenFilter, Title = "Open projects or images", Multiselect = true };
        if (dlg.ShowDialog(this) == true) foreach (var f in dlg.FileNames) OpenFile(f);
    }

    private void OpenFile(string path)
    {
        // Already open: just show it.
        var full = Path.GetFullPath(path);
        if (_docs.FirstOrDefault(o => string.Equals(o.Doc.ProjectPath ?? o.Doc.ImagePath, full, StringComparison.OrdinalIgnoreCase)) is { } open)
        {
            SwitchTo(open);
            return;
        }
        try
        {
            if (Path.GetExtension(path).Equals(ProjectFile.Extension, StringComparison.OrdinalIgnoreCase))
                ApplyOpenedProfilePolicy(AddDocument(ProjectFile.Load(path), []));
            else
            {
                var loaded = ImageFiles.Load(path);
                ApplyOpenedProfilePolicy(AddDocument(loaded.Document, loaded.Notes));
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            MessageBox.Show(this, ex.Message, "Couldn't open that file", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ------------------------------------------------------------------ save

    private void CmdSave() => SaveNow(saveAs: false);
    private void CmdSaveAs() => SaveNow(saveAs: true);

    /// <summary>
    /// Saves the project. The snapshot is taken now (cheap: tiles are shared, not copied); writing happens in the
    /// background so painting can go on. Returns false if the user cancelled the file dialog.
    /// </summary>
    private bool SaveNow(bool saveAs)
    {
        var doc = _canvas.Document;
        string? path = doc.ProjectPath;
        if (saveAs || path == null)
        {
            var dlg = new SaveFileDialog
            {
                Filter = ProjectFilter, Title = "Save project", DefaultExt = ProjectFile.Extension,
                FileName = Path.GetFileNameWithoutExtension(doc.ProjectPath ?? doc.ImagePath ?? "Untitled") + ProjectFile.Extension,
                InitialDirectory = Path.GetDirectoryName(doc.ProjectPath ?? doc.ImagePath ?? "") is { Length: > 0 } d ? d : null,
            };
            if (dlg.ShowDialog(this) != true) return false;
            path = dlg.FileName;
        }

        var snap = ProjectSnapshot.Of(doc);
        var composite = _canvas.ReadComposite();
        long revision = doc.History.Revision;
        int w = doc.Width, h = doc.Height;
        string target = path;
        StatusMessage.Text = $"Saving {Path.GetFileName(target)}…";
        _saving = _saving.ContinueWith(_ =>
        {
            snap.MergedPng = Png(w, h, composite, 2048);
            snap.ThumbPng = Png(w, h, composite, 256);
            ProjectFile.Save(snap, target);
        }, TaskScheduler.Default).ContinueWith(t => Dispatcher.Invoke(() =>
        {
            if (t.Exception is { } ex)
            {
                var reason = ex.InnerException?.Message ?? ex.Message;
                StatusMessage.Text = "Save failed: " + reason;
                MessageBox.Show(this, $"Couldn't save {Path.GetFileName(target)}:\n{reason}\n\nYour work is still here, and the old file (if any) is untouched.",
                    "Save failed", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (Find(doc) is { } open)   // still open (perhaps in another tab by now)
            {
                doc.ProjectPath = target;
                open.SavedRevision = revision;
                _recovery.Discard(doc.Id);
                ForgetRecovered(open);
            }
            StatusMessage.Text = $"Saved {Path.GetFileName(target)}";
            OnDocumentEdited();
        }));
        doc.ProjectPath = target; // so the title shows the project name right away
        OnDocumentEdited();
        return true;
    }

    /// <summary>Encodes a downscaled PNG preview (any thread: the bitmap is frozen).</summary>
    private static byte[] Png(int w, int h, byte[] bgra, int maxEdge)
    {
        BitmapSource src = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, w * 4);
        double scale = Math.Min(1, maxEdge / (double)Math.Max(w, h));
        if (scale < 1) src = new TransformedBitmap(src, new ScaleTransform(scale, scale));
        src.Freeze();
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(src));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    // ------------------------------------------------------------------ export

    private void CmdExport()
    {
        var doc = _canvas.Document;
        var dlg = new SaveFileDialog
        {
            Filter = ImageFiles.ExportFilter, Title = "Export a flat image (the project keeps its layers)",
            FileName = Path.GetFileNameWithoutExtension(doc.ImagePath ?? doc.ProjectPath ?? "Untitled") + ".png",
            InitialDirectory = Path.GetDirectoryName(doc.ImagePath ?? doc.ProjectPath ?? "") is { Length: > 0 } d ? d : null,
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            bool sixteen = ImageFiles.IsSixteenBitChoice(dlg.FilterIndex);
            ImageFiles.Export(doc.Width, doc.Height, _canvas.ReadComposite16(), dlg.FileName, profile: doc.Profile, sixteenBit: sixteen);
            doc.ImagePath = dlg.FileName;
            StatusMessage.Text = $"Exported {Path.GetFileName(dlg.FileName)}{(sixteen ? " (16 bits per channel)" : "")}" +
                (Path.GetExtension(dlg.FileName).ToLowerInvariant() is ".jpg" or ".jpeg" or ".bmp" ? " (flattened on white: this format has no transparency)" : "") +
                (doc.Layers.Count > 1 && doc.ProjectPath == null ? " · the layers live only in a saved project: Ctrl+S" : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            MessageBox.Show(this, ex.Message, "Couldn't export", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ------------------------------------------------------------------ autosave & recovery

    /// <summary>Every two minutes: each open picture with unsaved changes since its last autosave is autosaved.</summary>
    private void Autosave()
    {
        if (!_saving.IsCompleted) return;
        foreach (var d in _docs)
        {
            long rev = d.Doc.History.Revision;
            if (rev == d.AutosavedRevision || !d.IsDirty) continue;
            var snap = ProjectSnapshot.Of(d.Doc);
            string? project = d.Doc.ProjectPath;
            string title = d.Doc.Title;
            d.AutosavedRevision = rev;
            var open = d;
            _saving = _saving.ContinueWith(_ => _recovery.Autosave(snap, project, title), TaskScheduler.Default).ContinueWith(t => Dispatcher.Invoke(() =>
            {
                if (t.Exception != null) { open.AutosavedRevision = -1; StatusMessage.Text = "Autosave failed: " + t.Exception.InnerException?.Message; }
                else ForgetRecovered(open);
            }));
        }
    }

    private static void ForgetRecovered(OpenDocument d)
    {
        if (d.RecoveredFrom == null) return;
        Recovery.Delete(d.RecoveredFrom);
        d.RecoveredFrom = null;
    }

    /// <summary>At start-up: offer work left behind by a BadPIX that crashed (newest first), each in its own tab.</summary>
    private void OfferRecovery()
    {
        List<RecoveryCandidate> found;
        try { found = _recovery.FindCandidates(); } catch { return; } // never block start-up
        foreach (var c in found)
        {
            var r = MessageBox.Show(this,
                $"BadPIX closed unexpectedly last time. Unsaved work was rescued:\n\n" +
                $"    {c.Title}\n    autosaved {c.SavedUtc.ToLocalTime():g}\n\n" +
                "Yes: open it now.   No: throw it away.   Cancel: decide next time.",
                "Recover unsaved work?", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.No) { Recovery.Delete(c.AutosavePath); continue; }
            if (r == MessageBoxResult.Cancel) continue;
            try
            {
                var doc = ProjectFile.Load(c.AutosavePath);
                doc.ProjectPath = c.ProjectPath;       // Save goes back to the real project, not the autosave
                if (AddDocument(doc, [$"Recovered \"{c.Title}\" — save it to keep it."], dirty: true) is { } d) d.RecoveredFrom = c.AutosavePath;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"That autosave couldn't be opened: {ex.Message}", "Recovery", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        foreach (var d in _docs.Where(d => d.IsDirty).ToList())
            if (!ConfirmDiscard(d)) { e.Cancel = true; return; }
        _saving.Wait(TimeSpan.FromSeconds(30)); // let a save in progress finish
        foreach (var d in _docs) _recovery.Discard(d.Doc.Id);
    }
}
