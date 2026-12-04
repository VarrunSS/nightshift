using Nightshift.Gatekeeper;
using Nightshift.Gatekeeper.Git;

namespace Nightshift.Tests.Gatekeeper;

public sealed class SafeGitTests : IDisposable
{
    private const string Token = "ghp_TESTTOKENTESTTOKENTESTTOKEN0123456789";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nightshift-safegit-" + Guid.NewGuid().ToString("N")[..8]);

    private SafeGit Create(string? token = Token) =>
        new(new GatekeeperOptions { WorkRoot = _root, WriteToken = token });

    [Fact]
    public void EveryCommandRunsWithHooksOffAndNoProtocolAllowedByDefault()
    {
        var args = Create().BuildArguments(["status"], null, allowLocalFile: false);

        var hooks = args.Single(a => a.StartsWith("core.hooksPath=", StringComparison.Ordinal))["core.hooksPath=".Length..];
        Assert.True(Directory.Exists(hooks));
        Assert.Empty(Directory.GetFileSystemEntries(hooks));
        Assert.Contains("protocol.allow=never", args);
        Assert.DoesNotContain("protocol.file.allow=always", args);
        Assert.DoesNotContain("protocol.https.allow=always", args);
        Assert.Contains("transfer.fsckObjects=true", args);
        Assert.Contains("fetch.fsckObjects=true", args);
        Assert.Equal("status", args[^1]);
    }

    [Fact]
    public void AFileRemoteAllowsOnlyTheFileProtocolAndNeverReceivesTheToken()
    {
        var git = Create();
        var url = "file:///tmp/remote.git";

        var args = git.BuildArguments(["clone", url], url, allowLocalFile: false);
        var env = git.BuildEnvironment(url);

        Assert.Contains("protocol.file.allow=always", args);
        Assert.DoesNotContain("protocol.https.allow=always", args);
        Assert.DoesNotContain(env.Keys, k => k == SafeGit.TokenVariable);
        Assert.DoesNotContain(args, a => a.Contains(Token, StringComparison.Ordinal));
    }

    [Fact]
    public void AnHttpsRemoteGetsACredentialHelperThatReadsTheTokenFromTheEnvironmentNotFromArgv()
    {
        var git = Create();
        var url = "https://github.com/acme/widgets.git";

        var args = git.BuildArguments(["push", url], url, allowLocalFile: false);
        var env = git.BuildEnvironment(url);

        Assert.Contains("protocol.https.allow=always", args);
        Assert.DoesNotContain("protocol.file.allow=always", args);
        Assert.DoesNotContain(args, a => a.Contains(Token, StringComparison.Ordinal));
        Assert.Contains(args, a => a.StartsWith("credential.helper=!", StringComparison.Ordinal) && a.Contains(SafeGit.TokenVariable, StringComparison.Ordinal));
        Assert.Equal(Token, env[SafeGit.TokenVariable]);
        Assert.Equal(string.Empty, args[args.IndexOf("credential.helper=")]["credential.helper=".Length..]);
    }

    [Fact]
    public void WithoutATokenNoCredentialHelperIsConfigured()
    {
        var git = Create(token: null);
        var url = "https://github.com/acme/widgets.git";

        var args = git.BuildArguments(["ls-remote", url], url, allowLocalFile: false);

        Assert.DoesNotContain(args, a => a.StartsWith("credential.helper=!", StringComparison.Ordinal));
        Assert.DoesNotContain(git.BuildEnvironment(url).Keys, k => k == SafeGit.TokenVariable);
    }

    [Fact]
    public void GlobalAndSystemConfigAreSwitchedOffAndPromptsAreDisabled()
    {
        var env = Create().BuildEnvironment(null);

        Assert.Equal("1", env["GIT_CONFIG_NOSYSTEM"]);
        Assert.Equal("0", env["GIT_TERMINAL_PROMPT"]);
        Assert.True(File.Exists(env["GIT_CONFIG_GLOBAL"]));
        Assert.Equal(string.Empty, File.ReadAllText(env["GIT_CONFIG_GLOBAL"]));
    }

    [Theory]
    [InlineData("http://github.com/a/b.git")]
    [InlineData("ssh://git@github.com/a/b.git")]
    [InlineData("git://github.com/a/b.git")]
    [InlineData("ext::sh -c evil")]
    public void ARemoteWithAnyOtherSchemeIsRefused(string url)
    {
        Assert.Throws<GatekeeperUnavailableException>(() => Create().BuildArguments(["clone", url], url, allowLocalFile: false));
    }

    [Fact]
    public void TheTokenAndUrlPasswordsAreScrubbedFromAnythingGitPrints()
    {
        var git = Create();

        var scrubbed = git.Scrub($"fatal: unable to access 'https://x-access-token:{Token}@github.com/a/b.git/': denied with {Token}");

        Assert.DoesNotContain(Token, scrubbed, StringComparison.Ordinal);
        Assert.Contains("https://***@github.com/a/b.git", scrubbed, StringComparison.Ordinal);
    }

    [GitFact]
    public async Task ATokenInGitsErrorOutputNeverReachesTheCaller()
    {
        _ = TestGit.Available; // isolates git config once for the process
        var git = Create();

        // git echoes the bad "url" in its error; the scrub runs on the way out.
        var result = await git.RunAsync(null, ["ls-remote", "--", "file:///no/such/" + Token], CancellationToken.None, remoteUrl: "file:///no/such/" + Token);

        Assert.False(result.Succeeded);
        Assert.DoesNotContain(Token, result.StdErr, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
