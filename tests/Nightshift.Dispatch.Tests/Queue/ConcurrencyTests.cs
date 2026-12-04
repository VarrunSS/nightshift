using System.Collections.Concurrent;
using Nightshift.Queue;

namespace Nightshift.Dispatch.Tests.Queue;

/// <summary>
/// The caps must hold exactly with many claimers at once (ADR 0002). The proof is in two parts:
/// the counters here go up only after a claim has committed and down before the completion is
/// sent, so they can never exceed what the database holds; and a sampler reads the database too.
/// </summary>
[Collection(PostgresTests.Name)]
[Trait("Category", "Docker")]
public sealed class ConcurrencyTests(PostgresFixture postgres)
{
    private const int Shifts = 30;
    private const int Claimers = 8;

    [DockerFact]
    public async Task CapsAreNeverExceededWithEightClaimersAndThirtyShifts()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var caps = new ClaimCaps(Global: 4, PerRepo: 1, PerAccount: 2);

        var result = await RunAsync(db, db.Queue, caps, hold: true);

        Assert.Empty(result.Violations);
        Assert.Equal(Shifts, result.Completed);
        Assert.True(result.MaxGlobal >= 2, $"the claimers never overlapped (max {result.MaxGlobal}), so the test proved nothing");
        Assert.True(result.MaxGlobal <= caps.Global);
        Assert.Equal(Shifts, await db.ScalarAsync<long>("SELECT count(*) FROM shifts WHERE state = 'succeeded'"));
        Assert.Equal(Shifts, await db.ScalarAsync<long>("SELECT count(*) FROM shifts WHERE attempt = 1"));
    }

    [DockerFact]
    public async Task TheSamePerAccountCapOfOneHoldsToo()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var caps = new ClaimCaps(Global: 8, PerRepo: 8, PerAccount: 1);

        var result = await RunAsync(db, db.Queue, caps, hold: true);

        Assert.Empty(result.Violations);
        Assert.Equal(Shifts, result.Completed);
    }

    [DockerFact]
    public async Task WithoutTheAdvisoryLockTheSameTestCatchesAnOvershoot()
    {
        // A control: if serialising the claims is removed, the check above must be able to fail.
        await using var db = await postgres.CreateDatabaseAsync();
        var unlocked = new ShiftQueue(db.DataSource) { SerializeClaims = false };
        var caps = new ClaimCaps(Global: 8, PerRepo: 8, PerAccount: 1);

        var overshoot = false;
        for (var round = 0; round < 5 && !overshoot; round++)
        {
            await db.ExecAsync("DELETE FROM shifts");
            var result = await RunAsync(db, unlocked, caps, hold: false);
            overshoot = result.Violations.Count > 0;
        }

        Assert.True(overshoot, "no overshoot was seen without the lock; the concurrency test may be too weak");
    }

    private static async Task<RunResult> RunAsync(QueueDb db, ShiftQueue queue, ClaimCaps caps, bool hold)
    {
        // 6 repos x 5 issues, accounts shared across repos: 3 accounts with 10 shifts each.
        for (var i = 0; i < Shifts; i++)
        {
            var repo = $"o/r{i % 6}";
            var account = $"acct{i % 3}";
            Assert.IsType<Enqueued>(await queue.EnqueueAsync(new EnqueueRequest(repo, i + 1, account, "claude", "test")));
        }

        var guard = new object();
        var global = 0;
        var maxGlobal = 0;
        var byRepo = new Dictionary<string, int>();
        var byAccount = new Dictionary<string, int>();
        var violations = new ConcurrentBag<string>();
        var completed = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        // Reads what the database says, in parallel with the claimers.
        var sampler = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested && Volatile.Read(ref completed) < Shifts)
            {
                await using var command = db.DataSource.CreateCommand(
                    """
                    SELECT (SELECT count(*) FROM shifts WHERE state IN ('running','gating','publishing')),
                           coalesce((SELECT max(c) FROM (SELECT count(*) c FROM shifts WHERE state IN ('running','gating','publishing') GROUP BY repo) x), 0),
                           coalesce((SELECT max(c) FROM (SELECT count(*) c FROM shifts WHERE state IN ('running','gating','publishing') GROUP BY account) y), 0)
                    """);
                await using var reader = await command.ExecuteReaderAsync(stop.Token);
                await reader.ReadAsync(stop.Token);
                if (reader.GetInt64(0) > caps.Global || reader.GetInt64(1) > caps.PerRepo || reader.GetInt64(2) > caps.PerAccount)
                {
                    violations.Add($"database shows {reader.GetInt64(0)}/{reader.GetInt64(1)}/{reader.GetInt64(2)} (global/repo/account)");
                }
            }
        });

        var claimers = Enumerable.Range(0, Claimers).Select(n => Task.Run(async () =>
        {
            var name = $"claimer-{n}";
            var random = new Random(n);
            while (!stop.IsCancellationRequested && Volatile.Read(ref completed) < Shifts)
            {
                var shift = await queue.ClaimAsync(name, caps, stop.Token);
                if (shift is null)
                {
                    await Task.Delay(random.Next(1, 4), stop.Token);
                    continue;
                }

                lock (guard)
                {
                    global++;
                    maxGlobal = Math.Max(maxGlobal, global);
                    byRepo[shift.Repo] = byRepo.GetValueOrDefault(shift.Repo) + 1;
                    byAccount[shift.Account] = byAccount.GetValueOrDefault(shift.Account) + 1;
                    if (global > caps.Global)
                    {
                        violations.Add($"{global} running; the global cap is {caps.Global}");
                    }

                    if (byRepo[shift.Repo] > caps.PerRepo)
                    {
                        violations.Add($"{byRepo[shift.Repo]} running in {shift.Repo}; the cap is {caps.PerRepo}");
                    }

                    if (byAccount[shift.Account] > caps.PerAccount)
                    {
                        violations.Add($"{byAccount[shift.Account]} running on {shift.Account}; the cap is {caps.PerAccount}");
                    }
                }

                if (hold)
                {
                    await Task.Delay(random.Next(2, 15), stop.Token);
                }

                // Down first, then tell the database: the counters stay at or below the database's.
                lock (guard)
                {
                    global--;
                    byRepo[shift.Repo]--;
                    byAccount[shift.Account]--;
                }

                Assert.True(await queue.CompleteAsync(shift.Id, name, shift.Attempt, ShiftState.Succeeded, "ok"));
                Interlocked.Increment(ref completed);
            }
        })).ToArray();

        await Task.WhenAll(claimers);
        await stop.CancelAsync();
        try
        {
            await sampler;
        }
        catch (OperationCanceledException)
        {
            // The sampler was told to stop.
        }

        return new RunResult([.. violations], Volatile.Read(ref completed), maxGlobal);
    }

    private sealed record RunResult(IReadOnlyList<string> Violations, int Completed, int MaxGlobal);
}
