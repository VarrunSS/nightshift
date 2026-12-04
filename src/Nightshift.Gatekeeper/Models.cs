namespace Nightshift.Gatekeeper;

/// <summary>
/// One request to publish a shift. The first six fields are trusted metadata the Dispatcher read
/// from its database; <see cref="Bundle"/> and <see cref="ResultJson"/> are untrusted bytes that
/// came out of the workbench.
/// </summary>
public sealed record PublishRequest(
    string ShiftId,
    string Repo,
    string BaseRef,
    string BaseSha,
    int IssueNumber,
    int Attempt,
    ReadOnlyMemory<byte> Bundle,
    ReadOnlyMemory<byte> ResultJson);

/// <summary>A commit in the verified range. <see cref="Message"/> is untrusted agent text.</summary>
public sealed record CommitInfo(string Sha, string Subject, string Message);

/// <summary>The outcome of verifying a bundle. Dispose it to delete the scratch clone behind an <see cref="Accepted"/>.</summary>
public abstract record Verdict : IDisposable
{
    public virtual void Dispose() => GC.SuppressFinalize(this);
}

/// <summary>The bundle passed every check. The verified clone is kept so the publisher can push from it.</summary>
public sealed record Accepted(
    string HeadSha,
    IReadOnlyList<CommitInfo> Commits,
    IReadOnlyList<string> ChangedPaths) : Verdict
{
    /// <summary>The agent's summary text from result.json (untrusted; sanitised before it reaches GitHub).</summary>
    public string? AgentSummary { get; init; }

    internal VerifiedClone? Workspace { get; init; }

    public override void Dispose()
    {
        Workspace?.Dispose();
        base.Dispose();
    }
}

/// <summary>The bundle failed at least one check. Every reason found is listed.</summary>
public sealed record Refused(IReadOnlyList<string> Reasons) : Verdict;

/// <summary>What is stored and returned for a request: the final, serialisable outcome.</summary>
public sealed record GateOutcome(string Verdict, IReadOnlyList<string> Reasons, string? HeadSha, string? PrUrl)
{
    public const string AcceptedVerdict = "accepted";
    public const string RefusedVerdict = "refused";

    public static GateOutcome Refuse(IReadOnlyList<string> reasons, string? headSha = null) =>
        new(RefusedVerdict, reasons, headSha, null);

    public static GateOutcome Accept(string headSha, string prUrl) =>
        new(AcceptedVerdict, [], headSha, prUrl);
}

/// <summary>
/// Something outside the bundle is wrong (the remote cannot be reached, git cannot run). This is
/// not a verdict on the bundle, so nothing is stored and the caller may retry.
/// </summary>
public sealed class GatekeeperUnavailableException : Exception
{
    public GatekeeperUnavailableException()
    {
    }

    public GatekeeperUnavailableException(string message)
        : base(message)
    {
    }

    public GatekeeperUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
