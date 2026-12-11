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
    public DatabaseShareFile? DatabaseShares { get; init; }
    public DatabaseNotificationFile? DatabaseNotifications { get; init; }
    public FileImport? Import { get; init; }
    /// <summary>Why the store serving isn't the one configured, if it isn't. Stays until the next start.</summary>
    public string? Detail { get; init; }
    /// <summary>What stopped the startup export check, if anything; the next export check that runs clears it.</summary>
    public string? Problem { get; init; }
    /// <summary>The startup export check, when it ran.</summary>
    public (ExportCheck Notes, ExportCheck Comments, DateTimeOffset At)? StartupCheck { get; init; }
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

    /// <summary>
    /// The comment storage's own lock. The import holds it from reading the comment files to committing, so a comment
    /// saved meanwhile can't be undone by the older copy the import read.
    /// </summary>
    public Lock? CommentLock { get; set; }

    /// <summary>
    /// Before a Git import is taken in, writes to the files the changes the database holds that they missed, leaving
    /// alone the paths given (Git's changes, which are what's taken in there); false if any still couldn't be written.
    /// The import then waits, since it would take the stale file in over the database's newer value.
    /// </summary>
    public Func<IReadOnlySet<string>, bool>? CatchUp { get; set; }

    public void Run() => Run(null);

    /// <param name="leave">The paths a Git import changed. They're kept in the marker, so an import that has to wait
    /// still leaves them alone when it's retried.</param>
    // Under the writer lock, so no change commits to the database between the files being read and the import landing.
    public void Run(IReadOnlyCollection<string>? leave) => files.WithWriterLock(() =>
    {
        if (CommentLock is { } held)
            lock (held) Import(leave);
        else Import(leave);
        return 0;
    });

    private void Import(IReadOnlyCollection<string>? leave)
    {
        // An import already waiting keeps the paths it had to leave alone, along with these.
        var left = Left() is { } earlier ? new HashSet<string>(earlier.Concat(leave ?? []), StringComparer.Ordinal)
            : leave is null ? null : new HashSet<string>(leave, StringComparer.Ordinal);
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        var lines = new List<string> { DateTimeOffset.UtcNow.ToString("O") };
        if (left is not null) { lines.Add(LeaveHeader); lines.AddRange(left.Order(StringComparer.Ordinal)); }
        File.WriteAllLines(marker, lines);
        if (left is not null && CatchUp is { } catchUp && !catchUp(left))
            throw new LibraryConflictException("Changes saved in the library that its files missed couldn't be written to them yet, so the files' outside " +
                "changes wait to be taken in; the export check tries again every minute.");
        LibraryMirror.SyncAsync(source, files.Snapshot(), assets.All().Assets, default, comments.All(), importing: true).GetAwaiter().GetResult();
        File.Delete(marker);
    }

    private const string LeaveHeader = "leave:";

    // The paths a waiting Git import has to leave alone, from its marker; null when none is waiting or it wasn't Git's.
    private IReadOnlyList<string>? Left()
    {
        if (!Pending) return null;
        var lines = File.ReadAllLines(marker);
        var at = Array.IndexOf(lines, LeaveHeader);
        return at < 0 ? null : lines[(at + 1)..].Where(line => line.Length > 0).ToArray();
    }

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

/// <summary>The server state files that move into the database with the library (step 10): share links and the activity feed.</summary>
public sealed record ServerStateFiles(string Shares, string Notifications);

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
        TimeSpan? patience = null, ServerStateFiles? state = null)
    {
        wanted = string.IsNullOrWhiteSpace(wanted) ? LibraryServing.Files : wanted.Trim().ToLowerInvariant();
        if (wanted is not (LibraryServing.Files or LibraryServing.Database))
            throw new InvalidOperationException("Library:Store must be files or database.");
        LibraryServing ServeFiles(string? detail = null) => new() { Store = LibraryServing.Files, Library = files, Detail = detail };
        // Beside the library, never in Git: the database served it when last known. Without the database to say otherwise,
        // the files can't be trusted to hold its latest changes.
        var serves = Path.Combine(paths.Root, ".slate", "database-serves");
        if (database.Source is not { } source)
        {
            if (wanted == LibraryServing.Database) throw new InvalidOperationException("Library:Store is database, but Database:ConnectionString is not set.");
            // A connection string that went missing (a Secret not mounted, say) mustn't hand the library to stale files.
            if (File.Exists(serves))
                throw new InvalidOperationException("The library database served the library last, but Database:ConnectionString is not set, so the files " +
                    "can't be brought up to date from it and can't serve yet. Set the connection string; switching back to the files then runs as usual.");
            return ServeFiles();
        }

        string? stored;
        bool hadBulk;
        try { (stored, hadBulk) = Recorded(source, files.LibraryId, patience ?? (wanted == LibraryServing.Database ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(10))); }
        catch (Exception exception) when (wanted == LibraryServing.Files)
        {
            if (File.Exists(serves))
                throw new InvalidOperationException("The library database served the library last, and it can't be reached to bring the files up to date, " +
                    "so the files can't serve yet: they may be missing its latest changes. Start again once the database is back.", exception);
            logger.LogWarning("The library database couldn't be reached, so whether it served the library last couldn't be checked; the files serve: {Reason}", exception.Message);
            return ServeFiles();
        }
        // Only this library's own record counts: a database holding another library answers for none of its operations.
        if (hadBulk && stored is not null) files.EarlierBulkOperations = id => EarlierBulk(source, id, logger);

        var comments = new CommentFiles(paths, git);
        var import = new FileImport(source, paths, files, assets, comments);
        var store = new DatabaseLibraryStore(source, paths, files, import.Run, assets);
        var databaseComments = new DatabaseCommentFiles(source, comments);
        import.CommentLock = databaseComments.Lock;
        store.Comments = databaseComments;
        store.GitImport = import.Run;
        import.CatchUp = store.CatchUpBeforeImport;
        // Share links and the activity feed move with the library when their files are named (the API always names them).
        var shares = state is null ? null : new DatabaseShareFile(source, new ShareFile(state.Shares));
        var notifications = state is null ? null : new DatabaseNotificationFile(source, new NotificationFile(state.Notifications));
        if (shares is not null)
        {
            store.SharesInDatabase = true;
            store.SharesClosed = () =>
            {
                try { shares?.VerifyFile(); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { } // The export check tries again.
            };
        }
        void MarkServes()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(serves)!);
            File.WriteAllText(serves, DateTimeOffset.UtcNow.ToString("O"));
        }
        // A marker that can't be written fails startup: the files must not serve once the database may have served.
        LibraryServing ServeDatabase(string? detail = null, string? problem = null, (ExportCheck, ExportCheck, DateTimeOffset)? check = null)
        {
            MarkServes();
            return new()
            {
                Store = LibraryServing.Database, Library = store, DatabaseStore = store, DatabaseComments = databaseComments, Import = import, Detail = detail,
                Problem = problem, StartupCheck = check, DatabaseShares = shares, DatabaseNotifications = notifications,
            };
        }
        // Brings the share link and feed files up to date from the database; how many it rewrote.
        int VerifyState() => (shares?.VerifyFile() == true ? 1 : 0) + (notifications?.VerifyFile() == true ? 1 : 0);

        if (wanted == LibraryServing.Database && stored == LibraryServing.Database)
        {
            // A library the database served before share links and the feed moved has them only in their files: they're
            // copied in once, before anything compares the two (which would write the empty tables over the files).
            string? stateProblem = null;
            if (state is not null)
            {
                try
                {
                    if (!StateMoved(source, files.LibraryId))
                    {
                        stateProblem = MoveState(state, shares!, notifications!);
                        if (stateProblem is null) MarkStateMoved(source, files.LibraryId);
                    }
                }
                catch (Exception exception) when (Unchecked(exception) || exception is System.Text.Json.JsonException)
                {
                    stateProblem = exception.Message;
                }
                if (stateProblem is not null)
                {
                    // Their files keep serving them until a later start can copy them in.
                    logger.LogCritical("Share links and notifications couldn't be copied into the database, so their files keep them: {Reason}", stateProblem);
                    shares = null;
                    notifications = null;
                    store.SharesInDatabase = false;
                    store.SharesClosed = null;
                }
            }
            // The library is served whatever the check finds; a file it can't read only stops the check until it's fixed.
            try
            {
                if (CheckFiles(files, import, store, databaseComments, logger) is not var (notes, threads))
                    return ServeDatabase(problem: "Changes made to the files outside Slate are waiting to be taken into the database; the export check waits for them.");
                var rewrittenState = VerifyState();
                logger.LogInformation("The database serves the library. Startup export check: {Notes}; comments: {Comments}; server state files rewritten: {State}.",
                    Describe(notes), Describe(threads), rewrittenState);
                return ServeDatabase(check: (notes, threads, DateTimeOffset.UtcNow));
            }
            catch (Exception exception) when (Unchecked(exception))
            {
                logger.LogWarning(exception, "The startup export check couldn't run; the database serves, and the check tries again every minute.");
                return ServeDatabase(problem: "The export check couldn't read the files: " + exception.Message);
            }
        }

        if (wanted == LibraryServing.Database)
        {
            var recorded = false;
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
                if (state is not null && MoveState(state, shares!, notifications!) is { } stateReason)
                {
                    var reason = "The first switch to the database was refused: " + stateReason + " The files serve.";
                    logger.LogCritical("{Reason}", reason);
                    return ServeFiles(reason);
                }
                if (state is not null) MarkStateMoved(source, files.LibraryId);
                // The copies were just compared and match, so neither store has anything still to write to the files.
                store.Verified();
                databaseComments.Verified();
                // Marked before the database records it, so a marker that can't be written leaves nothing switched.
                MarkServes();
                Record(source, files.LibraryId, LibraryServing.Database);
                recorded = true;
                files.EarlierBulkOperations = null;
                logger.LogWarning("The library switched to the database: {Notes} notes, {Folders} folders and {Reads} reads checked against the files.", snapshot.Notes.Count, snapshot.Folders.Count, reads);
                return ServeDatabase();
            }
            catch (Exception exception) when (Unchecked(exception) && !recorded)
            {
                // A comment file or note that can't be read, or the database failing partway: nothing switched.
                try { File.Delete(serves); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { logger.LogWarning("The marker {Path} couldn't be removed: {Reason}", serves, cleanup.Message); }
                var reason = "The first switch to the database was refused: " + exception.Message + " The files serve.";
                logger.LogCritical(exception, "{Reason}", reason);
                return ServeFiles(reason);
            }
        }

        if (stored == LibraryServing.Database)
        {
            ExportCheck notes, threads;
            try
            {
                if (CheckFiles(files, import, store, databaseComments, logger) is not var (checkedNotes, checkedThreads))
                    return ServeDatabase("Switching back to the files was refused: changes made to the files outside Slate are still waiting to be taken into the database. The database serves.");
                (notes, threads) = (checkedNotes, checkedThreads);
                VerifyState();
            }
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
            File.Delete(serves);
            files.EarlierBulkOperations ??= id => EarlierBulk(source, id, logger);
            logger.LogWarning("The library switched back to the files, brought up to date from the database: {Notes}; comments: {Comments}.", Describe(notes), Describe(threads));
            return ServeFiles();
        }
        File.Delete(serves);
        return ServeFiles();
    }

    /// <summary>
    /// Takes in any outside change to the files still waiting, then brings the files up to date from the database, all
    /// under the writer lock, so no outside change can arrive between the two and be written over. Null when the
    /// waiting change still can't be taken in (the files are then left as they are).
    /// </summary>
    internal static (ExportCheck Notes, ExportCheck Comments)? CheckFiles(LibraryStore files, FileImport import, DatabaseLibraryStore store, DatabaseCommentFiles comments, ILogger logger) =>
        files.WithWriterLock<(ExportCheck, ExportCheck)?>(() => import.Settle(logger) ? (store.VerifyExport(), comments.VerifyFiles()) : null);

    private static bool StateMoved(NpgsqlDataSource source, Guid libraryId)
    {
        using var connection = source.OpenConnection();
        using var command = new NpgsqlCommand("select state_moved_at is not null from library where id = @id", connection);
        command.Parameters.AddWithValue("id", libraryId);
        return command.ExecuteScalar() is true;
    }

    private static void MarkStateMoved(NpgsqlDataSource source, Guid libraryId)
    {
        using var connection = source.OpenConnection();
        using var command = new NpgsqlCommand("update library set state_moved_at = now() where id = @id", connection);
        command.Parameters.AddWithValue("id", libraryId);
        command.ExecuteNonQuery();
    }

    // Copies the share links and the feed into the database, then reads them back: null if they match the files, or why not.
    private static string? MoveState(ServerStateFiles state, DatabaseShareFile shares, DatabaseNotificationFile notifications)
    {
        ShareDocument links;
        try
        {
            links = new ShareFile(state.Shares).Read() ?? new(1, []);
            if (links is not { SchemaVersion: 1, Shares: not null }) return "the share link file has an unsupported schema.";
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return "the share link file can't be read (" + exception.Message + ").";
        }
        // Links a folder change closed whose closing only reached the side file are closed in the copy too.
        var closingFile = Path.GetFullPath(state.Shares) + ".closing";
        if (File.Exists(closingFile))
        {
            var closing = File.ReadAllLines(closingFile).Select(line => Guid.TryParse(line, out var id) ? id : Guid.Empty).ToHashSet();
            var at = NoteShareStore.Microseconds(DateTimeOffset.UtcNow);
            links = links with { Shares = [.. links.Shares.Select(s => closing.Contains(s.Id) && s.RevokedAt is null ? s with { RevokedAt = at } : s)] };
        }
        var feed = new NotificationFile(state.Notifications).Read();
        shares.Replace(links);
        notifications.Replace(feed);
        if (!DatabaseShareFile.Same(shares.Read(), links)) return "the share links copied into the database don't match their file.";
        if (!DatabaseNotificationFile.Same(notifications.Read(), feed)) return "the notifications copied into the database don't match their file.";
        return null;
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
            // Each try, the migration lock included, gets only the time left.
            var left = until - DateTimeOffset.UtcNow;
            if (left <= TimeSpan.Zero) throw new TimeoutException("The library database didn't answer in time.");
            using var deadline = new CancellationTokenSource(left);
            try
            {
                DatabaseMigrator.MigrateAsync(source, deadline.Token).GetAwaiter().GetResult();
                using var command = source.CreateCommand("select (select store from library where id = @id), exists (select 1 from bulk_operations)");
                command.Parameters.AddWithValue("id", libraryId);
                using var reader = command.ExecuteReaderAsync(deadline.Token).GetAwaiter().GetResult();
                reader.Read();
                return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetBoolean(1));
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                throw new TimeoutException("The library database didn't answer in time.");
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

    // A database that can't be reached can't say whether it took the operation ID, so the request fails (503) rather
    // than treating the ID as unused: a new operation under it would hide the earlier one for good.
    private static (BulkPreview Preview, string State)? EarlierBulk(NpgsqlDataSource source, Guid id, ILogger logger)
    {
        try { return DatabaseLibraryStore.EarlierBulkOperation(source, id); }
        catch (Exception exception) when (exception is NpgsqlException or System.Net.Sockets.SocketException or TimeoutException)
        {
            logger.LogWarning("Couldn't check the database for an earlier bulk operation {Id}: {Reason}", id, exception.Message);
            throw new InvalidOperationException("The library database couldn't be reached to check this bulk operation; try again shortly.", exception);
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
    private StoreStatus status = new(serving.Store, serving.Detail ?? serving.Problem,
        serving.StartupCheck is { } check ? Trim(check.Notes) : null, serving.StartupCheck is { } startup ? Trim(startup.Comments) : null,
        serving.StartupCheck?.At, 0, 0);

    public StoreStatus Status { get { lock (gate) return status; } }

    public StoreStatus RunOnce()
    {
        if (serving is not { DatabaseStore: { } store, DatabaseComments: { } comments, Import: { } import })
            return Status;
        if (LibraryCutover.CheckFiles(store.Files, import, store, comments, logger) is not var (notes, threads))
        {
            Set(Status with { Detail = "Changes made to the files outside Slate are waiting to be taken into the database; the export check waits for them." });
            return Status;
        }
        serving.DatabaseShares?.VerifyFile();
        serving.DatabaseNotifications?.VerifyFile();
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
