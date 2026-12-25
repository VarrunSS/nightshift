using System.Text;
using Nightshift.Core.Credentials;

namespace Nightshift.Dispatcher;

/// <summary>
/// Keeps each attempt's <c>changes.patch</c> as a file under the data directory, next to the transcripts, so the work of a
/// shift that was not published can still be read and applied. The patch is untrusted: it is scrubbed and stored, never run.
/// </summary>
public static class PatchStore
{
    /// <returns>The path of the file.</returns>
    public static async Task<string> SaveAsync(string dataDir, string shiftId, int attempt, byte[] patch, SecretScrubber scrubber)
    {
        ArgumentNullException.ThrowIfNull(patch);
        ArgumentNullException.ThrowIfNull(scrubber);
        var directory = Path.Combine(dataDir, "patches");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{shiftId}-attempt{attempt}.patch");

        // Latin-1 maps every byte to one character and back, so a file in another encoding is not damaged by the scrubbing.
        var scrubbed = scrubber.Scrub(Encoding.Latin1.GetString(patch));
        await File.WriteAllBytesAsync(path, Encoding.Latin1.GetBytes(scrubbed));
        return path;
    }
}
