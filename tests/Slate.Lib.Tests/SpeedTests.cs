using System.Text.Json;
using Slate.Lib.Api;
using Slate.Lib.Core;
using Xunit;

namespace Slate.Lib.Tests;

public sealed class SpeedTests
{
    private static LibraryNote Note(Guid id, string path, string body, int revision)
    {
        var markdown = $"---\nid: {id}\n---\n{body}";
        return new(id, path, NoteDocument.Parse(markdown, path).Title, markdown, "r" + revision);
    }

    private static string Snapshot(LinkIndex index, IEnumerable<Guid> ids) =>
        JsonSerializer.Serialize(new { links = ids.Select(index.Read).ToArray(), issues = index.Issues(0) });

    [Fact]
    public void IncrementalLinkUpdatesMatchAFullRebuild()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid();
        var ids = new[] { a, b, c, d };
        var current = new Dictionary<Guid, LibraryNote>
        {
            [a] = Note(a, "Area/A.md", "# Alpha\n\n[[Beta]] and [[Gamma#Intro]].", 1),
            [b] = Note(b, "Area/B.md", "# Beta\n\n[[Alpha]]", 1),
            [c] = Note(c, "Other/C.md", "# Gamma\n\n## Intro\n\nText.", 1),
            [d] = Note(d, "Other/D.md", "# Delta\n\n[b](../Area/B.md)", 1),
        };
        var incremental = new LinkIndex();
        incremental.Reconcile(current.Values);

        var edits = new (Guid Id, string Path, string Body)[]
        {
            (a, "Area/A.md", "# Alpha\n\n[[Delta]], [[Gamma#Missing]] and [[Nowhere]]."),
            (b, "Area/B.md", "# Beta\n\nNo links any more."),
            (d, "Other/D.md", "# Delta\n\n[b](../Area/B.md) [[Alpha]] [[Alpha]] [c](C.md#intro)"),
            (c, "Other/C.md", "# Gamma\n\n## Outro\n\nHeadings changed, so links into it re-resolve."),
            (a, "Area/A.md", "# Alpha renamed\n\n[[Gamma#Outro]]"),
            (b, "Area/B.md", "# Beta\n\n[[Alpha renamed]] [[Delta]]"),
        };
        var revision = 2;
        foreach (var (id, path, body) in edits)
        {
            current[id] = Note(id, path, body, revision++);
            incremental.Upsert(current[id]);
            var rebuilt = new LinkIndex();
            rebuilt.Reconcile(current.Values);
            Assert.Equal(Snapshot(rebuilt, ids), Snapshot(incremental, ids));
            Assert.Equal(rebuilt.WithBacklinks().Order(), incremental.WithBacklinks().Order());
        }
    }

    [Fact]
    public void OutsideEditsAreSeenDespiteTheParseCache()
    {
        using var f = new TestLibrary();
        var store = new LibraryStore(new(f.Root));
        Assert.Equal("A real note", store.Read(f.NoteId).Title);
        Assert.Equal("A real note", store.List("Science/Databases", 0).Entries.Single().Title);

        f.Write("Science/Databases/Note.md", $"---\nid: {f.NoteId}\n---\n# Changed outside Slate\n\nFrom another editor.");
        File.SetLastWriteTimeUtc(Path.Combine(f.Root, "Science/Databases/Note.md"), DateTime.UtcNow.AddMinutes(1));

        var read = store.Read(f.NoteId);
        Assert.Equal("Changed outside Slate", read.Title);
        Assert.Contains("another editor", read.Markdown);
        Assert.Equal("Changed outside Slate", store.List("Science/Databases", 0).Entries.Single().Title);
    }

    [Fact]
    public void ReopeningClearsBacklinkFlagsTheIndexKeptButNoLongerHolds()
    {
        using var f = new TestLibrary();
        var path = Path.Combine(f.DerivedRoot, "search");
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var notes = new[] { Note(a, "A.md", "# A\n\n[[B]]", 1), Note(b, "B.md", "# B", 1) };
        using (var first = new SearchIndex(path))
        {
            first.Reconcile(notes);
            first.UpdateBacklinks([b]);
            Assert.DoesNotContain(first.Search("", 0, 20, "orphans").Results, x => x.Id == b);
        }

        // As if the save that removed A's link was lost before its commit: the index still flags B.
        using var reopened = new SearchIndex(path);
        reopened.Reconcile(notes);
        reopened.UpdateBacklinks([]);
        Assert.Contains(reopened.Search("", 0, 20, "orphans").Results, x => x.Id == b);
    }

    [Fact]
    public void SavesAreSearchableImmediatelyAndAfterARestart()
    {
        using var f = new TestLibrary();
        var path = Path.Combine(f.DerivedRoot, "search");
        var index = new SearchIndex(path);
        var store = new LibraryStore(new(f.Root), index, null);
        var note = store.Read(f.NoteId);
        store.Update(note.Id, new(note.Markdown + "\nquokka", note.Revision));
        Assert.Equal(f.NoteId, Assert.Single(store.Search("quokka", 0, 20).Results).Id);
        index.Dispose();

        // Shutdown skips the final commit; starting the library again reconciles the index.
        using var reopened = new SearchIndex(path);
        var restarted = new LibraryStore(new(f.Root), reopened, null);
        Assert.Equal(f.NoteId, Assert.Single(restarted.Search("quokka", 0, 20).Results).Id);
    }
}
