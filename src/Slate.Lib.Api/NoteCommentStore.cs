using System.Text;
using System.Text.Json;
using Slate.Lib.Core;

namespace Slate.Lib.Api;

/// <summary>
/// Reader comments and questions, kept beside notes in <c>.slate/comments/{noteId}.json</c>. Files are keyed by the
/// stable note UUID, so threads follow a note through renames and moves, and they are committed and synchronized with
/// the Library like notes. The note's Markdown is never changed. Files are read on demand, so a Git import is picked
/// up without a cache to invalidate.
/// </summary>
public sealed class NoteCommentStore(LibraryPaths paths, ILibraryStore library, GitSyncService? git = null, ICommentFiles? commentStorage = null)
{
    public const string RelativeDirectory = ".slate/comments";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Lock gate = new();
    // Where each note's comments are kept: its file (the default), or the database (phase 3, step 8 of docs/STORAGE.md),
    // which writes each change through to the file. What a change does is decided here either way.
    private readonly ICommentFiles storage = commentStorage ?? new CommentFiles(paths, git);

    /// <summary>The time a comment change records, to the microsecond, which is what the database keeps.</summary>
    internal static DateTimeOffset Now()
    {
        var now = DateTimeOffset.UtcNow;
        return now.AddTicks(-(now.UtcTicks % 10));
    }

    /// <summary>
    /// A comment file as the database keeps it: every time in UTC and to the microsecond. Files written before the database
    /// kept comments can hold finer times, so files and database copies are compared in this form.
    /// </summary>
    internal static NoteCommentFile Normalize(NoteCommentFile file)
    {
        static DateTimeOffset Time(DateTimeOffset value) { var utc = value.ToUniversalTime(); return utc.AddTicks(-(utc.UtcTicks % 10)); }
        static DateTimeOffset? Maybe(DateTimeOffset? value) => value is { } time ? Time(time) : null;
        return file with
        {
            Threads = [.. file.Threads.Select(thread => thread with
            {
                CreatedAt = Time(thread.CreatedAt), UpdatedAt = Time(thread.UpdatedAt), ResolvedAt = Maybe(thread.ResolvedAt), HiddenAt = Maybe(thread.HiddenAt),
                Comments = [.. thread.Comments.Select(comment => comment with { CreatedAt = Time(comment.CreatedAt) })],
            })],
        };
    }

    /// <summary>Whether two copies of a note's comments hold the same thing, once both are in the database's form.</summary>
    internal static bool Same(NoteCommentFile a, NoteCommentFile b) => Serialize(Normalize(a)) == Serialize(Normalize(b));

    public static bool IsCommentPath(string relative) =>
        relative.StartsWith(RelativeDirectory + "/", StringComparison.Ordinal) &&
        relative.EndsWith(".json", StringComparison.Ordinal) &&
        relative.Count(c => c == '/') == 2 &&
        Guid.TryParseExact(relative[(RelativeDirectory.Length + 1)..^5], "D", out var id) && id != Guid.Empty &&
        relative[(RelativeDirectory.Length + 1)..^5] == id.ToString("D");

    /// <summary>Comment files present on disk, as library-relative paths, for Git staging.</summary>
    public static IEnumerable<string> Discover(string root)
    {
        var directory = Path.Combine(root, ".slate", "comments");
        if (!Directory.Exists(directory)) yield break;
        LibraryPaths.RejectLink(directory);
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            var relative = RelativeDirectory + "/" + Path.GetFileName(file);
            if (IsCommentPath(relative)) yield return relative;
        }
    }

    /// <summary>Parses and validates a comment file, as stored on disk or arriving in a Git import.</summary>
    public static NoteCommentFile Parse(string json, Guid expectedNoteId)
    {
        if (Encoding.UTF8.GetByteCount(json) > CommentLimits.MaxFileBytes) throw new InvalidDataException("A comment file exceeds 1 MiB.");
        NoteCommentFile? file;
        try { file = JsonSerializer.Deserialize<NoteCommentFile>(json, Json); }
        catch (JsonException exception) { throw new InvalidDataException("A comment file is not valid JSON.", exception); }
        if (file is null || file.SchemaVersion != CommentLimits.SchemaVersion || file.NoteId != expectedNoteId || file.Threads is null)
            throw new InvalidDataException("A comment file has an unsupported schema or the wrong note identity.");
        if (file.Threads.Count > CommentLimits.MaxThreadsPerNote) throw new InvalidDataException("A comment file has too many threads.");
        foreach (var thread in file.Threads)
        {
            if (thread is null || thread.Id == Guid.Empty || thread.Anchor is null || thread.Comments is null || thread.Comments.Count is 0 or > CommentLimits.MaxCommentsPerThread)
                throw new InvalidDataException("A comment thread is invalid.");
            ValidateAnchor(thread.Anchor);
            if (thread.Status is not (CommentThread.Open or CommentThread.Resolved)) throw new InvalidDataException("A comment thread has an unknown status.");
            foreach (var comment in thread.Comments)
            {
                if (comment is null || comment.Id == Guid.Empty || comment.Body is null || comment.Body.Length > CommentLimits.MaxBodyCharacters || comment.Author is null)
                    throw new InvalidDataException("A comment is invalid.");
                ValidateAuthor(comment.Author);
            }
        }
        return file;
    }

    public NoteCommentsView Read(Guid noteId)
    {
        var note = library.Read(noteId);
        lock (gate) return View(note, Load(noteId));
    }

    public CommentThreadView Create(Guid noteId, CreateCommentThreadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var anchor = NormalizeAnchor(request.Anchor ?? throw new ArgumentException("An anchor is required."));
        var body = Body(request.Body);
        var author = Author(request.Author);
        var note = library.Read(noteId);
        lock (gate)
        {
            var file = Load(noteId);
            if (file.Threads.Count >= CommentLimits.MaxThreadsPerNote) throw new LibraryConflictException("This note has reached its comment limit.");
            var now = Now();
            var thread = new CommentThread(Guid.NewGuid(), anchor, CommentThread.Open, now, now, null, [new(Guid.NewGuid(), author, body, now)]);
            Save(file with { Threads = [.. file.Threads, thread] });
            return View(note, thread);
        }
    }

    public CommentThreadView Reply(Guid noteId, Guid threadId, ReplyToCommentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var body = Body(request.Body, allowEmpty: request.LinkedNoteId is not null);
        var author = Author(request.Author);
        var note = library.Read(noteId);
        CommentLinkedNote? linked = null;
        if (request.LinkedNoteId is { } linkedId)
        {
            var target = library.Read(linkedId);
            linked = new(target.Id, target.Title.Replace("\0", "", StringComparison.Ordinal), target.Path);
        }
        lock (gate)
        {
            var file = Load(noteId);
            var thread = Find(file, threadId);
            if (thread.Comments.Count >= CommentLimits.MaxCommentsPerThread) throw new LibraryConflictException("This thread has reached its reply limit.");
            var now = Now();
            var updated = thread with
            {
                Comments = [.. thread.Comments, new(Guid.NewGuid(), author, body, now, linked)],
                UpdatedAt = now,
                // The owner replying again reopens a resolved thread; an agent reply never resolves on its own.
                Status = author.Kind == CommentAuthor.User ? CommentThread.Open : thread.Status,
                ResolvedAt = author.Kind == CommentAuthor.User ? null : thread.ResolvedAt,
                Hidden = author.Kind == CommentAuthor.User ? false : thread.Hidden,
                HiddenAt = author.Kind == CommentAuthor.User ? null : thread.HiddenAt
            };
            Save(Replace(file, updated));
            return View(note, updated);
        }
    }

    public CommentThreadView SetStatus(Guid noteId, Guid threadId, CommentThreadStatusRequest request)
    {
        var status = request?.Status;
        if (status is not (CommentThread.Open or CommentThread.Resolved)) throw new ArgumentException("Status must be open or resolved.");
        var note = library.Read(noteId);
        lock (gate)
        {
            var file = Load(noteId);
            var thread = Find(file, threadId);
            var now = Now();
            var updated = thread with { Status = status, UpdatedAt = now, ResolvedAt = status == CommentThread.Resolved ? now : null };
            Save(Replace(file, updated));
            return View(note, updated);
        }
    }

    /// <summary>Hides or shows a thread. Hiding is the owner's choice; resolving a thread never hides it.</summary>
    public CommentThreadView SetHidden(Guid noteId, Guid threadId, CommentThreadVisibilityRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var note = library.Read(noteId);
        lock (gate)
        {
            var file = Load(noteId);
            var thread = Find(file, threadId);
            var updated = thread with { Hidden = request.Hidden, HiddenAt = request.Hidden ? Now() : null };
            Save(Replace(file, updated));
            return View(note, updated);
        }
    }

    /// <summary>Deletes one comment. Deleting a thread's first comment deletes the whole thread.</summary>
    public void DeleteComment(Guid noteId, Guid threadId, Guid commentId)
    {
        library.Read(noteId);
        lock (gate)
        {
            var file = Load(noteId);
            var thread = Find(file, threadId);
            var index = thread.Comments.ToList().FindIndex(comment => comment.Id == commentId);
            if (index < 0) throw new FileNotFoundException("The comment does not exist.");
            if (index == 0) Save(file with { Threads = file.Threads.Where(item => item.Id != threadId).ToArray() });
            else Save(Replace(file, thread with { Comments = thread.Comments.Where(comment => comment.Id != commentId).ToArray(), UpdatedAt = Now() }));
        }
    }

    /// <summary>Threads across the whole library, newest activity first, optionally only those waiting for an answer.</summary>
    public CommentInboxPage Inbox(string? status, bool awaitingReply, int page)
    {
        if (page < 0 || page > 10_000) throw new ArgumentException("Invalid page.");
        status = string.IsNullOrWhiteSpace(status) ? CommentThread.Open : status;
        if (status is not (CommentThread.Open or CommentThread.Resolved or "all")) throw new ArgumentException("Status must be open, resolved, or all.");
        var items = new List<CommentInboxItem>();
        lock (gate)
        {
            foreach (var noteId in storage.NoteIds())
            {
                LibraryNote note;
                try { note = library.Read(noteId); }
                catch (FileNotFoundException) { continue; } // The note was deleted; its comments stay in history only.
                foreach (var thread in Load(noteId).Threads)
                {
                    var view = View(note, thread);
                    if (status != "all" && view.Status != status) continue;
                    if (awaitingReply && !view.AwaitingReply) continue;
                    items.Add(new(note.Id, note.Title, note.Path, view));
                }
            }
        }
        var ordered = items.OrderByDescending(item => item.Thread.UpdatedAt).ToArray();
        var offset = page * CommentLimits.InboxPageSize;
        return new(ordered.Skip(offset).Take(CommentLimits.InboxPageSize).ToArray(), ordered.Length,
            offset + CommentLimits.InboxPageSize < ordered.Length ? page + 1 : null);
    }

    private NoteCommentsView View(LibraryNote note, NoteCommentFile file) =>
        new(note.Id, note.Title, note.Path, note.Revision, file.Threads.Select(thread => View(note, thread)).ToArray());

    private CommentThreadView View(LibraryNote note, CommentThread thread)
    {
        var location = thread.Anchor.Kind == CommentAnchor.Text ? CommentAnchors.Locate(note.Markdown, thread.Anchor) : null;
        var state = thread.Anchor.Kind == CommentAnchor.Page ? "page" : location is null ? "detached" : "anchored";
        var comments = thread.Comments.Select(RefreshLink).ToArray();
        var awaiting = thread.Status == CommentThread.Open && !thread.Hidden && comments[^1].Author.Kind == CommentAuthor.User;
        return new(thread.Id, thread.Anchor, thread.Status, thread.CreatedAt, thread.UpdatedAt, thread.ResolvedAt, comments, state, location?.Line, location?.Context, awaiting, thread.Hidden);
    }

    /// <summary>Linked answer notes may have been renamed or moved since they were linked; show where they are now.</summary>
    private NoteComment RefreshLink(NoteComment comment)
    {
        if (comment.LinkedNote is not { } linked) return comment;
        try { var target = library.Read(linked.NoteId); return comment with { LinkedNote = new(target.Id, target.Title, target.Path) }; }
        catch (FileNotFoundException) { return comment; }
    }

    private static CommentThread Find(NoteCommentFile file, Guid threadId) =>
        file.Threads.FirstOrDefault(thread => thread.Id == threadId) ?? throw new FileNotFoundException("The comment thread does not exist.");

    private static NoteCommentFile Replace(NoteCommentFile file, CommentThread updated) =>
        file with { Threads = file.Threads.Select(thread => thread.Id == updated.Id ? updated : thread).ToArray() };

    private NoteCommentFile Load(Guid noteId) => storage.Load(noteId);

    private void Save(NoteCommentFile file)
    {
        if (Utf8.GetByteCount(Serialize(file)) > CommentLimits.MaxFileBytes) throw new LibraryConflictException("This note's comments exceed the storage limit.");
        storage.Save(file);
    }

    /// <summary>A comment file's JSON, exactly as it's written to disk.</summary>
    public static string Serialize(NoteCommentFile file) => JsonSerializer.Serialize(file, Json) + "\n";

    private static string Body(string? value, bool allowEmpty = false)
    {
        // A NUL character can't be kept in the database (or shown), so it's dropped.
        var body = (value ?? "").Replace("\0", "", StringComparison.Ordinal).Trim().Replace("\r\n", "\n");
        if (body.Length == 0 && !allowEmpty) throw new ArgumentException("A comment needs text.");
        if (body.Length > CommentLimits.MaxBodyCharacters) throw new ArgumentException($"A comment is limited to {CommentLimits.MaxBodyCharacters} characters.");
        return body;
    }

    private static CommentAuthor Author(CommentAuthor? author)
    {
        if (author is null) return new(CommentAuthor.User, "You");
        var name = (author.Name ?? "").Trim();
        var normalized = new CommentAuthor(author.Kind, name.Length == 0 ? author.Kind == CommentAuthor.Agent ? "Assistant" : "You" : name);
        ValidateAuthor(normalized);
        return normalized;
    }

    private static void ValidateAuthor(CommentAuthor author)
    {
        if (author.Kind is not (CommentAuthor.User or CommentAuthor.Agent)) throw new ArgumentException("Author kind must be user or agent.");
        if (string.IsNullOrWhiteSpace(author.Name) || author.Name.Length > CommentLimits.MaxAuthorNameCharacters || author.Name.Any(char.IsControl))
            throw new ArgumentException("Author name is invalid.");
    }

    private static CommentAnchor NormalizeAnchor(CommentAnchor anchor)
    {
        if (anchor.Kind == CommentAnchor.Page) return new(CommentAnchor.Page);
        if (anchor.Kind != CommentAnchor.Text) throw new ArgumentException("Anchor kind must be page or text.");
        var exact = (anchor.Exact ?? "").Replace("\0", "", StringComparison.Ordinal).Trim();
        if (exact.Length == 0) throw new ArgumentException("A text anchor needs the selected passage.");
        if (exact.Length > CommentLimits.MaxQuoteCharacters) throw new ArgumentException($"A selected passage is limited to {CommentLimits.MaxQuoteCharacters} characters.");
        var prefix = (anchor.Prefix ?? "").Replace("\0", "", StringComparison.Ordinal); var suffix = (anchor.Suffix ?? "").Replace("\0", "", StringComparison.Ordinal);
        if (prefix.Length > CommentLimits.MaxContextCharacters) prefix = prefix[^CommentLimits.MaxContextCharacters..];
        if (suffix.Length > CommentLimits.MaxContextCharacters) suffix = suffix[..CommentLimits.MaxContextCharacters];
        return new(CommentAnchor.Text, exact, prefix, suffix);
    }

    private static void ValidateAnchor(CommentAnchor anchor)
    {
        if (anchor.Kind == CommentAnchor.Page) return;
        if (anchor.Kind != CommentAnchor.Text || string.IsNullOrWhiteSpace(anchor.Exact) || anchor.Exact.Length > CommentLimits.MaxQuoteCharacters ||
            (anchor.Prefix?.Length ?? 0) > CommentLimits.MaxContextCharacters || (anchor.Suffix?.Length ?? 0) > CommentLimits.MaxContextCharacters)
            throw new InvalidDataException("A comment anchor is invalid.");
    }
}

/// <summary>Where each note's comments are kept, as whole comment files: on disk, or in the database.</summary>
public interface ICommentFiles
{
    /// <summary>A note's comments; none yet is an empty file.</summary>
    NoteCommentFile Load(Guid noteId);

    /// <summary>Replaces a note's comments. The size limit has been checked.</summary>
    void Save(NoteCommentFile file);

    /// <summary>The notes that have comments kept.</summary>
    IEnumerable<Guid> NoteIds();
}

/// <summary>Comments in <c>.slate/comments/{noteId}.json</c>, beside the notes, committed to Git with them.</summary>
public sealed class CommentFiles(LibraryPaths paths, GitSyncService? git = null) : ICommentFiles
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public IEnumerable<Guid> NoteIds() =>
        NoteCommentStore.Discover(paths.Root).Select(relative => Guid.Parse(relative[(NoteCommentStore.RelativeDirectory.Length + 1)..^5]));

    /// <summary>
    /// Every comment file, as the copy into the database reads them. A comment folder that's there but can't be read is
    /// an error, never taken for none (which would have the copy remove every comment from the database).
    /// </summary>
    public IReadOnlyList<NoteCommentFile> All()
    {
        var directory = Path.Combine(paths.Root, ".slate", "comments");
        if (!Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(Path.Combine(paths.Root, ".slate")).Any(entry => Path.GetFileName(entry) == "comments"))
            throw new IOException("The comment folder can't be read.");
        return [.. NoteIds().Select(Load)];
    }

    /// <summary>
    /// Changes whenever a comment file is added, removed or rewritten (by Slate, a Git import or a hand edit), so the copy
    /// into the database can tell when to run again without reading every file.
    /// </summary>
    public string Version()
    {
        var hash = new HashCode();
        var count = 0;
        foreach (var relative in NoteCommentStore.Discover(paths.Root).Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(Path.Combine(paths.Root, relative));
            hash.Add(relative);
            hash.Add(info.Exists ? info.Length : -1);
            hash.Add(info.Exists ? info.LastWriteTimeUtc.Ticks : 0);
            count++;
        }
        return count + ":" + hash.ToHashCode().ToString("x8");
    }

    private string FilePath(Guid noteId)
    {
        var directory = Path.Combine(paths.Root, ".slate", "comments");
        LibraryPaths.RejectLink(Path.Combine(paths.Root, ".slate"));
        LibraryPaths.RejectLink(directory);
        var file = Path.Combine(directory, noteId.ToString("D") + ".json");
        LibraryPaths.RejectLink(file);
        return file;
    }

    /// <summary>The file's JSON as it is on disk, or null if there's none.</summary>
    internal string? ReadRaw(Guid noteId)
    {
        var file = FilePath(noteId);
        if (!File.Exists(file)) return null;
        var bytes = File.ReadAllBytes(file);
        if (bytes.Length > CommentLimits.MaxFileBytes) throw new InvalidDataException("A comment file exceeds 1 MiB.");
        try { return Utf8.GetString(bytes); }
        catch (DecoderFallbackException exception) { throw new InvalidDataException("A comment file must be UTF-8.", exception); }
    }

    public NoteCommentFile Load(Guid noteId) =>
        ReadRaw(noteId) is { } json ? NoteCommentStore.Parse(json, noteId) : new(CommentLimits.SchemaVersion, noteId, []);

    public void Save(NoteCommentFile file)
    {
        var json = NoteCommentStore.Serialize(file);
        var destination = FilePath(file.NoteId);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = Path.Combine(Path.GetDirectoryName(destination)!, ".slate-tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Utf8.GetBytes(json));
                stream.Flush(true);
            }
            File.Move(temp, destination, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        git?.MarkPending();
    }
}
