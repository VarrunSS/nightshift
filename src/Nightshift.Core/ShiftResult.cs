namespace Nightshift.Core;

public static class ShiftStatus
{
    public const string Changes = "changes";
    public const string NoChanges = "no_changes";
    public const string Failed = "failed";
}

public sealed record RehearsalAttempt(int Attempt, bool Ok);

/// <summary>
/// What the agent host writes to <c>result.json</c>. Every field is data from an untrusted
/// process: <see cref="Summary"/> and <see cref="Reason"/> may contain anything.
/// </summary>
public sealed record ShiftResult(
    string ShiftId,
    string Status,
    string? Reason,
    string BaseSha,
    string? HeadSha,
    int Commits,
    string? Summary,
    IReadOnlyList<RehearsalAttempt> Rehearsals,
    bool RateLimited,
    string? RateLimitResetsAt,
    string Adapter,
    string Auth,
    bool TranscriptTruncated = false,
    string? Model = null);
