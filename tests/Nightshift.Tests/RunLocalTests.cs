using Nightshift.Cli;
using Nightshift.Core;

namespace Nightshift.Tests;

[Trait("Category", "Unit")]
public class RunLocalOptionsTests
{
    [Fact]
    public void TheRequiredOptionsAreParsedWithDefaults()
    {
        var parsed = RunLocalOptions.Parse(["--repo", "r", "--issue", "i.md"]);

        Assert.Null(parsed.Error);
        Assert.Equal(new RunLocalOptions("r", "i.md", 0, null, null), parsed.Options);
    }

    [Fact]
    public void EveryOptionIsParsed()
    {
        var parsed = RunLocalOptions.Parse(["--repo", "r", "--issue", "i.md", "--number", "42", "--base", "main", "--out", "o"]);

        Assert.Equal(new RunLocalOptions("r", "i.md", 42, "main", "o"), parsed.Options);
    }

    [Fact]
    public void TheEqualsFormIsAccepted()
    {
        var parsed = RunLocalOptions.Parse(["--repo=C:\\a b\\r", "--issue=i.md", "--number=3"]);

        Assert.Equal(new RunLocalOptions("C:\\a b\\r", "i.md", 3, null, null), parsed.Options);
    }

    [Theory]
    [InlineData(new[] { "--issue", "i.md" }, "--repo is required")]
    [InlineData(new[] { "--repo", "r" }, "--issue is required")]
    [InlineData(new string[0], "--repo is required")]
    [InlineData(new[] { "--repo", "r", "--issue", "i.md", "--nope", "x" }, "unknown option \"--nope\"")]
    [InlineData(new[] { "--repo", "r", "--issue", "i.md", "stray" }, "unexpected argument \"stray\"")]
    [InlineData(new[] { "--repo", "r", "--issue" }, "--issue needs a value")]
    [InlineData(new[] { "--repo", "r", "--repo", "s", "--issue", "i.md" }, "--repo was given more than once")]
    [InlineData(new[] { "--repo", "", "--issue", "i.md" }, "--repo needs a non-empty value")]
    [InlineData(new[] { "--repo", "r", "--issue", "i.md", "--number", "-1" }, "--number must be a whole number")]
    [InlineData(new[] { "--repo", "r", "--issue", "i.md", "--number", "abc" }, "--number must be a whole number")]
    [InlineData(new[] { "--repo", "r", "--issue", "i.md", "--base", "--upload-pack=x" }, "--base must be a branch")]
    public void BadArgumentsAreRefusedWithAMessage(string[] args, string expected)
    {
        var parsed = RunLocalOptions.Parse(args);

        Assert.Null(parsed.Options);
        Assert.Contains(expected, parsed.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public void HelpIsRequestedNotTreatedAsAnError(string flag)
    {
        var parsed = RunLocalOptions.Parse(["--repo", "r", flag]);

        Assert.True(parsed.ShowHelp);
        Assert.Null(parsed.Error);
    }

    [Fact]
    public void TheHelpTextCarriesTheHostModeWarning()
    {
        Assert.Contains("host mode is not a sandbox", RunLocalOptions.Help, StringComparison.Ordinal);
    }
}

[Trait("Category", "Unit")]
public class RunLocalCommandTests
{
    [Theory]
    [InlineData("changes", 0)]
    [InlineData("no_changes", 0)]
    [InlineData("failed", 1)]
    [InlineData("something-new", 1)]
    public void TheExitCodeFollowsTheShiftStatus(string status, int expected)
    {
        Assert.Equal(expected, RunLocalCommand.ExitCodeFor(status));
    }

    [Theory]
    [InlineData("main", true)]
    [InlineData("release/1.0", true)]
    [InlineData("v1.2.3", true)]
    [InlineData("HEAD~1", false)]
    [InlineData("a..b", false)]
    [InlineData("a/", false)]
    [InlineData("a.lock", false)]
    [InlineData("x/.hidden", false)]
    [InlineData("a b", false)]
    public void OnlyAPlainRefNameIsPassedToTheAgentHostAsTheBaseRef(string name, bool expected)
    {
        Assert.Equal(expected, RunLocalCommand.IsPlainRef(name));
    }

    [Fact]
    public async Task TheDoctorStubPointsAtTheTaskfile()
    {
        var stdout = new StringWriter();

        var code = await Cli.Cli.RunAsync(["doctor"], stdout, new StringWriter(), CancellationToken.None);

        Assert.Equal(0, code);
        Assert.Contains("use npx task doctor", stdout.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("frobnicate")]
    public async Task AnUnknownOrMissingCommandIsAUsageError(string command)
    {
        var args = command.Length == 0 ? [] : new[] { command };
        var stderr = new StringWriter();

        var code = await Cli.Cli.RunAsync(args, new StringWriter(), stderr, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.Contains("usage: nightshift", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunLocalWithBadOptionsIsAUsageError()
    {
        var stderr = new StringWriter();

        var code = await Cli.Cli.RunAsync(["run-local", "--repo", "r"], new StringWriter(), stderr, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.Contains("--issue is required", stderr.ToString(), StringComparison.Ordinal);
    }

    [GitFact]
    public async Task RunLocalRefusesADirectoryThatIsNotAGitWorkTree()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nightshift-test-notgit-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var stderr = new StringWriter();

            var code = await RunLocalCommand.ExecuteAsync(new RunLocalOptions(dir, "issue.md", 0, null, null), new StringWriter(), stderr, CancellationToken.None);

            Assert.Equal(2, code);
            Assert.Contains("is not a git work tree", stderr.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            RunLocalCommand.DeleteDirectory(dir);
        }
    }

    [GitFact]
    public async Task RunLocalRefusesAMissingIssueFile()
    {
        using var repo = await TestRepo.CreateAsync();
        repo.Write("README.md", "x");
        await repo.CommitAllAsync("Initial commit");
        var stderr = new StringWriter();

        var code = await RunLocalCommand.ExecuteAsync(new RunLocalOptions(repo.Path, Path.Combine(repo.Path, "nope.md"), 0, null, null), new StringWriter(), stderr, CancellationToken.None);

        Assert.Equal(2, code);
        Assert.Contains("does not exist", stderr.ToString(), StringComparison.Ordinal);
    }

    [GitFact]
    public async Task RunLocalRefusesARepoWithoutAContractAtTheBaseCommitAndStartsNothing()
    {
        using var repo = await TestRepo.CreateAsync();
        repo.Write("README.md", "x");
        await repo.CommitAllAsync("Initial commit");
        repo.Write("issue.md", "# A title\n\nA body\n");
        var stderr = new StringWriter();

        var code = await RunLocalCommand.ExecuteAsync(new RunLocalOptions(repo.Path, Path.Combine(repo.Path, "issue.md"), 0, null, null), new StringWriter(), stderr, CancellationToken.None);

        var text = stderr.ToString();
        Assert.Equal(2, code);
        Assert.Contains("no .nightshift.yml at the base commit", text, StringComparison.Ordinal);
        Assert.DoesNotContain("host mode is not a sandbox", text, StringComparison.Ordinal);
    }
}

[Trait("Category", "Unit")]
public class IssueFileTests
{
    [Fact]
    public void TheFirstLineIsTheTitleAndTheRestIsTheBody()
    {
        Assert.True(IssueFile.TryParse("# Fix the crash\n\nIt crashes on start.\n\n- step 1\n", out var issue, out var error));

        Assert.Null(error);
        Assert.Equal("Fix the crash", issue!.Title);
        Assert.Equal("It crashes on start.\n\n- step 1", issue.Body);
    }

    [Fact]
    public void WindowsLineEndingsAndAByteOrderMarkAreAccepted()
    {
        Assert.True(IssueFile.TryParse("\uFEFF# Title\r\n\r\nLine one\r\nLine two\r\n", out var issue, out _));

        Assert.Equal("Title", issue!.Title);
        Assert.Equal("Line one\nLine two", issue.Body);
    }

    [Fact]
    public void ATitleAloneIsAnIssueWithAnEmptyBody()
    {
        Assert.True(IssueFile.TryParse("# Only a title", out var issue, out _));

        Assert.Equal(string.Empty, issue!.Body);
    }

    [Fact]
    public void TheIndentationOfTheFirstBodyLineIsKept()
    {
        Assert.True(IssueFile.TryParse("# T\n\n    code();\nmore\n", out var issue, out _));

        Assert.Equal("    code();\nmore", issue!.Body);
    }

    [Theory]
    [InlineData("No heading here\nbody", "must be a title")]
    [InlineData("#NoSpace\nbody", "must be a title")]
    [InlineData("## Second level\nbody", "must be a title")]
    [InlineData("#\nbody", "must be a title")]
    [InlineData("#   \nbody", "title is empty")]
    [InlineData("", "must be a title")]
    public void AnIssueWithoutAProperTitleLineIsRefused(string text, string expected)
    {
        Assert.False(IssueFile.TryParse(text, out var issue, out var error));

        Assert.Null(issue);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public void ATitleOrBodyOverTheLimitIsRefused()
    {
        Assert.False(IssueFile.TryParse("# " + new string('x', IssueFile.MaxTitleLength + 1), out _, out var titleError));
        Assert.False(IssueFile.TryParse("# T\n\n" + new string('x', IssueFile.MaxBodyLength + 1), out _, out var bodyError));

        Assert.Contains("title is longer", titleError, StringComparison.Ordinal);
        Assert.Contains("body is longer", bodyError, StringComparison.Ordinal);
    }
}

[Trait("Category", "Unit")]
public class ShiftIdTests
{
    [Fact]
    public void ALocalShiftIdHasTheDocumentedShape()
    {
        var id = ShiftId.CreateLocal(new DateTimeOffset(2026, 12, 4, 15, 30, 5, TimeSpan.Zero));

        Assert.Matches("^local-20261204-153005-[0-9a-f]{6}$", id);
        Assert.True(ShiftId.IsValid(id));
    }

    [Fact]
    public void TheTimestampIsInUtcWhateverTheOffset()
    {
        var id = ShiftId.CreateLocal(new DateTimeOffset(2026, 12, 4, 20, 0, 0, TimeSpan.FromHours(5)));

        Assert.StartsWith("local-20261204-150000-", id, StringComparison.Ordinal);
    }

    [Fact]
    public void IdsCreatedAtTheSameInstantDiffer()
    {
        var now = DateTimeOffset.UtcNow;

        var ids = Enumerable.Range(0, 50).Select(_ => ShiftId.CreateLocal(now)).ToHashSet();

        Assert.True(ids.Count > 45);
    }

    [Theory]
    [InlineData("local-1", true)]
    [InlineData("a-b-9", true)]
    [InlineData("Local-1", false)]
    [InlineData("a/b", false)]
    [InlineData("a_b", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyLowercaseLettersDigitsAndDashesAreValid(string? id, bool expected)
    {
        Assert.Equal(expected, ShiftId.IsValid(id));
    }

    [Fact]
    public void AnIdOver64CharactersIsInvalid()
    {
        Assert.False(ShiftId.IsValid(new string('a', 65)));
        Assert.True(ShiftId.IsValid(new string('a', 64)));
    }
}

[Trait("Category", "Unit")]
public class ShiftJsonTests
{
    [Fact]
    public void TheInputIsWrittenWithSnakeCaseNames()
    {
        var input = new ShiftInput(
            "local-1",
            "repo",
            "main",
            new string('a', 40),
            new IssueInput(7, "Title", "Body"),
            new Dictionary<string, string> { ["setup"] = "npm ci", ["check"] = "npm test" },
            "claude-code",
            AuthModes.HostLogin,
            3);

        var json = ShiftJson.Serialize(input);

        foreach (var key in new[] { "\"shift_id\"", "\"repo\"", "\"base_ref\"", "\"base_sha\"", "\"issue\"", "\"number\"", "\"title\"", "\"body\"", "\"commands\"", "\"adapter\"", "\"auth\"", "\"max_rehearsals\"" })
        {
            Assert.Contains(key, json, StringComparison.Ordinal);
        }

        Assert.Contains("\"auth\": \"host-login\"", json, StringComparison.Ordinal);
        Assert.Equal(input.Issue, ShiftJson.Deserialize<ShiftInput>(json)!.Issue);
    }

    [Fact]
    public void AResultWrittenByTheAgentHostIsRead()
    {
        const string json = """
            {
              "shift_id": "local-1",
              "status": "changes",
              "base_sha": "aaaa",
              "head_sha": "bbbb",
              "commits": 2,
              "summary": "Did it",
              "rehearsals": [{"attempt": 1, "ok": false}, {"attempt": 2, "ok": true}],
              "rate_limited": false,
              "adapter": "claude-code",
              "auth": "host-login"
            }
            """;

        var result = ShiftJson.Deserialize<ShiftResult>(json)!;

        Assert.Equal(ShiftStatus.Changes, result.Status);
        Assert.Equal(2, result.Commits);
        Assert.Equal([new RehearsalAttempt(1, false), new RehearsalAttempt(2, true)], result.Rehearsals);
        Assert.Null(result.Reason);
        Assert.False(result.TranscriptTruncated);
    }
}
