using Slate.Lib.Core;

namespace Slate.Lib.Api;

public sealed partial class LinkIndex
{
    private sealed record Indexed(LibraryNote Note, NoteDocument Document, IReadOnlyList<WikiLinkToken> Tokens, IReadOnlyList<MarkdownLinkToken> Markdown);
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Indexed> notes = [];
    private Dictionary<Guid, NoteLinks> resolved = [];
    private Dictionary<string, List<Indexed>> byPath = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<Indexed>> byName = new(StringComparer.OrdinalIgnoreCase);
    private LinkIssue[] issues = [];
    private Dictionary<Guid, LinkIssue[]> issuesBySource = [];
    private Dictionary<Guid, HashSet<string>> headingIds = [];
    private readonly Dictionary<Guid, List<NoteLink>> outgoing = [];
    private readonly Dictionary<Guid, List<(Guid Target, Backlink Link)>> contributions = [];
    private Dictionary<Guid, Dictionary<Guid, Backlink>> incoming = [];

    public long Version { get; private set; }
    public long ParsedNotes { get; private set; }

    public void Reconcile(IEnumerable<LibraryNote> current)
    {
        lock (gate)
        {
            var seen = new HashSet<Guid>();
            var changed = false;
            foreach (var note in current)
            {
                seen.Add(note.Id);
                if (notes.TryGetValue(note.Id, out var previous) && previous.Note.Revision == note.Revision) continue;
                var document = NoteDocument.Parse(note.Markdown, note.Path);
                notes[note.Id] = new(note, document, WikiLinks.Extract(document.Body), PortableNoteLinks.Extract(document.Body));
                ParsedNotes++; changed = true;
            }
            foreach (var id in notes.Keys.Where(id => !seen.Contains(id)).ToArray()) { notes.Remove(id); changed = true; }
            if (changed) ResolveAll();
        }
    }

    public void Upsert(LibraryNote note)
    {
        lock (gate)
        {
            var document = NoteDocument.Parse(note.Markdown, note.Path);
            var next = new Indexed(note, document, WikiLinks.Extract(document.Body), PortableNoteLinks.Extract(document.Body));
            ParsedNotes++;
            var sameIdentity = notes.TryGetValue(note.Id, out var previous) && SameIdentity(previous, next);
            notes[note.Id] = next;
            if (sameIdentity) ResolveOne(next); else ResolveAll();
        }
    }

    public NoteLinks Read(Guid id)
    {
        lock (gate) return resolved.TryGetValue(id, out var links) ? links : throw new FileNotFoundException();
    }

    public IReadOnlyList<Guid> WithBacklinks()
    {
        lock (gate) return resolved.Where(x => x.Value.Backlinks.Count > 0).Select(x => x.Key).ToArray();
    }
    public LinkIssuePage Issues(int page)
    {
        if (page is < 0 or > 1999) throw new ArgumentException("Invalid page.");
        lock (gate) return new(page, issues.Length, issues.Skip(page * 20).Take(20).ToArray());
    }

    // Rebuilds every lookup and link. Needed whenever a note appears, disappears, or changes
    // anything another note can link to: its path, title, aliases, or headings.
    private void ResolveAll()
    {
        byPath = notes.Values.GroupBy(n => n.Note.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        byName = notes.Values.SelectMany(n => NameKeys(n).Select(key => (key, n)))
            .GroupBy(x => x.key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Select(x => x.n).ToList(), StringComparer.OrdinalIgnoreCase);
        headingIds = notes.ToDictionary(n => n.Key, n => HeadingIds(n.Value));
        outgoing.Clear();
        contributions.Clear();
        incoming = notes.Keys.ToDictionary(id => id, _ => new Dictionary<Guid, Backlink>());
        foreach (var source in notes.Values)
        {
            var (links, contributed) = ResolveSource(source);
            outgoing[source.Note.Id] = links;
            contributions[source.Note.Id] = contributed;
            foreach (var (target, backlink) in contributed) incoming[target].TryAdd(source.Note.Id, backlink);
        }
        resolved = notes.Keys.ToDictionary(id => id, Assemble);
        issuesBySource = notes.Keys.ToDictionary(id => id, IssuesFor);
        issues = FlattenIssues();
        Version++;
    }

    // An edit that leaves the note's identity alone changes only its own outgoing links and the
    // backlinks of the notes those links point to (before and after), so only those are redone.
    private void ResolveOne(Indexed next)
    {
        var id = next.Note.Id;
        ReplaceInLookups(next);
        var affected = new HashSet<Guid> { id };
        foreach (var (target, _) in contributions.GetValueOrDefault(id) ?? []) { incoming[target].Remove(id); affected.Add(target); }
        var (links, contributed) = ResolveSource(next);
        foreach (var (target, backlink) in contributed) { incoming[target].TryAdd(id, backlink); affected.Add(target); }
        outgoing[id] = links;
        contributions[id] = contributed;
        foreach (var note in affected) resolved[note] = Assemble(note);
        issuesBySource[id] = IssuesFor(id);
        issues = FlattenIssues();
        Version++;
    }

    private (List<NoteLink> Links, List<(Guid Target, Backlink Link)> Contributed) ResolveSource(Indexed source)
    {
        var links = new List<NoteLink>();
        var contributed = new List<(Guid, Backlink)>();
        foreach (var token in source.Tokens)
        {
            var candidates = ResolveCandidates(token.Target);
            var state = candidates.Count switch { 0 => "broken", 1 => "resolved", _ => "ambiguous" };
            var target = candidates.Count == 1 ? candidates[0] : null;
            if (target is not null && token.Heading is { Length: > 0 })
            {
                if (!headingIds[target.Note.Id].Contains(HeadingSlugger.Slug(token.Heading))) state = "missing-heading";
            }
            links.Add(new(token.Start, token.Length, token.Raw, token.Target, token.Label, token.Heading, state,
                target?.Note.Id, target?.Note.Path, target?.Note.Title, candidates.Count > 1 ? candidates.Select(x => x.Note.Id).ToArray() : null));
            if (target is not null && target.Note.Id != source.Note.Id)
                contributed.Add((target.Note.Id, new(source.Note.Id, source.Note.Title, source.Note.Path, token.Heading)));
        }
        foreach (var token in source.Markdown.DistinctBy(x => (x.Start, x.Length)))
        {
            if (token.Image) continue;
            var targetPath = token.Url.StartsWith('#') ? source.Note.Path : PortableNoteLinks.ResolvePath(source.Note.Path, token.Url);
            if (targetPath is null || !targetPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) continue;
            var candidates = byPath.GetValueOrDefault(targetPath) ?? [];
            var target = candidates.Count == 1 ? candidates[0] : null;
            var heading = token.Url.Contains('#') ? Uri.UnescapeDataString(token.Url[(token.Url.IndexOf('#') + 1)..]) : null;
            var state = candidates.Count switch { 0 => "broken", 1 => "resolved", _ => "ambiguous" };
            if (target is not null && !string.IsNullOrEmpty(heading) && !headingIds[target.Note.Id].Contains(heading)) state = "missing-heading";
            links.Add(new(token.Start, token.Length, source.Document.Body.Substring(token.Start, token.Length), token.Url, null, heading, state,
                target?.Note.Id, target?.Note.Path, target?.Note.Title, candidates.Count > 1 ? candidates.Select(x => x.Note.Id).ToArray() : null, "markdown"));
            if (target is not null && target.Note.Id != source.Note.Id) contributed.Add((target.Note.Id, new(source.Note.Id, source.Note.Title, source.Note.Path, heading)));
        }
        return (links, contributed);
    }

    private NoteLinks Assemble(Guid id) => new(id, outgoing.GetValueOrDefault(id) ?? [], incoming[id].Values
        .OrderBy(x => x.SourceTitle, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.SourcePath, StringComparer.OrdinalIgnoreCase).ToArray());

    private LinkIssue[] IssuesFor(Guid id)
    {
        var note = notes[id].Note;
        return (outgoing.GetValueOrDefault(id) ?? []).Where(l => l.State != "resolved").Select(l => new LinkIssue(id, note.Title, note.Path, note.Revision, l)).ToArray();
    }

    private LinkIssue[] FlattenIssues() => issuesBySource.Values.SelectMany(x => x)
        .OrderBy(x => x.SourcePath, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Link.Start).ToArray();

    private static IEnumerable<string> NameKeys(Indexed note) =>
        note.Document.Aliases.Append(note.Note.Title).Append(Path.GetFileNameWithoutExtension(note.Note.Path)).Distinct(StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> HeadingIds(Indexed note)
    {
        var slugger = new HeadingSlugger();
        return note.Document.Headings.Select(slugger.Add).ToHashSet(StringComparer.Ordinal);
    }

    private static bool SameIdentity(Indexed a, Indexed b) =>
        string.Equals(a.Note.Path, b.Note.Path, StringComparison.Ordinal)
        && string.Equals(a.Note.Title, b.Note.Title, StringComparison.Ordinal)
        && a.Document.Aliases.SequenceEqual(b.Document.Aliases, StringComparer.Ordinal)
        && a.Document.Headings.SequenceEqual(b.Document.Headings, StringComparer.Ordinal);

    // The lookups hold the previous record for this note; swap in the new one so nothing keeps the old text alive.
    private void ReplaceInLookups(Indexed next)
    {
        void Replace(List<Indexed>? list)
        {
            if (list is null) return;
            for (var i = 0; i < list.Count; i++) if (list[i].Note.Id == next.Note.Id) list[i] = next;
        }
        Replace(byPath.GetValueOrDefault(next.Note.Path));
        foreach (var key in NameKeys(next)) Replace(byName.GetValueOrDefault(key));
    }

    private List<Indexed> ResolveCandidates(string target)
    {
        if (target.StartsWith("id:", StringComparison.OrdinalIgnoreCase))
            return Guid.TryParse(target[3..], out var id) && notes.TryGetValue(id, out var byId) ? [byId] : [];
        if (target.Contains('/') || target.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            return byPath.GetValueOrDefault(target) ?? [];
        return byName.GetValueOrDefault(target) ?? [];
    }
}
