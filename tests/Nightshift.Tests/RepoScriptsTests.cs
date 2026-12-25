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

    /// <summary>A backtick in a double-quoted message runs what it quotes: <c>doctor</c> once started the whole stack this way.</summary>
    [Theory]
    [InlineData("scripts/doctor.sh")]
    [InlineData("scripts/check-commit-msg.sh")]
    [InlineData("images/workbench/build.sh")]
    public void AScriptHoldsNoUnescapedBacktick(string path) =>
        Assert.DoesNotContain(CodeLines(path), l => UnescapedBacktick().IsMatch(l));

    private static IEnumerable<string> CodeLines(string path) =>
        File.ReadLines(Path.Combine(RepoPaths.Root(), path)).Where(l => !l.TrimStart().StartsWith('#'));

    [GeneratedRegex(@"\bbash\s+\S+\.sh\b")]
    private static partial Regex BareBash();

    [GeneratedRegex(@"(?<!\\)`")]
    private static partial Regex UnescapedBacktick();
}
