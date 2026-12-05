namespace Nightshift.Queue.Artifacts;

/// <summary>What the Dispatcher writes about a shift. A null part is left as it is (within the same attempt).</summary>
public sealed record ArtifactWrite
{
    /// <summary>The cleaned, capped transcript text (see <see cref="ArtifactText.CapTranscript"/>).</summary>
    public string? Transcript { get; init; }

    /// <summary>Bytes the workbench produced, before the cap.</summary>
    public int TranscriptBytes { get; init; }

    public bool TranscriptTruncated { get; init; }

    public string? Summary { get; init; }

    public PatchStats? Changes { get; init; }

    /// <summary><c>accepted</c> or <c>refused</c>.</summary>
    public string? Verdict { get; init; }

    public IReadOnlyList<string>? VerdictReasons { get; init; }

    public string? PrUrl { get; init; }
}

/// <summary>What is kept of a shift for the dashboard. The transcript itself is read separately, a page at a time.</summary>
public sealed record ShiftArtifacts(
    Guid ShiftId,
    int Attempt,
    bool HasTranscript,
    int TranscriptLines,
    int TranscriptBytes,
    bool TranscriptTruncated,
    string? Summary,
    IReadOnlyList<ChangedFile> ChangedFiles,
    int ChangedFilesTotal,
    string? Verdict,
    IReadOnlyList<string> VerdictReasons,
    string? PrUrl);

/// <summary>A page of the stored transcript: whole lines from <see cref="From"/>, and where the next page starts (null at the end).</summary>
public sealed record TranscriptPage(int From, IReadOnlyList<string> Lines, int Total, int? Next, bool Truncated, int Bytes);
