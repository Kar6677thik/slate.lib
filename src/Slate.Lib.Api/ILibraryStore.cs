using Slate.Lib.Core;

namespace Slate.Lib.Api;

/// <summary>
/// The library as the API, Git sync, comments, shares and the database copy see it. <see cref="LibraryStore"/> keeps it
/// in Markdown files; phase 3 of docs/STORAGE.md adds a database-backed one behind the same contract, so every caller and
/// every response stays the same whichever store is serving.
/// </summary>
public interface ILibraryStore
{
    Guid LibraryId { get; }
    int NoteCount { get; }
    /// <summary>Changes whenever the library does (including a failed reread), so watchers know to look again.</summary>
    string LibraryVersion { get; }
    /// <summary>A folder is about to go (its path) or the folder set may have changed (null).</summary>
    event Action<string?>? FoldersChanged;

    // Reading
    FolderPage List(string relative, int page);
    LibraryNote Read(Guid id);
    LibraryNote ReadPath(string relative);
    bool ContainsNote(Guid id);
    bool FolderExists(string relative);
    IReadOnlyList<LibraryEntry> NotesIn(string folder, bool includeSubfolders);
    IReadOnlyList<LibraryNote> AllNotes();
    IReadOnlyList<LibraryNote> NotesAt(string relative);
    ItemDetails Details(string relative);
    LibrarySnapshot Snapshot();
    SearchPage Search(string query, int page, int pageSize);
    SearchPage SmartView(string view, int page, int pageSize);
    NoteLinks Links(Guid id);
    LinkIssuePage LinkIssues(int page);

    // Notes and folders
    LibraryNote CreateNote(CreateNoteRequest request);
    /// <summary>Brings a deleted note back under its own id (from history), which <see cref="CreateNote"/> refuses where the store keeps deleted notes' history.</summary>
    LibraryNote Recover(CreateNoteRequest request);
    LibraryNote Capture(CaptureNoteRequest request);
    LibraryNote Update(Guid id, UpdateNoteRequest request);
    LibraryNote Replay(ReplayNoteRequest request);
    LibraryMutation CreateFolder(CreateFolderRequest request);
    LibraryMutation Rename(RenameItemRequest request);
    LibraryMutation Move(TransferItemRequest request);
    LibraryMutation Copy(TransferItemRequest request);
    LibraryMutation Delete(DeleteItemRequest request);
    void Refresh();

    // Bulk operations
    BulkPreview PreviewBulk(BulkOperationRequest request);
    BulkOperationResult ApplyBulk(BulkApplyRequest request);
    BulkOperationResult BulkStatus(Guid operationId);
    string BulkOperationKind(Guid operationId);

    // Workflows and link management
    LibraryNote Daily(DailyNoteRequest request);
    LibraryNote AnswerQuestion(Guid id, AnswerQuestionRequest request);
    CaptureAppendPreview PreviewCaptureAppend(Guid destinationId, Guid captureId);
    LibraryNote AppendCapture(Guid destinationId, AppendCaptureRequest request);
    NoteTextPreview PreviewWikiExport(Guid id);
    NoteTextPreview PreviewLinkRepair(Guid id, LinkRepairRequest request);
    LibraryNote ApplyWikiExport(Guid id, WikiExportRequest request);
    LibraryNote ApplyLinkRepair(Guid id, LinkRepairRequest request);

    // Attachments
    AssetPage ListAssets(int page, bool unreferenced);
    AssetReferencePage AssetNotes(Guid id, int page);
    AssetCleanupPreview PreviewAssetCleanup(Guid id);
    AssetCleanupResult CleanupAsset(Guid id, AssetCleanupRequest request);

    // For Git sync: runs an action under the store's writer lock, and rereads the paths a Git import changed.
    T WithWriterLock<T>(Func<T> action);
    void RefreshAfterGitImport(IReadOnlyList<string> changedPaths);
}
