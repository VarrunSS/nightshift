using System.Text;

namespace Nightshift.Queue.Artifacts;

/// <summary>
/// What the Dispatcher keeps of a shift for the dashboard, and how much. Every text here came from an untrusted process
/// (the agent) or describes one, so it is cleaned, capped and only ever shown as text.
/// </summary>
public static class ArtifactLimits
{
    /// <summary>The stored transcript: the last this many characters, cut at a line start. A shift's transcript can reach 50 MiB.</summary>
    public const int TranscriptChars = 512 * 1024;

    public const int SummaryChars = 8000;
    public const int ChangedFiles = 200;
    public const int PathChars = 300;
    public const int ReasonChars = 300;
    public const int Reasons = 20;

    /// <summary>The Api cuts a single transcript line to this length when it serves it.</summary>
    public const int ServedLineChars = 16 * 1024;
}

/// <summary>Makes untrusted text safe to store (Postgres text cannot hold NUL) and to show.</summary>
public static class ArtifactText
{
    /// <summary>
    /// Replaces NUL and control characters other than newline and tab with a space (a carriage return becomes a newline
    /// unless it is half of CRLF), and cuts to <paramref name="limit"/> characters.
    /// </summary>
    public static string Clean(string text, int limit)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new StringBuilder(Math.Min(text.Length, limit));
        for (var i = 0; i < text.Length && builder.Length < limit; i++)
        {
            var c = text[i];
            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    continue;
                }

                builder.Append('\n');
            }
            else if (c is '\n' or '\t')
            {
                builder.Append(c);
            }
            else if (char.IsControl(c))
            {
                builder.Append(' ');
            }
            else if (char.IsSurrogate(c) && !(char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) && !(char.IsLowSurrogate(c) && i > 0 && char.IsHighSurrogate(text[i - 1])))
            {
                // A lone surrogate is not valid UTF-8; Postgres would refuse the row.
                builder.Append('�');
            }
            else
            {
                builder.Append(c);
            }
        }

        return DropSplitPair(builder.ToString());
    }

    /// <summary>Cleans a short one-line text: control characters (newlines too) become spaces, then it is trimmed and cut.</summary>
    public static string CleanLine(string text, int limit)
    {
        ArgumentNullException.ThrowIfNull(text);
        var line = Clean(text, limit * 2).Replace('\n', ' ').Replace('\t', ' ').Trim();
        return line.Length > limit ? DropSplitPair(line[..limit]) : line;
    }

    /// <summary>
    /// The part of a transcript worth keeping: all of it if it fits, otherwise the last <see cref="ArtifactLimits.TranscriptChars"/>
    /// characters starting at a line start (the end is where the outcome is). Returns the cleaned text and whether it was cut.
    /// </summary>
    public static (string Text, bool Truncated) CapTranscript(string text, int limit = ArtifactLimits.TranscriptChars)
    {
        ArgumentNullException.ThrowIfNull(text);
        var cleaned = Clean(text, int.MaxValue);
        if (cleaned.Length <= limit)
        {
            return (cleaned, false);
        }

        var start = cleaned.Length - limit;
        var newline = cleaned.IndexOf('\n', start);
        var tail = newline < 0 ? cleaned[start..] : cleaned[(newline + 1)..];
        return (tail.Length > 0 && char.IsLowSurrogate(tail[0]) ? tail[1..] : tail, true);
    }

    private static string DropSplitPair(string text) =>
        text.Length > 0 && char.IsHighSurrogate(text[^1]) ? text[..^1] : text;
}
