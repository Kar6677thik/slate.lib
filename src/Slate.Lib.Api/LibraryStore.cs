using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Slate.Lib.Core;

namespace Slate.Lib.Api;

/// <summary>The library at one moment: see <see cref="LibraryStore.Snapshot"/>.</summary>
/// <summary>
/// A reason the database copy won't run, written to be shown as is. Other failures can carry server details (file paths,
/// connection errors), so the mirror logs those and shows a general message instead.
/// </summary>
public sealed class MirrorRefusedException(string message) : InvalidOperationException(message);

public sealed record LibrarySnapshot(Guid LibraryId, string Version, IReadOnlyList<SnapshotNote> Notes, IReadOnlyList<string> Folders);

/// <summary>One note in a <see cref="LibrarySnapshot"/>: its id, path, title and exact Markdown source.</summary>
public sealed record SnapshotNote(Guid Id, string Path, string Title, string Source);

public sealed partial class LibraryStore : ILibraryStore
{
    private readonly LibraryPaths paths;
    private readonly SearchIndex? search;
    private readonly GitSyncService? git;
    private readonly LinkIndex? links;
    private readonly AssetStore? assets;
    private readonly Dictionary<Guid, string> notes = [];
    private readonly Dictionary<string, CachedNote> cache = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Lock gate = new();
    private readonly string processVersion = Guid.NewGuid().ToString("N");
    private long mutationVersion;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    public Guid LibraryId { get; }
    public int NoteCount { get { lock (gate) return notes.Count; } }

    /// <summary>
    /// Raised under the writer lock whenever folders may have moved: with the old path after a folder is renamed, moved or
    /// deleted, and with null after the library is reread from disk (a sync, a bulk operation, a refresh). Whatever remembers
    /// folder paths, such as folder share links, drops the ones that no longer lead to the same folder, before any later
    /// change can make a new folder at that path.
    /// </summary>
    public event Action<string?>? FoldersChanged;

    public string LibraryVersion => processVersion + ":" + Interlocked.Read(ref mutationVersion);

    public LibraryStore(LibraryPaths paths) : this(paths, null, null, null, null) { }

    public LibraryStore(LibraryPaths paths, SearchIndex? search, GitSyncService? git) : this(paths, search, git, null, null) { }

    public LibraryStore(LibraryPaths paths, SearchIndex? search, GitSyncService? git, LinkIndex? links, AssetStore? assets)
    {
        this.paths = paths;
        this.search = search;
        this.git = git;
        this.links = links;
        this.assets = assets;
        LibraryPaths.RejectLink(Path.Combine(paths.Root, ".slate"));
        var identityPath = Path.Combine(paths.Root, ".slate", "library.json");
        LibraryPaths.RejectLink(identityPath);
        if (!File.Exists(identityPath)) throw new InvalidDataException("Library has not been initialized. Run --initialize-library first.");
        var identity = JsonSerializer.Deserialize<LibraryIdentity>(File.ReadAllText(identityPath), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (identity is null || identity.SchemaVersion != 1 || identity.LibraryId == Guid.Empty)
            throw new InvalidDataException("Unsupported or invalid .slate/library.json.");
        LibraryId = identity.LibraryId;
        RecoverBulkOperations();
        foreach (var path in Discover(paths)) Load(path);
        indexComplete = true;
        ReconcileSearch();
        ReconcileLinks();
    }

    public static IEnumerable<string> Discover(LibraryPaths paths, string relative = "")
    {
        var directory = paths.Resolve(relative, true);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var full in Directory.EnumerateFileSystemEntries(directory))
        {
            var name = Path.GetFileName(full);
            if (name.StartsWith('.')) continue;
            var child = relative.Length == 0 ? name : relative + "/" + name;
            paths.Resolve(child);
            if (!names.Add(name)) throw new InvalidDataException($"Case-colliding library entries: {child}");
            if (Directory.Exists(full))
            {
                foreach (var note in Discover(paths, child)) yield return note;
            }
            else if (Path.GetExtension(name).Equals(".md", StringComparison.OrdinalIgnoreCase)) yield return child;
        }
    }

    public FolderPage List(string relative, int page)
    {
        if (page < 0 || page > 1_000_000) throw new ArgumentException("Invalid page.");
        lock (gate)
        {
            var directory = paths.Resolve(relative, true);
            if (!Directory.Exists(directory)) throw new DirectoryNotFoundException();
            var entries = new List<LibraryEntry>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var full in Directory.EnumerateFileSystemEntries(directory))
            {
                var name = Path.GetFileName(full);
                if (name.StartsWith('.')) continue;
                var child = relative.Length == 0 ? name : relative + "/" + name;
                paths.Resolve(child);
                if (!names.Add(name)) throw new InvalidDataException("Case-colliding names in this folder.");
                if (Directory.Exists(full)) entries.Add(new(name, child, true, null, null));
                else if (Path.GetExtension(name).Equals(".md", StringComparison.OrdinalIgnoreCase))
                {
                    var cached = Load(child);
                    entries.Add(new(name, child, false, cached.Id, cached.Title));
                }
            }
            var ordered = entries.OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            var offset = page * 100;
            return new(relative, ordered.Skip(offset).Take(100).ToArray(), offset + 100 < ordered.Length ? page + 1 : null);
        }
    }

    public LibraryNote Read(Guid id)
    {
        lock (gate)
        {
            if (!notes.TryGetValue(id, out var relative)) throw new FileNotFoundException();
            var note = ReadPath(relative);
            if (note.Id != id) throw new InvalidDataException("The note identity changed. Restart the server after correcting the library.");
            return note;
        }
    }

    public LibraryNote ReadPath(string relative)
    {
        lock (gate)
        {
            if (!Path.GetExtension(relative).Equals(".md", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Only Markdown notes can be read.");
            var cached = Load(relative);
            return new(cached.Id, relative, cached.Title, cached.Source, cached.Revision);
        }
    }

    // Reads and parses a note only when the file on disk differs from what was last seen.
    // Our own writes re-register the path (dropping its entry), and structural changes and Git
    // imports rebuild the whole index, so a stale entry can only come from an outside edit that
    // keeps both the length and the timestamp, which the next rebuild corrects.
    private CachedNote Load(string relative)
    {
        var info = new FileInfo(paths.Resolve(relative));
        if (info.Exists && cache.TryGetValue(relative, out var hit) && hit.Length == info.Length && hit.Modified == info.LastWriteTimeUtc)
            return hit;
        var source = ReadFile(relative);
        var parsed = Register(relative, source);
        var id = parsed.Id!.Value;
        var entry = new CachedNote(info.Exists ? info.Length : -1, info.Exists ? info.LastWriteTimeUtc : default, id, parsed.Title, source, Revision(id, relative, source));
        cache[relative] = entry;
        return entry;
    }

    internal static string Revision(Guid id, string relative, string source)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in new[] { id.ToString("D"), relative, source })
        {
            var bytes = Utf8.GetBytes(part);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }
        return '"' + Convert.ToHexStringLower(hash.GetHashAndReset()) + '"';
    }

    private sealed record CachedNote(long Length, DateTime Modified, Guid Id, string Title, string Source, string Revision);

    public string ReadFile(string relative)
    {
        var full = paths.Resolve(relative);
        using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > NoteDocument.MaxBytes) throw new InvalidDataException("Markdown note exceeds 2 MiB.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        try { return Utf8.GetString(bytes); }
        catch (DecoderFallbackException exception) { throw new InvalidDataException("Markdown must be UTF-8.", exception); }
    }

    private NoteDocument Register(string path, string source)
    {
        var parsed = NoteDocument.Parse(source, path);
        var id = parsed.Id!.Value;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (notes.TryGetValue(id, out var previous) && !string.Equals(previous, path, comparison) && File.Exists(paths.Resolve(previous)))
            throw new InvalidDataException($"Duplicate note ID: {previous} and {path}");
        notes[id] = path;
        cache.Remove(path);
        IndexAssetReferences(path, source, parsed);
        return parsed;
    }

    /// <summary>Whether a folder (not the library root) exists. Throws ArgumentException for an invalid path.</summary>
    public bool FolderExists(string relative)
    {
        lock (gate) return Directory.Exists(paths.Resolve(relative));
    }

    /// <summary>How library paths compare on this disk: without regard to case on Windows, exactly elsewhere.</summary>
    public static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// The notes directly in a folder, or anywhere under it with <paramref name="includeSubfolders"/>, ordered by path.
    /// Folder paths compare the way the disk does, so a folder that differs only in case is a different folder.
    /// </summary>
    public IReadOnlyList<LibraryEntry> NotesIn(string folder, bool includeSubfolders)
    {
        lock (gate)
        {
            var prefix = folder + "/";
            var found = new List<LibraryEntry>();
            foreach (var (id, relative) in notes)
            {
                if (!relative.StartsWith(prefix, PathComparison)) continue;
                if (!includeSubfolders && relative.IndexOf('/', prefix.Length) >= 0) continue;
                found.Add(new(Path.GetFileName(relative), relative, false, id, Load(relative).Title));
            }
            return [.. found.OrderBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <summary>
    /// Every note (with its exact source) and every folder, read at one moment under the writer lock, with the library
    /// version they belong to. The database mirror copies this, then checks the copy against it.
    /// </summary>
    public LibrarySnapshot Snapshot()
    {
        lock (gate)
        {
            if (!indexComplete) throw new MirrorRefusedException("The library's last reread failed partway, so its list of notes is incomplete. Nothing is copied until a reread succeeds.");
            var all = notes.Select(pair => { var note = Load(pair.Value); return new SnapshotNote(pair.Key, pair.Value, note.Title, note.Source); })
                .OrderBy(note => note.Path, StringComparer.Ordinal).ToArray();
            return new(LibraryId, LibraryVersion, all, [.. DiscoverFolders(paths, "").Order(StringComparer.Ordinal)]);
        }
    }

    private static IEnumerable<string> DiscoverFolders(LibraryPaths paths, string relative)
    {
        foreach (var full in Directory.EnumerateDirectories(paths.Resolve(relative, true)))
        {
            var name = Path.GetFileName(full);
            if (name.StartsWith('.')) continue;
            var child = relative.Length == 0 ? name : relative + "/" + name;
            yield return child;
            foreach (var nested in DiscoverFolders(paths, child)) yield return nested;
        }
    }

    public IReadOnlyList<LibraryNote> AllNotes()
    {
        lock (gate) return notes.Keys.Select(Read).ToArray();
    }

    public SearchPage Search(string query, int page, int pageSize) =>
        search?.Search(query, page, pageSize) ?? throw new InvalidOperationException("Search is not configured.");
    public SearchPage SmartView(string view, int page, int pageSize) =>
        search?.Search("", page, pageSize, view) ?? throw new InvalidOperationException("Search is not configured.");

    public NoteLinks Links(Guid id) =>
        links?.Read(id) ?? throw new InvalidOperationException("Links are not configured.");

    public T WithWriterLock<T>(Func<T> action) { lock (gate) return action(); }

    public void RefreshAfterGitImport(IReadOnlyList<string> changedPaths)
    {
        lock (gate)
        {
            RebuildIndex();
            ReconcileSearch();
            ReconcileLinks();
            Interlocked.Increment(ref mutationVersion);
        }
    }

    private void ReconcileSearch()
    {
        if (search is null) return;
        try { search.Reconcile(notes.Keys.Select(Read).ToArray()); }
        catch { search.MarkFailed(); }
    }

    private void ReconcileLinks()
    {
        if (links is null) return;
        try { links.Reconcile(notes.Keys.Select(Read).ToArray()); search?.UpdateBacklinks(links.WithBacklinks()); }
        catch { /* Link metadata is derived and must never make note storage unavailable. */ }
    }

    private void IndexNote(LibraryNote note)
    {
        if (search is not null) try { search.Upsert(note); } catch { search.MarkFailed(); }
        if (links is not null) try { links.Upsert(note); search?.UpdateBacklinks(links.WithBacklinks()); } catch { ReconcileLinks(); }
        git?.MarkPending();
        Interlocked.Increment(ref mutationVersion);
    }

    // A move, rename or delete of a folder closes its links before anything on disk changes, and stops there if they can't
    // be closed: the folder stays put rather than leaving a link that a new folder at the old path would reopen. A reread
    // (a sync, say) can't be stopped, so it carries on: the shared-link reads still refuse a folder that is gone, and close
    // its links when they can.
    private void FolderGone(string relative) => FoldersChanged?.Invoke(relative);

    private void FoldersMayHaveChanged()
    {
        try { FoldersChanged?.Invoke(null); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { }
    }

    private void StructuralChange()
    {
        ReconcileSearch();
        ReconcileLinks();
        git?.MarkPending();
        Interlocked.Increment(ref mutationVersion);
    }
}
