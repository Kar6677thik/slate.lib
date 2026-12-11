using System.Globalization;
using Slate.Lib.Core;

namespace Slate.Lib.Api;

public sealed partial class LibraryStore
{
    public LibraryNote Daily(DailyNoteRequest request)
    {
        lock (gate)
        {
            if (request.Date.Year < 1900) throw new ArgumentException("Choose a supported local date.");
            // Preserve legacy uppercase Daily directories without an unreviewed content move.
            var folder = Directory.EnumerateDirectories(paths.Root).Select(Path.GetFileName).FirstOrDefault(x => x!.Equals("daily", StringComparison.OrdinalIgnoreCase)) ?? "daily";
            if (!Directory.Exists(paths.Resolve(folder!, true))) CreateFolder(new("", folder!));
            var name = request.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); var relative = folder + "/" + name + ".md";
            if (File.Exists(paths.Resolve(relative))) return ReadPath(relative);
            var id = Guid.NewGuid(); var now = DateTimeOffset.UtcNow.ToString("O");
            var markdown = FrontMatter.SetScalars(NoteDocument.AddId("# " + name + "\n\n", id), new Dictionary<string, string> { ["created"] = now, ["updated"] = now });
            return CreateNote(new(folder!, name, name, id, markdown));
        }
    }
    // The workflows are shared with the database store (NoteWorkflows), so the two make the same change.
    public LibraryNote AnswerQuestion(Guid id, AnswerQuestionRequest request) => NoteWorkflows.AnswerQuestion(this, id, request);
    public CaptureAppendPreview PreviewCaptureAppend(Guid destinationId, Guid captureId) => NoteWorkflows.PreviewCaptureAppend(this, destinationId, captureId);
    public LibraryNote AppendCapture(Guid destinationId, AppendCaptureRequest request) => NoteWorkflows.AppendCapture(this, destinationId, request);
}
