using System.Text;
using Slate.Lib.Core;

namespace Slate.Lib.Api;

/// <summary>
/// The note workflows (answering a question, appending a capture to a note, turning wiki links into Markdown links,
/// repairing a broken link), written once against <see cref="ILibraryStore"/> so the file store and the database store run
/// the same checks and make the same change. Each reads and saves through the store it's given, under that store's writer
/// lock, so the revision a preview shows is the one its save checks.
/// </summary>
internal static class NoteWorkflows
{
    public static LibraryNote AnswerQuestion(ILibraryStore store, Guid id, AnswerQuestionRequest request) => store.WithWriterLock(() =>
    {
        var note = store.Read(id);
        if (note.Revision != request.Revision) throw new LibraryPreconditionException("The question changed. Review the latest version before answering.");
        return store.Update(id, new(KnowledgeWorkflows.Answer(note.Markdown, request.Answer, request.AnsweredAt), request.Revision));
    });

    public static CaptureAppendPreview PreviewCaptureAppend(ILibraryStore store, Guid destinationId, Guid captureId) => store.WithWriterLock(() =>
    {
        if (destinationId == captureId) throw new ArgumentException("Choose another note as destination.");
        var destination = store.Read(destinationId);
        var capture = store.Read(captureId);
        var next = KnowledgeWorkflows.AppendCapture(destination.Markdown, destination.Path, capture.Markdown, capture.Path);
        if (Encoding.UTF8.GetByteCount(next) > NoteDocument.MaxBytes) throw new InvalidDataException("The combined note exceeds the size limit.");
        return new CaptureAppendPreview(captureId, destinationId, destination.Path, destination.Revision, capture.Revision, next);
    });

    public static LibraryNote AppendCapture(ILibraryStore store, Guid destinationId, AppendCaptureRequest request) => store.WithWriterLock(() =>
    {
        var preview = PreviewCaptureAppend(store, destinationId, request.CaptureId);
        if (preview.DestinationRevision != request.DestinationRevision || preview.CaptureRevision != request.CaptureRevision)
            throw new LibraryPreconditionException("A note changed after the append preview.");
        return store.Update(destinationId, new(preview.ProposedMarkdown, preview.DestinationRevision));
    });

    public static NoteTextPreview PreviewWikiExport(ILibraryStore store, Guid id) => store.WithWriterLock(() =>
    {
        var note = store.Read(id);
        var parsed = NoteDocument.Parse(note.Markdown, note.Path);
        var resolver = new LinkIndex();
        resolver.Reconcile(store.AllNotes());
        var changes = resolver.Read(id).Outgoing.Where(x => x.Kind == "wiki" && x.State == "resolved" && x.TargetId is not null && x.TargetPath is not null).Select(link =>
        {
            var label = (link.Label ?? link.TargetTitle ?? link.Target).Replace("\\", "\\\\", StringComparison.Ordinal).Replace("[", "\\[", StringComparison.Ordinal).Replace("]", "\\]", StringComparison.Ordinal);
            var url = PortableNoteLinks.RelativeUrl(note.Path, link.TargetPath!, link.Heading is null ? null : Uri.EscapeDataString(HeadingSlugger.Slug(link.Heading)));
            return new LinkReplacement(parsed.HeaderEnd + link.Start, link.Length, link.Raw, $"[{label}]({url})", link.TargetId!.Value, link.TargetPath!);
        }).ToArray();
        return TextPreview(note, changes);
    });

    public static NoteTextPreview PreviewLinkRepair(ILibraryStore store, Guid id, LinkRepairRequest request) => store.WithWriterLock(() =>
    {
        var note = store.Read(id);
        var target = store.Read(request.TargetId);
        if (note.Revision != request.SourceRevision || target.Revision != request.TargetRevision) throw new LibraryPreconditionException("A note changed. Review the link again.");
        var resolver = new LinkIndex();
        resolver.Reconcile(store.AllNotes());
        var link = resolver.Read(id).Outgoing.FirstOrDefault(l => l.Start == request.Start && l.State != "resolved") ?? throw new LibraryPreconditionException("The link is no longer broken.");
        // A missing heading is explicitly repaired to the chosen note, without guessing another heading.
        var replacement = link.Kind == "markdown"
            ? PortableNoteLinks.RelativeUrl(note.Path, target.Path)
            : "[[id:" + target.Id + "|" + (link.Label ?? target.Title).Replace("]", "", StringComparison.Ordinal) + "]]";
        var parsed = NoteDocument.Parse(note.Markdown, note.Path);
        return TextPreview(note, [new(parsed.HeaderEnd + link.Start, link.Length, link.Raw, replacement, target.Id, target.Path)]);
    });

    public static LibraryNote ApplyWikiExport(ILibraryStore store, Guid id, WikiExportRequest request) => store.WithWriterLock(() =>
    {
        var preview = PreviewWikiExport(store, id);
        if (preview.Revision != request.SourceRevision || preview.ProposedMarkdown != request.ProposedMarkdown)
            throw new LibraryPreconditionException("A source or link target changed. Preview the conversion again.");
        return store.Update(id, new(preview.ProposedMarkdown, preview.Revision));
    });

    public static LibraryNote ApplyLinkRepair(ILibraryStore store, Guid id, LinkRepairRequest request) => store.WithWriterLock(() =>
    {
        var preview = PreviewLinkRepair(store, id, request);
        return store.Update(id, new(preview.ProposedMarkdown, preview.Revision));
    });

    /// <summary>A note with replacements made, checked to still hold the text each replaces and to still parse.</summary>
    public static NoteTextPreview TextPreview(LibraryNote note, IReadOnlyList<LinkReplacement> replacements)
    {
        var source = note.Markdown;
        foreach (var change in replacements.OrderByDescending(x => x.Start))
        {
            if (source.Substring(change.Start, change.Length) != change.Original) throw new LibraryPreconditionException("A link changed while its preview was prepared.");
            source = source.Remove(change.Start, change.Length).Insert(change.Start, change.Proposed);
        }
        NoteDocument.Parse(source, note.Path);
        return new(note.Id, note.Path, note.Revision, note.Markdown, source, replacements);
    }
}
