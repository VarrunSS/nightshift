namespace Nightshift.Gatekeeper.Scanning;

/// <summary>What to scan: the commits <c>BaseSha..HeadSha</c> in the Gatekeeper's own clone, and their messages.</summary>
public sealed record ScanRequest(string RepoPath, string BaseSha, string HeadSha, IReadOnlyList<CommitInfo> Commits);

/// <summary>
/// <see cref="Completed"/> false means the scan did not run to the end (tool missing, crashed,
/// bad config); the Gatekeeper then refuses, because it will not publish unscanned changes.
/// </summary>
public sealed record ScanResult(bool Completed, IReadOnlyList<string> Findings, string? Failure)
{
    public static ScanResult Clean { get; } = new(true, [], null);

    public static ScanResult Found(params string[] findings) => new(true, findings, null);

    public static ScanResult Unavailable(string reason) => new(false, [], reason);
}

public interface ISecretScanner
{
    Task<ScanResult> ScanAsync(ScanRequest request, CancellationToken cancellationToken);
}
