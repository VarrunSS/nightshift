using Nightshift.Dispatcher.Readiness;

namespace Nightshift.Dispatch.Tests.Readiness;

public sealed class ReadinessCheckTests
{
    private static readonly DateTimeOffset LabelledAt = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
    private static readonly string[] AllowList = ["owner/app", "Owner/Second"];

    private static IssueSnapshot Good() => new(
        "OPEN",
        false,
        ["bug", "nightshift:ready"],
        "Fix the thing",
        "It is broken.",
        "alice",
        null,
        LabelledAt,
        "LE_kwDO1");

    private static string? SkipReason(string repo, IssueSnapshot issue)
    {
        var verdict = ReadinessCheck.Evaluate(repo, issue, AllowList);
        return (verdict as Skip)?.Reason;
    }

    [Fact]
    public void AnOpenLabelledUneditedIssueOnAnAllowListedRepoIsReady()
    {
        Assert.IsType<Ready>(ReadinessCheck.Evaluate("owner/app", Good(), AllowList));
    }

    [Fact]
    public void AnEditBeforeOrAtTheLabelIsFine()
    {
        Assert.IsType<Ready>(ReadinessCheck.Evaluate("owner/app", Good() with { LastEditedAt = LabelledAt.AddMinutes(-5) }, AllowList));
        Assert.IsType<Ready>(ReadinessCheck.Evaluate("owner/app", Good() with { LastEditedAt = LabelledAt }, AllowList));
    }

    [Fact]
    public void RepoNamesAreComparedIgnoringCase()
    {
        Assert.IsType<Ready>(ReadinessCheck.Evaluate("owner/second", Good(), AllowList));
    }

    public static TheoryData<string, string, Func<IssueSnapshot, IssueSnapshot>, string> Refusals => new()
    {
        { "not on the allow-list", "stranger/repo", i => i, "not on the allow-list" },
        { "a pull request", "owner/app", i => i with { IsPullRequest = true }, "pull request" },
        { "closed", "owner/app", i => i with { State = "CLOSED" }, "not open" },
        { "label removed", "owner/app", i => i with { Labels = ["bug"] }, "no longer has the nightshift:ready label" },
        { "no label event", "owner/app", i => i with { ReadyLabeledAt = null, ReadyLabelEventId = null }, "no recent event" },
        { "no event id", "owner/app", i => i with { ReadyLabelEventId = null }, "no recent event" },
        { "edited after label", "owner/app", i => i with { LastEditedAt = LabelledAt.AddSeconds(1) }, "edited after it was labelled" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void EverythingElseIsSkippedWithAReason(string name, string repo, Func<IssueSnapshot, IssueSnapshot> change, string expected)
    {
        Assert.NotNull(name);
        var reason = SkipReason(repo, change(Good()));
        Assert.NotNull(reason);
        Assert.Contains(expected, reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ALabelCheckIsCaseInsensitive()
    {
        Assert.IsType<Ready>(ReadinessCheck.Evaluate("owner/app", Good() with { Labels = ["NightShift:Ready"] }, AllowList));
    }
}
