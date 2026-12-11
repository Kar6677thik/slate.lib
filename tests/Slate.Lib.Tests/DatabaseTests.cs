using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Slate.Lib.Api.Database;
using Xunit;

namespace Slate.Lib.Tests;

/// <summary>
/// A throwaway database on the server named by SLATE_TEST_POSTGRES (a connection string for a role that may
/// create databases). Tests that need Postgres return early when it is not set, so the default suite needs none.
/// </summary>
public sealed class TestDatabase : IAsyncDisposable
{
    private readonly string admin;
    public string Name { get; } = "slate_test_" + Guid.NewGuid().ToString("N")[..12];
    public NpgsqlDataSource Source { get; }
    public string ConnectionString { get; }

    private TestDatabase(string admin)
    {
        this.admin = admin;
        ConnectionString = new NpgsqlConnectionStringBuilder(admin) { Database = Name, Pooling = false }.ConnectionString;
        Source = NpgsqlDataSource.Create(ConnectionString);
    }

    public static string? Server => Environment.GetEnvironmentVariable("SLATE_TEST_POSTGRES") is { Length: > 0 } value ? value : null;

    public static async Task<TestDatabase> CreateAsync()
    {
        var database = new TestDatabase(Server!);
        await using var connection = new NpgsqlConnection(database.admin);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"create database {database.Name}", connection);
        await command.ExecuteNonQueryAsync();
        return database;
    }

    public async Task<T?> ScalarAsync<T>(string sql)
    {
        await using var command = Source.CreateCommand(sql);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default : (T)value;
    }

    public async Task<IReadOnlyList<T>> ListAsync<T>(string sql)
    {
        await using var command = Source.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync();
        var values = new List<T>();
        while (await reader.ReadAsync()) values.Add(reader.GetFieldValue<T>(0));
        return values;
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var command = Source.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Source.DisposeAsync();
        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"drop database if exists {Name} with (force)", connection);
        await command.ExecuteNonQueryAsync();
    }
}

public sealed class DatabaseTests
{
    [Fact]
    public void MigrationsAreEmbeddedAndNumberedInOrder()
    {
        Assert.NotEmpty(DatabaseMigrator.Migrations);
        Assert.Equal(Enumerable.Range(1, DatabaseMigrator.Migrations.Count), DatabaseMigrator.Migrations.Select(m => m.Version));
        Assert.Equal("library", DatabaseMigrator.Migrations[0].Name);
    }

    [Fact]
    public void WithoutAConnectionStringTheDatabaseIsOff()
    {
        var database = new SlateDatabase(null);
        Assert.False(database.Configured);
        Assert.Equal("NotConfigured", database.Status.State);
    }

    [Fact]
    public async Task MigratingTwiceOrConcurrentlyAppliesEachMigrationOnce()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        var versions = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => DatabaseMigrator.MigrateAsync(db.Source)));
        Assert.All(versions, v => Assert.Equal(DatabaseMigrator.LatestVersion, v));
        Assert.Equal(DatabaseMigrator.LatestVersion, await DatabaseMigrator.MigrateAsync(db.Source));
        Assert.Equal((long)DatabaseMigrator.LatestVersion, await db.ScalarAsync<long>("select count(*) from schema_migrations"));
        foreach (var table in new[] { "library", "folders", "items", "item_versions", "comment_threads", "comments", "shares", "notifications", "devices", "assets", "item_assets" })
            Assert.True(await db.ScalarAsync<bool>($"select to_regclass('public.{table}') is not null"), table);
    }

    [Fact]
    public async Task ANewerSchemaIsRefusedRatherThanTouched()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        await db.ExecuteAsync($"insert into schema_migrations (version, name) values ({DatabaseMigrator.LatestVersion + 1}, 'future')");
        var refused = await Assert.ThrowsAsync<DatabaseSchemaTooNewException>(() => DatabaseMigrator.MigrateAsync(db.Source));
        Assert.Equal(DatabaseMigrator.LatestVersion + 1, refused.Found);

        await using var database = new SlateDatabase(db.ConnectionString);
        var service = new DatabaseStartupService(database, NullLogger<DatabaseStartupService>.Instance);
        await service.StartAsync(CancellationToken.None);
        await (service.ExecuteTask ?? Task.CompletedTask);
        Assert.Equal("Incompatible", database.Status.State);
        Assert.Equal(DatabaseMigrator.LatestVersion + 1, database.Status.SchemaVersion);
    }

    [Fact]
    public async Task ItemsKeepUniquePathsTheirFolderSearchAndHistory()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await DatabaseMigrator.MigrateAsync(db.Source);
        var id = Guid.NewGuid();
        await db.ExecuteAsync($$"""
            insert into items (id, kind, path, title, body, front_matter)
            values ('{{id}}', 'note', 'Science/Databases/Write-ahead log.md', 'Write-ahead log', 'Postgres records durable changes before applying them.', '{"tags":["databases"]}');
            insert into item_versions (item_id, revision, path, title, body, front_matter)
            values ('{{id}}', 1, 'Science/Databases/Write-ahead log.md', 'Write-ahead log', 'first draft', '{}');
            insert into comment_threads (id, item_id, anchor, status, created_at, updated_at)
            values (gen_random_uuid(), '{{id}}', '{"kind":"page"}', 'open', now(), now());
            """);

        Assert.Equal("Science/Databases", await db.ScalarAsync<string>($"select folder from items where id = '{id}'"));
        Assert.Equal("", await db.ScalarAsync<string>("insert into items (id, kind, path, title) values (gen_random_uuid(), 'note', 'Top.md', 'Top') returning folder"));
        Assert.Equal(id, await db.ScalarAsync<Guid>("select id from items where search @@ websearch_to_tsquery('english', 'durable change')"));
        Assert.Equal(id, await db.ScalarAsync<Guid>("select id from items where front_matter -> 'tags' ? 'databases'"));

        var duplicate = await Assert.ThrowsAsync<PostgresException>(() =>
            db.ExecuteAsync("insert into items (id, kind, path, title) values (gen_random_uuid(), 'note', 'science/databases/WRITE-AHEAD LOG.md', 'Copy')"));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
        await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("insert into items (id, kind, path, title) values (gen_random_uuid(), 'note', '/rooted.md', 'Bad')"));
        await Assert.ThrowsAsync<PostgresException>(() => db.ExecuteAsync("insert into items (id, kind, path, title) values (gen_random_uuid(), 'poster', 'x.md', 'Bad')"));

        // Deleting an item keeps its versions and comment threads (migration 0003): a deleted note can be recovered.
        await db.ExecuteAsync($"delete from items where id = '{id}'");
        Assert.Equal(0L, await db.ScalarAsync<long>($"select count(*) from items where id = '{id}'"));
        Assert.Equal(1L, await db.ScalarAsync<long>("select count(*) from item_versions"));
        Assert.Equal(1L, await db.ScalarAsync<long>("select count(*) from comment_threads"));
    }

    [Fact]
    public async Task StartupMigratesAndReportsReady()
    {
        if (TestDatabase.Server is null) return;
        await using var db = await TestDatabase.CreateAsync();
        await using var database = new SlateDatabase(db.ConnectionString);
        var service = new DatabaseStartupService(database, NullLogger<DatabaseStartupService>.Instance);
        await service.StartAsync(CancellationToken.None);
        await (service.ExecuteTask ?? Task.CompletedTask);
        Assert.Equal("Ready", database.Status.State);
        Assert.Equal(DatabaseMigrator.LatestVersion, database.Status.SchemaVersion);
    }

    [Fact]
    public async Task AnUnreachableDatabaseIsReportedWithoutStoppingStartup()
    {
        await using var database = new SlateDatabase("Host=127.0.0.1;Port=1;Timeout=1;Database=none;Username=none");
        var service = new DatabaseStartupService(database, NullLogger<DatabaseStartupService>.Instance);
        using var stop = new CancellationTokenSource();
        await service.StartAsync(stop.Token);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (database.Status.State != "Unavailable" && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.Equal("Unavailable", database.Status.State);
        await service.StopAsync(CancellationToken.None);
    }
}
