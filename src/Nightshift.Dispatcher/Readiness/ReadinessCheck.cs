namespace Nightshift.Dispatcher.Readiness;

public abstract record ReadinessVerdict;

public sealed record Ready : ReadinessVerdict;

/// <summary>The shift must not run. <see cref="Reason"/> is shown to the owner.</summary>
public sealed record Skip(string Reason) : ReadinessVerdict;

/// <summary>
/// The checks made at claim time on a fresh read of the issue (design, "Readiness"; trust review, "edit
/// after label"). Pure: it looks at the snapshot and nothing else.
/// </summary>
public static class ReadinessCheck
{
    public const string DefaultLabel = "nightshift:ready";

    public static ReadinessVerdict Evaluate(
        string repo,
        IssueSnapshot issue,
        IReadOnlyCollection<string> repoAllowList,
        string label = DefaultLabel)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(issue);
        ArgumentNullException.ThrowIfNull(repoAllowList);

        if (!repoAllowList.Contains(repo, StringComparer.OrdinalIgnoreCase))
        {
            return new Skip($"the repo {repo} is not on the allow-list (poller.repos)");
        }

        if (issue.IsPullRequest)
        {
            return new Skip("that number is a pull request, not an issue");
        }

        if (!string.Equals(issue.State, "OPEN", StringComparison.OrdinalIgnoreCase))
        {
            return new Skip("the issue is not open");
        }

        if (!issue.Labels.Contains(label, StringComparer.OrdinalIgnoreCase))
        {
            return new Skip($"the issue no longer has the {label} label");
        }

        if (issue.ReadyLabeledAt is not { } labelled || string.IsNullOrEmpty(issue.ReadyLabelEventId))
        {
            return new Skip($"no recent event for the {label} label was found, so nobody can be said to have approved it");
        }

        if (issue.LastEditedAt is { } edited && edited > labelled)
        {
            return new Skip("the issue was edited after it was labelled");
        }

        return new Ready();
    }
}
