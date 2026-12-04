using Nightshift.Gatekeeper;
using Nightshift.Gatekeeper.Git;
using Nightshift.Gatekeeper.Scanning;

namespace Nightshift.Tests.Gatekeeper;

/// <summary>A fact that needs the real gitleaks. Skipped, with a reason, when it is not on PATH.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class GitleaksFactAttribute : FactAttribute
{
    public GitleaksFactAttribute()
    {
        if (!TestGit.Available)
        {
            Skip = "git is not installed, so this test was skipped";
        }
        else if (!OnPath("gitleaks"))
        {
            Skip = "gitleaks is not on PATH, so the real-scanner test was skipped (install gitleaks v8.19 or later to run it)";
        }
    }

    private static bool OnPath(string tool)
    {
        var names = OperatingSystem.IsWindows() ? new[] { tool + ".exe", tool + ".cmd", tool } : [tool];
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => names.Any(name => File.Exists(Path.Combine(dir, name))));
    }
}

[Trait("Category", "Tool")]
public class GitleaksToolTests
{
    // Not a real credential: a made-up GitHub-token-shaped string that gitleaks' default rules match.
    private const string FakeToken = "ghp_aB3dE6gH9jK2mN5pQ8sT1vW4yZ7bC0eF3hJ6";

    [GitleaksFact]
    public async Task TheRealScannerRefusesACommitThatAddsATokenAndAcceptsACleanOne()
    {
        using var world = await GateWorld.CreateAsync();
        var options = world.Options();
        var git = new SafeGit(options);
        var scanner = new GitleaksScanner(options, git);
        var verifier = new BundleVerifier(options, new FakeRemoteUrls(world.RemoteUrl), scanner, git);

        await world.WriteAndCommitAsync("config/app.env", $"GITHUB_TOKEN={FakeToken}\n", "Add settings");
        using var leaked = await verifier.VerifyAsync(world.Request(await world.BundleAsync()), CancellationToken.None);
        var refused = Assert.IsType<Refused>(leaked);
        Assert.Contains(refused.Reasons, r => r.Contains("secret scan found", StringComparison.Ordinal));

        await world.GitInWorkAsync("reset", "-q", "--hard", world.BaseSha);
        await world.CommitCleanChangeAsync();
        using var clean = await verifier.VerifyAsync(world.Request(await world.BundleAsync()), CancellationToken.None);
        Assert.IsType<Accepted>(clean);
    }

    [GitleaksFact]
    public async Task TheRealScannerAlsoScansCommitMessages()
    {
        using var world = await GateWorld.CreateAsync();
        var options = world.Options();
        var git = new SafeGit(options);
        var scanner = new GitleaksScanner(options, git);
        var verifier = new BundleVerifier(options, new FakeRemoteUrls(world.RemoteUrl), scanner, git);
        await world.WriteAndCommitAsync("src/ok.txt", "fine\n", $"Use token {FakeToken} for the deploy");

        using var verdict = await verifier.VerifyAsync(world.Request(await world.BundleAsync()), CancellationToken.None);

        Assert.IsType<Refused>(verdict);
    }
}
