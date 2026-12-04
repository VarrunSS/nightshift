using System.Data.Common;
using Npgsql;
using NpgsqlTypes;

namespace Nightshift.Queue;

/// <summary>
/// The shift queue (ADR 0002): plain SQL over Npgsql. Claims are serialised with an advisory lock
/// so the caps are exact; every state change after a claim is fenced by (id, claimed_by, attempt).
/// All times come from the database clock.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Naming",
    "CA1711:Identifiers should not have incorrect suffix",
    Justification = "It is the queue; the name is the one used throughout ADR 0002 and the design.")]
public sealed partial class ShiftQueue : IShiftEnqueuer
{
    /// <summary>The lease a claim or a heartbeat grants.</summary>
    public const int LeaseSeconds = 90;

    /// <summary>A rate-limit pause or delay is never longer than this.</summary>
    public const int MaxPauseHours = 6;

    private const long ClaimLockKey = 0x4E53_4846_5431; // "NSHFT1"

    private const string Columns =
        "id, repo, issue, account, workbench, base_ref, state, attempt, rate_limit_requeues, claimed_by, lease_until, " +
        "cancel_requested, base_sha, label_event_id, source, not_before, reason, pr_url, queued_at, finished_at";

    private readonly NpgsqlDataSource _data;

    public ShiftQueue(NpgsqlDataSource dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        _data = dataSource;
    }

    /// <summary>Test seam: false drops the advisory lock, to show the caps tests can fail without it.</summary>
    internal bool SerializeClaims { get; init; } = true;

    public async Task<EnqueueResult> EnqueueAsync(EnqueueRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var repo = request.Repo.ToLowerInvariant();
        for (var tries = 0; tries < 3; tries++)
        {
            var id = Guid.NewGuid();
            try
            {
                await using var command = _data.CreateCommand(
                    """
                    INSERT INTO shifts (id, repo, issue, account, workbench, base_ref, state, label_event_id, source)
                    VALUES (@id, @repo, @issue, @account, @workbench, @base_ref, 'queued', @label, @source)
                    """);
                command.Parameters.AddWithValue("id", id);
                command.Parameters.AddWithValue("repo", repo);
                command.Parameters.AddWithValue("issue", request.Issue);
                command.Parameters.AddWithValue("account", request.Account);
                command.Parameters.AddWithValue("workbench", request.Workbench);
                command.Parameters.AddWithValue("base_ref", request.BaseRef);
                command.Parameters.Add(new NpgsqlParameter("label", NpgsqlDbType.Text) { Value = (object?)request.LabelEventId ?? DBNull.Value });
                command.Parameters.AddWithValue("source", request.Source);
                await command.ExecuteNonQueryAsync(cancellationToken);
                return new Enqueued(id);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                if (e.ConstraintName == "shifts_label_event_unique")
                {
                    var existing = await FindAsync(
                        "repo = @repo AND issue = @issue AND label_event_id = @label",
                        c =>
                        {
                            c.Parameters.AddWithValue("repo", repo);
                            c.Parameters.AddWithValue("issue", request.Issue);
                            c.Parameters.AddWithValue("label", request.LabelEventId ?? string.Empty);
                        },
                        cancellationToken);
                    return new Duplicate(existing, "this label event was already queued");
                }

                var active = await FindAsync(
                    "repo = @repo AND issue = @issue AND state IN ('queued', 'running', 'gating', 'publishing')",
                    c =>
                    {
                        c.Parameters.AddWithValue("repo", repo);
                        c.Parameters.AddWithValue("issue", request.Issue);
                    },
                    cancellationToken);
                if (active is not null)
                {
                    return new Duplicate(active, "a shift for this issue is already queued or running");
                }

                // The other shift finished between the insert and the lookup: try the insert again.
            }
        }

        return new Duplicate(null, "a shift for this issue is already queued or running");
    }

    /// <summary>
    /// Claims the oldest eligible queued shift, or returns null. One short transaction: take the
    /// advisory lock, then claim one row whose repo, account and the whole queue are under their caps
    /// and whose account is not paused, with FOR UPDATE SKIP LOCKED.
    /// </summary>
    public async Task<Shift?> ClaimAsync(string dispatcherId, ClaimCaps caps, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(dispatcherId);
        ArgumentNullException.ThrowIfNull(caps);
        await using var connection = await _data.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        if (SerializeClaims)
        {
            await using var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, transaction);
            lockCommand.Parameters.AddWithValue("key", ClaimLockKey);
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        // The lock is held, so this statement's snapshot sees every earlier claim: the counts are exact.
        await using var command = new NpgsqlCommand(
            $"""
            WITH running AS (
                SELECT repo, account FROM shifts WHERE state IN ('running', 'gating', 'publishing')
            )
            UPDATE shifts SET
                state = 'running',
                claimed_by = @dispatcher,
                attempt = attempt + 1,
                lease_until = now() + make_interval(secs => @lease),
                started_at = COALESCE(started_at, now()),
                reason = NULL
            WHERE id = (
                SELECT c.id FROM shifts c
                WHERE c.state = 'queued'
                  AND c.not_before <= now()
                  AND (SELECT count(*) FROM running) < @global
                  AND (SELECT count(*) FROM running r WHERE r.repo = c.repo)
                        < COALESCE((SELECT rc.max_running FROM repo_caps rc WHERE rc.repo = c.repo), @per_repo)
                  AND (SELECT count(*) FROM running r WHERE r.account = c.account) < @per_account
                  AND NOT EXISTS (SELECT 1 FROM accounts a WHERE a.name = c.account AND a.paused_until > now())
                ORDER BY c.queued_at, c.id
                FOR UPDATE SKIP LOCKED
                LIMIT 1)
            RETURNING {Columns}
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("dispatcher", dispatcherId);
        command.Parameters.AddWithValue("lease", (double)LeaseSeconds);
        command.Parameters.AddWithValue("global", caps.Global);
        command.Parameters.AddWithValue("per_repo", caps.PerRepo);
        command.Parameters.AddWithValue("per_account", caps.PerAccount);

        Shift? claimed = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                claimed = ReadShift(reader);
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return claimed;
    }

    /// <summary>Renews the lease. Fenced: only the worker holding this attempt can renew it.</summary>
    public async Task<HeartbeatResult> HeartbeatAsync(Guid id, string dispatcherId, int attempt, CancellationToken cancellationToken = default)
    {
        await using var command = _data.CreateCommand(
            """
            UPDATE shifts SET lease_until = now() + make_interval(secs => @lease)
            WHERE id = @id AND claimed_by = @dispatcher AND attempt = @attempt
              AND state IN ('running', 'gating', 'publishing')
            RETURNING cancel_requested
            """);
        command.Parameters.AddWithValue("lease", (double)LeaseSeconds);
        AddFence(command, id, dispatcherId, attempt);
        var cancel = await command.ExecuteScalarAsync(cancellationToken);
        return cancel switch
        {
            null => HeartbeatResult.LeaseLost,
            true => HeartbeatResult.CancelRequested,
            _ => HeartbeatResult.Ok,
        };
    }

    public Task<bool> RecordBaseShaAsync(Guid id, string dispatcherId, int attempt, string baseSha, CancellationToken cancellationToken = default) =>
        FencedUpdateAsync(
            "UPDATE shifts SET base_sha = @sha WHERE id = @id AND claimed_by = @dispatcher AND attempt = @attempt AND state = 'running'",
            id,
            dispatcherId,
            attempt,
            c => c.Parameters.AddWithValue("sha", baseSha),
            cancellationToken);

    /// <summary>
    /// Records the GitHub label event the Dispatcher found when it re-read the issue, replacing the placeholder intake
    /// stored (a webhook delivery id, or nothing for the CLI). The (repo, issue, label event) unique index makes this the
    /// exact "same label event twice" check across the webhook, the poller and the CLI: if another shift already holds
    /// that event, this one is <see cref="LabelEventOutcome.AlreadyHandled"/> and must not run.
    /// </summary>
    public async Task<LabelEventOutcome> RecordLabelEventAsync(Guid id, string dispatcherId, int attempt, string labelEventId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(labelEventId);
        try
        {
            var done = await FencedUpdateAsync(
                "UPDATE shifts SET label_event_id = @label WHERE id = @id AND claimed_by = @dispatcher AND attempt = @attempt AND state = 'running'",
                id,
                dispatcherId,
                attempt,
                c => c.Parameters.AddWithValue("label", labelEventId),
                cancellationToken);
            return done ? LabelEventOutcome.Recorded : LabelEventOutcome.LeaseLost;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation && e.ConstraintName == "shifts_label_event_unique")
        {
            return LabelEventOutcome.AlreadyHandled;
        }
    }

    public Task<bool> MarkGatingAsync(Guid id, string dispatcherId, int attempt, CancellationToken cancellationToken = default) =>
        FencedUpdateAsync(
            "UPDATE shifts SET state = 'gating' WHERE id = @id AND claimed_by = @dispatcher AND attempt = @attempt AND state = 'running'",
            id,
            dispatcherId,
            attempt,
            null,
            cancellationToken);

    public Task<bool> MarkPublishingAsync(Guid id, string dispatcherId, int attempt, CancellationToken cancellationToken = default) =>
        FencedUpdateAsync(
            "UPDATE shifts SET state = 'publishing' WHERE id = @id AND claimed_by = @dispatcher AND attempt = @attempt AND state = 'gating'",
            id,
            dispatcherId,
            attempt,
            null,
            cancellationToken);

    /// <summary>Finishes the shift. <paramref name="state"/> is succeeded, failed, skipped or cancelled.</summary>
    public Task<bool> CompleteAsync(
        Guid id,
        string dispatcherId,
        int attempt,
        string state,
        string? reason,
        string? prUrl = null,
        CancellationToken cancellationToken = default)
    {
        CheckFinalState(state);
        return FencedUpdateAsync(
            """
            UPDATE shifts SET state = @state, reason = @reason, pr_url = @pr, lease_until = NULL, finished_at = now()
            WHERE id = @id AND claimed_by = @dispatcher AND attempt = @attempt AND state IN ('running', 'gating', 'publishing')
            """,
            id,
            dispatcherId,
            attempt,
            c =>
            {
                c.Parameters.AddWithValue("state", state);
                c.Parameters.Add(new NpgsqlParameter("reason", NpgsqlDbType.Text) { Value = (object?)reason ?? DBNull.Value });
                c.Parameters.Add(new NpgsqlParameter("pr", NpgsqlDbType.Text) { Value = (object?)prUrl ?? DBNull.Value });
            },
            cancellationToken);
    }

    /// <summary>Asks for a shift to stop. A queued shift is cancelled at once; a running one sees the flag on its next heartbeat.</summary>
    public async Task<CancelOutcome> RequestCancelAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var command = _data.CreateCommand(
            """
            UPDATE shifts SET
                cancel_requested = true,
                state = CASE WHEN state = 'queued' THEN 'cancelled' ELSE state END,
                reason = CASE WHEN state = 'queued' THEN 'cancelled before it started' ELSE reason END,
                finished_at = CASE WHEN state = 'queued' THEN now() ELSE finished_at END
            WHERE id = @id AND state IN ('queued', 'running', 'gating', 'publishing')
            RETURNING state
            """);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteScalarAsync(cancellationToken) switch
        {
            null => CancelOutcome.NotActive,
            "cancelled" => CancelOutcome.Cancelled,
            _ => CancelOutcome.Requested,
        };
    }

    /// <summary>Pauses an account until <paramref name="until"/>, never more than six hours from now. Returns the time it is paused until.</summary>
    public async Task<DateTimeOffset> PauseAccountAsync(string account, DateTimeOffset until, string reason, CancellationToken cancellationToken = default)
    {
        await using var command = _data.CreateCommand(
            """
            INSERT INTO accounts (name, paused_until, reason)
            VALUES (@name, LEAST(@until, now() + make_interval(hours => @cap)), @reason)
            ON CONFLICT (name) DO UPDATE SET
                paused_until = LEAST(@until, now() + make_interval(hours => @cap)),
                reason = @reason,
                updated_at = now()
            RETURNING paused_until
            """);
        command.Parameters.AddWithValue("name", account);
        command.Parameters.AddWithValue("until", until.ToUniversalTime());
        command.Parameters.AddWithValue("cap", MaxPauseHours);
        command.Parameters.AddWithValue("reason", reason);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return reader.GetFieldValue<DateTimeOffset>(0);
    }

    public async Task<DateTimeOffset?> GetPausedUntilAsync(string account, CancellationToken cancellationToken = default)
    {
        await using var command = _data.CreateCommand("SELECT paused_until FROM accounts WHERE name = @name AND paused_until > now()");
        command.Parameters.AddWithValue("name", account);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? reader.GetFieldValue<DateTimeOffset>(0) : null;
    }

    public async Task SetRepoCapAsync(string repo, int maxRunning, CancellationToken cancellationToken = default)
    {
        await using var command = _data.CreateCommand(
            "INSERT INTO repo_caps (repo, max_running) VALUES (@repo, @max) ON CONFLICT (repo) DO UPDATE SET max_running = @max");
        command.Parameters.AddWithValue("repo", repo.ToLowerInvariant());
        command.Parameters.AddWithValue("max", maxRunning);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Puts a shift back in the queue after a rate limit, without counting the attempt against the
    /// limit (<c>rate_limit_requeues</c> goes up; the fencing <c>attempt</c> never goes down). The delay is capped at six hours.
    /// </summary>
    public Task<bool> RequeueRateLimitedAsync(
        Guid id,
        string dispatcherId,
        int attempt,
        DateTimeOffset notBefore,
        CancellationToken cancellationToken = default) =>
        FencedUpdateAsync(
            """
            UPDATE shifts SET
                state = 'queued',
                rate_limit_requeues = rate_limit_requeues + 1,
                claimed_by = NULL,
                lease_until = NULL,
                not_before = LEAST(@not_before, now() + make_interval(hours => @cap)),
                reason = 'rate limited; waiting to retry'
            WHERE id = @id AND claimed_by = @dispatcher AND attempt = @attempt AND state IN ('running', 'gating')
            """,
            id,
            dispatcherId,
            attempt,
            c =>
            {
                c.Parameters.AddWithValue("not_before", notBefore.ToUniversalTime());
                c.Parameters.AddWithValue("cap", MaxPauseHours);
            },
            cancellationToken);

    /// <summary>
    /// Handles every running shift whose lease expired: back to the queue after a backoff, or failed once
    /// <paramref name="maxAttempts"/> attempts (not counting rate-limited ones) are used, or cancelled if a
    /// cancel was requested. Gating and publishing shifts are reported, not changed: see <see cref="ReapOutcome.NeedsVerdict"/>.
    /// </summary>
    public async Task<IReadOnlyList<ReapedShift>> ReapExpiredLeasesAsync(int maxAttempts, CancellationToken cancellationToken = default)
    {
        var reaped = await ReapAsync([ShiftState.Running], null, null, maxAttempts, cancellationToken);

        await using var command = _data.CreateCommand(
            """
            SELECT id, repo, issue, attempt, state FROM shifts
            WHERE state IN ('gating', 'publishing') AND lease_until < now()
            ORDER BY queued_at
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            reaped.Add(new ReapedShift(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetInt32(3),
                reader.GetString(4),
                ReapOutcome.NeedsVerdict));
        }

        return reaped;
    }

    /// <summary>Settles an expired gating or publishing shift from the Gatekeeper's stored verdict. Fenced on the attempt and the expired lease.</summary>
    public async Task<bool> ResolveReapedAsync(
        Guid id,
        int attempt,
        string state,
        string? reason,
        string? prUrl,
        CancellationToken cancellationToken = default)
    {
        CheckFinalState(state);
        await using var command = _data.CreateCommand(
            """
            UPDATE shifts SET state = @state, reason = @reason, pr_url = @pr, lease_until = NULL, finished_at = now()
            WHERE id = @id AND attempt = @attempt AND state IN ('gating', 'publishing') AND lease_until < now()
            """);
        command.Parameters.AddWithValue("state", state);
        command.Parameters.Add(new NpgsqlParameter("reason", NpgsqlDbType.Text) { Value = (object?)reason ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("pr", NpgsqlDbType.Text) { Value = (object?)prUrl ?? DBNull.Value });
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("attempt", attempt);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>
    /// For an expired gating or publishing shift the Gatekeeper has no verdict for: requeue it with backoff
    /// (or fail it at the attempt limit). Returns what happened, or null if the shift moved on meanwhile.
    /// </summary>
    public async Task<ReapOutcome?> RequeueReapedAsync(Guid id, int attempt, int maxAttempts, CancellationToken cancellationToken = default)
    {
        var rows = await ReapAsync([ShiftState.Gating, ShiftState.Publishing], id, attempt, maxAttempts, cancellationToken);
        return rows.Count == 0 ? null : rows[0].Outcome;
    }

    public async Task AppendEventAsync(Guid id, string kind, string json = "{}", CancellationToken cancellationToken = default)
    {
        await using var command = _data.CreateCommand("INSERT INTO shift_events (shift_id, kind, data) VALUES (@id, @kind, @data::jsonb)");
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("data", json);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ShiftEvent>> ListEventsAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var command = _data.CreateCommand("SELECT id, shift_id, at, kind, data::text FROM shift_events WHERE shift_id = @id ORDER BY id");
        command.Parameters.AddWithValue("id", id);
        var events = new List<ShiftEvent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(new ShiftEvent(
                reader.GetInt64(0),
                reader.GetGuid(1),
                reader.GetFieldValue<DateTimeOffset>(2),
                reader.GetString(3),
                reader.GetString(4)));
        }

        return events;
    }

    public async Task<Shift?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var command = _data.CreateCommand($"SELECT {Columns} FROM shifts WHERE id = @id");
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadShift(reader) : null;
    }

    private async Task<List<ReapedShift>> ReapAsync(
        string[] states,
        Guid? id,
        int? attempt,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        await using var command = _data.CreateCommand(
            """
            WITH expired AS (
                SELECT id,
                       CASE WHEN cancel_requested THEN 'cancelled'
                            WHEN attempt - rate_limit_requeues >= @max THEN 'failed'
                            ELSE 'queued' END AS next
                FROM shifts
                WHERE state = ANY(@states) AND lease_until < now()
                  AND (@id::uuid IS NULL OR id = @id::uuid)
                  AND (@attempt::int IS NULL OR attempt = @attempt::int)
                FOR UPDATE SKIP LOCKED)
            UPDATE shifts s SET
                state = e.next,
                claimed_by = NULL,
                lease_until = NULL,
                reason = CASE e.next
                    WHEN 'cancelled' THEN 'cancelled; the Dispatcher stopped responding'
                    WHEN 'failed' THEN 'the Dispatcher stopped responding and the attempt limit was reached'
                    ELSE 'the Dispatcher stopped responding; requeued' END,
                not_before = CASE WHEN e.next = 'queued'
                    THEN now() + make_interval(secs => LEAST(30 * power(2, GREATEST(s.attempt - s.rate_limit_requeues - 1, 0)), 900))
                    ELSE s.not_before END,
                finished_at = CASE WHEN e.next = 'queued' THEN NULL ELSE now() END
            FROM expired e
            WHERE s.id = e.id
            RETURNING s.id, s.repo, s.issue, s.attempt, e.next, s.state
            """);
        command.Parameters.AddWithValue("max", maxAttempts);
        command.Parameters.Add(new NpgsqlParameter("states", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = states });
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = (object?)id ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("attempt", NpgsqlDbType.Integer) { Value = (object?)attempt ?? DBNull.Value });

        var result = new List<ReapedShift>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var outcome = reader.GetString(4) switch
            {
                "cancelled" => ReapOutcome.Cancelled,
                "failed" => ReapOutcome.Failed,
                _ => ReapOutcome.Requeued,
            };
            result.Add(new ReapedShift(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), states[0], outcome));
        }

        return result;
    }

    private async Task<Guid?> FindAsync(string where, Action<NpgsqlCommand> bind, CancellationToken cancellationToken)
    {
        await using var command = _data.CreateCommand($"SELECT id FROM shifts WHERE {where} ORDER BY queued_at DESC LIMIT 1");
        bind(command);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    private async Task<bool> FencedUpdateAsync(
        string sql,
        Guid id,
        string dispatcherId,
        int attempt,
        Action<NpgsqlCommand>? bind,
        CancellationToken cancellationToken)
    {
        await using var command = _data.CreateCommand(sql);
        AddFence(command, id, dispatcherId, attempt);
        bind?.Invoke(command);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static void AddFence(NpgsqlCommand command, Guid id, string dispatcherId, int attempt)
    {
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("dispatcher", dispatcherId);
        command.Parameters.AddWithValue("attempt", attempt);
    }

    private static void CheckFinalState(string state)
    {
        if (state is not (ShiftState.Succeeded or ShiftState.Failed or ShiftState.Skipped or ShiftState.Cancelled))
        {
            throw new ArgumentException("a shift is completed as succeeded, failed, skipped or cancelled", nameof(state));
        }
    }

    private static Shift ReadShift(DbDataReader r) => new(
        r.GetGuid(0),
        r.GetString(1),
        r.GetInt32(2),
        r.GetString(3),
        r.GetString(4),
        r.GetString(5),
        r.GetString(6),
        r.GetInt32(7),
        r.GetInt32(8),
        r.IsDBNull(9) ? null : r.GetString(9),
        r.IsDBNull(10) ? null : r.GetFieldValue<DateTimeOffset>(10),
        r.GetBoolean(11),
        r.IsDBNull(12) ? null : r.GetString(12),
        r.IsDBNull(13) ? null : r.GetString(13),
        r.GetString(14),
        r.GetFieldValue<DateTimeOffset>(15),
        r.IsDBNull(16) ? null : r.GetString(16),
        r.IsDBNull(17) ? null : r.GetString(17),
        r.GetFieldValue<DateTimeOffset>(18),
        r.IsDBNull(19) ? null : r.GetFieldValue<DateTimeOffset>(19));
}
