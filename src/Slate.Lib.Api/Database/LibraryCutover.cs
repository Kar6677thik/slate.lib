using Npgsql;
using Slate.Lib.Core;

namespace Slate.Lib.Api.Database;

/// <summary>
/// Which store serves the library, decided once at startup (step 9 of docs/STORAGE.md), with what it takes to serve:
/// the library, and while the database serves, its comment storage and the import of outside changes to the files.
/// </summary>
public sealed class LibraryServing
{
    public const string Files = "files";
    public const string Database = "database";

    /// <summary>The store serving: <see cref="Files"/> or <see cref="Database"/>.</summary>
    public required string Store { get; init; }
    public required ILibraryStore Library { get; init; }
    public DatabaseLibraryStore? DatabaseStore { get; init; }
    public DatabaseCommentFiles? DatabaseComments { get; init; }
    public FileImport? Import { get; init; }
    /// <summary>Why the store serving isn't the one configured, if it isn't.</summary>
    public string? Detail { get; init; }
    public bool ServesDatabase => Store == Database;
}

/// <summary>
/// Takes into the database what the Markdown files hold after they changed outside Slate (a Git pull, import or
/// restore), while the database serves. Until an import succeeds it stays <see cref="Pending"/>, and the export check
/// waits for it, so it never writes the database's older notes back over what the files just took in. A marker beside
/// the library (never committed to Git) keeps it pending across a restart.
/// </summary>
public sealed class FileImport(NpgsqlDataSource source, LibraryPaths paths, LibraryStore files, AssetStore assets, CommentFiles comments)
{
    private readonly string marker = Path.Combine(paths.Root, ".slate", "database-import-pending");
    public bool Pending => File.Exists(marker);

    // Under the writer lock, so no change commits to the database between the files being read and the import landing.
    public void Run() => files.WithWriterLock(() =>
    {
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        File.WriteAllText(marker, DateTimeOffset.UtcNow.ToString("O"));
        LibraryMirror.SyncAsync(source, files.Snapshot(), assets.All().Assets, default, comments.All(), importing: true).GetAwaiter().GetResult();
        File.Delete(marker);
        return 0;
    });

    /// <summary>Runs a pending import; false if there was one and it failed again.</summary>
    public bool Settle(ILogger logger)
    {
        if (!Pending) return true;
        try { Run(); return true; }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Taking the files' outside changes into the database failed; the export check waits for it: {Reason}", exception.Message);
            return false;
        }
    }
}

public static class LibraryCutover
{
    /// <summary>
    /// Decides which store serves, from <c>Library:Store</c> (<paramref name="wanted"/>) and what the database records.
    /// <list type="bullet">
    /// <item>Switching to the database the first time: the files are copied in one last time, and the copy has to match
    /// them exactly, through every read the API makes; then the database records that it serves. Otherwise the files go
    /// on serving, and why is logged and reported.</item>
    /// <item>The database serving already: the export check brings the files up to date before anything is served.</item>
    /// <item>Switching back: the files are brought up to date from the database first (notes, folders, comments), and
    /// only when every repair succeeded does the database record that the files serve. Its bulk operations stay
    /// answerable. Otherwise the database goes on serving.</item>
    /// </list>
    /// With the database configured as the store, startup waits for it, and fails if it never comes: serving the files
    /// then would let them diverge from the database that's meant to be the source.
    /// </summary>
    public static LibraryServing Decide(string? wanted, SlateDatabase database, LibraryPaths paths, LibraryStore files, AssetStore assets, GitSyncService? git, ILogger logger,
        TimeSpan? patience = null)
    {
        wanted = string.IsNullOrWhiteSpace(wanted) ? LibraryServing.Files : wanted.Trim().ToLowerInvariant();
        if (wanted is not (LibraryServing.Files or LibraryServing.Database))
            throw new InvalidOperationException("Library:Store must be files or database.");
        LibraryServing ServeFiles(string? detail = null) => new() { Store = LibraryServing.Files, Library = files, Detail = detail };
        if (database.Source is not { } source)
        {
            if (wanted == LibraryServing.Database) throw new InvalidOperationException("Library:Store is database, but Database:ConnectionString is not set.");
            return ServeFiles();
        }

        string? stored;
        bool hadBulk;
        try { (stored, hadBulk) = Recorded(source, files.LibraryId, wanted == LibraryServing.Database ? patience ?? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(10)); }
        catch (Exception exception) when (wanted == LibraryServing.Files)
        {
            logger.LogWarning("The library database couldn't be reached, so whether it served the library last couldn't be checked; the files serve: {Reason}", exception.Message);
            return ServeFiles();
        }
        if (hadBulk) files.EarlierBulkOperations = id => EarlierBulk(source, id, logger);

        var comments = new CommentFiles(paths, git);
        var import = new FileImport(source, paths, files, assets, comments);
        var store = new DatabaseLibraryStore(source, paths, files, import.Run, assets);
        var databaseComments = new DatabaseCommentFiles(source, comments);
        LibraryServing ServeDatabase(string? detail = null) =>
            new() { Store = LibraryServing.Database, Library = store, DatabaseStore = store, DatabaseComments = databaseComments, Import = import, Detail = detail };

        if (wanted == LibraryServing.Database && stored == LibraryServing.Database)
        {
            if (!import.Settle(logger)) return ServeDatabase("Changes made to the files outside Slate are waiting to be taken into the database; the export check waits for them.");
            // The library is served whatever the check finds; a file it can't read only stops the check until it's fixed.
            try
            {
                var notes = store.VerifyExport();
                var threads = databaseComments.VerifyFiles();
                logger.LogInformation("The database serves the library. Startup export check: {Notes}; comments: {Comments}.", Describe(notes), Describe(threads));
                return ServeDatabase();
            }
            catch (Exception exception) when (Unchecked(exception))
            {
                logger.LogWarning(exception, "The startup export check couldn't run; the database serves, and the check tries again every minute.");
                return ServeDatabase("The export check couldn't read the files: " + exception.Message);
            }
        }

        if (wanted == LibraryServing.Database)
        {
            try
            {
                var commentFiles = comments.All();
                var snapshot = files.Snapshot();
                var catalog = assets.All().Assets;
                LibraryMirror.SyncAsync(source, snapshot, catalog, default, commentFiles).GetAwaiter().GetResult();
                var comparison = LibraryMirror.CompareAsync(source, snapshot, catalog, folder => ListAll(files, folder), default, commentFiles).GetAwaiter().GetResult();
                var (reads, differences) = LibraryMirror.CompareReads(files, store, snapshot);
                var first = comparison.Examples.Concat(differences).FirstOrDefault();
                if (!comparison.Matches || differences.Count > 0)
                {
                    var reason = $"The first switch to the database was refused: its copy doesn't match the files ({comparison.Missing} missing, {comparison.Extra} extra, " +
                        $"{comparison.Different + differences.Count} different; first: {first?.Kind} {first?.What} at {first?.Where}). The files serve.";
                    logger.LogCritical("{Reason}", reason);
                    return ServeFiles(reason);
                }
                Record(source, files.LibraryId, LibraryServing.Database);
                logger.LogWarning("The library switched to the database: {Notes} notes, {Folders} folders and {Reads} reads checked against the files.", snapshot.Notes.Count, snapshot.Folders.Count, reads);
                return ServeDatabase();
            }
            catch (MirrorRefusedException exception)
            {
                var reason = "The first switch to the database was refused: " + exception.Message + " The files serve.";
                logger.LogCritical("{Reason}", reason);
                return ServeFiles(reason);
            }
        }

        if (stored == LibraryServing.Database)
        {
            if (!import.Settle(logger))
                return ServeDatabase("Switching back to the files was refused: changes made to the files outside Slate are still waiting to be taken into the database. The database serves.");
            ExportCheck notes, threads;
            try { (notes, threads) = (store.VerifyExport(), databaseComments.VerifyFiles()); }
            catch (Exception exception) when (Unchecked(exception))
            {
                var reason = "Switching back to the files was refused: the files couldn't be checked (" + exception.Message + "). The database serves.";
                logger.LogCritical(exception, "{Reason}", reason);
                return ServeDatabase(reason);
            }
            if (notes.Failed > 0 || threads.Failed > 0)
            {
                var reason = $"Switching back to the files was refused: {notes.Failed} note or folder repairs and {threads.Failed} comment file repairs failed, so the files " +
                    "don't hold everything the database does yet. The database serves; the server log has the check.";
                logger.LogCritical("{Reason} Notes: {Notes}; comments: {Comments}.", reason, Describe(notes), Describe(threads));
                return ServeDatabase(reason);
            }
            Record(source, files.LibraryId, LibraryServing.Files);
            files.EarlierBulkOperations ??= id => EarlierBulk(source, id, logger);
            logger.LogWarning("The library switched back to the files, brought up to date from the database: {Notes}; comments: {Comments}.", Describe(notes), Describe(threads));
            return ServeFiles();
        }
        return ServeFiles();
    }

    // What can stop an export check: a file it can't read or reread (the library's own checks refuse it), or the database.
    internal static bool Unchecked(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or MirrorRefusedException or NpgsqlException;

    private static string Describe(ExportCheck check) =>
        $"{check.Checked} checked, {check.Rewritten} rewritten, {check.Failed} failed" + (check.Extra.Count > 0 ? $", {check.Extra.Count} on disk only (left alone: {string.Join(", ", check.Extra.Take(5))})" : "");

    // What the database records about the library: which store serves, and whether it ever prepared a bulk operation.
    // Migrates first, retrying for as long as the caller can wait.
    private static (string? Store, bool HadBulk) Recorded(NpgsqlDataSource source, Guid libraryId, TimeSpan patience)
    {
        var until = DateTimeOffset.UtcNow + patience;
        var delay = TimeSpan.FromSeconds(1);
        while (true)
        {
            try
            {
                DatabaseMigrator.MigrateAsync(source).GetAwaiter().GetResult();
                using var command = source.CreateCommand("select (select store from library where id = @id), exists (select 1 from bulk_operations)");
                command.Parameters.AddWithValue("id", libraryId);
                using var reader = command.ExecuteReader();
                reader.Read();
                return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetBoolean(1));
            }
            catch (Exception exception) when (exception is NpgsqlException or System.Net.Sockets.SocketException or TimeoutException && DateTimeOffset.UtcNow + delay < until)
            {
                Thread.Sleep(delay);
                delay = TimeSpan.FromSeconds(Math.Min(10, delay.TotalSeconds * 2));
            }
        }
    }

    private static void Record(NpgsqlDataSource source, Guid libraryId, string store)
    {
        using var connection = source.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using (var command = new NpgsqlCommand("select pg_advisory_xact_lock(@key)", connection, transaction))
        {
            command.Parameters.AddWithValue("key", LibraryMirror.LockKey);
            command.ExecuteNonQuery();
        }
        using (var command = new NpgsqlCommand("""
            update library set store = @store, cutover_at = case when @store = 'database' then now() else null end where id = @id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("store", store);
            command.Parameters.AddWithValue("id", libraryId);
            if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("The database has no record of this library.");
        }
        transaction.Commit();
    }

    // A database that can't be reached can't say; the operation ID is then treated as unused, which only matters for an
    // ID the database store took, and the file store refuses one it took itself either way.
    private static (BulkPreview Preview, string State)? EarlierBulk(NpgsqlDataSource source, Guid id, ILogger logger)
    {
        try { return DatabaseLibraryStore.EarlierBulkOperation(source, id); }
        catch (Exception exception) when (exception is NpgsqlException or System.Net.Sockets.SocketException or TimeoutException)
        {
            logger.LogWarning("Couldn't check the database for an earlier bulk operation {Id}: {Reason}", id, exception.Message);
            return null;
        }
    }

    internal static IReadOnlyList<LibraryEntry> ListAll(ILibraryStore library, string folder)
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
}

/// <summary>
/// While the database serves: every minute, takes in any outside change to the files still waiting, then runs the export
/// check for notes, folders and comments, so a change whose write-through failed reaches the files (and Git) soon.
/// </summary>
public sealed class ExportCheckService(LibraryServing serving, ILogger<ExportCheckService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private readonly Lock gate = new();
    private StoreStatus status = new(serving.Store, serving.Detail, null, null, null, 0, 0);

    public StoreStatus Status { get { lock (gate) return status; } }

    public StoreStatus RunOnce()
    {
        if (serving is not { DatabaseStore: { } store, DatabaseComments: { } comments, Import: { } import })
            return Status;
        if (!import.Settle(logger))
        {
            Set(Status with { Detail = "Changes made to the files outside Slate are waiting to be taken into the database; the export check waits for them." });
            return Status;
        }
        var notes = store.VerifyExport();
        var threads = comments.VerifyFiles();
        if (notes.Failed > 0 || threads.Failed > 0)
            logger.LogWarning("The export check couldn't repair {Notes} notes or folders and {Comments} comment files.", notes.Failed, threads.Failed);
        Set(new(serving.Store, serving.Detail, Trim(notes), Trim(threads), DateTimeOffset.UtcNow, store.ExportFailures, comments.ExportFailures));
        return Status;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!serving.ServesDatabase) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(Interval, stoppingToken); } catch (OperationCanceledException) { return; }
            try { RunOnce(); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "The export check failed; it runs again in a minute.");
                Set(Status with { Detail = "The last export check couldn't run: " + (LibraryCutover.Unchecked(exception) ? exception.Message : "the server log has the details.") });
            }
        }
    }

    private static ExportCheck Trim(ExportCheck check) => check with { Extra = [.. check.Extra.Take(LibraryMirror.MaxExamples)] };

    private void Set(StoreStatus value) { lock (gate) status = value; }
}

/// <summary>
/// Which store serves, why it isn't the configured one if it isn't, and while the database serves, the last export
/// check and how many write-throughs have failed since startup.
/// </summary>
public sealed record StoreStatus(string Serving, string? Detail, ExportCheck? Notes, ExportCheck? Comments, DateTimeOffset? CheckedAt, long NoteExportFailures, long CommentExportFailures);
