using Npgsql;
using Nightshift.Queue;
using Testcontainers.PostgreSql;

namespace Nightshift.Dispatch.Tests;

/// <summary>One Postgres container for every Docker-category test. Each test gets its own migrated database.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    // postgres:17 pinned by digest, like every image in this project.
    private const string Image = "postgres:17@sha256:97fb53376be3e4fb1a8a61421daa69dcc3bf2fa39bda3259f5245f9a455af1a9";

    private PostgreSqlContainer? _container;

    public async Task InitializeAsync()
    {
        if (!DockerAvailability.IsAvailable)
        {
            return;
        }

        _container = new PostgreSqlBuilder(Image).WithCommand("-c", "max_connections=400").Build();
        await _container.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    public async Task<QueueDb> CreateDatabaseAsync()
    {
        var container = _container ?? throw new InvalidOperationException("Docker is not available");
        var name = $"t_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(container.GetConnectionString()))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", admin);
            await create.ExecuteNonQueryAsync();
        }

        var connectionString = new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Database = name, Pooling = true, MaxPoolSize = 40 }.ConnectionString;
        QueueMigrator.Migrate(connectionString);
        return new QueueDb(connectionString);
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresTests : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}

/// <summary>A migrated scratch database with a queue on it.</summary>
public sealed class QueueDb : IAsyncDisposable
{
    public QueueDb(string connectionString)
    {
        ConnectionString = connectionString;
        DataSource = NpgsqlDataSource.Create(connectionString);
        Queue = new ShiftQueue(DataSource);
    }

    public string ConnectionString { get; }

    public NpgsqlDataSource DataSource { get; }

    public ShiftQueue Queue { get; }

    public async Task ExecAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = DataSource.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = DataSource.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return (T)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Makes a lease look expired, as if the Dispatcher holding it had died.</summary>
    public Task ExpireLeaseAsync(Guid id) =>
        ExecAsync("UPDATE shifts SET lease_until = now() - interval '5 seconds' WHERE id = @id", ("id", id));

    /// <summary>Lets a delayed (backed-off or rate-limited) shift be claimed now.</summary>
    public Task MakeClaimableNowAsync(Guid id) =>
        ExecAsync("UPDATE shifts SET not_before = now() - interval '1 second' WHERE id = @id", ("id", id));

    public async ValueTask DisposeAsync()
    {
        await DataSource.DisposeAsync();

        // Every test has its own database, so its pool is never reused: close the idle connections now, or the
        // hundreds of finished tests would hold a connection each and exhaust the server.
        NpgsqlConnection.ClearAllPools();
    }
}
