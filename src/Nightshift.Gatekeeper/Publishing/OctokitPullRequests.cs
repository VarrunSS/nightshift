using Octokit;

namespace Nightshift.Gatekeeper.Publishing;

/// <summary>
/// Opens draft PRs through Octokit with the write token. NOT VERIFIED against real GitHub: tests use
/// a fake. It reuses an open PR for the same head branch and never touches one it did not open.
/// </summary>
public sealed class OctokitPullRequests : IPullRequests
{
    private readonly GitHubClient _client;

    public OctokitPullRequests(string writeToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(writeToken);
        _client = new GitHubClient(new ProductHeaderValue("nightshift-gatekeeper"))
        {
            Credentials = new Credentials(writeToken),
        };
    }

    public async Task<string> FindOrOpenDraftAsync(
        string repo,
        string headBranch,
        string baseRef,
        string title,
        string body,
        CancellationToken cancellationToken)
    {
        var parts = repo.Split('/');
        var owner = parts[0];
        var name = parts[1];

        var existing = await _client.PullRequest.GetAllForRepository(
            owner,
            name,
            new PullRequestRequest { State = ItemStateFilter.Open, Head = $"{owner}:{headBranch}", Base = baseRef });
        cancellationToken.ThrowIfCancellationRequested();
        if (existing.Count > 0)
        {
            return existing[0].HtmlUrl;
        }

        var created = await _client.PullRequest.Create(
            owner,
            name,
            new NewPullRequest(title, headBranch, baseRef)
            {
                Body = body,
                Draft = true,
                MaintainerCanModify = false,
            });
        return created.HtmlUrl;
    }
}

/// <summary>Used when no write token is configured (Development with only local remotes). Any attempt to open a PR fails loudly.</summary>
public sealed class NoTokenPullRequests : IPullRequests
{
    public Task<string> FindOrOpenDraftAsync(string repo, string headBranch, string baseRef, string title, string body, CancellationToken cancellationToken) =>
        throw new GatekeeperUnavailableException("NIGHTSHIFT_GITHUB_WRITE_TOKEN is not set, so no pull request can be opened");
}
