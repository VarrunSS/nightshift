using Nightshift.Core;
using Nightshift.Dispatcher.Cloning;

namespace Nightshift.Dispatch.Tests.Cloning;

public sealed class GitClonerTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), $"ns-clones-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_work))
        {
            Directory.Delete(_work, recursive: true);
        }
    }

    private GitCloner Cloner(TestRemote remote, Func<string?>? token = null) => new(remote.BaseUrl, _work, token);

    [GitFact]
    public async Task ItMakesABareCloneAtTheBaseCommitAndReadsTheContractFromIt()
    {
        using var remote = await TestRemote.CreateAsync();

        using var clone = await Cloner(remote).CloneAsync("owner/app", "main", CancellationToken.None);

        Assert.Equal(remote.MainSha, clone.BaseSha);
        Assert.Equal("true", await TestGit.RunAsync(clone.Path, "rev-parse", "--is-bare-repository"));
        Assert.False(File.Exists(Path.Combine(clone.Path, "README.md")), "nothing is checked out");
        Assert.Equal("echo setup", clone.Contract.Setup);
        Assert.Equal("echo check", clone.Contract.Check);
        Assert.Equal(remote.MainSha, await TestGit.RunAsync(clone.Path, "rev-parse", "refs/heads/main"));
    }

    [GitFact]
    public async Task TheStoredRemoteUrlHasNoToken()
    {
        using var remote = await TestRemote.CreateAsync();
        const string token = "ghs_ThisIsAFakeToken1234567890";

        using var clone = await Cloner(remote, () => token).CloneAsync("owner/app", "main", CancellationToken.None);

        var config = await File.ReadAllTextAsync(Path.Combine(clone.Path, "config"));
        Assert.DoesNotContain(token, config, StringComparison.Ordinal);
        Assert.DoesNotContain("credential", config, StringComparison.Ordinal);
        Assert.DoesNotContain("hooksPath", config, StringComparison.Ordinal);
    }

    [GitFact]
    public async Task TheCloneIsShallowAndSingleBranch()
    {
        using var remote = await TestRemote.CreateAsync(extraCommits: 60);
        await TestGit.RunAsync(remote.WorkPath, "branch", "other");
        await TestGit.RunAsync(remote.WorkPath, "push", "origin", "other");

        using var clone = await Cloner(remote).CloneAsync("owner/app", "main", CancellationToken.None);

        Assert.Equal("50", await TestGit.RunAsync(clone.Path, "rev-list", "--count", "main"));
        var branches = await TestGit.RunAsync(clone.Path, "for-each-ref", "--format=%(refname)", "refs/heads");
        Assert.Equal("refs/heads/main", branches);
    }

    [GitFact]
    public async Task DisposeDeletesTheCloneIncludingReadOnlyPackFiles()
    {
        using var remote = await TestRemote.CreateAsync();
        var clone = await Cloner(remote).CloneAsync("owner/app", "main", CancellationToken.None);
        var path = clone.Path;
        Assert.True(Directory.Exists(path));

        clone.Dispose();

        Assert.False(Directory.Exists(path));
        Assert.Empty(Directory.GetDirectories(_work));
    }

    [GitFact]
    public async Task AMissingContractFailsAndLeavesNothingBehind()
    {
        using var remote = await TestRemote.CreateAsync(contract: null);

        var e = await Assert.ThrowsAsync<RepoContractException>(() => Cloner(remote).CloneAsync("owner/app", "main", CancellationToken.None));

        Assert.Contains("no .nightshift.yml", e.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetDirectories(_work));
    }

    [GitFact]
    public async Task AnInvalidContractIsReportedWithAllItsProblems()
    {
        using var remote = await TestRemote.CreateAsync(contract: "version: 2\nwat: 1\n");

        var e = await Assert.ThrowsAsync<RepoContractException>(() => Cloner(remote).CloneAsync("owner/app", "main", CancellationToken.None));

        Assert.True(e.Problems.Count >= 3);
    }

    [GitFact]
    public async Task AMissingBranchOrRepoFailsWithACloneException()
    {
        using var remote = await TestRemote.CreateAsync();

        await Assert.ThrowsAsync<CloneException>(() => Cloner(remote).CloneAsync("owner/app", "nope", CancellationToken.None));
        await Assert.ThrowsAsync<CloneException>(() => Cloner(remote).CloneAsync("owner/missing", "main", CancellationToken.None));
        Assert.Empty(Directory.GetDirectories(_work));
    }

    [GitFact]
    public async Task ATokenIsScrubbedFromGitsErrorText()
    {
        using var remote = await TestRemote.CreateAsync();
        // Git's error names the repo path, so a "token" equal to part of it proves the scrubbing works.
        var e = await Assert.ThrowsAsync<CloneException>(() => Cloner(remote, () => "owner/missing").CloneAsync("owner/missing", "main", CancellationToken.None));

        Assert.DoesNotContain("owner/missing", e.Message, StringComparison.Ordinal);
        Assert.Contains("[redacted]", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not a repo", "main")]
    [InlineData("owner/app", "--upload-pack=evil")]
    [InlineData("owner/app", "-x")]
    [InlineData("owner/app", "a b")]
    [InlineData("owner/app", "x..y")]
    [InlineData("../app", "main")]
    [InlineData("owner/app/extra", "main")]
    public async Task BadNamesNeverReachGit(string repo, string baseRef)
    {
        var cloner = new GitCloner("file:///nowhere/", _work);
        var e = await Assert.ThrowsAsync<CloneException>(() => cloner.CloneAsync(repo, baseRef, CancellationToken.None));
        Assert.DoesNotContain("git clone failed", e.Message, StringComparison.Ordinal);
    }
}
