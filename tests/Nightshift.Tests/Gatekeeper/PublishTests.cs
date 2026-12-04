using Nightshift.Gatekeeper;
using Nightshift.Gatekeeper.Publishing;

namespace Nightshift.Tests.Gatekeeper;

public class PublishTests
{
    private static GatekeeperService Service(GateWorld world, FakePullRequests pulls, IVerdictStore? store = null)
    {
        return new GatekeeperService(world.Verifier(), world.Publisher(pulls), store ?? new InMemoryVerdictStore());
    }

    [GitFact]
    public async Task ACleanBundleIsAcceptedPushedWithoutForceAndOpensOneDraftPrWithASanitisedBody()
    {
        using var world = await GateWorld.CreateAsync();
        var head = await world.CommitCleanChangeAsync("src/feature.txt");
        var pulls = new FakePullRequests();
        var request = world.Request(await world.BundleAsync(), world.ResultJson(summary: "Done. cc @octocat. Fixes #99"));

        var outcome = await Service(world, pulls).HandleAsync(request, CancellationToken.None);

        Assert.Equal(GateOutcome.AcceptedVerdict, outcome.Verdict);
        Assert.Equal(head, outcome.HeadSha);
        Assert.Equal(pulls.Url, outcome.PrUrl);
        Assert.Equal(head, await world.RemoteBranchShaAsync(world.Branch));
        var call = Assert.Single(pulls.Calls);
        Assert.Equal(("acme/widgets", "nightshift/shift-1", "main"), (call.Repo, call.Head, call.Base));
        Assert.Equal("Nightshift: resolve #7", call.Title);
        Assert.StartsWith("Resolves #7", call.Body, StringComparison.Ordinal);
        Assert.Contains("cc @\u200boctocat. #99", call.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Fixes #99", call.Body, StringComparison.Ordinal);
        Assert.EndsWith("Nightshift-Shift: shift-1", call.Body, StringComparison.Ordinal);
    }

    [GitFact]
    public async Task ARefusedBundleIsNeitherPushedNorGivenAPullRequest()
    {
        using var world = await GateWorld.CreateAsync();
        await world.WriteAndCommitAsync(".github/workflows/ci.yml", "name: evil\n", "Edit CI");
        var pulls = new FakePullRequests();

        var outcome = await Service(world, pulls).HandleAsync(world.Request(await world.BundleAsync()), CancellationToken.None);

        Assert.Equal(GateOutcome.RefusedVerdict, outcome.Verdict);
        Assert.NotEmpty(outcome.Reasons);
        Assert.Null(outcome.PrUrl);
        Assert.Empty(pulls.Calls);
        Assert.Null(await world.RemoteBranchShaAsync(world.Branch));
    }

    [GitFact]
    public async Task ARetriedRequestForTheSameShiftAndAttemptGetsTheStoredOutcomeWithoutNewWork()
    {
        using var world = await GateWorld.CreateAsync();
        await world.CommitCleanChangeAsync();
        var pulls = new FakePullRequests();
        var service = Service(world, pulls);
        var request = world.Request(await world.BundleAsync());

        var first = await service.HandleAsync(request, CancellationToken.None);
        var second = await service.HandleAsync(request, CancellationToken.None);

        Assert.Equal(first, second);
        Assert.Single(pulls.Calls);
    }

    [GitFact]
    public async Task ABranchAlreadyOnTheRemoteAtTheSameHeadIsReusedNotPushedAgain()
    {
        using var world = await GateWorld.CreateAsync();
        var head = await world.CommitCleanChangeAsync();
        var bundle = await world.BundleAsync();
        var pulls = new FakePullRequests();
        var service = Service(world, pulls);

        var first = await service.HandleAsync(world.Request(bundle, attempt: 1), CancellationToken.None);
        var second = await service.HandleAsync(world.Request(bundle, attempt: 2), CancellationToken.None);

        Assert.Equal(GateOutcome.AcceptedVerdict, first.Verdict);
        Assert.Equal(GateOutcome.AcceptedVerdict, second.Verdict);
        Assert.Equal(head, await world.RemoteBranchShaAsync(world.Branch));
        Assert.Equal(2, pulls.Calls.Count);
    }

    [GitFact]
    public async Task ABranchAlreadyOnTheRemoteAtADifferentCommitIsRefusedAndLeftAlone()
    {
        using var world = await GateWorld.CreateAsync();
        var existing = await world.CommitCleanChangeAsync("old.txt");
        await world.GitInWorkAsync("push", "-q", world.RemotePath, world.Branch);
        await world.GitInWorkAsync("reset", "-q", "--hard", world.BaseSha);
        await world.CommitCleanChangeAsync("new.txt");
        var pulls = new FakePullRequests();

        var outcome = await Service(world, pulls).HandleAsync(world.Request(await world.BundleAsync()), CancellationToken.None);

        Assert.Equal(GateOutcome.RefusedVerdict, outcome.Verdict);
        Assert.Contains(outcome.Reasons, r => r.Contains("already exists", StringComparison.Ordinal));
        Assert.Equal(existing, await world.RemoteBranchShaAsync(world.Branch));
        Assert.Empty(pulls.Calls);
    }

    [GitFact]
    public async Task AnOutcomeIsKeyedByShiftAndAttemptSoANewAttemptIsDecidedAfresh()
    {
        using var world = await GateWorld.CreateAsync();
        await world.WriteAndCommitAsync(".github/workflows/ci.yml", "name: evil\n", "Edit CI");
        var store = new InMemoryVerdictStore();
        var service = Service(world, new FakePullRequests(), store);

        var first = await service.HandleAsync(world.Request(await world.BundleAsync(), attempt: 1), CancellationToken.None);

        Assert.Equal(first, await store.GetAsync("shift-1", 1, CancellationToken.None));
        Assert.Null(await store.GetAsync("shift-1", 2, CancellationToken.None));
    }

    [GitFact]
    public async Task AnUnreachableRemoteIsNotAVerdictAndNothingIsStored()
    {
        using var world = await GateWorld.CreateAsync();
        await world.CommitCleanChangeAsync();
        var store = new InMemoryVerdictStore();
        var options = world.Options();
        var gone = new Uri(Path.Combine(world.Root, "no-such-remote.git")).AbsoluteUri;
        var service = new GatekeeperService(
            new BundleVerifier(options, new FakeRemoteUrls(gone), new FakeScanner(), new Nightshift.Gatekeeper.Git.SafeGit(options)),
            world.Publisher(new FakePullRequests()),
            store);

        await Assert.ThrowsAsync<GatekeeperUnavailableException>(
            async () => await service.HandleAsync(world.Request(await world.BundleAsync()), CancellationToken.None));

        Assert.Null(await store.GetAsync("shift-1", 1, CancellationToken.None));
    }

    [GitFact]
    public async Task APushIsNeverAForcedOne()
    {
        // The branch name is taken by someone else's commit on the remote. A forced push would
        // overwrite it; the Gatekeeper refuses instead, and the remote keeps its commit.
        using var world = await GateWorld.CreateAsync();
        await world.CommitCleanChangeAsync("theirs.txt");
        await world.GitInWorkAsync("push", "-q", world.RemotePath, world.Branch);
        var theirs = await world.RemoteBranchShaAsync(world.Branch);
        await world.GitInWorkAsync("reset", "-q", "--hard", world.BaseSha);
        await world.CommitCleanChangeAsync("ours.txt");

        var outcome = await Service(world, new FakePullRequests()).HandleAsync(world.Request(await world.BundleAsync()), CancellationToken.None);

        Assert.Equal(GateOutcome.RefusedVerdict, outcome.Verdict);
        Assert.Equal(theirs, await world.RemoteBranchShaAsync(world.Branch));
    }
}
