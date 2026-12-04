// Approach adapted from BadCUT (github.com/badsadcode/BadCUT, src/BadCut.Project/Recovery.cs @ 0f7e5bb), Bad Ideas Works.
using System.Text.Json;

namespace BadPix.ProjectIO;

/// <summary>Unsaved work found after a crash.</summary>
public sealed record RecoveryCandidate(string AutosavePath, string? ProjectPath, string Title, DateTime SavedUtc);

/// <summary>
/// Autosave and crash recovery. Autosaves go to a per-user folder, named by document id AND the running session that
/// wrote them. Every session holds "&lt;session&gt;.lock" open for its whole life (Windows releases it even on a crash), so
/// leftovers are recovery candidates only when their session is gone: a second BadPIX never mistakes a running one's
/// autosave for crash leftovers. A clean close deletes the autosave.
/// </summary>
public sealed class Recovery : IDisposable
{
    private readonly FileStream? _lock;

    public Recovery(string? folder = null)
    {
        Folder = folder ?? DefaultFolder;
        Directory.CreateDirectory(Folder);
        SessionId = Guid.NewGuid().ToString("N")[..12];
        try { _lock = new FileStream(LockPath(SessionId), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch { /* odd file system: recovery still works, just without the running-session check */ }
    }

    public string Folder { get; }
    public string SessionId { get; }

    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BadPIX", "Recovery");

    private string LockPath(string session) => Path.Combine(Folder, session + ".lock");

    /// <summary>True while the BadPIX that holds <paramref name="session"/>'s lock is running.</summary>
    public bool IsSessionRunning(string session)
    {
        if (session == SessionId) return true;
        string path = LockPath(session);
        if (!File.Exists(path)) return false;
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;                                    // we could open it exclusively: its owner is gone
        }
        catch (IOException) { return true; }                 // held open by a running BadPIX
        catch (UnauthorizedAccessException) { return true; } // being deleted by a closing BadPIX: not a crash either
    }

    /// <summary>"&lt;document&gt;.&lt;session&gt;.badpix" → session.</summary>
    public static string? SessionOf(string autosavePath)
    {
        var parts = Path.GetFileName(autosavePath).Split('.');
        return parts.Length == 3 ? parts[1] : null;
    }

    public string AutosavePathFor(Guid documentId) => Path.Combine(Folder, $"{documentId:N}.{SessionId}{ProjectFile.Extension}");

    private sealed record Sidecar(string? ProjectPath, string Title);

    /// <summary>Writes the autosave (same atomic writer as normal saves) and remembers where the real project lives.</summary>
    public void Autosave(ProjectSnapshot snap, string? projectPath, string title)
    {
        var path = AutosavePathFor(snap.Id);
        ProjectFile.Save(snap, path);
        File.WriteAllText(path + ".json", JsonSerializer.Serialize(new Sidecar(projectPath, title)));
    }

    /// <summary>The document was saved or closed cleanly: its autosave isn't needed any more.</summary>
    public void Discard(Guid documentId) => Delete(AutosavePathFor(documentId));

    public List<RecoveryCandidate> FindCandidates()
    {
        var list = new List<RecoveryCandidate>();
        foreach (var f in Directory.EnumerateFiles(Folder, "*" + ProjectFile.Extension))
        {
            if (SessionOf(f) is not { } owner || IsSessionRunning(owner)) continue; // another BadPIX is working on it
            try
            {
                var side = File.Exists(f + ".json") ? JsonSerializer.Deserialize<Sidecar>(File.ReadAllText(f + ".json")) : null;
                list.Add(new RecoveryCandidate(f, side?.ProjectPath, side?.Title ?? "Untitled", File.GetLastWriteTimeUtc(f)));
            }
            catch { /* unreadable sidecar: still offer the file */ list.Add(new RecoveryCandidate(f, null, "Untitled", File.GetLastWriteTimeUtc(f))); }
        }
        return list.OrderByDescending(c => c.SavedUtc).ToList();
    }

    /// <summary>Removes an autosave (the file, its sidecar and backups).</summary>
    public static void Delete(string autosavePath)
    {
        foreach (var f in new[] { autosavePath, autosavePath + ".json", ProjectFile.BackupPath(autosavePath, 1), ProjectFile.BackupPath(autosavePath, 2) })
            ProjectFile.TryDelete(f);
    }

    /// <summary>Releases this session's lock (also happens automatically when the process ends).</summary>
    public void Dispose() => _lock?.Dispose();
}
