using Npgsql;
using Slate.Lib.Core;

namespace Slate.Lib.Api.Database;

/// <summary>What one copy of the Git history did.</summary>
public sealed record GitHistoryResult(bool Ran, int Notes, int Versions, bool Truncated, string? Detail = null);

/// <summary>
/// Copies the library's Git history into item_versions (phase 3, step 11 of docs/STORAGE.md), so a note's history no
/// longer needs Git. Each version a commit saved becomes a row with saved_by 'git', the commit's time and the commit, numbered
/// below the versions the database recorded itself, oldest first. It runs once per library (library.history_imported_at),
/// after the copy of the files has made the library's row; a note that already has rows from Git is left alone, so a run
/// cut short can run again.
/// </summary>
public static class GitHistoryImport
{
    /// <summary>The most versions copied; past it the oldest are left in Git only.</summary>
    public const int Limit = 20_000;

    public static async Task<GitHistoryResult> ImportAsync(NpgsqlDataSource source, Guid libraryId, GitSyncService git, CancellationToken cancellationToken = default, int limit = Limit)
    {
        await using (var check = source.CreateCommand("select exists (select 1 from library where id = @id), exists (select 1 from library where id = @id and history_imported_at is not null)"))
        {
            check.Parameters.AddWithValue("id", libraryId);
            await using var reader = await check.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (!reader.GetBoolean(0)) return new(false, 0, 0, false, "The library isn't in the database yet.");
            if (reader.GetBoolean(1)) return new(false, 0, 0, false, "The history was copied already.");
        }

        var history = await git.FileVersionsAsync(limit, cancellationToken);
        // Without a history to read, nothing is recorded, so the copy runs once there is one.
        if (!history.Available) return new(false, 0, 0, false, "Git has no history to copy yet.");
        var byNote = new Dictionary<Guid, List<GitFileVersion>>();
        foreach (var version in history.Versions)
        {
            if (version.Source.Contains('\0')) continue;
            Guid? id;
            try { id = NoteDocument.Parse(version.Source, version.Path, allowMissingId: true).Id; }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException or FormatException) { continue; }
            if (id is not { } noteId) continue;
            if (!byNote.TryGetValue(noteId, out var list)) byNote[noteId] = list = [];
            list.Add(version);
        }

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await Execute(connection, transaction, "select pg_advisory_xact_lock(@key)", cancellationToken, ("key", LibraryMirror.LockKey));
        await using (var again = new NpgsqlCommand("select history_imported_at is not null from library where id = @id", connection, transaction))
        {
            again.Parameters.AddWithValue("id", libraryId);
            if (await again.ExecuteScalarAsync(cancellationToken) is true) return new(false, 0, 0, false, "The history was copied already.");
        }

        var ids = byNote.Keys.ToArray();
        var copied = new HashSet<Guid>();
        var earliest = new Dictionary<Guid, (long Revision, string Body, DateTimeOffset SavedAt)>();
        await using (var command = new NpgsqlCommand("""
            select item_id, bool_or(git_commit is not null), min(revision), (array_agg(body order by revision))[1], (array_agg(saved_at order by revision))[1]
            from item_versions where item_id = any(@ids) group by item_id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("ids", ids);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = reader.GetGuid(0);
                if (reader.GetBoolean(1)) copied.Add(id);
                earliest[id] = (reader.GetInt64(2), reader.GetString(3), new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc)));
            }
        }

        var rows = new List<(Guid Id, long Revision, GitFileVersion Version, string FrontMatter, string Title)>();
        var notes = 0;
        foreach (var (id, all) in byNote)
        {
            if (copied.Contains(id)) continue;
            // A commit that saved the note unchanged (or a file that came back the same) isn't a version of its own.
            var versions = new List<GitFileVersion>();
            foreach (var version in all)
                if (versions.Count == 0 || versions[^1].Source != version.Source || versions[^1].Path != version.Path) versions.Add(version);
            // Only what Git saved before the database's first version goes below it. That first version is the note as the
            // copy took it, so it's usually one Git saved too: it and everything Git saved after it (the database has those
            // as its own versions) are left out. Without such a match, the time of the database's first version decides.
            var firstRevision = 1L;
            if (earliest.TryGetValue(id, out var known))
            {
                firstRevision = known.Revision;
                var same = versions.FindLastIndex(version => version.Source == known.Body);
                versions = same >= 0 ? versions[..same] : [.. versions.Where(version => version.At < known.SavedAt)];
            }
            if (versions.Count == 0) continue;
            notes++;
            var revision = firstRevision - versions.Count;
            foreach (var version in versions)
            {
                var (frontMatter, _, _) = LibraryMirror.Describe(new SnapshotNote(id, version.Path, "", version.Source));
                string title;
                try { title = LibraryMirror.Clean(NoteDocument.Parse(version.Source, version.Path, allowMissingId: true).Title); }
                catch (Exception exception) when (exception is InvalidDataException or ArgumentException or FormatException) { title = Path.GetFileNameWithoutExtension(version.Path); }
                rows.Add((id, revision++, version, frontMatter, title));
            }
        }

        await Execute(connection, transaction, """
            insert into item_versions (item_id, revision, path, title, body, front_matter, saved_at, saved_by, git_commit)
            select id, revision, path, title, body, front_matter::jsonb, saved_at, 'git', git_commit
            from unnest(@ids::uuid[], @revisions::bigint[], @paths::text[], @titles::text[], @bodies::text[], @front_matter::text[], @saved::timestamptz[], @commits::text[])
                as t(id, revision, path, title, body, front_matter, saved_at, git_commit)
            """, cancellationToken,
            ("ids", rows.Select(r => r.Id).ToArray()), ("revisions", rows.Select(r => r.Revision).ToArray()),
            ("paths", rows.Select(r => r.Version.Path).ToArray()), ("titles", rows.Select(r => r.Title).ToArray()),
            ("bodies", rows.Select(r => r.Version.Source).ToArray()), ("front_matter", rows.Select(r => r.FrontMatter).ToArray()),
            ("saved", rows.Select(r => r.Version.At.ToUniversalTime()).ToArray()), ("commits", rows.Select(r => r.Version.Commit).ToArray()));
        await Execute(connection, transaction, "update library set history_imported_at = now() where id = @id", cancellationToken, ("id", libraryId));
        await transaction.CommitAsync(cancellationToken);
        return new(true, notes, rows.Count, history.Truncated);
    }

    private static async Task Execute(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>Runs <see cref="GitHistoryImport"/> once the database is ready and holds the library, retrying every few minutes until it has.</summary>
public sealed class GitHistoryImportService(SlateDatabase database, ILibraryStore library, GitSyncService git, ILogger<GitHistoryImportService> logger) : BackgroundService
{
    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(5);

    public GitHistoryResult? Last { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (database.Source is null) return;
        try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            if (database.Status.State == "Ready")
            {
                try
                {
                    var result = Last = await GitHistoryImport.ImportAsync(database.Source, library.LibraryId, git, stoppingToken);
                    if (result.Ran)
                    {
                        logger.LogInformation("Copied {Versions} versions of {Notes} notes from the Git history into the database{Truncated}.",
                            result.Versions, result.Notes, result.Truncated ? "; older versions stay in Git only" : "");
                        return;
                    }
                    if (result.Detail == "The history was copied already.") return;
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception exception)
                {
                    logger.LogWarning("The Git history couldn't be copied into the database; retrying in {Delay}: {Reason}", Retry, exception.Message);
                }
            }
            try { await Task.Delay(Retry, stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }
}
