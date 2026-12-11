using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Slate.Lib.Api;
using Slate.Lib.Api.Database;
using Slate.Lib.Core;
using Xunit;

namespace Slate.Lib.Tests;

/// <summary>
/// Copying the Git history into the database's versions (step 11 of docs/STORAGE.md). Needs SLATE_TEST_POSTGRES; the
/// name keeps the class in CI's database job.
/// </summary>
public sealed class GitHistoryStoreContractTests
{
    private static GitSyncService Git(TestLibrary f) =>
        new(new(f.Root), Options.Create(new GitOptions { StatePath = Path.Combine(f.DerivedRoot, "state"), SyncIntervalSeconds = 3600 }), NullLogger<GitSyncService>.Instance);

    [Fact]
    public async Task EachNotesGitVersionsComeBeforeTheDatabasesOwnAndTheCopyRunsOnce()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        using var fixture = new TestLibrary();
        var git = Git(fixture);
        await git.InitializeAsync();
        var library = new LibraryStore(new LibraryPaths(fixture.Root), null, git);

        // Nothing to copy into until the files are in the database.
        var early = await GitHistoryImport.ImportAsync(db.Source, library.LibraryId, git);
        Assert.False(early.Ran);

        var original = library.Read(fixture.NoteId);
        var first = library.Update(original.Id, new(original.Markdown + "\nfirst edit", original.Revision));
        await git.FlushAsync(library);
        var second = library.Update(original.Id, new(first.Markdown + "\nsecond edit", first.Revision));
        await git.FlushAsync(library);
        var gone = library.CreateNote(new("Science", "Gone", InitialMarkdown: "# Gone\n\nOnly in the history."));
        await git.FlushAsync(library);
        library.Delete(new(gone.Path, false));
        await git.FlushAsync(library);

        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        var result = await GitHistoryImport.ImportAsync(db.Source, library.LibraryId, git);
        Assert.True(result.Ran);
        Assert.False(result.Truncated);
        Assert.Equal(2, result.Notes);

        // The note: Git's two earlier versions, then the database's own (the current text, which Git saved last too).
        var bodies = (await db.ScalarAsync<string[]>($"select array_agg(body order by revision) from item_versions where item_id = '{original.Id}'"))!;
        Assert.Equal([original.Markdown, first.Markdown, second.Markdown], bodies);
        Assert.Equal(["git", "git", "mirror"], (await db.ScalarAsync<string[]>($"select array_agg(saved_by order by revision) from item_versions where item_id = '{original.Id}'"))!);
        Assert.Equal(1L, await db.ScalarAsync<long>($"select max(revision) from item_versions where item_id = '{original.Id}'"));
        Assert.Equal(2L, await db.ScalarAsync<long>($"select count(distinct git_commit) from item_versions where item_id = '{original.Id}'"));
        Assert.Equal("A real note", await db.ScalarAsync<string>($"select title from item_versions where item_id = '{original.Id}' order by revision limit 1"));

        // The deleted note keeps its history, so it can be recovered from the database.
        Assert.Equal(gone.Markdown, await db.ScalarAsync<string>($"select body from item_versions where item_id = '{gone.Id}' and saved_by = 'git'"));

        // A later save carries on after the database's own versions.
        var third = library.Update(original.Id, new(second.Markdown + "\nthird edit", second.Revision));
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        Assert.Equal(third.Markdown, await db.ScalarAsync<string>($"select body from item_versions where item_id = '{original.Id}' and revision = 2"));

        var again = await GitHistoryImport.ImportAsync(db.Source, library.LibraryId, git);
        Assert.False(again.Ran);
        Assert.Equal(3L, await db.ScalarAsync<long>($"select count(*) from item_versions where saved_by = 'git'"));
    }

    [Fact]
    public async Task VersionsGitSavedAfterTheDatabasesFirstAreLeftToTheDatabase()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        using var fixture = new TestLibrary();
        var git = Git(fixture);
        await git.InitializeAsync();
        var library = new LibraryStore(new LibraryPaths(fixture.Root), null, git);
        var original = library.Read(fixture.NoteId);
        var first = library.Update(original.Id, new(original.Markdown + "\nfirst edit", original.Revision));
        await git.FlushAsync(library);
        // The copy starts here, then both go on recording the next save.
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);
        var second = library.Update(original.Id, new(first.Markdown + "\nsecond edit", first.Revision));
        await git.FlushAsync(library);
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);

        var result = await GitHistoryImport.ImportAsync(db.Source, library.LibraryId, git);
        Assert.True(result.Ran);
        var bodies = (await db.ScalarAsync<string[]>($"select array_agg(body order by revision) from item_versions where item_id = '{original.Id}'"))!;
        Assert.Equal([original.Markdown, first.Markdown, second.Markdown], bodies);
        Assert.Equal(["git", "mirror", "mirror"], (await db.ScalarAsync<string[]>($"select array_agg(saved_by order by revision) from item_versions where item_id = '{original.Id}'"))!);
    }

    [Fact]
    public async Task ACopyWithoutAGitHistoryIsNotRecordedAsDone()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        using var fixture = new TestLibrary();
        var git = Git(fixture);
        var library = new LibraryStore(new LibraryPaths(fixture.Root), null, git);
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);

        // No repository yet: nothing is copied, and nothing says it was.
        var early = await GitHistoryImport.ImportAsync(db.Source, library.LibraryId, git);
        Assert.False(early.Ran);
        Assert.False(await db.ScalarAsync<bool>("select history_imported_at is not null from library"));

        await git.InitializeAsync();
        var original = library.Read(fixture.NoteId);
        library.Update(original.Id, new(original.Markdown + "\nlater", original.Revision));
        await git.FlushAsync(library);
        var result = await GitHistoryImport.ImportAsync(db.Source, library.LibraryId, git);
        Assert.True(result.Ran);
        Assert.True(await db.ScalarAsync<bool>("select history_imported_at is not null from library"));
    }

    [Fact]
    public async Task PastTheLimitTheNewestVersionsAreKept()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        using var fixture = new TestLibrary();
        var git = Git(fixture);
        await git.InitializeAsync();
        var library = new LibraryStore(new LibraryPaths(fixture.Root), null, git);
        var note = library.Read(fixture.NoteId);
        var saved = new List<string> { note.Markdown };
        for (var i = 1; i <= 4; i++)
        {
            note = library.Update(note.Id, new(note.Markdown + $"\nedit {i}", note.Revision));
            saved.Add(note.Markdown);
            await git.FlushAsync(library);
        }
        await LibraryMirror.SyncAsync(db.Source, library.Snapshot(), []);

        var result = await GitHistoryImport.ImportAsync(db.Source, library.LibraryId, git, limit: 3);
        Assert.True(result.Truncated);
        // The newest three versions Git holds; the last is the database's own, so two are copied.
        var bodies = (await db.ScalarAsync<string[]>($"select array_agg(body order by revision) from item_versions where item_id = '{note.Id}'"))!;
        Assert.Equal(saved[^3..], bodies);
    }
}
