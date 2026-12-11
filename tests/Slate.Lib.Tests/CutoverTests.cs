using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Slate.Lib.Api;
using Slate.Lib.Api.Database;
using Slate.Lib.Core;
using Xunit;

namespace Slate.Lib.Tests;

/// <summary>
/// Switching the library to the database and back (step 9 of docs/STORAGE.md). The database tests need
/// SLATE_TEST_POSTGRES, like <see cref="DatabaseTests"/>; the name keeps them in CI's database job.
/// </summary>
public sealed class CutoverStoreContractTests : IDisposable
{
    private readonly List<TestDatabase> databases = [];
    private readonly List<SlateDatabase> connections = [];

    public void Dispose()
    {
        foreach (var connection in connections) connection.DisposeAsync().AsTask().GetAwaiter().GetResult();
        foreach (var db in databases) db.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed record Setup(TestLibrary Fixture, LibraryPaths Paths, TestDatabase Db, SlateDatabase Database, AssetStore Assets);

    private Setup Start(TestLibrary fixture)
    {
        var db = TestDatabase.CreateAsync().GetAwaiter().GetResult();
        databases.Add(db);
        var database = new SlateDatabase(db.ConnectionString);
        connections.Add(database);
        var assets = new AssetStore(Options.Create(new AssetOptions { RootPath = Path.Combine(fixture.DerivedRoot, "assets") }));
        return new(fixture, new LibraryPaths(fixture.Root), db, database, assets);
    }

    // A fresh start of the API: a new file store over the library as it is on disk, and the decision.
    private static LibraryServing Boot(Setup setup, string wanted) =>
        LibraryCutover.Decide(wanted, setup.Database, setup.Paths, new LibraryStore(setup.Paths, null, null, null, setup.Assets), setup.Assets, null,
            NullLogger.Instance, TimeSpan.FromSeconds(5), State(setup));

    private static ServerStateFiles State(Setup setup) =>
        new(Path.Combine(setup.Fixture.DerivedRoot, "state", "shares.json"), Path.Combine(setup.Fixture.DerivedRoot, "state", "notifications.json"));

    // The share link and feed stores the API would make for this start.
    private static (NoteShareStore Shares, NotificationStore Notifications) StateStores(Setup setup, LibraryServing serving) =>
        (new NoteShareStore(State(setup).Shares, null, serving.DatabaseShares), new NotificationStore(State(setup).Notifications, null, serving.DatabaseNotifications));

    private static string Disk(Setup setup, string relative) => Path.Combine(setup.Fixture.Root, relative);

    [Fact]
    public void WithoutADatabaseTheFilesServeAndTheDatabaseCantBeChosen()
    {
        using var fixture = new TestLibrary();
        var paths = new LibraryPaths(fixture.Root);
        var none = new SlateDatabase(null);
        var assets = new AssetStore(Options.Create(new AssetOptions { RootPath = Path.Combine(fixture.DerivedRoot, "assets") }));
        Assert.Equal(LibraryServing.Files, LibraryCutover.Decide(null, none, paths, new LibraryStore(paths), assets, null, NullLogger.Instance).Store);
        Assert.Throws<InvalidOperationException>(() => LibraryCutover.Decide("database", none, paths, new LibraryStore(paths), assets, null, NullLogger.Instance));
        Assert.Throws<InvalidOperationException>(() => LibraryCutover.Decide("postgres", none, paths, new LibraryStore(paths), assets, null, NullLogger.Instance));
    }

    [Fact]
    public async Task TheFirstSwitchCopiesChecksAndRecordsItThenEachStartPutsTheFilesRight()
    {
        if (TestDatabase.Server is null) return;
        using var fixture = new TestLibrary();
        var setup = Start(fixture);
        new NoteCommentStore(setup.Paths, new LibraryStore(setup.Paths)).Create(fixture.NoteId, new(new(CommentAnchor.Page), "Before the switch."));

        var serving = Boot(setup, "database");
        Assert.True(serving.ServesDatabase, serving.Detail);
        Assert.IsType<DatabaseLibraryStore>(serving.Library);
        Assert.Equal("database", await setup.Db.ScalarAsync<string>("select store from library"));
        Assert.NotNull(await setup.Db.ScalarAsync<DateTime?>("select cutover_at from library"));
        Assert.Equal("Before the switch.", serving.DatabaseComments!.Load(fixture.NoteId).Threads.Single().Comments[0].Body);

        // Served from the database, written through to the files.
        var note = serving.Library.CreateNote(new("Empty", "After"));
        Assert.True(File.Exists(Disk(setup, "Empty/After.md")));

        // A file lost while the API was down comes back at the next start; the database is the source now.
        File.Delete(Disk(setup, "Empty/After.md"));
        var again = Boot(setup, "database");
        Assert.True(again.ServesDatabase);
        Assert.Equal(note.Markdown, File.ReadAllText(Disk(setup, "Empty/After.md")));
        Assert.Null(again.Detail);
    }

    [Fact]
    public async Task TheFirstSwitchIsRefusedWhenTheCopyDoesntMatchTheFiles()
    {
        if (TestDatabase.Server is null) return;
        using var fixture = new TestLibrary();
        var setup = Start(fixture);
        // A note the database can't hold (a NUL character) would be lost by the switch.
        fixture.Write("Empty/Zero.md", $"---\nid: {Guid.NewGuid()}\n---\n# Zero\n\nA\0B\n");

        var serving = Boot(setup, "database");
        Assert.False(serving.ServesDatabase);
        Assert.IsType<LibraryStore>(serving.Library);
        Assert.Contains("refused", serving.Detail);
        Assert.Equal("files", await setup.Db.ScalarAsync<string>("select store from library"));
    }

    [Fact]
    public async Task SwitchingBackBringsTheFilesUpToDateAndKeepsTheDatabasesBulkOperationsAnswering()
    {
        if (TestDatabase.Server is null) return;
        using var fixture = new TestLibrary();
        var setup = Start(fixture);
        var serving = Boot(setup, "database");
        Assert.True(serving.ServesDatabase, serving.Detail);
        var database = serving.Library;
        var kept = database.CreateNote(new("Empty", "Kept", InitialMarkdown: "# Kept\n\nWritten while the database served.\n"));
        database.CreateFolder(new("", "Box"));
        var applied = database.PreviewBulk(new(Guid.NewGuid(), "move", ["Empty/Kept.md"], "Box"));
        database.ApplyBulk(new(applied.OperationId, applied.Fingerprint));
        var prepared = database.PreviewBulk(new(Guid.NewGuid(), "duplicate", ["Box/Kept.md"]));
        var thread = new NoteCommentStore(setup.Paths, database, null, serving.DatabaseComments).Create(kept.Id, new(new(CommentAnchor.Page), "While the database served."));
        // A write-through that never reached the files.
        File.Delete(Disk(setup, "Box/Kept.md"));
        File.Delete(Path.Combine(fixture.Root, ".slate", "comments", kept.Id.ToString("D") + ".json"));

        var back = Boot(setup, "files");
        Assert.False(back.ServesDatabase, back.Detail);
        var files = Assert.IsType<LibraryStore>(back.Library);
        Assert.Equal("files", await setup.Db.ScalarAsync<string>("select store from library"));
        Assert.Null(await setup.Db.ScalarAsync<DateTime?>("select cutover_at from library"));
        Assert.Equal(database.Read(kept.Id).Markdown, files.Read(kept.Id).Markdown);
        Assert.Equal("Box/Kept.md", files.Read(kept.Id).Path);
        Assert.Equal(thread.Id, new NoteCommentStore(setup.Paths, files).Read(kept.Id).Threads.Single().Id);

        // What the database recorded about bulk operations still answers: status, a retry, and the IDs stay used.
        Assert.Equal("completed", files.BulkStatus(applied.OperationId).State);
        Assert.Equal("completed", files.ApplyBulk(new(applied.OperationId, applied.Fingerprint)).State);
        Assert.Throws<LibraryPreconditionException>(() => files.ApplyBulk(new(applied.OperationId, "not the fingerprint")));
        Assert.Equal("move", files.BulkOperationKind(applied.OperationId));
        Assert.Throws<LibraryConflictException>(() => files.ApplyBulk(new(prepared.OperationId, prepared.Fingerprint)));
        Assert.Throws<LibraryConflictException>(() => files.PreviewBulk(new(applied.OperationId, "delete", ["Box/Kept.md"])));
        Assert.Throws<LibraryConflictException>(() => files.PreviewBulk(new(prepared.OperationId, "delete", ["Box/Kept.md"])));
        Assert.Equal("prepared", files.BulkStatus(prepared.OperationId).State);

        // A later start still knows them, and the copy from the files runs again.
        var later = Boot(setup, "files");
        Assert.Equal("completed", ((LibraryStore)later.Library).BulkStatus(applied.OperationId).State);
        await LibraryMirror.SyncAsync(setup.Db.Source, ((LibraryStore)later.Library).Snapshot(), []);
    }

    [Fact]
    public async Task SwitchingBackIsRefusedWhileTheFilesCantTakeEverythingTheDatabaseHolds()
    {
        if (TestDatabase.Server is null) return;
        using var fixture = new TestLibrary();
        var setup = Start(fixture);
        var serving = Boot(setup, "database");
        var note = serving.Library.CreateNote(new("Empty", "Mine"));
        // A different note where the database's has to go: the export never overwrites it, so the files can't catch up.
        File.Delete(Disk(setup, "Empty/Mine.md"));
        fixture.Write("Empty/Mine.md", $"---\nid: {Guid.NewGuid()}\n---\n# Someone else\n");

        var back = Boot(setup, "files");
        Assert.True(back.ServesDatabase);
        Assert.Contains("refused", back.Detail);
        Assert.Equal("database", await setup.Db.ScalarAsync<string>("select store from library"));
        Assert.Equal(note.Id, back.Library.ReadPath("Empty/Mine.md").Id);
    }

    [Fact]
    public async Task ChangesMadeToTheFilesOutsideSlateAreTakenIntoTheDatabase()
    {
        if (TestDatabase.Server is null) return;
        using var fixture = new TestLibrary();
        var setup = Start(fixture);
        var serving = Boot(setup, "database");
        var path = Disk(setup, "Science/Databases/Note.md");
        // A Git pull or restore changes the files, then asks the library to reread them.
        File.WriteAllText(path, File.ReadAllText(path).Replace("From disk.", "Pulled from Git."));
        serving.Library.Refresh();
        Assert.Contains("Pulled from Git.", serving.Library.Read(fixture.NoteId).Markdown);
        Assert.False(serving.Import!.Pending);
        // The export check then has nothing to undo (it only gives the empty folder Empty its .gitkeep marker).
        var check = new ExportCheckService(serving, NullLogger<ExportCheckService>.Instance).RunOnce();
        Assert.Equal((1, 0), (check.Notes!.Rewritten, check.Notes.Failed));
        Assert.Contains("Pulled from Git.", File.ReadAllText(path));
        Assert.Equal(2L, await setup.Db.ScalarAsync<long>($"select max(revision) from item_versions where item_id = '{fixture.NoteId}'"));
    }

    [Fact]
    public async Task SwitchingBackRemovesWhatTheDatabaseDeletedWhenTheFilesMissedIt()
    {
        if (TestDatabase.Server is null) return;
        using var fixture = new TestLibrary();
        var setup = Start(fixture);
        var serving = Boot(setup, "database");
        var database = serving.Library;
        var gone = database.CreateNote(new("Empty", "Gone", InitialMarkdown: "# Gone\n\nDeleted while the database served.\n"));
        var comments = new NoteCommentStore(setup.Paths, database, null, serving.DatabaseComments);
        var thread = comments.Create(fixture.NoteId, new(new(CommentAnchor.Page), "Resolved and removed later."));
        var commentFile = Path.Combine(fixture.Root, ".slate", "comments", fixture.NoteId.ToString("D") + ".json");
        var withThread = File.ReadAllText(commentFile);
        var noteFile = File.ReadAllText(Disk(setup, "Empty/Gone.md"));
        database.Delete(new("Empty/Gone.md", false));
        comments.DeleteComment(fixture.NoteId, thread.Id, thread.Comments[0].Id);
        // Both deletes committed, but the files missed them (a write-through that failed just before a restart).
        File.WriteAllText(Disk(setup, "Empty/Gone.md"), noteFile);
        File.WriteAllText(commentFile, withThread);
        // A note the database never had is someone's work: it stays.
        fixture.Write("Empty/Unknown.md", $"---\nid: {Guid.NewGuid()}\n---\n# Unknown\n");

        var back = Boot(setup, "files");
        Assert.False(back.ServesDatabase, back.Detail);
        Assert.False(File.Exists(Disk(setup, "Empty/Gone.md")));
        Assert.Throws<FileNotFoundException>(() => back.Library.Read(gone.Id));
        Assert.Empty(new NoteCommentStore(setup.Paths, back.Library).Read(fixture.NoteId).Threads);
        Assert.True(File.Exists(Disk(setup, "Empty/Unknown.md")));
    }

    [Fact]
    public void AFirstSwitchThatCantReadTheCommentsLeavesTheFilesServing()
    {
        if (TestDatabase.Server is null) return;
        using var fixture = new TestLibrary();
        var setup = Start(fixture);
        var folder = Path.Combine(fixture.Root, ".slate", "comments");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, fixture.NoteId.ToString("D") + ".json"), "{ not json");

        var serving = Boot(setup, "database");
        Assert.False(serving.ServesDatabase);
        Assert.Contains("refused", serving.Detail);
    }

    [Fact]
    public async Task AFirstSwitchThatCantMarkTheLibraryLeavesNothingSwitched()
    {
        if (TestDatabase.Server is null) return;
        using var fixture = new TestLibrary();
        var setup = Start(fixture);
        // A directory where the marker goes: the switch stops before the database records it.
        Directory.CreateDirectory(Disk(setup, ".slate/database-serves"));
        var serving = Boot(setup, "database");
        Assert.False(serving.ServesDatabase);
        Assert.Contains("refused", serving.Detail);
        Assert.Equal(0L, await setup.Db.ScalarAsync<long>("select count(*) from library where store = 'database'"));
    }

    [Fact]
    public void ARefreshWaitsForCommentFilesTheDatabaseHasntWrittenAndAGitImportWritesThemFirst()
    {
        if (TestDatabase.Server is null) return;
        using var fixture = new TestLibrary();
        var setup = Start(fixture);
        var serving = Boot(setup, "database");
        var storage = serving.DatabaseComments!;
        var comments = new NoteCommentStore(setup.Paths, serving.Library, null, storage);
        var file = Disk(setup, $".slate/comments/{fixture.NoteId:D}.json");
        Directory.CreateDirectory(file);
        comments.Create(fixture.NoteId, new(new(CommentAnchor.Page), "Kept anyway."));
        Assert.True(storage.Behind);
        // Rereading the files now would put the older comment file back over the reply.
        Assert.Throws<LibraryConflictException>(() => serving.Library.Refresh());

        Directory.Delete(file);
        serving.Library.RefreshAfterGitImport([]);
        Assert.False(storage.Behind);
        Assert.Contains("Kept anyway.", File.ReadAllText(file));
        Assert.Equal("Kept anyway.", storage.Load(fixture.NoteId).Threads.Single().Comments[0].Body);
        serving.Library.Refresh();
        Assert.Equal("Kept anyway.", storage.Load(fixture.NoteId).Threads.Single().Comments[0].Body);
    }

    [Fact]
    public void AGitImportWaitsWhileAChangeTheFilesMissedStillCantBeWritten()
    {
        if (TestDatabase.Server is null) return;
        using var fixture = new TestLibrary();
        var setup = Start(fixture);
        var serving = Boot(setup, "database");
        var storage = serving.DatabaseComments!;
        var comments = new NoteCommentStore(setup.Paths, serving.Library, null, storage);
        var file = Disk(setup, $".slate/comments/{fixture.NoteId:D}.json");
        Directory.CreateDirectory(file);
        comments.Create(fixture.NoteId, new(new(CommentAnchor.Page), "Only in the database."));

        // Git changes another note while the comment file still can't be written: taking the files in now would drop it.
        var other = serving.Library.CreateNote(new("Empty", "Other", InitialMarkdown: "# Other\n\nBefore.\n"));
        File.WriteAllText(Disk(setup, "Empty/Other.md"), File.ReadAllText(Disk(setup, "Empty/Other.md")).Replace("Before.", "Pulled."));
        Assert.Throws<LibraryConflictException>(() => serving.Library.RefreshAfterGitImport(["Empty/Other.md"]));
        Assert.True(serving.Import!.Pending);
        Assert.Equal("Only in the database.", storage.Load(fixture.NoteId).Threads.Single().Comments[0].Body);
        Assert.DoesNotContain("Pulled.", serving.Library.Read(other.Id).Markdown);

        // Once it can be written, the waiting import catches up and takes Git's change in.
        Directory.Delete(file);
        Assert.True(serving.Import.Settle(NullLogger.Instance));
        Assert.False(serving.Import.Pending);
        Assert.Contains("Only in the database.", File.ReadAllText(file));
        Assert.Equal("Only in the database.", storage.Load(fixture.NoteId).Threads.Single().Comments[0].Body);
        Assert.Contains("Pulled.", serving.Library.Read(other.Id).Markdown);
    }

    [Fact]
    public void AGitImportWaitingOverARestartStillWritesFirstWhatTheFilesMissed()
    {
        if (TestDatabase.Server is null) return;
        using var fixture = new TestLibrary();
        var setup = Start(fixture);
        var serving = Boot(setup, "database");
        var storage = serving.DatabaseComments!;
        var comments = new NoteCommentStore(setup.Paths, serving.Library, null, storage);
        var file = Disk(setup, $".slate/comments/{fixture.NoteId:D}.json");
        Directory.CreateDirectory(file);
        comments.Create(fixture.NoteId, new(new(CommentAnchor.Page), "Only in the database."));
        // A folder whose write-through failed too: a file is in its way.
        File.WriteAllText(Disk(setup, "Box"), "in the way");
        try { serving.Library.CreateFolder(new("", "Box")); } catch (IOException) { }
        Assert.True(serving.Library.FolderExists("Box"));

        var other = serving.Library.CreateNote(new("Empty", "Other", InitialMarkdown: "# Other\n\nBefore.\n"));
        File.WriteAllText(Disk(setup, "Empty/Other.md"), File.ReadAllText(Disk(setup, "Empty/Other.md")).Replace("Before.", "Pulled."));
        Assert.Throws<LibraryConflictException>(() => serving.Library.RefreshAfterGitImport(["Empty/Other.md"]));
        Assert.True(serving.Import!.Pending);

        // The process stops; what's in the way goes. On the next start, which changes the files missed isn't known, so
        // the waiting import checks them all and writes them before it takes Git's change in.
        Directory.Delete(file);
        File.Delete(Disk(setup, "Box"));
        var restarted = Boot(setup, "database");
        Assert.False(restarted.Import!.Pending);
        Assert.Contains("Only in the database.", File.ReadAllText(file));
        Assert.Equal("Only in the database.", restarted.DatabaseComments!.Load(fixture.NoteId).Threads.Single().Comments[0].Body);
        Assert.True(Directory.Exists(Disk(setup, "Box")));
        Assert.True(restarted.Library.FolderExists("Box"));
        Assert.Contains("Pulled.", restarted.Library.Read(other.Id).Markdown);
    }

    [Fact]
    public void AGitImportTakesInTheCommentFilesGitChangedEvenWhileTheirWriteIsPending()
    {
        if (TestDatabase.Server is null) return;
        using var fixture = new TestLibrary();
        var setup = Start(fixture);
        var serving = Boot(setup, "database");
        var storage = serving.DatabaseComments!;
        var comments = new NoteCommentStore(setup.Paths, serving.Library, null, storage);
        var relative = $".slate/comments/{fixture.NoteId:D}.json";
        var file = Disk(setup, relative);
        Directory.CreateDirectory(file);
        var thread = comments.Create(fixture.NoteId, new(new(CommentAnchor.Page), "Saved in the database."));
        Assert.True(storage.Behind);
        Directory.Delete(file);

        // Git brings the same comment file in, with the reply worded differently: Git's version is the one taken in.
        var pulled = NoteCommentStore.Serialize(storage.Load(fixture.NoteId)).Replace("Saved in the database.", "Changed in Git.");
        File.WriteAllText(file, pulled);
        serving.Library.RefreshAfterGitImport([relative]);
        Assert.Equal("Changed in Git.", storage.Load(fixture.NoteId).Threads.Single(t => t.Id == thread.Id).Comments[0].Body);
    }

    [Fact]
    public async Task FilesDontServeWhileTheDatabaseThatServedLastCantBeReached()
    {
        if (TestDatabase.Server is null) return;
        using var fixture = new TestLibrary();
        var setup = Start(fixture);
        Assert.True(Boot(setup, "database").ServesDatabase);

        await using var unreachable = new SlateDatabase("Host=127.0.0.1;Port=1;Timeout=1;Pooling=false");
        var files = new LibraryStore(setup.Paths, null, null, null, setup.Assets);
        var refused = Assert.Throws<InvalidOperationException>(() =>
            LibraryCutover.Decide("files", unreachable, setup.Paths, files, setup.Assets, null, NullLogger.Instance, TimeSpan.FromSeconds(2)));
        Assert.Contains("served the library last", refused.Message);

        // Nor while the connection string is missing altogether.
        await using var unset = new SlateDatabase(null);
        Assert.Contains("not set", Assert.Throws<InvalidOperationException>(() =>
            LibraryCutover.Decide("files", unset, setup.Paths, new LibraryStore(setup.Paths, null, null, null, setup.Assets), setup.Assets, null, NullLogger.Instance)).Message);

        // Once it's back and has brought the files up to date, they serve, and a later start needs no database.
        Assert.False(Boot(setup, "files").ServesDatabase);
        var later = LibraryCutover.Decide("files", unreachable, setup.Paths, new LibraryStore(setup.Paths, null, null, null, setup.Assets), setup.Assets, null,
            NullLogger.Instance, TimeSpan.FromSeconds(2));
        Assert.False(later.ServesDatabase);
    }

    [Fact]
    public async Task ShareLinksAndNotificationsMoveWithTheLibraryAndAFolderChangeClosesItsLinksInItsTransaction()
    {
        if (TestDatabase.Server is null) return;
        using var fixture = new TestLibrary();
        var setup = Start(fixture);
        var before = StateStores(setup, Boot(setup, "files"));
        var (noteLink, _) = before.Shares.Create(fixture.NoteId, new(7, "Before"));
        var (folderLink, folderToken) = before.Shares.CreateForFolder("Science", new("Science", true, null, null));
        var actor = new NotificationActor(CommentAuthor.Agent, "Claude");
        before.Notifications.NotesAdded(actor, "mcp", [new LibraryStore(setup.Paths).Read(fixture.NoteId)]);

        var serving = Boot(setup, "database");
        Assert.True(serving.ServesDatabase, serving.Detail);
        var during = StateStores(setup, serving);
        Assert.Equal(new[] { folderLink.Id, noteLink.Id }.Order(), during.Shares.ListAll().Select(s => s.Id).Order());
        Assert.Equal(2L, await setup.Db.ScalarAsync<long>("select count(*) from shares"));
        Assert.Single(during.Notifications.List(null, true, null, 0).Items);

        // Changes are kept in the database and written through to the files.
        var (later, _) = during.Shares.Create(fixture.NoteId, new(null, "During"));
        Assert.Equal(0, during.Notifications.MarkRead(null, new(All: true)).Unread);
        Assert.Contains(later.Id.ToString(), File.ReadAllText(State(setup).Shares));

        // A refused rename closes nothing; one that commits closes the folder's link in its own transaction.
        serving.Library.CreateFolder(new("", "Taken"));
        Assert.Throws<LibraryConflictException>(() => serving.Library.Rename(new("Science", "Taken")));
        Assert.NotNull(during.Shares.Open(folderToken, count: false));
        serving.Library.Rename(new("Science", "Physics"));
        Assert.Null(during.Shares.Open(folderToken, count: false));
        Assert.NotNull(await setup.Db.ScalarAsync<DateTime?>($"select revoked_at from shares where id = '{folderLink.Id}'"));
        Assert.Contains("revokedAt", File.ReadAllText(State(setup).Shares));

        // Switching back, the files hold all of it.
        var back = Boot(setup, "files");
        Assert.False(back.ServesDatabase, back.Detail);
        var after = StateStores(setup, back);
        Assert.Equal(new[] { noteLink.Id, later.Id }.Order(), after.Shares.ListAll().Select(s => s.Id).Order());
        Assert.Null(after.Shares.Open(folderToken, count: false));
        Assert.Equal(0, after.Notifications.Summary(null).Unread);
    }

    [Fact]
    public async Task ALibraryTheDatabaseAlreadyServedHasItsShareLinksCopiedInNotWiped()
    {
        if (TestDatabase.Server is null) return;
        using var fixture = new TestLibrary();
        var setup = Start(fixture);
        var files = StateStores(setup, Boot(setup, "files"));
        var (link, token) = files.Shares.Create(fixture.NoteId, new(7, "Kept"));
        files.Notifications.NotesAdded(new NotificationActor(CommentAuthor.Agent, "Claude"), "mcp", [new LibraryStore(setup.Paths).Read(fixture.NoteId)]);

        // The switch made by a build from before share links moved: nothing names their files.
        var earlier = LibraryCutover.Decide("database", setup.Database, setup.Paths, new LibraryStore(setup.Paths, null, null, null, setup.Assets), setup.Assets, null,
            NullLogger.Instance, TimeSpan.FromSeconds(5));
        Assert.True(earlier.ServesDatabase, earlier.Detail);
        Assert.Equal(0L, await setup.Db.ScalarAsync<long>("select count(*) from shares"));

        // This build copies them in on its first start, rather than writing the empty tables over the files.
        var serving = Boot(setup, "database");
        Assert.True(serving.ServesDatabase, serving.Detail);
        Assert.NotNull(serving.DatabaseShares);
        Assert.Equal(1L, await setup.Db.ScalarAsync<long>("select count(*) from shares"));
        Assert.Contains(link.Id.ToString(), File.ReadAllText(State(setup).Shares));
        var during = StateStores(setup, serving);
        Assert.NotNull(during.Shares.Open(token, count: false));
        Assert.Single(during.Notifications.List(null, true, null, 0).Items);

        // Later starts don't copy them again: the database holds them.
        during.Shares.Revoke(link.Id);
        var again = Boot(setup, "database");
        Assert.Null(StateStores(setup, again).Shares.Open(token, count: false));
    }
}
