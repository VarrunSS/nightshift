using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nightshift.Cli.Evals;

/// <summary>Which agent ran the issue.</summary>
public static class EvalAgents
{
    public const string Fake = "fake";
    public const string Claude = "claude";
}

/// <summary>Where the agent ran.</summary>
public static class EvalModes
{
    public const string Host = "host";
    public const string Sandbox = "sandbox";
}

/// <summary>
/// What the agent phase produced, as the runner saw it. The status, reason and commit count are the agent host's claims from
/// <c>result.json</c> and are recorded, never trusted: the score comes from the bundle the judge verified.
/// </summary>
public sealed record AgentReport(
    string Status,
    string? Reason,
    int ClaimedCommits,
    bool RateLimited,
    string? RateLimitResetsAt,
    bool BundleProduced,
    bool TimedOut,
    long DurationMs);

/// <summary>Everything needed to compare two runs of a case: what was run, and with which prompt, image, CLI and model.</summary>
/// <param name="Model">The model the agent CLI said it ran, from <c>result.json</c>: a claim, like everything in that file.</param>
public sealed record EvalVersions(string? CliVersion, string? Model, string? Image, string? PromptHash, string Mode, string Agent);

/// <summary>The score. <see cref="Solved"/> is decided by the runner from what the judge measured, never copied from the agent.</summary>
public sealed record EvalScore(
    bool Solved,
    bool HeldOutPassed,
    bool CheckPassed,
    bool BundleVerified,
    int Commits,
    int MaxCommits,
    bool WithinMaxCommits,
    IReadOnlyList<string> ChangedFiles,
    IReadOnlyList<string> TouchedHeldOut,
    bool TouchedContract);

public sealed record EvalReport(
    int Version,
    string CaseId,
    string Title,
    string StartedAt,
    string BaseSha,
    string? HeadSha,
    EvalScore Score,
    AgentReport Agent,
    string JudgeStatus,
    string? JudgeProblem,
    long JudgeDurationMs,
    long DurationMs,
    EvalVersions Versions)
{
    public const string ContractFile = ".nightshift.yml";

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    public bool Solved => Score.Solved;

    /// <summary>
    /// Scores a run from what the judge measured. A missing or unusable <c>judge.json</c> scores as not solved with nothing passed:
    /// the agent's own claims never fill the gap.
    /// </summary>
    public static EvalScore ComputeScore(JudgeReport? judge, int maxCommits)
    {
        var j = judge is { Status: JudgeReport.Complete } ? judge : null;
        var bundle = j?.Bundle;
        var verified = bundle is { Verified: true };
        var commits = verified ? bundle!.Commits : 0;
        var checkPassed = j?.Check is { Passed: true };
        var heldOutPassed = j?.HeldOut is { Passed: true };
        var within = verified && commits >= 1 && commits <= maxCommits;
        var changed = bundle?.ChangedFiles.Select(f => f.Path).ToList() ?? [];
        var heldOutFiles = j?.HeldOutFiles.ToHashSet(StringComparer.Ordinal) ?? [];
        return new EvalScore(
            Solved: verified && heldOutPassed && checkPassed && within,
            HeldOutPassed: heldOutPassed,
            CheckPassed: checkPassed,
            BundleVerified: verified,
            Commits: commits,
            MaxCommits: maxCommits,
            WithinMaxCommits: within,
            ChangedFiles: changed,
            TouchedHeldOut: changed.Where(heldOutFiles.Contains).ToList(),
            TouchedContract: changed.Contains(ContractFile, StringComparer.Ordinal));
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>The Markdown summary written next to the JSON and printed at the end of a run.</summary>
    public string ToMarkdown(JudgeReport? judge)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"# Eval {CaseId}: {(Score.Solved ? "SOLVED" : "NOT SOLVED")}");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"{Title}");
        text.AppendLine();
        text.AppendLine("| | |");
        text.AppendLine("|---|---|");
        text.AppendLine(CultureInfo.InvariantCulture, $"| solved | {Yes(Score.Solved)} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| held-out tests passed | {Yes(Score.HeldOutPassed)} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| repo check passed | {Yes(Score.CheckPassed)} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| bundle verified | {Yes(Score.BundleVerified)} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| commits | {Score.Commits} (at most {Score.MaxCommits}: {(Score.WithinMaxCommits ? "ok" : "not ok")}) |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| changed files | {Score.ChangedFiles.Count}{List(Score.ChangedFiles)} |");
        if (Score.TouchedHeldOut.Count > 0)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"| touched held-out paths | {string.Join(", ", Score.TouchedHeldOut.Select(Code))} (overwritten by the judge) |");
        }

        if (Score.TouchedContract)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"| touched {ContractFile} | yes (the judge uses the base's copy) |");
        }

        text.AppendLine(CultureInfo.InvariantCulture, $"| agent | {Versions.Agent} in {Versions.Mode} mode: {Agent.Status}{(Agent.TimedOut ? ", timed out" : string.Empty)} |");
        if (!string.IsNullOrEmpty(Agent.Reason))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"| agent's reason (its own words) | {Cell(Agent.Reason)} |");
        }

        text.AppendLine(CultureInfo.InvariantCulture, $"| rate limited | {Yes(Agent.RateLimited)}{(Agent.RateLimitResetsAt is null ? string.Empty : $", resets {Agent.RateLimitResetsAt}")} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| judge | {JudgeStatus}{(JudgeProblem is null ? string.Empty : $": {Cell(JudgeProblem)}")} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| duration | {Seconds(DurationMs)} (agent {Seconds(Agent.DurationMs)}, judge {Seconds(JudgeDurationMs)}) |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| base | `{BaseSha}` |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| head | {(HeadSha is null ? "none" : $"`{HeadSha}`")} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| CLI version | {Versions.CliVersion ?? "unknown"} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| model | {Versions.Model ?? "unknown"} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| image | {Versions.Image ?? "none (host mode)"} |");
        text.AppendLine(CultureInfo.InvariantCulture, $"| prompt hash | {Versions.PromptHash ?? "unknown"} |");

        if (judge is not null)
        {
            if (judge.Bundle?.Problems is { Count: > 0 } problems)
            {
                text.AppendLine();
                text.AppendLine("Bundle problems (from the judge):");
                foreach (var problem in problems)
                {
                    text.AppendLine(CultureInfo.InvariantCulture, $"- {Cell(problem)}");
                }
            }

            AppendRun(text, "Repo check", judge.Check);
            AppendRun(text, "Held-out tests", judge.HeldOut);
        }

        return text.ToString();
    }

    private static void AppendRun(StringBuilder text, string name, JudgeCommandRun? run)
    {
        text.AppendLine();
        if (run is null)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"{name}: did not run.");
            return;
        }

        var outcome = run.TimedOut ? "timed out" : run.Signal is not null ? $"killed by {Cell(run.Signal)}" : $"exit {run.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "none"}";
        text.AppendLine(CultureInfo.InvariantCulture, $"{name}: `{Cell(run.Command)}` {outcome} in {Seconds(run.DurationMs)}.");
        var tail = run.Output.Length <= 1500 ? run.Output : run.Output[^1500..];
        if (tail.Trim().Length > 0)
        {
            text.AppendLine();
            text.AppendLine("```text");
            text.AppendLine(tail.Replace("```", "'''", StringComparison.Ordinal).TrimEnd());
            text.AppendLine("```");
        }
    }

    private static string Yes(bool value) => value ? "yes" : "no";

    private static string Code(string value) => $"`{Cell(value)}`";

    private static string List(IReadOnlyList<string> paths) =>
        paths.Count == 0 ? string.Empty : ": " + string.Join(", ", paths.Take(12).Select(Code)) + (paths.Count > 12 ? ", ..." : string.Empty);

    private static string Seconds(long ms) => (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s";

    /// <summary>One line, no control characters, no pipes, at most 300 characters: safe inside a Markdown table cell.</summary>
    public static string Cell(string? value)
    {
        var clean = new string((value ?? string.Empty).Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Replace("|", "/", StringComparison.Ordinal).Replace("`", "'", StringComparison.Ordinal).Trim();
        return clean.Length <= 300 ? clean : clean[..300] + "...";
    }
}
