using Nightshift.Gatekeeper;

namespace Nightshift.Tests.Gatekeeper;

public class ProtectedPathsTests
{
    private static readonly ProtectedPaths Defaults = new();

    [Theory]
    // CI and the files that make tools run code
    [InlineData(".github/workflows/ci.yml", true)]
    [InlineData(".github/workflows/nested/deploy.yaml", true)]
    [InlineData(".github/actions/setup/action.yml", true)]
    [InlineData(".github/dependabot.yml", false)]
    [InlineData(".github/ISSUE_TEMPLATE/bug.md", false)]
    [InlineData("docs/.github/workflows/ci.yml", false)]
    [InlineData(".gitlab-ci.yml", true)]
    [InlineData(".circleci/config.yml", true)]
    [InlineData("azure-pipelines.yml", true)]
    [InlineData("Jenkinsfile", true)]
    [InlineData("build/Jenkinsfile", true)]
    [InlineData(".pre-commit-config.yaml", true)]
    [InlineData("lefthook.yml", true)]
    [InlineData(".lefthook.yml", true)]
    [InlineData(".husky/pre-push", true)]
    [InlineData("web/.husky/_/husky.sh", true)]
    [InlineData(".githooks/pre-commit", true)]
    // git and repo-level policy files
    [InlineData(".gitmodules", true)]
    [InlineData(".gitattributes", true)]
    [InlineData("sub/dir/.gitattributes", true)]
    [InlineData("CODEOWNERS", true)]
    [InlineData(".github/CODEOWNERS", true)]
    [InlineData("docs/CODEOWNERS", true)]
    [InlineData(".nightshift.yml", true)]
    [InlineData("nightshift.yml", false)]
    [InlineData(".claude/settings.json", true)]
    [InlineData("pkg/.claude/settings.json", true)]
    [InlineData(".mcp.json", true)]
    [InlineData(".gitleaks.toml", true)]
    [InlineData(".gitleaksignore", true)]
    // lint and format config
    [InlineData(".editorconfig", true)]
    [InlineData("src/.editorconfig", true)]
    [InlineData(".eslintrc", true)]
    [InlineData(".eslintrc.json", true)]
    [InlineData("eslint.config.mjs", true)]
    [InlineData(".prettierrc.yaml", true)]
    [InlineData("stylelint.config.js", true)]
    [InlineData(".stylelintrc.json", true)]
    [InlineData("Directory.Build.props", true)]
    [InlineData("src/Directory.Build.props", true)]
    [InlineData(".globalconfig", true)]
    // ordinary files
    [InlineData("README.md", false)]
    [InlineData("src/app.cs", false)]
    [InlineData("src/github/workflows.cs", false)]
    [InlineData("eslint-notes.md", false)]
    [InlineData("docs/editorconfig.md", false)]
    // case, whitespace of the filesystem, and tricks
    [InlineData(".GITHUB/WORKFLOWS/ci.yml", true)]
    [InlineData(".GitHub/Workflows/CI.YML", true)]
    [InlineData("codeowners", true)]
    [InlineData("JENKINSFILE", true)]
    [InlineData("./.github/workflows/ci.yml", true)]
    [InlineData(".github//workflows///ci.yml", true)]
    [InlineData(".github\\workflows\\ci.yml", true)]
    [InlineData(".github/./workflows/ci.yml", true)]
    [InlineData("docs/../.github/workflows/ci.yml", true)]
    [InlineData(".github/workflows./ci.yml", true)]
    [InlineData(".github/workflows /ci.yml", true)]
    [InlineData(".github/work\u200bflows/ci.yml", true)]
    [InlineData(".git\u200bhub/workflows/ci.yml", true)]
    [InlineData("\ufeffCODEOWNERS", true)]
    [InlineData("CODE\u00adOWNERS", true)]
    [InlineData("CODEOWNERS\u2060", true)]
    [InlineData(".GITHUB/\u200bWORKFLOWS/ci.yml", true)]
    [InlineData(".GITHUB/WORKFLOWS/\u212a.yml", true)]
    [InlineData("\u212aODEOWNERS", false)]
    [InlineData(".Githooks/pre-push", true)]
    [InlineData(".gitHooks/PRE-PUSH", true)]
    [InlineData("", false)]
    [InlineData("/", false)]
    [InlineData(".", false)]
    public void ADefaultPathIsProtectedOrNot(string path, bool expected)
    {
        Assert.Equal(expected, Defaults.IsProtected(path));
    }

    [Theory]
    [InlineData("CODEOWNERS")]
    [InlineData("\uff23\uff2f\uff24\uff25\uff2f\uff37\uff2e\uff25\uff32\uff33")]
    [InlineData("Jenkin\u017fFile")]
    [InlineData(".g\u0131thooks/pre-push")]
    public void UnicodeLookalikesOfCaseFoldedLettersAreFolded(string path)
    {
        // K (Kelvin sign), the long s and the dotless i fold to k, s and i: the same names on a case-insensitive disk.
        Assert.True(Defaults.IsProtected(path));
    }

    [Fact]
    public void TheRuleThatMatchedIsReportedAsWritten()
    {
        Assert.Equal(".github/workflows/", Defaults.Why(".GitHub/Workflows/ci.yml"));
        Assert.Equal("CODEOWNERS", Defaults.Why("a/b/codeowners"));
        Assert.Null(Defaults.Why("src/app.cs"));
    }

    [Theory]
    [InlineData("Taskfile.yml", "Taskfile.yml", true)]
    [InlineData("Taskfile.yml", "sub/Taskfile.yml", true)]
    [InlineData("Taskfile.yml", "sub/taskfile.YML", true)]
    [InlineData("scripts/", "scripts/build.sh", true)]
    [InlineData("scripts/", "scripts/deep/er/x.sh", true)]
    [InlineData("scripts/", "other/scripts/build.sh", false)]
    [InlineData("scripts", "other/scripts/build.sh", true)]
    [InlineData("/scripts", "scripts/build.sh", true)]
    [InlineData("/scripts", "other/scripts/build.sh", false)]
    [InlineData("tests/golden/*.txt", "tests/golden/a.txt", true)]
    [InlineData("tests/golden/*.txt", "tests/golden/a.md", false)]
    [InlineData("tests/golden/*.txt", "tests/golden/sub/a.txt", false)]
    [InlineData("*.lock", "yarn.lock", true)]
    [InlineData("*.lock", "a/b/Cargo.LOCK", true)]
    [InlineData("data?.json", "data1.json", true)]
    [InlineData("data?.json", "data10.json", false)]
    [InlineData("v[0-9].txt", "v7.txt", true)]
    [InlineData("v[0-9].txt", "vx.txt", false)]
    [InlineData("v[!0-9].txt", "vx.txt", true)]
    [InlineData("v[!0-9].txt", "v7.txt", false)]
    [InlineData("a[b.txt", "a[b.txt", true)]
    [InlineData("docs\\guide\\", "docs/guide/x.md", true)]
    [InlineData("./docs/guide", "docs/guide/x.md", true)]
    [InlineData("docs//guide", "docs/guide/x.md", true)]
    [InlineData("Makefile", "MAKEFILE", true)]
    [InlineData("Docs/Guide/", "docs/guide/x.md", true)]
    public void AnAddEntryMatchesByItsShape(string entry, string path, bool expected)
    {
        var rules = new ProtectedPaths(add: [entry]);

        Assert.Equal(expected, rules.IsProtected(path));
    }

    [Theory]
    [InlineData(".editorconfig", ".editorconfig", false)]
    [InlineData(".editorconfig", "src/.editorconfig", true)]
    [InlineData(".github/workflows/release.yml", ".github/workflows/release.yml", false)]
    [InlineData(".github/workflows/release.yml", ".github/workflows/ci.yml", true)]
    [InlineData(".github/workflows", ".github/workflows/ci.yml", false)]
    [InlineData(".github/workflows", ".github/actions/x/action.yml", true)]
    [InlineData(".EditorConfig", ".editorconfig", false)]
    [InlineData("./.editorconfig", ".editorconfig", false)]
    public void AnAllowEntryIsAnchoredAndFreesOnlyWhatItNames(string allow, string path, bool expected)
    {
        var rules = new ProtectedPaths(allow: [allow]);

        Assert.Equal(expected, rules.IsProtected(path));
    }

    [Fact]
    public void AddWinsOverAllowWhenBothNameThePath()
    {
        var rules = new ProtectedPaths(add: [".editorconfig"], allow: [".editorconfig"]);

        Assert.True(rules.IsProtected(".editorconfig"));
    }

    [Fact]
    public void AnAllowEntryCannotFreeAnAddedPathEvenThroughAParentFolder()
    {
        var rules = new ProtectedPaths(add: ["scripts/deploy.sh"], allow: ["scripts"]);

        Assert.True(rules.IsProtected("scripts/deploy.sh"));
        Assert.False(rules.IsProtected("scripts/other.sh"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/")]
    [InlineData(".")]
    public void AnEntryThatNamesNothingProtectsNothingExtra(string entry)
    {
        var rules = new ProtectedPaths(add: [entry], allow: [entry]);

        Assert.False(rules.IsProtected("src/app.cs"));
        Assert.True(rules.IsProtected(".github/workflows/ci.yml"));
    }

    [Theory]
    [InlineData("docs/link", "../.github/workflows", true)]
    [InlineData("docs/link", "../.github/workflows/ci.yml", true)]
    [InlineData("docs/link", "../.github", true)]
    [InlineData("link", ".github", true)]
    [InlineData("link", ".", true)]
    [InlineData("link", "..", true)]
    [InlineData("a/b/link", "../../.GitHub/Workflows", true)]
    [InlineData("link", "CODEOWNERS", true)]
    [InlineData("docs/link", "../CODEOWNERS", true)]
    [InlineData("docs/link", "/.github/workflows", true)]
    [InlineData("docs/link", "../src/app.cs", false)]
    [InlineData("docs/link", "notes.md", false)]
    [InlineData("link", "src", false)]
    [InlineData("link", "src/.github", false)]
    public void ASymlinkIsCaughtWhenItsResolvedTargetIsOrHoldsAProtectedPath(string link, string target, bool expected)
    {
        Assert.Equal(expected, Defaults.WhyLinkTarget(link, target) is not null);
    }

    [Fact]
    public void ADefaultListEntryIsAlwaysWrittenOutInDefaults()
    {
        Assert.Contains(".github/workflows/", ProtectedPaths.Defaults);
        Assert.Contains("CODEOWNERS", ProtectedPaths.Defaults);
        Assert.Contains(".gitleaks.toml", ProtectedPaths.Defaults);
        Assert.Contains(".nightshift.yml", ProtectedPaths.Defaults);
    }
}
