using System.Threading.RateLimiting;
using Slate.Lib.Core;

namespace Slate.Lib.Api;

/// <summary>What a share link shows: the note's title and body, never its path, front matter, comments or history.</summary>
public sealed record SharedNoteView(string Title, string Markdown, DateTimeOffset? ExpiresAt);

/// <summary>
/// Read-only share links to single notes. The owner makes, lists and revokes links with a device token on the API's
/// own listener. Anyone holding a link reads that one note, and the pictures it embeds, on the separate share
/// listener (<c>Sharing:Port</c>), which answers nothing else: no other routes, no writes, no sign-in. A share route
/// is never served on the main listener, so the two cannot be confused.
/// </summary>
public static class NoteShareEndpoints
{
    public const string NoIndex = "noindex, nofollow, noarchive";

    /// <summary>A share route: <c>/v1/shared/{token}</c> or <c>/v1/shared/{token}/assets/{id}</c>.</summary>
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
        app.MapGet("/v1/notes/{id:guid}/shares", (LibraryStore library, NoteShareStore shares, Guid id) =>
        {
            library.Read(id);
            return shares.List(id);
        });
        app.MapPost("/v1/notes/{id:guid}/shares", (LibraryStore library, NoteShareStore shares, Guid id, CreateNoteShareRequest request) =>
        {
            library.Read(id);
            var (share, token) = shares.Create(id, request);
            // A path, not a full address: the web app serves /s/{token} on whatever public origin it runs at.
            return Results.Created($"/v1/notes/{id:D}/shares/{share.Id:D}", new CreatedNoteShare(share, "/s/" + token));
        });
        app.MapDelete("/v1/notes/{id:guid}/shares/{shareId:guid}", (NoteShareStore shares, Guid id, Guid shareId) =>
            shares.Revoke(id, shareId) ? Results.NoContent() : Results.Problem("No such active link on this note.", statusCode: 404));
        app.MapGet("/v1/shares", (LibraryStore library, NoteShareStore shares) =>
        {
            var listings = new List<NoteShareListing>();
            foreach (var share in shares.ListAll())
            {
                try
                {
                    var note = library.Read(share.NoteId);
                    listings.Add(new(share, note.Title, note.Path));
                }
                catch (FileNotFoundException) { } // A deleted note's links open nothing; they are not listed.
            }
            return listings;
        });

        string[] reads = [HttpMethods.Get, HttpMethods.Head];
        app.MapMethods("/v1/shared/{token}", reads, (HttpContext context, LibraryStore library, NoteShareStore shares, string token) =>
        {
            // A HEAD probe (a link preview, a checker) is not a visit.
            var count = HttpMethods.IsGet(context.Request.Method);
            if (shares.Open(token, count) is not { } share || Read(library, share.NoteId) is not { } note) return Closed();
            return Results.Ok(new SharedNoteView(note.Title, PublicBody(note), share.ExpiresAt));
        });
        app.MapMethods("/v1/shared/{token}/assets/{assetId:guid}", reads, (LibraryStore library, NoteShareStore shares, AssetStore assets, string token, Guid assetId) =>
        {
            // Only a picture or file the published body links or embeds. Asset ids that appear in front matter, code
            // examples or raw HTML are text, not attachments, and stay as closed as a bad token.
            if (shares.Open(token, count: false) is not { } share || Read(library, share.NoteId) is not { } note
                || !PublicAttachments(note).Contains(assetId)) return Closed();
            try
            {
                var item = assets.Open(assetId);
                return Results.File(item.Path, item.Metadata.ContentType, item.Metadata.InlineImage ? null : item.Metadata.OriginalFilename, enableRangeProcessing: true);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or InvalidDataException) { return Closed(); }
        });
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

    private static LibraryNote? Read(LibraryStore library, Guid id)
    {
        try { return library.Read(id); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    /// <summary>Malformed, unknown, revoked and expired links, and notes since deleted, all look the same.</summary>
    private static IResult Closed() => Results.Problem("This link doesn't open anything: it may have been revoked or have expired.", statusCode: 404);
}
