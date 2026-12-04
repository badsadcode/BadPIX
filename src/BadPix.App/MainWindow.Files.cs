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
    private long _autosavedRevision;
    private Task _saving = Task.CompletedTask;
    private bool _recovering;
    /// <summary>An autosave of a crashed session we opened: deleted once this session has saved or autosaved the work.</summary>
    private string? _recoveredFrom;

    private const string ProjectFilter = "BadPIX project|*.badpix";
    private static readonly string OpenFilter = "BadPIX projects and images|*.badpix;" + ImageFiles.OpenFilter[(ImageFiles.OpenFilter.IndexOf('|') + 1)..];

    private void WireFiles()
    {
        _autosaveTimer.Tick += (_, _) => Autosave();
        _autosaveTimer.Start();
    }

    private bool IsDirty => _canvas.Document.History.Revision != _savedRevision;

    // ------------------------------------------------------------------ new / open

    private bool ConfirmDiscard()
    {
        if (!IsDirty) return true;
        var r = MessageBox.Show(this, $"\"{_canvas.Document.Title}\" has unsaved changes. Save them first?",
            "BadPIX", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (r == MessageBoxResult.Cancel) return false;
        return r == MessageBoxResult.No || SaveNow(saveAs: false);
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard()) return;
        var dlg = new NewDocumentWindow { Owner = this };
        if (dlg.ShowDialog() != true) return;
        SetDocument(Document.CreateBlank(dlg.PixelWidth, dlg.PixelHeight, dlg.Transparent ? null : (255, 255, 255)), []);
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDiscard()) return;
        var dlg = new OpenFileDialog { Filter = OpenFilter, Title = "Open a project or an image" };
        if (dlg.ShowDialog(this) == true) OpenFile(dlg.FileName);
    }

    private void OpenFile(string path)
    {
        try
        {
            if (Path.GetExtension(path).Equals(ProjectFile.Extension, StringComparison.OrdinalIgnoreCase))
                SetDocument(ProjectFile.Load(path), []);
            else
            {
                var loaded = ImageFiles.Load(path);
                SetDocument(loaded.Document, loaded.Notes);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            MessageBox.Show(this, ex.Message, "Couldn't open that file", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SetDocument(Document doc, IReadOnlyList<string> notes, bool dirty = false)
    {
        var old = _canvas.Document;
        try { _canvas.SetDocument(doc); }
        catch (NotSupportedException ex)
        {
            MessageBox.Show(this, ex.Message, "Canvas too large", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (old.Id != doc.Id) _recovery.Discard(old.Id); // the old document was saved or deliberately discarded
        _savedRevision = dirty ? -1 : doc.History.Revision;
        _autosavedRevision = doc.History.Revision;
        StatusMessage.Text = string.Join("  ", notes);
        OnDocumentEdited();
    }

    // ------------------------------------------------------------------ save

    private void Save_Click(object sender, RoutedEventArgs e) => SaveNow(saveAs: false);
    private void SaveAs_Click(object sender, RoutedEventArgs e) => SaveNow(saveAs: true);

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
            if (doc == _canvas.Document)
            {
                doc.ProjectPath = target;
                _savedRevision = revision;
                _recovery.Discard(doc.Id);
                ForgetRecovered();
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

    private void Export_Click(object sender, RoutedEventArgs e)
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
            ImageFiles.Export(doc.Width, doc.Height, _canvas.ReadComposite(), dlg.FileName);
            doc.ImagePath = dlg.FileName;
            StatusMessage.Text = $"Exported {Path.GetFileName(dlg.FileName)}" +
                (Path.GetExtension(dlg.FileName).ToLowerInvariant() is ".jpg" or ".jpeg" or ".bmp" ? " (flattened on white: this format has no transparency)" : "") +
                (doc.Layers.Count > 1 && doc.ProjectPath == null ? " · the layers live only in a saved project: Ctrl+S" : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            MessageBox.Show(this, ex.Message, "Couldn't export", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ------------------------------------------------------------------ autosave & recovery

    private void Autosave()
    {
        var doc = _canvas.Document;
        long rev = doc.History.Revision;
        if (rev == _autosavedRevision || !IsDirty || !_saving.IsCompleted) return;
        var snap = ProjectSnapshot.Of(doc);
        string? project = doc.ProjectPath;
        string title = doc.Title;
        _autosavedRevision = rev;
        _saving = Task.Run(() => _recovery.Autosave(snap, project, title)).ContinueWith(t => Dispatcher.Invoke(() =>
        {
            if (t.Exception != null) { _autosavedRevision = -1; StatusMessage.Text = "Autosave failed: " + t.Exception.InnerException?.Message; }
            else ForgetRecovered();
        }));
    }

    private void ForgetRecovered()
    {
        if (_recoveredFrom == null) return;
        Recovery.Delete(_recoveredFrom);
        _recoveredFrom = null;
    }

    /// <summary>At start-up: offer work left behind by a BadPIX that crashed (newest first).</summary>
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
                SetDocument(doc, [$"Recovered \"{c.Title}\" — save it to keep it."], dirty: true);
                _recoveredFrom = c.AutosavePath;
                _recovering = true;
                return; // one document at a time (for now); the others wait for next start
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"That autosave couldn't be opened: {ex.Message}", "Recovery", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!ConfirmDiscard()) { e.Cancel = true; return; }
        _saving.Wait(TimeSpan.FromSeconds(30)); // let a save in progress finish
        _recovery.Discard(_canvas.Document.Id);
    }
}
