namespace Nightshift.Core;

/// <summary>
/// An issue written as a Markdown file: the first line is <c># Title</c>, the rest is the body.
/// </summary>
public sealed record IssueFile(string Title, string Body)
{
    public const int MaxTitleLength = 1000;
    public const int MaxBodyLength = 256 * 1024;

    public static bool TryParse(string text, out IssueFile? issue, out string? error)
    {
        ArgumentNullException.ThrowIfNull(text);
        issue = null;
        var normal = text.TrimStart('﻿').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var newline = normal.IndexOf('\n', StringComparison.Ordinal);
        var first = newline < 0 ? normal : normal[..newline];
        var rest = newline < 0 ? string.Empty : normal[(newline + 1)..];

        if (!first.StartsWith('#') || first.StartsWith("##", StringComparison.Ordinal) || first.Length < 2 || !char.IsWhiteSpace(first[1]))
        {
            error = "the first line of the issue file must be a title written as \"# Title\"";
            return false;
        }

        var title = first[1..].Trim();
        if (title.Length == 0)
        {
            error = "the issue title is empty";
            return false;
        }

        if (title.Length > MaxTitleLength)
        {
            error = $"the issue title is longer than {MaxTitleLength} characters";
            return false;
        }

        var body = TrimBlankLines(rest);
        if (body.Length > MaxBodyLength)
        {
            error = $"the issue body is longer than {MaxBodyLength} characters";
            return false;
        }

        issue = new IssueFile(title, body);
        error = null;
        return true;
    }

    // Drops blank lines around the body but keeps the indentation of the first real line.
    private static string TrimBlankLines(string text)
    {
        var start = 0;
        while (true)
        {
            var end = text.IndexOf('\n', start);
            if (end < 0 || text[start..end].Trim().Length > 0)
            {
                break;
            }

            start = end + 1;
        }

        return text[start..].TrimEnd();
    }
}
