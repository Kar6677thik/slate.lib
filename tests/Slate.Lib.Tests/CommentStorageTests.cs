using System.Text.Json;
using Slate.Lib.Api;
using Slate.Lib.Api.Database;
using Slate.Lib.Core;
using Xunit;

namespace Slate.Lib.Tests;

public sealed class FileCommentStoreContractTests : CommentStoreContract
{
    protected override NoteCommentStore Comments(TestLibrary fixture, LibraryPaths paths, ILibraryStore library) => new(paths, library);
}

/// <summary>
/// Comments kept in the database (step 8 of docs/STORAGE.md) and written through to their files, and the export check
/// that puts the files right (step 7). Needs SLATE_TEST_POSTGRES, like <see cref="DatabaseTests"/>.
/// </summary>
public sealed class DatabaseCommentStoreContractTests : CommentStoreContract, IDisposable
{
    private readonly List<TestDatabase> databases = [];

    protected override bool Unavailable => TestDatabase.Server is null;

    protected override NoteCommentStore Comments(TestLibrary fixture, LibraryPaths paths, ILibraryStore library) =>
        new(paths, library, null, Storage(paths));

    private DatabaseCommentFiles Storage(LibraryPaths paths)
    {
        var db = Database();
        return new DatabaseCommentFiles(db.Source, new CommentFiles(paths));
    }

    private TestDatabase Database()
    {
        var db = TestDatabase.CreateAsync().GetAwaiter().GetResult();
        databases.Add(db);
        DatabaseMigrator.MigrateAsync(db.Source).GetAwaiter().GetResult();
        return db;
    }

    public void Dispose()
    {
        foreach (var db in databases) db.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private static string FileOf(TestLibrary fixture, Guid noteId) => Path.Combine(fixture.Root, ".slate", "comments", noteId.ToString("D") + ".json");

    [Fact]
    public async Task CommentsAreKeptInTheDatabaseAndWrittenThroughToTheirFile()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var paths = new LibraryPaths(fixture.Root);
        var library = new LibraryStore(paths);
        var db = Database();
        var storage = new DatabaseCommentFiles(db.Source, new CommentFiles(paths));
        var comments = new NoteCommentStore(paths, library, null, storage);

        var question = comments.Create(fixture.NoteId, new(new(CommentAnchor.Text, "From disk", "real note\n\n", "."), "What does this mean?"));
        var page = comments.Create(fixture.NoteId, new(new(CommentAnchor.Page), "A page note."));
        var answer = library.CreateNote(new("Science", "Explainer.md", "Explainer", InitialMarkdown: "# Explainer\n\nThe answer.\n"));
        comments.Reply(fixture.NoteId, question.Id, new("Answered here.", new(CommentAuthor.Agent, "Claude"), answer.Id));
        comments.SetHidden(fixture.NoteId, page.Id, new(true));

        // In the database, in the order the file lists them, with the linked note's title and path as linked.
        Assert.Equal([question.Id, page.Id], await db.ListAsync<Guid>($"select id from comment_threads where item_id = '{fixture.NoteId}' order by position"));
        Assert.Equal(["What does this mean?", "Answered here."], await db.ListAsync<string>($"select body from comments where thread_id = '{question.Id}' order by position"));
        Assert.Equal("Explainer", await db.ScalarAsync<string>($"select linked_title from comments where linked_item_id = '{answer.Id}'"));
        Assert.Equal("Science/Explainer.md", await db.ScalarAsync<string>($"select linked_path from comments where linked_item_id = '{answer.Id}'"));

        // And written through: the file holds exactly what the database does, byte for byte.
        var stored = storage.Load(fixture.NoteId);
        Assert.Equal(NoteCommentStore.Serialize(stored), File.ReadAllText(FileOf(fixture, fixture.NoteId)));
        Assert.Equal(0, storage.ExportFailures);
        Assert.True(stored.Threads[1].Hidden);
        Assert.Equal([fixture.NoteId], storage.NoteIds());

        // A linked note that's gone still shows the title and path it had.
        library.Delete(new("Science/Explainer.md", false));
        var linked = comments.Read(fixture.NoteId).Threads[0].Comments[^1].LinkedNote!;
        Assert.Equal(("Explainer", "Science/Explainer.md"), (linked.Title, linked.Path));

        // Deleting a thread's first comment deletes the thread, its comments with it.
        comments.DeleteComment(fixture.NoteId, question.Id, question.Comments[0].Id);
        Assert.Equal(0L, await db.ScalarAsync<long>($"select count(*) from comments where thread_id = '{question.Id}'"));
        Assert.Equal([page.Id], storage.Load(fixture.NoteId).Threads.Select(thread => thread.Id));
    }

    [Fact]
    public void AFailedWriteToACommentFileIsCountedAndTheExportCheckRewritesIt()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var paths = new LibraryPaths(fixture.Root);
        var library = new LibraryStore(paths);
        var files = new CommentFiles(paths);
        var storage = new DatabaseCommentFiles(Database().Source, files);
        var comments = new NoteCommentStore(paths, library, null, storage);

        // A directory where the file goes: the change stands in the database, and the failed write is counted.
        var file = FileOf(fixture, fixture.NoteId);
        Directory.CreateDirectory(file);
        comments.Create(fixture.NoteId, new(new(CommentAnchor.Page), "Kept anyway."));
        Assert.Equal(1, storage.ExportFailures);
        Assert.Equal("Kept anyway.", comments.Read(fixture.NoteId).Threads.Single().Comments[0].Body);
        Directory.Delete(file);

        var check = storage.VerifyFiles();
        Assert.Equal((1, 1, 0), (check.Checked, check.Rewritten, check.Failed));
        Assert.Equal(NoteCommentStore.Serialize(storage.Load(fixture.NoteId)), File.ReadAllText(file));

        // The same comments in another layout, with finer times than the database keeps, are left as they are.
        var thread = storage.Load(fixture.NoteId).Threads.Single();
        var finer = storage.Load(fixture.NoteId) with { Threads = [thread with { CreatedAt = thread.CreatedAt.AddTicks(3), UpdatedAt = thread.UpdatedAt.AddTicks(3) }] };
        var compact = JsonSerializer.Serialize(finer, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        File.WriteAllText(file, compact);
        Assert.True(storage.VerifyFiles().Clean);
        Assert.Equal(compact, File.ReadAllText(file));

        // A file edited by hand is put back.
        File.WriteAllText(file, compact.Replace("Kept anyway.", "Edited outside Slate."));
        Assert.Equal(1, storage.VerifyFiles().Rewritten);
        Assert.Contains("Kept anyway.", File.ReadAllText(file));

        // A file that names another note (or can't be read) may be the only copy of someone's comments: left alone, counted.
        var foreign = compact.Replace(fixture.NoteId.ToString("D"), Guid.NewGuid().ToString("D"));
        File.WriteAllText(file, foreign);
        Assert.Equal((0, 1), (storage.VerifyFiles().Rewritten, storage.VerifyFiles().Failed));
        Assert.Equal(foreign, File.ReadAllText(file));
        File.WriteAllText(file, compact);

        // A file for comments the database doesn't have is reported and left alone.
        var stray = Guid.NewGuid();
        files.Save(new(CommentLimits.SchemaVersion, stray, [new(Guid.NewGuid(), new(CommentAnchor.Page), CommentThread.Open, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null,
            [new(Guid.NewGuid(), new(CommentAuthor.User, "You"), "Not in the database.", DateTimeOffset.UtcNow)])]));
        var last = storage.VerifyFiles();
        Assert.Equal([".slate/comments/" + stray.ToString("D") + ".json"], last.Extra);
        Assert.Equal(0, last.Rewritten);
        Assert.True(File.Exists(FileOf(fixture, stray)));

        // The note's last thread goes, but its file can't be written: no rows are left to find it by, and the check still
        // empties the file.
        File.Delete(file);
        Directory.CreateDirectory(file);
        var only = storage.Load(fixture.NoteId).Threads.Single();
        comments.DeleteComment(fixture.NoteId, only.Id, only.Comments[0].Id);
        Assert.Equal(2, storage.ExportFailures);
        Directory.Delete(file);
        File.WriteAllText(file, compact);
        Assert.Equal(1, storage.VerifyFiles().Rewritten);
        Assert.Empty(files.Load(fixture.NoteId).Threads);
        Assert.Equal(0, storage.VerifyFiles().Rewritten);
    }

    [Fact]
    public async Task TheCopyFromTheFilesBringsEachNotesCommentsAcrossAndTheCheckComparesThem()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var paths = new LibraryPaths(fixture.Root);
        var library = new LibraryStore(paths);
        var files = new CommentFiles(paths);
        var comments = new NoteCommentStore(paths, library);
        var db = Database();
        var question = comments.Create(fixture.NoteId, new(new(CommentAnchor.Text, "From disk"), "Why?"));
        comments.Create(fixture.NoteId, new(new(CommentAnchor.Page), "And this?"));
        // A deleted note's comments, written before the database kept comments: times finer than a microsecond, not in UTC.
        var gone = Guid.NewGuid();
        var then = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.FromHours(5)).AddTicks(1234567);
        files.Save(new(CommentLimits.SchemaVersion, gone, [new(Guid.NewGuid(), new(CommentAnchor.Page), CommentThread.Resolved, then, then, then,
            [new(Guid.NewGuid(), new(CommentAuthor.User, "You"), "Old.", then)])]));

        Task<MirrorRun> Sync(IReadOnlyList<NoteCommentFile>? all) => LibraryMirror.SyncAsync(db.Source, library.Snapshot(), [], default, all);
        Task<MirrorComparison> Compare() => LibraryMirror.CompareAsync(db.Source, library.Snapshot(), [], folder => library.List(folder, 0).Entries, default, files.All());
        static string Describe(MirrorComparison c) => string.Join("; ", c.Examples.Select(e => $"{e.Kind} {e.What} {e.Where}"));

        Assert.Equal(2, (await Sync(files.All())).Comments);
        var first = await Compare();
        Assert.True(first.Matches, Describe(first));
        Assert.Equal(0, (await Sync(files.All())).Comments);
        Assert.Equal(then.UtcDateTime.AddTicks(-7), await db.ScalarAsync<DateTime>($"select created_at from comment_threads where item_id = '{gone}'"));

        // A change to the files shows as a difference until the next copy.
        comments.Reply(fixture.NoteId, question.Id, new("Because."));
        var changed = await Compare();
        Assert.Equal((0, 0, 1), (changed.Missing, changed.Extra, changed.Different));
        Assert.Equal(1, (await Sync(files.All())).Comments);
        Assert.True((await Compare()).Matches);

        // Without the files' comments the copy leaves the tables alone; with them, a file that's gone takes its rows.
        File.Delete(FileOf(fixture, gone));
        await Sync(null);
        Assert.Equal(1, (await Compare()).Extra);
        await Sync(files.All());
        Assert.True((await Compare()).Matches);
        Assert.Equal(0L, await db.ScalarAsync<long>($"select count(*) from comment_threads where item_id = '{gone}'"));

        // A thread that moves from one note's file to another's (a Git import) is copied across without tripping the keys,
        // whichever note the copy reaches first.
        var mine = files.Load(fixture.NoteId);
        var moving = mine.Threads[0];
        var other = Guid.NewGuid();
        files.Save(new(CommentLimits.SchemaVersion, other, [moving]));
        files.Save(mine with { Threads = [.. mine.Threads.Skip(1)] });
        await Sync(files.All());
        var afterMove = await Compare();
        Assert.True(afterMove.Matches, Describe(afterMove));
        Assert.Equal(other, await db.ScalarAsync<Guid>($"select item_id from comment_threads where id = '{moving.Id}'"));

        // Two files sharing a thread id (one copied by hand) stop the copy before it changes anything.
        var copy = Guid.NewGuid();
        File.WriteAllText(FileOf(fixture, copy), File.ReadAllText(FileOf(fixture, fixture.NoteId)).Replace(fixture.NoteId.ToString("D"), copy.ToString("D")));
        await Assert.ThrowsAsync<MirrorRefusedException>(() => Sync(files.All()));
    }

    [Fact]
    public async Task TheExportCheckPutsTheFilesRightFromTheDatabaseAndLeavesTheRestAlone()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var paths = new LibraryPaths(fixture.Root);
        var files = new LibraryStore(paths);
        var db = Database();
        await LibraryMirror.SyncAsync(db.Source, files.Snapshot(), []);
        var store = new DatabaseLibraryStore(db.Source, paths, files, () => { });
        var a = store.CreateNote(new("Empty", "A", InitialMarkdown: "# A\n\nFirst.\n"));
        var b = store.CreateNote(new("Empty", "B", InitialMarkdown: "# B\n\nSecond.\n"));
        store.CreateFolder(new("", "Kept"));
        var clean = store.VerifyExport();
        Assert.True(clean.Clean, string.Join(", ", clean.Extra));

        // The files drift: a note deleted, one edited, one moved, a folder removed, and things the database never had.
        File.Delete(Path.Combine(fixture.Root, "Empty", "A.md"));
        File.WriteAllText(Path.Combine(fixture.Root, "Empty", "B.md"), File.ReadAllText(Path.Combine(fixture.Root, "Empty", "B.md")).Replace("Second.", "Edited by hand."));
        File.Move(Path.Combine(fixture.Root, "Science", "Databases", "Note.md"), Path.Combine(fixture.Root, "Science", "Note.md"));
        Directory.Delete(Path.Combine(fixture.Root, "Kept"), true);
        fixture.Write("Extra.md", $"---\nid: {Guid.NewGuid()}\n---\n# Extra\n");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "Loose"));

        var check = store.VerifyExport();
        Assert.Equal((4, 0), (check.Rewritten, check.Failed));
        Assert.Equal(["Extra.md", "Loose"], check.Extra);
        foreach (var id in new[] { a.Id, b.Id, fixture.NoteId })
            Assert.Equal((store.Read(id).Path, store.Read(id).Markdown), (files.Read(id).Path, files.Read(id).Markdown));
        Assert.True(Directory.Exists(Path.Combine(fixture.Root, "Kept")));
        Assert.True(File.Exists(Path.Combine(fixture.Root, "Extra.md")));
        Assert.Equal((0, 0), (store.VerifyExport().Rewritten, store.VerifyExport().Failed));

        // An empty folder without its marker (an export that stopped partway) would be lost to Git, so it gets one.
        File.Delete(Path.Combine(fixture.Root, "Kept", ".gitkeep"));
        Assert.Equal(1, store.VerifyExport().Rewritten);
        Assert.True(File.Exists(Path.Combine(fixture.Root, "Kept", ".gitkeep")));

        // A repair that would overwrite a note the database doesn't know is refused and counted; the others still go ahead.
        File.Delete(Path.Combine(fixture.Root, "Empty", "A.md"));
        fixture.Write("Empty/A.md", $"---\nid: {Guid.NewGuid()}\n---\n# Someone else\n");
        File.Delete(Path.Combine(fixture.Root, "Empty", "B.md"));
        var blocked = store.VerifyExport();
        Assert.Equal((1, 1), (blocked.Rewritten, blocked.Failed));
        Assert.Contains("Someone else", File.ReadAllText(Path.Combine(fixture.Root, "Empty", "A.md")));
        Assert.Equal(store.Read(b.Id).Markdown, files.Read(b.Id).Markdown);
    }
}
