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
