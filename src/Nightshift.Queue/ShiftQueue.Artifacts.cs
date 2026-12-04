using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Nightshift.Queue.Artifacts;

namespace Nightshift.Queue;

public sealed partial class ShiftQueue
{
    private static readonly JsonSerializerOptions ArtifactJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Keeps what a person wants to read about a shift (the Api reads only this database). One row per shift: a write from a
    /// later attempt replaces the row, a write from the same attempt adds to it, one from an earlier attempt is ignored.
    /// Nothing here is a state change, so it is not fenced by the lease; the attempt keeps a stale worker from overwriting.
    /// </summary>
    public async Task SaveArtifactsAsync(Guid id, int attempt, ArtifactWrite write, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        await using var command = _data.CreateCommand(
            """
            INSERT INTO shift_artifacts AS a
                (shift_id, attempt, transcript, transcript_bytes, transcript_truncated, transcript_lines, summary,
                 changed_files, changed_files_total, verdict, verdict_reasons, pr_url)
            VALUES
                (@id, @attempt, @transcript, @tbytes, @ttrunc, @tlines, @summary,
                 COALESCE(@files::jsonb, '[]'::jsonb), @total, @verdict, COALESCE(@reasons::jsonb, '[]'::jsonb), @pr)
            ON CONFLICT (shift_id) DO UPDATE SET
                attempt = @attempt,
                transcript = CASE WHEN a.attempt < @attempt THEN @transcript ELSE COALESCE(@transcript, a.transcript) END,
                transcript_bytes = CASE WHEN a.attempt < @attempt OR @transcript IS NOT NULL THEN @tbytes ELSE a.transcript_bytes END,
                transcript_truncated = CASE WHEN a.attempt < @attempt OR @transcript IS NOT NULL THEN @ttrunc ELSE a.transcript_truncated END,
                transcript_lines = CASE WHEN a.attempt < @attempt OR @transcript IS NOT NULL THEN @tlines ELSE a.transcript_lines END,
                summary = CASE WHEN a.attempt < @attempt THEN @summary ELSE COALESCE(@summary, a.summary) END,
                changed_files = CASE WHEN a.attempt < @attempt OR @files IS NOT NULL THEN COALESCE(@files::jsonb, '[]'::jsonb) ELSE a.changed_files END,
                changed_files_total = CASE WHEN a.attempt < @attempt OR @files IS NOT NULL THEN @total ELSE a.changed_files_total END,
                verdict = CASE WHEN a.attempt < @attempt THEN @verdict ELSE COALESCE(@verdict, a.verdict) END,
                verdict_reasons = CASE WHEN a.attempt < @attempt OR @reasons IS NOT NULL THEN COALESCE(@reasons::jsonb, '[]'::jsonb) ELSE a.verdict_reasons END,
                pr_url = CASE WHEN a.attempt < @attempt THEN @pr ELSE COALESCE(@pr, a.pr_url) END,
                updated_at = now()
            WHERE a.attempt <= @attempt
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("attempt", attempt);
        Text(command, "transcript", write.Transcript);
        command.Parameters.AddWithValue("tbytes", write.TranscriptBytes);
        command.Parameters.AddWithValue("ttrunc", write.TranscriptTruncated);
        command.Parameters.AddWithValue("tlines", write.Transcript is null ? 0 : CountLines(write.Transcript));
        Text(command, "summary", write.Summary);
        Text(command, "files", write.Changes is null ? null : JsonSerializer.Serialize(write.Changes.Files, ArtifactJson));
        command.Parameters.AddWithValue("total", write.Changes?.Total ?? 0);
        Text(command, "verdict", write.Verdict);
        Text(command, "reasons", write.VerdictReasons is null ? null : JsonSerializer.Serialize(write.VerdictReasons, ArtifactJson));
        Text(command, "pr", write.PrUrl);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ShiftArtifacts?> GetArtifactsAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var command = _data.CreateCommand(
            """
            SELECT attempt, transcript IS NOT NULL, transcript_lines, transcript_bytes, transcript_truncated, summary,
                   changed_files::text, changed_files_total, verdict, verdict_reasons::text, pr_url
            FROM shift_artifacts WHERE shift_id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ShiftArtifacts(
            id,
            reader.GetInt32(0),
            reader.GetBoolean(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.GetBoolean(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            JsonSerializer.Deserialize<List<ChangedFile>>(reader.GetString(6), ArtifactJson) ?? [],
            reader.GetInt32(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            JsonSerializer.Deserialize<List<string>>(reader.GetString(9), ArtifactJson) ?? [],
            reader.IsDBNull(10) ? null : reader.GetString(10));
    }

    /// <summary>A page of the stored transcript, whole lines only. Null when the shift has no transcript.</summary>
    public async Task<TranscriptPage?> GetTranscriptPageAsync(Guid id, int from, int limit, CancellationToken cancellationToken = default)
    {
        await using var command = _data.CreateCommand("SELECT transcript, transcript_bytes, transcript_truncated FROM shift_artifacts WHERE shift_id = @id AND transcript IS NOT NULL");
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var text = reader.GetString(0);
        var bytes = reader.GetInt32(1);
        var truncated = reader.GetBoolean(2);
        var all = text.Split('\n');
        var total = all.Length > 0 && all[^1].Length == 0 ? all.Length - 1 : all.Length;
        from = Math.Clamp(from, 0, total);
        var lines = all.Skip(from).Take(Math.Min(limit, total - from))
            .Select(line => line.Length > ArtifactLimits.ServedLineChars ? line[..ArtifactLimits.ServedLineChars] + " [line cut]" : line)
            .ToList();
        var next = from + lines.Count;
        return new TranscriptPage(from, lines, total, next < total ? next : null, truncated, bytes);
    }

    private static int CountLines(string text)
    {
        var count = 0;
        foreach (var c in text)
        {
            if (c == '\n')
            {
                count++;
            }
        }

        return text.Length > 0 && text[^1] != '\n' ? count + 1 : count;
    }

    private static void Text(NpgsqlCommand command, string name, string? value) =>
        command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value });
}
