using Nightshift.Gatekeeper.Git;

namespace Nightshift.Gatekeeper.Publishing;

/// <summary>
/// Pushes a verified branch and opens a draft PR. The push never forces. If the branch already
/// exists on the remote at the same commit it is reused, at another commit the request is refused.
/// </summary>
public sealed class Publisher(IRemoteUrls remotes, SafeGit git, IPullRequests pullRequests)
{
    public async Task<GateOutcome> PublishAsync(PublishRequest request, Verdict verdict, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(verdict);
        if (verdict is Refused refused)
        {
            return GateOutcome.Refuse(refused.Reasons);
        }

        var accepted = (Accepted)verdict;
        var workspace = accepted.Workspace
            ?? throw new InvalidOperationException("the verified clone is gone; verify again before publishing");
        var branch = $"nightshift/{request.ShiftId}";
        var branchRef = $"refs/heads/{branch}";
        var url = remotes.UrlFor(request.Repo);

        var existing = await RemoteBranchAsync(url, branchRef, cancellationToken);
        if (existing is null)
        {
            var refspec = $"refs/nightshift-incoming/{request.ShiftId}:{branchRef}";
            await git.RunOrThrowAsync(workspace.RepoPath, ["push", "--", url, refspec], cancellationToken, remoteUrl: url);
        }
        else if (!string.Equals(existing, accepted.HeadSha, StringComparison.Ordinal))
        {
            return GateOutcome.Refuse(
                [$"the branch {branch} already exists on {request.Repo} at {existing[..Math.Min(7, existing.Length)]}, not at the verified head {accepted.HeadSha[..7]}"],
                accepted.HeadSha);
        }

        var prUrl = await pullRequests.FindOrOpenDraftAsync(
            request.Repo,
            branch,
            request.BaseRef,
            PrText.Title(request.IssueNumber),
            PrText.Body(request.IssueNumber, request.ShiftId, accepted.AgentSummary, accepted.Commits),
            cancellationToken);
        return GateOutcome.Accept(accepted.HeadSha, prUrl);
    }

    private async Task<string?> RemoteBranchAsync(string url, string branchRef, CancellationToken ct)
    {
        var listing = await git.RunOrThrowAsync(null, ["ls-remote", "--", url, branchRef], ct, remoteUrl: url);
        foreach (var line in listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split('\t');
            if (fields.Length == 2 && fields[1] == branchRef)
            {
                return fields[0];
            }
        }

        return null;
    }
}
