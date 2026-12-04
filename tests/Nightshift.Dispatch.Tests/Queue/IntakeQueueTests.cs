using Nightshift.Queue;

namespace Nightshift.Dispatch.Tests.Queue;

[Collection(PostgresTests.Name)]
[Trait("Category", "Docker")]
public sealed class IntakeQueueTests(PostgresFixture postgres)
{
    private static EnqueueRequest Request(int issue, string? label) => new("owner/app", issue, "acct", "claude", "webhook", "main", label);

    private static async Task<Shift> ClaimAsync(QueueDb db)
    {
        var shift = await db.Queue.ClaimAsync("d1", new ClaimCaps(5, 5, 5));
        return shift ?? throw new InvalidOperationException("nothing to claim");
    }

    [DockerFact]
    public async Task TheLabelEventReplacesTheIntakePlaceholderOnAClaimedShift()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        Assert.IsType<Enqueued>(await db.Queue.EnqueueAsync(Request(1, "webhook:abc")));
        var shift = await ClaimAsync(db);

        var outcome = await db.Queue.RecordLabelEventAsync(shift.Id, "d1", shift.Attempt, "LE_real_1");

        Assert.Equal(LabelEventOutcome.Recorded, outcome);
        Assert.Equal("LE_real_1", (await db.Queue.GetAsync(shift.Id))!.LabelEventId);
        // Recording the same value again (a retried attempt) is not a conflict with itself.
        Assert.Equal(LabelEventOutcome.Recorded, await db.Queue.RecordLabelEventAsync(shift.Id, "d1", shift.Attempt, "LE_real_1"));
    }

    [DockerFact]
    public async Task ALabelEventAnotherShiftAlreadyHoldsIsReportedAsAlreadyHandled()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        // The poller's shift carries GitHub's event id and finishes. The webhook's shift for the same approval arrives later.
        Assert.IsType<Enqueued>(await db.Queue.EnqueueAsync(Request(2, "LE_same") with { Source = "poller" }));
        var first = await ClaimAsync(db);
        await db.Queue.CompleteAsync(first.Id, "d1", first.Attempt, ShiftState.Succeeded, null, "https://example.invalid/pr/1");
        Assert.IsType<Enqueued>(await db.Queue.EnqueueAsync(Request(2, "webhook:later")));
        var second = await ClaimAsync(db);

        var outcome = await db.Queue.RecordLabelEventAsync(second.Id, "d1", second.Attempt, "LE_same");

        Assert.Equal(LabelEventOutcome.AlreadyHandled, outcome);
    }

    [DockerFact]
    public async Task AStaleWorkerCannotRecordALabelEvent()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        Assert.IsType<Enqueued>(await db.Queue.EnqueueAsync(Request(3, null)));
        var shift = await ClaimAsync(db);

        Assert.Equal(LabelEventOutcome.LeaseLost, await db.Queue.RecordLabelEventAsync(shift.Id, "someone-else", shift.Attempt, "LE_x"));
        Assert.Equal(LabelEventOutcome.LeaseLost, await db.Queue.RecordLabelEventAsync(shift.Id, "d1", shift.Attempt + 1, "LE_x"));
    }

    [DockerFact]
    public async Task FourProcessesMigratingTheSameFreshDatabaseAtOnceAllSucceed()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        await db.ExecAsync("DROP TABLE webhook_deliveries; DROP TABLE shift_artifacts; DROP TABLE shift_changes; DROP TABLE shift_events; DROP TABLE shifts; DROP TABLE accounts; DROP TABLE repo_caps; DROP TABLE schemaversions");

        var runs = Enumerable.Range(0, 4).Select(_ => Task.Run(() => QueueMigrator.Migrate(db.ConnectionString))).ToList();

        await Task.WhenAll(runs);
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM information_schema.tables WHERE table_name = 'webhook_deliveries'"));
    }
}
