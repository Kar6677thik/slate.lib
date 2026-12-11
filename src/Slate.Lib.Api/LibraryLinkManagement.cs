using Slate.Lib.Core;

namespace Slate.Lib.Api;

public sealed partial class LibraryStore
{
    public LinkIssuePage LinkIssues(int page) => links?.Issues(page) ?? throw new InvalidOperationException("Links are not configured.");

    private IReadOnlyList<NoteTextPreview> IncomingRepairs(IReadOnlyDictionary<string, string> moved, LinkIndex resolver) =>
        NoteWorkflows.IncomingRepairs(notes.Select(x => (x.Key, x.Value)), Read, moved, resolver);

    public NoteTextPreview PreviewWikiExport(Guid id) => NoteWorkflows.PreviewWikiExport(this, id);
    public NoteTextPreview PreviewLinkRepair(Guid id, LinkRepairRequest request) => NoteWorkflows.PreviewLinkRepair(this, id, request);
    public LibraryNote ApplyWikiExport(Guid id, WikiExportRequest request) => NoteWorkflows.ApplyWikiExport(this, id, request);
    public LibraryNote ApplyLinkRepair(Guid id, LinkRepairRequest request) => NoteWorkflows.ApplyLinkRepair(this, id, request);
}
