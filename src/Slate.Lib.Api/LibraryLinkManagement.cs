using Slate.Lib.Core;

namespace Slate.Lib.Api;

public sealed partial class LibraryStore
{
    public LinkIssuePage LinkIssues(int page) => links?.Issues(page) ?? throw new InvalidOperationException("Links are not configured.");

    private IReadOnlyList<NoteTextPreview> IncomingRepairs(IReadOnlyDictionary<string, string> moved, LinkIndex resolver)
    {
        var candidates = notes.Where(x => moved.ContainsKey(x.Value)).SelectMany(x => resolver.Read(x.Key).Backlinks).Select(x => x.SourceId).Distinct().ToArray();
        var previews = new List<NoteTextPreview>(); long bytes = 0;
        foreach (var id in candidates)
        {
            var note = Read(id); if (moved.ContainsKey(note.Path)) continue;
            var parsed = NoteDocument.Parse(note.Markdown, note.Path); var changes = new List<LinkReplacement>();
            foreach (var link in resolver.Read(id).Outgoing)
            {
                if (link.TargetId is not { } targetId || link.TargetPath is not { } oldPath || !moved.TryGetValue(oldPath, out var newPath)) continue;
                string replacement;
                if (link.Kind == "markdown") replacement = PortableNoteLinks.RelativeUrl(note.Path, newPath, link.Target.Contains('#') ? link.Target[(link.Target.IndexOf('#') + 1)..] : null);
                else if (link.Target.Equals(oldPath, StringComparison.OrdinalIgnoreCase)) replacement = "[[id:" + targetId + (link.Heading is null ? "" : "#" + link.Heading) + "|" + (link.Label ?? link.Target).Replace("]", "", StringComparison.Ordinal) + "]]";
                else continue; // UUID/title links survive the move without a repair.
                changes.Add(new(parsed.HeaderEnd + link.Start, link.Length, link.Raw, replacement, targetId, newPath));
            }
            if (changes.Count == 0) continue;
            bytes += System.Text.Encoding.UTF8.GetByteCount(note.Markdown) * 2L;
            if (previews.Count >= 100 || bytes > 16 * 1024 * 1024 || changes.Count > 5000) throw new ArgumentException("This move affects too many incoming links. Split the selection into smaller moves.");
            previews.Add(NoteWorkflows.TextPreview(note, changes));
        }
        return previews;
    }

    public NoteTextPreview PreviewWikiExport(Guid id) => NoteWorkflows.PreviewWikiExport(this, id);
    public NoteTextPreview PreviewLinkRepair(Guid id, LinkRepairRequest request) => NoteWorkflows.PreviewLinkRepair(this, id, request);
    public LibraryNote ApplyWikiExport(Guid id, WikiExportRequest request) => NoteWorkflows.ApplyWikiExport(this, id, request);
    public LibraryNote ApplyLinkRepair(Guid id, LinkRepairRequest request) => NoteWorkflows.ApplyLinkRepair(this, id, request);
}
