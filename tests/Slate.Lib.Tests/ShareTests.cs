using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Slate.Lib.Api;
using Slate.Lib.Core;
using Xunit;

namespace Slate.Lib.Tests;

public sealed class NoteShareStoreTests
{
    // The share record as the build before folder links read it: a note id that is never null.
    private sealed record V1Stored(Guid Id, Guid NoteId, string? Label, string TokenHash, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt,
        DateTimeOffset? RevokedAt, int Opens, DateTimeOffset? LastOpenedAt);
    private sealed record V1Document(int SchemaVersion, IReadOnlyList<V1Stored> Shares);

    [Fact]
    public void AFolderLinkThatCouldNotBeClosedOnDiskStaysClosed()
    {
        using var fixture = new TestLibrary();
        var file = Path.Combine(fixture.DerivedRoot, "shares.json");
        var store = new NoteShareStore(file);
        var (_, token) = store.CreateForFolder("Science", new("Science", false, null, null));

        // The share file can't be written while the folder disappears (a directory sits where its temporary file goes).
        Directory.CreateDirectory(file + ".tmp");
        var failure = Assert.ThrowsAny<Exception>(() => store.CloseFolders(null, _ => false));
        Assert.True(failure is IOException or UnauthorizedAccessException, failure.GetType().Name);
        Assert.Null(store.Open(token, count: false));
        Assert.Empty(store.ListFolder("Science"));

        // While the closure isn't written down, the next sweep (as before any folder move) refuses rather than reporting nothing to do.
        Assert.ThrowsAny<Exception>(() => store.CloseFolders("Elsewhere", _ => true));

        // A restart before anything is written (the folder back at its old path by then) still finds the link closed.
        var restarted = new NoteShareStore(file);
        Assert.ThrowsAny<Exception>(() => restarted.CloseFolders(null, _ => true)); // Still can't write it down, so still refusing.
        Assert.Null(restarted.Open(token, count: false));

        // Once writes work again, the closure is written into the share file itself.
        Directory.Delete(file + ".tmp");
        restarted.Create(fixture.NoteId, new(null, null));
        Assert.False(File.Exists(file + ".closing"));
        Assert.Null(new NoteShareStore(file).Open(token, count: false));
    }

    [Fact]
    public void TheOlderBuildStillReadsTheFileWithFolderLinksInIt()
    {
        using var fixture = new TestLibrary();
        var file = Path.Combine(fixture.DerivedRoot, "shares.json");
        var store = new NoteShareStore(file);
        var (note, _) = store.Create(fixture.NoteId, new(null, null));
        var (folder, _) = store.CreateForFolder("Science", new("Science", false, null, null));

        var old = JsonSerializer.Deserialize<V1Document>(File.ReadAllText(file), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(fixture.NoteId, old.Shares.Single(s => s.Id == note.Id).NoteId);
        Assert.Equal(Guid.Empty, old.Shares.Single(s => s.Id == folder.Id).NoteId); // Opens nothing there.
        Assert.Null(Assert.Single(store.ListFolder("Science")).NoteId);
    }

    [Fact]
    public void KeepsOnlyTheTokensHashAndOpensUntilRevoked()
    {
        using var fixture = new TestLibrary();
        var file = Path.Combine(fixture.DerivedRoot, "shares.json");
        var store = new NoteShareStore(file);
        var (share, token) = store.Create(fixture.NoteId, new(null, "For Asha"));

        Assert.True(NoteShareStore.IsWellFormed(token));
        Assert.DoesNotContain(token, File.ReadAllText(file));
        Assert.Equal("For Asha", Assert.Single(store.List(fixture.NoteId)).Label);
        Assert.Equal(1, store.Open(token, count: true)!.Opens);
        Assert.Equal(1, store.Open(token, count: false)!.Opens);
        Assert.Null(store.Open(token[..^1] + (token[^1] == 'A' ? 'B' : 'A'), count: false));
        Assert.Null(store.Open("short", count: false));

        Assert.False(store.Revoke(Guid.NewGuid(), share.Id));
        Assert.True(store.Revoke(fixture.NoteId, share.Id));
        Assert.Null(store.Open(token, count: false));
        Assert.Empty(store.List(fixture.NoteId));
        Assert.False(store.Revoke(fixture.NoteId, share.Id));
    }

    [Fact]
    public void ExpiresOnTimeAndRefusesOtherPeriodsAndTooManyLinks()
    {
        using var fixture = new TestLibrary();
        var now = DateTimeOffset.Parse("2026-12-09T10:00:00Z");
        var store = new NoteShareStore(Path.Combine(fixture.DerivedRoot, "shares.json"), () => now);
        var (_, token) = store.Create(fixture.NoteId, new(7, null));
        now = now.AddDays(7).AddSeconds(-1);
        Assert.NotNull(store.Open(token, count: false));
        now = now.AddSeconds(1);
        Assert.Null(store.Open(token, count: false));

        Assert.Throws<ArgumentException>(() => store.Create(fixture.NoteId, new(3, null)));
        Assert.Throws<ArgumentException>(() => store.Create(fixture.NoteId, new(null, new string('x', 81))));
        for (var i = 0; i < NoteShareStore.MaxActivePerNote; i++) store.Create(fixture.NoteId, new(null, null));
        Assert.Throws<LibraryConflictException>(() => store.Create(fixture.NoteId, new(null, null)));
    }

    [Fact]
    public void FolderLinksAreCountedAndRevokedOnTheirOwn()
    {
        using var fixture = new TestLibrary();
        var store = new NoteShareStore(Path.Combine(fixture.DerivedRoot, "shares.json"));
        var (folderShare, token) = store.CreateForFolder("Science", new("Science", true, 7, "Class"));
        store.Create(fixture.NoteId, new(null, null));

        Assert.Equal("Science", folderShare.Folder);
        Assert.True(folderShare.IncludeSubfolders);
        Assert.Null(folderShare.NoteId);
        Assert.Equal(folderShare.Id, Assert.Single(store.ListFolder("science")).Id); // Paths match without regard to case.
        Assert.Single(store.List(fixture.NoteId));
        Assert.Equal("Science", store.Open(token, count: false)!.Folder);

        for (var i = 1; i < NoteShareStore.MaxActivePerFolder; i++) store.CreateForFolder("Science", new("Science", false, null, null));
        Assert.Throws<LibraryConflictException>(() => store.CreateForFolder("Science", new("Science", false, null, null)));
        Assert.False(store.Revoke(fixture.NoteId, folderShare.Id)); // Not a link on that note.
        Assert.True(store.Revoke(folderShare.Id));
        Assert.Null(store.Open(token, count: false));
    }
}

public sealed class NoteShareApiTests
{
    private const int SharePort = 8081;
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNgYGD4DwABBAEAwS2OUAAAAABJRU5ErkJggg==");

    private sealed class Factory(TestLibrary fixture) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Library:RootPath", fixture.Root);
            builder.UseSetting("Authentication:DeviceFile", fixture.DeviceFile);
            builder.UseSetting("Data:DerivedPath", fixture.DerivedRoot);
            builder.UseSetting("Data:AssetsPath", Path.Combine(fixture.DerivedRoot, "assets"));
            builder.UseSetting("Git:StatePath", Path.Combine(fixture.DerivedRoot, "state"));
            builder.UseSetting("Git:SyncIntervalSeconds", "3600");
            builder.UseSetting("Sharing:Port", SharePort.ToString());
        }
    }

    /// <summary>A request as it arrives on the share listener, with no credentials.</summary>
    private static Task<HttpContext> OnShareListener(Factory factory, string path, string method = "GET", string? bearer = null) =>
        factory.Server.SendAsync(context =>
        {
            context.Connection.LocalPort = SharePort;
            context.Request.Method = method;
            context.Request.Path = path;
            if (bearer is not null) context.Request.Headers.Authorization = "Bearer " + bearer;
        });

    private static async Task<JsonElement> Json(HttpContext context) =>
        await JsonSerializer.DeserializeAsync<JsonElement>(context.Response.Body);

    [Fact]
    public async Task OwnerMakesListsAndRevokesAndAReaderSeesOnlyTheNote()
    {
        using var fixture = new TestLibrary();
        var device = new DeviceTokens(fixture.DeviceFile).Create("test");
        using var factory = new Factory(fixture);
        using var http = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync($"/v1/notes/{fixture.NoteId}/shares", new CreateNoteShareRequest(null, null))).StatusCode);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", device);

        var response = await http.PostAsJsonAsync($"/v1/notes/{fixture.NoteId}/shares", new CreateNoteShareRequest(30, "Reading group"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreatedNoteShare>())!;
        Assert.StartsWith("/s/", created.Url);
        var token = created.Url[3..];
        Assert.Equal("Reading group", Assert.Single((await http.GetFromJsonAsync<NoteShare[]>($"/v1/notes/{fixture.NoteId}/shares"))!).Label);
        Assert.Equal("A real note", Assert.Single((await http.GetFromJsonAsync<NoteShareListing[]>("/v1/shares"))!).Title);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync($"/v1/notes/{Guid.NewGuid()}/shares", new CreateNoteShareRequest(null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync($"/v1/notes/{fixture.NoteId}/shares", new CreateNoteShareRequest(2, null))).StatusCode);

        var read = await OnShareListener(factory, "/v1/shared/" + token);
        Assert.Equal(200, read.Response.StatusCode);
        Assert.Equal(NoteShareEndpoints.NoIndex, read.Response.Headers["X-Robots-Tag"].ToString());
        Assert.Equal("no-store", read.Response.Headers.CacheControl.ToString());
        var view = await Json(read);
        Assert.Equal("A real note", view.GetProperty("title").GetString());
        var markdown = view.GetProperty("markdown").GetString()!;
        Assert.StartsWith("# A real note", markdown);
        Assert.DoesNotContain("id:", markdown); // Front matter stays private.
        Assert.False(view.TryGetProperty("path", out _));
        Assert.Equal(1, (await http.GetFromJsonAsync<NoteShare[]>($"/v1/notes/{fixture.NoteId}/shares"))![0].Opens);

        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"/v1/notes/{fixture.NoteId}/shares/{created.Share.Id}")).StatusCode);
        Assert.Equal(404, (await OnShareListener(factory, "/v1/shared/" + token)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.DeleteAsync($"/v1/notes/{fixture.NoteId}/shares/{created.Share.Id}")).StatusCode);
    }

    [Fact]
    public async Task ListenersStayApart()
    {
        using var fixture = new TestLibrary();
        var device = new DeviceTokens(fixture.DeviceFile).Create("test");
        using var factory = new Factory(fixture);
        var (_, token) = factory.Services.GetRequiredService<NoteShareStore>().Create(fixture.NoteId, new(null, null));

        // The share listener serves nothing but share reads, even to a valid device token.
        Assert.Equal(404, (await OnShareListener(factory, "/v1/status", bearer: device)).Response.StatusCode);
        Assert.Equal(404, (await OnShareListener(factory, $"/v1/notes/{fixture.NoteId}", bearer: device)).Response.StatusCode);
        Assert.Equal(404, (await OnShareListener(factory, "/health/live")).Response.StatusCode);
        Assert.Equal(404, (await OnShareListener(factory, "/v1/shared/" + token, method: "POST")).Response.StatusCode);
        Assert.Equal(404, (await OnShareListener(factory, "/v1/shared/" + new string('A', 43))).Response.StatusCode);

        // And share routes never answer on the main listener, signed in or not.
        using var http = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/v1/shared/" + token)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", device);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/v1/shared/" + token)).StatusCode);
    }

    [Fact]
    public async Task ALinkServesOnlyTheAttachmentsItsNoteEmbeds()
    {
        using var fixture = new TestLibrary();
        using var factory = new Factory(fixture);
        var assets = factory.Services.GetRequiredService<AssetStore>();
        var embedded = await assets.UploadAsync(Guid.NewGuid(), "diagram.png", "image/png", new MemoryStream(Png), Png.Length, null, CancellationToken.None);
        var other = await assets.UploadAsync(Guid.NewGuid(), "private.png", "image/png", new MemoryStream(Png), Png.Length, null, CancellationToken.None);
        var sharedId = Guid.NewGuid();
        // The other asset's id appears only as text, in front matter and code examples: neither publishes it.
        fixture.Write("Science/Shared.md", $"---\nid: {sharedId}\ncover: asset://{other.Id}\n---\n# Shared\n\n{AssetReferences.ForNote("Science/Shared.md", embedded)}\n\n```\n![x](asset://{other.Id})\n```\n\n`asset://{other.Id}`\n");
        factory.Services.GetRequiredService<LibraryStore>().Refresh();
        var (_, token) = factory.Services.GetRequiredService<NoteShareStore>().Create(sharedId, new(null, null));

        var picture = await OnShareListener(factory, $"/v1/shared/{token}/assets/{embedded.Id}");
        Assert.Equal(200, picture.Response.StatusCode);
        Assert.Equal("image/png", picture.Response.ContentType);
        Assert.Equal(404, (await OnShareListener(factory, $"/v1/shared/{token}/assets/{other.Id}")).Response.StatusCode);
        Assert.Equal(200, (await OnShareListener(factory, $"/v1/shared/{token}/assets/{embedded.Id}", method: "HEAD")).Response.StatusCode);
        Assert.Equal(200, (await OnShareListener(factory, $"/v1/shared/{token}", method: "HEAD")).Response.StatusCode);
        // Pictures do not count as visits.
        Assert.Equal(0, factory.Services.GetRequiredService<NoteShareStore>().List(sharedId)[0].Opens);
    }

    [Fact]
    public async Task AFolderLinkOpensTheFoldersNotesAsTheyAreNow()
    {
        using var fixture = new TestLibrary();
        var device = new DeviceTokens(fixture.DeviceFile).Create("test");
        using var factory = new Factory(fixture);
        var library = factory.Services.GetRequiredService<LibraryStore>();
        var assets = factory.Services.GetRequiredService<AssetStore>();
        var picture = await assets.UploadAsync(Guid.NewGuid(), "diagram.png", "image/png", new MemoryStream(Png), Png.Length, null, CancellationToken.None);
        Guid top = Guid.NewGuid(), second = Guid.NewGuid(), outside = Guid.NewGuid();
        fixture.Write("Science/Top.md", $"---\nid: {top}\n---\n# Top\n\nSee [[Second]], [[A real note]] and [[Private]].\n\n{AssetReferences.ForNote("Science/Top.md", picture)}\n");
        fixture.Write("Science/Second.md", $"---\nid: {second}\n---\n# Second\n\nPlain.\n");
        fixture.Write("Other/Private.md", $"---\nid: {outside}\n---\n# Private\n\nNot shared.\n");
        library.Refresh();

        using var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", device);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync("/v1/folder-shares", new CreateFolderShareRequest("Nowhere", false, null, null))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/v1/folder-shares", new CreateFolderShareRequest("../Science", false, null, null))).StatusCode);
        var response = await http.PostAsJsonAsync("/v1/folder-shares", new CreateFolderShareRequest("Science", false, 30, "Study group"));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreatedNoteShare>())!;
        var token = created.Url[3..];
        Assert.Equal("Study group", Assert.Single((await http.GetFromJsonAsync<NoteShare[]>("/v1/folder-shares?folder=Science"))!).Label);
        var listing = Assert.Single((await http.GetFromJsonAsync<NoteShareListing[]>("/v1/shares"))!);
        Assert.Equal(("Science", "Science"), (listing.Title, listing.Path));

        // The folder page lists only the notes directly in the folder; the subfolder stays closed.
        var index = await Json(await OnShareListener(factory, "/v1/shared/" + token));
        Assert.Equal("folder", index.GetProperty("kind").GetString());
        Assert.Equal("Science", index.GetProperty("title").GetString());
        Assert.Equal(["Second", "Top"], index.GetProperty("notes").EnumerateArray().Select(n => n.GetProperty("title").GetString()!).Order().ToArray());
        Assert.Equal(404, (await OnShareListener(factory, $"/v1/shared/{token}/notes/{fixture.NoteId}")).Response.StatusCode);
        Assert.Equal(404, (await OnShareListener(factory, $"/v1/shared/{token}/notes/{outside}")).Response.StatusCode);

        // A note's links to the folder's other notes come with the ids the reader can open; links out of it don't.
        var read = await OnShareListener(factory, $"/v1/shared/{token}/notes/{top}");
        Assert.Equal(200, read.Response.StatusCode);
        Assert.Equal(NoteShareEndpoints.NoIndex, read.Response.Headers["X-Robots-Tag"].ToString());
        var view = await Json(read);
        Assert.DoesNotContain("id:", view.GetProperty("markdown").GetString());
        Assert.Equal("Science", view.GetProperty("folder").GetProperty("title").GetString());
        var link = Assert.Single(view.GetProperty("links").EnumerateArray());
        Assert.Equal(second, link.GetProperty("noteId").GetGuid());

        // Attachments load through the note that embeds them, never through the folder's own address.
        Assert.Equal(200, (await OnShareListener(factory, $"/v1/shared/{token}/notes/{top}/assets/{picture.Id}")).Response.StatusCode);
        Assert.Equal(404, (await OnShareListener(factory, $"/v1/shared/{token}/notes/{second}/assets/{picture.Id}")).Response.StatusCode);
        Assert.Equal(404, (await OnShareListener(factory, $"/v1/shared/{token}/assets/{picture.Id}")).Response.StatusCode);

        // Membership is read live: a note added later appears, a note moved out closes.
        Guid later = Guid.NewGuid();
        fixture.Write("Science/Later.md", $"---\nid: {later}\n---\n# Later\n");
        File.Move(Path.Combine(fixture.Root, "Science", "Second.md"), Path.Combine(fixture.Root, "Other", "Second.md"));
        library.Refresh();
        index = await Json(await OnShareListener(factory, "/v1/shared/" + token));
        Assert.Equal(["Later", "Top"], index.GetProperty("notes").EnumerateArray().Select(n => n.GetProperty("title").GetString()!).Order().ToArray());
        Assert.Equal(404, (await OnShareListener(factory, $"/v1/shared/{token}/notes/{second}")).Response.StatusCode);
        Assert.Equal(2, (await http.GetFromJsonAsync<NoteShare[]>("/v1/folder-shares?folder=Science"))![0].Opens);

        Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync($"/v1/shares/{created.Share.Id}")).StatusCode);
        Assert.Equal(404, (await OnShareListener(factory, "/v1/shared/" + token)).Response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.DeleteAsync($"/v1/shares/{created.Share.Id}")).StatusCode);
    }

    [Fact]
    public async Task AFolderLinkWithSubfoldersOpensThemToo()
    {
        using var fixture = new TestLibrary();
        using var factory = new Factory(fixture);
        var (_, token) = factory.Services.GetRequiredService<NoteShareStore>().CreateForFolder("Science", new("Science", true, null, null));

        var index = await Json(await OnShareListener(factory, "/v1/shared/" + token));
        var note = Assert.Single(index.GetProperty("notes").EnumerateArray());
        Assert.Equal(fixture.NoteId, note.GetProperty("id").GetGuid());
        Assert.Equal("Databases", note.GetProperty("folder").GetString()); // Relative to the shared folder only.
        Assert.Equal(200, (await OnShareListener(factory, $"/v1/shared/{token}/notes/{fixture.NoteId}")).Response.StatusCode);

        // Renaming the folder away closes the link rather than following it.
        Directory.Move(Path.Combine(fixture.Root, "Science"), Path.Combine(fixture.Root, "Physics"));
        factory.Services.GetRequiredService<LibraryStore>().Refresh();
        Assert.Equal(404, (await OnShareListener(factory, "/v1/shared/" + token)).Response.StatusCode);
        Assert.Equal(404, (await OnShareListener(factory, $"/v1/shared/{token}/notes/{fixture.NoteId}")).Response.StatusCode);

        // And for good: moving it back does not reopen the link.
        Directory.Move(Path.Combine(fixture.Root, "Physics"), Path.Combine(fixture.Root, "Science"));
        factory.Services.GetRequiredService<LibraryStore>().Refresh();
        Assert.Equal(404, (await OnShareListener(factory, "/v1/shared/" + token)).Response.StatusCode);
    }

    [Fact]
    public async Task AFolderLinkClosesForGoodWhenItsFolderIsRenamedMovedOrDeleted()
    {
        using var fixture = new TestLibrary();
        using var factory = new Factory(fixture);
        var library = factory.Services.GetRequiredService<LibraryStore>();
        var shares = factory.Services.GetRequiredService<NoteShareStore>();
        fixture.Write("Other/Kept.md", $"---\nid: {Guid.NewGuid()}\n---\n# Kept\n");
        fixture.Write("Drafts/Draft.md", $"---\nid: {Guid.NewGuid()}\n---\n# Draft\n");
        library.Refresh();
        var (_, science) = shares.CreateForFolder("Science", new("Science", true, null, null));
        var (_, databases) = shares.CreateForFolder("Science/Databases", new("Science/Databases", false, null, null));
        var (_, other) = shares.CreateForFolder("Other", new("Other", false, null, null));
        var (_, drafts) = shares.CreateForFolder("Drafts", new("Drafts", false, null, null));

        // A rename or move the library refuses changes nothing, links included.
        Assert.Throws<LibraryConflictException>(() => library.Rename(new("Science", "Other")));
        Directory.CreateDirectory(Path.Combine(fixture.Root, "Other", "Drafts"));
        Assert.Throws<LibraryConflictException>(() => library.Move(new("Drafts", "Other")));
        Directory.Delete(Path.Combine(fixture.Root, "Other", "Drafts"));
        Assert.Equal(4, shares.ListAll().Count);

        // Renaming a folder closes its links and the links to folders under it, so a new folder at the old path stays private.
        library.Rename(new("Science", "Physics"));
        library.CreateFolder(new("", "Science"));
        library.CreateFolder(new("Science", "Databases"));
        Guid secret = Guid.NewGuid();
        fixture.Write("Science/Databases/Private.md", $"---\nid: {secret}\n---\n# Private\n");
        library.Refresh();
        foreach (var token in new[] { science, databases })
        {
            Assert.Equal(404, (await OnShareListener(factory, "/v1/shared/" + token)).Response.StatusCode);
            Assert.Equal(404, (await OnShareListener(factory, $"/v1/shared/{token}/notes/{secret}")).Response.StatusCode);
        }
        Assert.Equal(200, (await OnShareListener(factory, "/v1/shared/" + other)).Response.StatusCode);

        // Moving and deleting do the same.
        library.Move(new("Other", "Physics"));
        library.CreateFolder(new("", "Other"));
        Assert.Equal(404, (await OnShareListener(factory, "/v1/shared/" + other)).Response.StatusCode);
        library.Delete(new("Drafts", true));
        library.CreateFolder(new("", "Drafts"));
        Assert.Equal(404, (await OnShareListener(factory, "/v1/shared/" + drafts)).Response.StatusCode);
        Assert.DoesNotContain(shares.ListAll(), share => share.Folder is not null);

        // If the links can't be closed, the folder stays where it is. (Kept on its own folder, after the checks above, so
        // those run against links that were still open.)
        library.CreateFolder(new("", "Kept"));
        Action<string?> broken = _ => throw new IOException("The share file can't be written.");
        library.FoldersChanged += broken;
        Assert.Throws<IOException>(() => library.Rename(new("Kept", "Moved")));
        Assert.Throws<IOException>(() => library.Move(new("Kept", "Physics")));
        Assert.Throws<IOException>(() => library.Delete(new("Kept", true)));
        library.FoldersChanged -= broken;
        Assert.True(library.FolderExists("Kept"));
        Assert.False(library.FolderExists("Moved") || library.FolderExists("Physics/Kept"));
    }

    [Fact]
    public void AFolderThatDiffersOnlyInCaseIsADifferentFolderWhereTheDiskSaysSo()
    {
        using var fixture = new TestLibrary();
        var share = new NoteShare(Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, null, 0, null, "Inbox");
        Assert.True(NoteShareEndpoints.InFolder(share, "Inbox/Note.md"));
        Assert.Equal(OperatingSystem.IsWindows(), NoteShareEndpoints.InFolder(share, "inbox/Note.md"));

        // A capture never makes an inbox beside an Inbox that differs only in case.
        Directory.CreateDirectory(Path.Combine(fixture.Root, "Inbox"));
        var library = new LibraryStore(new LibraryPaths(fixture.Root));
        if (OperatingSystem.IsWindows()) library.Capture(new(Guid.NewGuid(), "A thought")); // Same folder here.
        else Assert.Throws<LibraryConflictException>(() => library.Capture(new(Guid.NewGuid(), "A thought")));
    }
}
