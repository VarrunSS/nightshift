namespace Nightshift.Tests.Gatekeeper;

/// <summary>
/// The Gatekeeper opens draft PRs and pushes new branches. It must have no code that merges, closes,
/// force-pushes or deletes a branch. This scans its source for the words such code would need.
/// This test file is outside the scanned folder, so it may name them.
/// </summary>
public class NoMergeOrForceTests
{
    private static readonly string[] Forbidden = ["Merge", "MergeAsync", "--force", "+refs", "ForcePush", "DeleteBranch"];

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Nightshift.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("could not find the repo root from " + AppContext.BaseDirectory);
    }

    private static List<string> GatekeeperSources()
    {
        var root = Path.Combine(RepoRoot(), "src", "Nightshift.Gatekeeper");
        return Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path =>
            {
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                return !relative.StartsWith("bin/", StringComparison.Ordinal) && !relative.StartsWith("obj/", StringComparison.Ordinal);
            })
            .ToList();
    }

    [Fact]
    public void TheScanFindsTheGatekeepersSourceFiles()
    {
        // Guards against the scan passing because it looked at nothing.
        var files = GatekeeperSources();

        Assert.Contains(files, f => f.EndsWith("BundleVerifier.cs", StringComparison.Ordinal));
        Assert.Contains(files, f => f.EndsWith("Publisher.cs", StringComparison.Ordinal));
        Assert.Contains(files, f => f.EndsWith("Program.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void NoGatekeeperSourceMentionsMergingForcingOrDeletingBranches()
    {
        var hits = new List<string>();
        foreach (var file in GatekeeperSources())
        {
            var text = File.ReadAllText(file);
            hits.AddRange(Forbidden.Where(word => text.Contains(word, StringComparison.Ordinal)).Select(word => $"{Path.GetFileName(file)}: {word}"));
        }

        Assert.Empty(hits);
    }

    [Fact]
    public void ThePullRequestSeamHasExactlyOneMethodAndItOnlyFindsOrOpensADraft()
    {
        var methods = typeof(Nightshift.Gatekeeper.Publishing.IPullRequests).GetMethods();

        var method = Assert.Single(methods);
        Assert.Equal("FindOrOpenDraftAsync", method.Name);
    }
}
