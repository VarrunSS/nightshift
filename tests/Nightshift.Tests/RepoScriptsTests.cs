using System.Text.RegularExpressions;

namespace Nightshift.Tests;

/// <summary>Traps in the repo's own Taskfile and shell scripts that only show on some machines.</summary>
[Trait("Category", "Unit")]
public sealed partial class RepoScriptsTests
{
    /// <summary>In cmd and PowerShell on Windows, plain <c>bash</c> is usually WSL's, which has neither Docker nor this machine's tools.</summary>
    [Fact]
    public void TheTaskfileNeverCallsWhicheverBashIsFirstOnThePath() =>
        Assert.DoesNotContain(CodeLines("Taskfile.yml"), l => BareBash().IsMatch(l));

    private static IEnumerable<string> CodeLines(string path) =>
        File.ReadLines(Path.Combine(RepoPaths.Root(), path)).Where(l => !l.TrimStart().StartsWith('#'));

    [GeneratedRegex(@"\bbash\s+\S+\.sh\b")]
    private static partial Regex BareBash();
}
