using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nightshift.Core;
using Nightshift.Gatekeeper.Git;
using Nightshift.Gatekeeper.Scanning;

namespace Nightshift.Gatekeeper;

/// <summary>
/// Decides whether a bundle may be published (ADR 0003). It trusts only the request's metadata
/// (from the Dispatcher's database), its own allow-list and a clone it makes itself. Everything in
/// the bundle and in result.json is data to be checked. All reasons found are collected.
/// </summary>
public sealed partial class BundleVerifier(
    GatekeeperOptions options,
    IRemoteUrls remotes,
    ISecretScanner scanner,
    SafeGit git)
{
    private const int MaxSymlinkTargetBytes = 4096;
    private const int MaxListedPaths = 10;
    private const int MaxScannedCommits = 200;
    private const string IncomingPrefix = "refs/nightshift-incoming/";

    public async Task<Verdict> VerifyAsync(PublishRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var reasons = new List<string>();

        ValidateRequest(request, reasons);
        if (reasons.Count > 0)
        {
            return new Refused(reasons);
        }

        if (!options.IsRepoAllowed(request.Repo))
        {
            return new Refused([$"repo {request.Repo} is not on the Gatekeeper's allow-list"]);
        }

        if (request.Bundle.Length == 0)
        {
            return new Refused(["the bundle is empty"]);
        }

        if (request.Bundle.Length > options.MaxBundleBytes)
        {
            return new Refused([$"the bundle is {request.Bundle.Length} bytes; the limit is {options.MaxBundleBytes}"]);
        }

        var claimedSummary = CheckResultJson(request, reasons);

        var workspace = VerifiedClone.Create(options.ResolveWorkRoot());
        var keep = false;
        try
        {
            var accepted = await VerifyInCloneAsync(request, workspace, claimedSummary, reasons, cancellationToken);
            if (reasons.Count > 0 || accepted is null)
            {
                return new Refused(reasons.Count > 0 ? reasons : ["the bundle could not be verified"]);
            }

            keep = true;
            return accepted;
        }
        finally
        {
            if (!keep)
            {
                workspace.Dispose();
            }
        }
    }

    private static void ValidateRequest(PublishRequest request, List<string> reasons)
    {
        if (request.ShiftId is null || !ShiftIdPattern().IsMatch(request.ShiftId))
        {
            reasons.Add("the shift id is not valid (lowercase letters, digits and dashes, at most 64)");
        }

        if (request.Repo is null || !RepoName().IsMatch(request.Repo) || request.Repo.Contains("..", StringComparison.Ordinal) || RepoDots().IsMatch(request.Repo))
        {
            reasons.Add("the repo is not a valid owner/name");
        }

        if (request.BaseSha is null || !Sha().IsMatch(request.BaseSha))
        {
            reasons.Add("the base SHA is not a full 40-character lowercase commit id");
        }

        if (!IsSaneRef(request.BaseRef))
        {
            reasons.Add("the base ref is not a plain branch name");
        }

        if (request.IssueNumber < 1)
        {
            reasons.Add("the issue number must be positive");
        }

        if (request.Attempt < 1)
        {
            reasons.Add("the attempt must be positive");
        }
    }

    private static bool IsSaneRef(string? name) =>
        name is not null
        && SafeRef().IsMatch(name)
        && !name.Contains("..", StringComparison.Ordinal)
        && !name.Contains("//", StringComparison.Ordinal)
        && !name.StartsWith('/')
        && !name.StartsWith('-')
        && !name.EndsWith('/')
        && !name.EndsWith('.')
        && !name.EndsWith(".lock", StringComparison.Ordinal)
        && !name.Contains("/.", StringComparison.Ordinal)
        && !name.StartsWith('.');

    /// <summary>
    /// result.json. The only thing taken from result.json is its summary text; its base
    /// SHA is only compared with the Dispatcher's. Returns the summary, or null.
    /// </summary>
    private string? CheckResultJson(PublishRequest request, List<string> reasons)
    {
        if (request.ResultJson.Length > options.MaxResultBytes)
        {
            reasons.Add($"result.json is {request.ResultJson.Length} bytes; the limit is {options.MaxResultBytes}");
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(request.ResultJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                reasons.Add("result.json is not a JSON object");
                return null;
            }

            if (!doc.RootElement.TryGetProperty("base_sha", out var claimed) || claimed.ValueKind != JsonValueKind.String)
            {
                reasons.Add("result.json does not state a base_sha");
            }
            else if (!string.Equals(claimed.GetString(), request.BaseSha, StringComparison.Ordinal))
            {
                reasons.Add($"result.json claims base_sha {Display(claimed.GetString() ?? string.Empty, 64)}, which is not the base the Dispatcher recorded ({request.BaseSha})");
            }

            return doc.RootElement.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.String
                ? summary.GetString()
                : null;
        }
        catch (JsonException)
        {
            reasons.Add("result.json is not valid JSON");
            return null;
        }
    }

    private async Task<Accepted?> VerifyInCloneAsync(
        PublishRequest request,
        VerifiedClone workspace,
        string? agentSummary,
        List<string> reasons,
        CancellationToken ct)
    {
        var url = remotes.UrlFor(request.Repo);
        var repo = workspace.RepoPath;
        var branch = $"nightshift/{request.ShiftId}";
        var expectedRef = $"refs/heads/{branch}";
        var incomingRef = IncomingPrefix + request.ShiftId;

        // Step 3: our own bare clone of the base branch, no checkout, no submodules.
        var clone = await git.RunAsync(
            null,
            ["clone", "--bare", "--single-branch", "--no-tags", "--no-recurse-submodules", "--branch", request.BaseRef, "--", url, repo],
            ct,
            remoteUrl: url);
        if (!clone.Succeeded)
        {
            throw new GatekeeperUnavailableException($"could not clone {request.Repo} at {request.BaseRef}: {SafeGit.Shorten(clone.StdErr)}");
        }

        var baseRefName = $"refs/heads/{request.BaseRef}";
        var tip = await git.RunAsync(repo, ["rev-parse", "--verify", "--quiet", baseRefName + "^{commit}"], ct);
        if (!tip.Succeeded)
        {
            reasons.Add($"{request.BaseRef} is not a branch of {request.Repo}");
            return null;
        }

        var baseCommit = await git.RunAsync(repo, ["cat-file", "-e", request.BaseSha + "^{commit}"], ct);
        if (!baseCommit.Succeeded)
        {
            reasons.Add($"the base commit {request.BaseSha} is not in the history of {request.Repo}@{request.BaseRef} (forged or stale base)");
            return null;
        }

        var onBranch = await git.RunAsync(repo, ["merge-base", "--is-ancestor", request.BaseSha, baseRefName], ct);
        if (onBranch.ExitCode != 0)
        {
            reasons.Add($"the base commit {request.BaseSha} is not on {request.BaseRef} of {request.Repo}");
            return null;
        }

        // Step 4: the bundle must be valid, hold exactly one ref, and that ref must be ours.
        await File.WriteAllBytesAsync(workspace.BundlePath, request.Bundle.ToArray(), ct);
        var verify = await git.RunAsync(repo, ["bundle", "verify", workspace.BundlePath], ct);
        if (!verify.Succeeded)
        {
            reasons.Add($"git bundle verify failed: {SafeGit.Shorten(verify.StdErr)}");
            return null;
        }

        var heads = await git.RunAsync(repo, ["bundle", "list-heads", workspace.BundlePath], ct);
        if (!heads.Succeeded)
        {
            reasons.Add($"git bundle list-heads failed: {SafeGit.Shorten(heads.StdErr)}");
            return null;
        }

        var refs = heads.StdOut
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Contains(' ', StringComparison.Ordinal) ? line[(line.IndexOf(' ', StringComparison.Ordinal) + 1)..] : line)
            .ToList();
        if (refs.Count != 1 || refs[0] != expectedRef)
        {
            var found = refs.Count == 0 ? "none" : string.Join(", ", refs.Take(MaxListedPaths).Select(r => Display(r, 100)));
            reasons.Add($"the bundle must hold exactly one ref, {expectedRef}; it holds: {found}");
            return null;
        }

        var fetch = await git.RunAsync(
            repo,
            ["fetch", "--quiet", "--no-tags", "--no-recurse-submodules", "--no-write-fetch-head", "--", workspace.BundlePath, $"{expectedRef}:{incomingRef}"],
            ct,
            allowLocalFile: true);
        if (!fetch.Succeeded)
        {
            reasons.Add($"fetching the bundle failed its object checks: {SafeGit.Shorten(fetch.StdErr)}");
            return null;
        }

        var head = (await git.RunOrThrowAsync(repo, ["rev-parse", "--verify", incomingRef + "^{commit}"], ct)).Trim();

        // Step 5: ancestry and commit count.
        var descends = await git.RunAsync(repo, ["merge-base", "--is-ancestor", request.BaseSha, head], ct);
        if (descends.ExitCode != 0)
        {
            reasons.Add($"the branch head {head[..7]} does not descend from the base commit {request.BaseSha[..7]}");
        }

        // Step 7: the contract, from the base commit only.
        var contract = await ReadContractAsync(repo, request.BaseSha, reasons, ct);

        var commitCount = 0;
        if (descends.ExitCode == 0)
        {
            commitCount = int.Parse(
                await git.RunOrThrowAsync(repo, ["rev-list", "--count", $"{request.BaseSha}..{head}"], ct),
                CultureInfo.InvariantCulture);
            var max = contract?.MaxCommits ?? RepoContract.DefaultMaxCommits;
            if (commitCount < 1)
            {
                reasons.Add("the bundle has no commits beyond the base");
            }
            else if (commitCount > max)
            {
                reasons.Add($"the bundle has {commitCount} commits; the limit is {max}");
            }
        }

        var changedPaths = new List<string>();
        var commits = new List<CommitInfo>();
        if (descends.ExitCode == 0 && commitCount is >= 1 and <= MaxScannedCommits)
        {
            // Step 8: protected paths, in the net diff and in every commit.
            var rules = contract is null ? null : ProtectedPaths.FromContract(contract);
            var net = ParseRaw(await git.RunOrThrowAsync(repo, DiffTreeArgs(request.BaseSha, head), ct));
            changedPaths.AddRange(net.SelectMany(c => c.OldPath is null ? [c.Path] : new[] { c.OldPath, c.Path }).Distinct());
            await AnalyzeAsync(repo, net, rules, "the net diff", reasons, ct);

            var lines = (await git.RunOrThrowAsync(repo, ["rev-list", "--parents", "--reverse", $"{request.BaseSha}..{head}"], ct))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var line in lines)
            {
                var ids = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var sha = ids[0];
                var parents = ids.Skip(1).ToList();
                commits.Add(await ReadCommitAsync(repo, sha, ct));
                var scope = $"commit {sha[..7]}";
                if (parents.Count == 0)
                {
                    reasons.Add($"{scope} is a root commit; history that does not come from the base is not accepted");
                    continue;
                }

                foreach (var parent in parents)
                {
                    var changes = ParseRaw(await git.RunOrThrowAsync(repo, DiffTreeArgs(parent, sha), ct));
                    await AnalyzeAsync(repo, changes, rules, scope, reasons, ct);
                }
            }

            // Step 9: secrets, in the patches and in the messages.
            await ScanAsync(new ScanRequest(repo, request.BaseSha, head, commits), reasons, ct);
        }

        return reasons.Count > 0
            ? null
            : new Accepted(head, commits, changedPaths) { AgentSummary = agentSummary, Workspace = workspace };
    }

    private async Task<RepoContract?> ReadContractAsync(string repo, string baseSha, List<string> reasons, CancellationToken ct)
    {
        var spec = $"{baseSha}:{RepoContract.FileName}";
        var kind = await git.RunAsync(repo, ["cat-file", "-t", spec], ct);
        if (!kind.Succeeded || kind.StdOut.Trim() != "blob")
        {
            reasons.Add($"the repo has no {RepoContract.FileName} at the base commit, so every push is refused");
            return null;
        }

        var size = await git.RunOrThrowAsync(repo, ["cat-file", "-s", spec], ct);
        if (!long.TryParse(size, CultureInfo.InvariantCulture, out var bytes) || bytes > RepoContract.MaxBytes)
        {
            reasons.Add($"{RepoContract.FileName} at the base commit is larger than {RepoContract.MaxBytes} bytes, so every push is refused");
            return null;
        }

        var text = await git.RunOrThrowAsync(repo, ["show", spec], ct);
        try
        {
            return RepoContract.Parse(text);
        }
        catch (RepoContractException e)
        {
            // A malformed contract, including a malformed protected section, refuses every push.
            reasons.Add($"{RepoContract.FileName} at the base commit is invalid, so every push is refused: {string.Join("; ", e.Problems)}");
            return null;
        }
    }

    private async Task ScanAsync(ScanRequest request, List<string> reasons, CancellationToken ct)
    {
        ScanResult result;
        try
        {
            result = await scanner.ScanAsync(request, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            result = ScanResult.Unavailable(e.GetType().Name);
        }

        if (!result.Completed)
        {
            reasons.Add($"the secret scan could not run ({Display(result.Failure ?? "unknown error", 300)}); not publishing unscanned changes");
        }
        else if (result.Findings.Count > 0)
        {
            var shown = result.Findings.Take(MaxListedPaths).Select(f => Display(f, 200));
            var more = result.Findings.Count > MaxListedPaths ? $" (and {result.Findings.Count - MaxListedPaths} more)" : string.Empty;
            reasons.Add($"the secret scan found {result.Findings.Count} potential secret(s): {string.Join("; ", shown)}{more}");
        }
    }

    private async Task<CommitInfo> ReadCommitAsync(string repo, string sha, CancellationToken ct)
    {
        var raw = await git.RunOrThrowAsync(repo, ["cat-file", "commit", sha], ct);
        var split = raw.IndexOf("\n\n", StringComparison.Ordinal);
        var message = split < 0 ? string.Empty : raw[(split + 2)..];
        var subject = message.Split('\n', 2)[0].Trim();
        return new CommitInfo(sha, subject, message);
    }

    private static List<string> DiffTreeArgs(string from, string to) =>
        ["diff-tree", "-r", "-z", "--raw", "-M", "--no-abbrev", "--no-ext-diff", "--no-textconv", from, to];

    /// <summary>Reads a tree diff and records every problem in it: gitlinks, protected paths, symlinks into protected paths.</summary>
    private async Task AnalyzeAsync(
        string repo,
        List<Change> changes,
        ProtectedPaths? rules,
        string scope,
        List<string> reasons,
        CancellationToken ct)
    {
        var gitlinks = new List<string>();
        var touched = new List<string>();
        var links = new List<string>();
        foreach (var change in changes)
        {
            if (change.OldMode == "160000" || change.NewMode == "160000")
            {
                gitlinks.Add(Display(change.Path, 200));
            }

            if (rules is not null)
            {
                var hit = change.Paths.Any(p => rules.IsProtected(p));
                if (hit)
                {
                    touched.Add($"{Display(change.Path, 200)} ({change.Describe()})"
                        + (change.OldPath is null ? string.Empty : $" from {Display(change.OldPath, 200)}"));
                }

                if (change.NewMode == "120000")
                {
                    var target = await ReadSymlinkTargetAsync(repo, change.NewSha, ct);
                    if (target is null)
                    {
                        links.Add($"{Display(change.Path, 200)} has a target too long to check");
                    }
                    else if (rules.WhyLinkTarget(change.Path, target) is { } resolved)
                    {
                        links.Add($"{Display(change.Path, 200)} points into protected path {Display(resolved, 200)}");
                    }
                }
            }
        }

        if (gitlinks.Count > 0)
        {
            reasons.Add($"{scope} changes a submodule (gitlink): {Join(gitlinks)}");
        }

        if (touched.Count > 0)
        {
            reasons.Add($"{scope} changes protected path(s): {Join(touched)}");
        }

        if (links.Count > 0)
        {
            reasons.Add($"{scope} adds a symlink into protected paths: {Join(links)}");
        }
    }

    private static string Join(List<string> items) =>
        string.Join(", ", items.Take(MaxListedPaths)) + (items.Count > MaxListedPaths ? $" (and {items.Count - MaxListedPaths} more)" : string.Empty);

    private async Task<string?> ReadSymlinkTargetAsync(string repo, string blobSha, CancellationToken ct)
    {
        var size = await git.RunOrThrowAsync(repo, ["cat-file", "-s", blobSha], ct);
        if (!int.TryParse(size, CultureInfo.InvariantCulture, out var length) || length > MaxSymlinkTargetBytes)
        {
            return null;
        }

        var result = await git.RunAsync(repo, ["cat-file", "blob", blobSha], ct);
        return result.Succeeded ? result.StdOut : null;
    }

    /// <summary>Parses <c>git diff-tree -z --raw</c>: <c>:oldmode newmode oldsha newsha status NUL path NUL [path2 NUL]</c>.</summary>
    internal static List<Change> ParseRaw(string output)
    {
        var tokens = output.Split('\0');
        var changes = new List<Change>();
        var i = 0;
        while (i < tokens.Length)
        {
            var header = tokens[i];
            if (header.Length == 0)
            {
                i++;
                continue;
            }

            var fields = header.TrimStart(':').Split(' ');
            if (header[0] != ':' || fields.Length < 5)
            {
                throw new InvalidOperationException("git printed a diff the Gatekeeper cannot read");
            }

            var status = fields[4];
            if (status[0] is 'R' or 'C')
            {
                changes.Add(new Change(status, fields[0], fields[1], fields[2], fields[3], tokens[i + 2], tokens[i + 1]));
                i += 3;
            }
            else
            {
                changes.Add(new Change(status, fields[0], fields[1], fields[2], fields[3], tokens[i + 1], null));
                i += 2;
            }
        }

        return changes;
    }

    /// <summary>One entry of a tree diff.</summary>
    internal sealed record Change(string Status, string OldMode, string NewMode, string OldSha, string NewSha, string Path, string? OldPath)
    {
        public IEnumerable<string> Paths => OldPath is null ? [Path] : [OldPath, Path];

        public string Describe() => Status[0] switch
        {
            'A' => "added",
            'D' => "deleted",
            'R' => "renamed",
            'C' => "copied",
            'T' => "type changed",
            'M' when OldMode != NewMode => "mode changed",
            _ => "modified",
        };
    }

    /// <summary>Text from outside, made safe to put in a reason: control characters dropped, length capped.</summary>
    private static string Display(string text, int max)
    {
        var clean = new string(text.Select(c => char.IsControl(c) ? '?' : c).ToArray());
        return clean.Length <= max ? clean : clean[..max] + "...";
    }

    // \z, not $: in .NET, $ also matches before a trailing newline.
    [GeneratedRegex(@"^[A-Za-z0-9-]+/[A-Za-z0-9._-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepoName();

    // A name made only of dots ("owner/." or "owner/...") is not a repo.
    [GeneratedRegex(@"/\.+\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepoDots();

    [GeneratedRegex(@"^[a-z0-9-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ShiftIdPattern();

    [GeneratedRegex(@"^[0-9a-f]{40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha();

    [GeneratedRegex(@"^[A-Za-z0-9._/-]{1,100}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeRef();
}
