using System.Globalization;
using System.Text.Json;
using Nightshift.Core;

namespace Nightshift.Gatekeeper;

/// <summary>A stored verdict file exists but cannot be read back. This is an error, never "no verdict".</summary>
public sealed class VerdictStoreCorruptException : Exception
{
    public VerdictStoreCorruptException()
    {
    }

    public VerdictStoreCorruptException(string message)
        : base(message)
    {
    }

    public VerdictStoreCorruptException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Keeps one JSON file per <c>(shift, attempt)</c> under a directory, so a retried request gets the same
/// answer after a restart. The first save for a key wins and a later one leaves the stored verdict alone,
/// which is what makes a retried publish idempotent (an answer, once given, is never changed).
/// </summary>
/// <remarks>
/// File names come only from a validated shift id and attempt (<c>{shiftId}_{attempt}.json</c>; an id
/// has no underscore or dot, so the name is unambiguous and is never a Windows device name), and an id
/// that does not validate is refused with <see cref="ArgumentException"/> before any path is built. A
/// file is written to a temporary name in the same directory, flushed, then moved into place without
/// overwriting, so a reader sees all of a verdict or none of it, and two writers cannot both win.
/// A file that is empty, not JSON or not a verdict throws <see cref="VerdictStoreCorruptException"/>:
/// treating it as "none" would let the shift be decided a second time.
/// </remarks>
public sealed class FileVerdictStore : IVerdictStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _directory;

    public FileVerdictStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(_directory);
    }

    public async Task<GateOutcome?> GetAsync(string shiftId, int attempt, CancellationToken cancellationToken)
    {
        var path = PathFor(shiftId, attempt);
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }

        GateOutcome? outcome;
        try
        {
            outcome = JsonSerializer.Deserialize<GateOutcome>(bytes, Json);
        }
        catch (JsonException e)
        {
            throw new VerdictStoreCorruptException($"the stored verdict {Path.GetFileName(path)} is not valid JSON", e);
        }

        if (outcome is null
            || outcome.Reasons is null
            || outcome.Verdict is not (GateOutcome.AcceptedVerdict or GateOutcome.RefusedVerdict))
        {
            throw new VerdictStoreCorruptException($"the stored verdict {Path.GetFileName(path)} is not a verdict");
        }

        return outcome;
    }

    public async Task SaveAsync(string shiftId, int attempt, GateOutcome outcome, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        var path = PathFor(shiftId, attempt);
        if (File.Exists(path))
        {
            return;
        }

        var temp = Path.Combine(_directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, outcome, Json, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(temp, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Someone else saved this key first. Their verdict stands.
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>True when this id and attempt can name a file here.</summary>
    public static bool IsValidKey(string? shiftId, int attempt) => ShiftId.IsValid(shiftId) && attempt >= 1;

    private string PathFor(string shiftId, int attempt)
    {
        if (!IsValidKey(shiftId, attempt))
        {
            throw new ArgumentException("the shift id must be 1 to 64 of a-z, 0-9 and dash, and the attempt at least 1", nameof(shiftId));
        }

        var path = Path.GetFullPath(Path.Combine(_directory, $"{shiftId}_{attempt.ToString(CultureInfo.InvariantCulture)}.json"));
        if (!string.Equals(Path.GetDirectoryName(path), _directory, StringComparison.Ordinal))
        {
            throw new ArgumentException("the verdict path left the store directory", nameof(shiftId));
        }

        return path;
    }
}
