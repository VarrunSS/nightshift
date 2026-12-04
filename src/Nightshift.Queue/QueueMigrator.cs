using System.Reflection;
using DbUp;
using DbUp.Engine;

namespace Nightshift.Queue;

/// <summary>Applies the embedded <c>Migrations/*.sql</c> with DbUp. Safe to run on every start.</summary>
public static class QueueMigrator
{
    /// <exception cref="InvalidOperationException">A migration failed; the message says which.</exception>
    public static void Migrate(string connectionString, bool createDatabase = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        if (createDatabase)
        {
            EnsureDatabase.For.PostgresqlDatabase(connectionString);
        }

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
