using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Nightshift.Cli.Evals;

/// <summary>What the runner hands the judge (<c>judge-input.json</c>). Mirrors <c>agent-host/src/judge.ts</c>.</summary>
public sealed record JudgeInput(
    int Version,
    string CaseId,
    string BaseSha,
    bool HasBundle,
    string CheckCommand,
    string HeldOutCommand,
    int CommandTimeoutSeconds,
    int OutputLimitBytes);

public sealed record JudgeCommandRun(
    string Command,
    int? ExitCode,
    string? Signal,
    bool TimedOut,
    long DurationMs,
    string Output,
    bool OutputTruncated)
{
    /// <summary>The command ran to the end, was not killed and exited 0.</summary>
    public bool Passed => ExitCode == 0 && Signal is null && !TimedOut;
}

public sealed record JudgeChangedFile(string Status, string Path);

public sealed record JudgeBundle(
    bool Present,
    bool Verified,
    IReadOnlyList<string> Problems,
    string? Ref,
    string? HeadSha,
    int Commits,
    IReadOnlyList<JudgeChangedFile> ChangedFiles,
    bool ChangedFilesTruncated);

/// <summary>
/// The judge's <c>judge.json</c>. Every byte of it came out of a container that ran code the agent wrote, so it is parsed
/// strictly and checked against what was sent in (<see cref="JudgeJson.Parse"/>) before anything is read from it.
/// </summary>
public sealed record JudgeReport(
    int Version,
    string Status,
    string? Error,
    string CaseId,
    string BaseSha,
    JudgeBundle Bundle,
    IReadOnlyList<string> HeldOutFiles,
    IReadOnlyList<string> HeldOutOverwritten,
    JudgeCommandRun? Check,
    JudgeCommandRun? HeldOut,
    long DurationMs)
{
    public const string Complete = "complete";
    public const string Failed = "error";
}

public static partial class JudgeJson
{
    public const int MaxFiles = 2000;
    public const int MaxPathLength = 4096;
    public const int MaxOutputChars = 300_000;

    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
    };

    public static byte[] Serialize(JudgeInput input) => JsonSerializer.SerializeToUtf8Bytes(input, Options);

    /// <summary>
    /// Reads <c>judge.json</c> strictly: no unknown member, the right case and base, bounded sizes. Returns null and the
    /// problems when it is not usable; the run is then scored as not solved.
    /// </summary>
    public static JudgeReport? Parse(ReadOnlySpan<byte> bytes, JudgeInput sent, out IReadOnlyList<string> problems)
    {
        var found = new List<string>();
        problems = found;
        JudgeReport? report;
        try
        {
            report = JsonSerializer.Deserialize<JudgeReport>(bytes, Options);
        }
        catch (JsonException e)
        {
            found.Add($"judge.json is not valid: {FirstLine(e.Message)}");
            return null;
        }

        if (report is null)
        {
            found.Add("judge.json is empty");
            return null;
        }

        if (report.Version != 1)
        {
            found.Add("version must be 1");
        }

        if (report.Status is not (JudgeReport.Complete or JudgeReport.Failed))
        {
            found.Add("status must be complete or error");
        }

        if (!string.Equals(report.CaseId, sent.CaseId, StringComparison.Ordinal) && report.Status == JudgeReport.Complete)
        {
            found.Add("the report is for another case");
        }

        if (!string.Equals(report.BaseSha, sent.BaseSha, StringComparison.Ordinal) && report.Status == JudgeReport.Complete)
        {
            found.Add("the report is for another base commit");
        }

        if (report.Status == JudgeReport.Complete)
        {
            if (report.Bundle is null || report.HeldOutFiles is null || report.HeldOutOverwritten is null)
            {
                found.Add("a complete report needs bundle, held_out_files and held_out_overwritten");
            }
            else
            {
                CheckBundle(report.Bundle, sent, found);
                CheckPaths("held_out_files", report.HeldOutFiles, found);
                CheckPaths("held_out_overwritten", report.HeldOutOverwritten, found);
            }

            CheckRun("check", report.Check, found);
            CheckRun("held_out", report.HeldOut, found);
        }

        return found.Count == 0 ? report : null;
    }

    private static void CheckBundle(JudgeBundle bundle, JudgeInput sent, List<string> problems)
    {
        if (bundle.Present != sent.HasBundle)
        {
            problems.Add("bundle.present does not match what was sent");
        }

        if (bundle.Problems is null || bundle.ChangedFiles is null)
        {
            problems.Add("bundle needs problems and changed_files");
            return;
        }

        if (bundle.Problems.Count > 50 || bundle.Problems.Any(p => p is null || p.Length > 2000))
        {
            problems.Add("bundle.problems is too large");
        }

        if (bundle.Commits is < 0 or > 1_000_000)
        {
            problems.Add("bundle.commits is out of range");
        }

        if (bundle.HeadSha is not null && !FullSha().IsMatch(bundle.HeadSha))
        {
            problems.Add("bundle.head_sha is not a commit id");
        }

        if (bundle.ChangedFiles.Count > MaxFiles || bundle.ChangedFiles.Any(f => f is null || f.Path is null || f.Status is null || f.Path.Length > MaxPathLength || f.Status.Length > 8))
        {
            problems.Add("bundle.changed_files is too large");
        }

        if (bundle.Verified && (bundle.HeadSha is null || bundle.Ref is null))
        {
            problems.Add("a verified bundle needs ref and head_sha");
        }
    }

    private static void CheckPaths(string name, IReadOnlyList<string> paths, List<string> problems)
    {
        if (paths.Count > MaxFiles || paths.Any(p => p is null || p.Length > MaxPathLength))
        {
            problems.Add($"{name} is too large");
        }
    }

    private static void CheckRun(string name, JudgeCommandRun? run, List<string> problems)
    {
        if (run is null)
        {
            return;
        }

        if (run.Command is null || run.Output is null || run.Command.Length > 5000 || run.Output.Length > MaxOutputChars)
        {
            problems.Add($"{name} is too large or incomplete");
        }

        if (run.DurationMs < 0 || (run.Signal is not null && run.Signal.Length > 32))
        {
            problems.Add($"{name} has a bad duration or signal");
        }
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length <= 200 ? line : line[..200];
    }

    [GeneratedRegex(@"^[0-9a-f]{40}\z")]
    private static partial Regex FullSha();
}
