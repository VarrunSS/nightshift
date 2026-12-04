using Nightshift.Queue;

namespace Nightshift.Api;

/// <summary>
/// Applies the queue migrations before the listeners open (the Dispatcher does the same; the migrator takes a database
/// lock, so the two starting together is safe), and prunes webhook delivery ids older than the retention.
/// </summary>
public sealed partial class ApiMigrationRunner(ApiOptions options, IConfiguration configuration, ILogger<ApiMigrationRunner> log) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        QueueMigrator.Migrate(ApiDatabase.ConnectionString(configuration));
        LogMigrated(log, options.DeliveryRetention.TotalDays);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "Queue migrations are up to date; webhook delivery ids are kept {Days} days")]
    private static partial void LogMigrated(ILogger logger, double days);
}

/// <summary>Deletes delivery ids older than the retention, once at start and then hourly.</summary>
public sealed partial class DeliveryPruner(IWebhookDeliveries deliveries, ApiOptions options, ILogger<DeliveryPruner> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                var removed = await deliveries.PruneAsync(options.DeliveryRetention, stoppingToken);
                if (removed > 0)
                {
                    LogPruned(log, removed);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The next hour tries again; the table only grows by a row per delivery.
                LogPruneFailed(log, e.GetType().Name);
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pruned {Count} webhook delivery id(s)")]
    private static partial void LogPruned(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pruning webhook delivery ids failed ({Error})")]
    private static partial void LogPruneFailed(ILogger logger, string error);
}

internal static class ApiDatabase
{
    public static string ConnectionString(IConfiguration configuration) =>
        configuration["NIGHTSHIFT_DB"] ?? configuration.GetConnectionString("Queue")
            ?? throw new ApiStartupException("no database configured: set NIGHTSHIFT_DB or ConnectionStrings:Queue");
}
