using Npgsql;
using NpgsqlTypes;

namespace Nightshift.Queue;

public sealed partial class ShiftQueue
{
    /// <summary>Newest first, by keyset: pass the last id of a page as <c>Before</c>. Null when <c>Before</c> names no shift.</summary>
    public async Task<ShiftPage?> ListShiftsAsync(ShiftFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var limit = Math.Clamp(filter.Limit, 1, ShiftFilter.MaxLimit);
        if (filter.Before is { } cursor && await GetAsync(cursor, cancellationToken) is null)
        {
            return null;
        }

        await using var command = _data.CreateCommand(
            $"""
            SELECT {Columns} FROM shifts
            WHERE (@state::text IS NULL OR state = @state OR (@state = 'active' AND state = ANY(@active)))
              AND (@repo::text IS NULL OR repo = @repo)
              AND (@before::uuid IS NULL OR (queued_at, id) < (SELECT queued_at, id FROM shifts WHERE id = @before))
            ORDER BY queued_at DESC, id DESC
            LIMIT @limit
            """);
        command.Parameters.Add(new NpgsqlParameter("state", NpgsqlDbType.Text) { Value = (object?)filter.State ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("repo", NpgsqlDbType.Text) { Value = (object?)filter.Repo?.ToLowerInvariant() ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("before", NpgsqlDbType.Uuid) { Value = (object?)filter.Before ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("active", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = ShiftState.Active.Append(ShiftState.Queued).ToArray() });
        command.Parameters.AddWithValue("limit", limit + 1);
        var items = new List<Shift>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(ReadShift(reader));
            }
        }

        if (items.Count <= limit)
        {
            return new ShiftPage(items, null);
        }

        items.RemoveAt(items.Count - 1);
        return new ShiftPage(items, items[^1].Id);
    }

    /// <summary>The changes after <paramref name="afterId"/>, one per shift (the latest), oldest first, at most <paramref name="limit"/> + 1 rows.</summary>
    public async Task<IReadOnlyList<ShiftChange>> ListChangesAfterAsync(long afterId, int limit, CancellationToken cancellationToken = default)
    {
        await using var command = _data.CreateCommand(
            """
            SELECT id, shift_id, kind FROM (
                SELECT DISTINCT ON (shift_id) id, shift_id, kind FROM shift_changes WHERE id > @after ORDER BY shift_id, id DESC
            ) latest ORDER BY id LIMIT @limit
            """);
        command.Parameters.AddWithValue("after", afterId);
        command.Parameters.AddWithValue("limit", limit + 1);
        var changes = new List<ShiftChange>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            changes.Add(new ShiftChange(reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2)));
        }

        return changes;
    }

    /// <summary>The highest change id, or 0 when there is none: where a client that has seen nothing starts.</summary>
    public async Task<long> LatestChangeIdAsync(CancellationToken cancellationToken = default)
    {
        await using var command = _data.CreateCommand("SELECT COALESCE(max(id), 0) FROM shift_changes");
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<int> PruneChangesAsync(TimeSpan age, CancellationToken cancellationToken = default)
    {
        await using var command = _data.CreateCommand("DELETE FROM shift_changes WHERE at < now() - make_interval(secs => @secs)");
        command.Parameters.AddWithValue("secs", age.TotalSeconds);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Whether the database answers, whether every migration is applied, how busy the queue is and which accounts are paused.
    /// There is no Dispatcher heartbeat table: the age is that of the newest lease renewal of any active shift (the Dispatcher
    /// renews each lease every few seconds), and null when nothing is active, so null does not mean the Dispatcher is down.
    /// </summary>
    public async Task<QueueHealth> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            string[] applied;
            await using (var command = _data.CreateCommand("SELECT scriptname FROM schemaversions ORDER BY scriptname"))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                var names = new List<string>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    names.Add(reader.GetString(0));
                }

                applied = [.. names];
            }

            var expected = QueueMigrator.ScriptNames();
            await using var counts = _data.CreateCommand(
                """
                SELECT count(*) FILTER (WHERE state = 'queued'),
                       count(*) FILTER (WHERE state IN ('running', 'gating', 'publishing')),
                       EXTRACT(EPOCH FROM now() - (max(lease_until) FILTER (WHERE state IN ('running', 'gating', 'publishing')) - make_interval(secs => @lease)))::float8
                FROM shifts
                """);
            counts.Parameters.AddWithValue("lease", LeaseSeconds);
            int queued, active;
            double? age;
            await using (var reader = await counts.ExecuteReaderAsync(cancellationToken))
            {
                await reader.ReadAsync(cancellationToken);
                queued = (int)reader.GetInt64(0);
                active = (int)reader.GetInt64(1);
                age = reader.IsDBNull(2) ? null : Math.Max(0, reader.GetDouble(2));
            }

            var paused = new List<PausedAccount>();
            await using var accounts = _data.CreateCommand("SELECT name, paused_until, reason FROM accounts WHERE paused_until > now() ORDER BY name");
            await using (var reader = await accounts.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    paused.Add(new PausedAccount(reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
                }
            }

            return new QueueHealth(
                true,
                expected.All(name => applied.Contains(name, StringComparer.Ordinal)),
                applied.Length == 0 ? null : applied[^1],
                queued,
                active,
                age,
                paused);
        }
        catch (Exception e) when (e is NpgsqlException or System.Net.Sockets.SocketException or TimeoutException or InvalidOperationException)
        {
            return new QueueHealth(false, false, null, 0, 0, null, []);
        }
    }
}
