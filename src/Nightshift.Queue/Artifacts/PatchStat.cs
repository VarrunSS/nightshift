using System.Globalization;
using System.Text.RegularExpressions;

namespace Nightshift.Queue.Artifacts;

/// <summary>One file in a patch: its path and how many lines were added and deleted (null for a binary file).</summary>
public sealed record ChangedFile(string Path, int? Added, int? Deleted, bool Binary);

/// <summary>The changed files of a patch, at most <see cref="ArtifactLimits.ChangedFiles"/> of them, and how many there were.</summary>
public sealed record PatchStats(IReadOnlyList<ChangedFile> Files, int Total);

/// <summary>
/// Reads the files and the +/- line counts out of the agent's own <c>changes.patch</c> (<c>git format-patch --binary</c>), as
/// text only: git is never run on it. Hunk headers say how many lines each hunk holds, so a commit message or the
/// <c>-- </c> signature line is never counted. This is for display; the Gatekeeper's verified list is what decides.
/// </summary>
public static partial class PatchStat
{
    public static PatchStats Parse(string patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var files = new Dictionary<string, Counts>(StringComparer.Ordinal);
        var order = new List<string>();
        Counts? current = null;
        int oldLeft = 0, newLeft = 0;

        foreach (var raw in patch.Split('\n'))
        {
            var line = raw.EndsWith('\r') ? raw[..^1] : raw;
            if (oldLeft > 0 || newLeft > 0)
            {
                // Inside a hunk: count by the first character.
                switch (line.Length > 0 ? line[0] : ' ')
                {
                    case '+':
                        current!.Added++;
                        newLeft--;
                        continue;
                    case '-':
                        current!.Deleted++;
                        oldLeft--;
                        continue;
                    case '\\':
                        continue;
                    case ' ':
                        oldLeft--;
                        newLeft--;
                        continue;
                    default:
                        oldLeft = 0;
                        newLeft = 0;
                        break;
                }
            }

            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                var path = PathOf(line["diff --git ".Length..]);
                if (!files.TryGetValue(path, out current))
                {
                    current = new Counts();
                    files[path] = current;
                    order.Add(path);
                }
            }
            else if (current is not null && (line.StartsWith("GIT binary patch", StringComparison.Ordinal) || line.StartsWith("Binary files ", StringComparison.Ordinal)))
            {
                current.Binary = true;
            }
            else if (current is not null && HunkHeader().Match(line) is { Success: true } hunk)
            {
                oldLeft = Count(hunk.Groups["old"]);
                newLeft = Count(hunk.Groups["new"]);
            }
            else if (line.StartsWith("From ", StringComparison.Ordinal) && FromLine().IsMatch(line))
            {
                current = null;
            }
        }

        var shown = order.Take(ArtifactLimits.ChangedFiles)
            .Select(p => new ChangedFile(
                ArtifactText.CleanLine(p, ArtifactLimits.PathChars),
                files[p].Binary ? null : files[p].Added,
                files[p].Binary ? null : files[p].Deleted,
                files[p].Binary))
            .ToList();
        return new PatchStats(shown, order.Count);
    }

    private static int Count(Group group) =>
        group.Success && int.TryParse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 1;

    /// <summary>The path from <c>a/x b/x</c>. For a rename, the new name; for a path with spaces, the half that mirrors the other.</summary>
    private static string PathOf(string rest)
    {
        for (var i = rest.IndexOf(" b/", StringComparison.Ordinal); i >= 0; i = rest.IndexOf(" b/", i + 1, StringComparison.Ordinal))
        {
            var left = rest[..i];
            var right = rest[(i + 1)..];
            if (left.StartsWith("a/", StringComparison.Ordinal) && left[2..] == right[2..])
            {
                return right[2..];
            }
        }

        var last = rest.LastIndexOf(" b/", StringComparison.Ordinal);
        return last >= 0 ? rest[(last + 3)..] : rest;
    }

    [GeneratedRegex(@"^@@ -\d+(?:,(?<old>\d+))? \+\d+(?:,(?<new>\d+))? @@")]
    private static partial Regex HunkHeader();

    [GeneratedRegex(@"^From [0-9a-f]{40,64} ")]
    private static partial Regex FromLine();

    private sealed class Counts
    {
        public int Added;
        public int Deleted;
        public bool Binary;
    }
}
