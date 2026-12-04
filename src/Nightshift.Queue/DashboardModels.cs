namespace Nightshift.Queue;

/// <summary>The filters of a shift listing. <see cref="State"/> is a state, or <c>active</c> for queued, running, gating and publishing.</summary>
public sealed record ShiftFilter(string? State = null, string? Repo = null, Guid? Before = null, int Limit = 50)
{
    public const string ActiveState = "active";
    public const int MaxLimit = 100;

    public static bool IsKnownState(string state) =>
        state == ActiveState || state is ShiftState.Queued or ShiftState.Running or ShiftState.Gating or ShiftState.Publishing
            or ShiftState.Succeeded or ShiftState.Failed or ShiftState.Skipped or ShiftState.Cancelled;
}

/// <summary>A page of shifts, newest first. <see cref="Next"/> is the id to pass as <c>before</c> for the next page, or null at the end.</summary>
public sealed record ShiftPage(IReadOnlyList<Shift> Items, Guid? Next);

public sealed record PausedAccount(string Name, DateTimeOffset Until, string? Reason);

/// <summary>What the dashboard's health page shows, read from the database only.</summary>
public sealed record QueueHealth(
    bool DatabaseReachable,
    bool MigrationsApplied,
    string? LatestMigration,
    int Queued,
    int Active,
    double? DispatcherHeartbeatAgeSeconds,
    IReadOnlyList<PausedAccount> PausedAccounts);

/// <summary>One row of the change log: something about the shift changed. Never any text.</summary>
public sealed record ShiftChange(long Id, Guid ShiftId, string Kind);
