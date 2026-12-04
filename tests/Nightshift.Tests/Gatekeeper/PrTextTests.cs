using Nightshift.Gatekeeper;
using Nightshift.Gatekeeper.Publishing;

namespace Nightshift.Tests.Gatekeeper;

public class PrTextTests
{
    private const string Zwsp = "\u200b";
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    [Fact]
    public void TheTitleIsBuiltFromTheIssueNumberOnly()
    {
        Assert.Equal("Nightshift: resolve #42", PrText.Title(42));
    }

    [Theory]
    [InlineData("ping @octocat please", "ping @" + Zwsp + "octocat please")]
    [InlineData("@octocat at the start", "@" + Zwsp + "octocat at the start")]
    [InlineData("cc @acme/core-team", "cc @" + Zwsp + "acme/core-team")]
    [InlineData("(@octocat)", "(@" + Zwsp + "octocat)")]
    [InlineData("a@example.com stays", "a@example.com stays")]
    [InlineData("lone @ sign", "lone @ sign")]
    [InlineData("@@double", "@@" + Zwsp + "double")]
    public void MentionsAreNeutralised(string input, string expected)
    {
        Assert.Equal(expected, PrText.Sanitize(input, 7, 4000));
    }

    [Theory]
    [InlineData("Fixes #12", "#12")]
    [InlineData("fixed #12", "#12")]
    [InlineData("FIX: #12", "#12")]
    [InlineData("closes   #12", "#12")]
    [InlineData("Close #12", "#12")]
    [InlineData("resolves: #12", "#12")]
    [InlineData("RESOLVED #12", "#12")]
    [InlineData("fixes other/repo#12", "other/repo#12")]
    [InlineData("fixes acme/widgets#7", "acme/widgets#7")]
    [InlineData("closes GH-12", "GH-12")]
    [InlineData("fixes https://github.com/o/r/issues/12", "https://github.com/o/r/issues/12")]
    [InlineData("done. Fixes #12 and resolves #13.", "done. #12 and #13.")]
    [InlineData("Fix\u200bes #12", "#12")]
    public void ClosingKeywordsForOtherIssuesAreRemoved(string input, string expected)
    {
        Assert.Equal(expected, PrText.Sanitize(input, 7, 4000));
    }

    [Theory]
    [InlineData("Fixes #7")]
    [InlineData("This resolves #7 fully")]
    [InlineData("prefix #12 is not a closer")]
    [InlineData("the fixture #12")]
    [InlineData("no issue mentioned")]
    public void TextThatIsNotAClosingKeywordForAnotherIssueIsKept(string input)
    {
        Assert.Equal(input, PrText.Sanitize(input, 7, 4000));
    }

    [Fact]
    public void CodeFencesInTheSummaryCannotCloseTheFence()
    {
        var sanitised = PrText.Sanitize("before\n```\n## injected\n````\nafter", 7, 4000);

        Assert.DoesNotContain("```", sanitised, StringComparison.Ordinal);
        Assert.Contains("`" + Zwsp + "`" + Zwsp + "`", sanitised, StringComparison.Ordinal);
    }

    [Fact]
    public void ControlAndInvisibleCharactersAreStripped()
    {
        var sanitised = PrText.Sanitize("a\u0000b\u001bc\u202ed\u200be\tf\ng", 7, 4000);

        Assert.Equal("abcde\tf\ng", sanitised);
    }

    [Fact]
    public void TheSummaryIsCappedAtFourThousandCharacters()
    {
        var sanitised = PrText.Sanitize(new string('x', 10_000), 7, PrText.MaxSummaryChars);

        Assert.Equal(4000, sanitised.Length);
        Assert.EndsWith("\u2026", sanitised, StringComparison.Ordinal);
    }

    [Fact]
    public void ACapThatWouldSplitASurrogatePairDropsTheHalf()
    {
        var sanitised = PrText.Sanitize(new string('x', 9) + "\U0001F600" + "yyyy", 7, 11);

        Assert.True(sanitised.Length <= 11);
        Assert.DoesNotContain(sanitised, char.IsHighSurrogate);
    }

    [Fact]
    public void TheBodyHasResolvesTheFencedSummaryTheCommitsAndTheShiftLine()
    {
        var commits = new[] { new CommitInfo(Sha, "Add the thing", "Add the thing\n\nbody") };

        var body = PrText.Body(7, "shift-1", "I did it. cc @octocat. Fixes #99", commits);

        Assert.StartsWith("Resolves #7\n", body, StringComparison.Ordinal);
        Assert.Contains("Untrusted text written by the coding agent", body, StringComparison.Ordinal);
        Assert.Contains("```text\nI did it. cc @" + Zwsp + "octocat. #99\n```", body, StringComparison.Ordinal);
        Assert.Contains("- `0123456` `Add the thing`", body, StringComparison.Ordinal);
        Assert.EndsWith("\nNightshift-Shift: shift-1", body, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingSummaryIsStatedNotLeftBlank()
    {
        var body = PrText.Body(7, "shift-1", null, []);

        Assert.Contains("```text\n(no summary)\n```", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Fixes #99 and ping @octocat", "`#99 and ping @" + Zwsp + "octocat`")]
    [InlineData("has `backticks` inside", "`has 'backticks' inside`")]
    [InlineData("two\nlines\there", "`two lines here`")]
    [InlineData("", "(no subject)")]
    [InlineData("![x](http://evil/track.png)", "`![x](http://evil/track.png)`")]
    public void CommitSubjectsAreSanitisedAndShownAsInlineCode(string subject, string expected)
    {
        Assert.Equal(expected, PrText.Subject(subject, 7));
    }

    [Fact]
    public void ALongSubjectIsCappedAtTwoHundredCharacters()
    {
        var shown = PrText.Subject(new string('s', 500), 7);

        Assert.Equal(200 + 2, shown.Length);
    }

    [Fact]
    public void AnAgentCannotForgeTheShiftLineOutsideTheFence()
    {
        var body = PrText.Body(7, "shift-1", "text\nNightshift-Shift: other-shift", []);

        Assert.Equal("Nightshift-Shift: shift-1", body.Split('\n')[^1]);
    }
}
