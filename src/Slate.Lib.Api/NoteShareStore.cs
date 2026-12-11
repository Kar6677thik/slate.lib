using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Slate.Lib.Api;

/// <summary>
/// An active read-only link, as the owner sees it. Never carries the token. A link opens either one note
/// (<see cref="NoteId"/>) or one folder (<see cref="Folder"/>, a library path), whose notes are worked out each time
/// someone reads it: notes added later appear, notes moved out disappear. Subfolders count only when
/// <see cref="IncludeSubfolders"/> is set.
/// </summary>
public sealed record NoteShare(Guid Id, Guid? NoteId, string? Label, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt, int Opens, DateTimeOffset? LastOpenedAt,
    string? Folder = null, bool IncludeSubfolders = false);

/// <summary>A link just made: the only time its address (and so its token) is ever returned.</summary>
public sealed record CreatedNoteShare(NoteShare Share, string Url);

/// <summary>Make a link that stops working after 1, 7 or 30 days, or never (leave <see cref="ExpiresInDays"/> out).</summary>
public sealed record CreateNoteShareRequest(int? ExpiresInDays, string? Label);

/// <summary>Make a link to a folder. <see cref="IncludeSubfolders"/> also opens the notes in its subfolders.</summary>
public sealed record CreateFolderShareRequest(string Folder, bool IncludeSubfolders, int? ExpiresInDays, string? Label);

/// <summary>Every active link in the library, with the title of the note it opens (a folder's name for a folder link), for the owner's Shared view.</summary>
public sealed record NoteShareListing(NoteShare Share, string Title, string Path);

/// <summary>
/// Read-only share links to single notes and to folders. A token is 32 random bytes (base64url) shown once, when the link is made; only its
/// SHA-256 is stored, so this file never holds anything that opens a note. A lost link is revoked and made again, never
/// recovered. Links are server state, not library content: they live beside the device file, outside the Git-synced
/// library, so a link made on this server never travels to another clone.
/// </summary>
public sealed class NoteShareStore(string file, Func<DateTimeOffset>? now = null, IShareFile? storage = null)
{
    public const int TokenLength = 43;
    public const int MaxActivePerNote = 20;
    public const int MaxActivePerFolder = 20;
    public const int MaxActive = 500;
    public const int MaxLabelLength = 80;
    private static readonly int[] AllowedDays = [1, 7, 30];
    private static readonly TimeSpan KeepClosed = TimeSpan.FromDays(30);
    private readonly string file = Path.GetFullPath(file);
    // Where the links are kept: their file (the default), or the database (step 10 of docs/STORAGE.md), which writes each
    // change through to the file. Times are kept to the microsecond, which is what the database keeps.
    private readonly IShareFile storage = storage ?? new ShareFile(file);
    private readonly Func<DateTimeOffset> now = () => Microseconds((now ?? (() => DateTimeOffset.UtcNow))());
    private readonly Lock gate = new();
    // Links a sweep decided to close but couldn't write down (the share file wasn't writable). They read as closed from then
    // on, and the next write that succeeds records them, so a folder that comes back at the old path never reopens them.
    // They are also appended to a side file before the share file is rewritten, so a restart in between still reads them
    // as closed; the side file goes once a write succeeds.
    private readonly HashSet<Guid> closing = [];
    private string ClosingFile => file + ".closing";

    internal static DateTimeOffset Microseconds(DateTimeOffset value) { var utc = value.ToUniversalTime(); return utc.AddTicks(-(utc.UtcTicks % 10)); }

    public (NoteShare Share, string Token) Create(Guid noteId, CreateNoteShareRequest request) =>
        Add(request.ExpiresInDays, request.Label, s => s.NoteId == noteId, MaxActivePerNote, "A note",
            (at, hash, label, expires) => new StoredShare(Guid.NewGuid(), noteId, label, hash, at, expires, null, 0, null));

    /// <summary>A link to a folder, given as a library path the caller has checked exists.</summary>
    public (NoteShare Share, string Token) CreateForFolder(string folder, CreateFolderShareRequest request) =>
        Add(request.ExpiresInDays, request.Label, s => SameFolder(s.Folder, folder), MaxActivePerFolder, "A folder",
            (at, hash, label, expires) => new StoredShare(Guid.NewGuid(), null, label, hash, at, expires, null, 0, null, folder, request.IncludeSubfolders));

    private (NoteShare Share, string Token) Add(int? expiresInDays, string? requestedLabel, Func<StoredShare, bool> sameTarget, int perTarget, string target,
        Func<DateTimeOffset, string, string?, DateTimeOffset?, StoredShare> make)
    {
        if (expiresInDays is { } days && !AllowedDays.Contains(days))
            throw new ArgumentException("A link expires after 1, 7 or 30 days, or never.");
        var label = string.IsNullOrWhiteSpace(requestedLabel) ? null : requestedLabel.Trim();
        if (label is { Length: > MaxLabelLength } || label?.Any(char.IsControl) == true) throw new ArgumentException("A link label is up to 80 characters on one line.");
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        lock (gate)
        {
            var at = now();
            var document = Load();
            var active = document.Shares.Where(s => Works(s, at)).ToArray();
            if (active.Count(sameTarget) >= perTarget) throw new LibraryConflictException($"{target} has at most {perTarget} active links; revoke some first.");
            if (active.Length >= MaxActive) throw new LibraryConflictException($"The library has at most {MaxActive} active links; revoke some first.");
            var stored = make(at, Hash(token), label, expiresInDays is { } d ? at.AddDays(d) : null);
            Write(document with { Shares = [.. Pruned(document.Shares, at), stored] });
            return (View(stored), token);
        }
    }

    /// <summary>The note's links that still work (not revoked, not expired), newest first.</summary>
    public IReadOnlyList<NoteShare> List(Guid noteId)
    {
        lock (gate)
        {
            var at = now();
            return [.. Load().Shares.Where(s => s.NoteId == noteId && Works(s, at)).OrderByDescending(s => s.CreatedAt).Select(View)];
        }
    }

    /// <summary>The folder's links that still work, newest first.</summary>
    public IReadOnlyList<NoteShare> ListFolder(string folder)
    {
        lock (gate)
        {
            var at = now();
            return [.. Load().Shares.Where(s => SameFolder(s.Folder, folder) && Works(s, at)).OrderByDescending(s => s.CreatedAt).Select(View)];
        }
    }

    /// <summary>Every link that still works, newest first.</summary>
    public IReadOnlyList<NoteShare> ListAll()
    {
        lock (gate)
        {
            var at = now();
            return [.. Load().Shares.Where(s => Works(s, at)).OrderByDescending(s => s.CreatedAt).Select(View)];
        }
    }

    /// <summary>Stops a link at once. False when the note has no such active link.</summary>
    public bool Revoke(Guid noteId, Guid shareId) => RevokeWhere(shareId, s => s.NoteId == noteId);

    /// <summary>Stops any link, to a note or a folder, at once. False when there is no such active link.</summary>
    public bool Revoke(Guid shareId) => RevokeWhere(shareId, _ => true);

    private bool RevokeWhere(Guid shareId, Func<StoredShare, bool> owned)
    {
        lock (gate)
        {
            var at = now();
            var document = Load();
            if (!document.Shares.Any(s => s.Id == shareId && owned(s) && Works(s, at))) return false;
            Write(document with { Shares = [.. Pruned(document.Shares, at).Select(s => s.Id == shareId ? s with { RevokedAt = at } : s)] });
            return true;
        }
    }

    /// <summary>
    /// Closes, for good, every folder link whose folder is <paramref name="gone"/> or sits under it, and every one whose folder
    /// no longer exists. A folder that is renamed, moved or deleted takes its links with it, so a new folder made later at the
    /// old path never opens to an old link. Returns how many links closed.
    /// </summary>
    public int CloseFolders(string? gone, Func<string, bool> exists)
    {
        // The existence check runs outside this lock: it takes the library's lock, which a caller may already hold.
        string[] folders;
        lock (gate)
        {
            var at = now();
            // Closures an earlier sweep couldn't write down are written now, or this throws: a folder move waits for them.
            var pending = Load();
            if (closing.Count > 0) Write(pending with { Shares = [.. Pruned(pending.Shares, at)] });
            folders = [.. Load().Shares.Where(s => s.Folder is not null && Works(s, at)).Select(s => s.Folder!).Distinct(StringComparer.OrdinalIgnoreCase)];
        }
        var gonePaths = folders.Where(folder => Within(folder, gone) || !exists(folder)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (gonePaths.Count == 0) return 0;
        lock (gate)
        {
            var at = now();
            var document = Load();
            var ids = document.Shares.Where(s => s.Folder is not null && Works(s, at) && gonePaths.Contains(s.Folder)).Select(s => s.Id).ToArray();
            if (ids.Length == 0) return 0;
            closing.UnionWith(ids);
            try { File.AppendAllLines(ClosingFile, ids.Select(id => id.ToString("D"))); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { } // Still closed while this process runs.
            var updated = Load(); // Now with these closed.
            Write(updated with { Shares = [.. Pruned(updated.Shares, at)] });
            return ids.Length;
        }
    }

    /// <summary>
    /// The note or folder a token opens, or null when the token is malformed, unknown, revoked or expired: all of them look the same
    /// from outside. Counting the open is optional, so the page and its pictures count one visit, not one per image.
    /// </summary>
    public NoteShare? Open(string token, bool count)
    {
        if (!IsWellFormed(token)) return null;
        var hash = Hash(token);
        lock (gate)
        {
            var at = now();
            var document = Load();
            var stored = document.Shares.FirstOrDefault(s => Works(s, at) &&
                CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(s.TokenHash), Encoding.ASCII.GetBytes(hash)));
            if (stored is null) return null;
            if (!count) return View(stored);
            var opened = stored with { Opens = stored.Opens == int.MaxValue ? int.MaxValue : stored.Opens + 1, LastOpenedAt = at };
            Write(document with { Shares = [.. document.Shares.Select(s => s.Id == stored.Id ? opened : s)] });
            return View(opened);
        }
    }

    /// <summary>A token is exactly 43 base64url characters; anything else never reaches the file.</summary>
    public static bool IsWellFormed(string? token) =>
        token is { Length: TokenLength } && token.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');

    private static bool Works(StoredShare share, DateTimeOffset at) => share.RevokedAt is null && (share.ExpiresAt is null || share.ExpiresAt > at);

    /// <summary>Closed links are kept a month (so a revoked link's history is not lost at once), then dropped.</summary>
    private static IEnumerable<StoredShare> Pruned(IEnumerable<StoredShare> shares, DateTimeOffset at) =>
        shares.Where(s => Works(s, at) || (s.RevokedAt ?? s.ExpiresAt ?? at) > at - KeepClosed);

    private static NoteShare View(StoredShare s) => new(s.Id, s.NoteId, s.Label, s.CreatedAt, s.ExpiresAt, s.Opens, s.LastOpenedAt, s.Folder, s.IncludeSubfolders);

    // Library paths are matched without regard to case, like the library itself.
    private static bool SameFolder(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool Within(string folder, string? gone) =>
        gone is not null && (SameFolder(folder, gone) || folder.StartsWith(gone.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase));

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token))).ToLowerInvariant();

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private ShareDocument Load()
    {
        var document = storage.Read() ?? new(1, []);
        if (document is not { SchemaVersion: 1, Shares: not null }) throw new InvalidDataException("The share link file has an unsupported schema.");
        if (File.Exists(ClosingFile))
            foreach (var line in File.ReadAllLines(ClosingFile))
                if (Guid.TryParse(line, out var id)) closing.Add(id);
        if (closing.Count == 0) return document;
        var at = now();
        return document with { Shares = [.. document.Shares.Select(s => closing.Contains(s.Id) && s.RevokedAt is null ? s with { RevokedAt = at } : s)] };
    }

    // Every document written came from Load, so a write that succeeds has recorded every pending closure.
    private void Write(ShareDocument document)
    {
        storage.Write(document);
        closing.Clear();
        // The share file now holds every closure the side file lists, so a side file that can't be removed yet is harmless:
        // the next load folds it in again and the next write tries again.
        try { File.Delete(ClosingFile); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}

// Folder links were added without a schema bump. A folder link is written without a noteId at all (never "noteId": null,
// which the older build's non-nullable Guid would refuse, and with it the whole file), so an older build reads it as a
// link to the empty note id, which opens nothing.
/// <summary>A link as it's kept: with the hash of its token, never the token.</summary>
public sealed record StoredShare(Guid Id, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? NoteId, string? Label, string TokenHash, DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt, int Opens, DateTimeOffset? LastOpenedAt, string? Folder = null, bool IncludeSubfolders = false);

/// <summary>Every link the server keeps, open and recently closed: the share link file's contents.</summary>
public sealed record ShareDocument(int SchemaVersion, IReadOnlyList<StoredShare> Shares);

/// <summary>Where the share links are kept, as one document: in their file, or in the database.</summary>
public interface IShareFile
{
    /// <summary>The links, or null when none were ever kept.</summary>
    ShareDocument? Read();

    void Write(ShareDocument document);
}

/// <summary>The share link file, beside the device file, outside the library.</summary>
public sealed class ShareFile(string file) : IShareFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string file = Path.GetFullPath(file);

    public ShareDocument? Read() => File.Exists(file) ? JsonSerializer.Deserialize<ShareDocument>(File.ReadAllText(file), Json) : null;

    public void Write(ShareDocument document)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(document, Json));
        File.Move(temporary, file, overwrite: true);
    }
}
