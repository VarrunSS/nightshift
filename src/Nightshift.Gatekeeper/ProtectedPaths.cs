using System.Globalization;
using System.Text;
using Nightshift.Core;

namespace Nightshift.Gatekeeper;

/// <summary>
/// The files that judge the agent's work (CI, hooks, lint and secret-scan config, the repo contract)
/// and the rules for when a path is one of them. Pure: it never touches the file system or git.
/// </summary>
/// <remarks>
/// A rule written without a slash matches that name at any depth, and everything below a match.
/// A rule with a slash is anchored at the repo root and covers everything below it. <c>*</c>, <c>?</c>
/// and <c>[...]</c> work inside one path segment. Matching ignores case (full Unicode case folding),
/// invisible format characters, full-width letters, <c>./</c>, <c>//</c>, backslashes and trailing dots or spaces (which
/// Windows drops). A path is protected when an <c>add</c> rule covers it, or a default rule covers it
/// and no <c>allow</c> rule does. <c>allow</c> rules are always anchored at the root.
/// </remarks>
public sealed class ProtectedPaths
{
    /// <summary>A default entry is anchored when it holds a slash, otherwise it matches at any depth.</summary>
    private static readonly string[] DefaultEntries =
    [
        // CI
        ".github/workflows/",
        ".github/actions/",
        ".gitlab-ci.yml",
        ".gitlab-ci.yaml",
        ".circleci",
        ".travis.yml",
        "azure-pipelines.yml",
        "bitbucket-pipelines.yml",
        "Jenkinsfile",
        "CODEOWNERS",

        // Hooks, and files that make git or tools run or fetch things
        ".pre-commit-config.yaml",
        "lefthook.yml",
        ".lefthook.yml",
        "lefthook.yaml",
        ".husky",
        ".githooks",
        ".gitmodules",
        ".gitattributes",
        ".git",

        // Nightshift's own contract and the agent's own configuration
        ".nightshift.yml",
        ".claude",
        ".mcp.json",

        // Secret-scan config
        ".gitleaks.toml",
        ".gitleaksignore",

        // Lint and format config
        ".editorconfig",
        ".eslintrc*",
        "eslint.config.*",
        ".prettierrc*",
        "prettier.config.*",
        ".stylelintrc*",
        "stylelint.config.*",
        "Directory.Build.props",
        ".globalconfig",
    ];

    /// <summary>
    /// Letters whose simple case folding .NET's invariant upper/lower mapping does not reach: they
    /// fold to the plain letter on a case-insensitive file system.
    /// </summary>
    private static readonly Dictionary<int, int> SpecialFolds = new()
    {
        [0x017F] = 's', // long s
        [0x0131] = 'i', // dotless i
        [0x0130] = 'i', // dotted capital I
        [0x212A] = 'k', // Kelvin sign
        [0x212B] = 0x00E5, // Angstrom sign
        [0x2126] = 0x03C9, // Ohm sign
        [0x03C2] = 0x03C3, // final sigma
        [0x00B5] = 0x03BC, // micro sign
        [0x1E9E] = 0x00DF, // capital sharp s
    };

    private readonly Rule[] _add;
    private readonly Rule[] _allow;

    public ProtectedPaths(IEnumerable<string>? add = null, IEnumerable<string>? allow = null)
    {
        _add = (add ?? []).Select(entry => Rule.Create(entry, forceAnchored: false)).OfType<Rule>().ToArray();
        _allow = (allow ?? []).Select(entry => Rule.Create(entry, forceAnchored: true)).OfType<Rule>().ToArray();
    }

    /// <summary>The built-in list, as written.</summary>
    public static IReadOnlyList<string> Defaults => DefaultEntries;

    private static Rule[] DefaultRules { get; } =
        DefaultEntries.Select(entry => Rule.Create(entry, forceAnchored: false)).OfType<Rule>().ToArray();

    public static ProtectedPaths FromContract(RepoContract contract)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return new ProtectedPaths(contract.ProtectedAdd, contract.ProtectedAllow);
    }

    /// <summary>The rule that makes <paramref name="path"/> protected, as written, or null when it is free.</summary>
    public string? Why(string path) => WhySegments(Segments(path));

    public bool IsProtected(string path) => Why(path) is not null;

    /// <summary>
    /// For a symlink: protected when its target, resolved against the link's folder, is a protected
    /// path or a folder that holds one (so <c>link -> .github</c> is caught). Returns the target as
    /// resolved, for the message, or null when the link is harmless.
    /// </summary>
    public string? WhyLinkTarget(string linkPath, string target)
    {
        var linkSegments = Segments(linkPath);
        var folder = linkSegments.Count == 0 ? [] : linkSegments.Take(linkSegments.Count - 1);
        var targetSegments = target.StartsWith('/') || target.StartsWith('\\')
            ? Segments(target)
            : Segments(string.Join('/', folder) + "/" + target);
        var resolved = string.Join('/', targetSegments);
        if (targetSegments.Count == 0)
        {
            return "the repository root";
        }

        return WhySegments(targetSegments) is not null || HoldsProtected(targetSegments) ? resolved : null;
    }

    /// <summary>Splits a path into comparable segments: format characters and trailing dots or spaces dropped, case folded, <c>.</c> and <c>..</c> resolved.</summary>
    internal static List<string> Segments(string path)
    {
        var result = new List<string>();
        foreach (var raw in path.Replace('\\', '/').Split('/'))
        {
            var folded = Fold(raw);
            if (folded is "" or ".")
            {
                continue;
            }

            if (folded == "..")
            {
                if (result.Count > 0)
                {
                    result.RemoveAt(result.Count - 1);
                }

                continue;
            }

            var trimmed = folded.TrimEnd('.', ' ');
            if (trimmed.Length > 0)
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    private static string Fold(string segment)
    {
        var builder = new StringBuilder(segment.Length);
        foreach (var rune in segment.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
            {
                continue;
            }

            // Full-width forms (U+FF01 to U+FF5E) are the ASCII characters 0xFEE0 lower. The runtime
            // runs in invariant mode, where string normalisation is not available, so this is done by hand.
            var mapped = rune.Value is >= 0xFF01 and <= 0xFF5E
                ? new Rune(rune.Value - 0xFEE0)
                : SpecialFolds.TryGetValue(rune.Value, out var plain) ? new Rune(plain) : rune;
            builder.Append(Rune.ToLowerInvariant(Rune.ToUpperInvariant(mapped)).ToString());
        }

        return builder.ToString();
    }

    private string? WhySegments(List<string> segments)
    {
        if (segments.Count == 0)
        {
            return null;
        }

        foreach (var rule in _add)
        {
            if (rule.Matches(segments))
            {
                return rule.Text;
            }
        }

        foreach (var rule in DefaultRules)
        {
            if (rule.Matches(segments))
            {
                return _allow.Any(allow => allow.Matches(segments)) ? null : rule.Text;
            }
        }

        return null;
    }

    private bool HoldsProtected(List<string> segments) =>
        _add.Concat(DefaultRules).Any(rule => rule.IsBelow(segments));

    private sealed class Rule
    {
        private Rule(string text, List<string> segments, bool anchored)
        {
            Text = text;
            Segments = segments;
            Anchored = anchored;
        }

        public string Text { get; }

        private List<string> Segments { get; }

        private bool Anchored { get; }

        /// <summary>Null when the entry names nothing (empty, <c>/</c>, <c>.</c>).</summary>
        public static Rule? Create(string entry, bool forceAnchored)
        {
            var text = entry.Trim();
            var segments = ProtectedPaths.Segments(text);
            if (segments.Count == 0)
            {
                return null;
            }

            var anchored = forceAnchored || text.Contains('/', StringComparison.Ordinal) || text.Contains('\\', StringComparison.Ordinal);
            return new Rule(text, segments, anchored);
        }

        public bool Matches(List<string> path)
        {
            if (!Anchored)
            {
                return path.Any(segment => Glob.IsMatch(Segments[0], segment));
            }

            if (path.Count < Segments.Count)
            {
                return false;
            }

            for (var i = 0; i < Segments.Count; i++)
            {
                if (!Glob.IsMatch(Segments[i], path[i]))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>True when this anchored rule covers something strictly inside <paramref name="path"/>.</summary>
        public bool IsBelow(List<string> path)
        {
            if (!Anchored || path.Count >= Segments.Count)
            {
                return false;
            }

            for (var i = 0; i < path.Count; i++)
            {
                if (!Glob.IsMatch(Segments[i], path[i]))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>Glob matching inside one segment: <c>*</c>, <c>?</c> and <c>[...]</c> (with <c>!</c> or <c>^</c> to negate, and ranges).</summary>
    private static class Glob
    {
        public static bool IsMatch(string pattern, string text) => Match(pattern, 0, text, 0);

        private static bool Match(string pattern, int p, string text, int t)
        {
            while (p < pattern.Length)
            {
                var c = pattern[p];
                if (c == '*')
                {
                    while (p < pattern.Length && pattern[p] == '*')
                    {
                        p++;
                    }

                    if (p == pattern.Length)
                    {
                        return true;
                    }

                    for (var skip = t; skip <= text.Length; skip++)
                    {
                        if (Match(pattern, p, text, skip))
                        {
                            return true;
                        }
                    }

                    return false;
                }

                if (t >= text.Length)
                {
                    return false;
                }

                if (c == '?')
                {
                    p++;
                    t++;
                }
                else if (c == '[' && TryClass(pattern, p, text[t], out var matched, out var next))
                {
                    if (!matched)
                    {
                        return false;
                    }

                    p = next;
                    t++;
                }
                else
                {
                    if (c != text[t])
                    {
                        return false;
                    }

                    p++;
                    t++;
                }
            }

            return t == text.Length;
        }

        /// <summary>Reads a <c>[...]</c> class at <paramref name="start"/>. False when there is no closing bracket (then the bracket is a literal).</summary>
        private static bool TryClass(string pattern, int start, char value, out bool matched, out int next)
        {
            matched = false;
            next = start;
            var i = start + 1;
            var negate = false;
            if (i < pattern.Length && pattern[i] is '!' or '^')
            {
                negate = true;
                i++;
            }

            var first = true;
            var any = false;
            while (i < pattern.Length && (pattern[i] != ']' || first))
            {
                first = false;
                var low = pattern[i];
                var high = low;
                if (i + 2 < pattern.Length && pattern[i + 1] == '-' && pattern[i + 2] != ']')
                {
                    high = pattern[i + 2];
                    i += 2;
                }

                if (value >= low && value <= high)
                {
                    any = true;
                }

                i++;
            }

            if (i >= pattern.Length)
            {
                return false;
            }

            matched = any != negate;
            next = i + 1;
            return true;
        }
    }
}
