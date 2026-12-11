using Npgsql;
using Slate.Lib.Core;

namespace Slate.Lib.Api.Database;

/// <summary>
/// The library served from the database (phase 3 of docs/STORAGE.md). For now it answers reads from the database and
/// hands everything else to the file store it was given, calling <c>afterWrite</c> once a change is made so the copy can
/// catch up; writes move into the database in a later step. Every answer has to match the file store's, which the
/// contract suite (LibraryStoreContract) and the mirror's read check enforce.
/// </summary>
public sealed class DatabaseLibraryStore(NpgsqlDataSource source, LibraryPaths paths, ILibraryStore files, Action afterWrite) : ILibraryStore
{
    private const int PageSize = 100;

    public Guid LibraryId => files.LibraryId;
    public string LibraryVersion => files.LibraryVersion;
    public event Action<string?>? FoldersChanged { add => files.FoldersChanged += value; remove => files.FoldersChanged -= value; }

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
        using (var command = Command("select id, path, title, body from items where kind = 'note' and lower(path) = lower(@path)", ("path", relative)))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                if (!string.Equals(reader.GetString(1), relative, LibraryStore.PathComparison)) continue;
                var (id, body) = (reader.GetGuid(0), reader.GetString(3));
                // The path as asked for, as the file store answers it, but the revision of the note as stored: where case
                // doesn't matter (Windows) a differently-cased path still names the same note and revision, so a save with
                // it is accepted.
                return new(id, relative, reader.GetString(2), body, LibraryStore.Revision(id, reader.GetString(1), body));
            }
        // A folder on the way that isn't there is a missing folder, as on disk; either way the API answers 404.
        var parent = Parent(relative);
        if (parent.Length > 0 && !HasFolder(parent)) throw new DirectoryNotFoundException();
        throw new FileNotFoundException();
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

    // Still answered by the file store: snapshots feed the copy itself, and details, search, links, previews, bulk state
    // and attachments move in later steps.
    public LibrarySnapshot Snapshot() => files.Snapshot();
    public ItemDetails Details(string relative) => files.Details(relative);
    public IReadOnlyList<LibraryNote> NotesAt(string relative) => files.NotesAt(relative);
    public SearchPage Search(string query, int page, int pageSize) => files.Search(query, page, pageSize);
    public SearchPage SmartView(string view, int page, int pageSize) => files.SmartView(view, page, pageSize);
    public NoteLinks Links(Guid id) => files.Links(id);
    public LinkIssuePage LinkIssues(int page) => files.LinkIssues(page);
    public BulkPreview PreviewBulk(BulkOperationRequest request) => files.PreviewBulk(request);
    public BulkOperationResult BulkStatus(Guid operationId) => files.BulkStatus(operationId);
    public string BulkOperationKind(Guid operationId) => files.BulkOperationKind(operationId);
    public CaptureAppendPreview PreviewCaptureAppend(Guid destinationId, Guid captureId) => files.PreviewCaptureAppend(destinationId, captureId);
    public NoteTextPreview PreviewWikiExport(Guid id) => files.PreviewWikiExport(id);
    public NoteTextPreview PreviewLinkRepair(Guid id, LinkRepairRequest request) => files.PreviewLinkRepair(id, request);
    public AssetPage ListAssets(int page, bool unreferenced) => files.ListAssets(page, unreferenced);
    public AssetReferencePage AssetNotes(Guid id, int page) => files.AssetNotes(id, page);
    public AssetCleanupPreview PreviewAssetCleanup(Guid id) => files.PreviewAssetCleanup(id);
    public T WithWriterLock<T>(Func<T> action) => files.WithWriterLock(action);

    // Changes go to the file store for now; the copy catches up after each one, even one that failed partway.
    public LibraryNote CreateNote(CreateNoteRequest request) => Write(() => files.CreateNote(request));
    public LibraryNote Capture(CaptureNoteRequest request) => Write(() => files.Capture(request));
    public LibraryNote Update(Guid id, UpdateNoteRequest request) => Write(() => files.Update(id, request));
    public LibraryNote Replay(ReplayNoteRequest request) => Write(() => files.Replay(request));
    public LibraryMutation CreateFolder(CreateFolderRequest request) => Write(() => files.CreateFolder(request));
    public LibraryMutation Rename(RenameItemRequest request) => Write(() => files.Rename(request));
    public LibraryMutation Move(TransferItemRequest request) => Write(() => files.Move(request));
    public LibraryMutation Copy(TransferItemRequest request) => Write(() => files.Copy(request));
    public LibraryMutation Delete(DeleteItemRequest request) => Write(() => files.Delete(request));
    public void Refresh() => Write(() => { files.Refresh(); return 0; });
    public BulkOperationResult ApplyBulk(BulkApplyRequest request) => Write(() => files.ApplyBulk(request));
    public LibraryNote Daily(DailyNoteRequest request) => Write(() => files.Daily(request));
    public LibraryNote AnswerQuestion(Guid id, AnswerQuestionRequest request) => Write(() => files.AnswerQuestion(id, request));
    public LibraryNote AppendCapture(Guid destinationId, AppendCaptureRequest request) => Write(() => files.AppendCapture(destinationId, request));
    public LibraryNote ApplyWikiExport(Guid id, WikiExportRequest request) => Write(() => files.ApplyWikiExport(id, request));
    public LibraryNote ApplyLinkRepair(Guid id, LinkRepairRequest request) => Write(() => files.ApplyLinkRepair(id, request));
    public AssetCleanupResult CleanupAsset(Guid id, AssetCleanupRequest request) => Write(() => files.CleanupAsset(id, request));
    public void RefreshAfterGitImport(IReadOnlyList<string> changedPaths) => Write(() => { files.RefreshAfterGitImport(changedPaths); return 0; });

    private T Write<T>(Func<T> change)
    {
        try { return change(); }
        finally { afterWrite(); }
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
}
