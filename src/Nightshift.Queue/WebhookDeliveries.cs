using Npgsql;

namespace Nightshift.Queue;

/// <summary>The webhook delivery ids already seen. A repeat delivery is answered without being processed again.</summary>
public interface IWebhookDeliveries
{
    /// <summary>Records the id. False when it was already recorded (a repeat), decided atomically by the primary key.</summary>
    Task<bool> TryBeginAsync(string deliveryId, CancellationToken cancellationToken = default);

    /// <summary>Forgets the id, so a delivery that failed on our side is processed when GitHub redelivers it.</summary>
    Task ForgetAsync(string deliveryId, CancellationToken cancellationToken = default);

    /// <summary>Deletes ids received longer ago than <paramref name="age"/> (database clock). Returns how many.</summary>
    Task<int> PruneAsync(TimeSpan age, CancellationToken cancellationToken = default);
}

/// <summary>Postgres-backed <see cref="IWebhookDeliveries"/> (table <c>webhook_deliveries</c>).</summary>
public sealed class WebhookDeliveries : IWebhookDeliveries
{
    /// <summary>Ids are kept this long. GitHub redelivers within hours or days at most.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private readonly NpgsqlDataSource _data;

    public WebhookDeliveries(NpgsqlDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        _data = dataSource;
    }

    public async Task<bool> TryBeginAsync(string deliveryId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(deliveryId);
        await using var command = _data.CreateCommand("INSERT INTO webhook_deliveries (delivery_id) VALUES (@id) ON CONFLICT DO NOTHING");
        command.Parameters.AddWithValue("id", deliveryId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task ForgetAsync(string deliveryId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(deliveryId);
        await using var command = _data.CreateCommand("DELETE FROM webhook_deliveries WHERE delivery_id = @id");
        command.Parameters.AddWithValue("id", deliveryId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> PruneAsync(TimeSpan age, CancellationToken cancellationToken = default)
    {
        await using var command = _data.CreateCommand("DELETE FROM webhook_deliveries WHERE received_at < now() - make_interval(secs => @secs)");
        command.Parameters.AddWithValue("secs", age.TotalSeconds);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
