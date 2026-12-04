namespace Nightshift.Dispatcher.Readiness;

/// <summary>
/// An issue as GitHub reports it at one moment. Title and body are untrusted text. The shift is built
/// from this same snapshot that readiness was judged on, so nothing can change between the two.
/// </summary>
public sealed record IssueSnapshot(
    string State,
    bool IsPullRequest,
    IReadOnlyList<string> Labels,
    string Title,
    string Body,
    string? Author,
    DateTimeOffset? LastEditedAt,
    DateTimeOffset? ReadyLabeledAt,
    string? ReadyLabelEventId);

/// <summary>Reads an issue from GitHub with the read-only token.</summary>
public interface IIssueReader
{
    /// <exception cref="IssueReadException">The issue could not be read (not found, no access, GitHub unreachable).</exception>
    Task<IssueSnapshot> ReadAsync(string repo, int number, CancellationToken cancellationToken);
}

/// <summary>An open issue that carries the ready label, as the poller sees it. Only identifiers: no title or body.</summary>
/// <param name="Number">The issue number.</param>
/// <param name="IsPullRequest">True for a pull request, which is never queued.</param>
/// <param name="LabelEventId">GitHub's id of the latest event that added the label, or null if it is older than the last 20 label events.</param>
public sealed record ReadyIssue(int Number, bool IsPullRequest, string? LabelEventId);

/// <summary>Lists the open issues that carry a label, with the read-only token (the poller's view of GitHub).</summary>
public interface IReadyIssueLister
{
    /// <exception cref="IssueReadException">The repo could not be listed (not found, no access, GitHub unreachable).</exception>
    Task<IReadOnlyList<ReadyIssue>> ListReadyAsync(string repo, string label, CancellationToken cancellationToken);
}

/// <summary>An issue could not be read. The message never holds a token.</summary>
public sealed class IssueReadException : Exception
{
    public IssueReadException()
    {
    }

    public IssueReadException(string message)
        : base(message)
    {
    }

    public IssueReadException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
