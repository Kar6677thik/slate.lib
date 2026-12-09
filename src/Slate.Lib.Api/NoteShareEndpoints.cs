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

        app.MapGet("/v1/shared/{token}", (LibraryStore library, NoteShareStore shares, string token) =>
        {
            if (shares.Open(token, count: true) is not { } share || Read(library, share.NoteId) is not { } note) return Closed();
            var body = NoteDocument.Parse(note.Markdown, note.Path, allowMissingId: true);
            var text = note.Markdown.TrimStart('﻿')[body.HeaderEnd..].TrimStart('\r', '\n');
            return Results.Ok(new SharedNoteView(note.Title, text, share.ExpiresAt));
        });
        app.MapGet("/v1/shared/{token}/assets/{assetId:guid}", (LibraryStore library, NoteShareStore shares, AssetStore assets, string token, Guid assetId) =>
        {
            // Only a picture or file the shared note itself embeds; any other asset id is as closed as a bad token.
            if (shares.Open(token, count: false) is not { } share || Read(library, share.NoteId) is not { } note
                || !AssetReferences.Extract(note.Path, note.Markdown).Contains(assetId)) return Closed();
            try
            {
                var item = assets.Open(assetId);
                return Results.File(item.Path, item.Metadata.ContentType, item.Metadata.InlineImage ? null : item.Metadata.OriginalFilename, enableRangeProcessing: true);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or InvalidDataException) { return Closed(); }
        });
    }

    private static LibraryNote? Read(LibraryStore library, Guid id)
    {
        try { return library.Read(id); }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    /// <summary>Malformed, unknown, revoked and expired links, and notes since deleted, all look the same.</summary>
    private static IResult Closed() => Results.Problem("This link doesn't open anything: it may have been revoked or have expired.", statusCode: 404);
}
