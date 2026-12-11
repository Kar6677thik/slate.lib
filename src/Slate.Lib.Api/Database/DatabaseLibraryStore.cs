using System.Globalization;
using System.Text;
using Npgsql;
using Slate.Lib.Core;

namespace Slate.Lib.Api.Database;

/// <summary>
/// The library served from the database (phase 3 of docs/STORAGE.md). Reads come from the database. Notes and folders
/// are created, saved, renamed, moved, copied and deleted there, each change in one transaction that also records the
/// note's new version, and each is then written through to the Markdown files (<see cref="LibraryStore.Export"/>), so Git,
/// search and links follow; those reads still come from the file store. Replay and the note workflows run the file
/// store's own code (<see cref="NoteWorkflows"/>) against this store; bulk operations and attachment cleanup are made here.
/// A refresh after the files change outside Slate (a Git pull) still goes through the file store and calls
/// <c>afterWrite</c> so the database catches up. Every answer has to match the file store's, which the contract suite
/// (LibraryStoreContract) and the mirror's read check enforce.
/// </summary>
public sealed class DatabaseLibraryStore(NpgsqlDataSource source, LibraryPaths paths, LibraryStore files, Action afterWrite, AssetStore? assets = null) : ILibraryStore
{
    private const int PageSize = 100;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly IReadOnlyList<FileChange> NoFiles = [];
    private long exportFailures;
    // A change reached the database but not the files, and no export check has caught them up since. Which changes
    // those were isn't kept across a restart, so until the first full check the files count as behind.
    private volatile bool behind = true;

    public Guid LibraryId => files.LibraryId;
    /// <summary>The comment storage serving beside this store; a refresh waits for its unwritten files too.</summary>
    public DatabaseCommentFiles? Comments { get; set; }
    /// <summary>The file store this store writes through to.</summary>
    internal LibraryStore Files => files;
    public string LibraryVersion => files.LibraryVersion;
    public event Action<string?>? FoldersChanged { add => files.FoldersChanged += value; remove => files.FoldersChanged -= value; }

    /// <summary>
    /// How many changes were committed to the database but couldn't be written through to the files. The change stands
    /// (the database is the source); the files catch up when the export verifier (a later step) rewrites them.
    /// </summary>
    public long ExportFailures => Interlocked.Read(ref exportFailures);

    /// <summary>
    /// The export check (step 7 of docs/STORAGE.md): makes the Markdown files hold what the database does, after a change
    /// whose write-through failed or an edit made to the files by hand. Each folder the database has is made; each note is
    /// written where the database puts it, with its exact source, moved there first if the files hold it elsewhere. Every
    /// repair is its own change to the files, so one that can't be made (a different note in the way, say) is counted and
    /// the rest still go ahead. Nothing on disk is ever deleted: a note or folder the database doesn't have is reported, not
    /// removed, since it may hold work the database never saw. The exception is a note the database had and deleted (its
    /// versions are kept): its file is what a delete whose write-through failed left behind, and it's removed. Runs under
    /// the writer lock, so no change interleaves.
    /// </summary>
    public ExportCheck VerifyExport() => VerifyExport(null);

    /// <summary>The files were found to hold what the database does (the first switch compares them), so none are behind.</summary>
    internal void Verified() => behind = false;

    /// <param name="leave">Relative paths left as the files hold them: a Git import's changes, about to be taken in.</param>
    private ExportCheck VerifyExport(IReadOnlySet<string>? leave) => files.WithWriterLock(() =>
    {
        List<string> folders;
        List<LibraryNote> notes;
        HashSet<Guid> deleted;
        using (var connection = source.OpenConnection())
        using (var transaction = connection.BeginTransaction(System.Data.IsolationLevel.RepeatableRead))
        {
            var tx = new Transaction(connection, transaction, assets);
            folders = tx.Rows("select path from folders", r => r.GetString(0));
            notes = tx.AllNotes();
            deleted = [.. tx.Rows("select distinct v.item_id from item_versions v where not exists (select 1 from items i where i.id = v.item_id)", r => r.GetGuid(0))];
            transaction.Commit();
        }
        // The files as they are now, not as this store last saw them.
        files.Refresh();
        var disk = files.Snapshot();
        int rewritten = 0, failed = 0;
        void Repair(params FileChange[] changes)
        {
            try { files.Export(changes); rewritten++; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or LibraryConflictException) { failed++; }
        }

        var onDisk = disk.Folders.ToHashSet(StringComparer.Ordinal);
        var present = new List<string>();
        // Parents first, so each folder is made inside the one above it.
        foreach (var folder in folders.OrderBy(path => path.Count(c => c == '/')).ThenBy(path => path, StringComparer.Ordinal))
        {
            if (onDisk.Remove(folder)) { present.Add(folder); continue; }
            // Before a Git import, a folder Git emptied or removed is left as Git has it: it mustn't come back with the
            // import. Any other folder the files are missing is one whose write-through failed, and is made.
            if (leave is not null && leave.Any(path => path.StartsWith(folder + "/", StringComparison.Ordinal))) continue;
            // The same folder spelled another way, where the volume ignores case, can't be put right by making it again.
            if (Directory.Exists(paths.Resolve(folder))) { failed++; continue; }
            Repair(new FileChange.AddFolder(folder));
        }

        var held = disk.Notes.ToDictionary(note => note.Id);
        bool Left(string path) => leave?.Contains(path) == true;
        foreach (var note in notes.OrderBy(note => note.Path, StringComparer.Ordinal))
        {
            if (held.TryGetValue(note.Id, out var left) && (Left(left.Path) || Left(note.Path)) || Left(note.Path)) { held.Remove(note.Id); continue; }
            if (!held.Remove(note.Id, out var copy)) { Repair(new FileChange.WriteNote(note.Id, note.Path, note.Markdown)); continue; }
            var moved = !string.Equals(copy.Path, note.Path, StringComparison.Ordinal);
            if (!moved && copy.Source == note.Markdown) continue;
            var changes = new List<FileChange>();
            if (moved) changes.Add(new FileChange.MoveItem(copy.Path, note.Path, note.Id));
            if (copy.Source != note.Markdown) changes.Add(new FileChange.WriteNote(note.Id, note.Path, note.Markdown));
            Repair([.. changes]);
        }
        // An empty folder is kept in Git only by its marker, which an export that stopped partway may not have written.
        // Checked once the notes are back where they belong, so a folder emptied only for now isn't given one.
        foreach (var folder in leave is null ? present : [])
        {
            var full = paths.Resolve(folder);
            if (!File.Exists(Path.Combine(full, ".gitkeep")) && Directory.Exists(full) && !Directory.EnumerateFileSystemEntries(full).Any())
                Repair(new FileChange.AddFolder(folder));
        }
        foreach (var stale in held.Values.Where(note => deleted.Contains(note.Id) && !Left(note.Path)).ToList())
        {
            Repair(new FileChange.DeleteItem(stale.Path, stale.Id, false));
            held.Remove(stale.Id);
        }
        var extra = held.Values.Select(note => note.Path).Concat(onDisk).Order(StringComparer.Ordinal).ToList();
        if (failed == 0 && leave is null) behind = false;
        return new ExportCheck(notes.Count + folders.Count, rewritten, failed, extra);
    });

    public int NoteCount => (int)Scalar<long>("select count(*) from items where kind = 'note'", []);

    public FolderPage List(string relative, int page)
    {
        if (page < 0 || page > 1_000_000) throw new ArgumentException("Invalid page.");
        paths.Resolve(relative, true);
        if (relative.Length > 0 && !HasFolder(relative)) throw new DirectoryNotFoundException();
        var entries = new List<LibraryEntry>();
        // Children are named under the path as asked for, which is how the file store names them too.
        using (var command = Command("""
            select regexp_replace(path, '^.*/', ''), path, true, null::uuid, null::text from folders
            where lower(case when strpos(path, '/') = 0 then '' else regexp_replace(path, '/[^/]*$', '') end) = lower(@folder)
            union all
            select regexp_replace(path, '^.*/', ''), path, false, id, title from items where kind = 'note' and lower(folder) = lower(@folder)
            """, ("folder", relative)))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                var stored = reader.GetString(1);
                if (!string.Equals(Parent(stored), relative, LibraryStore.PathComparison)) continue;
                var name = reader.GetString(0);
                if (name.StartsWith('.')) continue;
                entries.Add(new(name, Join(relative, name), reader.GetBoolean(2), reader.IsDBNull(3) ? null : reader.GetGuid(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
            }
        var ordered = entries.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var offset = page * PageSize;
        return new(relative, ordered.Skip(offset).Take(PageSize).ToArray(), offset + PageSize < ordered.Length ? page + 1 : null);
    }

    public LibraryNote Read(Guid id)
    {
        using var command = Command("select path, title, body from items where id = @id and kind = 'note'", ("id", id));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new FileNotFoundException();
        var (path, body) = (reader.GetString(0), reader.GetString(2));
        return new(id, path, reader.GetString(1), body, LibraryStore.Revision(id, path, body));
    }

    public LibraryNote ReadPath(string relative)
    {
        if (!Path.GetExtension(relative).Equals(".md", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Only Markdown notes can be read.");
        paths.Resolve(relative);
        if (Find(relative) is { } note) return note;
        // A folder on the way that isn't there is a missing folder, as on disk; either way the API answers 404.
        var parent = Parent(relative);
        if (parent.Length > 0 && !HasFolder(parent)) throw new DirectoryNotFoundException();
        throw new FileNotFoundException();
    }

    // The path as asked for, as the file store answers it, but the revision of the note as stored: where case doesn't
    // matter (Windows) a differently-cased path still names the same note and revision, so a save with it is accepted.
    private LibraryNote? Find(string relative)
    {
        using var command = Command("select id, path, title, body from items where kind = 'note' and lower(path) = lower(@path)", ("path", relative));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (!string.Equals(reader.GetString(1), relative, LibraryStore.PathComparison)) continue;
            var (id, body) = (reader.GetGuid(0), reader.GetString(3));
            return new(id, relative, reader.GetString(2), body, LibraryStore.Revision(id, reader.GetString(1), body));
        }
        return null;
    }

    public bool ContainsNote(Guid id) => Scalar<bool>("select exists (select 1 from items where id = @id and kind = 'note')", [("id", id)]);

    public bool FolderExists(string relative)
    {
        paths.Resolve(relative);
        return HasFolder(relative);
    }

    public IReadOnlyList<LibraryEntry> NotesIn(string folder, bool includeSubfolders)
    {
        var prefix = folder + "/";
        var found = new List<LibraryEntry>();
        using (var command = Command("select id, path, title from items where kind = 'note' and starts_with(lower(path), lower(@prefix))", ("prefix", prefix)))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                var path = reader.GetString(1);
                if (!path.StartsWith(prefix, LibraryStore.PathComparison)) continue;
                if (!includeSubfolders && path.IndexOf('/', prefix.Length) >= 0) continue;
                found.Add(new(Path.GetFileName(path), path, false, reader.GetGuid(0), reader.GetString(2)));
            }
        return [.. found.OrderBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Every note at a path: the note itself, or all notes under a folder. From the database, so what a change committed
    /// (the notes a copy made, say) is what's reported, even if writing them to the files failed.
    /// </summary>
    public IReadOnlyList<LibraryNote> NotesAt(string relative)
    {
        paths.Resolve(relative, true);
        if (relative.Length == 0) return AllNotes();
        if (Find(relative) is { } note) return [note];
        if (!HasFolder(relative)) return [];
        var prefix = relative + "/";
        var found = new List<LibraryNote>();
        using var command = Command("select id, path, title, body from items where kind = 'note' and starts_with(lower(path), lower(@prefix))", ("prefix", prefix));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var (id, path, body) = (reader.GetGuid(0), reader.GetString(1), reader.GetString(3));
            if (path.StartsWith(prefix, LibraryStore.PathComparison)) found.Add(new(id, path, reader.GetString(2), body, LibraryStore.Revision(id, path, body)));
        }
        return [.. found.OrderBy(note => note.Path, StringComparer.Ordinal)];
    }

    public IReadOnlyList<LibraryNote> AllNotes()
    {
        var notes = new List<LibraryNote>();
        using var command = Command("select id, path, title, body from items where kind = 'note'");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var (id, path, body) = (reader.GetGuid(0), reader.GetString(1), reader.GetString(3));
            notes.Add(new(id, path, reader.GetString(2), body, LibraryStore.Revision(id, path, body)));
        }
        return notes;
    }

    // Still answered by the file store, which every change is written through to: snapshots feed the copy itself, and
    // details, search, links and attachments move in later steps.
    public LibrarySnapshot Snapshot() => files.Snapshot();
    public ItemDetails Details(string relative) => files.Details(relative);
    public SearchPage Search(string query, int page, int pageSize) => files.Search(query, page, pageSize);
    public SearchPage SmartView(string view, int page, int pageSize) => files.SmartView(view, page, pageSize);
    public NoteLinks Links(Guid id) => files.Links(id);
    public LinkIssuePage LinkIssues(int page) => files.LinkIssues(page);
    public AssetPage ListAssets(int page, bool unreferenced) => files.ListAssets(page, unreferenced);
    public AssetReferencePage AssetNotes(Guid id, int page) => files.AssetNotes(id, page);
    public T WithWriterLock<T>(Func<T> action) => files.WithWriterLock(action);

    // The files changing outside Slate (a Git pull or restore): the file store rereads them and the copy catches up, even
    // after a refresh that failed partway, until Git writes to the database.
    /// <summary>
    /// Rereads the files and takes them into the database. While a change the database holds hasn't reached the files
    /// (its write-through failed and no export check has caught up yet), that would put the older file back over it, so
    /// the refresh is refused until the export check has run. A Git import isn't refused: its changes have to be taken in.
    /// </summary>
    public void Refresh() => files.WithWriterLock(() =>
    {
        // Checked under the writer lock and the comment storage's lock (the order the import takes them), so neither a
        // note nor a comment whose write-through fails can land between the check and the import.
        int Guarded()
        {
            if (behind || Comments?.Behind == true)
                throw new LibraryConflictException("Some changes saved in the library haven't reached its files yet; the export check catches them up within a minute. Refresh again then.");
            return Delegate(() => { files.Refresh(); return 0; });
        }
        if (Comments is { } comments)
            lock (comments.Lock) return Guarded();
        return Guarded();
    });

    /// <summary>
    /// Takes in what a Git import changed. Changes the database holds that never reached the files are written to them
    /// first, except where Git just changed the same file, so the import (which reads every file) doesn't undo them.
    /// One that still can't be written is logged by the export check's count; the import goes ahead, since Git's
    /// changes are already in the files.
    /// </summary>
    public void RefreshAfterGitImport(IReadOnlyList<string> changedPaths) => files.WithWriterLock(() =>
    {
        try { files.RefreshAfterGitImport(changedPaths); }
        finally
        {
            if (GitImport is { } import) import(changedPaths);
            else afterWrite();
        }
        return 0;
    });

    /// <summary>Takes a Git import into the database, leaving the paths it changed as Git has them (FileImport.Run).</summary>
    public Action<IReadOnlyCollection<string>>? GitImport { get; set; }

    /// <summary>
    /// Writes to the files what the database holds that they missed, except at the paths given; false if anything still
    /// couldn't be written. Folders are left as the files have them. Called by the import, under its locks.
    /// </summary>
    /// After a restart nothing records which changes those were, so the whole library is checked (the files count as behind
    /// until a full check has run).
    internal bool CatchUpBeforeImport(IReadOnlySet<string> leave)
    {
        var caughtUp = true;
        if (behind)
        {
            try { caughtUp = VerifyExport(leave).Failed == 0; }
            catch (Exception exception) when (exception is not OperationCanceledException) { caughtUp = false; }
        }
        if (Comments is { Behind: true } comments && comments.CatchUp(leave) > 0) caughtUp = false;
        return caughtUp;
    }

    private T Delegate<T>(Func<T> change)
    {
        try { return change(); }
        finally { afterWrite(); }
    }

    // Replay and the note workflows are the file store's own code, reading and saving through this store. Replay's
    // receipts stay beside the file store's operation journals (LibraryStore.Replay).
    public LibraryNote Replay(ReplayNoteRequest request) => files.Replay(request, this);
    public LibraryNote AnswerQuestion(Guid id, AnswerQuestionRequest request) => NoteWorkflows.AnswerQuestion(this, id, request);
    public CaptureAppendPreview PreviewCaptureAppend(Guid destinationId, Guid captureId) => NoteWorkflows.PreviewCaptureAppend(this, destinationId, captureId);
    public LibraryNote AppendCapture(Guid destinationId, AppendCaptureRequest request) => NoteWorkflows.AppendCapture(this, destinationId, request);
    public NoteTextPreview PreviewWikiExport(Guid id) => NoteWorkflows.PreviewWikiExport(this, id);
    public NoteTextPreview PreviewLinkRepair(Guid id, LinkRepairRequest request) => NoteWorkflows.PreviewLinkRepair(this, id, request);
    public LibraryNote ApplyWikiExport(Guid id, WikiExportRequest request) => NoteWorkflows.ApplyWikiExport(this, id, request);
    public LibraryNote ApplyLinkRepair(Guid id, LinkRepairRequest request) => NoteWorkflows.ApplyLinkRepair(this, id, request);

    /// <summary>
    /// The file store's checks (no note file uses the attachment, and it's at least a day old), and then the database's:
    /// no note it holds uses it either. Removing an attachment can't be undone, so both sources have to agree.
    /// </summary>
    public AssetCleanupPreview PreviewAssetCleanup(Guid id) => files.WithWriterLock(() =>
    {
        var preview = files.PreviewAssetCleanup(id);
        EnsureUnused(AllNotes(), id);
        return preview;
    });

    public AssetCleanupResult CleanupAsset(Guid id, AssetCleanupRequest request) => files.WithWriterLock(() =>
    {
        var store = assets ?? throw new InvalidOperationException("Attachments are unavailable.");
        // Already removed: a retry. Its row goes too, in case an earlier cleanup stopped between the two.
        if (store.IsRemoved(id)) return Change(tx => (Forget(tx, id, new AssetCleanupResult(id, 0)), NoFiles));
        if (request.LibraryVersion != LibraryVersion) throw new LibraryPreconditionException("The library changed. Preview cleanup again.");
        var preview = PreviewAssetCleanup(id);
        if (preview.Sha256 != request.Sha256) throw new LibraryPreconditionException("The attachment changed.");
        // The row goes first, in the transaction that checks no note uses it, and the file after it, still under the writer
        // lock so no save can start using it in between. Stopping between the two leaves the file, which the attachments
        // page still lists, so cleaning it up again finishes the job; the other way round would leave a row nothing shows.
        Change(tx =>
        {
            EnsureUnused(tx.AllNotes(), id);
            return (Forget(tx, id, 0), NoFiles);
        });
        return store.RemoveUnreferenced(id, request.Sha256);
    });

    private static void EnsureUnused(IEnumerable<LibraryNote> notes, Guid id)
    {
        foreach (var note in notes)
            if (AssetReferences.Extract(note.Path, note.Markdown).Contains(id)) throw new LibraryConflictException("This attachment is still referenced by a note.");
    }

    private static T Forget<T>(Transaction tx, Guid id, T result)
    {
        tx.Execute("delete from assets where id = @id", ("id", id));
        return result;
    }

    // Changes made here. Each checks what the file store checks, in the same order, so a refused change fails the same
    // way whichever store serves.

    public LibraryNote CreateNote(CreateNoteRequest request) => Change(tx => CreateNoteIn(tx, request, recovering: false));

    /// <summary>
    /// Like <see cref="CreateNote"/>, but may take back the id of a deleted note: the database keeps a deleted note's
    /// versions, comment threads and share links, and they belong to it again.
    /// </summary>
    public LibraryNote Recover(CreateNoteRequest request) => Change(tx => CreateNoteIn(tx, request, recovering: true));

    private (LibraryNote, IReadOnlyList<FileChange>) CreateNoteIn(Transaction tx, CreateNoteRequest request, bool recovering)
    {
        paths.Resolve(request.FolderPath, true);
        var folder = tx.StoredFolder(request.FolderPath) ?? throw new DirectoryNotFoundException();
        var name = request.Name.Trim();
        if (!name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) name += ".md";
        paths.ValidateName(name);
        var relative = Join(request.FolderPath, name);
        paths.Resolve(relative);
        var path = Join(folder, name);
        tx.EnsureAvailable(path);
        var id = request.Id is { } supplied && supplied != Guid.Empty ? supplied : Guid.NewGuid();
        if (tx.HasItem(id)) throw new LibraryConflictException("That note ID already exists.");
        // A deleted note's history stays, under its id. A new note taking that id would inherit it, so only recovery may.
        if (!recovering && tx.HadItem(id))
            throw new LibraryConflictException("That note ID belonged to a deleted note. Recover the note to bring it back, or create it without an ID.");
        var title = string.IsNullOrWhiteSpace(request.Title) ? Path.GetFileNameWithoutExtension(name) : request.Title.Trim();
        var markdown = string.IsNullOrWhiteSpace(request.InitialMarkdown)
            ? $"---\nid: {id:D}\n---\n\n# {title}\n\n"
            : LibraryStore.PrepareInitialMarkdown(request.InitialMarkdown, id, relative);
        LibraryStore.RejectNul(markdown);
        if (Utf8.GetByteCount(markdown) > NoteDocument.MaxBytes) throw new InvalidDataException("Markdown note exceeds 2 MiB.");
        NoteDocument.Parse(markdown, relative);
        return (tx.Save(id, path, markdown), [new FileChange.WriteNote(id, path, markdown)]);
    }

    public LibraryNote Capture(CaptureNoteRequest request) => Change(tx =>
    {
        if (request.CaptureId == Guid.Empty) throw new ArgumentException("A capture ID is required.");
        if (request.Kind is not ("quick-thought" or "share")) throw new ArgumentException("Unsupported capture kind.");
        var content = string.IsNullOrWhiteSpace(request.Content) ? null : LibraryStore.NormalizeCaptureText(request.Content, "Capture content");
        var comment = string.IsNullOrWhiteSpace(request.Comment) ? null : LibraryStore.NormalizeCaptureText(request.Comment, "Capture comment");
        var assetIds = (request.AssetIds ?? []).Distinct().ToArray();
        if (assetIds.Length > 8) throw new ArgumentException("A capture can include at most eight attachments.");
        if (content is null && comment is null && assetIds.Length == 0) throw new ArgumentException("Capture content or an attachment is required.");

        var changes = new List<FileChange>();
        const string inboxName = "inbox";
        var inbox = tx.StoredFolder(inboxName);
        if (inbox is null)
        {
            // Never beside an Inbox that differs only in case: the library treats those as one folder name.
            tx.EnsureAvailable(inboxName);
            tx.AddFolder(inboxName);
            changes.Add(new FileChange.AddFolder(inboxName));
            inbox = inboxName;
        }
        var instant = request.CapturedAt ?? DateTimeOffset.UtcNow;
        var stem = LibraryStore.Slug(content ?? comment ?? "attachment");
        var name = $"{instant:yyyy-MM-dd}-{stem}-{request.CaptureId:N}"[..Math.Min(92, 11 + stem.Length + 1 + 32)] + ".md";
        var path = Join(inbox, name);
        paths.Resolve(path);
        var assetMarkdown = assetIds.Select(id => assets?.ReadMetadata(id) ?? throw new InvalidOperationException("Assets are not configured."))
            .Select(metadata => AssetReferences.ForNote(path, metadata, metadata.OriginalFilename));
        var sections = assetMarkdown.Concat(content is null ? [] : [content]).Concat(comment is null ? [] : [comment]);
        var markdown = $"---\nid: {request.CaptureId:D}\n---\n\n{string.Join("\n\n", sections)}\n";
        if (Encoding.UTF8.GetByteCount(markdown) > NoteDocument.MaxBytes) throw new InvalidDataException("Capture exceeds 2 MiB.");

        if (tx.NoteById(request.CaptureId) is { } existing)
        {
            if (existing.Markdown == markdown) return (existing, changes);
            throw new LibraryConflictException("That capture ID already belongs to different content.");
        }
        if (tx.HasItem(request.CaptureId)) throw new LibraryConflictException("That capture ID already belongs to different content.");
        // As for any note: a deleted capture's history stays under its id, so a retry after the delete doesn't bring it back.
        if (tx.HadItem(request.CaptureId)) throw new LibraryConflictException("That capture was saved and has since been deleted.");
        tx.EnsureAvailable(path);
        var saved = tx.Save(request.CaptureId, path, markdown);
        changes.Add(new FileChange.WriteNote(request.CaptureId, path, markdown));
        return (saved, changes);
    });

    public LibraryNote Update(Guid id, UpdateNoteRequest request) => Change(tx =>
    {
        var current = tx.NoteById(id) ?? throw new FileNotFoundException();
        if (!string.Equals(current.Revision, request.Revision, StringComparison.Ordinal))
            throw new LibraryPreconditionException("The note revision is stale.");
        if (Utf8.GetByteCount(request.Markdown) > NoteDocument.MaxBytes) throw new InvalidDataException("Markdown note exceeds 2 MiB.");
        LibraryStore.RejectNul(request.Markdown);
        var parsed = NoteDocument.Parse(request.Markdown, current.Path);
        if (parsed.Id != id) throw new InvalidDataException("An update must preserve the note ID.");
        if (request.Markdown == current.Markdown) return (current, NoFiles);
        return (tx.Save(id, current.Path, request.Markdown), [new FileChange.WriteNote(id, current.Path, request.Markdown)]);
    });

    public LibraryMutation CreateFolder(CreateFolderRequest request) => Change(tx =>
    {
        paths.Resolve(request.ParentPath, true);
        var parent = tx.StoredFolder(request.ParentPath) ?? throw new DirectoryNotFoundException();
        var name = paths.ValidateName(request.Name.Trim());
        var relative = Join(request.ParentPath, name);
        paths.Resolve(relative);
        var path = Join(parent, name);
        tx.EnsureAvailable(path);
        tx.AddFolder(path);
        return (new LibraryMutation(relative, true), (IReadOnlyList<FileChange>)[new FileChange.AddFolder(path)]);
    });

    public LibraryMutation Rename(RenameItemRequest request) => Change(tx =>
    {
        var item = Existing(tx, request.Path);
        var name = request.NewName.Trim();
        if (!item.IsDirectory && !name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) name += ".md";
        paths.ValidateName(name);
        var target = Join(Parent(request.Path), name);
        paths.Resolve(target);
        var path = Join(Parent(item.Path), name);
        // Changing only the case keeps the name, where case doesn't matter; elsewhere it clashes with the name itself.
        if (!LibraryStore.CaseOnlyChange(item.Path, path)) tx.EnsureAvailable(path);
        files.EnsureFreeOnDisk(item.Path, path);
        if (item.IsDirectory)
        {
            var subtree = Subtree(tx, item.Path, path);
            files.EnsureFolderMovable(item.Path, path, Holds(item.Path, subtree.Notes));
            FolderGone(tx, request.Path);
            return (new LibraryMutation(target, true), MoveFolder(tx, item.Path, path, subtree));
        }
        var note = item.Note!;
        var markdown = note.Markdown;
        var oldStem = Path.GetFileNameWithoutExtension(request.Path);
        if (!oldStem.Equals(Path.GetFileNameWithoutExtension(target), StringComparison.OrdinalIgnoreCase)) markdown = NoteDocument.AddAlias(markdown, oldStem);
        markdown = LibraryStore.RewriteAssetReferences(markdown, item.Path, path);
        tx.Save(note.Id, path, markdown);
        return (new LibraryMutation(target, false, note.Id), MoveNote(note.Id, item.Path, path, note.Markdown, markdown));
    });

    public LibraryMutation Move(TransferItemRequest request) => Change(tx =>
    {
        var item = Existing(tx, request.SourcePath);
        paths.Resolve(request.DestinationFolderPath, true);
        var destination = tx.StoredFolder(request.DestinationFolderPath) ?? throw new DirectoryNotFoundException();
        var target = Join(request.DestinationFolderPath, Path.GetFileName(request.SourcePath));
        if (item.IsDirectory && LibraryStore.IsSameOrDescendant(target, request.SourcePath))
            throw new ArgumentException("A folder cannot be moved into itself or a descendant.");
        paths.Resolve(target);
        var path = Join(destination, Path.GetFileName(item.Path));
        if (!LibraryStore.CaseOnlyChange(item.Path, path)) tx.EnsureAvailable(path);
        files.EnsureFreeOnDisk(item.Path, path);
        if (item.IsDirectory)
        {
            var subtree = Subtree(tx, item.Path, path);
            files.EnsureFolderMovable(item.Path, path, Holds(item.Path, subtree.Notes));
            FolderGone(tx, request.SourcePath);
            return (new LibraryMutation(target, true), MoveFolder(tx, item.Path, path, subtree));
        }
        var note = item.Note!;
        var markdown = LibraryStore.RewriteAssetReferences(note.Markdown, item.Path, path);
        tx.Save(note.Id, path, markdown);
        return (new LibraryMutation(target, false, note.Id), MoveNote(note.Id, item.Path, path, note.Markdown, markdown));
    });

    public LibraryMutation Copy(TransferItemRequest request) => Change(tx =>
    {
        var item = Existing(tx, request.SourcePath);
        paths.Resolve(request.DestinationFolderPath, true);
        var destination = tx.StoredFolder(request.DestinationFolderPath) ?? throw new DirectoryNotFoundException();
        var candidate = UniqueCopyName(tx, destination, Path.GetFileName(request.SourcePath), item.IsDirectory);
        var target = Join(request.DestinationFolderPath, candidate);
        paths.Resolve(target);
        var path = Join(destination, candidate);
        files.EnsureFreeOnDisk(null, path);
        if (!item.IsDirectory)
        {
            var id = Guid.NewGuid();
            var copied = LibraryStore.RewriteAssetReferences(NoteDocument.ReplaceId(item.Note!.Markdown, id), item.Path, path);
            tx.Save(id, path, copied);
            return (new LibraryMutation(target, false, id), (IReadOnlyList<FileChange>)[new FileChange.WriteNote(id, path, copied)]);
        }
        if (LibraryStore.IsSameOrDescendant(target, request.SourcePath))
            throw new ArgumentException("A folder cannot be copied into itself or a descendant.");
        tx.EnsureAvailable(path);
        var subtree = Subtree(tx, item.Path, path, copying: true);
        // The database holds only notes and folders, so a folder copies whole; the file store refuses a folder with
        // anything else in it.
        var changes = new List<FileChange>();
        foreach (var folder in subtree.Folders)
        {
            var copy = path + folder[item.Path.Length..];
            tx.AddFolder(copy);
            changes.Add(new FileChange.AddFolder(copy));
        }
        foreach (var note in subtree.Notes)
        {
            var copy = path + note.Path[item.Path.Length..];
            var id = Guid.NewGuid();
            var markdown = LibraryStore.RewriteAssetReferences(NoteDocument.ReplaceId(note.Markdown, id), note.Path, copy);
            tx.Save(id, copy, markdown);
            changes.Add(new FileChange.WriteNote(id, copy, markdown));
        }
        return (new LibraryMutation(target, true), changes);
    });

    public LibraryMutation Delete(DeleteItemRequest request)
    {
        // As the file store does: pending edits reach Git first, so what's deleted can be recovered from history there.
        files.FlushHistory();
        return Change(tx =>
        {
            var item = Existing(tx, request.Path);
            var count = item.IsDirectory ? tx.CountUnder(item.Path) + 1 : 1;
            // The count is of notes and folders, but a file only on disk (one the database doesn't hold) needs the same
            // confirmation before it goes with its folder.
            if (item.IsDirectory && !request.Recursive && (count > 1 || files.HoldsAnything(item.Path)))
                throw new LibraryConflictException("The folder is not empty; recursive confirmation is required.");
            var holds = item.IsDirectory ? Holds(item.Path, tx.NotesUnder(item.Path)) : null;
            if (item.IsDirectory)
            {
                files.EnsureFolderHolds(item.Path, holds!);
                FolderGone(tx, request.Path);
                tx.Execute("delete from items where starts_with(path, @prefix)", ("prefix", item.Path + "/"));
                tx.Execute("delete from folders where path = @path or starts_with(path, @prefix)", ("path", item.Path), ("prefix", item.Path + "/"));
            }
            // Its versions, comment threads and share links stay (migration 0003), for recovery.
            else tx.Execute("delete from items where id = @id", ("id", item.Note!.Id));
            return (new LibraryMutation(request.Path, item.IsDirectory, null, count),
                (IReadOnlyList<FileChange>)[new FileChange.DeleteItem(item.Path, item.Note?.Id, request.Recursive, holds)]);
        });
    }

    public LibraryNote Daily(DailyNoteRequest request) => Change(tx =>
    {
        if (request.Date.Year < 1900) throw new ArgumentException("Choose a supported local date.");
        // An existing top-level Daily folder is used whatever its case, as the file store does.
        var changes = new List<FileChange>();
        var folder = tx.TopLevelFolders().FirstOrDefault(name => name.Equals("daily", StringComparison.OrdinalIgnoreCase));
        if (folder is null)
        {
            folder = "daily";
            tx.EnsureAvailable(folder);
            tx.AddFolder(folder);
            changes.Add(new FileChange.AddFolder(folder));
        }
        var name = request.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (tx.NoteAt(folder + "/" + name + ".md") is { } existing) return (existing, changes);
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow.ToString("O");
        var markdown = FrontMatter.SetScalars(NoteDocument.AddId("# " + name + "\n\n", id), new Dictionary<string, string> { ["created"] = now, ["updated"] = now });
        var (note, created) = CreateNoteIn(tx, new(folder, name, name, id, markdown), recovering: false);
        changes.AddRange(created);
        return (note, changes);
    });

    // Bulk operations. The preview reads the selection in one transaction and works out everything applying it will write:
    // each note's new path and Markdown (links rewritten, a new id for a copy), recorded in bulk_operations with the
    // preview. Applying checks nothing changed since (every note's revision, every folder's contents) and makes the whole
    // change in one transaction, which also marks the operation done, so it happens once and entirely or not at all; the
    // file store needs a journal and a rollback for that. Then it's written through to the files.

    private static readonly System.Text.Json.JsonSerializerOptions BulkJson = new(System.Text.Json.JsonSerializerDefaults.Web);
    private sealed record BulkRoot(string Path, string? Target, bool IsDirectory, IReadOnlyList<string> Folders, IReadOnlyList<Guid> Notes);
    private sealed record BulkNote(Guid Id, string Path, string Revision, string? Target, Guid? CopyId, string? Markdown);
    private sealed record BulkPlan(IReadOnlyList<BulkRoot> Roots, IReadOnlyList<BulkNote> Notes);
    private sealed record BulkRecord(BulkPreview Preview, BulkPlan Plan, string State);

    public BulkPreview PreviewBulk(BulkOperationRequest request) => Change(tx =>
    {
        var operation = request.Operation;
        if (request.OperationId == Guid.Empty || operation is not ("move" or "copy" or "duplicate" or "delete" or "rename") || request.Paths.Count is < 1 or > 500)
            throw new ArgumentException("Select between one and 500 items and a supported operation.");
        if (operation == "rename" && (request.Paths.Count != 1 || string.IsNullOrWhiteSpace(request.NewName))) throw new ArgumentException("Rename one item at a time with a new name.");
        if (tx.Bulk(request.OperationId) is not null || files.HasBulkOperation(request.OperationId)) throw new LibraryConflictException("That operation ID has already been used.");
        var requested = request.Paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var found = requested.ToDictionary(path => path, path => Existing(tx, path), StringComparer.OrdinalIgnoreCase);
        // Selecting a folder selects everything in it; nothing is changed twice.
        var roots = requested.Where(path => !requested.Any(parent => parent != path && path.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase))).ToArray();
        string? destination = null;
        if (operation is "move" or "copy")
        {
            paths.Resolve(request.DestinationFolderPath, true);
            destination = tx.StoredFolder(request.DestinationFolderPath) ?? throw new DirectoryNotFoundException();
        }

        var items = new List<BulkItem>();
        var planRoots = new List<BulkRoot>();
        var selected = new List<(LibraryNote Note, string? Target, bool Alias)>();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var moved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var copies = new Dictionary<Guid, Guid>();
        long bytes = 0;
        foreach (var root in roots)
        {
            var item = found[root];
            var (folder, storedFolder) = operation is "duplicate" or "rename" ? (Parent(root), Parent(item.Path)) : (request.DestinationFolderPath, destination);
            if (item.IsDirectory && operation != "delete" && LibraryStore.IsSameOrDescendant(folder, root))
                throw new ArgumentException("A folder cannot be dropped into itself or a descendant.");
            string? target = null, stored = null;
            if (operation != "delete")
            {
                var name = Path.GetFileName(item.Path);
                if (operation == "rename")
                {
                    name = request.NewName!.Trim();
                    if (!item.IsDirectory && !name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) name += ".md";
                    paths.ValidateName(name);
                    if (Join(folder, name) == root) throw new ArgumentException("Choose a different name.");
                }
                if (operation == "duplicate" || (operation == "copy" && tx.Taken(Join(storedFolder!, name))))
                    name = BulkCopyName(tx, storedFolder!, name, item.IsDirectory, targets);
                target = Join(folder, name);
                stored = Join(storedFolder!, name);
                paths.Resolve(target);
                // Renaming to a name that differs only in case keeps the item's own name.
                var sameName = operation == "rename" && stored.Equals(item.Path, StringComparison.OrdinalIgnoreCase);
                if (!sameName) tx.EnsureAvailable(stored);
                files.EnsureFreeOnDisk(operation is "copy" or "duplicate" ? null : item.Path, stored);
                if (!targets.Add(stored)) throw new LibraryConflictException("Selected items have colliding destination names.");
            }
            items.Add(new(root, target, item.IsDirectory));
            var folders = item.IsDirectory ? tx.FoldersFrom(item.Path) : [];
            var notes = item.IsDirectory ? tx.NotesUnder(item.Path) : [item.Note!];
            if (stored is not null) foreach (var path in folders) paths.Resolve(stored + path[item.Path.Length..]);
            if (item.IsDirectory && operation == "delete") files.EnsureDeletable(item.Path, Holds(item.Path, notes));
            else if (item.IsDirectory && operation is "move" or "rename") files.EnsureFolderMovable(item.Path, stored!, Holds(item.Path, notes));
            foreach (var note in notes)
            {
                bytes += Utf8.GetByteCount(note.Markdown);
                if (bytes > 64L * 1024 * 1024 || selected.Count >= 5000) throw new ArgumentException("Split this selection into batches of at most 5,000 files and 64 MiB.");
                var noteTarget = stored is null ? null : stored + note.Path[item.Path.Length..];
                if (noteTarget is not null)
                {
                    paths.Resolve(noteTarget);
                    moved.Add(note.Path, noteTarget);
                }
                if (operation is "copy" or "duplicate") copies.Add(note.Id, Guid.NewGuid());
                selected.Add((note, noteTarget, operation == "rename" && !item.IsDirectory));
            }
            planRoots.Add(new(item.Path, stored, item.IsDirectory, folders, [.. notes.Select(note => note.Id)]));
        }

        // Links between the notes selected follow them (to the copies, for a copy), as the file store rewrites them.
        // A delete rewrites nothing, so it needn't read the whole library; the others resolve links against all of it.
        var all = operation == "delete" ? [] : tx.AllNotes();
        var links = new LinkIndex();
        links.Reconcile(all);
        var planNotes = selected.Select(entry =>
        {
            if (entry.Target is not { } target) return new BulkNote(entry.Note.Id, entry.Note.Path, entry.Note.Revision, null, null, null);
            var markdown = PortableNoteLinks.Rewrite(entry.Note.Markdown, entry.Note.Path, target, moved, copies.Count == 0 ? null : copies, links.Read(entry.Note.Id).Outgoing);
            Guid? copyId = copies.TryGetValue(entry.Note.Id, out var id) ? id : null;
            if (copyId is { } newId) markdown = NoteDocument.ReplaceId(markdown, newId);
            if (entry.Alias) markdown = NoteDocument.AddAlias(markdown, Path.GetFileNameWithoutExtension(entry.Note.Path));
            NoteDocument.Parse(markdown, target);
            CheckSize(markdown);
            return new BulkNote(entry.Note.Id, entry.Note.Path, entry.Note.Revision, target, copyId, markdown);
        }).ToArray();
        var byId = all.ToDictionary(note => note.Id);
        var repairs = operation is "move" or "rename" ? NoteWorkflows.IncomingRepairs(all.Select(note => (note.Id, note.Path)), id => byId[id], moved, links) : [];
        foreach (var repair in repairs) CheckSize(repair.ProposedMarkdown);
        var fingerprint = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { items, notes = planNotes, repairs }, BulkJson)));
        var preview = new BulkPreview(request.OperationId, operation, items, planNotes.Length, fingerprint, repairs);
        tx.Execute("insert into bulk_operations (id, operation, state, preview, plan) values (@id, @operation, 'prepared', @preview::jsonb, @plan::jsonb)",
            ("id", request.OperationId), ("operation", operation), ("preview", System.Text.Json.JsonSerializer.Serialize(preview, BulkJson)),
            ("plan", System.Text.Json.JsonSerializer.Serialize(new BulkPlan(planRoots, planNotes), BulkJson)));
        return (preview, NoFiles);
    });

    public BulkOperationResult ApplyBulk(BulkApplyRequest request)
    {
        // As the file store does: pending edits reach Git first, so what's moved or deleted can be found in history there.
        files.FlushHistory();
        return files.WithWriterLock(() =>
        {
            // An operation the file store prepared (before the switch) stays the file store's: a retry of one it applied
            // reports that; one it never applied has to be previewed again here.
            // Its journal answers without applying anything: the file store's apply would flush Git again under this lock.
            if (BulkRecordOf(request.OperationId) is null)
            {
                if (!files.HasBulkOperation(request.OperationId)) throw new FileNotFoundException();
                if (files.BulkPreviewOf(request.OperationId).Fingerprint != request.Fingerprint) throw new LibraryPreconditionException("The operation preview changed.");
                var status = files.BulkStatus(request.OperationId);
                if (status.State == "completed") return status;
                throw new LibraryConflictException("This operation is no longer pending. Preview the selection again.");
            }
            return Change(tx => ApplyBulk(tx, request));
        });
    }

    private (BulkOperationResult, IReadOnlyList<FileChange>) ApplyBulk(Transaction tx, BulkApplyRequest request)
    {
        var record = tx.Bulk(request.OperationId) ?? throw new FileNotFoundException();
        var (preview, plan) = (record.Preview, record.Plan);
        if (preview.Fingerprint != request.Fingerprint) throw new LibraryPreconditionException("The operation preview changed.");
        var result = new BulkOperationResult(request.OperationId, "completed", preview.Items, preview.NoteCount);
        if (record.State == "committed") return (result, NoFiles);

        var current = new Dictionary<Guid, LibraryNote>();
        foreach (var note in plan.Notes)
        {
            var now = tx.NoteById(note.Id);
            if (now is null || now.Path != note.Path || now.Revision != note.Revision) throw new LibraryPreconditionException("An item changed since the preview. Preview the selection again.");
            current[note.Id] = now;
        }
        var rename = preview.Operation == "rename";
        var notes = plan.Notes.ToDictionary(note => note.Id);
        foreach (var root in plan.Roots)
        {
            if (root.IsDirectory && (!tx.FoldersFrom(root.Path).SequenceEqual(root.Folders) || !tx.NotesUnder(root.Path).Select(note => note.Id).Order().SequenceEqual(root.Notes.Order())))
                throw new LibraryPreconditionException("The folder contents changed since the preview.");
            // Every note file on disk in a folder that goes or moves is one the plan covers, checked before any listener
            // hears of it; the export would refuse it after the change committed otherwise.
            if (root.IsDirectory && preview.Operation is "delete" or "move" or "rename")
            {
                var holds = root.Notes.ToDictionary(id => id, id => notes[id].Path[root.Path.Length..]);
                if (preview.Operation == "delete") files.EnsureDeletable(root.Path, holds);
                else files.EnsureFolderMovable(root.Path, root.Target!, holds);
            }
            if (root.Target is not { } target) continue;
            // The folder it goes into must still be there, in the database and not only on disk.
            if (Parent(target) is { Length: > 0 } parent && !tx.FolderStored(parent))
                throw new LibraryPreconditionException("The destination folder changed since the preview. Preview the selection again.");
            if (!(rename && target.Equals(root.Path, StringComparison.OrdinalIgnoreCase))) tx.EnsureAvailable(target);
            files.EnsureFreeOnDisk(preview.Operation is "copy" or "duplicate" ? null : root.Path, target);
        }
        var repairs = request.RepairIncoming ? preview.Repairs ?? [] : [];
        foreach (var repair in repairs)
        {
            if (tx.NoteById(repair.Id)?.Revision != repair.Revision) throw new LibraryPreconditionException("An incoming-link source changed. Preview this move again.");
            CheckSize(repair.ProposedMarkdown);
        }
        if (preview.Operation is "move" or "rename" or "delete")
            foreach (var item in preview.Items) if (item.IsDirectory) FolderGone(tx, item.SourcePath);

        var changes = new List<FileChange>();
        foreach (var root in plan.Roots)
        {
            var under = root.Notes.Select(id => notes[id]).ToArray();
            var holds = root.IsDirectory ? under.ToDictionary(note => note.Id, note => note.Path[root.Path.Length..]) : null;
            switch (preview.Operation)
            {
                case "delete" when root.IsDirectory:
                    tx.Execute("delete from items where starts_with(path, @prefix)", ("prefix", root.Path + "/"));
                    tx.Execute("delete from folders where path = @path or starts_with(path, @prefix)", ("path", root.Path), ("prefix", root.Path + "/"));
                    changes.Add(new FileChange.DeleteItem(root.Path, null, true, holds));
                    break;
                case "delete":
                    tx.Execute("delete from items where id = @id", ("id", under[0].Id));
                    changes.Add(new FileChange.DeleteItem(root.Path, under[0].Id, false));
                    break;
                case "move" or "rename" when root.IsDirectory:
                    tx.Execute("update folders set path = @to || substr(path, length(@from) + 1) where path = @from or starts_with(path, @prefix)",
                        ("to", root.Target!), ("from", root.Path), ("prefix", root.Path + "/"));
                    changes.Add(new FileChange.MoveItem(root.Path, root.Target!, null, holds));
                    foreach (var note in under)
                    {
                        tx.Save(note.Id, note.Target!, note.Markdown!);
                        if (note.Markdown != current[note.Id].Markdown) changes.Add(new FileChange.WriteNote(note.Id, note.Target!, note.Markdown!));
                    }
                    break;
                case "move" or "rename":
                    tx.Save(under[0].Id, under[0].Target!, under[0].Markdown!);
                    changes.AddRange(MoveNote(under[0].Id, root.Path, root.Target!, current[under[0].Id].Markdown, under[0].Markdown!));
                    break;
                default: // copy, duplicate
                    foreach (var folder in root.Folders)
                    {
                        var copy = root.Target! + folder[root.Path.Length..];
                        tx.AddFolder(copy);
                        changes.Add(new FileChange.AddFolder(copy));
                    }
                    foreach (var note in under)
                    {
                        tx.Save(note.CopyId!.Value, note.Target!, note.Markdown!);
                        changes.Add(new FileChange.WriteNote(note.CopyId.Value, note.Target!, note.Markdown!));
                    }
                    break;
            }
        }
        foreach (var repair in repairs)
        {
            tx.Save(repair.Id, repair.Path, repair.ProposedMarkdown);
            changes.Add(new FileChange.WriteNote(repair.Id, repair.Path, repair.ProposedMarkdown));
        }
        tx.Execute("update bulk_operations set state = 'committed', repair_incoming = @repair, updated_at = now() where id = @id",
            ("id", request.OperationId), ("repair", request.RepairIncoming));
        return (result, changes);
    }

    public BulkOperationResult BulkStatus(Guid operationId) => BulkRecordOf(operationId) is { } record
        ? new(operationId, record.State == "committed" ? "completed" : record.State, record.Preview.Items, record.Preview.NoteCount)
        : files.BulkStatus(operationId);

    public string BulkOperationKind(Guid operationId) => BulkRecordOf(operationId)?.Preview.Operation ?? files.BulkOperationKind(operationId);

    /// <summary>
    /// The preview and state of a bulk operation this store prepared, so that after switching back the file store still
    /// answers its status and retries, and never takes its ID for another operation.
    /// </summary>
    public static (BulkPreview Preview, string State)? EarlierBulkOperation(NpgsqlDataSource source, Guid id)
    {
        using var command = source.CreateCommand("select preview::text, state from bulk_operations where id = @id");
        command.Parameters.AddWithValue("id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? (System.Text.Json.JsonSerializer.Deserialize<BulkPreview>(reader.GetString(0), BulkJson)!, reader.GetString(1)) : null;
    }

    private BulkRecord? BulkRecordOf(Guid id)
    {
        using var command = Command("select preview::text, plan::text, state from bulk_operations where id = @id", ("id", id));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadBulk(reader) : null;
    }

    private static BulkRecord ReadBulk(NpgsqlDataReader reader) => new(
        System.Text.Json.JsonSerializer.Deserialize<BulkPreview>(reader.GetString(0), BulkJson)!,
        System.Text.Json.JsonSerializer.Deserialize<BulkPlan>(reader.GetString(1), BulkJson)!,
        reader.GetString(2));

    private static string BulkCopyName(Transaction tx, string folder, string original, bool directory, HashSet<string> reserved)
    {
        var extension = directory ? "" : Path.GetExtension(original);
        var stem = directory ? original : Path.GetFileNameWithoutExtension(original);
        for (var number = 1; number < 10000; number++)
        {
            var candidate = stem + (number == 1 ? " copy" : $" copy {number}") + extension;
            var path = Join(folder, candidate);
            if (!reserved.Contains(path) && !tx.Taken(path)) return candidate;
        }
        throw new LibraryConflictException("No available copy name.");
    }

    /// <summary>
    /// Runs one change in one transaction, under the file store's writer lock (so changes, reads of the files and the
    /// export stay in order) and the copy's advisory lock (so a copy from the files never interleaves with it), then
    /// writes it through to the files. A failed export doesn't fail the change: it's committed, and it's counted.
    /// </summary>
    private T Change<T>(Func<Transaction, (T Result, IReadOnlyList<FileChange> Files)> work) => files.WithWriterLock(() =>
    {
        (T Result, IReadOnlyList<FileChange> Files) done;
        List<string> gone;
        int closed;
        using (var connection = source.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            var tx = new Transaction(connection, transaction, assets);
            gone = tx.Gone;
            tx.Execute("select pg_advisory_xact_lock(@key)", ("key", LibraryMirror.LockKey));
            try { done = work(tx); }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                // The checks above find clashes first; this is the database's own guard behind them.
                throw new LibraryConflictException("The destination already exists.");
            }
            closed = tx.SharesClosed;
            transaction.Commit();
        }
        // Listeners hear of folders that went once the change is in, and the share link file catches up with the links
        // the change closed.
        foreach (var path in gone) files.AnnounceFolderGone(path);
        if (closed > 0) SharesClosed?.Invoke();
        if (done.Files.Count > 0)
        {
            try { files.Export(done.Files); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or LibraryConflictException)
            {
                Interlocked.Increment(ref exportFailures);
                behind = true;
            }
        }
        return done.Result;
    });

    /// <summary>
    /// Whether share links are kept in the database (step 10 of docs/STORAGE.md). Then a folder that moves or goes closes
    /// its links in the change's own transaction, so a change that fails closes none, and one that commits leaves no
    /// moment when an old link could open the folder's new place or a new folder at the old one.
    /// </summary>
    public bool SharesInDatabase { get; set; }

    /// <summary>Runs after a change closed share links in its transaction, to write the share link file through.</summary>
    public Action? SharesClosed { get; set; }

    // A folder that moves or goes takes its share links with it. Kept in the database, they close in this transaction and
    // listeners hear after it commits; otherwise the file store's listeners close them now, before the change.
    private void FolderGone(Transaction tx, string path)
    {
        if (!SharesInDatabase) { files.AnnounceFolderGone(path); return; }
        tx.SharesClosed += tx.Execute("""
            update shares set revoked_at = now()
            where revoked_at is null and folder is not null and (expires_at is null or expires_at > now())
                and (lower(folder) = lower(@gone) or starts_with(lower(folder), lower(@gone) || '/'))
            """, ("gone", path.TrimEnd('/')));
        tx.Gone.Add(path);
    }

    private sealed record Item(string Path, bool IsDirectory, LibraryNote? Note);

    // A folder or a note, at its stored path. The database holds no other files, so anything else isn't there.
    private Item Existing(Transaction tx, string relative)
    {
        paths.Resolve(relative);
        if (tx.StoredFolder(relative) is { } folder) return new(folder, true, null);
        if (!Path.GetExtension(relative).Equals(".md", StringComparison.OrdinalIgnoreCase)) throw new FileNotFoundException();
        var note = tx.NoteAt(relative) ?? throw new FileNotFoundException();
        return new(note.Path, false, note);
    }

    private static void CheckSize(string markdown)
    {
        if (Utf8.GetByteCount(markdown) > NoteDocument.MaxBytes) throw new InvalidDataException("Markdown note exceeds 2 MiB.");
    }

    /// <summary>The notes in a folder, each with its place inside it, as the export checks the files against.</summary>
    private static Dictionary<Guid, string> Holds(string folder, IEnumerable<LibraryNote> notes) =>
        notes.ToDictionary(note => note.Id, note => note.Path[folder.Length..]);

    private static IReadOnlyList<FileChange> MoveNote(Guid id, string from, string to, string before, string after) =>
        before == after ? [new FileChange.MoveItem(from, to, id)] : [new FileChange.MoveItem(from, to, id), new FileChange.WriteNote(id, to, after)];

    private sealed record FolderTree(List<string> Folders, List<LibraryNote> Notes);

    /// <summary>
    /// A folder and everything in it, checked to fit at its new place (every path there must be one the library accepts,
    /// such as within its length limit) before anything changes or any listener hears of it.
    /// </summary>
    private FolderTree Subtree(Transaction tx, string from, string to, bool copying = false)
    {
        var subtree = new FolderTree(tx.FoldersFrom(from), tx.NotesUnder(from));
        foreach (var folder in subtree.Folders) paths.Resolve(to + folder[from.Length..]);
        foreach (var note in subtree.Notes)
        {
            var path = to + note.Path[from.Length..];
            paths.Resolve(path);
            // Links to attachments are rewritten for the new place, which can make a note longer; a copy also gets a new
            // id first, exactly as it will be saved (any new id is the same length).
            var markdown = copying ? NoteDocument.ReplaceId(note.Markdown, Guid.Empty) : note.Markdown;
            CheckSize(LibraryStore.RewriteAssetReferences(markdown, note.Path, path));
        }
        return subtree;
    }

    // Moves a folder and everything in it. Each note gets a new version (its path is part of it), and links to its
    // attachments are rewritten for its new place, as the file store does.
    private static List<FileChange> MoveFolder(Transaction tx, string from, string to, FolderTree subtree)
    {
        tx.Execute("update folders set path = @to || substr(path, length(@from) + 1) where path = @from or starts_with(path, @prefix)",
            ("to", to), ("from", from), ("prefix", from + "/"));
        var changes = new List<FileChange> { new FileChange.MoveItem(from, to, null, subtree.Notes.ToDictionary(note => note.Id, note => note.Path[from.Length..])) };
        foreach (var note in subtree.Notes)
        {
            var path = to + note.Path[from.Length..];
            var markdown = LibraryStore.RewriteAssetReferences(note.Markdown, note.Path, path);
            tx.Save(note.Id, path, markdown);
            if (markdown != note.Markdown) changes.Add(new FileChange.WriteNote(note.Id, path, markdown));
        }
        return changes;
    }

    private static string UniqueCopyName(Transaction tx, string folder, string original, bool directory)
    {
        var extension = directory ? "" : Path.GetExtension(original);
        var stem = directory ? original : Path.GetFileNameWithoutExtension(original);
        for (var number = 1; number < 10000; number++)
        {
            var candidate = stem + (number == 1 ? " copy" : $" copy {number}") + extension;
            if (!tx.Taken(Join(folder, candidate))) return candidate;
        }
        throw new LibraryConflictException("No available copy name could be generated.");
    }

    private bool HasFolder(string relative)
    {
        using var command = Command("select path from folders where lower(path) = lower(@path)", ("path", relative));
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (string.Equals(reader.GetString(0), relative, LibraryStore.PathComparison)) return true;
        return false;
    }

    private T Scalar<T>(string sql, (string Name, object Value)[] parameters)
    {
        using var command = Command(sql, parameters);
        return (T)command.ExecuteScalar()!;
    }

    private NpgsqlCommand Command(string sql, params (string Name, object Value)[] parameters)
    {
        // The data source pools connections; disposing the command's connection returns it.
        var command = source.CreateCommand(sql);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static string Parent(string relative) => relative.Contains('/') ? relative[..relative.LastIndexOf('/')] : "";
    private static string Join(string parent, string name) => parent.Length == 0 ? name : parent + "/" + name;

    /// <summary>One change's transaction, with the lookups and writes changes are made of. Paths here are as stored.</summary>
    private sealed class Transaction(NpgsqlConnection connection, NpgsqlTransaction transaction, AssetStore? assets)
    {
        /// <summary>Folders the change moves or removes, announced once it commits.</summary>
        public List<string> Gone { get; } = [];
        public int SharesClosed;

        public int Execute(string sql, params (string Name, object Value)[] parameters)
        {
            using var command = Command(sql, parameters);
            return command.ExecuteNonQuery();
        }

        public List<T> Rows<T>(string sql, Func<NpgsqlDataReader, T> row, params (string Name, object Value)[] parameters)
        {
            var rows = new List<T>();
            using var command = Command(sql, parameters);
            using var reader = command.ExecuteReader();
            while (reader.Read()) rows.Add(row(reader));
            return rows;
        }

        /// <summary>The folder's path as stored, matching case the way the platform does; "" for the library root.</summary>
        public string? StoredFolder(string relative) => relative.Length == 0 ? "" :
            Rows("select path from folders where lower(path) = lower(@path)", r => r.GetString(0), ("path", relative))
                .FirstOrDefault(path => string.Equals(path, relative, LibraryStore.PathComparison));

        public LibraryNote? NoteAt(string relative) =>
            Notes("kind = 'note' and lower(path) = lower(@path)", ("path", relative))
                .FirstOrDefault(note => string.Equals(note.Path, relative, LibraryStore.PathComparison));

        public List<string> TopLevelFolders() => Rows("select path from folders where strpos(path, '/') = 0 order by path", r => r.GetString(0));

        public LibraryNote? NoteById(Guid id) => Notes("kind = 'note' and id = @id", ("id", id)).FirstOrDefault();

        public List<LibraryNote> AllNotes() => Notes("kind = 'note'");

        /// <summary>Whether this exact folder path is stored.</summary>
        public bool FolderStored(string path) => Rows("select exists (select 1 from folders where path = @path)", r => r.GetBoolean(0), ("path", path))[0];

        public BulkRecord? Bulk(Guid id) =>
            Rows("select preview::text, plan::text, state from bulk_operations where id = @id for update", ReadBulk, ("id", id)).FirstOrDefault();

        /// <summary>The notes anywhere under a folder.</summary>
        public List<LibraryNote> NotesUnder(string folder) => Notes("kind = 'note' and starts_with(path, @prefix) order by path", ("prefix", folder + "/"));

        /// <summary>A folder and every folder under it, parents first.</summary>
        public List<string> FoldersFrom(string folder) =>
            Rows("select path from folders where path = @path or starts_with(path, @prefix) order by path", r => r.GetString(0), ("path", folder), ("prefix", folder + "/"));

        public int CountUnder(string folder) => (int)Rows("""
            select (select count(*) from folders where starts_with(path, @prefix)) + (select count(*) from items where starts_with(path, @prefix))
            """, r => r.GetInt64(0), ("prefix", folder + "/"))[0];

        /// <summary>Whether anything has this name, ignoring case: two names that differ only in case are one name in the library.</summary>
        public bool Taken(string path) => Rows("""
            select exists (select 1 from folders where lower(path) = lower(@path)) or exists (select 1 from items where lower(path) = lower(@path))
            """, r => r.GetBoolean(0), ("path", path))[0];

        public void EnsureAvailable(string path)
        {
            if (Taken(path)) throw new LibraryConflictException("The destination already exists.");
        }

        public bool HasItem(Guid id) => Rows("select exists (select 1 from items where id = @id)", r => r.GetBoolean(0), ("id", id))[0];

        public bool HadItem(Guid id) => Rows("select exists (select 1 from item_versions where item_id = @id)", r => r.GetBoolean(0), ("id", id))[0];

        public void AddFolder(string path) => Execute("insert into folders (path) values (@path)", ("path", path));

        /// <summary>
        /// Writes a note at a path, as a new note or a new version of one: the same row, version and attachment links the
        /// copy from the files writes, so the two can't tell each other's rows apart.
        /// </summary>
        public LibraryNote Save(Guid id, string path, string markdown)
        {
            // Every save, including one a rename (an alias) or a move (attachment links) made longer, keeps to the limit.
            CheckSize(markdown);
            var title = LibraryMirror.Clean(NoteDocument.Parse(markdown, path).Title);
            var (frontMatter, created, updated) = LibraryMirror.Describe(new SnapshotNote(id, path, title, markdown));
            var revision = Rows("""
                insert into items (id, kind, path, title, body, front_matter, created_at, updated_at, revision)
                values (@id, 'note', @path, @title, @body, @front_matter::jsonb, @created, @updated,
                    coalesce((select max(revision) from item_versions where item_id = @id), 0) + 1)
                on conflict (id) do update set path = excluded.path, title = excluded.title, body = excluded.body,
                    front_matter = excluded.front_matter, revision = items.revision + 1, updated_at = now()
                returning revision
                """, r => r.GetInt64(0), ("id", id), ("path", path), ("title", title), ("body", markdown), ("front_matter", frontMatter),
                ("created", created), ("updated", updated))[0];
            Execute("""
                insert into item_versions (item_id, revision, path, title, body, front_matter, saved_by)
                values (@id, @revision, @path, @title, @body, @front_matter::jsonb, 'slate')
                """, ("id", id), ("revision", revision), ("path", path), ("title", title), ("body", markdown), ("front_matter", frontMatter));
            var linked = RecordAssets(AssetReferences.Extract(path, markdown).Distinct().ToArray());
            Execute("delete from item_assets where item_id = @id", ("id", id));
            Execute("insert into item_assets (item_id, asset_id) select @id, id from assets where id = any(@assets)", ("id", id), ("assets", linked));
            return new(id, path, title, markdown, LibraryStore.Revision(id, path, markdown));
        }

        // An attachment is uploaded to the asset store, not the database, and a note can use it at once. Its details are
        // recorded here with the note's links, since after the switch no copy from the files fills them in. Returns the
        // attachments to link: a reference to one the store doesn't have (or can't read) gets no link, as in the copy, even
        // if the database recorded it earlier. Without an asset store (some tests), the database's own records decide.
        private Guid[] RecordAssets(Guid[] referenced)
        {
            if (assets is null) return referenced;
            var readable = new List<Guid>();
            foreach (var assetId in referenced)
            {
                AssetMetadata asset;
                try { asset = assets.ReadMetadata(assetId); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or System.Text.Json.JsonException) { continue; }
                readable.Add(assetId);
                Execute("""
                    insert into assets (id, original_filename, content_type, byte_size, sha256, extension, inline_image, created_at)
                    values (@id, @name, @type, @size, @hash, @extension, @inline, @created)
                    on conflict (id) do update set original_filename = excluded.original_filename, content_type = excluded.content_type,
                        byte_size = excluded.byte_size, sha256 = excluded.sha256, extension = excluded.extension, inline_image = excluded.inline_image
                    """, ("id", asset.Id), ("name", asset.OriginalFilename), ("type", asset.ContentType), ("size", asset.ByteSize),
                    ("hash", asset.Sha256), ("extension", asset.Extension), ("inline", asset.InlineImage), ("created", asset.CreatedAt.ToUniversalTime()));
            }
            return [.. readable];
        }

        private List<LibraryNote> Notes(string where, params (string Name, object Value)[] parameters) =>
            Rows("select id, path, title, body from items where " + where, r =>
            {
                var (id, path, body) = (r.GetGuid(0), r.GetString(1), r.GetString(3));
                return new LibraryNote(id, path, r.GetString(2), body, LibraryStore.Revision(id, path, body));
            }, parameters);

        private NpgsqlCommand Command(string sql, (string Name, object Value)[] parameters)
        {
            var command = new NpgsqlCommand(sql, connection, transaction);
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            return command;
        }
    }
}
