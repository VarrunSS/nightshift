using Nightshift.Gatekeeper;
using Nightshift.Gatekeeper.Git;
using Nightshift.Gatekeeper.Scanning;

namespace Nightshift.Tests.Gatekeeper;

public class BundleShapeTests
{
    private static IReadOnlyList<string> RefusedReasons(Verdict verdict)
    {
        var refused = Assert.IsType<Refused>(verdict);
        Assert.NotEmpty(refused.Reasons);
        return refused.Reasons;
    }

    private static void AssertReason(Verdict verdict, string fragment) =>
        Assert.Contains(RefusedReasons(verdict), reason => reason.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    [GitFact]
    public async Task ACleanOneCommitBundleIsAcceptedWithItsHeadCommitsAndPaths()
    {
        using var world = await GateWorld.CreateAsync();
        var head = await world.CommitCleanChangeAsync("src/feature.txt");
        var scanner = new FakeScanner();

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync(), world.ResultJson(summary: "Did the thing.")), scanner);

        var accepted = Assert.IsType<Accepted>(verdict);
        Assert.Equal(head, accepted.HeadSha);
        Assert.Equal(["src/feature.txt"], accepted.ChangedPaths);
        var commit = Assert.Single(accepted.Commits);
        Assert.Equal(head, commit.Sha);
        Assert.Equal("Add src/feature.txt", commit.Subject);
        Assert.Equal("Did the thing.", accepted.AgentSummary);
        var scan = Assert.Single(scanner.Requests);
        Assert.Equal(world.BaseSha, scan.BaseSha);
        Assert.Equal(head, scan.HeadSha);
        Assert.Contains("Add src/feature.txt", scan.Commits[0].Message, StringComparison.Ordinal);
    }

    [GitFact]
    public async Task ABundleHoldingTwoBranchesIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        await world.CommitCleanChangeAsync();
        await world.GitInWorkAsync("branch", "other");
        var bundle = await world.BundleAsync($"refs/heads/{world.Branch}", "refs/heads/other", "^" + world.BaseSha);

        using var verdict = await world.VerifyAsync(world.Request(bundle));

        AssertReason(verdict, "exactly one ref");
    }

    [GitFact]
    public async Task ABundleCarryingATagIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        await world.CommitCleanChangeAsync();
        await world.GitInWorkAsync("tag", "v1");
        var bundle = await world.BundleAsync($"refs/heads/{world.Branch}", "refs/tags/v1", "^" + world.BaseSha);

        using var verdict = await world.VerifyAsync(world.Request(bundle));

        AssertReason(verdict, "refs/tags/v1");
    }

    [GitFact]
    public async Task ABundleWhoseBranchIsNotNamedForTheShiftIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        await world.CommitCleanChangeAsync();
        await world.GitInWorkAsync("branch", "-m", "nightshift/someone-else");
        var bundle = await world.BundleAsync("refs/heads/nightshift/someone-else", "^" + world.BaseSha);

        using var verdict = await world.VerifyAsync(world.Request(bundle));

        AssertReason(verdict, "refs/heads/nightshift/shift-1");
    }

    [GitFact]
    public async Task AHeadThatDoesNotDescendFromTheBaseIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        await world.GitInWorkAsync("checkout", "-q", "--orphan", "nightshift/orphaned");
        await world.GitInWorkAsync("rm", "-rf", "-q", ".");
        await world.WriteAndCommitAsync("unrelated.txt", "x\n", "Unrelated history");
        await world.GitInWorkAsync("branch", "-M", world.Branch);
        var bundle = await world.BundleAsync($"refs/heads/{world.Branch}");

        using var verdict = await world.VerifyAsync(world.Request(bundle));

        AssertReason(verdict, "does not descend");
    }

    [GitFact]
    public async Task ABaseThatIsNotOnTheRemoteBaseBranchIsRefusedAsForged()
    {
        using var world = await GateWorld.CreateAsync();
        await world.GitInWorkAsync("checkout", "-q", "-b", "side", "main");
        var forgedBase = await world.WriteAndCommitAsync("side.txt", "side\n", "Not on main");
        await world.GitInWorkAsync("checkout", "-q", "-B", world.Branch, forgedBase);
        await world.CommitCleanChangeAsync();
        var bundle = await world.BundleAsync($"refs/heads/{world.Branch}", "^" + forgedBase);
        var request = world.Request(bundle) with { BaseSha = forgedBase };

        using var verdict = await world.VerifyAsync(request, scanner: null);

        AssertReason(verdict, "forged");
    }

    [GitFact]
    public async Task ABaseOnTheRemoteThatIsNotInTheBranchHistoryIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        await world.CommitCleanChangeAsync();
        var bundle = await world.BundleAsync();
        var request = world.Request(bundle) with { BaseSha = new string('a', 40) };

        using var verdict = await world.VerifyAsync(request);

        AssertReason(verdict, "not in the history");
    }

    [GitFact]
    public async Task AResultJsonClaimingAnotherBaseIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        await world.CommitCleanChangeAsync();
        var bundle = await world.BundleAsync();

        using var verdict = await world.VerifyAsync(world.Request(bundle, world.ResultJson(baseSha: new string('b', 40))));

        AssertReason(verdict, "result.json claims base_sha");
    }

    [GitTheory]
    [InlineData("not json at all")]
    [InlineData("[1,2,3]")]
    [InlineData("{\"summary\":\"no base\"}")]
    [InlineData("")]
    public async Task AResultJsonThatDoesNotParseToAnObjectWithABaseIsRefused(string resultJson)
    {
        using var world = await GateWorld.CreateAsync();
        await world.CommitCleanChangeAsync();
        var bundle = await world.BundleAsync();

        using var verdict = await world.VerifyAsync(world.Request(bundle, resultJson));

        AssertReason(verdict, "result.json");
    }

    [GitFact]
    public async Task ABundleWithNoCommitsBeyondTheBaseIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        var bundle = await world.BundleAsync($"refs/heads/{world.Branch}");

        using var verdict = await world.VerifyAsync(world.Request(bundle));

        AssertReason(verdict, "no commits");
    }

    [GitFact]
    public async Task ABundleWithMoreCommitsThanTheContractAllowsIsRefused()
    {
        using var world = await GateWorld.CreateAsync(GateWorld.BaseContract + "max_commits: 2\n");
        await world.CommitCleanChangeAsync("a.txt");
        await world.CommitCleanChangeAsync("b.txt");
        await world.CommitCleanChangeAsync("c.txt");

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "3 commits; the limit is 2");
    }

    [GitFact]
    public async Task ABundleOverTheDefaultOfTwentyCommitsIsRefusedWhenTheContractIsSilent()
    {
        using var world = await GateWorld.CreateAsync();
        for (var i = 0; i < 21; i++)
        {
            await world.CommitCleanChangeAsync($"f{i}.txt");
        }

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "limit is 20");
    }

    [GitFact]
    public async Task ASecretScannerFindingRefusesTheBundle()
    {
        using var world = await GateWorld.CreateAsync();
        await world.CommitCleanChangeAsync();
        var scanner = new FakeScanner(ScanResult.Found("generic-api-key in the commits: src/x.txt:3 in commit abc1234"));

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()), scanner);

        AssertReason(verdict, "secret scan found 1");
    }

    [GitFact]
    public async Task AScannerThatCannotRunRefusesRatherThanPublishingUnscannedChanges()
    {
        using var world = await GateWorld.CreateAsync();
        await world.CommitCleanChangeAsync();
        var scanner = new FakeScanner(ScanResult.Unavailable("gitleaks not found"));

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()), scanner);

        AssertReason(verdict, "not publishing unscanned changes");
    }

    [GitFact]
    public async Task TheRealScannerRefusesWhenGitleaksIsNotInstalled()
    {
        using var world = await GateWorld.CreateAsync();
        await world.CommitCleanChangeAsync();
        var options = world.Options(o => o.GitleaksPath = Path.Combine(world.Root, "no-such-gitleaks"));
        var scanner = new GitleaksScanner(options, new SafeGit(options));
        var verifier = new BundleVerifier(options, new FakeRemoteUrls(world.RemoteUrl), scanner, new SafeGit(options));

        using var verdict = await verifier.VerifyAsync(world.Request(await world.BundleAsync()), CancellationToken.None);

        AssertReason(verdict, "not publishing unscanned changes");
    }

    [GitFact]
    public async Task ARepoThatIsNotOnTheGatekeepersAllowListIsRefusedBeforeAnyClone()
    {
        using var world = await GateWorld.CreateAsync();
        await world.CommitCleanChangeAsync();
        var bundle = await world.BundleAsync();
        var request = world.Request(bundle) with { Repo = "someone/else" };

        using var verdict = await world.VerifyAsync(request);

        AssertReason(verdict, "allow-list");
        Assert.False(world.Clones().Length > 0, "no clone should have been made");
    }

    [GitTheory]
    [InlineData("shift", "../x/y", "main", 'a', "the repo")]
    [InlineData("shift", "owner/na me", "main", 'a', "the repo")]
    [InlineData("shift", "owner/..", "main", 'a', "the repo")]
    [InlineData("shift", "owner/name\n", "main", 'a', "the repo")]
    [InlineData("Shift", "owner/name", "main", 'a', "shift id")]
    [InlineData("shift\n", "owner/name", "main", 'a', "shift id")]
    [InlineData("shift/../x", "owner/name", "main", 'a', "shift id")]
    [InlineData("shift", "owner/name", "main", 'A', "base SHA")]
    [InlineData("shift", "owner/name", "--upload-pack=evil", 'a', "base ref")]
    [InlineData("shift", "owner/name", "a..b", 'a', "base ref")]
    [InlineData("shift", "owner/name", "main\n", 'a', "base ref")]
    public async Task TrustedIdsThatFailTheirPatternsAreRefused(string shiftId, string repo, string baseRef, char shaChar, string fragment)
    {
        using var world = await GateWorld.CreateAsync();
        var request = world.Request([1, 2, 3]) with { ShiftId = shiftId, Repo = repo, BaseRef = baseRef, BaseSha = new string(shaChar, 40) };

        using var verdict = await world.VerifyAsync(request);

        AssertReason(verdict, fragment);
    }

    [GitFact]
    public async Task ABaseWithoutAContractRefusesEveryPush()
    {
        using var world = await GateWorld.CreateAsync();
        await world.GitInWorkAsync("checkout", "-q", "main");
        await world.GitInWorkAsync("rm", "-q", ".nightshift.yml");
        await world.CommitAsync("Remove the contract");
        await world.GitInWorkAsync("push", "-q", world.RemotePath, "main");
        var newBase = await world.GitInWorkAsync("rev-parse", "HEAD");
        await world.GitInWorkAsync("checkout", "-q", "-b", "nightshift/shift-2");
        world.ShiftId = "shift-2";
        await world.CommitCleanChangeAsync();
        var bundle = await world.BundleAsync("refs/heads/nightshift/shift-2", "^" + newBase);

        using var verdict = await world.VerifyAsync(world.Request(bundle) with { BaseSha = newBase }, scanner: null);

        AssertReason(verdict, "no .nightshift.yml");
    }

    [GitFact]
    public async Task AMalformedProtectedSectionInTheBaseContractRefusesEveryPush()
    {
        using var world = await GateWorld.CreateAsync(GateWorld.BaseContract + "protected:\n  - not-a-mapping\n");
        await world.CommitCleanChangeAsync();

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "invalid, so every push is refused");
        AssertReason(verdict, "protected must be a mapping");
    }

    [GitFact]
    public async Task TheContractIsReadFromTheBaseSoAHeadThatEditsItCannotLoosenTheRules()
    {
        using var world = await GateWorld.CreateAsync(GateWorld.BaseContract + "max_commits: 1\n");
        await world.WriteAndCommitAsync(".nightshift.yml", GateWorld.BaseContract + "max_commits: 50\n", "Loosen the limit");
        await world.CommitCleanChangeAsync();

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync()));

        AssertReason(verdict, "limit is 1");
        AssertReason(verdict, ".nightshift.yml");
    }

    [GitFact]
    public async Task BytesThatAreNotABundleAreRefused()
    {
        using var world = await GateWorld.CreateAsync();

        using var verdict = await world.VerifyAsync(world.Request("this is not a bundle"u8.ToArray()));

        AssertReason(verdict, "bundle verify failed");
    }

    [GitFact]
    public async Task ABundleOverTheSizeCapIsRefusedWithoutTouchingGit()
    {
        using var world = await GateWorld.CreateAsync();
        var request = world.Request(new byte[2048]);

        using var verdict = await world.VerifyAsync(request, tweak: o => o.MaxBundleBytes = 1024);

        AssertReason(verdict, "the limit is 1024");
    }

    [GitFact]
    public async Task AResultJsonOverTheSizeCapIsRefused()
    {
        using var world = await GateWorld.CreateAsync();
        await world.CommitCleanChangeAsync();
        var bundle = await world.BundleAsync();

        using var verdict = await world.VerifyAsync(world.Request(bundle, new string('x', 300)), tweak: o => o.MaxResultBytes = 256);

        AssertReason(verdict, "result.json is 300 bytes");
    }

    [GitFact]
    public async Task EveryReasonFoundIsReportedNotJustTheFirst()
    {
        using var world = await GateWorld.CreateAsync(GateWorld.BaseContract + "max_commits: 1\n");
        await world.WriteAndCommitAsync(".github/workflows/ci.yml", "name: evil\n", "Edit CI");
        await world.CommitCleanChangeAsync();
        var scanner = new FakeScanner(ScanResult.Found("aws-access-token in the commits: a.txt:1"));

        using var verdict = await world.VerifyAsync(world.Request(await world.BundleAsync(), world.ResultJson(baseSha: new string('c', 40))), scanner);

        var reasons = RefusedReasons(verdict);
        Assert.Contains(reasons, r => r.Contains("result.json claims", StringComparison.Ordinal));
        Assert.Contains(reasons, r => r.Contains("limit is 1", StringComparison.Ordinal));
        Assert.Contains(reasons, r => r.Contains("protected path", StringComparison.Ordinal));
        Assert.Contains(reasons, r => r.Contains("secret scan found", StringComparison.Ordinal));
    }

    [GitFact]
    public async Task TheScratchCloneIsDeletedAfterARefusalAndAfterTheAcceptedVerdictIsDisposed()
    {
        using var world = await GateWorld.CreateAsync();
        await world.WriteAndCommitAsync(".github/workflows/ci.yml", "name: evil\n", "Edit CI");
        using (var refused = await world.VerifyAsync(world.Request(await world.BundleAsync())))
        {
            Assert.IsType<Refused>(refused);
        }

        Assert.Empty(world.Clones());

        await world.GitInWorkAsync("reset", "-q", "--hard", world.BaseSha);
        await world.CommitCleanChangeAsync();
        var accepted = await world.VerifyAsync(world.Request(await world.BundleAsync()));
        Assert.IsType<Accepted>(accepted);
        Assert.Single(world.Clones());
        accepted.Dispose();
        Assert.Empty(world.Clones());
    }
}
