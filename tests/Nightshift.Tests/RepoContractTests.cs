using Nightshift.Core;

namespace Nightshift.Tests;

[Trait("Category", "Unit")]
public class RepoContractTests
{
    private const string Minimal = """
        version: 1
        commands:
          setup: npm ci
          check: npm test
        """;

    [Fact]
    public void AMinimalContractIsAccepted()
    {
        var contract = RepoContract.Parse(Minimal);

        Assert.Equal("npm ci", contract.Setup);
        Assert.Equal("npm test", contract.Check);
        Assert.Equal(RepoContract.DefaultMaxCommits, contract.MaxCommits);
        Assert.Empty(contract.ProtectedAdd);
        Assert.Empty(contract.ProtectedAllow);
    }

    [Fact]
    public void AFullContractIsAccepted()
    {
        var contract = RepoContract.Parse("""
            version: 1
            commands:
              setup: npx task setup
              check: "npx task test-short"
              lint: npm run lint
              build: |
                dotnet build
                npm run build
            protected:
              add: [Taskfile.yml, scripts/]
              allow: [.editorconfig]
            max_commits: 5
            """);

        Assert.Equal(4, contract.Commands.Count);
        Assert.Equal("npm run lint", contract.Commands["lint"]);
        Assert.StartsWith("dotnet build", contract.Commands["build"], StringComparison.Ordinal);
        Assert.Equal(["Taskfile.yml", "scripts/"], contract.ProtectedAdd);
        Assert.Equal([".editorconfig"], contract.ProtectedAllow);
        Assert.Equal(5, contract.MaxCommits);
    }

    [Fact]
    public void ThisReposOwnContractIsAccepted()
    {
        var root = Nightshift.Cli.RunLocalCommand.FindNightshiftRoot();
        Assert.NotNull(root);

        var contract = RepoContract.Parse(File.ReadAllText(Path.Combine(root, RepoContract.FileName)));

        Assert.Equal("npx task setup", contract.Setup);
    }

    public static TheoryData<string, string, string> Refused => new()
    {
        { "AContractWithAnUnknownKeyIsRefused", Minimal + "\nextra: 1\n", "unknown key \"extra\"" },
        { "AnUnknownKeyUnderProtectedIsRefused", Minimal + "\nprotected:\n  deny: [a]\n", "protected: unknown key \"deny\"" },
        { "AContractWithoutACheckCommandIsRefused", "version: 1\ncommands:\n  setup: npm ci\n", "commands.check is required" },
        { "AContractWithoutASetupCommandIsRefused", "version: 1\ncommands:\n  check: npm test\n", "commands.setup is required" },
        { "AContractWithoutCommandsIsRefused", "version: 1\n", "commands is required" },
        { "AContractWithVersionTwoIsRefused", Minimal.Replace("version: 1", "version: 2", StringComparison.Ordinal), "version must be 1" },
        { "AContractWithAQuotedVersionIsRefused", Minimal.Replace("version: 1", "version: \"1\"", StringComparison.Ordinal), "version must be 1" },
        { "AContractWithoutAVersionIsRefused", "commands:\n  setup: a\n  check: b\n", "version is required" },
        { "ANumericCommandIsRefused", Minimal.Replace("npm ci", "5", StringComparison.Ordinal), "commands.setup must be a string" },
        { "ABooleanCommandIsRefused", Minimal.Replace("npm test", "true", StringComparison.Ordinal), "commands.check must be a string" },
        { "ANullCommandIsRefused", Minimal.Replace("npm ci", "~", StringComparison.Ordinal), "commands.setup must be a string" },
        { "AListCommandIsRefused", Minimal.Replace("npm ci", "[a, b]", StringComparison.Ordinal), "commands.setup must be a string" },
        { "AMappingCommandIsRefused", Minimal.Replace("npm ci", "{a: b}", StringComparison.Ordinal), "commands.setup must be a string" },
        { "ABlankCommandIsRefused", Minimal.Replace("npm ci", "\"  \"", StringComparison.Ordinal), "commands.setup must not be empty" },
        { "ACommandNameWithASpaceIsRefused", Minimal + "\n  \"my lint\": x\n", "a command name must be" },
        { "ZeroMaxCommitsIsRefused", Minimal + "\nmax_commits: 0\n", "max_commits must be a whole number from 1 to 50" },
        { "MoreThanFiftyMaxCommitsIsRefused", Minimal + "\nmax_commits: 51\n", "max_commits must be a whole number from 1 to 50" },
        { "AQuotedMaxCommitsIsRefused", Minimal + "\nmax_commits: \"5\"\n", "max_commits must be a whole number" },
        { "AFractionalMaxCommitsIsRefused", Minimal + "\nmax_commits: 2.5\n", "max_commits must be a whole number" },
        { "AProtectedListThatIsNotAListIsRefused", Minimal + "\nprotected:\n  add: Taskfile.yml\n", "protected.add must be a list" },
        { "AProtectedEntryThatIsNotAStringIsRefused", Minimal + "\nprotected:\n  add: [true]\n", "protected.add entries must be non-empty strings" },
        { "AnEmptyFileIsRefused", "", "the file is empty" },
        { "ATopLevelListIsRefused", "- a\n- b\n", "the top level must be a mapping" },
        { "TwoYamlDocumentsAreRefused", Minimal + "\n---\n" + Minimal, "exactly one YAML document" },
        { "InvalidYamlIsRefused", "version: [1\n", "not valid YAML" },
        { "ARepeatedKeyIsRefused", Minimal + "\nversion: 1\n", "not valid YAML" },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void ARefusedContractNamesTheProblem(string caseName, string yaml, string expected)
    {
        var e = Assert.Throws<RepoContractException>(() => RepoContract.Parse(yaml));

        Assert.Contains(expected, e.Message, StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(caseName));
    }

    /// <summary>YamlDotNet before 18.1.2 overflowed the stack on this, which no catch can stop: the whole process died (CVE-2026-142212).</summary>
    [Fact]
    public void AKeyThatContainsItselfIsRefusedAndDoesNotCrashTheProcess()
    {
        Assert.Throws<RepoContractException>(() => RepoContract.Parse("? &a [*a]\n: 1\n" + Minimal));
    }

    [Fact]
    public void AContractOverSixtyFourKibIsRefused()
    {
        var yaml = Minimal + "\n# " + new string('x', RepoContract.MaxBytes) + "\n";

        var e = Assert.Throws<RepoContractException>(() => RepoContract.Parse(yaml));

        Assert.Contains("64 KiB", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AContractJustUnderTheLimitIsAccepted()
    {
        var padding = new string('x', RepoContract.MaxBytes - Minimal.Length - 10);

        var contract = RepoContract.Parse(Minimal + "\n# " + padding + "\n");

        Assert.Equal("npm test", contract.Check);
    }

    [Fact]
    public void EveryProblemIsReportedInOneException()
    {
        const string yaml = """
            version: 2
            extra: 1
            commands:
              setup: 5
            max_commits: 0
            protected:
              deny: [a]
            """;

        var e = Assert.Throws<RepoContractException>(() => RepoContract.Parse(yaml));

        Assert.True(e.Problems.Count >= 6, string.Join(" | ", e.Problems));
        foreach (var expected in new[] { "version must be 1", "unknown key \"extra\"", "commands.setup must be a string", "commands.check is required", "max_commits", "protected: unknown key \"deny\"" })
        {
            Assert.Contains(expected, e.Message, StringComparison.Ordinal);
        }
    }

    [GitFact]
    public async Task TheContractIsReadFromTheBaseCommitNotTheWorkingTree()
    {
        using var repo = await TestRepo.CreateAsync();
        repo.Write(".nightshift.yml", Minimal + "\nmax_commits: 7\n");
        var baseSha = await repo.CommitAllAsync("Add the contract");

        // An agent (or the owner) edits the file afterwards: in the working tree, then in a later commit.
        repo.Write(".nightshift.yml", Minimal + "\nmax_commits: 9\n");
        var uncommitted = await RepoContract.ReadFromBaseAsync(repo.Path, baseSha);
        await repo.CommitAllAsync("Raise the limit");
        repo.Write(".nightshift.yml", "this is not a contract");
        var later = await RepoContract.ReadFromBaseAsync(repo.Path, baseSha);

        Assert.Equal(7, uncommitted.MaxCommits);
        Assert.Equal(7, later.MaxCommits);
    }

    [GitFact]
    public async Task ARepoWithoutAContractAtTheBaseCommitIsRefusedEvenIfTheWorkingTreeHasOne()
    {
        using var repo = await TestRepo.CreateAsync();
        repo.Write("README.md", "# hi\n");
        var baseSha = await repo.CommitAllAsync("Initial commit");
        repo.Write(".nightshift.yml", Minimal);

        var e = await Assert.ThrowsAsync<RepoContractException>(() => RepoContract.ReadFromBaseAsync(repo.Path, baseSha));

        Assert.Contains("no .nightshift.yml at the base commit", e.Message, StringComparison.Ordinal);
    }

    [GitFact]
    public async Task AnInvalidContractAtTheBaseCommitIsRefusedWithItsProblems()
    {
        using var repo = await TestRepo.CreateAsync();
        repo.Write(".nightshift.yml", "version: 2\n");
        var baseSha = await repo.CommitAllAsync("Add a bad contract");

        var e = await Assert.ThrowsAsync<RepoContractException>(() => RepoContract.ReadFromBaseAsync(repo.Path, baseSha));

        Assert.Contains("version must be 1", e.Message, StringComparison.Ordinal);
        Assert.Contains("commands is required", e.Message, StringComparison.Ordinal);
    }

    [GitFact]
    public async Task AnOversizeContractAtTheBaseCommitIsRefusedWithoutBeingParsed()
    {
        using var repo = await TestRepo.CreateAsync();
        repo.Write(".nightshift.yml", Minimal + "\n# " + new string('x', RepoContract.MaxBytes) + "\n");
        var baseSha = await repo.CommitAllAsync("Add a big contract");

        var e = await Assert.ThrowsAsync<RepoContractException>(() => RepoContract.ReadFromBaseAsync(repo.Path, baseSha));

        Assert.Contains("64 KiB", e.Message, StringComparison.Ordinal);
    }

    [GitFact]
    public async Task AContractThatIsADirectoryAtTheBaseCommitIsRefused()
    {
        using var repo = await TestRepo.CreateAsync();
        repo.Write(".nightshift.yml/inner.txt", "x");
        var baseSha = await repo.CommitAllAsync("Add a directory");

        var e = await Assert.ThrowsAsync<RepoContractException>(() => RepoContract.ReadFromBaseAsync(repo.Path, baseSha));

        Assert.Contains("not a regular file", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("HEAD")]
    [InlineData("main")]
    [InlineData("abc123")]
    [InlineData("--upload-pack=x")]
    public async Task ABaseThatIsNotAFullCommitIdIsRefusedBeforeGitIsAsked(string notASha)
    {
        var e = await Assert.ThrowsAsync<RepoContractException>(() => RepoContract.ReadFromBaseAsync(".", notASha));

        Assert.Contains("40-character", e.Message, StringComparison.Ordinal);
    }
}
