using System.Net;
using System.Text.Json;
using Nightshift.Queue;

namespace Nightshift.Dispatch.Tests.Api;

/// <summary>The webhook with the real queue and delivery table on Postgres: the unique indexes are what make these answers true.</summary>
[Collection(PostgresTests.Name)]
[Trait("Category", "Docker")]
public sealed class WebhookPostgresTests(PostgresFixture postgres)
{
    private static string Word(string body) => JsonDocument.Parse(body).RootElement.GetProperty("status").GetString()!;

    private async Task<(ApiWorld World, QueueDb Db)> StartAsync()
    {
        var db = await postgres.CreateDatabaseAsync();
        var world = new ApiWorld(fakes: false, config: new() { ["NIGHTSHIFT_DB"] = db.ConnectionString });
        return (world, db);
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(ApiWorld world, string payload, string? delivery = null)
    {
        using var client = world.Webhook();
        using var response = await client.SendAsync(world.Delivery(payload, delivery: delivery));
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [DockerFact]
    public async Task ALabelEventBecomesOneQueuedShiftWithTheWebhookSourceAndTheDeliveryId()
    {
        var (world, db) = await StartAsync();
        await using (db)
        {
            using (world)
            {
                var delivery = Guid.NewGuid().ToString("D");

                var (status, body) = await SendAsync(world, ApiWorld.Payload(issue: 11), delivery);

                Assert.Equal(HttpStatusCode.Accepted, status);
                Assert.Equal("queued", Word(body));
                var row = await db.ScalarAsync<string>("SELECT repo || '|' || issue || '|' || source || '|' || state || '|' || base_ref || '|' || workbench || '|' || label_event_id FROM shifts");
                Assert.Equal($"owner/app|11|webhook|queued|main|claude|webhook:{delivery}", row);
                Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM webhook_deliveries WHERE delivery_id = @id", ("id", delivery)));
            }
        }
    }

    [DockerFact]
    public async Task ARepeatDeliveryIsADuplicateAndAnotherDeliveryForTheSameIssueIsAlreadyQueued()
    {
        var (world, db) = await StartAsync();
        await using (db)
        {
            using (world)
            {
                var delivery = Guid.NewGuid().ToString("D");

                var first = await SendAsync(world, ApiWorld.Payload(issue: 12), delivery);
                var repeat = await SendAsync(world, ApiWorld.Payload(issue: 12), delivery);
                var other = await SendAsync(world, ApiWorld.Payload(issue: 12));

                Assert.Equal(HttpStatusCode.Accepted, first.Status);
                Assert.Equal((HttpStatusCode.OK, "duplicate"), (repeat.Status, Word(repeat.Body)));
                Assert.Equal((HttpStatusCode.OK, "already_queued"), (other.Status, Word(other.Body)));
                Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM shifts"));
                Assert.Equal(2L, await db.ScalarAsync<long>("SELECT count(*) FROM webhook_deliveries"));
            }
        }
    }

    [DockerFact]
    public async Task ADeliveryTheServerCouldNotProcessIsNotRememberedSoGitHubSRedeliveryWorks()
    {
        var (world, db) = await StartAsync();
        await using (db)
        {
            using (world)
            {
                var delivery = Guid.NewGuid().ToString("D");
                await db.ExecAsync("ALTER TABLE shifts RENAME TO shifts_away");

                var failed = await SendAsync(world, ApiWorld.Payload(issue: 13), delivery);
                await db.ExecAsync("ALTER TABLE shifts_away RENAME TO shifts");
                var retried = await SendAsync(world, ApiWorld.Payload(issue: 13), delivery);

                Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.Status);
                Assert.Equal(HttpStatusCode.Accepted, retried.Status);
            }
        }
    }

    [DockerFact]
    public async Task OnlyThePayloadSIdentifiersReachTheDatabase()
    {
        var (world, db) = await StartAsync();
        await using (db)
        {
            using (world)
            {
                await SendAsync(world, ApiWorld.Payload(issue: 14, title: "UNIQUE-TITLE-MARKER", body: "UNIQUE-BODY-MARKER"));

                var everything = await db.ScalarAsync<string>("SELECT string_agg(t::text, ' ') FROM (SELECT * FROM shifts) t");
                Assert.DoesNotContain("MARKER", everything, StringComparison.Ordinal);
            }
        }
    }

    [DockerFact]
    public async Task TheStartMigratesAnEmptyDatabaseAndOldDeliveryIdsArePruned()
    {
        var db = await postgres.CreateDatabaseAsync();
        await using (db)
        {
            await db.ExecAsync("DROP TABLE webhook_deliveries; DELETE FROM schemaversions WHERE scriptname LIKE '%0002%'");
            using var world = new ApiWorld(fakes: false, config: new() { ["NIGHTSHIFT_DB"] = db.ConnectionString });
            using var client = world.Webhook();
            using var ping = await client.SendAsync(world.Delivery("{}", evt: "ping"));
            Assert.Equal(HttpStatusCode.OK, ping.StatusCode);

            var deliveries = new WebhookDeliveries(db.DataSource);
            Assert.True(await deliveries.TryBeginAsync("old-one"));
            await db.ExecAsync("UPDATE webhook_deliveries SET received_at = now() - interval '8 days' WHERE delivery_id = 'old-one'");
            Assert.True(await deliveries.TryBeginAsync("recent-one"));

            var removed = await deliveries.PruneAsync(WebhookDeliveries.Retention);

            Assert.Equal(1, removed);
            Assert.Equal(["recent-one"], await DeliveryIdsAsync(db, "recent-one"));
            Assert.False(await deliveries.TryBeginAsync("recent-one"));
            Assert.True(await deliveries.TryBeginAsync("old-one"));
        }
    }

    private static async Task<List<string>> DeliveryIdsAsync(QueueDb db, string like)
    {
        await using var command = db.DataSource.CreateCommand("SELECT delivery_id FROM webhook_deliveries WHERE delivery_id = @like ORDER BY 1");
        command.Parameters.AddWithValue("like", like);
        var ids = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }
}
