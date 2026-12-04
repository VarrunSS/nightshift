using System.Text;
using Nightshift.Core.Git;
using Nightshift.Gatekeeper;
using Nightshift.Gatekeeper.Git;
using Nightshift.Gatekeeper.Publishing;
using Nightshift.Gatekeeper.Scanning;

namespace Nightshift.Tests.Gatekeeper;

/// <summary>Maps a repo name to a local bare repo, so tests never touch the network.</summary>
internal sealed class FakeRemoteUrls(string url) : IRemoteUrls
{
    public string UrlFor(string repo) => url;
}

internal sealed class FakeScanner(ScanResult? result = null) : ISecretScanner
{
    public ScanResult Result { get; set; } = result ?? ScanResult.Clean;

    public List<ScanRequest> Requests { get; } = [];

    public Task<ScanResult> ScanAsync(ScanRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return Task.FromResult(Result);
    }
}

internal sealed class FakePullRequests : IPullRequests
{
    public List<(string Repo, string Head, string Base, string Title, string Body)> Calls { get; } = [];

    public string Url { get; set; } = "https://github.com/acme/widgets/pull/1";

    public Task<string> FindOrOpenDraftAsync(string repo, string headBranch, string baseRef, string title, string body, CancellationToken cancellationToken)
    {
        Calls.Add((repo, headBranch, baseRef, title, body));
        return Task.FromResult(Url);
    }
}

/// <summary>
/// A bare "remote" whose <c>main</c> holds a contract and some files, plus a work clone where the
/// test makes the agent's commits on <c>nightshift/&lt;id&gt;</c> and turns them into a bundle.
/// </summary>
internal sealed class GateWorld : IDisposable
{
    public const string Repo = "acme/widgets";
    public const string DefaultShiftId = "shift-1";
    public const string BaseContract = "version: 1\ncommands:\n  setup: echo setup\n  check: echo check\n";

    private readonly List<(string Mode, string Sha, string Path)> _pendingIndex = [];

    private GateWorld(string root)
    {
        Root = root;
        RemotePath = Path.Combine(root, "remote.git");
        WorkPath = Path.Combine(root, "work");
        ScratchPath = Path.Combine(root, "scratch");
        RemoteUrl = new Uri(RemotePath).AbsoluteUri;
    }

    public string Root { get; }

    public string RemotePath { get; }

    public string WorkPath { get; }

    public string ScratchPath { get; }

    public string RemoteUrl { get; }

    public string BaseSha { get; private set; } = string.Empty;

    public string ShiftId { get; set; } = DefaultShiftId;

    public string Branch => "nightshift/" + ShiftId;

    public static async Task<GateWorld> CreateAsync(string contract = BaseContract, IReadOnlyDictionary<string, string>? extraBaseFiles = null)
    {
        _ = TestGit.Available; // isolates git config once for the process
        var world = new GateWorld(Path.Combine(Path.GetTempPath(), "nightshift-gate-" + Guid.NewGuid().ToString("N")[..12]));
        Directory.CreateDirectory(world.Root);
        await GitAsync(world.Root, "init", "-q", "--bare", "-b", "main", world.RemotePath);
        await GitAsync(world.Root, "init", "-q", "-b", "main", world.WorkPath);
        await GitAsync(world.WorkPath, "config", "core.ignorecase", "false");
        await GitAsync(world.WorkPath, "config", "core.autocrlf", "false");
        world.Write(".nightshift.yml", contract);
        world.Write("README.md", "# widgets\n");
        world.Write("src/app.txt", "one\n");
        world.Write("docs/notes.md", "notes\n");
        world.Write(".github/workflows/ci.yml", "name: ci\n");
        world.Write("CODEOWNERS", "* @acme/owners\n");
        foreach (var (path, text) in extraBaseFiles ?? new Dictionary<string, string>())
        {
            world.Write(path, text);
        }

        world.BaseSha = await world.CommitAsync("base");
        await GitAsync(world.WorkPath, "push", "-q", world.RemotePath, "main");
        await GitAsync(world.WorkPath, "checkout", "-q", "-b", world.Branch);
        return world;
    }

    public void Write(string relativePath, string content)
    {
        var full = Path.Combine(WorkPath, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    public void Delete(string relativePath) => File.Delete(Path.Combine(WorkPath, relativePath));

    public void Move(string from, string to)
    {
        var target = Path.Combine(WorkPath, to);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Move(Path.Combine(WorkPath, from), target);
    }

    /// <summary>Stages a regular file straight into the index, so a path that differs only in case can exist.</summary>
    public async Task StageBlobAsync(string path, string content, string mode = "100644")
    {
        var temp = Path.Combine(Root, "blob-" + Guid.NewGuid().ToString("N")[..8]);
        await File.WriteAllTextAsync(temp, content);
        var sha = await GitAsync(WorkPath, "hash-object", "-w", temp);
        _pendingIndex.Add((mode, sha, path));
    }

    public Task StageSymlinkAsync(string path, string target) => StageBlobAsync(path, target, "120000");

    public void StageGitlink(string path) => _pendingIndex.Add(("160000", BaseSha, path));

    public async Task<string> CommitAsync(string message)
    {
        await GitAsync(WorkPath, "add", "-A");
        foreach (var (mode, sha, path) in _pendingIndex)
        {
            await GitAsync(WorkPath, "update-index", "--add", "--cacheinfo", $"{mode},{sha},{path}");
        }

        _pendingIndex.Clear();
        await GitAsync(WorkPath, "-c", "user.name=Agent", "-c", "user.email=agent@example.com", "commit", "-q", "-m", message);
        return await GitAsync(WorkPath, "rev-parse", "HEAD");
    }

    /// <summary>A normal agent change: one new file in a normal place.</summary>
    public Task<string> CommitCleanChangeAsync(string name = "feature.txt") =>
        WriteAndCommitAsync(name, "feature\n", "Add " + name);

    public Task<string> WriteAndCommitAsync(string path, string content, string message)
    {
        Write(path, content);
        return CommitAsync(message);
    }

    public async Task<byte[]> BundleAsync(params string[] refsAndExcludes)
    {
        var file = Path.Combine(Root, "out-" + Guid.NewGuid().ToString("N")[..8] + ".bundle");
        var args = new List<string> { "bundle", "create", file };
        args.AddRange(refsAndExcludes.Length == 0 ? [$"refs/heads/{Branch}", "^" + BaseSha] : refsAndExcludes);
        await GitAsync(WorkPath, args.ToArray());
        return await File.ReadAllBytesAsync(file);
    }

    public static async Task<string> GitAsync(string workDir, params string[] args) =>
        await GitRunner.RunOrThrowAsync(workDir, args);

    public Task<string> GitInWorkAsync(params string[] args) => GitAsync(WorkPath, args);

    public string ResultJson(string? baseSha = null, string summary = "Fixed it.") =>
        $$"""{"shift_id":"{{ShiftId}}","status":"changes","base_sha":"{{baseSha ?? BaseSha}}","summary":{{System.Text.Json.JsonSerializer.Serialize(summary)}}}""";

    public PublishRequest Request(byte[] bundle, string? resultJson = null, int attempt = 1, int issue = 7) =>
        new(ShiftId, Repo, "main", BaseSha, issue, attempt, bundle, Encoding.UTF8.GetBytes(resultJson ?? ResultJson()));

    public GatekeeperOptions Options(Action<GatekeeperOptions>? tweak = null)
    {
        var options = new GatekeeperOptions { WorkRoot = ScratchPath, GitTimeoutSeconds = 120 };
        options.AllowedRepos.Add(Repo);
        tweak?.Invoke(options);
        return options;
    }

    public BundleVerifier Verifier(ISecretScanner? scanner = null, Action<GatekeeperOptions>? tweak = null)
    {
        var options = Options(tweak);
        return new BundleVerifier(options, new FakeRemoteUrls(RemoteUrl), scanner ?? new FakeScanner(), new SafeGit(options));
    }

    public Task<Verdict> VerifyAsync(PublishRequest request, ISecretScanner? scanner = null, Action<GatekeeperOptions>? tweak = null) =>
        Verifier(scanner, tweak).VerifyAsync(request, CancellationToken.None);

    public Publisher Publisher(FakePullRequests pulls, Action<GatekeeperOptions>? tweak = null)
    {
        var options = Options(tweak);
        return new Publisher(new FakeRemoteUrls(RemoteUrl), new SafeGit(options), pulls);
    }

    public async Task<string?> RemoteBranchShaAsync(string branch)
    {
        var result = await GitRunner.RunAsync(RemotePath, ["rev-parse", "--verify", "--quiet", "refs/heads/" + branch]);
        return result.Succeeded ? result.StdOut.Trim() : null;
    }

    /// <summary>Scratch clones left behind (the Gatekeeper's own state folders start with a dot).</summary>
    public string[] Clones() =>
        Directory.Exists(ScratchPath)
            ? Directory.GetDirectories(ScratchPath).Where(d => !Path.GetFileName(d).StartsWith('.')).ToArray()
            : [];

    public void Dispose() => VerifiedCloneCleanup.Delete(Root);
}

internal static class VerifiedCloneCleanup
{
    public static void Delete(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(path, recursive: true);
    }
}
