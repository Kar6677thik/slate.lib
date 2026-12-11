using System.Security.Cryptography;
using System.Text;
using Slate.Lib.Api;
using Slate.Lib.Core;
using Xunit;

namespace Slate.Lib.Tests;

/// <summary>
/// What every <see cref="ILibraryStore"/> must do, whatever it keeps the library in: the behaviour the API, MCP and web
/// clients see. Phase 3 of docs/STORAGE.md runs these against the file store and the database store alike, so the two
/// can't drift. Each test starts from a fresh <see cref="TestLibrary"/>: Science/Databases/Note.md (fixture.NoteId,
/// titled "A real note"), Science/ignore.txt, a hidden .hidden.md, and an empty folder Empty.
/// </summary>
public abstract class LibraryStoreContract
{
    /// <summary>A store serving the fixture's library, as it stands on disk when called.</summary>
    protected abstract ILibraryStore Open(TestLibrary fixture);

    /// <summary>
    /// Whether this store can follow <see cref="LibraryStore.PathComparison"/> here. The contract is exact-case lookups
    /// off Windows, and the database store always meets it. The file store can be no stricter than the volume it reads, so
    /// on a case-insensitive volume off Windows (macOS's default) it answers wrong-case paths, and the case check doesn't
    /// apply to it there. Production runs on a case-sensitive Linux volume, where the check runs, as it does in CI.
    /// </summary>
    protected virtual bool CaseFollowsPlatform(TestLibrary fixture) => true;

    /// <summary>True when this store can't run here (the database store without SLATE_TEST_POSTGRES); its tests then pass vacuously.</summary>
    protected virtual bool Unavailable => false;

    private static string Note(Guid id, string heading, string body = "") => $"---\nid: {id}\n---\n# {heading}\n\n{body}";

    [Fact]
    public void ReadsANoteByIdAndByPath()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var byId = store.Read(fixture.NoteId);
        Assert.Equal(("Science/Databases/Note.md", "A real note"), (byId.Path, byId.Title));
        Assert.Contains("From disk.", byId.Markdown);
        Assert.Equal(byId, store.ReadPath("Science/Databases/Note.md"));
        Assert.True(store.ContainsNote(fixture.NoteId));
        Assert.False(store.ContainsNote(Guid.NewGuid()));
        Assert.Equal(1, store.NoteCount);
    }

    [Fact]
    public void ARevisionIsTheHashOfIdPathAndSource()
    {
        // Clients hold revisions across restarts and across a switch of store, so every store computes the same one.
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var note = store.Read(fixture.NoteId);
        Assert.Equal(Revision(note.Id, note.Path, note.Markdown), note.Revision);
        Assert.Matches("^\"[0-9a-f]{64}\"$", note.Revision);
    }

    [Fact]
    public void MissingThingsAndWrongKindsFailWithTheirOwnErrors()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        Assert.Throws<FileNotFoundException>(() => store.Read(Guid.NewGuid()));
        Assert.Throws<FileNotFoundException>(() => store.ReadPath("Science/Nope.md"));
        Assert.Throws<ArgumentException>(() => store.ReadPath("Science/ignore.txt"));
        Assert.Throws<DirectoryNotFoundException>(() => store.List("Nowhere", 0));
        Assert.Throws<ArgumentException>(() => store.List("", -1));
        Assert.ThrowsAny<ArgumentException>(() => store.ReadPath("../outside.md"));
        Assert.Throws<FileNotFoundException>(() => store.Update(Guid.NewGuid(), new("x", "\"0\"")));
    }

    [Fact]
    public void PathsMatchCaseTheWayThePlatformDoes()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        if (!CaseFollowsPlatform(fixture)) return;
        if (LibraryStore.PathComparison == StringComparison.Ordinal)
        {
            Assert.Throws<FileNotFoundException>(() => store.ReadPath("Science/Databases/note.md"));
            // A wrong-case folder on the way is a missing folder. Either way the API answers 404.
            Assert.Throws<DirectoryNotFoundException>(() => store.ReadPath("science/databases/Note.md"));
            Assert.Throws<DirectoryNotFoundException>(() => store.List("science", 0));
        }
        else
        {
            // Where case doesn't matter, a differently-cased path names the same note, with the same revision, and a save
            // with that revision is accepted.
            var alias = store.ReadPath("science/databases/note.md");
            Assert.Equal(("science/databases/note.md", fixture.NoteId), (alias.Path, alias.Id));
            Assert.Equal(store.Read(fixture.NoteId).Revision, alias.Revision);
            store.Update(alias.Id, new(alias.Markdown + "\nSaved through a differently-cased path.", alias.Revision));
        }
    }

    [Fact]
    public void ListingsPutFoldersFirstThenNamesIgnoringCaseAHundredAPage()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        for (var i = 0; i < 103; i++) fixture.Write($"Paging/n{i:D3}.md", Note(Guid.NewGuid(), $"Note {i}"));
        fixture.Write("Paging/B.md", Note(Guid.NewGuid(), "Capital B"));
        fixture.Write("Paging/a.md", Note(Guid.NewGuid(), "small a"));
        fixture.Write("Paging/zeta/inside.md", Note(Guid.NewGuid(), "Inside"));
        fixture.Write("Paging/Alpha/inside.md", Note(Guid.NewGuid(), "Inside"));
        fixture.Write("Paging/.hidden.md", Note(Guid.NewGuid(), "Hidden"));
        fixture.Write("Paging/readme.txt", "not a note");
        var store = Open(fixture);

        var first = store.List("Paging", 0);
        Assert.Equal(("Paging", 100, 1), (first.Path, first.Entries.Count, first.NextPage));
        var second = store.List("Paging", 1);
        Assert.Equal((7, (int?)null), (second.Entries.Count, second.NextPage));
        var names = first.Entries.Concat(second.Entries).Select(e => e.Name).ToArray();
        Assert.Equal(["Alpha", "zeta", "a.md", "B.md"], names[..4]);
        Assert.Equal("n102.md", names[^1]);
        Assert.DoesNotContain(".hidden.md", names);
        Assert.DoesNotContain("readme.txt", names);

        var folder = first.Entries[0];
        Assert.Equal(new LibraryEntry("Alpha", "Paging/Alpha", true, null, null), folder);
        Assert.Equal("Capital B", first.Entries.Single(e => e.Name == "B.md").Title);
        // The root lists folders and notes the same way; Empty shows even though it holds nothing.
        Assert.Equal(["Empty", "Paging", "Science"], store.List("", 0).Entries.Select(e => e.Name));
        Assert.Empty(store.List("Empty", 0).Entries);
    }

    [Fact]
    public void CreatingANoteFillsInWhatIsMissing()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var id = Guid.NewGuid();
        var created = store.CreateNote(new("Empty", "Fresh", Id: id));
        Assert.Equal(("Empty/Fresh.md", "Fresh", $"---\nid: {id:D}\n---\n\n# Fresh\n\n"), (created.Path, created.Title, created.Markdown));
        Assert.Equal(created, store.Read(id));

        var withSource = store.CreateNote(new("Empty", "Given.md", InitialMarkdown: "# Given\r\n\r\nText"));
        Assert.Equal("Empty/Given.md", withSource.Path);
        Assert.Equal(withSource.Id, NoteDocument.Parse(withSource.Markdown, withSource.Path).Id);
        Assert.Contains("# Given\n\nText", withSource.Markdown);
        Assert.Equal(["Fresh.md", "Given.md"], store.List("Empty", 0).Entries.Select(e => e.Name));
    }

    [Fact]
    public void NamesThatDifferOnlyInCaseAreRefused()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        Assert.Throws<LibraryConflictException>(() => store.CreateNote(new("Science/Databases", "NOTE")));
        Assert.Throws<LibraryConflictException>(() => store.CreateFolder(new("", "science")));
        Assert.Throws<LibraryConflictException>(() => store.CreateNote(new("Empty", "Other", Id: fixture.NoteId)));
        store.CreateNote(new("Empty", "Other"));
        store.Move(new("Science/Databases/Note.md", "Empty"));
        Assert.Throws<LibraryConflictException>(() => store.Rename(new("Empty/Note.md", "OTHER")));
        store.Copy(new("Empty/Note.md", "Empty"));
        Assert.Throws<LibraryConflictException>(() => store.Rename(new("Empty/Note copy.md", "note")));
    }

    [Fact]
    public void SavingNeedsTheCurrentRevisionAndKeepsTheId()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var note = store.Read(fixture.NoteId);
        var saved = store.Update(note.Id, new(note.Markdown + "\nMore.", note.Revision));
        Assert.NotEqual(note.Revision, saved.Revision);
        Assert.Equal(saved, store.Read(note.Id));

        Assert.Throws<LibraryPreconditionException>(() => store.Update(note.Id, new(note.Markdown + "\nStale.", note.Revision)));
        Assert.Equal(saved.Markdown, store.Read(note.Id).Markdown);
        Assert.Throws<InvalidDataException>(() => store.Update(note.Id, new(Note(Guid.NewGuid(), "Other id"), saved.Revision)));
        Assert.Throws<InvalidDataException>(() => store.Update(note.Id, new(saved.Markdown + "\0", saved.Revision)));
        Assert.Throws<InvalidDataException>(() => store.Update(note.Id, new(saved.Markdown + new string('x', NoteDocument.MaxBytes), saved.Revision)));
        // Saving the same text again changes nothing, not even the revision.
        Assert.Equal(saved, store.Update(note.Id, new(saved.Markdown, saved.Revision)));
    }

    [Fact]
    public void RenamingANoteKeepsItsIdAndRemembersTheOldName()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var before = store.Read(fixture.NoteId);
        var result = store.Rename(new("Science/Databases/Note.md", "Renamed"));
        Assert.Equal(new LibraryMutation("Science/Databases/Renamed.md", false, fixture.NoteId), result);
        var after = store.Read(fixture.NoteId);
        Assert.Equal("Science/Databases/Renamed.md", after.Path);
        Assert.Contains("Note", NoteDocument.Parse(after.Markdown, after.Path).Aliases);
        Assert.NotEqual(before.Revision, after.Revision);
        Assert.Throws<FileNotFoundException>(() => store.ReadPath("Science/Databases/Note.md"));
    }

    [Fact]
    public void FoldersRenameMoveAndCarryTheirNotes()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        Assert.Equal(new LibraryMutation("Science/Data", true), store.Rename(new("Science/Databases", "Data")));
        Assert.Equal("Science/Data/Note.md", store.Read(fixture.NoteId).Path);
        Assert.Equal(new LibraryMutation("Empty/Data", true), store.Move(new("Science/Data", "Empty")));
        Assert.Equal("Empty/Data/Note.md", store.Read(fixture.NoteId).Path);
        Assert.Throws<ArgumentException>(() => store.Move(new("Empty", "Empty/Data")));
        Assert.False(store.FolderExists("Science/Data"));
        Assert.True(store.FolderExists("Empty/Data"));
        Assert.Equal(new ItemDetails("Empty", true, 2), store.Details("Empty"));
    }

    [Fact]
    public void CopiesGetTheNextFreeNameAndANewId()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var first = store.Copy(new("Science/Databases/Note.md", "Science/Databases"));
        var second = store.Copy(new("Science/Databases/Note.md", "Science/Databases"));
        Assert.Equal(("Science/Databases/Note copy.md", "Science/Databases/Note copy 2.md"), (first.Path, second.Path));
        Assert.NotEqual(fixture.NoteId, first.Id);
        Assert.NotEqual(first.Id, second.Id);
        var copy = store.Read(first.Id!.Value);
        Assert.Equal(store.Read(fixture.NoteId).Markdown.Replace(fixture.NoteId.ToString("D"), first.Id.Value.ToString("D")), copy.Markdown);

        var folder = store.Copy(new("Science/Databases", "Empty"));
        Assert.Equal(("Empty/Databases copy", true), (folder.Path, folder.IsDirectory));
        Assert.Equal(3, store.List("Empty/Databases copy", 0).Entries.Count);
        Assert.Throws<ArgumentException>(() => store.Copy(new("Empty", "Empty/Databases copy")));
        // A folder holding anything but notes and folders (Science has ignore.txt) isn't copied.
        Assert.Throws<InvalidDataException>(() => store.Copy(new("Science", "Empty")));
        Assert.Equal(6, store.NoteCount);
    }

    [Fact]
    public void DeletingAFolderNeedsConfirmationUnlessItIsEmpty()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        Assert.Throws<LibraryConflictException>(() => store.Delete(new("Science", false)));
        Assert.True(store.ContainsNote(fixture.NoteId));
        store.Delete(new("Empty", false));
        Assert.False(store.FolderExists("Empty"));
        store.Delete(new("Science", true));
        Assert.False(store.ContainsNote(fixture.NoteId));
        Assert.Equal(0, store.NoteCount);
        Assert.Empty(store.List("", 0).Entries);
    }

    [Fact]
    public void ACaptureIsSavedOnceAndLandsInTheInbox()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var capture = new CaptureNoteRequest(Guid.NewGuid(), "Remember the milk", CapturedAt: new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero));
        var saved = store.Capture(capture);
        Assert.StartsWith("inbox/2026-12-11-remember-the-milk-", saved.Path);
        Assert.Equal(capture.CaptureId, saved.Id);
        Assert.Equal(saved, store.Capture(capture)); // a retry returns the same note
        Assert.Throws<LibraryConflictException>(() => store.Capture(capture with { Content = "Something else" }));
        Assert.Throws<ArgumentException>(() => store.Capture(new(Guid.NewGuid(), "has a \0 NUL")));
    }

    [Fact]
    public void EveryChangeMovesTheLibraryVersionOn()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var seen = new HashSet<string> { store.LibraryVersion };
        void Changed() => Assert.True(seen.Add(store.LibraryVersion), "The library version didn't change.");
        var note = store.CreateNote(new("Empty", "One")); Changed();
        store.Update(note.Id, new(note.Markdown + "x", note.Revision)); Changed();
        store.CreateFolder(new("", "Two")); Changed();
        store.Rename(new("Two", "Three")); Changed();
        store.Move(new("Empty/One.md", "Three")); Changed();
        store.Copy(new("Three/One.md", "Three")); Changed();
        store.Delete(new("Three", true)); Changed();
        var unchanged = store.LibraryVersion;
        store.Read(fixture.NoteId); store.List("", 0); store.Snapshot();
        Assert.Equal(unchanged, store.LibraryVersion);
    }

    [Fact]
    public void FolderListenersHearBeforeAFolderGoes()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        // Listeners (share links closing) run before the folder goes, so they can still look at it; the store's own
        // methods must work from inside one.
        var heard = new List<(string Folder, bool StillThere)>();
        store.FoldersChanged += folder => { if (folder is not null) heard.Add((folder, store.FolderExists(folder))); };
        store.Rename(new("Science/Databases", "Data"));
        Assert.Contains(("Science/Databases", true), heard);
        heard.Clear();
        store.Delete(new("Empty", false));
        Assert.Contains(("Empty", true), heard);

        // A listener that can't do its part (a share link it couldn't close) stops the change.
        store.FoldersChanged += folder => { if (folder == "Science/Data") throw new InvalidOperationException("Can't close its links."); };
        Assert.Throws<InvalidOperationException>(() => store.Rename(new("Science/Data", "Other")));
        Assert.Throws<InvalidOperationException>(() => store.Delete(new("Science/Data", true)));
        Assert.True(store.FolderExists("Science/Data"));
        Assert.Equal("Science/Data/Note.md", store.Read(fixture.NoteId).Path);
    }

    [Fact]
    public void ASnapshotHoldsEveryNoteWithItsSourceAndEveryFolder()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        store.CreateNote(new("Empty", "Two"));
        var snapshot = store.Snapshot();
        Assert.Equal(store.LibraryVersion, snapshot.Version);
        Assert.Equal(["Empty/Two.md", "Science/Databases/Note.md"], snapshot.Notes.Select(n => n.Path));
        Assert.Equal(store.Read(fixture.NoteId).Markdown, snapshot.Notes.Single(n => n.Id == fixture.NoteId).Source);
        Assert.Equal(["Empty", "Science", "Science/Databases"], snapshot.Folders);
        Assert.Equal(2, store.AllNotes().Count);
        Assert.Equal(["Science/Databases/Note.md"], store.NotesIn("Science", true).Select(e => e.Path));
        Assert.Empty(store.NotesIn("Science", false));
    }

    [Fact]
    public void ABulkMoveIsPreviewedAppliedOnceAndReportedAfterwards()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var other = store.CreateNote(new("Science", "Other"));
        var preview = store.PreviewBulk(new(Guid.NewGuid(), "move", ["Science/Databases/Note.md", "Science/Other.md"], "Empty"));
        Assert.Equal(("move", 2), (preview.Operation, preview.NoteCount));
        // An operation ID is used once.
        Assert.Throws<LibraryConflictException>(() => store.PreviewBulk(new(preview.OperationId, "move", ["Science/Other.md"], "Empty")));

        Assert.Throws<LibraryPreconditionException>(() => store.ApplyBulk(new(preview.OperationId, "not the fingerprint")));
        Assert.Equal(("Science/Databases/Note.md", "Science/Other.md"), (store.Read(fixture.NoteId).Path, store.Read(other.Id).Path));
        Assert.Equal("prepared", store.BulkStatus(preview.OperationId).State);
        var applied = store.ApplyBulk(new(preview.OperationId, preview.Fingerprint));
        Assert.Equal("completed", applied.State);
        Assert.Equal("Empty/Note.md", store.Read(fixture.NoteId).Path);
        Assert.Equal("Empty/Other.md", store.Read(other.Id).Path);
        // Applying again (a retry) reports the same result without doing it twice.
        Assert.Equal(applied.State, store.ApplyBulk(new(preview.OperationId, preview.Fingerprint)).State);
        Assert.Equal("completed", store.BulkStatus(preview.OperationId).State);
        Assert.Equal("move", store.BulkOperationKind(preview.OperationId));
    }

    [Fact]
    public void ADailyNoteIsMadeOnceADay()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var day = store.Daily(new(new DateOnly(2026, 12, 11)));
        Assert.Equal(day, store.Daily(new(new DateOnly(2026, 12, 11))));
        Assert.NotEqual(day.Id, store.Daily(new(new DateOnly(2026, 12, 12))).Id);
    }

    private static string Revision(Guid id, string path, string source)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in new[] { id.ToString("D"), path, source })
        {
            var bytes = Encoding.UTF8.GetBytes(part);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }
        return '"' + Convert.ToHexStringLower(hash.GetHashAndReset()) + '"';
    }
}

/// <summary>The contract, against the Markdown file store.</summary>
public sealed class FileLibraryStoreContractTests : LibraryStoreContract
{
    protected override ILibraryStore Open(TestLibrary fixture) => new LibraryStore(new LibraryPaths(fixture.Root));

    protected override bool CaseFollowsPlatform(TestLibrary fixture) =>
        Directory.Exists(Path.Combine(fixture.Root, "science")) == (LibraryStore.PathComparison == StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The contract, against the database store: each test's library is copied into a fresh database, and reads come from
/// there. Changes still go through the file store for now, and the copy catches up after each one. Needs
/// SLATE_TEST_POSTGRES, like <see cref="DatabaseTests"/>.
/// </summary>
public sealed class DatabaseLibraryStoreContractTests : LibraryStoreContract, IDisposable
{
    private readonly List<TestDatabase> databases = [];

    protected override bool Unavailable => TestDatabase.Server is null;

    protected override ILibraryStore Open(TestLibrary fixture)
    {
        var db = TestDatabase.CreateAsync().GetAwaiter().GetResult();
        databases.Add(db);
        Slate.Lib.Api.Database.DatabaseMigrator.MigrateAsync(db.Source).GetAwaiter().GetResult();
        var paths = new LibraryPaths(fixture.Root);
        var files = new LibraryStore(paths);
        void Copy() => Slate.Lib.Api.Database.LibraryMirror.SyncAsync(db.Source, files.Snapshot(), []).GetAwaiter().GetResult();
        Copy();
        return new Slate.Lib.Api.Database.DatabaseLibraryStore(db.Source, paths, files, Copy);
    }

    public void Dispose()
    {
        foreach (var db in databases) db.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
