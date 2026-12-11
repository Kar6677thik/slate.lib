using System.Security.Cryptography;
using System.Text;
using Slate.Lib.Api;
using Slate.Lib.Api.Database;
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

    /// <summary>
    /// True for a store that keeps only notes and folders (the database). It copies a folder whole; the file store refuses
    /// a folder holding any other file, since it can't copy those yet.
    /// </summary>
    protected virtual bool KeepsOnlyNotes => false;

    protected static string Note(Guid id, string heading, string body = "") => $"---\nid: {id}\n---\n# {heading}\n\n{body}";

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

        // A note over the size limit is refused before anything is saved.
        Assert.Throws<InvalidDataException>(() => store.CreateNote(new("Empty", "Huge", InitialMarkdown: "# Huge\n\n" + new string('x', NoteDocument.MaxBytes))));
        Assert.Throws<FileNotFoundException>(() => store.ReadPath("Empty/Huge.md"));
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
        if (KeepsOnlyNotes)
        {
            Assert.Equal(new LibraryMutation("Empty/Science copy", true), store.Copy(new("Science", "Empty")));
            Assert.Equal(3, store.NotesIn("Empty/Science copy", true).Count);
            Assert.Equal(9, store.NoteCount);
        }
        else
        {
            // A folder holding anything but notes and folders (Science has ignore.txt) isn't copied.
            Assert.Throws<InvalidDataException>(() => store.Copy(new("Science", "Empty")));
            Assert.Equal(6, store.NoteCount);
        }
    }

    [Fact]
    public void DeletingAFolderNeedsConfirmationUnlessItIsEmpty()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        fixture.Write("Loose/readme.txt", "not a note");
        var store = Open(fixture);
        Assert.Throws<LibraryConflictException>(() => store.Delete(new("Science", false)));
        Assert.True(store.ContainsNote(fixture.NoteId));
        // A folder holding only a file that isn't a note still needs confirmation.
        Assert.Throws<LibraryConflictException>(() => store.Delete(new("Loose", false)));
        Assert.True(store.FolderExists("Loose"));
        store.Delete(new("Loose", true));
        Assert.False(File.Exists(Path.Combine(fixture.Root, "Loose", "readme.txt")));
        store.Delete(new("Empty", false));
        Assert.False(store.FolderExists("Empty"));
        store.Delete(new("Science", true));
        Assert.False(store.ContainsNote(fixture.NoteId));
        Assert.Equal(0, store.NoteCount);
        Assert.Empty(store.List("", 0).Entries);
    }

    [Fact]
    public void ADeletedNoteCanBeRecoveredUnderItsOwnId()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var before = store.Read(fixture.NoteId);
        store.Delete(new("Science/Databases/Note.md", false));
        Assert.False(store.ContainsNote(fixture.NoteId));
        var back = store.Recover(new("Empty", "Note", Id: fixture.NoteId, InitialMarkdown: before.Markdown));
        // Initial Markdown is tidied the same way for every new note: one newline at the end.
        Assert.Equal(("Empty/Note.md", before.Markdown.TrimEnd() + "\n"), (back.Path, back.Markdown));
        Assert.Equal(back, store.Read(fixture.NoteId));
        Assert.Throws<LibraryConflictException>(() => store.Recover(new("Empty", "Again", Id: fixture.NoteId)));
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
    public void ABulkCopyGivesNewIdsAndPointsLinksInsideItAtTheCopies()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        store.CreateFolder(new("", "Project"));
        store.CreateFolder(new("Project", "Parts"));
        var b = store.CreateNote(new("Project/Parts", "B"));
        var a = store.CreateNote(new("Project", "A", InitialMarkdown: $"See [[id:{b.Id}|B]] and [B](Parts/B.md) and [outside](../Science/Databases/Note.md)."));
        var preview = store.PreviewBulk(new(Guid.NewGuid(), "copy", ["Project", "Project/A.md"], "Empty"));
        // The note inside the selected folder isn't copied twice.
        Assert.Equal((2, "Empty/Project"), (preview.NoteCount, Assert.Single(preview.Items).DestinationPath));
        Assert.Equal(3, store.NoteCount);
        store.ApplyBulk(new(preview.OperationId, preview.Fingerprint));

        Assert.Equal(5, store.NoteCount);
        var copyA = store.ReadPath("Empty/Project/A.md");
        var copyB = store.ReadPath("Empty/Project/Parts/B.md");
        Assert.NotEqual(a.Id, copyA.Id);
        Assert.NotEqual(b.Id, copyB.Id);
        Assert.Contains($"[[id:{copyB.Id}|B]]", copyA.Markdown);
        Assert.Contains("[B](Parts/B.md)", copyA.Markdown);
        Assert.Contains("[outside](../../Science/Databases/Note.md)", copyA.Markdown);
        Assert.Equal(a, store.Read(a.Id));

        // Copying again beside the copy names it as a single copy would.
        var again = store.PreviewBulk(new(Guid.NewGuid(), "copy", ["Project"], "Empty"));
        Assert.Equal("Empty/Project copy", Assert.Single(again.Items).DestinationPath);
        var duplicate = store.PreviewBulk(new(Guid.NewGuid(), "duplicate", ["Project/A.md"]));
        Assert.Equal("Project/A copy.md", Assert.Single(duplicate.Items).DestinationPath);
        store.ApplyBulk(new(duplicate.OperationId, duplicate.Fingerprint));
        Assert.NotEqual(a.Id, store.ReadPath("Project/A copy.md").Id);
    }

    [Fact]
    public void ABulkRenameRemembersTheOldNameAndADeleteTakesEverythingSelected()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        Assert.Throws<ArgumentException>(() => store.PreviewBulk(new(Guid.NewGuid(), "rename", ["Science/Databases/Note.md", "Empty"], NewName: "Two")));
        Assert.Throws<ArgumentException>(() => store.PreviewBulk(new(Guid.NewGuid(), "rename", ["Science/Databases/Note.md"], NewName: "Note")));
        var rename = store.PreviewBulk(new(Guid.NewGuid(), "rename", ["Science/Databases/Note.md"], NewName: "Renamed"));
        store.ApplyBulk(new(rename.OperationId, rename.Fingerprint));
        var renamed = store.Read(fixture.NoteId);
        Assert.Equal("Science/Databases/Renamed.md", renamed.Path);
        Assert.Contains("Note", NoteDocument.Parse(renamed.Markdown, renamed.Path).Aliases);
        // Changing only the case of a name is a rename too, wherever the library runs.
        var recase = store.PreviewBulk(new(Guid.NewGuid(), "rename", ["Science/Databases/Renamed.md"], NewName: "RENAMED"));
        store.ApplyBulk(new(recase.OperationId, recase.Fingerprint));
        Assert.Equal("Science/Databases/RENAMED.md", store.Read(fixture.NoteId).Path);
        Assert.Equal(["RENAMED.md"], store.List("Science/Databases", 0).Entries.Select(e => e.Name));

        store.CreateFolder(new("", "Old"));
        store.CreateFolder(new("Old", "Inner"));
        store.CreateNote(new("Old/Inner", "Gone"));
        var loose = store.CreateNote(new("Empty", "Loose"));
        var delete = store.PreviewBulk(new(Guid.NewGuid(), "delete", ["Old", "Empty/Loose.md"]));
        Assert.Equal(2, delete.NoteCount);
        store.ApplyBulk(new(delete.OperationId, delete.Fingerprint));
        Assert.False(store.FolderExists("Old"));
        Assert.False(store.ContainsNote(loose.Id));
        Assert.Equal(1, store.NoteCount);
        Assert.Equal("delete", store.BulkOperationKind(delete.OperationId));
    }

    [Fact]
    public void ABulkMoveCanRepairLinksToWhatMoved()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var source = store.CreateNote(new("Empty", "Source", InitialMarkdown: "Read [the note](../Science/Databases/Note.md)."));
        var preview = store.PreviewBulk(new(Guid.NewGuid(), "move", ["Science/Databases/Note.md"], "Empty"));
        var repair = Assert.Single(preview.Repairs!);
        Assert.Equal(source.Id, repair.Id);
        Assert.Contains("[the note](Note.md)", repair.ProposedMarkdown);
        store.ApplyBulk(new(preview.OperationId, preview.Fingerprint, RepairIncoming: true));
        Assert.Equal("Empty/Note.md", store.Read(fixture.NoteId).Path);
        Assert.Equal(repair.ProposedMarkdown, store.Read(source.Id).Markdown);

        // Without the repair, the move leaves the link as it was.
        var back = store.PreviewBulk(new(Guid.NewGuid(), "move", ["Empty/Note.md"], "Science"));
        Assert.Single(back.Repairs!);
        store.ApplyBulk(new(back.OperationId, back.Fingerprint));
        Assert.Equal(repair.ProposedMarkdown, store.Read(source.Id).Markdown);
    }

    [Fact]
    public void ABulkChangeIsRefusedIfWhatItCoversChangedSinceThePreview()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        store.CreateFolder(new("", "Project"));
        var note = store.CreateNote(new("Project", "Plan"));
        var preview = store.PreviewBulk(new(Guid.NewGuid(), "delete", ["Project"]));
        store.Update(note.Id, new(note.Markdown + "Edited after the preview.\n", note.Revision));
        Assert.Throws<LibraryPreconditionException>(() => store.ApplyBulk(new(preview.OperationId, preview.Fingerprint)));
        Assert.True(store.ContainsNote(note.Id));
        Assert.Equal("prepared", store.BulkStatus(preview.OperationId).State);

        var move = store.PreviewBulk(new(Guid.NewGuid(), "move", ["Project"], "Empty"));
        store.CreateNote(new("Project", "Added"));
        Assert.Throws<LibraryPreconditionException>(() => store.ApplyBulk(new(move.OperationId, move.Fingerprint)));
        Assert.True(store.FolderExists("Project"));

        var copy = store.PreviewBulk(new(Guid.NewGuid(), "copy", ["Project/Plan.md"], "Empty"));
        store.CreateNote(new("Empty", "Plan"));
        Assert.Throws<LibraryConflictException>(() => store.ApplyBulk(new(copy.OperationId, copy.Fingerprint)));
        Assert.Throws<FileNotFoundException>(() => store.ReadPath("Empty/Plan copy.md"));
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

    [Fact]
    public void AQuestionIsAnsweredOnlyAtTheRevisionShown()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var id = Guid.NewGuid();
        var question = store.CreateNote(new("Empty", "question", Id: id, InitialMarkdown: KnowledgeWorkflows.Question(id, "Postgres question", "Why?", DateTimeOffset.UtcNow)));
        var answered = store.AnswerQuestion(id, new("Because.", question.Revision, DateTimeOffset.UtcNow));
        Assert.Equal("answered", NoteDocument.Parse(answered.Markdown, answered.Path).Status);
        Assert.Equal(answered, store.Read(id));
        Assert.Throws<LibraryPreconditionException>(() => store.AnswerQuestion(id, new("Again.", question.Revision, DateTimeOffset.UtcNow)));
        Assert.Throws<FileNotFoundException>(() => store.AnswerQuestion(Guid.NewGuid(), new("Nobody asked.", question.Revision, DateTimeOffset.UtcNow)));
    }

    [Fact]
    public void ACaptureIsAppendedOnlyAsPreviewed()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var asset = Guid.NewGuid();
        var capture = store.CreateNote(new("Empty", "capture", InitialMarkdown: $"A thought\n\n![image](../.assets/{asset}.png)\n"));
        var target = store.Read(fixture.NoteId);
        Assert.Throws<ArgumentException>(() => store.PreviewCaptureAppend(target.Id, target.Id));
        var preview = store.PreviewCaptureAppend(target.Id, capture.Id);
        // A preview changes nothing, and the capture's attachment link is rewritten for where it lands.
        Assert.Equal(target, store.Read(target.Id));
        Assert.Contains($"../../.assets/{asset}.png", preview.ProposedMarkdown);

        store.Update(target.Id, new(target.Markdown + "Changed meanwhile.\n", target.Revision));
        Assert.Throws<LibraryPreconditionException>(() => store.AppendCapture(target.Id, new(capture.Id, preview.DestinationRevision, preview.CaptureRevision)));
        preview = store.PreviewCaptureAppend(target.Id, capture.Id);
        var appended = store.AppendCapture(target.Id, new(capture.Id, preview.DestinationRevision, preview.CaptureRevision));
        Assert.Equal(preview.ProposedMarkdown, appended.Markdown);
        Assert.Contains("Changed meanwhile.", appended.Markdown);
        Assert.Equal(appended, store.Read(target.Id));
        // The capture itself stays until it's deleted on purpose.
        Assert.Equal(capture, store.Read(capture.Id));
    }

    [Fact]
    public void WikiLinksBecomeMarkdownLinksOnlyAsPreviewed()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var source = store.CreateNote(new("Empty", "Source", InitialMarkdown: $"[[id:{fixture.NoteId}#A real note|Read this]]\n[[Unknown]]\n`[[Unknown]]`"));
        var preview = store.PreviewWikiExport(source.Id);
        Assert.Single(preview.Changes);
        Assert.Contains("[Read this](../Science/Databases/Note.md#a-real-note)", preview.ProposedMarkdown);
        Assert.Contains("[[Unknown]]\n`[[Unknown]]`", preview.ProposedMarkdown);
        Assert.Equal(source, store.Read(source.Id));

        // The target moved, so the reviewed text is no longer the conversion: preview again.
        store.Move(new("Science/Databases/Note.md", "Empty"));
        Assert.Throws<LibraryPreconditionException>(() => store.ApplyWikiExport(source.Id, new(preview.Revision, preview.ProposedMarkdown)));
        preview = store.PreviewWikiExport(source.Id);
        var converted = store.ApplyWikiExport(source.Id, new(preview.Revision, preview.ProposedMarkdown));
        Assert.Contains("[Read this](Note.md#a-real-note)", converted.Markdown);
        Assert.Equal(converted, store.Read(source.Id));
    }

    [Fact]
    public void ABrokenLinkIsRepairedToTheNoteChosen()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var one = store.CreateNote(new("Empty", "One", "Same"));
        store.CreateNote(new("Empty", "Two", "Same"));
        var source = store.CreateNote(new("Empty", "Source", InitialMarkdown: "See [[Same]]."));
        var links = new LinkIndex();
        links.Reconcile(store.AllNotes());
        var link = Assert.Single(links.Read(source.Id).Outgoing);
        Assert.Equal("ambiguous", link.State);

        var request = new LinkRepairRequest(source.Revision, link.Start, one.Id, one.Revision);
        Assert.Contains("[[id:" + one.Id, store.PreviewLinkRepair(source.Id, request).ProposedMarkdown);
        Assert.Throws<LibraryPreconditionException>(() => store.PreviewLinkRepair(source.Id, request with { Start = link.Start + 1 }));
        var changed = store.Update(one.Id, new(one.Markdown + "\nChanged", one.Revision));
        Assert.Throws<LibraryPreconditionException>(() => store.ApplyLinkRepair(source.Id, request));
        var repaired = store.ApplyLinkRepair(source.Id, request with { TargetRevision = changed.Revision });
        Assert.Contains($"[[id:{one.Id}|Same]]", repaired.Markdown);
        Assert.Equal(repaired, store.Read(source.Id));
    }

    [Fact]
    public void QueuedWorkIsReplayedOnce()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var store = Open(fixture);
        var id = Guid.NewGuid();
        var markdown = Note(id, "Offline");
        var create = new ReplayNoteRequest(Guid.NewGuid(), id, "create", markdown, Create: new("Empty", "Offline", Id: id), LibraryId: store.LibraryId);
        var created = store.Replay(create);
        Assert.Equal(("Empty/Offline.md", "Offline"), (created.Path, created.Title));
        Assert.Equal(created, store.Replay(create));
        // An operation ID stands for one piece of work.
        Assert.Throws<LibraryConflictException>(() => store.Replay(create with { Markdown = Note(id, "Something else") }));
        Assert.Throws<LibraryConflictException>(() => store.Replay(create with { OperationId = Guid.NewGuid() }));
        Assert.Throws<LibraryConflictException>(() => store.Replay(create with { OperationId = Guid.NewGuid(), LibraryId = Guid.NewGuid() }));

        var edit = new ReplayNoteRequest(Guid.NewGuid(), id, "edit", created.Markdown + "Edited offline.\n", created.Revision);
        var edited = store.Replay(edit);
        Assert.Equal(edit.Markdown, edited.Markdown);
        Assert.Equal(edited, store.Replay(edit));
        Assert.Throws<LibraryPreconditionException>(() => store.Replay(edit with { OperationId = Guid.NewGuid(), Markdown = created.Markdown + "Again.\n" }));

        var captureId = Guid.NewGuid();
        var capture = new ReplayNoteRequest(Guid.NewGuid(), captureId, "capture", "", Capture: new(captureId, "Thought on the train", CapturedAt: new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero)));
        var captured = store.Replay(capture);
        Assert.StartsWith("inbox/2026-12-11-", captured.Path);
        Assert.Equal(captured, store.Replay(capture));
        Assert.Equal(captured, store.Read(captureId));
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
/// The contract, against the database store: each test's library is copied into a fresh database, which then serves it.
/// Notes and folders change in the database and are written through to the files; what still goes through the file store
/// (a refresh from the files) is copied across after each change. Needs SLATE_TEST_POSTGRES, like
/// <see cref="DatabaseTests"/>.
/// </summary>
public sealed class DatabaseLibraryStoreContractTests : LibraryStoreContract, IDisposable
{
    private readonly List<TestDatabase> databases = [];

    protected override bool Unavailable => TestDatabase.Server is null;
    protected override bool KeepsOnlyNotes => true;

    protected override ILibraryStore Open(TestLibrary fixture) => OpenBoth(fixture).Store;

    private (DatabaseLibraryStore Store, LibraryStore Files, TestDatabase Db) OpenBoth(TestLibrary fixture, AssetStore? assets = null)
    {
        var db = TestDatabase.CreateAsync().GetAwaiter().GetResult();
        databases.Add(db);
        DatabaseMigrator.MigrateAsync(db.Source).GetAwaiter().GetResult();
        var paths = new LibraryPaths(fixture.Root);
        var files = new LibraryStore(paths, null, null, null, assets);
        void Copy() => LibraryMirror.SyncAsync(db.Source, files.Snapshot(), assets?.All().Assets ?? []).GetAwaiter().GetResult();
        Copy();
        return (new DatabaseLibraryStore(db.Source, paths, files, Copy, assets), files, db);
    }

    [Fact]
    public async Task EveryChangeIsWrittenThroughToTheFiles()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var (store, files, db) = OpenBoth(fixture);
        var note = store.CreateNote(new("Empty", "One"));
        store.Update(note.Id, new(note.Markdown + "More.\n", note.Revision));
        store.CreateFolder(new("", "Two"));
        store.Move(new("Empty/One.md", "Two"));
        store.Rename(new("Two/One.md", "Uno"));
        store.Rename(new("Science/Databases", "Data"));
        store.Copy(new("Science", "Two"));
        store.Capture(new(Guid.NewGuid(), "A thought"));
        store.Daily(new(new DateOnly(2026, 12, 11)));
        store.Delete(new("Science/Data/Note.md", false));

        // The files hold exactly what the database does, and the file store's own reads (search, links, snapshots) see it.
        var snapshot = files.Snapshot();
        var comparison = await LibraryMirror.CompareAsync(db.Source, snapshot, [], folder => ListAll(files, folder));
        Assert.True(comparison.Matches, string.Join("; ", comparison.Examples.Select(e => $"{e.Kind} {e.What} {e.Where}")));
        Assert.Equal(["Two/Science copy/Data/Note.md", "Two/Uno.md"], snapshot.Notes.Select(n => n.Path).Where(p => p.StartsWith("Two/")));
        Assert.Contains("More.", files.Read(note.Id).Markdown);
        Assert.Equal(0, store.ExportFailures);

        // Every save is a version: created, saved, moved, renamed.
        Assert.Equal([1L, 2L, 3L, 4L], await db.ListAsync<long>($"select revision from item_versions where item_id = '{note.Id}' order by revision"));
        Assert.Equal("slate", await db.ScalarAsync<string>($"select saved_by from item_versions where item_id = '{note.Id}' and revision = 4"));
    }

    [Fact]
    public async Task BulkChangesAreMadeInTheDatabaseAndWrittenThroughToTheFiles()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var (store, files, db) = OpenBoth(fixture);
        store.CreateFolder(new("", "Project"));
        store.CreateFolder(new("Project", "Parts"));
        var part = store.CreateNote(new("Project/Parts", "Part"));
        var plan = store.CreateNote(new("Project", "Plan", InitialMarkdown: "[part](Parts/Part.md)"));
        var outside = store.CreateNote(new("Empty", "Outside", InitialMarkdown: "[plan](../Project/Plan.md)"));
        void Apply(string operation, string[] selection, string destination = "", string? name = null, bool repair = false)
        {
            var preview = store.PreviewBulk(new(Guid.NewGuid(), operation, selection, destination, name));
            Assert.Equal("completed", store.ApplyBulk(new(preview.OperationId, preview.Fingerprint, repair)).State);
        }
        Apply("copy", ["Project"], "Empty");
        // What a change made is reported from the database, as a notification lists it.
        Assert.Equal(["Empty/Project/Parts/Part.md", "Empty/Project/Plan.md"], store.NotesAt("Empty/Project").Select(n => n.Path));
        Assert.Equal("Empty/Project/Plan.md", Assert.Single(store.NotesAt("Empty/Project/Plan.md")).Path);
        Assert.Empty(store.NotesAt("Empty/Nothing here"));
        Apply("move", ["Project"], "Science", repair: true);
        Apply("rename", ["Science/Project/Plan.md"], name: "Roadmap", repair: true);
        Apply("duplicate", ["Science/Project/Parts"]);
        Apply("delete", ["Empty/Project/Parts", "Empty/Outside.md"]);

        var snapshot = files.Snapshot();
        var comparison = await LibraryMirror.CompareAsync(db.Source, snapshot, [], folder => ListAll(files, folder));
        Assert.True(comparison.Matches, string.Join("; ", comparison.Examples.Select(e => $"{e.Kind} {e.What} {e.Where}")));
        Assert.Equal(0, store.ExportFailures);
        Assert.Equal(["Empty/Project/Plan.md", "Science/Databases/Note.md", "Science/Project/Parts copy/Part.md", "Science/Project/Parts/Part.md", "Science/Project/Roadmap.md"],
            snapshot.Notes.Select(n => n.Path).Order(StringComparer.Ordinal));
        Assert.Equal(["Science/Project", "Science/Project/Parts", "Science/Project/Parts copy"],
            snapshot.Folders.Where(f => f.StartsWith("Science/Project", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.False(store.ContainsNote(outside.Id));
        Assert.Equal(plan.Id, store.ReadPath("Science/Project/Roadmap.md").Id);
        Assert.Equal(part.Id, store.ReadPath("Science/Project/Parts/Part.md").Id);
        // Every note the moves touched has a version for each: created, moved, renamed.
        Assert.Equal([1L, 2L, 3L], await db.ListAsync<long>($"select revision from item_versions where item_id = '{plan.Id}' order by revision"));
        Assert.Equal(5L, await db.ScalarAsync<long>("select count(*) from bulk_operations where state = 'committed'"));
    }

    [Fact]
    public void ABulkDeleteTakesOnlyWhatTheDatabaseHoldsAndShowed()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var (store, _, _) = OpenBoth(fixture);
        var heard = new List<string>();
        store.FoldersChanged += folder => { if (folder is not null) heard.Add(folder); };
        store.CreateFolder(new("", "Old"));
        store.CreateNote(new("Old", "Kept"));
        // A file the database doesn't hold (here, one that isn't a note) was never shown to whoever reviews the delete.
        File.WriteAllText(Path.Combine(fixture.Root, "Old", "scan.pdf"), "not a note");
        Assert.Throws<LibraryConflictException>(() => store.PreviewBulk(new(Guid.NewGuid(), "delete", ["Old"])));
        File.Delete(Path.Combine(fixture.Root, "Old", "scan.pdf"));
        Directory.CreateDirectory(Path.Combine(fixture.Root, "Old", ".private"));
        Assert.Throws<LibraryConflictException>(() => store.PreviewBulk(new(Guid.NewGuid(), "delete", ["Old"])));
        Directory.Delete(Path.Combine(fixture.Root, "Old", ".private"));

        // Something turns up after the preview: refused before anything changes or any listener hears of it.
        var preview = store.PreviewBulk(new(Guid.NewGuid(), "delete", ["Old"]));
        File.WriteAllText(Path.Combine(fixture.Root, "Old", "Stray.md"), Note(Guid.NewGuid(), "Only on disk"));
        Assert.Throws<LibraryConflictException>(() => store.ApplyBulk(new(preview.OperationId, preview.Fingerprint)));
        Assert.True(store.FolderExists("Old"));
        Assert.Equal("prepared", store.BulkStatus(preview.OperationId).State);
        Assert.Empty(heard);
        File.Delete(Path.Combine(fixture.Root, "Old", "Stray.md"));
        store.ApplyBulk(new(preview.OperationId, preview.Fingerprint));
        Assert.False(store.FolderExists("Old"));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "Old")));
        Assert.Equal(["Old"], heard);
    }

    [Fact]
    public async Task ABulkChangeIsRefusedIfItsDestinationFolderLeftTheDatabase()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var (store, _, db) = OpenBoth(fixture);
        store.CreateFolder(new("", "Target"));
        var preview = store.PreviewBulk(new(Guid.NewGuid(), "copy", ["Science/Databases/Note.md"], "Target"));
        // Gone from the database, though its directory is still on disk (an export that failed).
        await db.ExecuteAsync("delete from folders where path = 'Target'");
        Assert.Throws<LibraryPreconditionException>(() => store.ApplyBulk(new(preview.OperationId, preview.Fingerprint)));
        Assert.Equal(1, store.NoteCount);
        Assert.Equal("prepared", store.BulkStatus(preview.OperationId).State);
        Assert.Equal(0, store.ExportFailures);
    }

    [Fact]
    public void ACaseOnlyBulkRenameIsRefusedIfTheNewNameIsTakenOnDisk()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var (store, _, _) = OpenBoth(fixture);
        var preview = store.PreviewBulk(new(Guid.NewGuid(), "rename", ["Science/Databases/Note.md"], NewName: "NOTE"));
        var other = Path.Combine(fixture.Root, "Science", "Databases", "NOTE.md");
        // Only a volume that minds case can hold both names; elsewhere there's nothing to test.
        if (File.Exists(other)) return;
        File.WriteAllText(other, "Not the note being renamed.");
        Assert.Throws<LibraryConflictException>(() => store.ApplyBulk(new(preview.OperationId, preview.Fingerprint)));
        Assert.Equal("Science/Databases/Note.md", store.Read(fixture.NoteId).Path);
        Assert.Equal("prepared", store.BulkStatus(preview.OperationId).State);
        Assert.Equal(0, store.ExportFailures);
        Assert.Throws<LibraryConflictException>(() => store.PreviewBulk(new(Guid.NewGuid(), "rename", ["Science/Databases/Note.md"], NewName: "NOTE")));
    }

    [Fact]
    public void ABulkFolderMoveOrDeleteIsRefusedBeforeListenersHearIfTheFilesHoldOtherNotes()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var (store, _, _) = OpenBoth(fixture);
        var heard = new List<string>();
        store.FoldersChanged += folder => { if (folder is not null) heard.Add(folder); };
        store.CreateFolder(new("", "Project"));
        var kept = store.CreateNote(new("Project", "Kept"));
        var move = store.PreviewBulk(new(Guid.NewGuid(), "move", ["Project"], "Empty"));
        var delete = store.PreviewBulk(new(Guid.NewGuid(), "delete", ["Project"]));

        // A note only on disk turned up in the folder after the previews.
        File.WriteAllText(Path.Combine(fixture.Root, "Project", "Unseen.md"), Note(Guid.NewGuid(), "Unseen"));
        Assert.Throws<LibraryConflictException>(() => store.ApplyBulk(new(move.OperationId, move.Fingerprint)));
        File.Delete(Path.Combine(fixture.Root, "Project", "Unseen.md"));
        // A second file holding the same note isn't taken for it either.
        File.WriteAllText(Path.Combine(fixture.Root, "Project", "Twin.md"), kept.Markdown);
        Assert.Throws<LibraryConflictException>(() => store.ApplyBulk(new(delete.OperationId, delete.Fingerprint)));
        Assert.Empty(heard);
        Assert.Equal(("Project/Kept.md", 0L), (store.Read(kept.Id).Path, store.ExportFailures));
        File.Delete(Path.Combine(fixture.Root, "Project", "Twin.md"));
        store.ApplyBulk(new(move.OperationId, move.Fingerprint));
        Assert.Equal(["Project"], heard);
        Assert.Equal("Empty/Project/Kept.md", store.Read(kept.Id).Path);
    }

    [Fact]
    public void AFolderMovesOnlyIfEverythingTheFilesHoldInItCanGo()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var (store, _, _) = OpenBoth(fixture);
        var heard = new List<string>();
        store.FoldersChanged += folder => { if (folder is not null) heard.Add(folder); };
        store.CreateFolder(new("", "Project"));
        var kept = store.CreateNote(new("Project", "Kept"));

        // A note the files lack (an export that failed) would be left behind for good by a move: refused.
        var file = Path.Combine(fixture.Root, "Project", "Kept.md");
        var saved = File.ReadAllText(file);
        File.Delete(file);
        Assert.Throws<LibraryConflictException>(() => store.Move(new("Project", "Empty")));
        Assert.Throws<LibraryConflictException>(() => store.PreviewBulk(new(Guid.NewGuid(), "move", ["Project"], "Empty")));
        File.WriteAllText(file, saved);

        // Another file the folder carries along must still fit at its new place, or the library couldn't read it there.
        var deep = "";
        foreach (var name in new[] { new string('a', 40), new string('b', 40), new string('c', 40) })
        {
            store.CreateFolder(new(deep, name));
            deep = deep.Length == 0 ? name : deep + "/" + name;
        }
        File.WriteAllText(Path.Combine(fixture.Root, "Project", new string('x', 96) + ".pdf"), "a sidecar");
        Assert.Throws<ArgumentException>(() => store.Move(new("Project", deep)));
        Assert.Throws<ArgumentException>(() => store.PreviewBulk(new(Guid.NewGuid(), "move", ["Project"], deep)));
        Assert.Empty(heard);
        Assert.Equal(("Project/Kept.md", 0L), (store.Read(kept.Id).Path, store.ExportFailures));
        // Within the limit, it goes along.
        store.Move(new("Project", "Empty"));
        Assert.True(File.Exists(Path.Combine(fixture.Root, "Empty", "Project", new string('x', 96) + ".pdf")));
    }

    [Fact]
    public void ABulkMoveWhoseLinkRepairWouldGrowANoteOverTheLimitIsRefusedAtThePreview()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var (store, _, _) = OpenBoth(fixture);
        store.CreateFolder(new("Empty", "A much longer folder name"));
        var id = Guid.NewGuid();
        var start = $"---\nid: {id}\n---\n[note](Science/Databases/Note.md)\n";
        store.CreateNote(new("", "Source", Id: id, InitialMarkdown: start + new string('x', NoteDocument.MaxBytes - Encoding.UTF8.GetByteCount(start) - 2)));
        var request = new BulkOperationRequest(Guid.NewGuid(), "move", ["Science/Databases"], "Empty/A much longer folder name");
        Assert.Throws<InvalidDataException>(() => store.PreviewBulk(request));
        Assert.Equal("Science/Databases/Note.md", store.Read(fixture.NoteId).Path);
    }

    [Fact]
    public void ABulkOperationTheFileStorePreparedIsLeftToIt()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var (store, files, _) = OpenBoth(fixture);
        // Prepared and applied before the switch: a retry, or a status check, still gets the answer.
        var applied = files.PreviewBulk(new(Guid.NewGuid(), "move", ["Science/Databases/Note.md"], "Empty"));
        files.ApplyBulk(new(applied.OperationId, applied.Fingerprint));
        Assert.Equal("completed", store.ApplyBulk(new(applied.OperationId, applied.Fingerprint)).State);
        Assert.Equal(("completed", "move"), (store.BulkStatus(applied.OperationId).State, store.BulkOperationKind(applied.OperationId)));
        // Prepared but never applied: it has to be previewed again, and its ID is taken.
        var pending = files.PreviewBulk(new(Guid.NewGuid(), "delete", ["Empty"]));
        Assert.Throws<LibraryConflictException>(() => store.ApplyBulk(new(pending.OperationId, pending.Fingerprint)));
        Assert.Throws<LibraryConflictException>(() => store.PreviewBulk(new(pending.OperationId, "delete", ["Empty"])));
        Assert.True(files.FolderExists("Empty"));
        Assert.Throws<LibraryPreconditionException>(() => store.ApplyBulk(new(applied.OperationId, "not the fingerprint")));
        Assert.Throws<FileNotFoundException>(() => store.ApplyBulk(new(Guid.NewGuid(), "anything")));
    }

    [Fact]
    public async Task ADeletedNotesIdIsTakenBackOnlyByRecovery()
    {
        // Its versions, comment threads and share links stay under its id, so a new note mustn't pick them up.
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var (store, _, db) = OpenBoth(fixture);
        var before = store.Read(fixture.NoteId);
        store.Delete(new("Science/Databases/Note.md", false));
        var refused = Assert.Throws<LibraryConflictException>(() => store.CreateNote(new("Empty", "Fresh", Id: fixture.NoteId)));
        Assert.Contains("deleted note", refused.Message);
        Assert.False(store.ContainsNote(fixture.NoteId));

        store.Recover(new("Empty", "Note", Id: fixture.NoteId, InitialMarkdown: before.Markdown));
        Assert.Equal([1L, 2L], await db.ListAsync<long>($"select revision from item_versions where item_id = '{fixture.NoteId}' order by revision"));

        // The same goes for a capture retried after its note was deleted; a retry while it's there is still fine.
        var capture = new CaptureNoteRequest(Guid.NewGuid(), "Retried later");
        var saved = store.Capture(capture);
        Assert.Equal(saved, store.Capture(capture));
        store.Delete(new(saved.Path, false));
        Assert.Throws<LibraryConflictException>(() => store.Capture(capture));
        Assert.False(store.ContainsNote(capture.CaptureId));
    }

    [Fact]
    public void AChangeTheFilesCantTakeIsRefusedFirstOrCounted()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var (store, files, _) = OpenBoth(fixture);
        // Something on disk the database doesn't know about is in the way. The move is refused before anything changes,
        // as the file store refuses it, so no folder link is closed for it.
        fixture.Write("Empty/Databases/stray.txt", "in the way");
        var heard = new List<string>();
        store.FoldersChanged += folder => { if (folder is not null) heard.Add(folder); };
        Assert.Throws<LibraryConflictException>(() => store.Move(new("Science/Databases", "Empty")));
        Assert.Empty(heard);
        Assert.Equal("Science/Databases/Note.md", store.Read(fixture.NoteId).Path);

        // The files can still fall behind (here, a move undone on disk behind both stores' backs). A change then still
        // stands and is counted, and never writes over, moves or deletes a different note than the database expects.
        store.Move(new("Science/Databases/Note.md", "Empty"));
        File.Move(Path.Combine(fixture.Root, "Empty", "Note.md"), Path.Combine(fixture.Root, "Science", "Databases", "Note.md"));
        files.Refresh();
        var other = store.CreateNote(new("Science/Databases", "Note"));
        Assert.Equal(1, store.ExportFailures);
        Assert.Equal(other, store.Read(other.Id));
        Assert.Equal(fixture.NoteId, files.ReadPath("Science/Databases/Note.md").Id);
        store.Delete(new("Empty/Note.md", false));
        Assert.Equal(2, store.ExportFailures);
        // Recovering it while the files still hold it doesn't write a second copy elsewhere.
        var back = store.Recover(new("Empty", "Back", Id: fixture.NoteId));
        Assert.Equal(3, store.ExportFailures);
        Assert.Equal("Empty/Back.md", store.Read(back.Id).Path);
        Assert.False(File.Exists(Path.Combine(fixture.Root, "Empty", "Back.md")));
        // A folder whose files hold a note the database doesn't have there is refused before it goes.
        Assert.Throws<LibraryConflictException>(() => store.Delete(new("Science/Databases", true)));
        Assert.Equal(3, store.ExportFailures);
        Assert.True(store.ContainsNote(other.Id));
        Assert.Equal("Science/Databases/Note.md", files.Read(fixture.NoteId).Path);
    }

    [Fact]
    public void AFolderGoesOnlyWithTheNotesTheDatabasePutsInIt()
    {
        // The files are read as they are on disk, not as the file store last indexed them.
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var (store, _, _) = OpenBoth(fixture);
        string OnDisk(string path) => Path.Combine(fixture.Root, path);

        // A note's file moved into a folder behind the stores' backs isn't deleted with that folder: the delete is refused
        // before anything changes.
        var stray = store.CreateNote(new("Empty", "B"));
        store.CreateFolder(new("", "Box"));
        File.Move(OnDisk("Empty/B.md"), OnDisk("Box/B.md"));
        Assert.Throws<LibraryConflictException>(() => store.Delete(new("Box", true)));
        Assert.True(store.FolderExists("Box"));
        Assert.True(File.Exists(OnDisk("Box/B.md")));
        Assert.True(store.ContainsNote(stray.Id));
        // The same for a note whose extension is upper case.
        var upper = store.CreateNote(new("Empty", "C.MD"));
        store.CreateFolder(new("", "Crate"));
        File.Move(OnDisk("Empty/C.MD"), OnDisk("Crate/C.MD"));
        Assert.Throws<LibraryConflictException>(() => store.Delete(new("Crate", true)));
        Assert.True(File.Exists(OnDisk("Crate/C.MD")));
        Assert.True(store.ContainsNote(upper.Id));

        // Hidden folders and links aren't followed, so a link loop doesn't trap the check (where links can be made).
        store.CreateFolder(new("", "Looped"));
        Directory.CreateDirectory(OnDisk("Looped/.cache"));
        try { Directory.CreateSymbolicLink(OnDisk("Looped/.cache/loop"), OnDisk("Looped")); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        store.Delete(new("Looped", true));
        Assert.False(Directory.Exists(OnDisk("Looped")));

        // Two notes whose files swapped places aren't moved with their folder as if each were the other.
        store.CreateFolder(new("", "Pair"));
        store.CreateNote(new("Pair", "a"));
        store.CreateNote(new("Pair", "b"));
        File.Move(OnDisk("Pair/a.md"), OnDisk("Pair/tmp.md"));
        File.Move(OnDisk("Pair/b.md"), OnDisk("Pair/a.md"));
        File.Move(OnDisk("Pair/tmp.md"), OnDisk("Pair/b.md"));
        Assert.Throws<LibraryConflictException>(() => store.Rename(new("Pair", "Twins")));
        Assert.True(Directory.Exists(OnDisk("Pair")));
        Assert.True(store.FolderExists("Pair"));
        Assert.Equal(0, store.ExportFailures);

        // A move into a folder the files don't have is refused before anything changes or any listener hears.
        store.CreateFolder(new("", "Elsewhere"));
        Directory.Delete(OnDisk("Elsewhere"), true);
        var heard = new List<string>();
        store.FoldersChanged += folder => { if (folder is not null) heard.Add(folder); };
        Assert.Throws<DirectoryNotFoundException>(() => store.Move(new("Science/Databases", "Elsewhere")));
        Assert.Empty(heard);
        Assert.Equal("Science/Databases/Note.md", store.Read(fixture.NoteId).Path);
    }

    [Fact]
    public void ASaveThatWouldGrowANoteOverTheLimitIsRefused()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var id = Guid.NewGuid();
        var full = $"---\nid: {id}\n---\n";
        full += new string('x', NoteDocument.MaxBytes - full.Length - 1) + "\n";
        fixture.Write("Empty/A.md", full);
        var (store, _, _) = OpenBoth(fixture);
        // Renaming adds the old name as an alias, which would take it over 2 MiB.
        Assert.Throws<InvalidDataException>(() => store.Rename(new("Empty/A.md", "B")));
        Assert.Equal("Empty/A.md", store.Read(id).Path);
        Assert.Equal(0, store.ExportFailures);
    }

    [Fact]
    public void AFolderMovesOnlyIfEverythingInItFitsAtItsNewPlace()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var deep = "A/" + new string('b', 60) + "/" + new string('c', 95) + ".md";
        fixture.Write(deep, Note(Guid.NewGuid(), "Deep"));
        var (store, _, _) = OpenBoth(fixture);
        var heard = new List<string?>();
        store.FoldersChanged += heard.Add;
        // Every path in the library is at most 220 characters; this rename would make the note's 230.
        Assert.Throws<ArgumentException>(() => store.Rename(new("A", new string('a', 70))));
        Assert.Empty(heard);
        Assert.Equal(deep, store.NotesIn("A", true).Single().Path);
        // Nor does it move or copy into a folder where its notes' paths would be too long.
        var far = new string('e', 70);
        store.CreateFolder(new("", far));
        Assert.Throws<ArgumentException>(() => store.Move(new("A", far)));
        Assert.Throws<ArgumentException>(() => store.Copy(new("A", far)));
        Assert.Empty(heard);
        Assert.Equal(2, store.NoteCount);
    }

    [Fact]
    public async Task AnAttachmentANoteUsesIsRecordedWithIt()
    {
        // Uploads go to the asset store, not the database, and after the switch no copy fills the database in.
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var assets = new AssetStore(Microsoft.Extensions.Options.Options.Create(new AssetOptions { RootPath = Path.Combine(fixture.DerivedRoot, "assets") }));
        var (store, _, db) = OpenBoth(fixture, assets);
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNgYGD4DwABBAEAwS2OUAAAAABJRU5ErkJggg==");
        var asset = await assets.UploadAsync(Guid.NewGuid(), "dot.png", "image/png", new MemoryStream(png), png.Length, null, CancellationToken.None);
        var capture = store.Capture(new(Guid.NewGuid(), "With a picture", AssetIds: [asset.Id]));
        Assert.Equal("dot.png", await db.ScalarAsync<string>($"select original_filename from assets where id = '{asset.Id}'"));
        Assert.Equal(1L, await db.ScalarAsync<long>($"select count(*) from item_assets where item_id = '{capture.Id}' and asset_id = '{asset.Id}'"));

        // Once its details can't be read, a save no longer links it, even though the database recorded it earlier.
        foreach (var file in Directory.EnumerateFiles(Path.Combine(fixture.DerivedRoot, "assets"), asset.Id.ToString("D") + ".json", SearchOption.AllDirectories)) File.Delete(file);
        store.Update(capture.Id, new(capture.Markdown + "\nEdited.\n", capture.Revision));
        Assert.Equal(0L, await db.ScalarAsync<long>($"select count(*) from item_assets where item_id = '{capture.Id}'"));
    }

    [Fact]
    public async Task AnAttachmentIsRemovedOnlyWhenNoNoteInEitherPlaceUsesIt()
    {
        if (Unavailable) return;
        using var fixture = new TestLibrary();
        var root = Path.Combine(fixture.DerivedRoot, "assets");
        var assets = new AssetStore(Microsoft.Extensions.Options.Options.Create(new AssetOptions { RootPath = root }));
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNgYGD4DwABBAEAwS2OUAAAAABJRU5ErkJggg==");
        // Old enough to clean up (a new upload is kept a day, for notes still being saved).
        async Task<AssetMetadata> UploadOld()
        {
            var uploaded = await assets.UploadAsync(Guid.NewGuid(), "dot.png", "image/png", new MemoryStream(png), png.Length, null, CancellationToken.None);
            File.WriteAllText(Path.Combine(root, "metadata", uploaded.Id + ".json"), System.Text.Json.JsonSerializer.Serialize(uploaded with { CreatedAt = DateTimeOffset.UtcNow.AddDays(-2) },
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
            return uploaded;
        }
        var asset = await UploadOld();
        var (store, files, db) = OpenBoth(fixture, assets);
        var user = store.Capture(new(Guid.NewGuid(), "With a picture", AssetIds: [asset.Id]));
        Assert.Throws<LibraryConflictException>(() => store.PreviewAssetCleanup(asset.Id));

        // A note in the database still uses it, though its file no longer does (an export that failed): kept.
        File.WriteAllText(Path.Combine(fixture.Root, user.Path), Note(user.Id, "No picture here"));
        files.Refresh();
        Assert.Throws<LibraryConflictException>(() => store.PreviewAssetCleanup(asset.Id));

        store.Delete(new(user.Path, false));
        var preview = store.PreviewAssetCleanup(asset.Id);
        // The library changed after the preview: preview again.
        store.CreateNote(new("Empty", "Another"));
        Assert.Throws<LibraryPreconditionException>(() => store.CleanupAsset(asset.Id, new(preview.Sha256, preview.LibraryVersion)));
        preview = store.PreviewAssetCleanup(asset.Id);
        Assert.Equal(1L, await db.ScalarAsync<long>($"select count(*) from assets where id = '{asset.Id}'"));
        Assert.Equal(png.Length, store.CleanupAsset(asset.Id, new(preview.Sha256, preview.LibraryVersion)).ReclaimedBytes);
        Assert.True(assets.IsRemoved(asset.Id));
        Assert.Equal(0L, await db.ScalarAsync<long>($"select count(*) from assets where id = '{asset.Id}'"));
        // A retry finds it gone and says so.
        Assert.Equal(0, store.CleanupAsset(asset.Id, new(preview.Sha256, preview.LibraryVersion)).ReclaimedBytes);

        // A cleanup that stopped after the row went and before the file did: the attachment is still listed, and
        // cleaning it up again finishes the job.
        var interrupted = await UploadOld();
        Assert.Equal(0L, await db.ScalarAsync<long>($"select count(*) from assets where id = '{interrupted.Id}'"));
        Assert.Contains(store.ListAssets(0, true).Results, listed => listed.Metadata.Id == interrupted.Id);
        preview = store.PreviewAssetCleanup(interrupted.Id);
        Assert.Equal(png.Length, store.CleanupAsset(interrupted.Id, new(preview.Sha256, preview.LibraryVersion)).ReclaimedBytes);
        Assert.True(assets.IsRemoved(interrupted.Id));
    }

    private static List<LibraryEntry> ListAll(LibraryStore files, string folder)
    {
        var entries = new List<LibraryEntry>();
        for (int? page = 0; page is { } current;)
        {
            var listing = files.List(folder, current);
            entries.AddRange(listing.Entries);
            page = listing.NextPage;
        }
        return entries;
    }

    public void Dispose()
    {
        foreach (var db in databases) db.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
