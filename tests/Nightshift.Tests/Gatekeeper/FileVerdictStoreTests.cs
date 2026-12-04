using Nightshift.Gatekeeper;

namespace Nightshift.Tests.Gatekeeper;

public sealed class FileVerdictStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nightshift-verdicts-" + Guid.NewGuid().ToString("N")[..8]);

    private string Dir => Path.Combine(_root, "verdicts");

    private static GateOutcome Accepted(string pr = "https://github.com/acme/widgets/pull/1") => GateOutcome.Accept(new string('a', 40), pr);

    [Fact]
    public async Task AVerdictSurvivesANewStoreOverTheSameDirectory()
    {
        var outcome = GateOutcome.Refuse(["a protected path was touched", "a second reason"], new string('b', 40));
        await new FileVerdictStore(Dir).SaveAsync("shift-1", 2, outcome, CancellationToken.None);

        var reopened = await new FileVerdictStore(Dir).GetAsync("shift-1", 2, CancellationToken.None);

        Assert.NotNull(reopened);
        Assert.Equal(outcome.Verdict, reopened.Verdict);
        Assert.Equal(outcome.Reasons, reopened.Reasons);
        Assert.Equal(outcome.HeadSha, reopened.HeadSha);
        Assert.Null(reopened.PrUrl);
    }

    [Fact]
    public async Task AnAcceptedVerdictKeepsItsPullRequestUrl()
    {
        await new FileVerdictStore(Dir).SaveAsync("shift-1", 1, Accepted(), CancellationToken.None);

        var found = await new FileVerdictStore(Dir).GetAsync("shift-1", 1, CancellationToken.None);

        Assert.NotNull(found);
        Assert.Equal(Accepted().PrUrl, found.PrUrl);
        Assert.Equal(Accepted().HeadSha, found.HeadSha);
        Assert.Empty(found.Reasons);
    }

    [Fact]
    public async Task NothingStoredReadsAsNoneAndAnotherAttemptIsAnotherKey()
    {
        var store = new FileVerdictStore(Dir);
        await store.SaveAsync("shift-1", 1, Accepted(), CancellationToken.None);

        Assert.Null(await store.GetAsync("shift-1", 2, CancellationToken.None));
        Assert.Null(await store.GetAsync("shift-2", 1, CancellationToken.None));
    }

    [Fact]
    public async Task TheFirstSaveWinsAndASecondOneLeavesTheStoredVerdictAlone()
    {
        var store = new FileVerdictStore(Dir);
        var first = Accepted("https://github.com/acme/widgets/pull/1");
        await store.SaveAsync("shift-1", 1, first, CancellationToken.None);

        await store.SaveAsync("shift-1", 1, GateOutcome.Refuse(["changed my mind"]), CancellationToken.None);
        await store.SaveAsync("shift-1", 1, Accepted("https://github.com/acme/widgets/pull/2"), CancellationToken.None);

        var found = await new FileVerdictStore(Dir).GetAsync("shift-1", 1, CancellationToken.None);
        Assert.Equal(first.PrUrl, found?.PrUrl);
        Assert.Equal(GateOutcome.AcceptedVerdict, found?.Verdict);
    }

    [Fact]
    public async Task ConcurrentSavesOfOneKeyLeaveExactlyOneCompleteVerdictAndNoTemporaryFiles()
    {
        var store = new FileVerdictStore(Dir);
        var saves = Enumerable.Range(1, 24)
            .Select(n => Task.Run(() => store.SaveAsync("shift-1", 1, Accepted($"https://github.com/acme/widgets/pull/{n}"), CancellationToken.None)));

        await Task.WhenAll(saves);

        var found = await store.GetAsync("shift-1", 1, CancellationToken.None);
        Assert.NotNull(found);
        Assert.StartsWith("https://github.com/acme/widgets/pull/", found.PrUrl, StringComparison.Ordinal);
        Assert.Equal(["shift-1_1.json"], Directory.GetFileSystemEntries(Dir).Select(entry => Path.GetFileName(entry)!).ToArray());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"verdict\":\"maybe\",\"reasons\":[]}")]
    [InlineData("{\"verdict\":\"accepted\"}")]
    [InlineData("{\"verdict\":\"accepted\",\"reasons\":null}")]
    public async Task ACorruptFileIsAnErrorAndNeverNone(string content)
    {
        var store = new FileVerdictStore(Dir);
        await File.WriteAllTextAsync(Path.Combine(Dir, "shift-1_1.json"), content);

        await Assert.ThrowsAsync<VerdictStoreCorruptException>(async () => await store.GetAsync("shift-1", 1, CancellationToken.None));
    }

    [Fact]
    public async Task ACorruptFileIsNotOverwrittenByASave()
    {
        var store = new FileVerdictStore(Dir);
        var path = Path.Combine(Dir, "shift-1_1.json");
        await File.WriteAllTextAsync(path, "garbage");

        await store.SaveAsync("shift-1", 1, Accepted(), CancellationToken.None);

        Assert.Equal("garbage", await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("../evil")]
    [InlineData("..\\evil")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\x")]
    [InlineData("a.b")]
    [InlineData("a_1")]
    [InlineData("UPPER")]
    [InlineData("shift-1\n")]
    [InlineData("shift-1\0")]
    [InlineData("con:stream")]
    [InlineData("a b")]
    [InlineData("é")]
    public async Task AnIdThatCouldBeAPathIsRefusedForReadAndWriteAndNothingIsCreated(string id)
    {
        var store = new FileVerdictStore(Dir);
        var before = Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories).Length;

        await Assert.ThrowsAsync<ArgumentException>(async () => await store.GetAsync(id, 1, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(async () => await store.SaveAsync(id, 1, Accepted(), CancellationToken.None));

        Assert.Equal(before, Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task AnIdLongerThanSixtyFourOrAnAttemptBelowOneIsRefused()
    {
        var store = new FileVerdictStore(Dir);

        await Assert.ThrowsAsync<ArgumentException>(async () => await store.GetAsync(new string('a', 65), 1, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(async () => await store.GetAsync("shift-1", 0, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(async () => await store.SaveAsync("shift-1", -1, Accepted(), CancellationToken.None));
        await store.SaveAsync(new string('a', 64), 1, Accepted(), CancellationToken.None);
    }

    [Fact]
    public async Task TheServiceRefusesAHostileIdThroughTheVerifierWithoutTouchingTheStore()
    {
        var store = new FileVerdictStore(Dir);
        var verifier = new BundleVerifier(
            new GatekeeperOptions { AllowedRepos = { "acme/widgets" } },
            new FakeRemoteUrls("file:///nowhere"),
            new FakeScanner(),
            new Nightshift.Gatekeeper.Git.SafeGit(new GatekeeperOptions()));
        var publisher = new Nightshift.Gatekeeper.Publishing.Publisher(
            new FakeRemoteUrls("file:///nowhere"),
            new Nightshift.Gatekeeper.Git.SafeGit(new GatekeeperOptions()),
            new FakePullRequests());
        var service = new GatekeeperService(verifier, publisher, store);

        var outcome = await service.HandleAsync(
            new PublishRequest("../../evil", "acme/widgets", "main", new string('a', 40), 1, 1, new byte[] { 1 }, new byte[] { 1 }),
            CancellationToken.None);

        Assert.Equal(GateOutcome.RefusedVerdict, outcome.Verdict);
        Assert.Empty(Directory.GetFileSystemEntries(Dir));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
