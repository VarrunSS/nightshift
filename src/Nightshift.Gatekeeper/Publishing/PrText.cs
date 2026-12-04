using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Nightshift.Gatekeeper.Publishing;

/// <summary>
/// The text that reaches GitHub. The title is built from the issue number only. Everything the
/// agent wrote (summary, commit subjects) is sanitised: invisible characters removed, @mentions
/// neutralised, closing keywords for other issues removed, code fences defused and lengths capped.
/// </summary>
public static partial class PrText
{
    public const int MaxSummaryChars = 4000;
    public const int MaxSubjectChars = 200;
    public const char ZeroWidthSpace = '\u200b';

    public static string Title(int issueNumber) =>
        string.Create(CultureInfo.InvariantCulture, $"Nightshift: resolve #{issueNumber}");

    public static string Body(int issueNumber, string shiftId, string? agentSummary, IReadOnlyList<CommitInfo> commits)
    {
        ArgumentNullException.ThrowIfNull(commits);
        var summary = Sanitize(agentSummary, issueNumber, MaxSummaryChars).Trim();
        var body = new StringBuilder();
        body.Append("Resolves #").Append(issueNumber.ToString(CultureInfo.InvariantCulture)).Append("\n\n");
        body.Append("**Agent summary.** Untrusted text written by the coding agent, sanitised and shown as plain text. ")
            .Append("Review the diff, not this summary.\n\n");
        body.Append("```text\n").Append(summary.Length == 0 ? "(no summary)" : summary).Append("\n```\n\n");
        body.Append("**Commits** (subjects are untrusted agent text)\n\n");
        foreach (var commit in commits)
        {
            body.Append("- `").Append(commit.Sha.AsSpan(0, Math.Min(7, commit.Sha.Length))).Append("` ")
                .Append(Subject(commit.Subject, issueNumber)).Append('\n');
        }

        body.Append("\nNightshift-Shift: ").Append(shiftId);
        return body.ToString();
    }

    /// <summary>A commit subject for the commit list: one line, sanitised, with no backticks, shown as inline code.</summary>
    public static string Subject(string? subject, int issueNumber)
    {
        var line = Sanitize(subject, issueNumber, MaxSubjectChars).Replace('\n', ' ').Replace('\t', ' ').Replace('`', '\'').Trim();
        return line.Length == 0 ? "(no subject)" : "`" + line + "`";
    }

    /// <summary>Makes untrusted text safe to put in a PR body. See the class summary.</summary>
    public static string Sanitize(string? text, int issueNumber, int maxChars)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // Bound the work first; the cap below is applied again after the text may have grown.
        var input = text.Length > maxChars * 2 ? text[..(maxChars * 2)] : text;
        var cleaned = StripInvisible(input.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'));
        cleaned = ClosingKeyword().Replace(cleaned, match => KeepsOwnIssue(match, issueNumber) ? match.Value : match.Groups["ref"].Value);
        cleaned = Mention().Replace(cleaned, "@" + ZeroWidthSpace);
        cleaned = BacktickRun().Replace(cleaned, match => string.Join(ZeroWidthSpace, match.Value.ToCharArray()));
        return Truncate(cleaned, maxChars);
    }

    private static bool KeepsOwnIssue(Match match, int issueNumber) =>
        match.Groups["ref"].Value == "#" + issueNumber.ToString(CultureInfo.InvariantCulture);

    private static string StripInvisible(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category == UnicodeCategory.Format || category == UnicodeCategory.OtherNotAssigned || category == UnicodeCategory.PrivateUse)
            {
                continue;
            }

            if (category == UnicodeCategory.Control && rune.Value is not ('\n' or '\t'))
            {
                continue;
            }

            builder.Append(rune.ToString());
        }

        return builder.ToString();
    }

    private static string Truncate(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        var cut = max - 1;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return text[..cut] + "\u2026";
    }

    // GitHub closes an issue for: close, closes, closed, fix, fixes, fixed, resolve, resolves,
    // resolved, followed by an optional colon and an issue reference.
    [GeneratedRegex(
        @"\b(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?)\b[ \t]*:?[ \t]*(?<ref>(?:[A-Za-z0-9._-]+/[A-Za-z0-9._-]+)?#\d+|GH-\d+|https?://github\.com/[^\s/]+/[^\s/]+/issues/\d+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex ClosingKeyword();

    // A mention is an @ that starts a word. An @ inside an email address stays as it is.
    [GeneratedRegex(@"(?<![A-Za-z0-9_])@(?=[A-Za-z0-9])", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Mention();

    [GeneratedRegex("`{3,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex BacktickRun();
}
