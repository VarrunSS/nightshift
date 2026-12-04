namespace Nightshift.Queue;

/// <summary>The states of a shift (ADR 0002). Stored as text.</summary>
public static class ShiftState
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Gating = "gating";
    public const string Publishing = "publishing";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
    public const string Cancelled = "cancelled";

    /// <summary>States in which a shift holds a slot against the caps.</summary>
    public static IReadOnlyList<string> Active { get; } = [Running, Gating, Publishing];

    public static bool IsFinal(string state) => state is Succeeded or Failed or Skipped or Cancelled;
}

/// <summary>One row of the shifts table.</summary>
public sealed record Shift(
    Guid Id,
    string Repo,
    int Issue,
    string Account,
    string Workbench,
    string BaseRef,
    string State,
    int Attempt,
    int RateLimitRequeues,
    string? ClaimedBy,
    DateTimeOffset? LeaseUntil,
    bool CancelRequested,
    string? BaseSha,
    string? LabelEventId,
    string Source,
    DateTimeOffset NotBefore,
    string? Reason,
    string? PrUrl,
    DateTimeOffset QueuedAt,
    DateTimeOffset? FinishedAt)
{
    /// <summary>The id as the text the agent host and the Gatekeeper know it by (lowercase, dashes).</summary>
    public string ShiftId => Id.ToString("D");
}

/// <summary>A request to queue a shift. The repo is stored lower-cased.</summary>
public sealed record EnqueueRequest(
    string Repo,
    int Issue,
    string Account,
    string Workbench,
    string Source,
    string BaseRef = "main",
    string? LabelEventId = null);

public abstract record EnqueueResult;

public sealed record Enqueued(Guid Id) : EnqueueResult;

/// <summary>The request was a repeat. <see cref="ExistingId"/> is the shift it duplicates, when it could be found.</summary>
public sealed record Duplicate(Guid? ExistingId, string Reason) : EnqueueResult;

/// <summary>The three caps a claim enforces. A row in <c>repo_caps</c> overrides <see cref="PerRepo"/> for its repo.</summary>
public sealed record ClaimCaps(int Global, int PerRepo, int PerAccount);

public enum LabelEventOutcome
{
    /// <summary>The shift now carries GitHub's label event id.</summary>
    Recorded,

    /// <summary>Another shift for this issue already holds that label event: the approval was already acted on.</summary>
    AlreadyHandled,

    /// <summary>The shift is no longer this worker's.</summary>
    LeaseLost,
}

public enum HeartbeatResult
{
    /// <summary>The lease was renewed.</summary>
    Ok,

    /// <summary>The lease was renewed, and the owner asked for the shift to stop.</summary>
    CancelRequested,

    /// <summary>The shift is no longer this worker's: its lease was reaped, or another attempt owns it.</summary>
    LeaseLost,
}

public enum CancelOutcome
{
    /// <summary>No active shift with that id.</summary>
    NotActive,

    /// <summary>The shift had not started, so it is cancelled now.</summary>
    Cancelled,

    /// <summary>The flag is set; the running Dispatcher sees it on its next heartbeat.</summary>
    Requested,
}

public enum ReapOutcome
{
    Requeued,
    Failed,
    Cancelled,

    /// <summary>
    /// A gating or publishing shift whose lease expired. It is left as it was: the Dispatcher must ask
    /// the Gatekeeper for its stored verdict instead of running the shift again.
    /// </summary>
    NeedsVerdict,
}

public sealed record ReapedShift(Guid Id, string Repo, int Issue, int Attempt, string PreviousState, ReapOutcome Outcome)
{
    public bool NeedsVerdict => Outcome == ReapOutcome.NeedsVerdict;

    public string ShiftId => Id.ToString("D");
}

public sealed record ShiftEvent(long Id, Guid ShiftId, DateTimeOffset At, string Kind, string Json);
