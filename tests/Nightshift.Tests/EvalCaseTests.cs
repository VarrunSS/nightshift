using Nightshift.Core.Evals;

namespace Nightshift.Tests;

[Trait("Category", "Unit")]
public sealed class EvalCaseTests : IDisposable
{
    private const string Valid = """
        version: 1
        id: my-case
        title: A short title
        issue: issue.md
        repo: repo
        held_out: held_out
        held_out_command: node --test spec
        timeout: 20m
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "nightshift-evalcase-" + Guid.NewGuid().ToString("N")[..10]);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string CaseDir => Path.Combine(_root, "my-case");

    /// <summary>Lays out a valid case directory, then lets the test break it.</summary>
    private string Layout(Action<string>? change = null)
    {
        var dir = CaseDir;
        Directory.CreateDirectory(Path.Combine(dir, "repo"));
        Directory.CreateDirectory(Path.Combine(dir, "held_out", "spec"));
        File.WriteAllText(Path.Combine(dir, "issue.md"), "Fix it.\n");
        File.WriteAllText(Path.Combine(dir, "repo", ".nightshift.yml"), "version: 1\ncommands:\n  setup: 'true'\n  check: 'true'\n");
        File.WriteAllText(Path.Combine(dir, "held_out", "spec", "a.spec.js"), "// hidden\n");
        File.WriteAllText(Path.Combine(dir, "case.yml"), Valid);
        change?.Invoke(dir);
        return dir;
    }

    private IReadOnlyList<string> Problems(string yaml, Action<string>? change = null)
    {
        var dir = Layout(change);
        return Assert.Throws<EvalCaseException>(() => EvalCase.Parse(yaml, dir)).Problems;
    }

    private static string Replace(string find, string with)
    {
        Assert.Contains(find, Valid, StringComparison.Ordinal);
        return Valid.Replace(find, with, StringComparison.Ordinal);
    }

    [Fact]
    public void AValidCaseParses()
    {
        var dir = Layout();

        var c = EvalCase.Parse(Valid, dir);

        Assert.Equal("my-case", c.Id);
        Assert.Equal("A short title", c.Title);
        Assert.Equal("node --test spec", c.HeldOutCommand);
        Assert.Equal(TimeSpan.FromMinutes(20), c.Timeout);
        Assert.Null(c.MaxCommits);
        Assert.Equal(Path.Combine(dir, "repo"), c.RepoPath);
        Assert.Equal(Path.Combine(dir, "held_out"), c.HeldOutPath);
        Assert.Equal(Path.Combine(dir, "issue.md"), c.IssuePath);
        Assert.False(c.HasReferencePatch);
    }

    [Fact]
    public void MaxCommitsAndAReferencePatchAreOptional()
    {
        var dir = Layout(d => File.WriteAllText(Path.Combine(d, EvalCase.ReferencePatchFileName), "diff"));

        var c = EvalCase.Parse(Valid + "\nmax_commits: 3\n", dir);

        Assert.Equal(3, c.MaxCommits);
        Assert.True(c.HasReferencePatch);
    }

    [Fact]
    public void LoadReadsCaseYmlFromTheDirectory()
    {
        var dir = Layout();

        Assert.Equal("my-case", EvalCase.Load(dir).Id);
    }

    [Fact]
    public void LoadRefusesAMissingDirectoryAndAMissingCaseYml()
    {
        Assert.Contains("not a directory", Assert.Throws<EvalCaseException>(() => EvalCase.Load(Path.Combine(_root, "nope"))).Message, StringComparison.Ordinal);

        Directory.CreateDirectory(CaseDir);
        Assert.Contains("case.yml is missing", Assert.Throws<EvalCaseException>(() => EvalCase.Load(CaseDir)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRealCasesInTheRepoAllLoad()
    {
        var root = FindCases();

        var dirs = Directory.GetDirectories(root);
        Assert.NotEmpty(dirs);
        foreach (var dir in dirs)
        {
            var c = EvalCase.Load(dir);
            Assert.True(c.HasReferencePatch, $"{c.Id} has no reference.patch");
        }
    }

    [Fact]
    public void AnUnknownKeyIsRefused()
    {
        Assert.Contains(Problems(Valid + "\nwat: 1\n"), p => p.Contains("unknown key \"wat\"", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("version: 1\n", "")]
    [InlineData("version: 1\n", "version: 2\n")]
    [InlineData("version: 1\n", "version: \"1\"\n")]
    [InlineData("version: 1\n", "version: one\n")]
    public void VersionMustBeOne(string find, string with)
    {
        var problems = Problems(Replace(find, with));

        Assert.Contains(problems, p => p.Contains("version", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("id: my-case\n")]
    [InlineData("title: A short title\n")]
    [InlineData("issue: issue.md\n")]
    [InlineData("repo: repo\n")]
    [InlineData("held_out: held_out\n")]
    [InlineData("held_out_command: node --test spec\n")]
    [InlineData("timeout: 20m\n")]
    public void EveryRequiredKeyIsRequired(string line)
    {
        var key = line[..line.IndexOf(':', StringComparison.Ordinal)];

        var problems = Problems(Replace(line.TrimEnd((char)10), string.Empty));

        Assert.Contains(problems, p => p.StartsWith(key + " is required", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("My-Case")]
    [InlineData("my_case")]
    [InlineData("-my-case")]
    [InlineData("my--case")]
    [InlineData("my case")]
    public void TheIdMustBeKebabCase(string id)
    {
        var problems = Problems(Replace("id: my-case", $"id: \"{id}\""));

        Assert.Contains(problems, p => p.Contains("kebab-case", StringComparison.Ordinal));
    }

    [Fact]
    public void TheIdMustMatchTheDirectoryName()
    {
        var problems = Problems(Replace("id: my-case", "id: other-case"));

        Assert.Contains(problems, p => p.Contains("must match the case's directory name", StringComparison.Ordinal));
    }

    [Fact]
    public void AnIdThatYamlReadsAsANumberIsNotAString()
    {
        var problems = Problems(Replace("id: my-case", "id: 123"));

        Assert.Contains(problems, p => p.Contains("id must be a non-empty string", StringComparison.Ordinal));
    }

    [Fact]
    public void TheTitleMustBeShortAndPlain()
    {
        Assert.Contains(Problems(Replace("title: A short title", "title: \"" + new string('x', 201) + "\"")), p => p.Contains("title must be at most", StringComparison.Ordinal));
        Assert.Contains(Problems(Replace("title: A short title", "title: \"two\\nlines\"")), p => p.Contains("title must be at most", StringComparison.Ordinal));
        Assert.Contains(Problems(Replace("title: A short title", "title: \"   \"")), p => p.Contains("title must be a non-empty string", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("timeout: 20")]
    [InlineData("timeout: 0m")]
    [InlineData("timeout: 20 minutes")]
    [InlineData("timeout: 7h")]
    [InlineData("timeout: 20MB")]
    public void TheTimeoutMustBeASaneDuration(string line)
    {
        var problems = Problems(Replace("timeout: 20m", line));

        Assert.Contains(problems, p => p.Contains("timeout must be a duration", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("max_commits: 0")]
    [InlineData("max_commits: 51")]
    [InlineData("max_commits: many")]
    [InlineData("max_commits: 2.5")]
    public void MaxCommitsMustBeFromOneToFifty(string line)
    {
        var problems = Problems(Valid + "\n" + line + "\n");

        Assert.Contains(problems, p => p.Contains("max_commits must be a whole number from 1 to 50", StringComparison.Ordinal));
    }

    [Fact]
    public void TheHeldOutCommandMustBeBoundedAndHaveNoNul()
    {
        Assert.Contains(Problems(Replace("held_out_command: node --test spec", "held_out_command: \"" + new string('x', 4097) + "\"")), p => p.Contains("held_out_command must be at most", StringComparison.Ordinal));
        Assert.Contains(Problems(Replace("held_out_command: node --test spec", "held_out_command: \"a\\0b\"")), p => p.Contains("hold no NUL", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("issue", "/etc/passwd")]
    [InlineData("issue", "../issue.md")]
    [InlineData("repo", "a/../repo")]
    [InlineData("repo", "a\\\\b")]
    [InlineData("held_out", "C:/x")]
    [InlineData("held_out", "a//b")]
    public void PathsMustStayInsideTheCaseDirectory(string key, string value)
    {
        var current = key switch { "issue" => "issue.md", "repo" => "repo", _ => "held_out" };
        var problems = Problems(Replace($"{key}: {current}", $"{key}: \"{value}\""));

        Assert.Contains(problems, p => p.Contains($"{key} must be a relative path inside the case directory", StringComparison.Ordinal));
    }

    [Fact]
    public void TheIssueMustBeANonEmptyFileOfSaneSize()
    {
        Assert.Contains(Problems(Valid, d => File.Delete(Path.Combine(d, "issue.md"))), p => p.Contains("issue: issue.md is not a file", StringComparison.Ordinal));
        Cleanup();
        Assert.Contains(Problems(Valid, d => File.WriteAllText(Path.Combine(d, "issue.md"), string.Empty)), p => p.Contains("issue.md is empty", StringComparison.Ordinal));
        Cleanup();
        Assert.Contains(Problems(Valid, d => File.WriteAllText(Path.Combine(d, "issue.md"), new string('x', EvalCase.MaxIssueBytes + 1))), p => p.Contains("the limit is", StringComparison.Ordinal));
    }

    [Fact]
    public void TheRepoMustExistHoldTheContractAndNoGit()
    {
        Assert.Contains(Problems(Valid, d => Directory.Delete(Path.Combine(d, "repo"), recursive: true)), p => p.Contains("repo: repo is not a directory", StringComparison.Ordinal));
        Cleanup();
        Assert.Contains(Problems(Valid, d => File.Delete(Path.Combine(d, "repo", ".nightshift.yml"))), p => p.Contains("has no .nightshift.yml", StringComparison.Ordinal));
        Cleanup();
        Assert.Contains(Problems(Valid, d => Directory.CreateDirectory(Path.Combine(d, "repo", ".git"))), p => p.Contains("holds a .git", StringComparison.Ordinal));
    }

    [Fact]
    public void AnInvalidRepoContractIsReportedWithItsProblems()
    {
        var problems = Problems(Valid, d => File.WriteAllText(Path.Combine(d, "repo", ".nightshift.yml"), "version: 2\ncommands:\n  setup: x\n"));

        Assert.Contains(problems, p => p.StartsWith("repo: .nightshift.yml: version must be 1", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("commands.check is required", StringComparison.Ordinal));
    }

    [Fact]
    public void TheHeldOutDirectoryMustExistAndHoldFiles()
    {
        Assert.Contains(Problems(Valid, d => Directory.Delete(Path.Combine(d, "held_out"), recursive: true)), p => p.Contains("held_out: held_out is not a directory", StringComparison.Ordinal));
        Cleanup();
        Assert.Contains(Problems(Valid, d => File.Delete(Path.Combine(d, "held_out", "spec", "a.spec.js"))), p => p.Contains("holds no files", StringComparison.Ordinal));
    }

    [Fact]
    public void RepoAndHeldOutMayNotContainEachOther()
    {
        var yaml = Replace("held_out: held_out", "held_out: repo/spec");

        var problems = Problems(yaml, d => File.WriteAllText(Path.Combine(d, "repo", "spec.js"), "x"));

        Assert.Contains(problems, p => p.Contains("separate directories", StringComparison.Ordinal));
    }

    [Fact]
    public void TheIssueMayNotLiveInsideTheRepoOrHeldOut()
    {
        var yaml = Replace("issue: issue.md", "issue: repo/issue.md");

        var problems = Problems(yaml, d => File.WriteAllText(Path.Combine(d, "repo", "issue.md"), "x"));

        Assert.Contains(problems, p => p.Contains("issue must not be inside repo or held_out", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("- a\n- b\n")]
    [InlineData("just text")]
    [InlineData("a: [")]
    public void NotAMappingOrNotYamlIsRefused(string yaml)
    {
        var problems = Problems(yaml);

        Assert.Single(problems);
    }

    [Fact]
    public void TwoDocumentsAndRepeatedKeysAreRefused()
    {
        Assert.Contains(Problems("version: 1\n---\nversion: 1\n"), p => p.Contains("exactly one YAML document", StringComparison.Ordinal));
        Cleanup();
        Assert.Contains(Problems("version: 1\nversion: 1\n"), p => p.Contains("not valid YAML", StringComparison.Ordinal));
    }

    [Fact]
    public void AnOversizedFileIsRefusedBeforeItIsParsed()
    {
        var dir = Layout();

        var e = Assert.Throws<EvalCaseException>(() => EvalCase.Parse(Valid + "\n# " + new string('x', EvalCase.MaxBytes), dir));

        Assert.Contains("the limit is", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryProblemIsReportedAtOnce()
    {
        var yaml = """
            version: 2
            id: Bad_Id
            title: x
            issue: ../nope
            repo: missing
            held_out: missing
            held_out_command: x
            timeout: soon
            max_commits: 99
            wat: 1
            """;

        var e = Assert.Throws<EvalCaseException>(() => EvalCase.Parse(yaml, Layout()));

        Assert.True(e.Problems.Count >= 8, string.Join("; ", e.Problems));
        Assert.Contains("problems", e.Message, StringComparison.Ordinal);
    }

    private void Cleanup()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static string FindCases()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "evals", "cases");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = Path.GetDirectoryName(dir);
        }

        throw new InvalidOperationException("evals/cases not found above " + AppContext.BaseDirectory);
    }
}
