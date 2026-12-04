using Nightshift.Cli;
using Nightshift.Core.Git;

namespace Nightshift.Tests;

internal static class TestGit
{
    private static readonly Lazy<bool> Probe = new(() =>
    {
        Isolate();
        return GitRunner.IsAvailable();
    });

    public static bool Available => Probe.Value;

    /// <summary>Points git at an empty global config so the developer's settings never leak into a test.</summary>
    public static void Isolate()
    {
        var empty = Path.Combine(Path.GetTempPath(), "nightshift-tests-empty-gitconfig");
        File.WriteAllText(empty, string.Empty);
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", empty);
        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
    }
}

/// <summary>A real git repository in a temp directory, removed on dispose.</summary>
internal sealed class TestRepo : IDisposable
{
    private TestRepo(string path)
    {
        Path = path;
    }

    public string Path { get; }

    public static async Task<TestRepo> CreateAsync()
    {
        TestGit.Isolate();
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nightshift-test-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(path);
        var repo = new TestRepo(path);
        await GitRunner.RunOrThrowAsync(path, ["init", "-q", "-b", "main"]);
        return repo;
    }

    public void Write(string relativePath, string content)
    {
        var full = System.IO.Path.Combine(Path, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    /// <summary>Stages everything, commits it and returns the new commit id.</summary>
    public async Task<string> CommitAllAsync(string message)
    {
        await GitRunner.RunOrThrowAsync(Path, ["add", "-A"]);
        await GitRunner.RunOrThrowAsync(Path, ["-c", "user.name=Test", "-c", "user.email=test@example.com", "commit", "-q", "-m", message]);
        return await GitRunner.RunOrThrowAsync(Path, ["rev-parse", "HEAD"]);
    }

    public void Dispose() => RunLocalCommand.DeleteDirectory(Path);
}
