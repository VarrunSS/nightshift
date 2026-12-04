namespace Nightshift.Gatekeeper.Publishing;

/// <summary>
/// The pull request side of GitHub, narrowed to the one thing the Gatekeeper may do. There is no
/// method to close or complete a PR, by design.
/// </summary>
public interface IPullRequests
{
    /// <summary>Returns the URL of the open PR for <paramref name="headBranch"/>, opening a draft one if none exists.</summary>
    Task<string> FindOrOpenDraftAsync(
        string repo,
        string headBranch,
        string baseRef,
        string title,
        string body,
        CancellationToken cancellationToken);
}
