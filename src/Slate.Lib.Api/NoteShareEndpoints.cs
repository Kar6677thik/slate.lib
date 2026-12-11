using System.Threading.RateLimiting;
using Slate.Lib.Core;

namespace Slate.Lib.Api;

/// <summary>
/// What a share link shows of a note: its title and body, never its path, front matter, comments or history. In a
/// folder link, <see cref="Links"/> lists the note's links to other notes the same link opens, so a reader can follow
/// them, and <see cref="Folder"/> names the folder to go back to.
/// </summary>
public sealed record SharedNoteView(string Title, string Markdown, DateTimeOffset? ExpiresAt, string Kind = "note",
    IReadOnlyList<SharedNoteLink>? Links = null, SharedFolderRef? Folder = null);

/// <summary>A link in a shared note's body (as the reader's Markdown sees it) to another note the same folder link opens.</summary>
public sealed record SharedNoteLink(string Raw, string Target, string? Heading, Guid NoteId, string Kind = "wiki");

public sealed record SharedFolderRef(string Title);

/// <summary>
/// What a folder link shows: the folder's name and its notes' titles. <see cref="SharedFolderNote.Folder"/> is the
/// subfolder a note sits in, relative to the shared folder ("" at its top), so nothing above the folder is revealed.
/// </summary>
public sealed record SharedFolderView(string Title, IReadOnlyList<SharedFolderNote> Notes, DateTimeOffset? ExpiresAt, string Kind = "folder");

public sealed record SharedFolderNote(Guid Id, string Title, string Folder);

/// <summary>
/// Read-only share links to single notes and to folders. The owner makes, lists and revokes links with a device token
/// on the API's own listener. Anyone holding a link reads that note (or the folder's notes), and the pictures they
/// embed, on the separate share
/// listener (<c>Sharing:Port</c>), which answers nothing else: no other routes, no writes, no sign-in. A share route
/// is never served on the main listener, so the two cannot be confused.
/// </summary>
public static class NoteShareEndpoints
{
    public const string NoIndex = "noindex, nofollow, noarchive";

    /// <summary>A share route: <c>/v1/shared/{token}</c> and the reads beneath it.</summary>
    public static bool IsSharedPath(PathString path) => path.StartsWithSegments("/v1/shared");

    /// <summary>True when the request arrived on the share listener's port.</summary>
    public static bool OnShareListener(HttpContext context, int? sharePort) => sharePort is { } port && context.Connection.LocalPort == port;

    /// <summary>
    /// Readers of share links share one budget: one owner's links are read by a handful of people, and anything far
    /// beyond that is scraping. Refused requests get a 429 rather than queueing.
    /// </summary>
    public static readonly FixedWindowRateLimiter Readers = new(new FixedWindowRateLimiterOptions
    {
        PermitLimit = 300,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0,
        AutoReplenishment = true,
    });

    public static void MapNoteShares(this WebApplication app)
    {
        app.MapGet("/v1/notes/{id:guid}/shares", (ILibraryStore library, NoteShareStore shares, Guid id) =>
        {
            library.Read(id);
            return shares.List(id);
        });
        app.MapPost("/v1/notes/{id:guid}/shares", (ILibraryStore library, NoteShareStore shares, Guid id, CreateNoteShareRequest request) =>
        {
            library.Read(id);
            var (share, token) = shares.Create(id, request);
            // A path, not a full address: the web app serves /s/{token} on whatever public origin it runs at.
            return Results.Created($"/v1/notes/{id:D}/shares/{share.Id:D}", new CreatedNoteShare(share, "/s/" + token));
        });
        app.MapDelete("/v1/notes/{id:guid}/shares/{shareId:guid}", (NoteShareStore shares, Guid id, Guid shareId) =>
            shares.Revoke(id, shareId) ? Results.NoContent() : Results.Problem("No such active link on this note.", statusCode: 404));
        app.MapGet("/v1/folder-shares", (ILibraryStore library, NoteShareStore shares, string folder) =>
        {
            RequireFolder(library, folder);
            return shares.ListFolder(folder);
        });
        app.MapPost("/v1/folder-shares", (ILibraryStore library, NoteShareStore shares, CreateFolderShareRequest request) =>
        {
            // Checked and stored under the library's writer lock, so a rename can't slip between them and leave a link to
            // a path that is already gone (and that a new folder could take).
            var (share, token) = library.WithWriterLock(() =>
            {
                RequireFolder(library, request.Folder);
                return shares.CreateForFolder(request.Folder, request);
            });
            return Results.Created($"/v1/shares/{share.Id:D}", new CreatedNoteShare(share, "/s/" + token));
        });
        app.MapDelete("/v1/shares/{shareId:guid}", (NoteShareStore shares, Guid shareId) =>
            shares.Revoke(shareId) ? Results.NoContent() : Results.Problem("No such active link.", statusCode: 404));
        app.MapGet("/v1/shares", (ILibraryStore library, NoteShareStore shares) =>
        {
            var listings = new List<NoteShareListing>();
            foreach (var share in shares.ListAll())
            {
                // A deleted note's or folder's links open nothing; they are not listed.
                if (share.Folder is { } folder)
                {
                    if (SafeFolderExists(library, folder)) listings.Add(new(share, FolderTitle(folder), folder));
                }
                else if (share.NoteId is { } noteId && Read(library, noteId) is { } note) listings.Add(new(share, note.Title, note.Path));
            }
            return listings;
        });

        // Each read checks the token, the folder and the note's place in it, and takes its copy of the note, all under the
        // library's writer lock (library, then shares, as everywhere), so a rename can't land between the check and the copy.
        string[] reads = [HttpMethods.Get, HttpMethods.Head];
        app.MapMethods("/v1/shared/{token}", reads, (HttpContext context, ILibraryStore library, NoteShareStore shares, string token) => library.WithWriterLock(() =>
        {
            // A HEAD probe (a link preview, a checker) is not a visit.
            var count = HttpMethods.IsGet(context.Request.Method);
            if (shares.Open(token, count) is not { } share) return Closed();
            if (share.Folder is { } folder)
            {
                if (!SafeFolderExists(library, folder)) { shares.Revoke(share.Id); return Closed(); }
                var notes = library.NotesIn(folder, share.IncludeSubfolders)
                    .Select(entry => new SharedFolderNote(entry.Id!.Value, entry.Title ?? entry.Name, Subfolder(folder, entry.Path)))
                    .ToArray();
                return Results.Ok(new SharedFolderView(FolderTitle(folder), notes, share.ExpiresAt));
            }
            if (share.NoteId is not { } noteId || Read(library, noteId) is not { } note) return Closed();
            return Results.Ok(new SharedNoteView(note.Title, PublicBody(note), share.ExpiresAt));
        }));
        app.MapMethods("/v1/shared/{token}/assets/{assetId:guid}", reads, (ILibraryStore library, NoteShareStore shares, AssetStore assets, string token, Guid assetId) => library.WithWriterLock(() =>
            shares.Open(token, count: false) is { NoteId: { } noteId } && Read(library, noteId) is { } note ? Attachment(assets, note, assetId) : Closed()));
        app.MapMethods("/v1/shared/{token}/notes/{noteId:guid}", reads, (ILibraryStore library, NoteShareStore shares, string token, Guid noteId) => library.WithWriterLock(() =>
        {
            if (FolderNote(library, shares, token, noteId) is not var (share, note)) return Closed();
            var links = new List<SharedNoteLink>();
            try
            {
                foreach (var link in library.Links(note.Id).Outgoing)
                    if (link is { TargetId: { } target, TargetPath: { } path } && InFolder(share, path))
                        links.Add(new(link.Raw, link.Target, link.Heading, target, link.Kind));
            }
            catch (InvalidOperationException) { } // No link index: links read as plain text.
            return Results.Ok(new SharedNoteView(note.Title, PublicBody(note), share.ExpiresAt, Links: links, Folder: new(FolderTitle(share.Folder!))));
        }));
        app.MapMethods("/v1/shared/{token}/notes/{noteId:guid}/assets/{assetId:guid}", reads, (ILibraryStore library, NoteShareStore shares, AssetStore assets, string token, Guid noteId, Guid assetId) => library.WithWriterLock(() =>
            FolderNote(library, shares, token, noteId) is var (_, note) ? Attachment(assets, note, assetId) : Closed()));
    }

    /// <summary>
    /// A note a folder link opens right now: the link works, the folder still exists, and the note sits in it (or under
    /// it, when subfolders are included). Membership is checked at every read, so a note moved out closes at once.
    /// </summary>
    private static (NoteShare Share, LibraryNote Note)? FolderNote(ILibraryStore library, NoteShareStore shares, string token, Guid noteId)
    {
        if (shares.Open(token, count: false) is not { Folder: { } folder } share) return null;
        if (!SafeFolderExists(library, folder)) { shares.Revoke(share.Id); return null; }
        return Read(library, noteId) is { } note && InFolder(share, note.Path) ? (share, note) : null;
    }

    /// <summary>
    /// Whether a note sits in the shared folder. Paths compare the way the disk does (exactly, on Linux), so a folder that
    /// differs only in case, such as <c>inbox</c> beside a shared <c>Inbox</c>, is a different folder and stays private.
    /// </summary>
    public static bool InFolder(NoteShare share, string notePath)
    {
        if (share.Folder is not { } folder) return false;
        var prefix = folder + "/";
        return notePath.StartsWith(prefix, LibraryStore.PathComparison)
            && (share.IncludeSubfolders || notePath.IndexOf('/', prefix.Length) < 0);
    }

    /// <summary>
    /// Only a picture or file the published body links or embeds. Asset ids that appear in front matter, code examples
    /// or raw HTML are text, not attachments, and stay as closed as a bad token.
    /// </summary>
    private static IResult Attachment(AssetStore assets, LibraryNote note, Guid assetId)
    {
        if (!PublicAttachments(note).Contains(assetId)) return Closed();
        try
        {
            var item = assets.Open(assetId);
            return Results.File(item.Path, item.Metadata.ContentType, item.Metadata.InlineImage ? null : item.Metadata.OriginalFilename, enableRangeProcessing: true);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or InvalidDataException) { return Closed(); }
    }

    /// <summary>
    /// Folder links close for good when their folder is renamed, moved or deleted, here and on every later reread of the
    /// library, so a folder made later at the old path never opens to an old link. Links whose folder vanished while the
    /// server was down close now.
    /// </summary>
    public static void CloseLinksWhenFoldersMove(ILibraryStore library, NoteShareStore shares)
    {
        library.FoldersChanged += gone => shares.CloseFolders(gone, folder => SafeFolderExists(library, folder));
        try { shares.CloseFolders(null, folder => SafeFolderExists(library, folder)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException) { }
    }

    private static void RequireFolder(ILibraryStore library, string folder)
    {
        if (!library.FolderExists(folder)) throw new DirectoryNotFoundException();
    }

    private static bool SafeFolderExists(ILibraryStore library, string folder)
    {
        try { return library.FolderExists(folder); }
        catch (ArgumentException) { return false; }
    }

    private static string FolderTitle(string folder) => folder[(folder.LastIndexOf('/') + 1)..];

    /// <summary>Where a note sits below the shared folder: "" at its top, otherwise the subfolder path.</summary>
    private static string Subfolder(string folder, string notePath)
    {
        var rest = notePath[(folder.Length + 1)..];
        var slash = rest.LastIndexOf('/');
        return slash < 0 ? "" : rest[..slash];
    }

    /// <summary>The note's body as a reader sees it: everything after the front matter.</summary>
    private static string PublicBody(LibraryNote note)
    {
        var document = NoteDocument.Parse(note.Markdown, note.Path, allowMissingId: true);
        return note.Markdown.TrimStart('﻿')[document.HeaderEnd..].TrimStart('\r', '\n');
    }

    /// <summary>Attachments the published body actually links or shows, as Markdown links and images.</summary>
    internal static HashSet<Guid> PublicAttachments(LibraryNote note)
    {
        var ids = new HashSet<Guid>();
        foreach (var link in PortableNoteLinks.Extract(PublicBody(note)))
            if (AssetReferences.TryParse(note.Path, link.Url, out var id)) ids.Add(id);
        return ids;
    }

    private static LibraryNote? Read(ILibraryStore library, Guid id)
    {
        try { return library.Read(id); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    /// <summary>Malformed, unknown, revoked and expired links, and notes since deleted, all look the same.</summary>
    private static IResult Closed() => Results.Problem("This link doesn't open anything: it may have been revoked or have expired.", statusCode: 404);
}
