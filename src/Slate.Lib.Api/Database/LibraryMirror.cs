using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using Slate.Lib.Core;

namespace Slate.Lib.Api.Database;

/// <summary>What one mirror run changed in the database.</summary>
/// <c>Comments</c> counts the notes whose comments were copied again (step 8 of docs/STORAGE.md).
public sealed record MirrorRun(int Inserted, int Updated, int Deleted, int Folders, int Assets, int AssetLinks, int Comments = 0);

/// <summary>One way the database copy and the Markdown library disagree. <see cref="Kind"/> is missing, extra or different.</summary>
public sealed record MirrorDifference(string Kind, string What, string Where);

/// <summary>The result of reading the database copy back and comparing it with the library it was copied from.</summary>
/// <c>Reads</c> counts the reads compared through the database store (phase 3): each note by id and by path, and every
/// page of every folder, each against the file store's answer.
public sealed record MirrorComparison(DateTimeOffset CheckedAt, int Items, int Folders, int Listings, int Missing, int Extra, int Different,
    IReadOnlyList<MirrorDifference> Examples, int Reads = 0)
{
    public bool Matches => Missing == 0 && Extra == 0 && Different == 0;
}

/// <summary>
/// The mirror's condition. <see cref="State"/> is Off, Waiting (for the database), Syncing, InSync, Different or Failed.
/// </summary>
public sealed record MirrorStatus(string State, DateTimeOffset? SyncedAt, string? LibraryVersion, MirrorRun? LastRun, MirrorComparison? Comparison, string? Detail);

/// <summary>A database folder listing entry, the shape the cutover will serve.</summary>
public sealed record MirrorEntry(string Name, string Path, bool IsDirectory, Guid? Id, string? Title);

/// <summary>
/// Copies the Markdown library into the database (phase 2 of docs/STORAGE.md) and checks the copy. A note's
/// <c>body</c> is its exact Markdown source, front matter included, so the copy can be served byte for byte at cutover;
/// <c>front_matter</c> is a parsed copy of the fields Slate reads, for queries. The library stays the source of truth:
/// every run makes the database match it, and nothing reads from the database yet.
/// </summary>
public static class LibraryMirror
{
    // Distinct from the migration lock. Only one mirror run writes at a time, across every API process.
    internal const long LockKey = 0x534C_4154_4502;
    internal const int MaxExamples = 20;

    /// <summary>
    /// Makes the database match the library. With <paramref name="comments"/> (every comment file), each note's comments
    /// are made to match too; without, the comment tables are left as they are. Once the database serves the library this
    /// refuses to run, unless <paramref name="importing"/>: the files changed outside Slate (a Git pull or restore) and
    /// the database takes what they now hold, as the file store would have.
    /// </summary>
    public static async Task<MirrorRun> SyncAsync(NpgsqlDataSource source, LibrarySnapshot snapshot, IReadOnlyList<AssetMetadata> assets, CancellationToken cancellationToken = default,
        IReadOnlyList<NoteCommentFile>? comments = null, bool importing = false)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await Execute(connection, transaction, "select pg_advisory_xact_lock(@key)", cancellationToken, ("key", LockKey));
        // The database belongs to one library. If it already holds another, stop before changing anything: copying this
        // library over it would delete that library's notes and history.
        await using (var command = new NpgsqlCommand("select id from library where id <> @id limit 1", connection, transaction))
        {
            command.Parameters.AddWithValue("id", snapshot.LibraryId);
            if (await command.ExecuteScalarAsync(cancellationToken) is Guid other)
                throw new MirrorRefusedException($"The database holds a different library ({other:D}), not this one ({snapshot.LibraryId:D}). Point Slate at an empty database or at this library's own; nothing was copied.");
        }
        // The library tells names apart the way .NET does when ignoring case; the database's unique indexes use its own
        // lower(), which can treat two of those names as one (the theta symbol ϴ and θ, say). Such a pair would fail the copy
        // partway on every run with a bare constraint error, so it's found first and named.
        await using (var command = new NpgsqlCommand("""
            select string_agg(p, ' and ' order by p) from unnest(@notes) p group by lower(p) having count(*) > 1
            union all
            select string_agg(p, ' and ' order by p) from unnest(@folders) p group by lower(p) having count(*) > 1
            limit 3
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("notes", snapshot.Notes.Where(n => !HasNul(n)).Select(n => n.Path).ToArray());
            command.Parameters.AddWithValue("folders", snapshot.Folders.ToArray());
            var clashes = new List<string>();
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                while (await reader.ReadAsync(cancellationToken)) clashes.Add(reader.GetString(0));
            if (clashes.Count > 0)
                throw new MirrorRefusedException($"The database counts these names as the same, though the library doesn't: {string.Join("; ", clashes)}. Rename one of each; nothing was copied.");
        }
        await Execute(connection, transaction, "insert into library (id, schema_version) values (@id, 1) on conflict (id) do nothing", cancellationToken, ("id", snapshot.LibraryId));
        // After the cutover the database is the source, and copying the files over it would undo every write since.
        await using (var command = new NpgsqlCommand("select store from library where id = @id", connection, transaction))
        {
            command.Parameters.AddWithValue("id", snapshot.LibraryId);
            if (await command.ExecuteScalarAsync(cancellationToken) is "database" && !importing)
                throw new MirrorRefusedException("The database serves the library now, so the copy from the files is off; nothing was copied.");
        }
        // Taking in outside changes while the database serves has to take all of them: leaving a note out would make it
        // vanish from what's served, with nothing left waiting to bring it back.
        if (importing)
        {
            var unstorable = snapshot.Notes.Where(HasNul).Select(note => note.Path)
                .Concat((comments ?? []).Where(HasNul).Select(file => NoteCommentStore.RelativeDirectory + "/" + file.NoteId.ToString("D") + ".json")).Take(3).ToList();
            if (unstorable.Count > 0)
                throw new MirrorRefusedException($"These files hold a NUL character, which the database can't store: {string.Join(", ", unstorable)}. Remove it; nothing was taken in.");
        }

        var stored = new Dictionary<Guid, (string Path, string Title, string Hash)>();
        await using (var command = new NpgsqlCommand("select id, path, title, encode(sha256(convert_to(body, 'UTF8')), 'hex') from items where kind = 'note'", connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) stored[reader.GetGuid(0)] = (reader.GetString(1), reader.GetString(2), reader.GetString(3));

        // A note with a NUL character can't be stored (Postgres text has no NUL). It's left out of the copy entirely (an
        // older copy of it is removed too, so it can't hold a path another note needs), and the check reports it, rather
        // than stopping the whole copy. Slate refuses such notes when saving; only an outside edit makes one.
        var ids = snapshot.Notes.Where(n => !HasNul(n)).Select(n => n.Id).ToArray();
        var deleted = await Execute(connection, transaction, "delete from items where kind = 'note' and not (id = any(@ids))", cancellationToken, ("ids", ids));

        var changed = snapshot.Notes.Where(n => !HasNul(n) && (!stored.TryGetValue(n.Id, out var s) || s.Path != n.Path || s.Title != Clean(n.Title) || s.Hash != Hash(n.Source))).ToArray();
        // A note moving to a path another note is leaving (a swap, or a case-only rename) would trip the unique path index
        // mid-transaction, so movers step aside first.
        var moving = changed.Where(n => stored.TryGetValue(n.Id, out var s) && s.Path != n.Path).Select(n => n.Id).ToArray();
        if (moving.Length > 0)
            await Execute(connection, transaction, "update items set path = '.slate-moving/' || id::text where id = any(@ids)", cancellationToken, ("ids", moving));

        int inserted = 0, updated = 0;
        foreach (var note in changed)
        {
            var (frontMatter, created, modified) = Describe(note);
            long revision;
            bool isNew;
            // A note that comes back (recovered after a delete) keeps its earlier versions, so it carries on numbering
            // after them instead of starting at 1 again.
            await using (var command = new NpgsqlCommand("""
                insert into items (id, kind, path, title, body, front_matter, created_at, updated_at, revision)
                values (@id, 'note', @path, @title, @body, @front_matter::jsonb, @created, @updated,
                    coalesce((select max(revision) from item_versions where item_id = @id), 0) + 1)
                on conflict (id) do update set path = excluded.path, title = excluded.title, body = excluded.body,
                    front_matter = excluded.front_matter, revision = items.revision + 1, updated_at = now()
                returning revision, xmax = 0
                """, connection, transaction))
            {
                command.Parameters.AddWithValue("id", note.Id);
                command.Parameters.AddWithValue("path", note.Path);
                command.Parameters.AddWithValue("title", Clean(note.Title));
                command.Parameters.AddWithValue("body", note.Source);
                command.Parameters.AddWithValue("front_matter", frontMatter);
                command.Parameters.AddWithValue("created", created);
                command.Parameters.AddWithValue("updated", modified);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                (revision, isNew) = (reader.GetInt64(0), reader.GetBoolean(1));
            }
            if (isNew) inserted++; else updated++;
            await Execute(connection, transaction, """
                insert into item_versions (item_id, revision, path, title, body, front_matter, saved_by)
                values (@id, @revision, @path, @title, @body, @front_matter::jsonb, 'mirror')
                """, cancellationToken, ("id", note.Id), ("revision", revision), ("path", note.Path), ("title", Clean(note.Title)), ("body", note.Source), ("front_matter", frontMatter));
        }

        var folders = snapshot.Folders.ToArray();
        await Execute(connection, transaction, "delete from folders where not (path = any(@paths))", cancellationToken, ("paths", folders));
        await Execute(connection, transaction, "insert into folders (path) select unnest(@paths::text[]) on conflict do nothing", cancellationToken, ("paths", folders));

        await Execute(connection, transaction, """
            insert into assets (id, original_filename, content_type, byte_size, sha256, extension, inline_image, created_at)
            select * from unnest(@ids::uuid[], @names::text[], @types::text[], @sizes::bigint[], @hashes::text[], @extensions::text[], @inline::boolean[], @created::timestamptz[])
            on conflict (id) do update set original_filename = excluded.original_filename, content_type = excluded.content_type,
                byte_size = excluded.byte_size, sha256 = excluded.sha256, extension = excluded.extension, inline_image = excluded.inline_image
            """, cancellationToken,
            ("ids", assets.Select(a => a.Id).ToArray()), ("names", assets.Select(a => a.OriginalFilename).ToArray()),
            ("types", assets.Select(a => a.ContentType).ToArray()), ("sizes", assets.Select(a => a.ByteSize).ToArray()),
            ("hashes", assets.Select(a => a.Sha256).ToArray()), ("extensions", assets.Select(a => a.Extension).ToArray()),
            ("inline", assets.Select(a => a.InlineImage).ToArray()), ("created", assets.Select(a => a.CreatedAt.ToUniversalTime()).ToArray()));
        await Execute(connection, transaction, "delete from assets where not (id = any(@ids))", cancellationToken, ("ids", assets.Select(a => a.Id).ToArray()));

        var links = AssetLinks(snapshot, assets);
        var linkItems = links.Select(l => l.Item).ToArray();
        var linkAssets = links.Select(l => l.Asset).ToArray();
        await Execute(connection, transaction, """
            delete from item_assets ia where not exists (
                select 1 from unnest(@items::uuid[], @assets::uuid[]) as wanted (item_id, asset_id)
                where wanted.item_id = ia.item_id and wanted.asset_id = ia.asset_id)
            """, cancellationToken, ("items", linkItems), ("assets", linkAssets));
        await Execute(connection, transaction, "insert into item_assets (item_id, asset_id) select * from unnest(@items::uuid[], @assets::uuid[]) on conflict do nothing",
            cancellationToken, ("items", linkItems), ("assets", linkAssets));

        var commentsCopied = 0;
        if (comments is not null)
        {
            // A file with a NUL character can't be stored either; it's left out and the check reports it. A file whose
            // thread or comment ids another file also uses (copied by hand) would fail the copy on the database's keys, so
            // it's found first and named.
            var kept = comments.Where(file => file.Threads.Count > 0 && !HasNul(file)).ToList();
            // Thread ids and comment ids are keys of separate tables, so each is checked on its own.
            static IEnumerable<string> Reused(IEnumerable<Guid> ids) => ids.GroupBy(id => id).Where(group => group.Count() > 1).Select(group => group.Key.ToString("D"));
            var reused = Reused(kept.SelectMany(file => file.Threads.Select(thread => thread.Id)))
                .Concat(Reused(kept.SelectMany(file => file.Threads.SelectMany(thread => thread.Comments.Select(comment => comment.Id))))).Take(3).ToList();
            if (reused.Count > 0)
                throw new MirrorRefusedException($"More than one comment file uses these thread or comment ids: {string.Join(", ", reused)}. Remove the copies; nothing was copied.");
            await Execute(connection, transaction, "delete from comment_threads where not (item_id = any(@ids))", cancellationToken, ("ids", kept.Select(file => file.NoteId).ToArray()));
            var changedComments = kept.Where(file => !NoteCommentStore.Same(DatabaseCommentFiles.Load(connection, transaction, file.NoteId), file)).ToList();
            // Every changed note's rows go before any is written back, and so does any row that uses an id one of them
            // now holds: a thread or comment can move from one note's file to another's (a Git import), and writing the
            // new owner first would trip the database's keys while the old owner still had it.
            await Execute(connection, transaction, "delete from comment_threads where item_id = any(@notes) or id = any(@threads)", cancellationToken,
                ("notes", changedComments.Select(file => file.NoteId).ToArray()),
                ("threads", changedComments.SelectMany(file => file.Threads.Select(thread => thread.Id)).ToArray()));
            await Execute(connection, transaction, "delete from comments where id = any(@comments)", cancellationToken,
                ("comments", changedComments.SelectMany(file => file.Threads.SelectMany(thread => thread.Comments.Select(comment => comment.Id))).ToArray()));
            foreach (var file in changedComments)
            {
                DatabaseCommentFiles.Insert(connection, transaction, NoteCommentStore.Normalize(file));
                commentsCopied++;
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return new(inserted, updated, deleted, folders.Length, assets.Count, links.Count, commentsCopied);
    }

    /// <summary>
    /// Reads the whole copy back and compares it with <paramref name="snapshot"/>: every note's path, title and exact
    /// source (by hash), every folder, every note-to-attachment link, and every folder listing as the database would serve it
    /// against <paramref name="list"/>, the library's own listing.
    /// </summary>
    public static async Task<MirrorComparison> CompareAsync(NpgsqlDataSource source, LibrarySnapshot snapshot, IReadOnlyList<AssetMetadata> assets,
        Func<string, IReadOnlyList<LibraryEntry>> list, CancellationToken cancellationToken = default, IReadOnlyList<NoteCommentFile>? comments = null)
    {
        var differences = new List<MirrorDifference>();
        int missing = 0, extra = 0, different = 0;
        void Note(string kind, string what, string where)
        {
            if (kind == "missing") missing++; else if (kind == "extra") extra++; else different++;
            if (differences.Count < MaxExamples) differences.Add(new(kind, what, where));
        }

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        // Bodies are compared by a SHA-256 Postgres computes over what it stored, so a check doesn't pull every note across.
        var stored = new Dictionary<Guid, (string Path, string Title, string Body)>();
        await using (var command = new NpgsqlCommand("select id, path, title, encode(sha256(convert_to(body, 'UTF8')), 'hex') from items where kind = 'note'", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) stored[reader.GetGuid(0)] = (reader.GetString(1), reader.GetString(2), reader.GetString(3));
        foreach (var note in snapshot.Notes)
        {
            if (HasNul(note)) { stored.Remove(note.Id); Note("different", "body (has a NUL character, which the database can't store)", note.Path); continue; }
            if (!stored.Remove(note.Id, out var copy)) { Note("missing", "note", note.Path); continue; }
            if (copy.Path != note.Path) Note("different", "path", note.Path);
            if (copy.Title != Clean(note.Title)) Note("different", "title", note.Path);
            if (copy.Body != Hash(note.Source)) Note("different", "body", note.Path);
        }
        foreach (var (_, copy) in stored) Note("extra", "note", copy.Path);

        var folders = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = new NpgsqlCommand("select path from folders", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken)) folders.Add(reader.GetString(0));
        foreach (var folder in snapshot.Folders) if (!folders.Remove(folder)) Note("missing", "folder", folder);
        foreach (var folder in folders) Note("extra", "folder", folder);

        var catalog = assets.ToDictionary(a => a.Id);
        await using (var command = new NpgsqlCommand("select id, original_filename, content_type, byte_size, sha256, extension, inline_image from assets", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                if (!catalog.Remove(id, out var asset)) { Note("extra", "attachment", id.ToString()); continue; }
                if (reader.GetString(1) != asset.OriginalFilename || reader.GetString(2) != asset.ContentType || reader.GetInt64(3) != asset.ByteSize
                    || reader.GetString(4) != asset.Sha256 || reader.GetString(5) != asset.Extension || reader.GetBoolean(6) != asset.InlineImage)
                    Note("different", "attachment", id.ToString());
            }
        foreach (var id in catalog.Keys) Note("missing", "attachment", id.ToString());

        var links = AssetLinks(snapshot, assets).ToHashSet();
        var paths = snapshot.Notes.ToDictionary(n => n.Id, n => n.Path);
        await using (var command = new NpgsqlCommand("select item_id, asset_id from item_assets", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                if (!links.Remove((reader.GetGuid(0), reader.GetGuid(1)))) Note("extra", "attachment link", reader.GetGuid(1).ToString());
        foreach (var (item, asset) in links) Note("missing", "attachment link", paths.GetValueOrDefault(item, item.ToString()) + " → " + asset);

        var listings = 0;
        foreach (var folder in snapshot.Folders.Prepend(""))
        {
            listings++;
            IReadOnlyList<LibraryEntry> expected;
            try { expected = list(folder); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException) { Note("different", "listing (the library couldn't list this folder: " + exception.GetType().Name + ")", Where(folder)); continue; }
            var ordered = await ListFolderAsync(connection, folder, cancellationToken);
            var actual = ordered.ToDictionary(e => e.Path, StringComparer.Ordinal);
            foreach (var entry in expected)
            {
                if (!actual.Remove(entry.Path, out var copy)) Note("missing", "listing entry", entry.Path);
                else if (copy.IsDirectory != entry.IsDirectory || copy.Id != entry.Id || copy.Title != (entry.Title is null ? null : Clean(entry.Title)) || copy.Name != entry.Name)
                    Note("different", "listing entry", entry.Path);
            }
            foreach (var path in actual.Keys) Note("extra", "listing entry", path);
            // Pages are cut from this order, so it has to match too, not just the set of entries.
            if (actual.Count == 0 && ordered.Count == expected.Count && !ordered.Select(e => e.Path).SequenceEqual(expected.Select(e => e.Path), StringComparer.Ordinal))
                Note("different", "listing order", Where(folder));
        }

        if (comments is not null)
        {
            // Each note's comments, compared as data with times to the microsecond (what the database keeps).
            var held = new HashSet<Guid>();
            await using (var command = new NpgsqlCommand("select distinct item_id from comment_threads", connection))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                while (await reader.ReadAsync(cancellationToken)) held.Add(reader.GetGuid(0));
            string Of(Guid id) => paths.GetValueOrDefault(id, NoteCommentStore.RelativeDirectory + "/" + id.ToString("D") + ".json");
            foreach (var file in comments.Where(file => file.Threads.Count > 0))
            {
                if (HasNul(file)) { held.Remove(file.NoteId); Note("different", "comments (have a NUL character, which the database can't store)", Of(file.NoteId)); continue; }
                if (!held.Remove(file.NoteId)) { Note("missing", "comments", Of(file.NoteId)); continue; }
                if (!NoteCommentStore.Same(DatabaseCommentFiles.Load(connection, null, file.NoteId), file)) Note("different", "comments", Of(file.NoteId));
            }
            foreach (var id in held) Note("extra", "comments", Of(id));
        }

        return new(DateTimeOffset.UtcNow, snapshot.Notes.Count, snapshot.Folders.Count, listings, missing, extra, different, differences);
    }

    /// <summary>
    /// A folder's subfolders, then its items, each by name without regard to case: the listing the database will serve
    /// after cutover, in the order the library's own listing (and its pages) use.
    /// </summary>
    /// <summary>
    /// Reads the library through <paramref name="database"/> the way the API will after the cutover and compares each answer
    /// with <paramref name="files"/>'s: every note by id and by path, and every page of every folder. Returns how many
    /// reads were compared and the differences. A read that couldn't be compared (the files couldn't answer it) is a
    /// difference too, so a match always means every read was checked.
    /// </summary>
    public static (int Reads, IReadOnlyList<MirrorDifference> Differences) CompareReads(ILibraryStore files, ILibraryStore database, LibrarySnapshot snapshot, CancellationToken cancellationToken = default)
    {
        var differences = new List<MirrorDifference>();
        var reads = 0;
        static bool Expected(Exception exception) => exception is IOException or InvalidDataException or ArgumentException;
        // Compares one read and returns the files' answer (null if they had none), so paging can follow it whatever the
        // database answered.
        T? Check<T>(string what, string where, Func<ILibraryStore, T> read, Func<T, T, bool> same) where T : class
        {
            cancellationToken.ThrowIfCancellationRequested();
            T expected;
            try { expected = read(files); }
            catch (Exception exception) when (Expected(exception))
            {
                differences.Add(new("different", $"read: {what} not compared; the files couldn't answer ({exception.GetType().Name})", where));
                return null;
            }
            try
            {
                var actual = read(database);
                reads++;
                if (!same(expected, actual)) differences.Add(new("different", "read: " + what, where));
            }
            catch (Exception exception) when (Expected(exception))
            {
                differences.Add(new("different", $"read: {what} ({exception.GetType().Name})", where));
            }
            return expected;
        }
        foreach (var note in snapshot.Notes.Where(n => !HasNul(n)))
        {
            Check("note", note.Path, store => store.Read(note.Id), (a, b) => a == b);
            Check("note by path", note.Path, store => store.ReadPath(note.Path), (a, b) => a == b);
        }
        foreach (var folder in snapshot.Folders.Prepend(""))
            for (int? page = 0; page is { } current;)
                page = Check("listing page " + current, Where(folder), store => store.List(folder, current),
                    (a, b) => a.Path == b.Path && a.NextPage == b.NextPage && a.Entries.SequenceEqual(b.Entries))?.NextPage;
        return (reads, differences);
    }

    public static async Task<IReadOnlyList<MirrorEntry>> ListFolderAsync(NpgsqlDataSource source, string folder, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        return await ListFolderAsync(connection, folder, cancellationToken);
    }

    private static async Task<IReadOnlyList<MirrorEntry>> ListFolderAsync(NpgsqlConnection connection, string folder, CancellationToken cancellationToken)
    {
        var entries = new List<MirrorEntry>();
        await using var command = new NpgsqlCommand("""
            select regexp_replace(path, '^.*/', '') as name, path, true as is_directory, null::uuid as id, null::text as title
            from folders
            where lower(case when strpos(path, '/') = 0 then '' else regexp_replace(path, '/[^/]*$', '') end) = lower(@folder)
            union all
            select regexp_replace(path, '^.*/', ''), path, false, id, title from items where lower(folder) = lower(@folder)
            """, connection);
        command.Parameters.AddWithValue("folder", folder);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            entries.Add(new(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.IsDBNull(3) ? null : reader.GetGuid(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        // Sorted here rather than in SQL, whose order depends on the database's collation.
        return [.. entries.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The links from notes to attachments the catalog still holds, as the library's own attachment index counts them.</summary>
    private static List<(Guid Item, Guid Asset)> AssetLinks(LibrarySnapshot snapshot, IReadOnlyList<AssetMetadata> assets)
    {
        var known = assets.Select(a => a.Id).ToHashSet();
        return [.. snapshot.Notes.Where(n => !HasNul(n)).SelectMany(n => AssetReferences.Extract(n.Path, n.Source).Where(known.Contains).Select(asset => (n.Id, asset)))];
    }

    /// <summary>The front matter Slate reads, as JSON, plus the note's own created and updated times when it records them.</summary>
    internal static (string Json, DateTimeOffset Created, DateTimeOffset Updated) Describe(SnapshotNote note)
    {
        var now = DateTimeOffset.UtcNow;
        NoteDocument parsed;
        try { parsed = NoteDocument.Parse(note.Source, note.Path); }
        catch (Exception exception) when (exception is InvalidDataException or ArgumentException or FormatException) { return ("{}", now, now); }
        var fields = new Dictionary<string, object>();
        if (parsed.Tags.Count > 0) fields["tags"] = parsed.Tags.Select(Clean).ToArray();
        if (parsed.Aliases.Count > 0) fields["aliases"] = parsed.Aliases.Select(Clean).ToArray();
        if (parsed.Type is { } type) fields["type"] = Clean(type);
        if (parsed.Status is { } status) fields["status"] = Clean(status);
        if (parsed.Created is { } created) fields["created"] = created;
        if (parsed.Modified is { } modified) fields["updated"] = modified;
        var createdAt = (parsed.Created ?? now).ToUniversalTime();
        return (JsonSerializer.Serialize(fields), createdAt, (parsed.Modified ?? parsed.Created ?? now).ToUniversalTime());
    }

    // Only a NUL in the source itself keeps a note out of the copy (and Slate refuses to save one). Parsed values are
    // different: a YAML escape can decode to a NUL (title: "\0", tags: ["\0"]) when the source has none, and Postgres
    // text and JSON can't hold one. The title and front_matter columns are copies for listing and queries (the body keeps
    // the source exactly), so NULs are dropped from them instead, and such a note keeps its row and its history.
    private static bool HasNul(SnapshotNote note) => note.Source.Contains('\0');

    private static bool HasNul(NoteCommentFile file) =>
        file.Threads.Any(thread => Nul(thread.Anchor.Exact) || Nul(thread.Anchor.Prefix) || Nul(thread.Anchor.Suffix) ||
            thread.Comments.Any(comment => Nul(comment.Body) || Nul(comment.Author.Name) || Nul(comment.LinkedNote?.Title) || Nul(comment.LinkedNote?.Path)));

    private static bool Nul(string? value) => value?.Contains('\0') == true;

    internal static string Clean(string value) => value.Replace("\0", "", StringComparison.Ordinal);

    private static string Hash(string source) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant();

    private static string Where(string folder) => folder.Length == 0 ? "(library root)" : folder;

    private static async Task<int> Execute(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>
/// Keeps the database copy in step with the library: once the database is ready, and again whenever the library or the
/// attachment catalog changes (checked every two seconds), it copies the library, reads the copy back and records
/// whether they match. Off when <c>Database:Mirror</c> is false. Nothing reads from the copy yet, so a failure here never
/// affects notes.
/// </summary>
public sealed class LibraryMirrorService(SlateDatabase database, ILibraryStore library, AssetStore assets, bool enabled, ILogger<LibraryMirrorService> logger, LibraryPaths? paths = null) : BackgroundService
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(2);
    // A run asked for by hand returns the current result instead of copying and checking the whole library again when
    // another manual run started in the last 30 seconds (whatever its outcome), or when nothing changed since a run that
    // finished in that time. The background worker picks up real changes within seconds anyway.
    private static readonly TimeSpan ManualCooldown = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim running = new(1, 1);
    private readonly Lock gate = new();
    private MirrorStatus status = new(enabled && database.Configured ? "Waiting" : "Off", null, null, null, null,
        !database.Configured ? "The database is not configured." : enabled ? null : "Database:Mirror is false.");
    // Comments are copied too once the library's comment files can be read (step 8 of docs/STORAGE.md).
    private readonly CommentFiles? comments = paths is null ? null : new CommentFiles(paths);
    private (string Library, long Catalog, string? Comments)? copied;
    private DateTimeOffset finishedAt;
    private DateTimeOffset manualAt;

    public MirrorStatus Status { get { lock (gate) return status; } }
    public bool Enabled => enabled && database.Configured;

    private (string Library, long Catalog, string? Comments) Current => (library.LibraryVersion, assets.CatalogVersion, CommentsVersion());

    // Reading the comment files' version touches the disk. If that fails (the folder became a link, say), it reads as
    // changed, so the run is tried and fails with its reason logged and a backoff, rather than the worker stopping.
    private string? CommentsVersion()
    {
        try { return comments?.Version(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return "unreadable:" + Guid.NewGuid().ToString("N");
        }
    }

    /// <summary>
    /// Copies the library and compares the copy now, waiting for any run already under way. With <paramref name="manual"/>,
    /// at most one run starts every 30 seconds, and an unchanged library checked in that time just returns that result.
    /// </summary>
    public async Task<MirrorStatus> RunAsync(CancellationToken cancellationToken, bool manual = false)
    {
        if (database.Source is not { } source || !Enabled) return Status;
        await running.WaitAsync(cancellationToken);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (manual && (now - manualAt < ManualCooldown || copied == Current && now - finishedAt < ManualCooldown)) return Status;
            if (manual) manualAt = now;
            // Until this run finishes and checks out, the copy counts as stale, even if reading the library fails.
            copied = null;
            Set(Status with { State = "Syncing", Detail = null });
            LibrarySnapshot snapshot;
            IReadOnlyList<AssetMetadata> catalog;
            long catalogVersion;
            string? commentsVersion;
            IReadOnlyList<NoteCommentFile>? commentFiles;
            MirrorRun run;
            MirrorComparison comparison;
            try
            {
                snapshot = library.Snapshot();
                (catalog, catalogVersion) = assets.All();
                commentsVersion = CommentsVersion();
                commentFiles = comments?.All();
                run = await LibraryMirror.SyncAsync(source, snapshot, catalog, cancellationToken, commentFiles);
                comparison = await LibraryMirror.CompareAsync(source, snapshot, catalog, folder => ListAll(folder), cancellationToken, commentFiles);
                if (paths is not null && library is LibraryStore files)
                {
                    // Phase 3: read everything back through the database store as the API will, and compare with the files.
                    var store = new DatabaseLibraryStore(source, paths, files, () => { });
                    var (reads, differences) = LibraryMirror.CompareReads(library, store, snapshot, cancellationToken);
                    comparison = comparison with
                    {
                        Reads = reads,
                        Different = comparison.Different + differences.Count,
                        Examples = [.. comparison.Examples.Concat(differences).Take(LibraryMirror.MaxExamples)],
                    };
                }
            }
            catch (OperationCanceledException)
            {
                Set(Status with { State = "Failed", Detail = "The last run was cancelled before it finished." });
                throw;
            }
            catch (Exception exception)
            {
                // Any device can read this status, so only reasons written to be shown go out as they are; the rest (which
                // can name server paths) stay in the log.
                if (exception is not MirrorRefusedException) logger.LogWarning(exception, "A run of the database copy failed.");
                Set(Status with { State = "Failed", Detail = exception is MirrorRefusedException ? exception.Message : "The last run failed. The server log has the details; it will try again." });
                throw;
            }
            finishedAt = DateTimeOffset.UtcNow;
            if (Current != (snapshot.Version, catalogVersion, commentsVersion))
            {
                // The library moved on while this ran, so the listings compared may be newer than the copy. Run again soon.
                Set(new("Syncing", finishedAt, snapshot.Version, run, Status.Comparison, "The library changed during the check; checking again."));
                return Status;
            }
            copied = (snapshot.Version, catalogVersion, commentsVersion);
            if (!comparison.Matches)
                logger.LogWarning("The database copy differs from the library: {Missing} missing, {Extra} extra, {Different} different. First: {First}",
                    comparison.Missing, comparison.Extra, comparison.Different, comparison.Examples.FirstOrDefault());
            Set(new(comparison.Matches ? "InSync" : "Different", finishedAt, snapshot.Version, run, comparison, null));
            return Status;
        }
        finally { running.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled) return;
        var backoff = Poll;
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = Poll;
            switch (database.Status.State)
            {
                case "Ready":
                    if (copied != Current)
                        try
                        {
                            await RunAsync(stoppingToken);
                            backoff = Poll;
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                        catch (Exception exception)
                        {
                            logger.LogWarning("Copying the library to the database failed; retrying in {Delay}: {Reason}", backoff, exception.Message);
                            delay = backoff;
                            backoff = TimeSpan.FromSeconds(Math.Min(60, backoff.TotalSeconds * 2));
                        }
                    break;
                case "Incompatible" or "NotConfigured":
                    Set(Status with { State = "Off", Detail = "The database is " + database.Status.State + "." });
                    return;
                default:
                    if (Status.State != "Waiting") Set(Status with { State = "Waiting" });
                    break;
            }
            try { await Task.Delay(delay, stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }

    private IReadOnlyList<LibraryEntry> ListAll(string folder)
    {
        var entries = new List<LibraryEntry>();
        for (int? page = 0; page is { } current;)
        {
            var listing = library.List(folder, current);
            entries.AddRange(listing.Entries);
            page = listing.NextPage;
        }
        return entries;
    }

    private void Set(MirrorStatus value) { lock (gate) status = value; }
}
