using System.Reflection;
using Npgsql;

namespace Slate.Lib.Api.Database;

/// <summary>The library database's current condition, as the API reports it.</summary>
public sealed record DatabaseStatus(string State, int SchemaVersion, int LatestSchemaVersion, DateTimeOffset? MigratedAt, string? Detail, MirrorStatus? Mirror = null, StoreStatus? Store = null);

/// <summary>
/// The connection to the Postgres library database. While the Markdown library is still canonical
/// (see docs/STORAGE.md), the database is optional: without a connection string nothing here runs,
/// and an unreachable database never stops the API from serving notes.
/// </summary>
public sealed class SlateDatabase : IAsyncDisposable
{
    private readonly Lock gate = new();
    private DatabaseStatus status;

    public SlateDatabase(string? connectionString)
    {
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = "slate-api" };
            Source = NpgsqlDataSource.Create(builder.ConnectionString);
        }
        status = new(Source is null ? "NotConfigured" : "Starting", 0, DatabaseMigrator.LatestVersion, null, null);
    }

    public NpgsqlDataSource? Source { get; }
    public bool Configured => Source is not null;
    public DatabaseStatus Status { get { lock (gate) return status; } }

    internal void SetStatus(DatabaseStatus value) { lock (gate) status = value; }

    public async ValueTask DisposeAsync()
    {
        if (Source is not null) await Source.DisposeAsync();
    }
}

/// <summary>The database was migrated by a newer Slate build than this one.</summary>
public sealed class DatabaseSchemaTooNewException(int found, int supported)
    : InvalidOperationException($"The database schema (version {found}) is newer than this Slate build (version {supported}).")
{
    /// <summary>The schema version recorded in the database.</summary>
    public int Found { get; } = found;
}

/// <summary>Applies the embedded SQL migrations in order, once each, under a database-wide lock.</summary>
public static class DatabaseMigrator
{
    // Any constant works; it only has to be the same for every Slate process sharing the database.
    private const long LockKey = 0x534C_4154_4501;

    public sealed record Migration(int Version, string Name, string Sql);

    public static IReadOnlyList<Migration> Migrations { get; } = Load();
    public static int LatestVersion => Migrations.Count == 0 ? 0 : Migrations[^1].Version;

    /// <summary>Brings the schema up to date and returns its version.</summary>
    public static async Task<int> MigrateAsync(NpgsqlDataSource source, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await Execute(connection, "select pg_advisory_lock(@key)", cancellationToken, ("key", LockKey));
        try
        {
            await Execute(connection, """
                create table if not exists schema_migrations (
                    version int primary key,
                    name text not null,
                    applied_at timestamptz not null default now())
                """, cancellationToken);
            var applied = new HashSet<int>();
            await using (var command = new NpgsqlCommand("select version from schema_migrations", connection))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                while (await reader.ReadAsync(cancellationToken)) applied.Add(reader.GetInt32(0));
            if (applied.Count > 0 && applied.Max() > LatestVersion)
                throw new DatabaseSchemaTooNewException(applied.Max(), LatestVersion);

            foreach (var migration in Migrations.Where(m => !applied.Contains(m.Version)))
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await using (var command = new NpgsqlCommand(migration.Sql, connection, transaction))
                    await command.ExecuteNonQueryAsync(cancellationToken);
                await using (var record = new NpgsqlCommand("insert into schema_migrations (version, name) values (@version, @name)", connection, transaction))
                {
                    record.Parameters.AddWithValue("version", migration.Version);
                    record.Parameters.AddWithValue("name", migration.Name);
                    await record.ExecuteNonQueryAsync(cancellationToken);
                }
                await transaction.CommitAsync(cancellationToken);
            }
            return LatestVersion;
        }
        finally
        {
            await Execute(connection, "select pg_advisory_unlock(@key)", CancellationToken.None, ("key", LockKey));
        }
    }

    private static async Task Execute(NpgsqlConnection connection, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static List<Migration> Load()
    {
        var assembly = typeof(DatabaseMigrator).Assembly;
        var result = new List<Migration>();
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith("migrations/", StringComparison.Ordinal)))
        {
            var name = Path.GetFileNameWithoutExtension(resource["migrations/".Length..]);
            var separator = name.IndexOf('_');
            if (separator <= 0 || !int.TryParse(name[..separator], out var version))
                throw new InvalidDataException($"Migration '{resource}' must be named NNNN_description.sql.");
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            result.Add(new(version, name[(separator + 1)..], reader.ReadToEnd()));
        }
        result.Sort((a, b) => a.Version.CompareTo(b.Version));
        for (var i = 0; i < result.Count; i++)
            if (result[i].Version != i + 1) throw new InvalidDataException("Migrations must be numbered 1, 2, 3, … without gaps.");
        return result;
    }
}

/// <summary>Migrates the database in the background at startup, retrying while it is unreachable.</summary>
public sealed class DatabaseStartupService(SlateDatabase database, ILogger<DatabaseStartupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (database.Source is null) return;
        var delay = TimeSpan.FromSeconds(2);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var version = await DatabaseMigrator.MigrateAsync(database.Source, stoppingToken);
                database.SetStatus(new("Ready", version, DatabaseMigrator.LatestVersion, DateTimeOffset.UtcNow, null));
                logger.LogInformation("Library database is at schema version {Version}.", version);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (DatabaseSchemaTooNewException exception)
            {
                database.SetStatus(new("Incompatible", exception.Found, DatabaseMigrator.LatestVersion, null, exception.Message));
                logger.LogError("Library database is incompatible: {Reason}", exception.Message);
                return;
            }
            catch (Exception exception)
            {
                database.SetStatus(new("Unavailable", 0, DatabaseMigrator.LatestVersion, null, exception.Message));
                logger.LogWarning("Library database is unavailable; retrying in {Delay}: {Reason}", delay, exception.Message);
                try { await Task.Delay(delay, stoppingToken); } catch (OperationCanceledException) { return; }
                delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 2));
            }
        }
    }
}
