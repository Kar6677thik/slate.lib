using System.Diagnostics;
using System.Text;
using Slate.Lib.Api;
using Slate.Lib.Core;
using Xunit;
using Xunit.Abstractions;

namespace Slate.Lib.Tests;

/// <summary>
/// A repeatable measurement of the library's hot paths on a synthetic library. It only runs when SLATE_PERF=1
/// (optionally SLATE_PERF_NOTES=n), so the normal suite stays fast:
/// <c>SLATE_PERF=1 dotnet test tests/Slate.Lib.Tests --filter LibraryPerformance --logger "console;verbosity=detailed"</c>
/// </summary>
public sealed class LibraryPerformance(ITestOutputHelper output)
{
    [Fact]
    public void MeasureHotPaths()
    {
        if (Environment.GetEnvironmentVariable("SLATE_PERF") != "1") return;
        var count = int.TryParse(Environment.GetEnvironmentVariable("SLATE_PERF_NOTES"), out var n) ? n : 3000;
        using var fixture = new TestLibrary();
        var ids = new Guid[count];
        var body = new StringBuilder();
        for (var p = 0; p < 40; p++) body.Append("Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod tempor incididunt. ");
        for (var i = 0; i < count; i++)
        {
            ids[i] = Guid.NewGuid();
            var links = $"See [[Note {(i + 1) % count}]] and [[Note {(i * 7 + 3) % count}]].";
            fixture.Write($"Area {i % 30}/Note {i}.md", $"---\nid: {ids[i]}\ntags: [perf]\n---\n# Note {i}\n\n## Part one\n\n{body}\n\n## Part two\n\n{links}\n\n- item\n- item\n");
        }

        var clock = Stopwatch.StartNew();
        var index = new SearchIndex(Path.Combine(fixture.DerivedRoot, "search"));
        var store = new LibraryStore(new(fixture.Root), index, null, new LinkIndex(), null);
        output.WriteLine($"notes={count}");
        output.WriteLine($"startup (cold index): {clock.ElapsedMilliseconds} ms");

        var random = new Random(7);
        Report("list folder (~100 notes)", 20, () => store.List($"Area {random.Next(Math.Min(count, 30))}", 0));
        Report("read note", 500, () => store.Read(ids[random.Next(count)]));
        Report("save note", 40, () =>
        {
            var note = store.Read(ids[random.Next(count)]);
            store.Update(note.Id, new UpdateNoteRequest(note.Markdown + "\nEdited.", note.Revision));
        });
        Report("search", 100, () => store.Search("consectetur", 0, 20));

        // The parts of a save that grow with the library.
        var linkIndex = new LinkIndex();
        linkIndex.Reconcile(store.AllNotes());
        var edits = 0;
        Report("  link index update", 40, () =>
        {
            var note = store.Read(ids[random.Next(count)]);
            linkIndex.Upsert(note with { Markdown = note.Markdown + "\nEdit " + ++edits, Revision = "r" + edits });
        });
        Report("  backlink set", 40, () => linkIndex.WithBacklinks());

        // Readers while a writer saves continuously: what a reader feels when someone else is saving.
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(() =>
        {
            var r = new Random(11);
            while (!stop.IsCancellationRequested)
            {
                var note = store.Read(ids[r.Next(count)]);
                store.Update(note.Id, new UpdateNoteRequest(note.Markdown + "\nAgain.", note.Revision));
            }
        });
        Report("read during saves", 300, () => store.Read(ids[random.Next(count)]));
        stop.Cancel();
        writer.Wait();
        index.Dispose();

        clock.Restart();
        using var warm = new SearchIndex(Path.Combine(fixture.DerivedRoot, "search"));
        _ = new LibraryStore(new(fixture.Root), warm, null, new LinkIndex(), null);
        output.WriteLine($"startup (warm index): {clock.ElapsedMilliseconds} ms");
    }

    private void Report(string name, int iterations, Action action)
    {
        action();
        var samples = new double[iterations];
        for (var i = 0; i < iterations; i++)
        {
            var clock = Stopwatch.StartNew();
            action();
            samples[i] = clock.Elapsed.TotalMilliseconds;
        }
        Array.Sort(samples);
        output.WriteLine($"{name}: p50 {samples[iterations / 2]:F2} ms, p95 {samples[(int)(iterations * 0.95)]:F2} ms, max {samples[^1]:F2} ms");
    }
}
