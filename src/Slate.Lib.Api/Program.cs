using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Slate.Lib.Api;
using Slate.Lib.Core;

var command = args.FirstOrDefault();
if (command == "--asset-worker")
{
    try { await LocalAssetExtractor.WorkerAsync(args[1], args[2], args[3]); }
    catch { Environment.ExitCode = 1; }
    return;
}
var setup = command is "--initialize-library" or "--create-device-token" or "--list-devices" or "--revoke-device" or "--rotate-device-token" or "--rebuild-index" or "--initialize-git";
var builder = WebApplication.CreateBuilder(setup ? [] : args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options => options.SingleLine = true);
string ConfiguredPath(string key) => Path.GetFullPath(builder.Configuration[key] ?? throw new InvalidOperationException($"Configure {key}."), builder.Environment.ContentRootPath);
var authenticationFile = ConfiguredPath("Authentication:DeviceFile");
var tokens = new DeviceTokens(authenticationFile);
if (command == "--create-device-token")
{
    Console.WriteLine(tokens.Create(args.ElementAtOrDefault(1) ?? "Windows"));
    return;
}
if (command == "--rotate-device-token")
{
    Console.WriteLine(tokens.Rotate(args.ElementAtOrDefault(1) ?? throw new ArgumentException("Provide the device label to rotate.")));
    return;
}
if (command == "--revoke-device")
{
    var revoked = tokens.Revoke(args.ElementAtOrDefault(1) ?? throw new ArgumentException("Provide the device label to revoke."));
    Console.WriteLine($"Revoked {revoked.Label} ({revoked.Id:D}).");
    return;
}
if (command == "--list-devices")
{
    foreach (var device in tokens.Load())
        Console.WriteLine($"{device.Label}\t{device.Status}\tcreated {device.CreatedAt:O}\tlast used {(device.LastUsedAt?.ToString("O") ?? "never")}\t{device.Id:D}");
    return;
}
var paths = new LibraryPaths(ConfiguredPath("Library:RootPath"));
if (command == "--initialize-library")
{
    Console.WriteLine($"Initialized library; added IDs to {LibrarySetup.Initialize(paths)} note(s).");
    return;
}
var derivedRoot = Path.GetFullPath(builder.Configuration["Data:DerivedPath"] ?? "../../.local/derived", builder.Environment.ContentRootPath);
try
{
    foreach (var directory in new[] { derivedRoot, Path.Combine(derivedRoot, "search"), Path.Combine(derivedRoot, "attachments") })
    {
        Directory.CreateDirectory(directory);
        var probe = Path.Combine(directory, ".write-probe-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(probe, []);
        File.Delete(probe);
    }
}
catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
{
    // Derived data is disposable, so an unwritable location costs a rebuild per restart, not an outage.
    var fallback = Path.Combine(Path.GetTempPath(), "slate-derived");
    Console.Error.WriteLine($"Data:DerivedPath {derivedRoot} is not writable ({exception.Message}); using {fallback} for derived data.");
    derivedRoot = fallback;
}
var assetRoot = Path.GetFullPath(builder.Configuration["Data:AssetsPath"] ?? "../../.local/assets", builder.Environment.ContentRootPath);
var assetRelative = Path.GetRelativePath(paths.Root, assetRoot);
if (!assetRelative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && assetRelative != ".." && !Path.IsPathRooted(assetRelative))
    throw new InvalidOperationException("Data:AssetsPath must be outside the Markdown library root.");
var assetOptions = new AssetOptions
{
    RootPath = assetRoot,
    MaximumBytes = builder.Configuration.GetValue("Data:MaximumAssetBytes", 25L * 1024 * 1024)
};
var stateRoot = Path.GetFullPath(builder.Configuration["Git:StatePath"] ?? "../../.local/server/state", builder.Environment.ContentRootPath);
var backupStatusFile = Path.GetFullPath(builder.Configuration["Backup:StatusFile"] ?? Path.Combine(stateRoot, "backup-status.json"), builder.Environment.ContentRootPath);
var updateOptions = new UpdateOptions
{
    ManifestPath = Path.GetFullPath(builder.Configuration["Updates:ManifestPath"] ?? "../../.local/releases/release-manifest.json", builder.Environment.ContentRootPath),
    ArtifactRoot = Path.GetFullPath(builder.Configuration["Updates:ArtifactRoot"] ?? "../../.local/releases", builder.Environment.ContentRootPath)
};
var trustedProxyNetworks = (builder.Configuration["Networking:TrustedProxyNetworks"] ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var trustedProxies = (builder.Configuration["Networking:TrustedProxies"] ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var gitOptions = new GitOptions
{
    RemoteName = builder.Configuration["Git:RemoteName"] ?? "origin",
    Branch = builder.Configuration["Git:Branch"] ?? "main",
    StatePath = stateRoot,
    CommitDebounceSeconds = builder.Configuration.GetValue("Git:CommitDebounceSeconds", 30),
    CommitMaximumSeconds = builder.Configuration.GetValue("Git:CommitMaximumSeconds", 120),
    SyncIntervalSeconds = builder.Configuration.GetValue("Git:SyncIntervalSeconds", 60),
    CommandTimeoutSeconds = builder.Configuration.GetValue("Git:CommandTimeoutSeconds", 30),
    AuthorName = builder.Configuration["Git:AuthorName"] ?? "Slate",
    AuthorEmail = builder.Configuration["Git:AuthorEmail"] ?? "slate@localhost"
};
if (command == "--rebuild-index")
{
    using var index = new SearchIndex(Path.Combine(derivedRoot, "search"));
    var library = new LibraryStore(paths);
    Console.WriteLine($"Rebuilt search index with {index.Rebuild(library.AllNotes())} note(s).");
    return;
}
if (command == "--initialize-git")
{
    using var loggerFactory = LoggerFactory.Create(logging => logging.AddSimpleConsole(options => options.SingleLine = true));
    var git = new GitSyncService(paths, Microsoft.Extensions.Options.Options.Create(gitOptions), loggerFactory.CreateLogger<GitSyncService>());
    await git.InitializeAsync();
    Console.WriteLine("Initialized local Git history for the Library.");
    return;
}
builder.Services.AddSingleton(paths);
builder.Services.AddSingleton(_ => new SearchIndex(Path.Combine(derivedRoot, "search")));
builder.Services.AddSingleton<LinkIndex>();
builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(assetOptions));
builder.Services.AddSingleton<AssetStore>();
builder.Services.AddSingleton(provider => new AssetDerivatives(provider.GetRequiredService<AssetStore>(), Path.Combine(derivedRoot, "attachments"), new LocalAssetExtractor()));
builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(gitOptions));
builder.Services.AddSingleton<GitSyncService>();
builder.Services.AddSingleton<LibraryStore>();
// Which store serves the library (step 9 of docs/STORAGE.md): Library:Store is files (the default) or database. Decided
// once, when the library is first needed at startup; switching either way checks first and may refuse (see LibraryCutover).
builder.Services.AddSingleton(provider => Slate.Lib.Api.Database.LibraryCutover.Decide(builder.Configuration["Library:Store"],
    provider.GetRequiredService<Slate.Lib.Api.Database.SlateDatabase>(), provider.GetRequiredService<LibraryPaths>(), provider.GetRequiredService<LibraryStore>(),
    provider.GetRequiredService<AssetStore>(), provider.GetRequiredService<GitSyncService>(), provider.GetRequiredService<ILoggerFactory>().CreateLogger("Slate.Lib.Api.LibraryCutover"),
    state: new Slate.Lib.Api.Database.ServerStateFiles(Path.Combine(stateRoot, "shares.json"), Path.Combine(stateRoot, "notifications.json"))));
builder.Services.AddSingleton<ILibraryStore>(provider => provider.GetRequiredService<Slate.Lib.Api.Database.LibraryServing>().Library);
builder.Services.AddSingleton(provider => new NotificationStore(Path.Combine(stateRoot, "notifications.json"), null,
    provider.GetRequiredService<Slate.Lib.Api.Database.LibraryServing>().DatabaseNotifications));
builder.Services.AddSingleton(provider => new NoteCommentStore(provider.GetRequiredService<LibraryPaths>(), provider.GetRequiredService<ILibraryStore>(), provider.GetRequiredService<GitSyncService>(),
    provider.GetRequiredService<Slate.Lib.Api.Database.LibraryServing>().DatabaseComments));
builder.Services.AddSingleton(tokens);
builder.Services.AddSingleton(provider => new NoteShareStore(Path.Combine(stateRoot, "shares.json"), null,
    provider.GetRequiredService<Slate.Lib.Api.Database.LibraryServing>().DatabaseShares));
// The port of the share listener: unauthenticated, read-only, and serving share routes only. Unset: no share links open.
var sharePort = builder.Configuration.GetValue<int?>("Sharing:Port");
builder.Services.AddSingleton(new OperationalHealth(paths.Root, assetRoot, authenticationFile, backupStatusFile));
builder.Services.AddSingleton(Microsoft.Extensions.Options.Options.Create(updateOptions));
builder.Services.AddSingleton<UpdateCatalog>();
builder.Services.AddHostedService<GitBackgroundService>();
// The Postgres library database. Optional until the storage cutover (docs/STORAGE.md).
// A factory registration, so the container owns the data source and disposes it at shutdown.
builder.Services.AddSingleton(_ => new Slate.Lib.Api.Database.SlateDatabase(builder.Configuration["Database:ConnectionString"]));
builder.Services.AddHostedService<Slate.Lib.Api.Database.DatabaseStartupService>();
// Phase 2 of docs/STORAGE.md: keep a checked copy of the library in the database. Database:Mirror=false turns it off.
var mirrorEnabled = !string.Equals(builder.Configuration["Database:Mirror"], "false", StringComparison.OrdinalIgnoreCase);
// The copy runs while the files serve; once the database serves, the export check keeps the files up to date instead.
builder.Services.AddSingleton(provider => new Slate.Lib.Api.Database.LibraryMirrorService(
    provider.GetRequiredService<Slate.Lib.Api.Database.SlateDatabase>(), provider.GetRequiredService<LibraryStore>(), provider.GetRequiredService<AssetStore>(),
    mirrorEnabled && !provider.GetRequiredService<Slate.Lib.Api.Database.LibraryServing>().ServesDatabase,
    provider.GetRequiredService<ILogger<Slate.Lib.Api.Database.LibraryMirrorService>>(), provider.GetRequiredService<LibraryPaths>()));
builder.Services.AddHostedService(provider => provider.GetRequiredService<Slate.Lib.Api.Database.LibraryMirrorService>());
builder.Services.AddSingleton<Slate.Lib.Api.Database.ExportCheckService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<Slate.Lib.Api.Database.ExportCheckService>());
// Step 11: copy the Git history into the database's versions, once.
builder.Services.AddHostedService<Slate.Lib.Api.Database.GitHistoryImportService>();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
    options.KnownProxies.Add(IPAddress.Loopback);
    options.KnownProxies.Add(IPAddress.IPv6Loopback);
    foreach (var proxy in trustedProxies) options.KnownProxies.Add(IPAddress.Parse(proxy));
    foreach (var network in trustedProxyNetworks) options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
});
var app = builder.Build();
app.UseForwardedHeaders();
app.Logger.LogInformation("Reading library at {LibraryRoot}", paths.Root);
try
{
    NoteShareEndpoints.CloseLinksWhenFoldersMove(app.Services.GetRequiredService<ILibraryStore>(), app.Services.GetRequiredService<NoteShareStore>());
    if (!tokens.Load().Any(device => device.RevokedAt is null))
        app.Logger.LogWarning("No active devices are configured. API access remains denied until --create-device-token is run.");
}
catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
{
    app.Logger.LogCritical("Library startup failed: {Reason}. Correct the configuration/content and restart.", exception.Message);
    throw;
}

app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    try
    {
        // The share listener answers GET and HEAD of share routes and nothing else; share routes exist only there.
        var onShareListener = NoteShareEndpoints.OnShareListener(context, sharePort);
        if (onShareListener || NoteShareEndpoints.IsSharedPath(context.Request.Path))
        {
            if (!onShareListener || !NoteShareEndpoints.IsSharedPath(context.Request.Path) || !(HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)))
            {
                await Results.NotFound().ExecuteAsync(context); return;
            }
            using var lease = NoteShareEndpoints.Readers.AttemptAcquire();
            if (!lease.IsAcquired)
            {
                context.Response.Headers.RetryAfter = "60";
                await Results.Problem("Too many requests for shared notes. Try again in a minute.", statusCode: 429).ExecuteAsync(context); return;
            }
            context.Response.Headers["X-Robots-Tag"] = NoteShareEndpoints.NoIndex;
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            await next(context); return;
        }
        if (context.Request.Path.StartsWithSegments("/health")) { await next(context); return; }
        if (!context.Request.IsHttps && context.Connection.RemoteIpAddress is { } remote && !IPAddress.IsLoopback(remote))
        {
            await Results.Problem("Use HTTPS outside localhost.", statusCode: 403).ExecuteAsync(context); return;
        }
        var authorization = context.Request.Headers.Authorization.ToString();
        var device = authorization.StartsWith("Bearer ", StringComparison.Ordinal) ? tokens.Identify(authorization[7..]) : null;
        if (device is null)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
            await Results.Problem("A valid device token is required.", statusCode: 401).ExecuteAsync(context); return;
        }
        context.Items[DeviceItem] = device;
        await next(context);
    }
    catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or LibraryConflictException or LibraryPreconditionException)
    {
        var (code, message) = exception switch
        {
            AssetTooLargeException => (413, "The attachment exceeds the configured size limit."),
            FileNotFoundException or DirectoryNotFoundException => (404, "The note or folder no longer exists."),
            InvalidDataException => (422, "The note or library metadata is invalid. Check the server log."),
            LibraryConflictException => (409, exception.Message),
            LibraryPreconditionException => (412, "The note changed since it was opened. Your draft was not saved."),
            SearchQueryException => (400, exception.Message),
            ArgumentException => (400, "Invalid library path or request."),
            InvalidOperationException => (503, exception.Message),
            _ => (503, "The library could not be read. Check the server log.")
        };
        app.Logger.LogWarning("Library request failed with {StatusCode}: {Reason}", code, exception.Message);
        await Results.Problem(message, statusCode: code).ExecuteAsync(context);
    }
});

app.MapNoteShares();
app.MapGet("/health/live", (OperationalHealth health) => Results.Ok(new { status = "Healthy", version = health.Version }));
app.MapGet("/health/ready", (OperationalHealth health) =>
{
    var ready = health.Readiness();
    return ready.Ready ? Results.Ok(new { status = ready.State }) : Results.Json(new { status = "NotReady", detail = ready.State }, statusCode: 503);
});
app.MapGet("/v1/database", (Slate.Lib.Api.Database.SlateDatabase database, Slate.Lib.Api.Database.LibraryMirrorService mirror, Slate.Lib.Api.Database.ExportCheckService exports) =>
    Results.Ok(database.Status with { Mirror = mirror.Status, Store = exports.Status }));
// Copies the library and checks the copy now, rather than at the next change.
app.MapPost("/v1/database/mirror", async (Slate.Lib.Api.Database.SlateDatabase database, Slate.Lib.Api.Database.LibraryMirrorService mirror, CancellationToken cancellationToken) =>
    !mirror.Enabled || database.Status.State != "Ready"
        ? Results.Problem("The database copy is off or the database isn't ready.", statusCode: 409)
        : Results.Ok(await mirror.RunAsync(cancellationToken, manual: true)));
app.MapGet("/v1/status", (ILibraryStore library, SearchIndex search, LinkIndex links, GitSyncService git, OperationalHealth health) =>
{
    var backup = health.ReadBackupStatus();
    return new LibraryStatus(library.LibraryId, library.NoteCount, library.LibraryVersion, search.SearchVersion, search.State, git.Status,
        health.Version, links.Version, "Ready", health.StartedAt, backup?.CompletedAt, backup?.State);
});
app.MapGet("/v1/devices", (DeviceTokens devices) => devices.Load());
app.MapGet("/v1/updates", (UpdateCatalog updates, string platform, string currentVersion) => updates.Check(platform, currentVersion));
app.MapGet("/v1/releases/{filename}", (UpdateCatalog updates, string filename) =>
{
    var release = updates.Open(filename);
    return Results.File(release.Path, "application/octet-stream", release.Metadata.FileName, enableRangeProcessing: true);
});
app.MapGet("/v1/library", (ILibraryStore library, string? path, int? page) => library.List(path ?? "", page ?? 0));
IResult NoteResult(HttpContext context, LibraryNote note)
{
    context.Response.Headers.ETag = note.Revision;
    return context.Request.Headers.IfNoneMatch.ToString() == note.Revision ? Results.StatusCode(304) : Results.Ok(note);
}
app.MapGet("/v1/notes/by-path", (HttpContext context, ILibraryStore library, string path) => NoteResult(context, library.ReadPath(path)));
app.MapGet("/v1/notes/{id:guid}", (HttpContext context, ILibraryStore library, Guid id) => NoteResult(context, library.Read(id)));
app.MapGet("/v1/notes/{id:guid}/links", (ILibraryStore library, Guid id) => library.Links(id));
app.MapGet("/v1/links/issues", (ILibraryStore library, int? page) => library.LinkIssues(page ?? 0));
app.MapGet("/v1/notes/{id:guid}/wiki-export", (ILibraryStore library, Guid id) => library.PreviewWikiExport(id));
app.MapPost("/v1/notes/{id:guid}/wiki-export", (ILibraryStore library, Guid id, WikiExportRequest request) => library.ApplyWikiExport(id, request));
app.MapPost("/v1/notes/{id:guid}/link-repair/preview", (ILibraryStore library, Guid id, LinkRepairRequest request) => library.PreviewLinkRepair(id, request));
app.MapPost("/v1/notes/{id:guid}/link-repair/apply", (ILibraryStore library, Guid id, LinkRepairRequest request) => library.ApplyLinkRepair(id, request));
app.MapPost("/v1/assets", async (HttpRequest request, AssetStore assets, CancellationToken cancellationToken) =>
{
    if (!Guid.TryParse(request.Query["id"], out var id)) throw new ArgumentException("An asset ID is required.");
    var metadata = await assets.UploadAsync(id, request.Query["filename"], request.ContentType, request.Body,
        request.ContentLength, request.Headers["X-Slate-Sha256"], cancellationToken);
    return Results.Created($"/v1/assets/{metadata.Id:D}/metadata", metadata);
});
app.MapGet("/v1/assets/{id:guid}/metadata", (AssetStore assets, Guid id) => assets.ReadMetadata(id));
app.MapGet("/v1/assets", (ILibraryStore library, int? page, bool? unreferenced) => library.ListAssets(page ?? 0, unreferenced ?? false));
app.MapGet("/v1/assets/{id:guid}/references", (ILibraryStore library, Guid id, int? page) => library.AssetNotes(id, page ?? 0));
app.MapGet("/v1/assets/{id:guid}/thumbnail", async (AssetDerivatives derived, Guid id, CancellationToken token) => Results.File(await derived.ThumbnailAsync(id, token), "image/png"));
app.MapGet("/v1/assets/{id:guid}/text", (AssetDerivatives derived, Guid id) => derived.Read(id));
app.MapPost("/v1/assets/{id:guid}/extract", (AssetDerivatives derived, Guid id) => Results.Accepted($"/v1/assets/{id:D}/text", derived.Start(id)));
app.MapGet("/v1/assets/{id:guid}/cleanup", (ILibraryStore library, Guid id) => library.PreviewAssetCleanup(id));
app.MapPost("/v1/assets/{id:guid}/cleanup", (ILibraryStore library, Guid id, AssetCleanupRequest request) => library.CleanupAsset(id, request));
app.MapGet("/v1/assets/{id:guid}", (AssetStore assets, Guid id) =>
{
    var item = assets.Open(id);
    return Results.File(item.Path, item.Metadata.ContentType,
        item.Metadata.InlineImage ? null : item.Metadata.OriginalFilename, enableRangeProcessing: true);
});
app.MapPost("/v1/notes", (HttpContext context, ILibraryStore library, NotificationStore notifications, CreateNoteRequest request) =>
{
    var note = library.CreateNote(request);
    Notify(app, () => notifications.NotesAdded(Actor(context), "created", [note]));
    return Results.Created($"/v1/notes/{note.Id:D}", note);
});
app.MapPost("/v1/captures", (HttpContext context, ILibraryStore library, NotificationStore notifications, CaptureNoteRequest request) =>
{
    var note = library.Capture(request);
    Notify(app, () => notifications.NotesAdded(Actor(context), "captured", [note]));
    return Results.Created($"/v1/notes/{note.Id:D}", note);
});
IResult UpdateNoteResult(HttpContext context, ILibraryStore library, Guid id, UpdateNoteRequest request)
{
    var expected = context.Request.Headers.IfMatch.ToString();
    if (string.IsNullOrWhiteSpace(expected)) return Results.Problem("If-Match is required.", statusCode: 428);
    return Results.Ok(library.Update(id, request with { Revision = expected }));
}
app.MapPut("/v1/notes/{id:guid}", UpdateNoteResult);
app.MapPost("/v1/folders", (ILibraryStore library, CreateFolderRequest request) => Results.Created("/v1/library?path=" + Uri.EscapeDataString(request.ParentPath), library.CreateFolder(request)));
app.MapGet("/v1/library/item", (ILibraryStore library, string path) => library.Details(path));
app.MapPost("/v1/library/rename", (ILibraryStore library, RenameItemRequest request) => library.Rename(request));
app.MapPost("/v1/library/move", (ILibraryStore library, TransferItemRequest request) => library.Move(request));
app.MapPost("/v1/library/copy", (HttpContext context, ILibraryStore library, NotificationStore notifications, TransferItemRequest request) =>
{
    var result = library.Copy(request);
    Notify(app, () => notifications.NotesAdded(Actor(context), "copied", library.NotesAt(result.Path)));
    return result;
});
app.MapPost("/v1/library/bulk/preview", (ILibraryStore library, BulkOperationRequest request) => library.PreviewBulk(request));
app.MapPost("/v1/library/bulk/apply", (HttpContext context, ILibraryStore library, NotificationStore notifications, BulkApplyRequest request) =>
{
    var result = library.ApplyBulk(request);
    Notify(app, () =>
    {
        var kind = library.BulkOperationKind(request.OperationId);
        if (result.State != "completed" || kind is not ("copy" or "duplicate")) return;
        var created = result.Items.Where(item => item.DestinationPath is not null).SelectMany(item => library.NotesAt(item.DestinationPath!));
        notifications.NotesAdded(Actor(context), kind == "copy" ? "copied" : "duplicated", created, "bulk:" + request.OperationId.ToString("D"));
    });
    return result;
});
app.MapPost("/v1/offline/replay", (ILibraryStore library, ReplayNoteRequest request) => library.Replay(request));
app.MapPost("/v1/sync/merge-preview", async (ILibraryStore library, GitSyncService git, CancellationToken token) => await git.PreviewSafeMergeAsync(library, token));
app.MapPost("/v1/sync/merge/{id:guid}", async (ILibraryStore library, GitSyncService git, Guid id, CancellationToken token) => await git.ApplySafeMergeAsync(library, id, token));
app.MapGet("/v1/history/deleted", async (ILibraryStore library, GitSyncService git, CancellationToken token) => await git.RecoverableAsync(library, token));
app.MapGet("/v1/notes/{id:guid}/graph", (LinkIndex links, Guid id, int? depth, int? limit, string? folder, string? type) => links.Graph(id, depth ?? 1, limit ?? 40, folder, type));
app.MapGet("/v1/notes/{id:guid}/related", (LinkIndex links, Guid id) => links.Related(id));
app.MapGet("/v1/rediscovery/{view}", (LinkIndex links, string view, DateOnly today, int? page) => links.Rediscover(view, today, page ?? 0));
app.MapPost("/v1/notes/{id:guid}/restore", async (HttpContext context, ILibraryStore library, GitSyncService git, NotificationStore notifications, Guid id, RestoreNoteRequest request, CancellationToken token) =>
{
    var restored = await git.RestoreAsync(library, id, request, token);
    if (restored.Id != id) Notify(app, () => notifications.NotesAdded(Actor(context), "restored", [restored]));
    return restored;
});
app.MapGet("/v1/library/bulk/{id:guid}", (ILibraryStore library, Guid id) => library.BulkStatus(id));
app.MapPost("/v1/workflows/daily", (ILibraryStore library, DailyNoteRequest request) => library.Daily(request));
app.MapPost("/v1/notes/{id:guid}/answer", (ILibraryStore library, Guid id, AnswerQuestionRequest request) => library.AnswerQuestion(id, request));
app.MapGet("/v1/notes/{id:guid}/append-preview", (ILibraryStore library, Guid id, Guid captureId) => library.PreviewCaptureAppend(id, captureId));
app.MapPost("/v1/notes/{id:guid}/append-capture", (ILibraryStore library, Guid id, AppendCaptureRequest request) => library.AppendCapture(id, request));
app.MapGet("/v1/comments", (NoteCommentStore comments, string? status, bool? awaitingReply, int? page) => comments.Inbox(status, awaitingReply ?? false, page ?? 0));
app.MapGet("/v1/notes/{id:guid}/comments", (NoteCommentStore comments, Guid id) => comments.Read(id));
app.MapPost("/v1/notes/{id:guid}/comments", (HttpContext context, NoteCommentStore comments, NotificationStore notifications, Guid id, CreateCommentThreadRequest request) =>
{
    var thread = comments.Create(id, request);
    Notify(app, () => notifications.CommentAdded(Actor(context), comments.Read(id), thread, thread.Comments[^1]));
    return Results.Created($"/v1/notes/{id:D}/comments", thread);
});
app.MapPost("/v1/notes/{id:guid}/comments/{threadId:guid}/replies", (HttpContext context, NoteCommentStore comments, NotificationStore notifications, Guid id, Guid threadId, ReplyToCommentRequest request) =>
{
    var thread = comments.Reply(id, threadId, request);
    Notify(app, () => notifications.CommentAdded(Actor(context), comments.Read(id), thread, thread.Comments[^1]));
    return thread;
});
app.MapPost("/v1/notes/{id:guid}/comments/{threadId:guid}/visibility", (NoteCommentStore comments, Guid id, Guid threadId, CommentThreadVisibilityRequest request) => comments.SetHidden(id, threadId, request));
app.MapGet("/v1/notifications", (HttpContext context, NotificationStore notifications, bool? includeOwn, string? kind, int? page) =>
    notifications.List(Device(context)?.Id, includeOwn ?? false, kind, page ?? 0));
app.MapGet("/v1/notifications/summary", (HttpContext context, NotificationStore notifications) => notifications.Summary(Device(context)?.Id));
app.MapPost("/v1/notifications/read", (HttpContext context, NotificationStore notifications, MarkNotificationsReadRequest request) =>
    notifications.MarkRead(Device(context)?.Id, request));
app.MapPost("/v1/notes/{id:guid}/comments/{threadId:guid}/status", (NoteCommentStore comments, Guid id, Guid threadId, CommentThreadStatusRequest request) => comments.SetStatus(id, threadId, request));
app.MapPost("/v1/notes/{id:guid}/comments/{threadId:guid}/comments/{commentId:guid}/delete", (NoteCommentStore comments, Guid id, Guid threadId, Guid commentId) =>
{
    comments.DeleteComment(id, threadId, commentId); return Results.NoContent();
});
app.MapPost("/v1/library/delete", (ILibraryStore library, DeleteItemRequest request) => library.Delete(request));
app.MapPost("/v1/library/refresh", (ILibraryStore library) => { library.Refresh(); return Results.NoContent(); });
app.MapGet("/v1/search", (ILibraryStore library, string? q, int? page, int? pageSize) => library.Search(q ?? "", page ?? 0, pageSize ?? 20));
app.MapGet("/v1/views/{view}", (ILibraryStore library, string view, int? page, int? pageSize) => library.SmartView(view, page ?? 0, pageSize ?? 20));
app.MapPost("/v1/search/rebuild", (ILibraryStore library, SearchIndex search) => Results.Ok(new { indexed = search.Rebuild(library.AllNotes()) }));
app.MapPost("/v1/git/flush", async (GitSyncService git, ILibraryStore library, CancellationToken cancellationToken) =>
{
    await git.FlushAsync(library, cancellationToken); return Results.Ok(git.Status);
});
app.MapPost("/v1/sync", async (GitSyncService git, ILibraryStore library, CancellationToken cancellationToken) =>
    Results.Ok((await git.SynchronizeAsync(library, cancellationToken)).Status));
app.MapGet("/v1/notes/{id:guid}/history", async (Guid id, ILibraryStore library, GitSyncService git, CancellationToken cancellationToken) =>
{
    await git.FlushAsync(library, cancellationToken);
    return Results.Ok(await git.HistoryAsync(id, library.Read(id).Path, cancellationToken));
});
app.MapGet("/v1/notes/{id:guid}/history/{commit}", async (Guid id, string commit, GitSyncService git, CancellationToken cancellationToken) =>
    Results.Ok(await git.HistoricalNoteAsync(id, commit, cancellationToken)));
app.Run();

static DeviceSummary? Device(HttpContext context) => context.Items[DeviceItem] as DeviceSummary;

/// <summary>
/// The requesting device, named by an optional <c>X-Slate-Actor</c> header (for example an MCP agent's name) or by the
/// device label.
/// </summary>
static NotificationActor Actor(HttpContext context)
{
    var device = Device(context);
    var named = context.Request.Headers["X-Slate-Actor"].ToString().Trim();
    if (named.Length is > 0 and <= 60 && !named.Any(char.IsControl)) return new(NotificationActor.Agent, named, device?.Id);
    return new(NotificationActor.Device, device?.Label ?? "Another device", device?.Id);
}

/// <summary>Notifications are a convenience and never change whether a canonical write succeeded.</summary>
static void Notify(WebApplication app, Action action)
{
    try { action(); }
    catch (Exception exception) { app.Logger.LogWarning(exception, "Recording a notification failed"); }
}

public partial class Program
{
    private const string DeviceItem = "slate.device";
}
