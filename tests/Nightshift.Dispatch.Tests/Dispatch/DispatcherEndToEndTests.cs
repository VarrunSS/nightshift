using System.Text;
using System.Text.Json;
using Nightshift.Core;
using Nightshift.Core.Config;
using Nightshift.Dispatcher.Gate;
using Nightshift.Dispatcher.Readiness;
using Nightshift.Queue;
using Nightshift.Sandbox;

namespace Nightshift.Dispatch.Tests.Dispatch;

[Collection(PostgresTests.Name)]
[Trait("Category", "Docker")]
public sealed class DispatcherEndToEndTests(PostgresFixture postgres)
{
    [DockerGitFact]
    public async Task AReadyIssueRunsThroughTheGatekeeperAndSucceedsWithThePrUrl()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        byte[]? producedBundle = null;
        string? inputJson = null;
        world.Sandbox.OnRun = async (request, _) =>
        {
            inputJson = Encoding.UTF8.GetString(request.InputJson.Span);
            var outcome = await world.ProduceChangesAsync(request);
            producedBundle = outcome.Files[SandboxFiles.ShiftBundle];
            return outcome;
        };
        var id = await world.EnqueueAsync(7);
        await world.Service.StartAsync(CancellationToken.None);

        var shift = await world.WaitFinalAsync(id);

        Assert.Equal(ShiftState.Succeeded, shift.State);
        Assert.Equal("https://github.com/owner/app/pull/7", shift.PrUrl);
        Assert.Equal(world.Remote.MainSha, shift.BaseSha);

        // The Gatekeeper got the Dispatcher's own base and the bundle the workbench made.
        var call = Assert.Single(world.Gate.Calls);
        Assert.Equal(world.Remote.MainSha, call.Metadata.BaseSha);
        Assert.Equal(shift.ShiftId, call.Metadata.ShiftId);
        Assert.Equal("owner/app", call.Metadata.Repo);
        Assert.Equal("main", call.Metadata.BaseRef);
        Assert.Equal(7, call.Metadata.IssueNumber);
        Assert.Equal(1, call.Metadata.Attempt);
        Assert.Equal(producedBundle, call.Bundle);
        Assert.StartsWith("# v2 git bundle", Encoding.ASCII.GetString(call.Bundle, 0, 15), StringComparison.Ordinal);

        // The workbench got only its own credential, and an input built from the fresh read and the base contract.
        var request = Assert.Single(world.Sandbox.Requests);
        Assert.Equal(["CLAUDE_CODE_OAUTH_TOKEN"], request.Env.Keys);
        var input = ShiftJson.Deserialize<ShiftInput>(inputJson!)!;
        Assert.Equal(world.Remote.MainSha, input.BaseSha);
        Assert.Equal("Add a greeting", input.Issue.Title);
        Assert.Equal(7, input.Issue.Number);
        Assert.Equal("echo setup", input.Commands["setup"]);
        Assert.Equal(3, input.MaxRehearsals);
        Assert.Equal("subscription", input.Auth);
        Assert.False(Directory.Exists(request.Checkout.BareRepoPath), "the clone is deleted after the shift");

        // The transcript is stored with the secret scrubbed out.
        var transcript = await File.ReadAllTextAsync(Path.Combine(world.DataDir, "transcripts", $"{shift.ShiftId}-attempt1.jsonl"));
        Assert.DoesNotContain(DispatchWorld.OAuthToken, transcript, StringComparison.Ordinal);
        Assert.Contains("[redacted]", transcript, StringComparison.Ordinal);

        var kinds = await world.EventKindsAsync(id);
        Assert.Equal(["claimed", "ready", "cloned", "sandbox_started", "sandbox_finished", "transcript_stored", "patch_stored", "gating", "published", "succeeded"], kinds);
    }

    [DockerGitFact]
    public async Task AnIssueWithoutTheLabelIsSkippedAndNothingRuns()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        world.Issues.Respond = (_, _) => FakeIssues.Ready() with { Labels = ["bug"] };
        var id = await world.EnqueueAsync();
        await world.Service.StartAsync(CancellationToken.None);

        var shift = await world.WaitFinalAsync(id);

        Assert.Equal(ShiftState.Skipped, shift.State);
        Assert.Contains("no longer has", shift.Reason, StringComparison.Ordinal);
        Assert.Empty(world.Sandbox.Requests);
        Assert.Empty(world.Gate.Calls);
    }

    [DockerGitFact]
    public async Task AnIssueEditedAfterTheLabelIsSkipped()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        world.Issues.Respond = (_, _) => FakeIssues.Ready() with { LastEditedAt = FakeIssues.LabelledAt.AddMinutes(5) };
        var id = await world.EnqueueAsync();
        await world.Service.StartAsync(CancellationToken.None);

        var shift = await world.WaitFinalAsync(id);

        Assert.Equal(ShiftState.Skipped, shift.State);
        Assert.Contains("edited after it was labelled", shift.Reason, StringComparison.Ordinal);
        Assert.Empty(world.Sandbox.Requests);
    }

    [DockerGitFact]
    public async Task ARepoOffTheAllowListIsSkipped()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        var id = Assert.IsType<Enqueued>(await world.Queue.EnqueueAsync(new EnqueueRequest("stranger/repo", 1, "CLAUDE_CODE_OAUTH_TOKEN", "claude", "test"))).Id;
        await world.Service.StartAsync(CancellationToken.None);

        var shift = await world.WaitFinalAsync(id);

        Assert.Equal(ShiftState.Skipped, shift.State);
        Assert.Contains("allow-list", shift.Reason, StringComparison.Ordinal);
        Assert.Empty(world.Sandbox.Requests);
    }

    [DockerGitFact]
    public async Task AResultWithAForgedBaseFailsTheShiftAndTheGatekeeperIsNeverCalled()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        world.Sandbox.OnRun = (request, _) => world.ProduceChangesAsync(request, forgedBase: new string('f', 40));
        var id = await world.EnqueueAsync();
        await world.Service.StartAsync(CancellationToken.None);

        var shift = await world.WaitFinalAsync(id);

        Assert.Equal(ShiftState.Failed, shift.State);
        Assert.Contains("does not match this shift", shift.Reason, StringComparison.Ordinal);
        Assert.Empty(world.Gate.Calls);
        Assert.Contains("result_mismatch", await world.EventKindsAsync(id));
    }

    [DockerGitFact]
    public async Task AResultForAnotherShiftIsForgedToo()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        world.Sandbox.OnRun = (request, _) => Task.FromResult(DispatchWorld.ResultOnly(request with { ShiftId = "someone-elses-shift" }, ShiftStatus.NoChanges));
        var id = await world.EnqueueAsync();
        await world.Service.StartAsync(CancellationToken.None);

        var shift = await world.WaitFinalAsync(id);

        Assert.Equal(ShiftState.Failed, shift.State);
        Assert.Empty(world.Gate.Calls);
    }

    [DockerGitFact]
    public async Task ARateLimitedResultPausesTheAccountAndRequeuesWithoutBurningAnAttempt()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        world.Sandbox.OnRun = (request, _) => world.ProduceChangesAsync(request, rateLimited: true);
        var id = await world.EnqueueAsync();
        await world.Service.StartAsync(CancellationToken.None);

        var shift = await world.WaitForAsync(id, s => s.State == ShiftState.Queued && s.RateLimitRequeues == 1);

        Assert.Equal(1, shift.Attempt);
        Assert.True(shift.NotBefore > DateTimeOffset.UtcNow.AddHours(1));
        var pausedUntil = await world.Queue.GetPausedUntilAsync("CLAUDE_CODE_OAUTH_TOKEN");
        Assert.NotNull(pausedUntil);
        Assert.True(pausedUntil > DateTimeOffset.UtcNow.AddHours(1) && pausedUntil <= DateTimeOffset.UtcNow.AddHours(6.01));
        Assert.Empty(world.Gate.Calls);

        await Task.Delay(300); // and it is not claimed again while paused
        Assert.Single(world.Sandbox.Requests);
        Assert.Contains("requeued_rate_limited", await world.EventKindsAsync(id));
    }

    [DockerGitFact]
    public async Task CancellingARunningShiftStopsTheContainerAndCancelsTheShift()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        world.Sandbox.OnRun = async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return SandboxOutcome.Exited(0);
        };
        var id = await world.EnqueueAsync();
        await world.Service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => world.Sandbox.Requests.Count == 1);

        Assert.Equal(CancelOutcome.Requested, await world.Queue.RequestCancelAsync(id));
        var shift = await world.WaitFinalAsync(id);

        Assert.Equal(ShiftState.Cancelled, shift.State);
        Assert.Equal([shift.ShiftId], world.Sandbox.CancelledShifts);
        Assert.Empty(world.Gate.Calls);
    }

    [DockerGitFact]
    public async Task AFailedResultFailsTheShiftWithItsReason()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        world.Sandbox.OnRun = (request, _) => Task.FromResult(DispatchWorld.ResultOnly(request, ShiftStatus.Failed, $"setup failed with {DispatchWorld.OAuthToken}"));
        var id = await world.EnqueueAsync();
        await world.Service.StartAsync(CancellationToken.None);

        var shift = await world.WaitFinalAsync(id);

        Assert.Equal(ShiftState.Failed, shift.State);
        Assert.Contains("setup failed", shift.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(DispatchWorld.OAuthToken, shift.Reason, StringComparison.Ordinal);
    }

    [DockerGitFact]
    public async Task AFailedShiftKeepsItsPatchAsAScrubbedFile()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        world.Sandbox.OnRun = (request, _) =>
        {
            var files = DispatchWorld.ResultOnly(request, ShiftStatus.Failed, "rehearsal failed").Files.ToDictionary(f => f.Key, f => f.Value);
            files[SandboxFiles.ChangesPatch] = Encoding.UTF8.GetBytes($"+unfinished work, {DispatchWorld.OAuthToken}\n");
            return Task.FromResult(SandboxOutcome.Exited(1, files));
        };
        var id = await world.EnqueueAsync();
        await world.Service.StartAsync(CancellationToken.None);

        var shift = await world.WaitFinalAsync(id);

        Assert.Equal(ShiftState.Failed, shift.State);
        var patch = await File.ReadAllTextAsync(Path.Combine(world.DataDir, "patches", $"{shift.ShiftId}-attempt1.patch"));
        Assert.Equal("+unfinished work, [redacted]\n", patch);
        Assert.Contains("patch_stored", await world.EventKindsAsync(id));
    }

    [DockerGitFact]
    public async Task APatchTooLargeToKeepIsSaidSoOnTheTimeline()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        world.Sandbox.OnRun = (request, _) => Task.FromResult(
            DispatchWorld.ResultOnly(request, ShiftStatus.Failed, "rehearsal failed") with { Truncated = [SandboxFiles.ChangesPatch] });
        var id = await world.EnqueueAsync();
        await world.Service.StartAsync(CancellationToken.None);

        await world.WaitFinalAsync(id);

        Assert.Contains("patch_too_large", await world.EventKindsAsync(id));
    }

    [DockerGitFact]
    public async Task AnApprovalThatWasAlreadyActedOnIsSkippedWhicheverIntakePathItArrivedBy()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        world.Sandbox.OnRun = (request, _) => Task.FromResult(DispatchWorld.ResultOnly(request, ShiftStatus.NoChanges, "nothing to do"));
        await world.Service.StartAsync(CancellationToken.None);
        // The first shift (say the webhook's) runs to the end on the label event GitHub calls LE_1.
        var first = await world.EnqueueAsync();
        Assert.Equal(ShiftState.Succeeded, (await world.WaitFinalAsync(first)).State);
        Assert.Equal("LE_1", (await world.Queue.GetAsync(first))!.LabelEventId);

        // The poller (or the CLI) then queues the same issue again for the same approval. It must not run twice.
        var second = Assert.IsType<Enqueued>(await world.Queue.EnqueueAsync(new EnqueueRequest("owner/app", 1, "CLAUDE_CODE_OAUTH_TOKEN", "claude", "poller", "main"))).Id;

        var shift = await world.WaitFinalAsync(second);

        Assert.Equal(ShiftState.Skipped, shift.State);
        Assert.Contains("already handled", shift.Reason, StringComparison.Ordinal);
        Assert.Single(world.Sandbox.Requests);
    }

    [DockerGitFact]
    public async Task NoChangesSucceedsWithoutTheGatekeeper()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        world.Sandbox.OnRun = (request, _) => Task.FromResult(DispatchWorld.ResultOnly(request, ShiftStatus.NoChanges, "nothing to do"));
        var id = await world.EnqueueAsync();
        await world.Service.StartAsync(CancellationToken.None);

        var shift = await world.WaitFinalAsync(id);

        Assert.Equal(ShiftState.Succeeded, shift.State);
        Assert.Null(shift.PrUrl);
        Assert.Empty(world.Gate.Calls);
    }

    [DockerGitFact]
    public async Task AMissingResultTimeoutAndGarbageResultAllFailTheShift()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        var outcomes = new Queue<SandboxOutcome>(
        [
            SandboxOutcome.Exited(2, stderr: "boom"),
            new SandboxOutcome(null, true, false, false, string.Empty, string.Empty, new Dictionary<string, byte[]>(), []),
            FakeSandbox.WithFiles(0, FakeSandbox.File("result.json", "{\"status\":\"changes\",\"extra\":1}")),
            FakeSandbox.WithFiles(0, FakeSandbox.File("result.json", "[]")),
        ]);
        world.Sandbox.OnRun = (_, _) => Task.FromResult(outcomes.Dequeue());
        await world.Service.StartAsync(CancellationToken.None);

        var reasons = new List<string>();
        for (var issue = 1; issue <= 4; issue++)
        {
            var id = await world.EnqueueAsync(issue);
            var shift = await world.WaitFinalAsync(id);
            Assert.Equal(ShiftState.Failed, shift.State);
            reasons.Add(shift.Reason!);
        }

        Assert.Contains("without a result.json", reasons[0], StringComparison.Ordinal);
        Assert.Contains("boom", reasons[0], StringComparison.Ordinal);
        Assert.Contains("did not finish", reasons[1], StringComparison.Ordinal);
        Assert.Contains("result.json is not valid", reasons[2], StringComparison.Ordinal);
        Assert.Contains("result.json is not valid", reasons[3], StringComparison.Ordinal);
        Assert.Empty(world.Gate.Calls);
    }

    [DockerGitFact]
    public async Task ARefusalFailsTheShiftWithTheGatekeepersReasons()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        world.Sandbox.OnRun = (request, _) => world.ProduceChangesAsync(request);
        world.Gate.Decide = _ => new GateVerdict(GateVerdictKind.Refused, ["protected path: .github/workflows/ci.yml"], null, null);
        var id = await world.EnqueueAsync();
        await world.Service.StartAsync(CancellationToken.None);

        var shift = await world.WaitFinalAsync(id);

        Assert.Equal(ShiftState.Failed, shift.State);
        Assert.Contains("protected path", shift.Reason, StringComparison.Ordinal);
        Assert.Null(shift.PrUrl);
    }

    [DockerGitFact]
    public async Task AnUnreachableGatekeeperIsRetriedThenTheShiftSucceeds()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        world.Sandbox.OnRun = (request, _) => world.ProduceChangesAsync(request);
        var attempts = 0;
        var inner = world.Gate;
        var flaky = new FlakyGate(inner, () => Interlocked.Increment(ref attempts) < 3);
        var processor = new Nightshift.Dispatcher.ShiftProcessor(
            world.Queue, world.Sandbox, world.Issues, new Nightshift.Dispatcher.Cloning.GitCloner(world.Remote.BaseUrl, world.CloneRoot),
            flaky, world.Config, world.Resolver, world.Options, "test-dispatcher", Microsoft.Extensions.Logging.Abstractions.NullLogger<Nightshift.Dispatcher.ShiftProcessor>.Instance);
        var id = await world.EnqueueAsync();
        var claimed = (await world.Queue.ClaimAsync("test-dispatcher", new ClaimCaps(2, 1, 1)))!;

        await processor.ProcessAsync(claimed, CancellationToken.None);

        var shift = (await world.Queue.GetAsync(id))!;
        Assert.Equal(ShiftState.Succeeded, shift.State);
        Assert.Equal(3, attempts);
        Assert.Single(inner.Calls);
    }

    [DockerGitFact]
    public async Task ASandboxRepoWithOnlyHostModeAvailableIsRefusedBeforeAnythingRuns()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        var host = new FakeSandbox(kind: SandboxKind.Host);
        var processor = new Nightshift.Dispatcher.ShiftProcessor(
            world.Queue, host, world.Issues, new Nightshift.Dispatcher.Cloning.GitCloner(world.Remote.BaseUrl, world.CloneRoot),
            world.Gate, world.Config, world.Resolver, world.Options, "test-dispatcher", Microsoft.Extensions.Logging.Abstractions.NullLogger<Nightshift.Dispatcher.ShiftProcessor>.Instance);
        var id = await world.EnqueueAsync();
        var claimed = (await world.Queue.ClaimAsync("test-dispatcher", new ClaimCaps(2, 1, 1)))!;

        await processor.ProcessAsync(claimed, CancellationToken.None);

        var shift = (await world.Queue.GetAsync(id))!;
        Assert.Equal(ShiftState.Failed, shift.State);
        Assert.Contains("trust: sandbox", shift.Reason, StringComparison.Ordinal);
        Assert.Empty(host.Requests);
    }

    [DockerGitFact]
    public async Task AnUnusableWorkbenchFailsTheShift()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres, image: "wb@sha256:<pin after slice 4>");
        var id = await world.EnqueueAsync();
        await world.Service.StartAsync(CancellationToken.None);

        var shift = await world.WaitFinalAsync(id);

        Assert.Equal(ShiftState.Failed, shift.State);
        Assert.Contains("placeholder", shift.Reason, StringComparison.Ordinal);
        Assert.Empty(world.Sandbox.Requests);
    }

    [DockerGitFact]
    public async Task TheReaperSettlesAnExpiredGatingShiftFromTheGatekeepersVerdictInsteadOfRunningItAgain()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        var accepted = await world.EnqueueAsync(1);
        var refused = await world.EnqueueAsync(2);
        var unknown = await world.EnqueueAsync(3);
        var caps = new ClaimCaps(9, 9, 9);
        var claims = new List<Shift>();
        for (var i = 0; i < 3; i++)
        {
            var c = (await world.Queue.ClaimAsync("dead-dispatcher", caps))!;
            await world.Queue.MarkGatingAsync(c.Id, "dead-dispatcher", c.Attempt);
            await world.Db.ExpireLeaseAsync(c.Id);
            claims.Add(c);
        }

        var byIssue = claims.ToDictionary(c => c.Issue);
        world.Gate.Stored[(byIssue[1].ShiftId, 1)] = new GateVerdict(GateVerdictKind.Accepted, [], "h", "https://github.com/owner/app/pull/1");
        world.Gate.Stored[(byIssue[2].ShiftId, 1)] = new GateVerdict(GateVerdictKind.Refused, ["bad"], null, null);

        await world.Service.ReapOnceAsync(CancellationToken.None);

        var a = (await world.Queue.GetAsync(accepted))!;
        Assert.Equal(ShiftState.Succeeded, a.State);
        Assert.Equal("https://github.com/owner/app/pull/1", a.PrUrl);
        Assert.Equal(ShiftState.Failed, (await world.Queue.GetAsync(refused))!.State);
        Assert.Equal(ShiftState.Queued, (await world.Queue.GetAsync(unknown))!.State);
        Assert.Empty(world.Sandbox.Requests);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out waiting");
            await Task.Delay(25);
        }
    }

    private sealed class FlakyGate(FakeGate inner, Func<bool> failNow) : IGatekeeperClient
    {
        public Task<GateVerdict> PublishAsync(PublishMetadata metadata, ReadOnlyMemory<byte> bundle, ReadOnlyMemory<byte> result, CancellationToken cancellationToken) =>
            failNow() ? throw new GatekeeperException("503", retriable: true) : inner.PublishAsync(metadata, bundle, result, cancellationToken);

        public Task<GateVerdict?> GetVerdictAsync(string shiftId, int attempt, CancellationToken cancellationToken) => inner.GetVerdictAsync(shiftId, attempt, cancellationToken);
    }
}
