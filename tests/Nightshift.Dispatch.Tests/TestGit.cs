using Nightshift.Core.Git;

namespace Nightshift.Dispatch.Tests;

/// <summary>A fact that needs a real git. Skipped, with a reason, without one.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class GitFactAttribute : FactAttribute
{
    public GitFactAttribute()
    {
        if (!TestGit.Available)
        {
            Skip = "git is not installed or not on PATH, so this test needs it and was skipped";
        }
    }
}

/// <summary>A fact that needs both git and Docker.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class DockerGitFactAttribute : FactAttribute
{
    public DockerGitFactAttribute()
    {
        if (!TestGit.Available)
        {
            Skip = "git is not installed or not on PATH, so this test needs it and was skipped";
        }
        else if (!DockerAvailability.IsAvailable)
        {
            Skip = $"needs Docker, skipped: {DockerAvailability.Reason}";
        }
    }
}

internal static class TestGit
{
    private static readonly Dictionary<string, string> Identity = new()
    {
        ["GIT_AUTHOR_NAME"] = "Test Author",
        ["GIT_AUTHOR_EMAIL"] = "author@example.test",
        ["GIT_COMMITTER_NAME"] = "Test Committer",
        ["GIT_COMMITTER_EMAIL"] = "committer@example.test",
    };

    public static bool Available { get; } = GitRunner.IsAvailable();

    public static async Task<string> RunAsync(string? dir, params string[] args) =>
        await GitRunner.RunOrThrowAsync(dir, ["-c", "commit.gpgsign=false", "-c", "protocol.file.allow=always", .. args], Identity);
}

/// <summary>A local bare "remote" laid out like GitHub: <c>&lt;root&gt;/owner/app.git</c>, reachable through <see cref="BaseUrl"/> (file://).</summary>
internal sealed class TestRemote : IDisposable
{
    public const string ValidContract = "version: 1\ncommands:\n  setup: echo setup\n  check: echo check\n";

    private TestRemote(string root)
    {
        Root = root;
        BarePath = Path.Combine(root, "remotes", "owner", "app.git");
        WorkPath = Path.Combine(root, "work");
        BaseUrl = new Uri(Path.Combine(root, "remotes") + Path.DirectorySeparatorChar).AbsoluteUri;
    }

    public string Root { get; }

    public string BarePath { get; }

    public string WorkPath { get; }

    public string BaseUrl { get; }

    public string MainSha { get; private set; } = string.Empty;

    public static async Task<TestRemote> CreateAsync(string? contract = ValidContract, int extraCommits = 0)
    {
        var remote = new TestRemote(Path.Combine(Path.GetTempPath(), $"ns-remote-{Guid.NewGuid():N}"));
        Directory.CreateDirectory(remote.BarePath);
        Directory.CreateDirectory(remote.WorkPath);
        await TestGit.RunAsync(remote.BarePath, "init", "--bare", "-b", "main");
        await TestGit.RunAsync(remote.WorkPath, "init", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(remote.WorkPath, "README.md"), "hello\n");
        if (contract is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(remote.WorkPath, ".nightshift.yml"), contract);
        }

        await TestGit.RunAsync(remote.WorkPath, "add", "-A");
        await TestGit.RunAsync(remote.WorkPath, "commit", "-m", "initial");
        for (var i = 0; i < extraCommits; i++)
        {
            await TestGit.RunAsync(remote.WorkPath, "commit", "--allow-empty", "-m", $"filler {i}");
        }

        await TestGit.RunAsync(remote.WorkPath, "remote", "add", "origin", remote.BarePath);
        await TestGit.RunAsync(remote.WorkPath, "push", "origin", "main");
        remote.MainSha = await TestGit.RunAsync(remote.WorkPath, "rev-parse", "HEAD");
        return remote;
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(Root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A temp directory that cannot be removed is not a test failure.
        }
    }
}
