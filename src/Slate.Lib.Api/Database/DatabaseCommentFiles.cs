using System.Text.Json;
using Npgsql;
using Slate.Lib.Core;

namespace Slate.Lib.Api.Database;

/// <summary>
/// Comments kept in the database (phase 3, step 8 of docs/STORAGE.md): a note's threads in <c>comment_threads</c> and
/// their comments in <c>comments</c>, in the order its file lists them. Each change replaces the note's rows in one
/// transaction and is then written through to the note's comment file, so Git keeps them as before. A failed write to
/// the file doesn't undo the change; it's counted, and the export verifier rewrites the file. What a change does is
/// decided by <see cref="NoteCommentStore"/>, whichever way comments are kept.
/// </summary>
public sealed class DatabaseCommentFiles(NpgsqlDataSource source, CommentFiles files) : ICommentFiles
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private long exportFailures;
    private readonly Lock writing = new();
    /// <summary>Held while comments are saved and checked; the import of outside changes holds it too.</summary>
    internal Lock Lock => writing;
    // Notes whose comment file a change couldn't write. A note whose last thread went has no rows left to find it by, so
    // the export check looks here too, until it has rewritten the file.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> unwritten = new();

    // Which files a change couldn't write isn't kept across a restart, so until a full check has run they're all suspect.
    private volatile bool unverified = true;

    /// <summary>Some comment change reached the database but not its file, and nothing has written it since (or no full check has run since startup).</summary>
    public bool Behind => unverified || !unwritten.IsEmpty;

    /// <summary>The comment files were found to hold what the database does (the first switch compares them).</summary>
    internal void Verified() => unverified = false;

    /// <summary>
    /// Writes the comment files changes couldn't, from the database, except those <paramref name="leave"/> names (relative
    /// paths whose outside change is about to be taken in). Returns how many still couldn't be written.
    /// </summary>
    public int CatchUp(IReadOnlySet<string> leave)
    {
        lock (writing)
        {
            if (unverified) return VerifyFilesLocked(leave).Failed;
            var failed = 0;
            foreach (var id in unwritten.Keys.ToList())
            {
                if (leave.Contains(NoteCommentStore.RelativeDirectory + "/" + id.ToString("D") + ".json")) continue;
                try { files.Save(Load(id)); unwritten.TryRemove(id, out _); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { failed++; }
            }
            return failed;
        }
    }

    /// <summary>Changes committed to the database whose comment file couldn't be written.</summary>
    public long ExportFailures => Interlocked.Read(ref exportFailures);

    public NoteCommentFile Load(Guid noteId)
    {
        // Threads and their comments are read from one snapshot, so a change committing in between can't split them.
        using var connection = source.OpenConnection();
        using var transaction = connection.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        var file = Load(connection, transaction, noteId);
        transaction.Commit();
        return file;
    }

    // Whether the database has, or had, this note.
    private bool Known(Guid noteId)
    {
        using var connection = source.OpenConnection();
        using var command = new NpgsqlCommand("select exists (select 1 from items where id = @id) or exists (select 1 from item_versions where item_id = @id)", connection);
        command.Parameters.AddWithValue("id", noteId);
        return command.ExecuteScalar() is true;
    }

    public IEnumerable<Guid> NoteIds()
    {
        using var connection = source.OpenConnection();
        using var command = new NpgsqlCommand("select distinct item_id from comment_threads order by item_id", connection);
        using var reader = command.ExecuteReader();
        var ids = new List<Guid>();
        while (reader.Read()) ids.Add(reader.GetGuid(0));
        return ids;
    }

    public void Save(NoteCommentFile file)
    {
        // A change and the export check's repair of the same note never interleave, so a repair read from an older
        // database copy can't land after the change's newer file.
        lock (writing) SaveLocked(file);
    }

    private void SaveLocked(NoteCommentFile file)
    {
        using (var connection = source.OpenConnection())
        using (var transaction = connection.BeginTransaction())
        {
            Execute(connection, transaction, "select pg_advisory_xact_lock(@key)", ("key", LibraryMirror.LockKey));
            Replace(connection, transaction, file);
            transaction.Commit();
        }
        try { files.Save(file); unwritten.TryRemove(file.NoteId, out _); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            unwritten[file.NoteId] = 0;
            Interlocked.Increment(ref exportFailures);
        }
    }

    /// <summary>Replaces a note's threads and comments with a file's, in the transaction given.</summary>
    internal static void Replace(NpgsqlConnection connection, NpgsqlTransaction transaction, NoteCommentFile file)
    {
        // Comments go with their thread (on delete cascade).
        Execute(connection, transaction, "delete from comment_threads where item_id = @id", ("id", file.NoteId));
        Insert(connection, transaction, file);
    }

    /// <summary>Writes a file's threads and comments, in its order. The note has none in the database yet.</summary>
    internal static void Insert(NpgsqlConnection connection, NpgsqlTransaction transaction, NoteCommentFile file)
    {
        for (var t = 0; t < file.Threads.Count; t++)
        {
            var thread = file.Threads[t];
            Execute(connection, transaction, """
                insert into comment_threads (id, item_id, anchor, status, hidden, hidden_at, created_at, updated_at, resolved_at, position)
                values (@id, @item, @anchor::jsonb, @status, @hidden, @hidden_at, @created, @updated, @resolved, @position)
                """, ("id", thread.Id), ("item", file.NoteId), ("anchor", JsonSerializer.Serialize(thread.Anchor, Json)), ("status", thread.Status),
                ("hidden", thread.Hidden), ("hidden_at", Time(thread.HiddenAt)), ("created", thread.CreatedAt.ToUniversalTime()),
                ("updated", thread.UpdatedAt.ToUniversalTime()), ("resolved", Time(thread.ResolvedAt)), ("position", t));
            for (var c = 0; c < thread.Comments.Count; c++)
            {
                var comment = thread.Comments[c];
                Execute(connection, transaction, """
                    insert into comments (id, thread_id, author_kind, author_name, body, linked_item_id, linked_title, linked_path, created_at, position)
                    values (@id, @thread, @kind, @name, @body, @linked, @linked_title, @linked_path, @created, @position)
                    """, ("id", comment.Id), ("thread", thread.Id), ("kind", comment.Author.Kind), ("name", comment.Author.Name), ("body", comment.Body),
                    ("linked", (object?)comment.LinkedNote?.NoteId ?? DBNull.Value), ("linked_title", (object?)comment.LinkedNote?.Title ?? DBNull.Value),
                    ("linked_path", (object?)comment.LinkedNote?.Path ?? DBNull.Value), ("created", comment.CreatedAt.ToUniversalTime()), ("position", c));
            }
        }
    }

    /// <summary>A note's comments as the database holds them, in the order of its file.</summary>
    internal static NoteCommentFile Load(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid noteId)
    {
        var threads = new List<(CommentThread Thread, List<NoteComment> Comments)>();
        var byId = new Dictionary<Guid, List<NoteComment>>();
        using (var command = new NpgsqlCommand("""
            select id, anchor::text, status, hidden, hidden_at, created_at, updated_at, resolved_at
            from comment_threads where item_id = @id order by position, created_at, id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", noteId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var comments = new List<NoteComment>();
                var thread = new CommentThread(reader.GetGuid(0), JsonSerializer.Deserialize<CommentAnchor>(reader.GetString(1), Json)!, reader.GetString(2),
                    Offset(reader, 5)!.Value, Offset(reader, 6)!.Value, Offset(reader, 7), comments, reader.GetBoolean(3), Offset(reader, 4));
                threads.Add((thread, comments));
                byId[thread.Id] = comments;
            }
        }
        using (var command = new NpgsqlCommand("""
            select c.id, c.thread_id, c.author_kind, c.author_name, c.body, c.linked_item_id, c.linked_title, c.linked_path, c.created_at
            from comments c join comment_threads t on t.id = c.thread_id
            where t.item_id = @id order by c.position, c.created_at, c.id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", noteId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var linked = reader.IsDBNull(5) ? null : new CommentLinkedNote(reader.GetGuid(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7));
                byId[reader.GetGuid(1)].Add(new(reader.GetGuid(0), new(reader.GetString(2), reader.GetString(3)), reader.GetString(4), Offset(reader, 8)!.Value, linked));
            }
        }
        return new(CommentLimits.SchemaVersion, noteId, [.. threads.Select(entry => entry.Thread)]);
    }

    /// <summary>
    /// The export check for comments: each note's comment file must hold what the database does. A file that differs or
    /// is missing is rewritten from the database; a file for a note the database has no comments for is left alone and
    /// reported, since it may hold comments the database never saw.
    /// </summary>
    public ExportCheck VerifyFiles()
    {
        // Held for the whole check, so a change saved meanwhile (and a write-through that fails) can't slip between
        // finding which notes to check and checking them, leaving a run that reports clean without having looked.
        lock (writing)
        {
            var check = VerifyFilesLocked(null);
            if (check.Failed == 0) unverified = false;
            return check;
        }
    }

    // With leave, the files at those relative paths are skipped: an outside change to them is about to be taken in.
    private ExportCheck VerifyFilesLocked(IReadOnlySet<string>? leave)
    {
        int checkedCount = 0, rewritten = 0, failed = 0;
        var extra = new List<string>();
        var ids = NoteIds().ToHashSet();
        bool Left(Guid id) => leave?.Contains(NoteCommentStore.RelativeDirectory + "/" + id.ToString("D") + ".json") == true;
        foreach (var id in ids.Union(unwritten.Keys).ToList())
        {
            if (Left(id)) continue;
            checkedCount++;
            lock (writing)
            {
                var stored = Load(id);
                // Compared as data, not text, so a file that holds the same comments in another layout (or with times finer
                // than the database keeps) is left as it is. A file that can't be read, or that names another note, is left
                // alone and counted: it may be the only copy of comments the database never saw.
                NoteCommentFile? onDisk;
                try { onDisk = files.ReadRaw(id) is { } json ? NoteCommentStore.Parse(json, id) : null; }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { failed++; continue; }
                if (onDisk is not null && NoteCommentStore.Same(onDisk, stored)) { unwritten.TryRemove(id, out _); continue; }
                try { files.Save(stored); unwritten.TryRemove(id, out _); rewritten++; }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { failed++; }
            }
        }
        foreach (var id in files.NoteIds())
        {
            if (ids.Contains(id) || !unwritten.IsEmpty && unwritten.ContainsKey(id) || Left(id)) continue;
            bool holds, readable = true;
            try { holds = files.Load(id).Threads.Count > 0; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { holds = true; readable = false; }
            if (!holds) continue;
            // The database knows the note and keeps no comments on it, so they were deleted there and the file missed it
            // (a write-through that failed, perhaps before a restart): the file is brought in line. A file for a note the
            // database never had may be the only copy of someone's comments, so it's only reported, like one that can't be read.
            if (Known(id))
            {
                checkedCount++;
                if (!readable) { failed++; continue; }
                try { files.Save(Load(id)); rewritten++; }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { failed++; }
                continue;
            }
            extra.Add(NoteCommentStore.RelativeDirectory + "/" + id.ToString("D") + ".json");
        }
        return new(checkedCount, rewritten, failed, extra);
    }

    // Postgres keeps time to the microsecond and in UTC, which is what Slate records (NoteCommentStore.Now).
    private static DateTimeOffset? Offset(NpgsqlDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(column), DateTimeKind.Utc));

    private static object Time(DateTimeOffset? value) => value is { } time ? time.ToUniversalTime() : DBNull.Value;

    private static void Execute(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }
}

/// <summary>
/// What an export check found: how many items it checked, how many files it rewrote from the database, how many it
/// couldn't, and files it found that the database doesn't account for (left alone).
/// </summary>
public sealed record ExportCheck(int Checked, int Rewritten, int Failed, IReadOnlyList<string> Extra)
{
    public bool Clean => Rewritten == 0 && Failed == 0 && Extra.Count == 0;
}
