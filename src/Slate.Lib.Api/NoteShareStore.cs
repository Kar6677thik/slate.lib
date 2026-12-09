using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Slate.Lib.Api;

/// <summary>An active read-only link to one note, as the owner sees it. Never carries the token.</summary>
public sealed record NoteShare(Guid Id, Guid NoteId, string? Label, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt, int Opens, DateTimeOffset? LastOpenedAt);

/// <summary>A link just made: the only time its address (and so its token) is ever returned.</summary>
public sealed record CreatedNoteShare(NoteShare Share, string Url);

/// <summary>Make a link that stops working after 1, 7 or 30 days, or never (leave <see cref="ExpiresInDays"/> out).</summary>
public sealed record CreateNoteShareRequest(int? ExpiresInDays, string? Label);

/// <summary>Every active link in the library, with the title of the note it opens, for the owner's Shared view.</summary>
public sealed record NoteShareListing(NoteShare Share, string Title, string Path);

/// <summary>
/// Read-only share links to single notes. A token is 32 random bytes (base64url) shown once, when the link is made; only its
/// SHA-256 is stored, so this file never holds anything that opens a note. A lost link is revoked and made again, never
/// recovered. Links are server state, not library content: they live beside the device file, outside the Git-synced
/// library, so a link made on this server never travels to another clone.
/// </summary>
public sealed class NoteShareStore(string file, Func<DateTimeOffset>? now = null)
{
    public const int TokenLength = 43;
    public const int MaxActivePerNote = 20;
    public const int MaxActive = 500;
    public const int MaxLabelLength = 80;
    private static readonly int[] AllowedDays = [1, 7, 30];
    private static readonly TimeSpan KeepClosed = TimeSpan.FromDays(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string file = Path.GetFullPath(file);
    private readonly Func<DateTimeOffset> now = now ?? (() => DateTimeOffset.UtcNow);
    private readonly Lock gate = new();

    private sealed record Stored(Guid Id, Guid NoteId, string? Label, string TokenHash, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt,
        DateTimeOffset? RevokedAt, int Opens, DateTimeOffset? LastOpenedAt);
    private sealed record Document(int SchemaVersion, IReadOnlyList<Stored> Shares);

    public (NoteShare Share, string Token) Create(Guid noteId, CreateNoteShareRequest request)
    {
        if (request.ExpiresInDays is { } days && !AllowedDays.Contains(days))
            throw new ArgumentException("A link expires after 1, 7 or 30 days, or never.");
        var label = string.IsNullOrWhiteSpace(request.Label) ? null : request.Label.Trim();
        if (label is { Length: > MaxLabelLength } || label?.Any(char.IsControl) == true) throw new ArgumentException("A link label is up to 80 characters on one line.");
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        lock (gate)
        {
            var at = now();
            var document = Load();
            var active = document.Shares.Where(s => Works(s, at)).ToArray();
            if (active.Count(s => s.NoteId == noteId) >= MaxActivePerNote) throw new LibraryConflictException($"A note has at most {MaxActivePerNote} active links; revoke some first.");
            if (active.Length >= MaxActive) throw new LibraryConflictException($"The library has at most {MaxActive} active links; revoke some first.");
            var stored = new Stored(Guid.NewGuid(), noteId, label, Hash(token), at, request.ExpiresInDays is { } d ? at.AddDays(d) : null, null, 0, null);
            Write(document with { Shares = [.. Pruned(document.Shares, at), stored] });
            return (View(stored), token);
        }
    }

    /// <summary>The note's links that still work (not revoked, not expired), newest first.</summary>
    public IReadOnlyList<NoteShare> List(Guid noteId)
    {
        lock (gate)
        {
            var at = now();
            return [.. Load().Shares.Where(s => s.NoteId == noteId && Works(s, at)).OrderByDescending(s => s.CreatedAt).Select(View)];
        }
    }

    /// <summary>Every link that still works, newest first.</summary>
    public IReadOnlyList<NoteShare> ListAll()
    {
        lock (gate)
        {
            var at = now();
            return [.. Load().Shares.Where(s => Works(s, at)).OrderByDescending(s => s.CreatedAt).Select(View)];
        }
    }

    /// <summary>Stops a link at once. False when the note has no such active link.</summary>
    public bool Revoke(Guid noteId, Guid shareId)
    {
        lock (gate)
        {
            var at = now();
            var document = Load();
            if (!document.Shares.Any(s => s.Id == shareId && s.NoteId == noteId && Works(s, at))) return false;
            Write(document with { Shares = [.. Pruned(document.Shares, at).Select(s => s.Id == shareId ? s with { RevokedAt = at } : s)] });
            return true;
        }
    }

    /// <summary>
    /// The note a token opens, or null when the token is malformed, unknown, revoked or expired: all of them look the same
    /// from outside. Counting the open is optional, so the page and its pictures count one visit, not one per image.
    /// </summary>
    public NoteShare? Open(string token, bool count)
    {
        if (!IsWellFormed(token)) return null;
        var hash = Hash(token);
        lock (gate)
        {
            var at = now();
            var document = Load();
            var stored = document.Shares.FirstOrDefault(s => Works(s, at) &&
                CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(s.TokenHash), Encoding.ASCII.GetBytes(hash)));
            if (stored is null) return null;
            if (!count) return View(stored);
            var opened = stored with { Opens = stored.Opens == int.MaxValue ? int.MaxValue : stored.Opens + 1, LastOpenedAt = at };
            Write(document with { Shares = [.. document.Shares.Select(s => s.Id == stored.Id ? opened : s)] });
            return View(opened);
        }
    }

    /// <summary>A token is exactly 43 base64url characters; anything else never reaches the file.</summary>
    public static bool IsWellFormed(string? token) =>
        token is { Length: TokenLength } && token.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');

    private static bool Works(Stored share, DateTimeOffset at) => share.RevokedAt is null && (share.ExpiresAt is null || share.ExpiresAt > at);

    /// <summary>Closed links are kept a month (so a revoked link's history is not lost at once), then dropped.</summary>
    private static IEnumerable<Stored> Pruned(IEnumerable<Stored> shares, DateTimeOffset at) =>
        shares.Where(s => Works(s, at) || (s.RevokedAt ?? s.ExpiresAt ?? at) > at - KeepClosed);

    private static NoteShare View(Stored s) => new(s.Id, s.NoteId, s.Label, s.CreatedAt, s.ExpiresAt, s.Opens, s.LastOpenedAt);

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token))).ToLowerInvariant();

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private Document Load()
    {
        if (!File.Exists(file)) return new(1, []);
        var document = JsonSerializer.Deserialize<Document>(File.ReadAllText(file), Json);
        if (document is not { SchemaVersion: 1, Shares: not null }) throw new InvalidDataException("The share link file has an unsupported schema.");
        return document;
    }

    private void Write(Document document)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(document, Json));
        File.Move(temporary, file, overwrite: true);
    }
}
