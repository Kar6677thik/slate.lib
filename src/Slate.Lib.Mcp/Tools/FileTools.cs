using System.ComponentModel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using Slate.Lib.Core;
using Slate.Lib.Mcp.Clients;
using Slate.Lib.Mcp.Configuration;
using Slate.Lib.Mcp.Models;
using Slate.Lib.Mcp.Services;

namespace Slate.Lib.Mcp.Tools;

/// <summary>A file uploaded into the library and linked from a note.</summary>
public sealed record AttachedFile(Guid NoteId, string Path, string Title, string Revision, Guid AssetId, string Filename,
    string ContentType, long Bytes, bool Image, string Markdown);

[McpServerToolType]
[Authorize]
public sealed class FileTools(CanonicalSlateClient canonical, IntelligenceClient intelligence, ToolExecutor executor, IOptions<SlateMcpOptions> options)
{
    /// <summary>The most a file may hold here; base64 makes the request about a third larger.</summary>
    public const int MaxBytes = 8 * 1024 * 1024;
    private readonly SlateMcpOptions settings = options.Value;

    [McpServerTool(Name = "attach_file", Title = "Attach file", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [McpMeta("securitySchemes", JsonValue = SlateToolSecurity.Write)]
    [Authorize(Policy = "scope:slate.write")]
    [Description("Upload a file (base64, at most 8 MB) and add it to the end of a note: images show inline, other files as a download link. `caption` is optional Markdown put above it. Pass the note's current revision.")]
    public Task<McpResult<AttachedFile>> AttachFile(Guid noteId, string revision, string filename, string contentBase64, string? contentType = null, string? caption = null, CancellationToken token = default) =>
        executor.Run<AttachedFile>("attach_file", async libraryId =>
        {
            EnsureWrites();
            revision = ToolInputs.Text(revision, nameof(revision), 256);
            var note = await canonical.Read(noteId, token);
            if (!string.Equals(note.Revision, revision, StringComparison.Ordinal))
                throw new SlateUpstreamException(412, "stale_revision", "The note changed after it was read. Read it again before attaching to it.");
            var asset = await Upload(filename, contentBase64, contentType, token);
            var link = Link(note.Path, asset);
            var markdown = note.Markdown.TrimEnd() + "\n\n" + Caption(caption) + link + "\n";
            ValidateMarkdown(markdown);
            var updated = await canonical.Update(noteId, markdown, revision, token);
            await intelligence.Notify(new { kind = "upsert", noteId = updated.Id }, token);
            return Result(libraryId, "attach_file", updated, asset, link);
        }, token);

    [McpServerTool(Name = "create_file_note", Title = "Create image or file note", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false, UseStructuredContent = true)]
    [McpMeta("securitySchemes", JsonValue = SlateToolSecurity.Write)]
    [Authorize(Policy = "scope:slate.write")]
    [Description("Create a note that is an uploaded file (base64, at most 8 MB): type image when it's an image, otherwise type file. `description` is optional Markdown shown under it. Add more files with `attach_file`.")]
    public Task<McpResult<AttachedFile>> CreateFileNote(string folderPath, string name, string filename, string contentBase64, string? contentType = null, string? title = null, string? description = null, CancellationToken token = default) =>
        executor.Run<AttachedFile>("create_file_note", async libraryId =>
        {
            EnsureWrites();
            var folder = ToolInputs.Text(folderPath, nameof(folderPath), 1024, true).Trim().Trim('/');
            var noteName = ToolInputs.Text(name, nameof(name), 200).Trim();
            var heading = ToolInputs.Text(title ?? Path.GetFileNameWithoutExtension(filename.Trim()), nameof(title), 300).ReplaceLineEndings(" ");
            var text = description is null ? "" : "\n\n" + ToolInputs.Text(description, nameof(description), settings.MaximumMarkdownCharacters, true).Trim();
            var asset = await Upload(filename, contentBase64, contentType, token);
            var file = noteName.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? noteName : noteName + ".md";
            var link = Link(folder.Length == 0 ? file : folder + "/" + file, asset);
            var markdown = $"---\ntype: {(asset.InlineImage ? "image" : "file")}\n---\n# {heading}\n\n{link}{text}\n";
            ValidateMarkdown(markdown);
            var note = await canonical.Create(new(folder, noteName, heading, InitialMarkdown: markdown), token);
            await intelligence.Notify(new { kind = "upsert", noteId = note.Id }, token);
            return Result(libraryId, "create_file_note", note, asset, link);
        }, token);

    private async Task<AssetMetadata> Upload(string filename, string contentBase64, string? contentType, CancellationToken token)
    {
        filename = ToolInputs.Text(filename, nameof(filename), 255).Trim();
        if (filename.Length == 0 || filename.IndexOfAny(['/', '\\']) >= 0) throw new ArgumentException("`filename` must be a file name like report.pdf, without folders.");
        // Room for line breaks too: the exact size is checked once decoded.
        if (contentBase64.Length > (MaxBytes + 2) / 3 * 4 * 11 / 10 + 16) throw new ArgumentException("The file is larger than 8 MB.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(contentBase64.Trim()); }
        catch (FormatException) { throw new ArgumentException("`contentBase64` isn't valid base64."); }
        if (bytes.Length == 0) throw new ArgumentException("The file is empty.");
        if (bytes.Length > MaxBytes) throw new ArgumentException("The file is larger than 8 MB.");
        if (contentType is not null) contentType = ToolInputs.Text(contentType, nameof(contentType), 200);
        return await canonical.Upload(filename, contentType, bytes, token);
    }

    /// <summary>The Markdown that shows an asset from a note at <paramref name="notePath"/>: assets live in the library's .assets folder.</summary>
    internal static string Link(string notePath, AssetMetadata asset)
    {
        var depth = notePath.Trim('/').Split('/').Length - 1;
        var target = string.Concat(Enumerable.Repeat("../", depth)) + ".assets/" + asset.Id.ToString("D") + asset.Extension;
        var label = new string(asset.OriginalFilename.Where(ch => ch is not ('[' or ']' or '\\' or '\r' or '\n')).ToArray());
        return $"{(asset.InlineImage ? "!" : "")}[{label}]({target})";
    }

    private string Caption(string? caption) =>
        caption is null ? "" : ToolInputs.Text(caption, nameof(caption), 4000, true).Trim() is { Length: > 0 } text ? text + "\n\n" : "";

    private static McpResult<AttachedFile> Result(Guid libraryId, string operation, LibraryNote note, AssetMetadata asset, string link) =>
        McpResult<AttachedFile>.Ok(libraryId, operation,
            new(note.Id, note.Path, note.Title, note.Revision, asset.Id, asset.OriginalFilename, asset.ContentType, asset.ByteSize, asset.InlineImage, link),
            references: [new(note.Id, note.Path, note.Title, note.Revision)]);

    private void EnsureWrites() { if (!settings.EnableWrites) throw new ArgumentException("Writes are disabled on this MCP server."); }
    private void ValidateMarkdown(string markdown) { if (markdown.Length > settings.MaximumMarkdownCharacters) throw new ArgumentException($"Markdown exceeds {settings.MaximumMarkdownCharacters} characters."); }
}
