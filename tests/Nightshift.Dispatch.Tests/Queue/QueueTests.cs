using Nightshift.Queue;

namespace Nightshift.Dispatch.Tests.Queue;

[Collection(PostgresTests.Name)]
[Trait("Category", "Docker")]
public sealed class QueueTests(PostgresFixture postgres)
{
    private static readonly ClaimCaps Wide = new(100, 100, 100);

    private static EnqueueRequest Request(string repo = "owner/app", int issue = 1, string account = "acct", string? label = null) =>
        new(repo, issue, account, "claude", "test", "main", label);

    private static async Task<Guid> EnqueuedAsync(ShiftQueue queue, EnqueueRequest request) =>
        Assert.IsType<Enqueued>(await queue.EnqueueAsync(request)).Id;

    [DockerFact]
    public async Task MigrationsCanRunTwice()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        QueueMigrator.Migrate(db.ConnectionString);
        Assert.Equal(4L, await db.ScalarAsync<long>("SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public' AND table_name IN ('shifts', 'accounts', 'repo_caps', 'shift_events')"));
    }

    [DockerFact]
    public async Task EnqueueStoresTheRepoLowerCased()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var id = await EnqueuedAsync(db.Queue, Request("Owner/App"));
        var shift = await db.Queue.GetAsync(id);
        Assert.Equal("owner/app", shift!.Repo);
        Assert.Equal(ShiftState.Queued, shift.State);
    }

    [DockerFact]
    public async Task AnIssueWithAnActiveShiftCannotBeQueuedAgain()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var first = await EnqueuedAsync(db.Queue, Request("Owner/App", 7));
        var second = await db.Queue.EnqueueAsync(Request("owner/app", 7));
        var duplicate = Assert.IsType<Duplicate>(second);
        Assert.Equal(first, duplicate.ExistingId);
        Assert.Contains("already queued or running", duplicate.Reason, StringComparison.Ordinal);

        // Still a duplicate while the first is gating or publishing.
        foreach (var state in new[] { "running", "gating", "publishing" })
        {
            await db.ExecAsync("UPDATE shifts SET state = @s WHERE id = @id", ("s", state), ("id", first));
            Assert.IsType<Duplicate>(await db.Queue.EnqueueAsync(Request("owner/app", 7)));
        }

        // A different issue is fine, and so is the same issue once the shift has finished.
        Assert.IsType<Enqueued>(await db.Queue.EnqueueAsync(Request("owner/app", 8)));
        await db.ExecAsync("UPDATE shifts SET state = 'failed' WHERE id = @id", ("id", first));
        Assert.IsType<Enqueued>(await db.Queue.EnqueueAsync(Request("owner/app", 7)));
    }

    [DockerFact]
    public async Task ARepeatedLabelEventIsADuplicateEvenAfterTheShiftFinished()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var first = await EnqueuedAsync(db.Queue, Request(label: "LE_1"));
        await db.ExecAsync("UPDATE shifts SET state = 'succeeded' WHERE id = @id", ("id", first));

        var again = Assert.IsType<Duplicate>(await db.Queue.EnqueueAsync(Request(label: "LE_1")));
        Assert.Equal(first, again.ExistingId);
        Assert.Contains("label event", again.Reason, StringComparison.Ordinal);

        // A new label event (the issue was labelled again) is a new request.
        Assert.IsType<Enqueued>(await db.Queue.EnqueueAsync(Request(label: "LE_2")));
    }

    [DockerFact]
    public async Task ClaimTakesTheOldestShiftAndSetsTheLeaseAndTheAttempt()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var first = await EnqueuedAsync(db.Queue, Request(issue: 1));
        await EnqueuedAsync(db.Queue, Request("owner/other", 2, "acct2"));

        var claimed = await db.Queue.ClaimAsync("d1", Wide);

        Assert.NotNull(claimed);
        Assert.Equal(first, claimed.Id);
        Assert.Equal(ShiftState.Running, claimed.State);
        Assert.Equal(1, claimed.Attempt);
        Assert.Equal("d1", claimed.ClaimedBy);
        var lease = claimed.LeaseUntil!.Value - DateTimeOffset.UtcNow;
        Assert.InRange(lease.TotalSeconds, 80, 91);
    }

    [DockerFact]
    public async Task ClaimOnAnEmptyQueueReturnsNull()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        Assert.Null(await db.Queue.ClaimAsync("d1", Wide));
    }

    [DockerFact]
    public async Task EachCapStopsClaimsAndTheShiftWaitsInTheQueue()
    {
        await using var db = await postgres.CreateDatabaseAsync();

        // Global cap 2: the third shift waits although its repo and account are free.
        await EnqueuedAsync(db.Queue, Request("o/a", 1, "x1"));
        await EnqueuedAsync(db.Queue, Request("o/b", 1, "x2"));
        var third = await EnqueuedAsync(db.Queue, Request("o/c", 1, "x3"));
        var global = new ClaimCaps(2, 5, 5);
        Assert.NotNull(await db.Queue.ClaimAsync("d", global));
        Assert.NotNull(await db.Queue.ClaimAsync("d", global));
        Assert.Null(await db.Queue.ClaimAsync("d", global));
        Assert.Equal(ShiftState.Queued, (await db.Queue.GetAsync(third))!.State);
    }

    [DockerFact]
    public async Task ThePerRepoCapAppliesToOneRepoOnly()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        await EnqueuedAsync(db.Queue, Request("o/a", 1, "x1"));
        await EnqueuedAsync(db.Queue, Request("o/a", 2, "x2"));
        var other = await EnqueuedAsync(db.Queue, Request("o/b", 1, "x3"));
        var caps = new ClaimCaps(10, 1, 10);

        Assert.NotNull(await db.Queue.ClaimAsync("d", caps));
        var next = await db.Queue.ClaimAsync("d", caps);
        Assert.Equal(other, next!.Id); // o/a#2 is skipped, o/b#1 is next
        Assert.Null(await db.Queue.ClaimAsync("d", caps));
    }

    [DockerFact]
    public async Task ARepoCapRowOverridesThePerRepoCap()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        await EnqueuedAsync(db.Queue, Request("o/a", 1, "x1"));
        await EnqueuedAsync(db.Queue, Request("o/a", 2, "x2"));
        await db.Queue.SetRepoCapAsync("O/A", 2);
        var caps = new ClaimCaps(10, 1, 10);

        Assert.NotNull(await db.Queue.ClaimAsync("d", caps));
        Assert.NotNull(await db.Queue.ClaimAsync("d", caps));
    }

    [DockerFact]
    public async Task ThePerAccountCapAppliesToOneAccountOnly()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        await EnqueuedAsync(db.Queue, Request("o/a", 1, "shared"));
        await EnqueuedAsync(db.Queue, Request("o/b", 1, "shared"));
        var other = await EnqueuedAsync(db.Queue, Request("o/c", 1, "mine"));
        var caps = new ClaimCaps(10, 10, 1);

        Assert.NotNull(await db.Queue.ClaimAsync("d", caps));
        Assert.Equal(other, (await db.Queue.ClaimAsync("d", caps))!.Id);
        Assert.Null(await db.Queue.ClaimAsync("d", caps));
    }

    [DockerFact]
    public async Task GatingAndPublishingShiftsStillCountAgainstTheCaps()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var first = await EnqueuedAsync(db.Queue, Request("o/a", 1, "x"));
        await EnqueuedAsync(db.Queue, Request("o/a", 2, "x"));
        var caps = new ClaimCaps(10, 1, 1);
        var claimed = await db.Queue.ClaimAsync("d", caps);

        Assert.True(await db.Queue.MarkGatingAsync(first, "d", claimed!.Attempt));
        Assert.Null(await db.Queue.ClaimAsync("d", caps));
        Assert.True(await db.Queue.MarkPublishingAsync(first, "d", claimed.Attempt));
        Assert.Null(await db.Queue.ClaimAsync("d", caps));
        Assert.True(await db.Queue.CompleteAsync(first, "d", claimed.Attempt, ShiftState.Succeeded, "done", "https://example.test/pr/1"));
        Assert.NotNull(await db.Queue.ClaimAsync("d", caps));
    }

    [DockerFact]
    public async Task APausedAccountIsSkippedUntilThePauseEnds()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        await EnqueuedAsync(db.Queue, Request("o/a", 1, "paused"));
        var free = await EnqueuedAsync(db.Queue, Request("o/b", 1, "free"));
        await db.Queue.PauseAccountAsync("paused", DateTimeOffset.UtcNow.AddMinutes(30), "rate limited");

        Assert.Equal(free, (await db.Queue.ClaimAsync("d", Wide))!.Id);
        Assert.Null(await db.Queue.ClaimAsync("d", Wide));

        await db.ExecAsync("UPDATE accounts SET paused_until = now() - interval '1 second'");
        Assert.NotNull(await db.Queue.ClaimAsync("d", Wide));
    }

    [DockerFact]
    public async Task APauseIsCappedAtSixHours()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var until = await db.Queue.PauseAccountAsync("acct", DateTimeOffset.UtcNow.AddDays(30), "bogus reset time");
        var span = until - DateTimeOffset.UtcNow;
        Assert.InRange(span.TotalHours, 5.9, 6.01);
        Assert.NotNull(await db.Queue.GetPausedUntilAsync("acct"));
        Assert.Null(await db.Queue.GetPausedUntilAsync("someone-else"));
    }

    [DockerFact]
    public async Task HeartbeatRenewsTheLeaseAndIsFencedOnTheAttempt()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var id = await EnqueuedAsync(db.Queue, Request());
        var claimed = (await db.Queue.ClaimAsync("d1", Wide))!;

        await db.ExecAsync("UPDATE shifts SET lease_until = now() + interval '5 seconds' WHERE id = @id", ("id", id));
        Assert.Equal(HeartbeatResult.Ok, await db.Queue.HeartbeatAsync(id, "d1", claimed.Attempt));
        Assert.True((await db.Queue.GetAsync(id))!.LeaseUntil > DateTimeOffset.UtcNow.AddSeconds(60));

        // Another worker, or a stale attempt number, loses.
        Assert.Equal(HeartbeatResult.LeaseLost, await db.Queue.HeartbeatAsync(id, "d2", claimed.Attempt));
        Assert.Equal(HeartbeatResult.LeaseLost, await db.Queue.HeartbeatAsync(id, "d1", claimed.Attempt + 1));
        Assert.Equal(HeartbeatResult.LeaseLost, await db.Queue.HeartbeatAsync(id, "d1", claimed.Attempt - 1));
    }

    [DockerFact]
    public async Task AWorkerThatLostItsLeaseCannotWriteBack()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var id = await EnqueuedAsync(db.Queue, Request());
        var first = (await db.Queue.ClaimAsync("d1", Wide))!;

        await db.ExecAsync("UPDATE shifts SET lease_until = now() - interval '1 second' WHERE id = @id", ("id", id));
        var reaped = await db.Queue.ReapExpiredLeasesAsync(3);
        Assert.Equal(ReapOutcome.Requeued, Assert.Single(reaped).Outcome);
        await db.MakeClaimableNowAsync(id);
        var second = (await db.Queue.ClaimAsync("d2", Wide))!;
        Assert.Equal(2, second.Attempt);

        // d1 wakes up and tries everything with its old attempt.
        Assert.Equal(HeartbeatResult.LeaseLost, await db.Queue.HeartbeatAsync(id, "d1", first.Attempt));
        Assert.False(await db.Queue.RecordBaseShaAsync(id, "d1", first.Attempt, new string('a', 40)));
        Assert.False(await db.Queue.MarkGatingAsync(id, "d1", first.Attempt));
        Assert.False(await db.Queue.CompleteAsync(id, "d1", first.Attempt, ShiftState.Failed, "stale"));
        Assert.False(await db.Queue.RequeueRateLimitedAsync(id, "d1", first.Attempt, DateTimeOffset.UtcNow));

        var now = (await db.Queue.GetAsync(id))!;
        Assert.Equal(ShiftState.Running, now.State);
        Assert.Equal("d2", now.ClaimedBy);
        Assert.Null(now.BaseSha);
    }

    [DockerFact]
    public async Task RecordBaseShaAndTheTransitionsWork()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var id = await EnqueuedAsync(db.Queue, Request());
        var c = (await db.Queue.ClaimAsync("d", Wide))!;
        var sha = new string('c', 40);

        Assert.True(await db.Queue.RecordBaseShaAsync(id, "d", c.Attempt, sha));
        Assert.False(await db.Queue.MarkPublishingAsync(id, "d", c.Attempt)); // running -> publishing is not allowed
        Assert.True(await db.Queue.MarkGatingAsync(id, "d", c.Attempt));
        Assert.True(await db.Queue.CompleteAsync(id, "d", c.Attempt, ShiftState.Failed, "refused: nope"));

        var done = (await db.Queue.GetAsync(id))!;
        Assert.Equal(ShiftState.Failed, done.State);
        Assert.Equal(sha, done.BaseSha);
        Assert.Equal("refused: nope", done.Reason);
        Assert.NotNull(done.FinishedAt);
        Assert.False(await db.Queue.CompleteAsync(id, "d", c.Attempt, ShiftState.Succeeded, "again"));
        await Assert.ThrowsAsync<ArgumentException>(() => db.Queue.CompleteAsync(id, "d", c.Attempt, ShiftState.Queued, null));
    }

    [DockerFact]
    public async Task AnExpiredRunningLeaseIsRequeuedWithBackoffAndFailsAtTheAttemptLimit()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var id = await EnqueuedAsync(db.Queue, Request());

        var first = (await db.Queue.ClaimAsync("d1", Wide))!;
        await db.ExpireLeaseAsync(id);
        var reaped = Assert.Single(await db.Queue.ReapExpiredLeasesAsync(2));
        Assert.Equal(ReapOutcome.Requeued, reaped.Outcome);
        Assert.Equal(first.Attempt, reaped.Attempt);

        var queued = (await db.Queue.GetAsync(id))!;
        Assert.Equal(ShiftState.Queued, queued.State);
        Assert.Null(queued.ClaimedBy);
        Assert.True(queued.NotBefore > DateTimeOffset.UtcNow.AddSeconds(10), "the retry waits out a backoff");
        Assert.Null(await db.Queue.ClaimAsync("d2", Wide)); // not before the backoff is over

        // A lease that has not expired is left alone.
        await db.MakeClaimableNowAsync(id);
        var second = (await db.Queue.ClaimAsync("d2", Wide))!;
        Assert.Equal(2, second.Attempt);
        Assert.Empty(await db.Queue.ReapExpiredLeasesAsync(2));

        // The second expiry reaches the limit of 2 attempts.
        await db.ExpireLeaseAsync(id);
        Assert.Equal(ReapOutcome.Failed, Assert.Single(await db.Queue.ReapExpiredLeasesAsync(2)).Outcome);
        var failed = (await db.Queue.GetAsync(id))!;
        Assert.Equal(ShiftState.Failed, failed.State);
        Assert.Contains("attempt limit", failed.Reason, StringComparison.Ordinal);
        Assert.NotNull(failed.FinishedAt);
    }

    [DockerFact]
    public async Task TheBackoffGrowsWithTheAttempts()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var id = await EnqueuedAsync(db.Queue, Request());
        var waits = new List<double>();
        for (var i = 0; i < 3; i++)
        {
            await db.MakeClaimableNowAsync(id);
            Assert.NotNull(await db.Queue.ClaimAsync("d", Wide));
            await db.ExpireLeaseAsync(id);
            await db.Queue.ReapExpiredLeasesAsync(10);
            waits.Add(((await db.Queue.GetAsync(id))!.NotBefore - DateTimeOffset.UtcNow).TotalSeconds);
        }

        Assert.True(waits[0] < waits[1] && waits[1] < waits[2], string.Join(", ", waits));
    }

    [DockerFact]
    public async Task ARateLimitedRequeueDoesNotBurnAnAttempt()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var id = await EnqueuedAsync(db.Queue, Request());

        var first = (await db.Queue.ClaimAsync("d1", Wide))!;
        Assert.True(await db.Queue.RequeueRateLimitedAsync(id, "d1", first.Attempt, DateTimeOffset.UtcNow.AddMinutes(20)));
        var waiting = (await db.Queue.GetAsync(id))!;
        Assert.Equal(ShiftState.Queued, waiting.State);
        Assert.Equal(1, waiting.RateLimitRequeues);
        Assert.Null(await db.Queue.ClaimAsync("d1", Wide)); // not before the reset

        await db.MakeClaimableNowAsync(id);
        var second = (await db.Queue.ClaimAsync("d1", Wide))!;
        Assert.Equal(2, second.Attempt); // the fencing token still moves forward

        // With a limit of 2 attempts, one real expiry is allowed: the rate-limited attempt was free.
        await db.ExpireLeaseAsync(id);
        Assert.Equal(ReapOutcome.Requeued, Assert.Single(await db.Queue.ReapExpiredLeasesAsync(2)).Outcome);
    }

    [DockerFact]
    public async Task ARateLimitedDelayIsCappedAtSixHours()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var id = await EnqueuedAsync(db.Queue, Request());
        var c = (await db.Queue.ClaimAsync("d", Wide))!;
        await db.Queue.RequeueRateLimitedAsync(id, "d", c.Attempt, DateTimeOffset.UtcNow.AddDays(10));
        var wait = (await db.Queue.GetAsync(id))!.NotBefore - DateTimeOffset.UtcNow;
        Assert.InRange(wait.TotalHours, 5.9, 6.01);
    }

    [DockerFact]
    public async Task ExpiredGatingAndPublishingShiftsAreReportedNotRequeued()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var gating = await EnqueuedAsync(db.Queue, Request("o/a", 1, "a1"));
        var publishing = await EnqueuedAsync(db.Queue, Request("o/b", 1, "a2"));
        var g = (await db.Queue.ClaimAsync("d", Wide))!;
        var p = (await db.Queue.ClaimAsync("d", Wide))!;
        await db.Queue.MarkGatingAsync(g.Id, "d", g.Attempt);
        await db.Queue.MarkGatingAsync(p.Id, "d", p.Attempt);
        await db.Queue.MarkPublishingAsync(p.Id, "d", p.Attempt);
        await db.ExpireLeaseAsync(gating);
        await db.ExpireLeaseAsync(publishing);

        var reaped = await db.Queue.ReapExpiredLeasesAsync(3);

        Assert.Equal(2, reaped.Count);
        Assert.All(reaped, r => Assert.True(r.NeedsVerdict));
        Assert.Equal(ShiftState.Gating, (await db.Queue.GetAsync(gating))!.State);
        Assert.Equal(ShiftState.Publishing, (await db.Queue.GetAsync(publishing))!.State);

        // The Dispatcher asks the Gatekeeper: an accepted verdict settles one, no verdict requeues the other.
        Assert.True(await db.Queue.ResolveReapedAsync(gating, g.Attempt, ShiftState.Succeeded, "published", "https://example.test/pr/9"));
        Assert.Equal(ReapOutcome.Requeued, await db.Queue.RequeueReapedAsync(publishing, p.Attempt, 3));
        var done = (await db.Queue.GetAsync(gating))!;
        Assert.Equal(ShiftState.Succeeded, done.State);
        Assert.Equal("https://example.test/pr/9", done.PrUrl);
        Assert.Equal(ShiftState.Queued, (await db.Queue.GetAsync(publishing))!.State);

        // A shift that is not expired, or whose attempt moved on, is not touched.
        Assert.False(await db.Queue.ResolveReapedAsync(gating, g.Attempt, ShiftState.Failed, "late", null));
        Assert.Null(await db.Queue.RequeueReapedAsync(publishing, p.Attempt + 5, 3));
    }

    [DockerFact]
    public async Task CancelSurfacesInTheHeartbeat()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var running = await EnqueuedAsync(db.Queue, Request("o/a", 1, "a1"));
        var queued = await EnqueuedAsync(db.Queue, Request("o/b", 1, "a2"));
        var c = (await db.Queue.ClaimAsync("d", new ClaimCaps(1, 1, 1)))!;
        Assert.Equal(running, c.Id);

        Assert.Equal(CancelOutcome.Cancelled, await db.Queue.RequestCancelAsync(queued));
        Assert.Equal(ShiftState.Cancelled, (await db.Queue.GetAsync(queued))!.State);

        Assert.Equal(HeartbeatResult.Ok, await db.Queue.HeartbeatAsync(running, "d", c.Attempt));
        Assert.Equal(CancelOutcome.Requested, await db.Queue.RequestCancelAsync(running));
        Assert.Equal(HeartbeatResult.CancelRequested, await db.Queue.HeartbeatAsync(running, "d", c.Attempt));
        Assert.Equal(ShiftState.Running, (await db.Queue.GetAsync(running))!.State);

        Assert.True(await db.Queue.CompleteAsync(running, "d", c.Attempt, ShiftState.Cancelled, "cancelled"));
        Assert.Equal(CancelOutcome.NotActive, await db.Queue.RequestCancelAsync(running));
        Assert.Equal(CancelOutcome.NotActive, await db.Queue.RequestCancelAsync(Guid.NewGuid()));
    }

    [DockerFact]
    public async Task ACancelledShiftWhoseDispatcherDiedIsCancelledNotRequeued()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var id = await EnqueuedAsync(db.Queue, Request());
        await db.Queue.ClaimAsync("d", Wide);
        await db.Queue.RequestCancelAsync(id);
        await db.ExpireLeaseAsync(id);

        Assert.Equal(ReapOutcome.Cancelled, Assert.Single(await db.Queue.ReapExpiredLeasesAsync(3)).Outcome);
        Assert.Equal(ShiftState.Cancelled, (await db.Queue.GetAsync(id))!.State);
    }

    [DockerFact]
    public async Task EventsAreKeptInOrder()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var id = await EnqueuedAsync(db.Queue, Request());
        await db.Queue.AppendEventAsync(id, "claimed", """{"by":"d1"}""");
        await db.Queue.AppendEventAsync(id, "cloned");
        await db.Queue.AppendEventAsync(id, "done", """{"ok":true}""");

        var events = await db.Queue.ListEventsAsync(id);

        Assert.Equal(["claimed", "cloned", "done"], events.Select(e => e.Kind));
        Assert.Contains("\"by\": \"d1\"", events[0].Json, StringComparison.Ordinal);
        Assert.Equal("{}", events[1].Json);
        await Assert.ThrowsAnyAsync<Exception>(() => db.Queue.AppendEventAsync(id, "bad", "not json"));
    }
}
