using System.Text.Json;
using Npgsql;
using Slate.Lib.Core;

namespace Slate.Lib.Api.Database;

/// <summary>
/// Share links kept in the database (step 10 of docs/STORAGE.md), one row each, written through to the share link file
/// after every change so switching back loses nothing. A failed write to the file doesn't undo the change; it's counted,
/// and the export check rewrites the file. What a change does is decided by <see cref="NoteShareStore"/> either way.
/// </summary>
public sealed class DatabaseShareFile(NpgsqlDataSource source, ShareFile file) : IShareFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private long exportFailures;

    public long ExportFailures => Interlocked.Read(ref exportFailures);

    public ShareDocument? Read()
    {
        using var command = source.CreateCommand("""
            select id, item_id, label, token_hash, created_at, expires_at, revoked_at, opens, last_opened_at, folder, include_subfolders
            from shares order by created_at, id
            """);
        using var reader = command.ExecuteReader();
        var shares = new List<StoredShare>();
        while (reader.Read())
            shares.Add(new(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3),
                Time(reader, 4)!.Value, Time(reader, 5), Time(reader, 6), reader.GetInt32(7), Time(reader, 8), reader.IsDBNull(9) ? null : reader.GetString(9), reader.GetBoolean(10)));
        return new(1, shares);
    }

    public void Write(ShareDocument document)
    {
        Replace(document);
        try { file.Write(document); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Interlocked.Increment(ref exportFailures); }
    }

    /// <summary>
    /// Makes the rows hold exactly the document's links, in one transaction. A link closed in the database stays closed,
    /// even if the document was read before a folder change closed it: links never reopen.
    /// </summary>
    public void Replace(ShareDocument document)
    {
        var shares = document.Shares;
        using var connection = source.OpenConnection();
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, "delete from shares where not (id = any(@ids))", ("ids", shares.Select(s => s.Id).ToArray()));
        Execute(connection, transaction, """
            insert into shares (id, item_id, label, token_hash, created_at, expires_at, revoked_at, opens, last_opened_at, folder, include_subfolders)
            select * from unnest(@ids::uuid[], @items::uuid[], @labels::text[], @hashes::text[], @created::timestamptz[], @expires::timestamptz[],
                @revoked::timestamptz[], @opens::int[], @opened::timestamptz[], @folders::text[], @subfolders::boolean[])
            on conflict (id) do update set item_id = excluded.item_id, label = excluded.label, token_hash = excluded.token_hash,
                created_at = excluded.created_at, expires_at = excluded.expires_at, revoked_at = coalesce(shares.revoked_at, excluded.revoked_at), opens = excluded.opens,
                last_opened_at = excluded.last_opened_at, folder = excluded.folder, include_subfolders = excluded.include_subfolders
            where (shares.revoked_at, shares.opens, shares.last_opened_at, shares.label, shares.expires_at) is distinct from
                (excluded.revoked_at, excluded.opens, excluded.last_opened_at, excluded.label, excluded.expires_at)
            """,
            ("ids", shares.Select(s => s.Id).ToArray()), ("items", shares.Select(s => s.NoteId).ToArray()),
            ("labels", shares.Select(s => s.Label).ToArray()), ("hashes", shares.Select(s => s.TokenHash).ToArray()),
            ("created", shares.Select(s => (DateTimeOffset?)s.CreatedAt.ToUniversalTime()).ToArray()), ("expires", shares.Select(s => s.ExpiresAt?.ToUniversalTime()).ToArray()),
            ("revoked", shares.Select(s => s.RevokedAt?.ToUniversalTime()).ToArray()), ("opens", shares.Select(s => s.Opens).ToArray()),
            ("opened", shares.Select(s => s.LastOpenedAt?.ToUniversalTime()).ToArray()), ("folders", shares.Select(s => s.Folder).ToArray()),
            ("subfolders", shares.Select(s => s.IncludeSubfolders).ToArray()));
        transaction.Commit();
    }

    /// <summary>Whether two copies of the links hold the same, in any order, with times to the microsecond.</summary>
    public static bool Same(ShareDocument? a, ShareDocument? b) => Canonical(a) == Canonical(b);

    private static string Canonical(ShareDocument? document) => JsonSerializer.Serialize((document?.Shares ?? []).OrderBy(s => s.Id).Select(s => s with
    {
        CreatedAt = NoteShareStore.Microseconds(s.CreatedAt),
        ExpiresAt = s.ExpiresAt is { } expires ? NoteShareStore.Microseconds(expires) : null,
        RevokedAt = s.RevokedAt is { } revoked ? NoteShareStore.Microseconds(revoked) : null,
        LastOpenedAt = s.LastOpenedAt is { } opened ? NoteShareStore.Microseconds(opened) : null,
    }), Json);

    /// <summary>Rewrites the share link file from the database when they differ. True if it rewrote it.</summary>
    public bool VerifyFile()
    {
        var stored = Read();
        ShareDocument? onDisk;
        try { onDisk = file.Read(); }
        catch (JsonException) { onDisk = null; }
        if (onDisk is not null && Same(onDisk, stored)) return false;
        file.Write(stored!);
        return true;
    }

    private static DateTimeOffset? Time(NpgsqlDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(column), DateTimeKind.Utc));

    internal static void Execute(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }
}

/// <summary>
/// The activity feed kept in the database (step 10 of docs/STORAGE.md), each notification's whole record in
/// <c>payload</c>, written through to the feed's file after every change.
/// </summary>
public sealed class DatabaseNotificationFile(NpgsqlDataSource source, NotificationFile file) : INotificationFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private long exportFailures;

    public long ExportFailures => Interlocked.Read(ref exportFailures);

    public IReadOnlyList<SlateNotification> Read()
    {
        using var command = source.CreateCommand("select payload::text from notifications order by updated_at desc, created_at desc, id");
        using var reader = command.ExecuteReader();
        var items = new List<SlateNotification>();
        while (reader.Read()) items.Add(JsonSerializer.Deserialize<SlateNotification>(reader.GetString(0), Json)!);
        return items;
    }

    public void Write(IReadOnlyList<SlateNotification> notifications)
    {
        Replace(notifications);
        try { file.Write(notifications); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Interlocked.Increment(ref exportFailures); }
    }

    /// <summary>Makes the rows hold exactly these notifications, in one transaction.</summary>
    public void Replace(IReadOnlyList<SlateNotification> items)
    {
        using var connection = source.OpenConnection();
        using var transaction = connection.BeginTransaction();
        DatabaseShareFile.Execute(connection, transaction, "delete from notifications where not (id = any(@ids))", ("ids", items.Select(n => n.Id).ToArray()));
        DatabaseShareFile.Execute(connection, transaction, """
            insert into notifications (id, kind, key, actor, payload, created_at, updated_at, read_at)
            select id, kind, key, actor::jsonb, payload::jsonb, created_at, updated_at, read_at
            from unnest(@ids::uuid[], @kinds::text[], @keys::text[], @actors::text[], @payloads::text[], @created::timestamptz[], @updated::timestamptz[], @read::timestamptz[])
                as t (id, kind, key, actor, payload, created_at, updated_at, read_at)
            on conflict (id) do update set kind = excluded.kind, key = excluded.key, actor = excluded.actor, payload = excluded.payload,
                created_at = excluded.created_at, updated_at = excluded.updated_at, read_at = excluded.read_at
            where notifications.payload is distinct from excluded.payload
            """,
            ("ids", items.Select(n => n.Id).ToArray()), ("kinds", items.Select(n => n.Kind).ToArray()), ("keys", items.Select(n => n.Key).ToArray()),
            ("actors", items.Select(n => JsonSerializer.Serialize(n.Actor, Json)).ToArray()), ("payloads", items.Select(n => JsonSerializer.Serialize(n, Json)).ToArray()),
            ("created", items.Select(n => n.CreatedAt.ToUniversalTime()).ToArray()), ("updated", items.Select(n => n.UpdatedAt.ToUniversalTime()).ToArray()),
            ("read", items.Select(n => n.ReadAt?.ToUniversalTime()).ToArray()));
        transaction.Commit();
    }

    /// <summary>Whether two copies of the feed hold the same notifications, in any order.</summary>
    public static bool Same(IReadOnlyList<SlateNotification> a, IReadOnlyList<SlateNotification> b) =>
        NotificationFile.Serialize([.. a.OrderBy(n => n.Id)]) == NotificationFile.Serialize([.. b.OrderBy(n => n.Id)]);

    /// <summary>Rewrites the feed's file from the database when they differ. True if it rewrote it.</summary>
    public bool VerifyFile()
    {
        var stored = Read();
        if (Same(file.Read(), stored)) return false;
        file.Write(stored);
        return true;
    }
}
