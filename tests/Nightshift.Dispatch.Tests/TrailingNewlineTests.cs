using Nightshift.Core.Config;
using Nightshift.Core.Credentials;
using Nightshift.Dispatcher.Cloning;

namespace Nightshift.Dispatch.Tests;

/// <summary>In .NET <c>$</c> also matches before a final "\n", so every pattern ends in <c>\z</c>. These strings must all be refused.</summary>
public sealed class TrailingNewlineTests
{
    [Theory]
    [InlineData("env:NAME\n")]
    [InlineData("user-secrets:Key\n")]
    public void ACredentialReferenceWithATrailingNewlineIsRefused(string reference)
    {
        Assert.False(CredentialReference.TryParse(reference, out _, out _));
    }

    [Fact]
    public async Task ARepoNameWithATrailingNewlineNeverReachesGit()
    {
        var cloner = new GitCloner("file:///nowhere/");
        var e = await Assert.ThrowsAsync<CloneException>(() => cloner.CloneAsync("owner/app\n", "main", CancellationToken.None));
        Assert.Contains("owner/name", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("memory: \"3GiB\n\"")]
    [InlineData("timeout: \"20m\n\"")]
    public void ASizeOrDurationWithATrailingNewlineIsRefused(string line)
    {
        var key = line[..line.IndexOf(':', StringComparison.Ordinal)];
        var yaml = $$"""
            limits: {global: 1, per_repo: 1, per_account: 1}
            workbenches:
              smoke:
                agent: none
                image: "x@sha256:{{new string('a', 64)}}"
                memory: 64MiB
                cpus: 1
                pids: 8
                workspace: 1MiB
                timeout: 1m
            """;
        var replaced = yaml.Replace($"{key}: {(key == "memory" ? "64MiB" : "1m")}", line, StringComparison.Ordinal);
        Assert.Throws<PlatformConfigException>(() => PlatformConfig.Parse(replaced));
    }

    [Fact]
    public void AnImageDigestFollowedByANewlineIsNotPinned()
    {
        var yaml = $$"""
            limits: {global: 1, per_repo: 1, per_account: 1}
            workbenches:
              smoke:
                agent: none
                image: "x@sha256:{{new string('a', 64)}}\n"
                memory: 64MiB
                cpus: 1
                pids: 8
                workspace: 1MiB
                timeout: 1m
            """;
        Assert.Throws<PlatformConfigException>(() => PlatformConfig.Parse(yaml));
    }

    [Fact]
    public void APollerRepoNameWithATrailingNewlineIsRefused()
    {
        var yaml = $$"""
            limits: {global: 1, per_repo: 1, per_account: 1}
            poller:
              repos:
                - name: "owner/app\n"
                  workbench: smoke
            workbenches:
              smoke:
                agent: none
                image: "x@sha256:{{new string('a', 64)}}"
                memory: 64MiB
                cpus: 1
                pids: 8
                workspace: 1MiB
                timeout: 1m
            """;
        var e = Assert.Throws<PlatformConfigException>(() => PlatformConfig.Parse(yaml));
        Assert.Contains("owner/name", e.Message, StringComparison.Ordinal);
    }
}
