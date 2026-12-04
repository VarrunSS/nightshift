using System.Reflection;
using DbUp;
using DbUp.Engine;
using Npgsql;

namespace Nightshift.Queue;

/// <summary>Applies the embedded <c>Migrations/*.sql</c> with DbUp. Safe to run on every start.</summary>
public static class QueueMigrator
{
    // The Dispatcher and the Api both migrate on start, and DbUp does not lock: whoever holds this session lock goes first.
    private const long MigrationLockKey = 0x4E53_4846_4D31; // "NSHFM1"

    /// <summary>The names the embedded migrations are recorded under in <c>schemaversions</c>, in order.</summary>
    public static IReadOnlyList<string> ScriptNames() =>
        [.. Assembly.GetExecutingAssembly().GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

    /// <exception cref="InvalidOperationException">A migration failed; the message says which.</exception>
    public static void Migrate(string connectionString, bool createDatabase = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        if (createDatabase)
        {
            EnsureDatabase.For.PostgresqlDatabase(connectionString);
        }

        // A connection of its own, outside the pool: a pooled connection would go back to the pool still holding the lock.
        var lockString = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
        using var lockConnection = new NpgsqlConnection(lockString);
        lockConnection.Open();
        using (var take = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", lockConnection))
        {
            take.Parameters.AddWithValue("key", MigrationLockKey);
            take.ExecuteNonQuery();
        }

        try
        {
            Upgrade(connectionString);
        }
        finally
        {
            // Closing the connection would release it too; being explicit keeps it right if that ever changes.
            using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", lockConnection);
            release.Parameters.AddWithValue("key", MigrationLockKey);
            release.ExecuteNonQuery();
        }
    }

    private static void Upgrade(string connectionString)
    {
        var upgrader = DeployChanges.To
            .PostgresqlDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(Assembly.GetExecutingAssembly(), name => name.EndsWith(".sql", StringComparison.Ordinal))
            .WithTransactionPerScript()
            .LogToNowhere()
            .Build();
        DatabaseUpgradeResult result = upgrader.PerformUpgrade();
        if (!result.Successful)
        {
            throw new InvalidOperationException(
                $"queue migration {result.ErrorScript?.Name ?? "?"} failed: {result.Error?.Message}", result.Error);
        }
    }
}
