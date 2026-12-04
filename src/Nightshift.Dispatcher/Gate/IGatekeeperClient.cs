namespace Nightshift.Dispatcher.Gate;

/// <summary>The trusted metadata the Dispatcher sends with a bundle. Every value comes from its own database, none from the workbench.</summary>
public sealed record PublishMetadata(
    string ShiftId,
    string Repo,
    string BaseRef,
    string BaseSha,
    int IssueNumber,
    int Attempt);

public enum GateVerdictKind
{
    Accepted,
    Refused,
}

/// <summary>The Gatekeeper's decision about one shift attempt.</summary>
public sealed record GateVerdict(GateVerdictKind Kind, IReadOnlyList<string> Reasons, string? HeadSha, string? PrUrl)
{
    public bool Accepted => Kind == GateVerdictKind.Accepted;
}

/// <summary>The Gatekeeper could not be asked or did not answer sensibly.</summary>
public sealed class GatekeeperException : Exception
{
    public GatekeeperException()
    {
    }

    public GatekeeperException(string message)
        : base(message)
    {
    }

    public GatekeeperException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public GatekeeperException(string message, bool retriable)
        : base(message)
    {
        Retriable = retriable;
    }

    public GatekeeperException(string message, bool retriable, Exception innerException)
        : base(message, innerException)
    {
        Retriable = retriable;
    }

    /// <summary>True when asking again later may work (503, a network error); false for a refusal of the request itself.</summary>
    public bool Retriable { get; }
}

public interface IGatekeeperClient
{
    /// <summary>Hands over a bundle and the untrusted <c>result.json</c> bytes. Idempotent per (shift, attempt) on the Gatekeeper's side.</summary>
    /// <exception cref="GatekeeperException">The Gatekeeper could not decide.</exception>
    Task<GateVerdict> PublishAsync(PublishMetadata metadata, ReadOnlyMemory<byte> bundle, ReadOnlyMemory<byte> result, CancellationToken cancellationToken);

    /// <summary>The verdict the Gatekeeper stored for (shift, attempt), or null if it has none.</summary>
    Task<GateVerdict?> GetVerdictAsync(string shiftId, int attempt, CancellationToken cancellationToken);
}
