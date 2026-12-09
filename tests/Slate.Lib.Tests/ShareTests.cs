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
}
