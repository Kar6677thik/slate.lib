using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Slate.Lib.Api;
using Slate.Lib.Api.Database;
using Slate.Lib.Core;
using Xunit;

namespace Slate.Lib.Tests;

/// <summary>Phase 2: the library copied into Postgres and checked. Needs SLATE_TEST_POSTGRES, like <see cref="DatabaseTests"/>.</summary>
public sealed class MirrorTests
{
    private static IReadOnlyList<LibraryEntry> ListAll(LibraryStore library, string folder)
    {
        var entries = new List<LibraryEntry>();
        for (int? page = 0; page is { } current;)
        {
            var listing = library.List(folder, current);
            entries.AddRange(listing.Entries);
            page = listing.NextPage;
        }
        return entries;
    }

    private static Task<MirrorComparison> Compare(TestDatabase db, LibraryStore library, IReadOnlyList<AssetMetadata>? assets = null) =>
        LibraryMirror.CompareAsync(db.Source, library.Snapshot(), assets ?? [], folder => ListAll(library, folder));

    [Fact]
    public async Task TheCopyHoldsEveryNoteExactlyAndEveryFolder()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        using var fixture = new TestLibrary();
        Guid tagged = Guid.NewGuid();
        fixture.Write("Café/Crème brûlée.md", $"---\nid: {tagged}\ntags: [cooking, french]\nstatus: draft\ncreated: 2026-01-02\n---\n# Crème brûlée\n\nCaramel ☕\r\nwith CRLF kept as stored.\n");
        var library = new LibraryStore(new LibraryPaths(fixture.Root));

        var first = await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        Assert.Equal((2, 0, 0), (first.Inserted, first.Updated, first.Deleted));
        Assert.True((await Compare(db, library)).Matches);

        var source = library.Read(tagged).Markdown;
        Assert.Equal(source, await db.ScalarAsync<string>($"select body from items where id = '{tagged}'"));
        Assert.True(await db.ScalarAsync<bool>($"select front_matter -> 'tags' ? 'french' and front_matter ->> 'status' = 'draft' from items where id = '{tagged}'"));
        Assert.Equal(new DateTime(2026, 1, 2), (await db.ScalarAsync<DateTime>($"select created_at from items where id = '{tagged}'")).Date);
        Assert.Equal(1L, await db.ScalarAsync<long>($"select count(*) from item_versions where item_id = '{tagged}'"));
        // Every folder, including an empty one and the ones that only hold other folders.
        Assert.Equal(["Café", "Empty", "Science", "Science/Databases"], await Folders(db));
        // The database's own folder listing: subfolders and notes only (ignore.txt is not a note), matched without regard to case.
        Assert.Equal(["Databases"], (await LibraryMirror.ListFolderAsync(db.Source, "science")).Select(e => e.Name));

        // Listings come back in the library's own order (folders first, then names without regard to case), not the database's collation.
        fixture.Write("Order/b.md", $"---\nid: {Guid.NewGuid()}\n---\n# b\n");
        fixture.Write("Order/A.md", $"---\nid: {Guid.NewGuid()}\n---\n# A\n");
        fixture.Write("Order/_c.md", $"---\nid: {Guid.NewGuid()}\n---\n# c\n");
        fixture.Write("Order/Z/z.md", $"---\nid: {Guid.NewGuid()}\n---\n# z\n");
        library.Refresh();
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        Assert.Equal(ListAll(library, "Order").Select(e => e.Name), (await LibraryMirror.ListFolderAsync(db.Source, "Order")).Select(e => e.Name));
        Assert.True((await Compare(db, library)).Matches);

        // Running again with nothing changed writes nothing.
        var again = await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        Assert.Equal((0, 0, 0), (again.Inserted, again.Updated, again.Deleted));
        Assert.Equal(1L, await db.ScalarAsync<long>($"select count(*) from item_versions where item_id = '{tagged}'"));
    }

    [Fact]
    public async Task EditsRenamesSwapsAndDeletesCarryOver()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        using var fixture = new TestLibrary();
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), gone = Guid.NewGuid();
        fixture.Write("Notes/A.md", $"---\nid: {a}\n---\n# A\n");
        fixture.Write("Notes/B.md", $"---\nid: {b}\n---\n# B\n");
        fixture.Write("Old/Gone.md", $"---\nid: {gone}\n---\n# Gone\n");
        var library = new LibraryStore(new LibraryPaths(fixture.Root));
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);

        // Swap A and B's paths, rename a folder by case only, edit a note, and delete a folder with its note.
        string Full(string path) => Path.Combine(fixture.Root, path);
        File.Move(Full("Notes/A.md"), Full("Notes/tmp.md"));
        File.Move(Full("Notes/B.md"), Full("Notes/A.md"));
        File.Move(Full("Notes/tmp.md"), Full("Notes/B.md"));
        Directory.Move(Full("Science"), Full("science-tmp"));
        Directory.Move(Full("science-tmp"), Full("science"));
        File.AppendAllText(Full("science/Databases/Note.md"), "\nEdited.");
        Directory.Delete(Full("Old"), true);
        library.Refresh();

        var run = await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        Assert.Equal((0, 3, 1), (run.Inserted, run.Updated, run.Deleted));
        Assert.True((await Compare(db, library)).Matches);
        Assert.Equal("Notes/B.md", await db.ScalarAsync<string>($"select path from items where id = '{a}'"));
        Assert.Equal(2L, await db.ScalarAsync<long>($"select revision from items where id = '{fixture.NoteId}'"));
        Assert.EndsWith("Edited.", await db.ScalarAsync<string>($"select body from item_versions where item_id = '{fixture.NoteId}' and revision = 2"));
        Assert.Equal(["Empty", "Notes", "science", "science/Databases"], await Folders(db));
    }

    [Fact]
    public async Task TheCheckFindsACopyThatDrifted()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        using var fixture = new TestLibrary();
        var library = new LibraryStore(new LibraryPaths(fixture.Root));
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);

        await db.ExecuteAsync($"update items set body = body || ' tampered' where id = '{fixture.NoteId}'");
        await db.ExecuteAsync("delete from folders where path = 'Empty'");
        await db.ExecuteAsync("insert into items (id, kind, path, title) values (gen_random_uuid(), 'note', 'Stray.md', 'Stray')");
        var check = await Compare(db, library);
        Assert.False(check.Matches);
        Assert.Contains(check.Examples, d => d is { Kind: "different", What: "body", Where: "Science/Databases/Note.md" });
        Assert.Contains(check.Examples, d => d is { Kind: "missing", What: "folder", Where: "Empty" });
        Assert.Contains(check.Examples, d => d is { Kind: "extra", What: "note", Where: "Stray.md" });
        Assert.Contains(check.Examples, d => d is { Kind: "extra", What: "listing entry", Where: "Stray.md" });

        // The next run puts it right.
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        Assert.True((await Compare(db, library)).Matches);
    }

    [Fact]
    public async Task AttachmentsAndTheNotesThatUseThemAreCopied()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        using var fixture = new TestLibrary();
        var picture = new AssetMetadata(Guid.NewGuid(), "diagram.png", "image/png", 68, DateTimeOffset.Parse("2026-03-04T05:06:07+05:30"), new string('a', 64), ".png", true);
        var unknown = Guid.NewGuid();
        Guid note = Guid.NewGuid();
        fixture.Write("Science/Pictures.md", $"---\nid: {note}\n---\n# Pictures\n\n{AssetReferences.ForNote("Science/Pictures.md", picture)}\n\n![gone](asset://{unknown})\n");
        var library = new LibraryStore(new LibraryPaths(fixture.Root));

        var run = await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), [picture]);
        Assert.Equal((1, 1), (run.Assets, run.AssetLinks));
        Assert.Equal(picture.Id, await db.ScalarAsync<Guid>($"select asset_id from item_assets where item_id = '{note}'"));
        Assert.Equal("diagram.png", await db.ScalarAsync<string>($"select original_filename from assets where id = '{picture.Id}'"));
        Assert.True((await Compare(db, library, [picture])).Matches);

        // An attachment removed from the catalog goes, and its links with it.
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        Assert.Equal(0L, await db.ScalarAsync<long>("select count(*) from item_assets"));
        Assert.Equal(0L, await db.ScalarAsync<long>("select count(*) from assets"));
    }

    [Fact]
    public async Task TheServiceCopiesOnceTheDatabaseIsReadyAndReportsAMatch()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        using var fixture = new TestLibrary();
        var library = new LibraryStore(new LibraryPaths(fixture.Root));
        var assets = new AssetStore(Options.Create(new AssetOptions { RootPath = Path.Combine(fixture.DerivedRoot, "assets") }));
        await using var database = new SlateDatabase(db.ConnectionString);

        var off = new LibraryMirrorService(database, library, assets, enabled: false, NullLogger<LibraryMirrorService>.Instance);
        Assert.Equal("Off", off.Status.State);

        var mirror = new LibraryMirrorService(database, library, assets, enabled: true, NullLogger<LibraryMirrorService>.Instance, new LibraryPaths(fixture.Root));
        Assert.Equal("Waiting", mirror.Status.State);
        var startup = new DatabaseStartupService(database, NullLogger<DatabaseStartupService>.Instance);
        await startup.StartAsync(CancellationToken.None);
        await (startup.ExecuteTask ?? Task.CompletedTask);

        var status = await mirror.RunAsync(CancellationToken.None);
        Assert.Equal("InSync", status.State);
        Assert.Equal(library.LibraryVersion, status.LibraryVersion);
        Assert.Equal(1, status.Comparison!.Items);
        Assert.Equal(4, status.Comparison.Listings); // The root, Empty, Science and Science/Databases.
        // Read back through the database store too: the note by id and by path, and one page of each of the 4 folders.
        Assert.Equal(6, status.Comparison.Reads);
    }

    [Fact]
    public async Task ReadsThroughTheDatabaseStoreAreComparedWithTheFiles()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        using var fixture = new TestLibrary();
        var paths = new LibraryPaths(fixture.Root);
        var library = new LibraryStore(paths);
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        var store = new DatabaseLibraryStore(db.Source, paths, library, () => { });
        var (reads, differences) = LibraryMirror.CompareReads(library, store, library.Snapshot());
        Assert.Equal(6, reads);
        Assert.Empty(differences);

        // A copy that drifted shows up in what a reader would get.
        await db.ExecuteAsync($"update items set title = 'Wrong' where id = '{fixture.NoteId}'");
        (_, differences) = LibraryMirror.CompareReads(library, store, library.Snapshot());
        Assert.Contains(new MirrorDifference("different", "read: note", "Science/Databases/Note.md"), differences);
        Assert.Contains(differences, d => d.What == "read: listing page 0" && d.Where == "Science/Databases");
        await db.ExecuteAsync($"delete from items where id = '{fixture.NoteId}'");
        (_, differences) = LibraryMirror.CompareReads(library, store, library.Snapshot());
        Assert.Contains(new MirrorDifference("different", "read: note (FileNotFoundException)", "Science/Databases/Note.md"), differences);

        // Paging follows the files' pages even when the database can't answer one: both pages of a 101-note folder are reported.
        for (var i = 0; i < 101; i++) fixture.Write($"Paging/n{i:D3}.md", $"---\nid: {Guid.NewGuid()}\n---\n# {i}\n");
        library.Refresh();
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        await db.ExecuteAsync("delete from folders where path = 'Paging'");
        (_, differences) = LibraryMirror.CompareReads(library, store, library.Snapshot());
        Assert.Contains(new MirrorDifference("different", "read: listing page 0 (DirectoryNotFoundException)", "Paging"), differences);
        Assert.Contains(new MirrorDifference("different", "read: listing page 1 (DirectoryNotFoundException)", "Paging"), differences);

        // A cancelled check stops instead of reading on.
        Assert.Throws<OperationCanceledException>(() => LibraryMirror.CompareReads(library, store, library.Snapshot(), new CancellationToken(true)));
    }

    private static async Task<string[]> Folders(TestDatabase db)
    {
        var folders = new List<string>();
        await using var command = db.Source.CreateCommand("select path from folders order by path collate \"C\"");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) folders.Add(reader.GetString(0));
        return [.. folders];
    }

    [Fact]
    public async Task ANoteThePostgresCantHoldIsReportedWithoutStoppingTheCopy()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        using var fixture = new TestLibrary();
        var picture = new AssetMetadata(Guid.NewGuid(), "p.png", "image/png", 68, DateTimeOffset.UtcNow, new string('b', 64), ".png", true);
        Guid odd = Guid.NewGuid(), mover = Guid.NewGuid();
        fixture.Write("Odd.md", $"---\nid: {odd}\n---\n# Odd\n\nSee {AssetReferences.ForNote("Odd.md", picture)}\n");
        fixture.Write("Mover.md", $"---\nid: {mover}\n---\n# Mover\n");
        var library = new LibraryStore(new LibraryPaths(fixture.Root));
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), [picture]);

        // An outside edit puts a NUL in Odd.md and moves it to Other.md, and Mover.md takes its old path.
        File.Move(Path.Combine(fixture.Root, "Odd.md"), Path.Combine(fixture.Root, "Other.md"));
        File.AppendAllText(Path.Combine(fixture.Root, "Other.md"), "A NUL \0 from an outside edit.\n");
        File.Move(Path.Combine(fixture.Root, "Mover.md"), Path.Combine(fixture.Root, "Odd.md"));
        library.Refresh();

        var run = await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), [picture]);
        Assert.Equal((1, 1), (run.Updated, run.Deleted)); // Mover moves into the freed path; the NUL note's copy goes.
        Assert.Equal(0, run.AssetLinks);
        var check = await Compare(db, library);
        Assert.Equal(1, check.Different);
        Assert.Contains(check.Examples, d => d.Where == "Other.md" && d.What.Contains("NUL"));
        check = await Compare(db, library, [picture]);
        // Only the NUL note itself: its body, and its entry in the root listing. Nothing else is out of step.
        Assert.Equal((1, 0, 1), (check.Missing, check.Extra, check.Different));
        Assert.Contains(check.Examples, d => d is { Kind: "missing", What: "listing entry", Where: "Other.md" });

        // A NUL that only appears once YAML is decoded (an escape in the front matter) is dropped from the parsed copy.
        Guid escaped = Guid.NewGuid();
        fixture.Write("Escaped.md", $"---\nid: {escaped}\ntags: [\"a\\0b\"]\n---\n# Escaped\n");
        library.Refresh();
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), [picture]);
        Assert.True(await db.ScalarAsync<bool>($"select front_matter -> 'tags' ? 'ab' from items where id = '{escaped}'"));
        // The same goes for a title, even one saved through Slate: the note keeps its row and its history, and its title
        // (in the library, its listing entry and the copy) just drops the NUL.
        var saved = library.Read(escaped);
        library.Update(escaped, new(saved.Markdown.Replace("tags:", "title: \"E\\0x\"\ntags:"), saved.Revision));
        Assert.Equal("Ex", library.Read(escaped).Title); // parsing drops it, so nothing built from the title carries it
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), [picture]);
        Assert.Equal("Ex", await db.ScalarAsync<string>($"select title from items where id = '{escaped}'"));
        Assert.Equal(2L, await db.ScalarAsync<long>($"select count(*) from item_versions where item_id = '{escaped}'"));
        Assert.Equal((1, 0, 1), ((check = await Compare(db, library, [picture])).Missing, check.Extra, check.Different));

        // Slate itself refuses to save one, but still renames a note that already has one, without failing halfway.
        var note = library.Read(fixture.NoteId);
        Assert.Throws<InvalidDataException>(() => library.Update(note.Id, new(note.Markdown + "\0", note.Revision)));
        library.Rename(new("Other.md", "Renamed"));
        Assert.Equal("Renamed.md", library.Read(odd).Path);
    }

    [Fact]
    public async Task AHugeNoteIsCopiedLikeAnyOther()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        using var fixture = new TestLibrary();
        // 200,000 distinct numbers: about 1.3 MB of source, under Slate's 2 MiB limit, but its full search vector would be
        // over Postgres's 1 MB limit for one.
        Guid huge = Guid.NewGuid();
        fixture.Write("Huge.md", $"---\nid: {huge}\n---\n# Huge\n\n{string.Join(' ', Enumerable.Range(1, 200_000))}\n");
        var library = new LibraryStore(new LibraryPaths(fixture.Root));

        var run = await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        Assert.Equal(2, run.Inserted);
        Assert.True((await Compare(db, library)).Matches);
        // Still searchable by its title and the start of its body.
        Assert.True(await db.ScalarAsync<bool>($"select search @@ to_tsquery('simple', 'huge') and search @@ to_tsquery('english', '12345') from items where id = '{huge}'"));
    }

    [Fact]
    public async Task NamesTheDatabaseCantTellApartAreNamedBeforeAnythingChanges()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        // The theta symbol ϴ (U+03F4) and θ: different names to .NET ignoring case (θ's capital is Θ, not ϴ), and both
        // already in NFC, which the library requires, but one name to lower() in any Unicode-aware locale. Only meaningful
        // where lower() does fold them (not the C locale).
        if (!await db.ScalarAsync<bool>("select lower(U&'\\03F4') = U&'\\03B8'")) return;
        using var fixture = new TestLibrary();
        var library = new LibraryStore(new LibraryPaths(fixture.Root));
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        var notes = await db.ScalarAsync<long>("select count(*) from items");

        fixture.Write("\u03B8.md", $"---\nid: {Guid.NewGuid()}\n---\n# theta\n");
        fixture.Write("\u03F4.md", $"---\nid: {Guid.NewGuid()}\n---\n# theta symbol\n");
        library.Refresh();
        Assert.Equal(2, library.Snapshot().Notes.Count(n => n.Path is "\u03B8.md" or "\u03F4.md")); // two notes to the library
        var refused = await Assert.ThrowsAsync<MirrorRefusedException>(() => LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []));
        Assert.Contains("\u03B8.md", refused.Message);
        Assert.Contains("\u03F4.md", refused.Message);
        Assert.Equal(notes, await db.ScalarAsync<long>("select count(*) from items"));
    }

    [Fact]
    public void ALibraryThatFailedToRereadIsNotCopied()
    {
        using var fixture = new TestLibrary();
        var library = new LibraryStore(new LibraryPaths(fixture.Root));
        library.Snapshot();
        // A reread that fails partway leaves an incomplete list of notes; copying it would delete the rest from the database.
        fixture.Write("Clash.md", $"---\nid: {fixture.NoteId}\n---\n# Same ID as another note\n");
        var before = library.LibraryVersion;
        Assert.ThrowsAny<Exception>(library.Refresh);
        Assert.NotEqual(before, library.LibraryVersion); // so the mirror runs, and reports the failure
        Assert.Contains("incomplete", Assert.Throws<MirrorRefusedException>(() => library.Snapshot()).Message);
        File.Delete(Path.Combine(fixture.Root, "Clash.md"));
        library.Refresh();
        Assert.Contains(library.Snapshot().Notes, n => n.Id == fixture.NoteId);
    }

    [Fact]
    public async Task ADeletedNoteKeepsItsVersionsAndCarriesOnFromThemWhenItComesBack()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        using var fixture = new TestLibrary();
        var library = new LibraryStore(new LibraryPaths(fixture.Root));
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        var note = library.Read(fixture.NoteId);
        library.Update(note.Id, new(note.Markdown + "\nSecond.", note.Revision));
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        var source = library.Read(fixture.NoteId).Markdown;

        library.Delete(new(note.Path, false));
        Assert.Equal(1, (await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), [])).Deleted);
        Assert.Equal(2L, await db.ScalarAsync<long>($"select count(*) from item_versions where item_id = '{fixture.NoteId}'"));

        // Recovered with the same id: a new row, numbered after the versions it kept.
        fixture.Write(note.Path, source);
        library.Refresh();
        var run = await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        Assert.Equal((1, 0), (run.Inserted, run.Updated));
        Assert.Equal(3L, await db.ScalarAsync<long>($"select revision from items where id = '{fixture.NoteId}'"));
        Assert.Equal([1L, 2L, 3L], await db.ListAsync<long>($"select revision from item_versions where item_id = '{fixture.NoteId}' order by revision"));
        Assert.True((await Compare(db, library)).Matches);
    }

    [Fact]
    public async Task OnceTheDatabaseServesTheLibraryTheCopyFromTheFilesStops()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        using var fixture = new TestLibrary();
        var library = new LibraryStore(new LibraryPaths(fixture.Root));
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        Assert.Equal("files", await db.ScalarAsync<string>("select store from library"));

        await db.ExecuteAsync("update library set store = 'database', cutover_at = now()");
        library.Delete(new("Science/Databases/Note.md", false));
        var refused = await Assert.ThrowsAsync<MirrorRefusedException>(() => LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []));
        Assert.Contains("serves the library", refused.Message);
        Assert.Equal(1L, await db.ScalarAsync<long>("select count(*) from items"));
    }

    [Fact]
    public async Task ADatabaseHoldingAnotherLibraryIsLeftAlone()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        using var first = new TestLibrary();
        using var second = new TestLibrary();
        var one = new LibraryStore(new LibraryPaths(first.Root));
        var other = new LibraryStore(new LibraryPaths(second.Root));
        Assert.NotEqual(one.LibraryId, other.LibraryId);
        await LibraryMirror.SyncAsync(db.Source, one.Snapshot(), []);
        var notes = await db.ScalarAsync<long>("select count(*) from items");

        // Copying a second library into the same database is refused before anything changes.
        var refused = await Assert.ThrowsAsync<MirrorRefusedException>(() => LibraryMirror.SyncAsync(db.Source, other.Snapshot(), []));
        Assert.Contains("different library", refused.Message);
        Assert.Equal(notes, await db.ScalarAsync<long>("select count(*) from items"));
        Assert.Equal(1L, await db.ScalarAsync<long>("select count(*) from library"));
        Assert.True((await Compare(db, one)).Matches);

        // The service reports that as a failure, and a second manual run inside 30 seconds doesn't try again.
        await using var database = new SlateDatabase(db.ConnectionString);
        var startup = new DatabaseStartupService(database, NullLogger<DatabaseStartupService>.Instance);
        await startup.StartAsync(CancellationToken.None);
        await (startup.ExecuteTask ?? Task.CompletedTask);
        var assets = new AssetStore(Options.Create(new AssetOptions { RootPath = Path.Combine(second.DerivedRoot, "assets") }));
        var mirror = new LibraryMirrorService(database, other, assets, enabled: true, NullLogger<LibraryMirrorService>.Instance);
        await Assert.ThrowsAsync<MirrorRefusedException>(() => mirror.RunAsync(CancellationToken.None, manual: true));
        Assert.Equal("Failed", mirror.Status.State);
        Assert.Contains("different library", mirror.Status.Detail);
        Assert.Equal("Failed", (await mirror.RunAsync(CancellationToken.None, manual: true)).State);
    }

    [Fact]
    public async Task TheServiceCopiesAgainWhenOnlyAttachmentsChange()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        using var fixture = new TestLibrary();
        var library = new LibraryStore(new LibraryPaths(fixture.Root));
        var assets = new AssetStore(Options.Create(new AssetOptions { RootPath = Path.Combine(fixture.DerivedRoot, "assets") }));
        await using var database = new SlateDatabase(db.ConnectionString);
        var startup = new DatabaseStartupService(database, NullLogger<DatabaseStartupService>.Instance);
        await startup.StartAsync(CancellationToken.None);
        await (startup.ExecuteTask ?? Task.CompletedTask);

        var mirror = new LibraryMirrorService(database, library, assets, enabled: true, NullLogger<LibraryMirrorService>.Instance);
        await mirror.StartAsync(CancellationToken.None);
        try
        {
            await Until(() => mirror.Status.State == "InSync");
            Assert.Equal(0, mirror.Status.LastRun!.Assets);
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNgYGD4DwABBAEAwS2OUAAAAABJRU5ErkJggg==");
            await assets.UploadAsync(Guid.NewGuid(), "dot.png", "image/png", new MemoryStream(png), png.Length, null, CancellationToken.None);
            await Until(() => mirror.Status is { State: "InSync", LastRun.Assets: 1 });
            Assert.Equal(1L, await db.ScalarAsync<long>("select count(*) from assets"));

            // A run asked for by hand with nothing changed returns the last result rather than starting over.
            var before = mirror.Status.SyncedAt;
            Assert.Equal(before, (await mirror.RunAsync(CancellationToken.None, manual: true)).SyncedAt);
            // And only one manual run starts every 30 seconds, even once something changed (the background worker copies
            // that within seconds anyway).
            await mirror.StopAsync(CancellationToken.None);
            await assets.UploadAsync(Guid.NewGuid(), "dot2.png", "image/png", new MemoryStream(png), png.Length, null, CancellationToken.None);
            var started = await mirror.RunAsync(CancellationToken.None, manual: true);
            Assert.NotEqual(before, started.SyncedAt);
            Assert.Equal(2, started.LastRun!.Assets);
            await assets.UploadAsync(Guid.NewGuid(), "dot3.png", "image/png", new MemoryStream(png), png.Length, null, CancellationToken.None);
            Assert.Equal(started.SyncedAt, (await mirror.RunAsync(CancellationToken.None, manual: true)).SyncedAt);
        }
        finally { await mirror.StopAsync(CancellationToken.None); }
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var waited = 0; !condition(); waited += 100)
        {
            if (waited > 15_000) throw new TimeoutException("The mirror didn't get there in time.");
            await Task.Delay(100);
        }
    }
}
