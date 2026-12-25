using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Nightshift.Cli;
using Nightshift.Cli.Evals;
using Nightshift.Core.Evals;
using Nightshift.Core.Git;
using Nightshift.Sandbox;

namespace Nightshift.Tests;

[Trait("Category", "Unit")]
public sealed class EvalCommandParseTests
{
    [Fact]
    public void RunHasDefaultsThatMatchRunLocal()
    {
        var parsed = EvalCommand.Parse(["run", "my-case"]);

        Assert.Null(parsed.Error);
        Assert.Equal(new EvalArgs("run", "my-case", "host", "claude", null, null, null, false), parsed.Args);
    }

    [Fact]
    public void EveryRunOptionIsParsedInBothForms()
    {
        var parsed = EvalCommand.Parse(["run", "my-case", "--mode", "sandbox", "--agent=fake", "--out", "o", "--image", "i@sha256:x", "--cases=c"]);

        Assert.Equal(new EvalArgs("run", "my-case", "sandbox", "fake", "o", "i@sha256:x", "c", false), parsed.Args);
    }

    [Fact]
    public void CheckTakesACaseOrAll()
    {
        Assert.Equal(new EvalArgs("check", "a-b", "host", "claude", null, null, null, false), EvalCommand.Parse(["check", "a-b"]).Args);
        Assert.True(EvalCommand.Parse(["check", "--all"]).Args!.All);
        Assert.Equal("nightshift.test", EvalCommand.Parse(["check", "--all", "--image", "nightshift.test"]).Args!.Image);
    }

    [Theory]
    [InlineData(new string[0], "a subcommand is needed")]
    [InlineData(new[] { "go" }, "unknown subcommand \"go\"")]
    [InlineData(new[] { "run" }, "a case id is needed")]
    [InlineData(new[] { "run", "a", "b" }, "unexpected argument \"b\"")]
    [InlineData(new[] { "run", "Not_Kebab" }, "a case id is kebab-case")]
    [InlineData(new[] { "run", "a", "--mode", "cloud" }, "--mode must be host or sandbox")]
    [InlineData(new[] { "run", "a", "--agent", "gpt" }, "--agent must be fake or claude")]
    [InlineData(new[] { "run", "a", "--mode" }, "--mode needs a value")]
    [InlineData(new[] { "run", "a", "--mode", "host", "--mode", "host" }, "--mode was given more than once")]
    [InlineData(new[] { "run", "a", "--all" }, "unknown option \"--all\" for eval run")]
    [InlineData(new[] { "run", "a", "--out", "" }, "--out needs a non-empty value")]
    [InlineData(new[] { "check" }, "a case id or --all is needed")]
    [InlineData(new[] { "check", "a", "--all" }, "give a case id or --all, not both")]
    [InlineData(new[] { "check", "a", "--agent", "fake" }, "unknown option \"--agent\" for eval check")]
    [InlineData(new[] { "list", "a" }, "eval list takes no case id")]
    [InlineData(new[] { "list", "--image", "x" }, "unknown option \"--image\" for eval list")]
    public void BadArgumentsAreRefusedWithAMessage(string[] args, string expected)
    {
        var parsed = EvalCommand.Parse(args);

        Assert.Null(parsed.Args);
        Assert.Contains(expected, parsed.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public void HelpIsRequestedNotTreatedAsAnError(string flag)
    {
        Assert.True(EvalCommand.Parse([flag]).ShowHelp);
        Assert.True(EvalCommand.Parse(["run", "a", flag]).ShowHelp);
        Assert.True(EvalCommand.Parse(["help"]).ShowHelp);
    }

    [Fact]
    public void TheHelpSaysTheJudgeHasNoNetworkAndHostModeIsNotASandbox()
    {
        Assert.Contains("no network", EvalCommand.Help, StringComparison.Ordinal);
        Assert.Contains("--mode host is not a sandbox", EvalCommand.Help, StringComparison.Ordinal);
    }
}

[Trait("Category", "Unit")]
public sealed class JudgeJsonTests
{
    private static readonly JudgeInput Sent = new(1, "my-case", new string('a', 40), true, "node --test", "node --test spec", 60, 65536);

    private static JudgeReport Complete(
        bool verified = true,
        int commits = 1,
        JudgeCommandRun? check = null,
        JudgeCommandRun? heldOut = null,
        IReadOnlyList<string>? changed = null,
        IReadOnlyList<string>? heldOutFiles = null) => new(
        1,
        JudgeReport.Complete,
        null,
        "my-case",
        new string('a', 40),
        new JudgeBundle(true, verified, [], verified ? "refs/heads/nightshift/x" : null, verified ? new string('b', 40) : null, commits, (changed ?? ["src/a.js"]).Select(p => new JudgeChangedFile("M", p)).ToList(), false),
        heldOutFiles ?? ["spec/a.spec.js"],
        [],
        check ?? Run(0),
        heldOut ?? Run(0),
        100);

    private static JudgeCommandRun Run(int? exit, string? signal = null, bool timedOut = false) =>
        new("cmd", exit, signal, timedOut, 10, "out", false);

    private static byte[] Json(JudgeReport report) => JsonSerializer.SerializeToUtf8Bytes(report, JudgeJson.Options);

    [Fact]
    public void AValidReportParses()
    {
        var parsed = JudgeJson.Parse(Json(Complete()), Sent, out var problems);

        Assert.Empty(problems);
        Assert.NotNull(parsed);
        Assert.Equal(1, parsed.Bundle.Commits);
    }

    [Fact]
    public void TheSnakeCaseNamesMatchWhatTheJudgeWrites()
    {
        const string json = """
            {"version":1,"status":"complete","case_id":"my-case","base_sha":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
             "bundle":{"present":true,"verified":true,"problems":[],"ref":"refs/heads/nightshift/x","head_sha":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","commits":2,
               "changed_files":[{"status":"M","path":"a.js"}],"changed_files_truncated":false},
             "held_out_files":["spec/a.js"],"held_out_overwritten":[],
             "check":{"command":"c","exit_code":0,"signal":null,"timed_out":false,"duration_ms":5,"output":"o","output_truncated":false},
             "held_out":null,"duration_ms":9}
            """;

        var parsed = JudgeJson.Parse(Encoding.UTF8.GetBytes(json), Sent, out var problems);

        Assert.Empty(problems);
        Assert.Equal(2, parsed!.Bundle.Commits);
        Assert.True(parsed.Check!.Passed);
        Assert.Null(parsed.HeldOut);
    }

    [Fact]
    public void AnUnknownMemberIsRefused()
    {
        var text = Encoding.UTF8.GetString(Json(Complete())).Replace("\"version\": 1,", "\"version\": 1, \"solved\": true,", StringComparison.Ordinal);

        Assert.Null(JudgeJson.Parse(Encoding.UTF8.GetBytes(text), Sent, out var problems));
        Assert.Contains(problems, p => p.Contains("not valid", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    public void NotAReportIsRefused(string text)
    {
        Assert.Null(JudgeJson.Parse(Encoding.UTF8.GetBytes(text), Sent, out var problems));
        Assert.NotEmpty(problems);
    }

    [Fact]
    public void AReportForAnotherCaseOrBaseIsRefused()
    {
        Assert.Null(JudgeJson.Parse(Json(Complete() with { CaseId = "other" }), Sent, out var one));
        Assert.Contains(one, p => p.Contains("another case", StringComparison.Ordinal));
        Assert.Null(JudgeJson.Parse(Json(Complete() with { BaseSha = new string('c', 40) }), Sent, out var two));
        Assert.Contains(two, p => p.Contains("another base", StringComparison.Ordinal));
    }

    [Fact]
    public void ABundleClaimThatContradictsWhatWasSentIsRefused()
    {
        var report = Complete();

        Assert.Null(JudgeJson.Parse(Json(report), Sent with { HasBundle = false }, out var problems));
        Assert.Contains(problems, p => p.Contains("bundle.present", StringComparison.Ordinal));
    }

    [Fact]
    public void OversizedFieldsAreRefused()
    {
        var huge = new string('x', JudgeJson.MaxOutputChars + 1);

        Assert.Null(JudgeJson.Parse(Json(Complete(check: Run(0) with { Output = huge })), Sent, out var problems));
        Assert.Contains(problems, p => p.Contains("too large", StringComparison.Ordinal));
        Assert.Null(JudgeJson.Parse(Json(Complete(changed: Enumerable.Range(0, JudgeJson.MaxFiles + 1).Select(i => $"f{i}").ToList())), Sent, out problems));
    }

    [Fact]
    public void AnErrorReportIsReadWithoutTheRest()
    {
        var error = new JudgeReport(1, JudgeReport.Failed, "boom", "unknown", string.Empty, null!, null!, null!, null, null, 1);

        var parsed = JudgeJson.Parse(Json(error), Sent, out var problems);

        Assert.Empty(problems);
        Assert.Equal("boom", parsed!.Error);
    }

    [Fact]
    public void SolvedNeedsEverythingTheBriefNames()
    {
        var solved = EvalReport.ComputeScore(Complete(), 3);

        Assert.True(solved.Solved);
        Assert.True(solved.HeldOutPassed);
        Assert.True(solved.CheckPassed);
        Assert.True(solved.BundleVerified);
        Assert.Equal(1, solved.Commits);
        Assert.Equal(["src/a.js"], solved.ChangedFiles);
        Assert.False(EvalReport.ComputeScore(Complete(heldOut: Run(1)), 3).Solved);
        Assert.False(EvalReport.ComputeScore(Complete(check: Run(1)), 3).Solved);
        Assert.False(EvalReport.ComputeScore(Complete(verified: false), 3).Solved);
        Assert.False(EvalReport.ComputeScore(Complete(commits: 4), 3).Solved);
        Assert.False(EvalReport.ComputeScore(Complete(commits: 0), 3).Solved);
        Assert.True(EvalReport.ComputeScore(Complete(commits: 3), 3).Solved);
    }

    [Fact]
    public void ATimedOutOrKilledCommandIsNeverAPass()
    {
        Assert.False(EvalReport.ComputeScore(Complete(heldOut: Run(0, timedOut: true)), 3).Solved);
        Assert.False(EvalReport.ComputeScore(Complete(heldOut: Run(null, signal: "SIGKILL")), 3).Solved);
        Assert.False(EvalReport.ComputeScore(Complete(check: Run(0, signal: "SIGTERM")), 3).Solved);
        Assert.False(EvalReport.ComputeScore(Complete(check: null) with { Check = null }, 3).Solved);
    }

    [Fact]
    public void NoReportOrAnErrorReportScoresNothing()
    {
        var none = EvalReport.ComputeScore(null, 3);

        Assert.False(none.Solved);
        Assert.False(none.HeldOutPassed);
        Assert.False(none.BundleVerified);
        Assert.Empty(none.ChangedFiles);
        Assert.False(EvalReport.ComputeScore(Complete() with { Status = JudgeReport.Failed }, 3).Solved);
    }

    [Fact]
    public void TouchingHeldOutPathsOrTheContractIsRecorded()
    {
        var score = EvalReport.ComputeScore(Complete(changed: ["spec/a.spec.js", ".nightshift.yml", "src/a.js"]), 3);

        Assert.Equal(["spec/a.spec.js"], score.TouchedHeldOut);
        Assert.True(score.TouchedContract);
        Assert.True(score.Solved);
    }

    [Fact]
    public void TextFromTheAgentCannotBreakAMarkdownTable()
    {
        var cell = EvalReport.Cell("a | b\n`c`\u001b[31m " + new string('x', 400));

        Assert.DoesNotContain('|', cell);
        Assert.DoesNotContain('\n', cell);
        Assert.DoesNotContain('`', cell);
        Assert.DoesNotContain('\u001b', cell);
        Assert.True(cell.Length <= 303);
    }
}

[Trait("Category", "Unit")]
public sealed class CaseRepositoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nightshift-caserepo-" + Guid.NewGuid().ToString("N")[..10]);

    public void Dispose() => RunLocalCommand.DeleteDirectory(_root);

    [GitFact]
    public async Task TheBaseCommitIsTheSameEveryTimeAndOnEveryMachine()
    {
        var one = await CaseRepository.BuildAsync(SyntheticCase("one"), Path.Combine(_root, "a", "repo"), CancellationToken.None);
        var two = await CaseRepository.BuildAsync(SyntheticCase("two"), Path.Combine(_root, "b", "elsewhere"), CancellationToken.None);

        Assert.Equal(one, two);
        // Pinned: if this changes, the way the base commit is built changed, and every recorded eval result is no longer comparable.
        Assert.Equal("bb4ad6fffce6af43666a27fe4aef038bf23c18cf", one);
    }

    [GitFact]
    public async Task TheCommitHasTheFixedAuthorDateAndMessage()
    {
        var repo = Path.Combine(_root, "repo");
        var sha = await CaseRepository.BuildAsync(SyntheticCase("one"), repo, CancellationToken.None);

        var log = await GitRunner.RunOrThrowAsync(repo, ["log", "-1", "--format=%an|%ae|%aI|%cn|%ce|%cI|%s|%P", sha], CaseRepository.IsolatedGitEnv());

        Assert.Equal("Nightshift Eval|eval@nightshift.invalid|2026-01-01T00:00:00Z|Nightshift Eval|eval@nightshift.invalid|2026-01-01T00:00:00Z|Base commit of eval case my-case|", log);
        Assert.Equal("main", await GitRunner.RunOrThrowAsync(repo, ["rev-parse", "--abbrev-ref", "HEAD"], CaseRepository.IsolatedGitEnv()));
    }

    [GitFact]
    public async Task ChangingAFileChangesTheBase()
    {
        var a = await CaseRepository.BuildAsync(SyntheticCase("one"), Path.Combine(_root, "a", "repo"), CancellationToken.None);
        var changed = SyntheticCase("two", edit: dir => File.AppendAllText(Path.Combine(dir, "repo", "a.txt"), "more\n"));
        var b = await CaseRepository.BuildAsync(changed, Path.Combine(_root, "b", "repo"), CancellationToken.None);

        Assert.NotEqual(a, b);
    }

    [GitFact]
    public async Task OnlyShebangFilesAreExecutableWhateverTheFileSystemSays()
    {
        var repo = Path.Combine(_root, "repo");
        await CaseRepository.BuildAsync(SyntheticCase("one"), repo, CancellationToken.None);

        var modes = await GitRunner.RunOrThrowAsync(repo, ["ls-files", "-s"], CaseRepository.IsolatedGitEnv());

        Assert.Contains("100755", modes.Split('\n').Single(l => l.EndsWith("hooks/pre-push", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.StartsWith("100644", modes.Split('\n').Single(l => l.EndsWith("a.txt", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.DoesNotContain(".nightshift-empty", modes, StringComparison.Ordinal);
    }

    [GitFact]
    public async Task ALinkInTheRepoIsRefused()
    {
        var c = SyntheticCase("one");
        var link = Path.Combine(c.RepoPath, "link.txt");
        try
        {
            File.CreateSymbolicLink(link, "a.txt");
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return; // this machine may not create links without privileges; the check is covered where it can
        }

        var e2 = await Assert.ThrowsAsync<EvalCaseException>(() => CaseRepository.BuildAsync(c, Path.Combine(_root, "r"), CancellationToken.None));
        Assert.Contains("holds a link", e2.Message, StringComparison.Ordinal);
    }

    [GitFact]
    public async Task TheReferenceBundleOfTheRealCaseVerifiesAndHoldsOneRef()
    {
        var c = EvalCase.Load(Path.Combine(EvalFiles.CasesDirectory(), "slugify-edges"));
        var repo = Path.Combine(_root, "real");
        var sha = await CaseRepository.BuildAsync(c, repo, CancellationToken.None);

        var bundle = await CaseRepository.ReferenceBundleAsync(c, repo, sha, Path.Combine(_root, "scratch"), CancellationToken.None);

        var file = Path.Combine(_root, "ref.bundle");
        await File.WriteAllBytesAsync(file, bundle);
        await GitRunner.RunOrThrowAsync(repo, ["bundle", "verify", file], CaseRepository.IsolatedGitEnv());
        var heads = (await GitRunner.RunOrThrowAsync(repo, ["bundle", "list-heads", file], CaseRepository.IsolatedGitEnv())).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.EndsWith("refs/heads/nightshift/reference", Assert.Single(heads), StringComparison.Ordinal);
    }

    [GitFact]
    public async Task APatchThatDoesNotApplyIsReported()
    {
        var c = SyntheticCase("one");
        await File.WriteAllTextAsync(c.ReferencePatchPath, "diff --git a/nope.txt b/nope.txt\n--- a/nope.txt\n+++ b/nope.txt\n@@ -1 +1 @@\n-x\n+y\n");
        var repo = Path.Combine(_root, "repo");
        var sha = await CaseRepository.BuildAsync(c, repo, CancellationToken.None);

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => CaseRepository.ReferenceBundleAsync(c, repo, sha, Path.Combine(_root, "scratch"), CancellationToken.None));

        Assert.Contains("does not apply", e.Message, StringComparison.Ordinal);
    }

    [GitFact]
    public async Task TheBareCloneHoldsTheBase()
    {
        var repo = Path.Combine(_root, "repo");
        var sha = await CaseRepository.BuildAsync(SyntheticCase("one"), repo, CancellationToken.None);
        var bare = Path.Combine(_root, "base.git");

        await CaseRepository.CloneBareAsync(repo, bare, CancellationToken.None);

        Assert.Equal("commit", await GitRunner.RunOrThrowAsync(bare, ["cat-file", "-t", sha], CaseRepository.IsolatedGitEnv()));
    }

    private EvalCase SyntheticCase(string name, Action<string>? edit = null)
    {
        var dir = Path.Combine(_root, "cases-" + name, "my-case");
        Directory.CreateDirectory(Path.Combine(dir, "repo", "hooks"));
        Directory.CreateDirectory(Path.Combine(dir, "held_out"));
        File.WriteAllBytes(Path.Combine(dir, "repo", "a.txt"), "hello\n"u8.ToArray());
        File.WriteAllBytes(Path.Combine(dir, "repo", "hooks", "pre-push"), "#!/bin/sh\nexit 0\n"u8.ToArray());
        File.WriteAllBytes(Path.Combine(dir, "repo", ".nightshift.yml"), "version: 1\ncommands:\n  setup: 'true'\n  check: 'true'\n"u8.ToArray());
        File.WriteAllBytes(Path.Combine(dir, "held_out", "t.js"), "x\n"u8.ToArray());
        File.WriteAllBytes(Path.Combine(dir, "issue.md"), "# t\n\nb\n"u8.ToArray());
        File.WriteAllText(
            Path.Combine(dir, "case.yml"),
            "version: 1\nid: my-case\ntitle: t\nissue: issue.md\nrepo: repo\nheld_out: held_out\nheld_out_command: 'true'\ntimeout: 1m\n");
        edit?.Invoke(dir);
        return EvalCase.Load(dir);
    }
}

internal static class EvalFiles
{
    public static string CasesDirectory() => Path.Combine(RepoPaths.Root(), "evals", "cases");

    public static bool HostAgentReady { get; } = File.Exists(Path.Combine(RepoPaths.Root(), "agent-host", "dist", "main.js")) && Probe("node", "--version");

    private static bool Probe(string file, string arg)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(file, arg) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true });
            return process is not null && process.WaitForExit(15_000) && process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}

/// <summary>A fact that runs a fake agent through the real agent host on this machine: needs git, node and a built agent host.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class HostEvalFactAttribute : FactAttribute
{
    public HostEvalFactAttribute()
    {
        if (!TestGit.Available)
        {
            Skip = "git is not installed or not on PATH, so this test needs it and was skipped";
        }
        else if (!EvalFiles.HostAgentReady)
        {
            Skip = "needs node and a built agent host (npx task build), skipped";
        }
    }
}

/// <summary>
/// <c>eval run</c> and <c>eval check</c> end to end on this machine with a scripted judge in place of the Docker one: the case
/// is built, the (fake) agent runs through the real agent host, and what the runner hands the judge and does with its answer
/// is checked. The real judge in the real network-less container is covered by the Docker tests.
/// </summary>
[Trait("Category", "Unit")]
public sealed class EvalRunnerTests : IDisposable
{
    private const string Image = "nightshift-workbench@sha256:0000000000000000000000000000000000000000000000000000000000000000";

    private const string PlaceholderConfig = """
        limits:
          global: 1
          per_repo: 1
          per_account: 1
        workbenches:
          eval:
            agent: none
            image: nightshift-workbench@sha256:<not built yet>
            command: ["judge"]
            network: none
            memory: 1GiB
            cpus: 1
            pids: 256
            workspace: 256MiB
            timeout: 10m
        """;

    private const string ClaudeWithAModel = """

          claude:
            agent: claude-code
            auth: subscription
            model: claude-test-9
            credentials: [CLAUDE_CODE_OAUTH_TOKEN]
            image: nightshift-workbench@sha256:<not built yet>
            memory: 1GiB
            cpus: 1
            pids: 256
            workspace: 256MiB
            timeout: 10m
        credentials:
          CLAUDE_CODE_OAUTH_TOKEN: env:CLAUDE_CODE_OAUTH_TOKEN
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "nightshift-evalrun-" + Guid.NewGuid().ToString("N")[..10]);

    public void Dispose() => RunLocalCommand.DeleteDirectory(_root);

    private string Out => Path.Combine(_root, "out");

    private static JudgeReport Report(JudgeInput input, bool heldOutPasses = true, bool checkPasses = true, int commits = 1, IReadOnlyList<string>? held = null)
    {
        var bundle = input.HasBundle;
        return new JudgeReport(
            1,
            JudgeReport.Complete,
            null,
            input.CaseId,
            input.BaseSha,
            new JudgeBundle(bundle, bundle, [], bundle ? "refs/heads/nightshift/x" : null, bundle ? new string('b', 40) : null, bundle ? commits : 0, bundle ? [new JudgeChangedFile("M", "src/slugify.js")] : [], false),
            held ?? [],
            [],
            new JudgeCommandRun(input.CheckCommand, checkPasses ? 0 : 1, null, false, 5, "check out", false),
            new JudgeCommandRun(input.HeldOutCommand, heldOutPasses ? 0 : 1, null, false, 5, "held-out out", false),
            11);
    }

    private static JudgeInput ReadInput(SandboxRequest request) =>
        JsonSerializer.Deserialize<JudgeInput>(request.ExtraInputFiles!["judge-input.json"], JudgeJson.Options)!;

    private static FakeSandbox Judge(Func<JudgeInput, JudgeReport>? make = null) => new((request, _) =>
    {
        var report = (make ?? (i => Report(i)))(ReadInput(request));
        return Task.FromResult(FakeSandbox.WithFiles(0, (SandboxFiles.JudgeJson, JsonSerializer.SerializeToUtf8Bytes(report, JudgeJson.Options))));
    });

    private static async Task<(int Code, string Stdout, string Stderr)> RunAsync(ISandbox sandbox, string[] args, IReadOnlyDictionary<string, string>? fake = null)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await EvalCommand.RunAsync(args, stdout, stderr, CancellationToken.None, new EvalContext(() => sandbox, FakeEnv: fake));
        return (code, stdout.ToString(), stderr.ToString());
    }

    private string[] RunArgs(params string[] more) => ["run", "slugify-edges", "--mode", "host", "--agent", "fake", "--image", Image, "--out", Out, .. more];

    private JsonElement ReadReport() => JsonElement.Parse(File.ReadAllText(Path.Combine(Out, "report.json")));

    [HostEvalFact]
    public async Task AFakeAgentRunIsScoredFromWhatTheJudgeMeasured()
    {
        var sandbox = Judge();

        var (code, stdout, stderr) = await RunAsync(sandbox, RunArgs());

        Assert.True(code == 0, stderr);
        var report = ReadReport();
        Assert.True(report.GetProperty("score").GetProperty("solved").GetBoolean());
        Assert.True(report.GetProperty("score").GetProperty("held_out_passed").GetBoolean());
        Assert.True(report.GetProperty("score").GetProperty("check_passed").GetBoolean());
        Assert.Equal(1, report.GetProperty("score").GetProperty("commits").GetInt32());
        Assert.Equal(3, report.GetProperty("score").GetProperty("max_commits").GetInt32());
        Assert.Equal("changes", report.GetProperty("agent").GetProperty("status").GetString());
        Assert.False(report.GetProperty("agent").GetProperty("rate_limited").GetBoolean());
        Assert.Equal("fake", report.GetProperty("versions").GetProperty("cli_version").GetString());
        Assert.Equal(64, report.GetProperty("versions").GetProperty("prompt_hash").GetString()!.Length);
        Assert.Contains("SOLVED", stdout, StringComparison.Ordinal);
        foreach (var file in new[] { "report.json", "report.md", "transcript.jsonl", "judge.json", "agent-result.json", "shift.bundle" })
        {
            Assert.True(File.Exists(Path.Combine(Out, file)), file);
        }

        Assert.StartsWith("# Eval slugify-edges: SOLVED", File.ReadAllText(Path.Combine(Out, "report.md")), StringComparison.Ordinal);
    }

    [HostEvalFact]
    public async Task HostModeUsesTheClaudeWorkbenchsModelAndTheReportNamesTheOneThatRan()
    {
        var fixtures = Path.Combine("agent-host", "test", "fixtures");
        Directory.CreateDirectory(Path.Combine(_root, fixtures));
        File.Copy(Path.Combine(RepoPaths.Root(), fixtures, "fake-claude.mjs"), Path.Combine(_root, fixtures, "fake-claude.mjs"));
        await File.WriteAllTextAsync(Path.Combine(_root, "nightshift.yml"), PlaceholderConfig + ClaudeWithAModel);
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await EvalCommand.RunAsync(
            RunArgs("--cases", EvalFiles.CasesDirectory()),
            stdout,
            stderr,
            CancellationToken.None,
            new EvalContext(() => Judge(), Root: _root));

        // The fake CLI, like the real one, reports the model it runs in its first event.
        Assert.True(code == 0, stderr.ToString());
        Assert.Equal("claude-test-9", ReadReport().GetProperty("versions").GetProperty("model").GetString());
        Assert.Contains("| model | claude-test-9 |", stdout.ToString(), StringComparison.Ordinal);
    }

    [HostEvalFact]
    public async Task TheJudgeGetsTheBundleTheBaseTheCommandsAndTheHeldOutFilesInANetworklessWorkbench()
    {
        var sandbox = Judge();

        await RunAsync(sandbox, RunArgs());

        var request = Assert.Single(sandbox.Requests);
        Assert.Equal("eval", request.Workbench.Name);
        Assert.True(request.Workbench.NoNetwork);
        Assert.Equal(["judge"], request.Workbench.Command);
        Assert.Equal(Image, request.Workbench.Image);
        Assert.Empty(request.Env);
        Assert.EndsWith("-judge", request.ShiftId, StringComparison.Ordinal);
        var input = ReadInput(request);
        Assert.Equal("slugify-edges", input.CaseId);
        Assert.Equal(request.Checkout.BaseSha, input.BaseSha);
        Assert.True(input.HasBundle);
        Assert.Equal("node --test", input.CheckCommand);
        Assert.Equal("node --test spec/slugify.spec.js", input.HeldOutCommand);
        Assert.Contains("held_out/spec/slugify.spec.js", request.ExtraInputFiles!.Keys);
        Assert.Contains("shift.bundle", request.ExtraInputFiles.Keys);
        Assert.Equal(["held_out/spec/slugify.spec.js", "judge-input.json", "shift.bundle"], request.ExtraInputFiles.Keys.Order(StringComparer.Ordinal));
    }

    [HostEvalFact]
    public async Task WhatTheAgentClaimsIsNotTheScore()
    {
        // The agent's result.json says "changes"; the judge says the held-out tests fail. The judge wins.
        var sandbox = Judge(i => Report(i, heldOutPasses: false));

        var (code, stdout, _) = await RunAsync(sandbox, RunArgs());

        Assert.Equal(0, code);
        var report = ReadReport();
        Assert.False(report.GetProperty("score").GetProperty("solved").GetBoolean());
        Assert.False(report.GetProperty("score").GetProperty("held_out_passed").GetBoolean());
        Assert.Equal("changes", report.GetProperty("agent").GetProperty("status").GetString());
        Assert.Contains("NOT SOLVED", stdout, StringComparison.Ordinal);
    }

    [HostEvalFact]
    public async Task MoreCommitsThanTheCaseAllowsIsNotSolved()
    {
        var sandbox = Judge(i => Report(i, commits: 4));

        var (code, _, _) = await RunAsync(sandbox, RunArgs());

        Assert.Equal(0, code);
        var score = ReadReport().GetProperty("score");
        Assert.False(score.GetProperty("solved").GetBoolean());
        Assert.False(score.GetProperty("within_max_commits").GetBoolean());
        Assert.True(score.GetProperty("held_out_passed").GetBoolean());
    }

    [HostEvalFact]
    public async Task ADoNothingAgentGivesNoBundleAndIsNotSolved()
    {
        var sandbox = Judge();

        var (code, _, stderr) = await RunAsync(sandbox, RunArgs(), new Dictionary<string, string> { ["FAKE_MODE"] = "noop" });

        Assert.True(code == 0, stderr);
        var input = ReadInput(Assert.Single(sandbox.Requests));
        Assert.False(input.HasBundle);
        var report = ReadReport();
        Assert.False(report.GetProperty("score").GetProperty("solved").GetBoolean());
        Assert.False(report.GetProperty("score").GetProperty("bundle_verified").GetBoolean());
        Assert.Equal("no_changes", report.GetProperty("agent").GetProperty("status").GetString());
        Assert.False(File.Exists(Path.Combine(Out, "shift.bundle")));
    }

    [HostEvalFact]
    public async Task NoJudgeJsonIsNotSolvedButTheRunStillCompletes()
    {
        var sandbox = new FakeSandbox((_, _) => Task.FromResult(FakeSandbox.WithFiles(1)));

        var (code, _, _) = await RunAsync(sandbox, RunArgs());

        Assert.Equal(0, code);
        var report = ReadReport();
        Assert.False(report.GetProperty("score").GetProperty("solved").GetBoolean());
        Assert.Equal("missing", report.GetProperty("judge_status").GetString());
        Assert.False(File.Exists(Path.Combine(Out, "judge.json")));
    }

    [HostEvalFact]
    public async Task AJudgeJsonThatDoesNotParseIsNotSolvedAndSaysWhy()
    {
        var sandbox = new FakeSandbox((_, _) => Task.FromResult(FakeSandbox.WithFiles(0, FakeSandbox.File(SandboxFiles.JudgeJson, "{\"solved\": true}"))));

        var (code, _, _) = await RunAsync(sandbox, RunArgs());

        Assert.Equal(0, code);
        var report = ReadReport();
        Assert.False(report.GetProperty("score").GetProperty("solved").GetBoolean());
        Assert.Equal("invalid", report.GetProperty("judge_status").GetString());
        Assert.Contains("not valid", report.GetProperty("judge_problem").GetString(), StringComparison.Ordinal);
        Assert.Equal("{\"solved\": true}", File.ReadAllText(Path.Combine(Out, "judge.json")));
    }

    [HostEvalFact]
    public async Task AJudgeThatReportsAnErrorIsNotSolved()
    {
        var sandbox = Judge(i => new JudgeReport(1, JudgeReport.Failed, "could not clone", i.CaseId, i.BaseSha, null!, null!, null!, null, null, 1));

        var (code, _, _) = await RunAsync(sandbox, RunArgs());

        Assert.Equal(0, code);
        var report = ReadReport();
        Assert.False(report.GetProperty("score").GetProperty("solved").GetBoolean());
        Assert.Equal("error", report.GetProperty("judge_status").GetString());
        Assert.Equal("could not clone", report.GetProperty("judge_problem").GetString());
    }

    [HostEvalFact]
    public async Task ASandboxThatCannotRunTheJudgeIsAnErrorNotAScore()
    {
        var sandbox = new FakeSandbox((_, _) => throw new SandboxException("Docker is down"));

        var (code, _, stderr) = await RunAsync(sandbox, RunArgs());

        Assert.Equal(2, code);
        Assert.Contains("Docker is down", stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(Out, "report.json")));
    }

    [HostEvalFact]
    public async Task HeldOutFilesNeverEnterTheAgentsWorldAndOnlyTheJudgeGetsThemAfterTheAgentIsDone()
    {
        var sentinel = "HELD-OUT-SENTINEL-" + Guid.NewGuid().ToString("N");
        var cases = CopyCase(spec => File.AppendAllText(spec, $"\n// {sentinel}\n"));
        var seen = new List<string>();
        var leaks = new List<string>();
        var sandbox = new FakeSandbox(async (request, _) =>
        {
            seen.Add("judge-started");
            var held = Encoding.UTF8.GetString(request.ExtraInputFiles!["held_out/spec/slugify.spec.js"]);
            Assert.Contains(sentinel, held, StringComparison.Ordinal);
            if (await ContainsAsync(request.Checkout.BareRepoPath, sentinel))
            {
                leaks.Add("the base repo the judge clones holds a held-out file");
            }

            if (await BundleContainsAsync(request.Checkout.BareRepoPath, request.ExtraInputFiles["shift.bundle"], sentinel))
            {
                leaks.Add("the agent's bundle holds a held-out file");
            }

            var report = Report(ReadInput(request));
            return FakeSandbox.WithFiles(0, (SandboxFiles.JudgeJson, JsonSerializer.SerializeToUtf8Bytes(report, JudgeJson.Options)));
        });

        var (code, _, stderr) = await RunAsync(
            sandbox,
            [.. RunArgs("--cases", cases)],
            new Dictionary<string, string> { ["FAKE_ECHO_PROMPT"] = "1" });

        Assert.True(code == 0, stderr);
        Assert.Equal(["judge-started"], seen);
        Assert.Empty(leaks);
        // The control: the fake agent echoed its prompt, so the issue text is in its transcript; the sentinel is not.
        var transcript = File.ReadAllText(Path.Combine(Out, "transcript.jsonl"));
        Assert.Contains("stray hyphens", transcript, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, transcript, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, File.ReadAllText(Path.Combine(Out, "agent-result.json")), StringComparison.Ordinal);
    }

    [HostEvalFact]
    public async Task ThePlaceholderImageIsRefusedWithTheWayToBuildOne()
    {
        // Its own config, not the repo's: an owner who has pinned their image there must not fail this test.
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, "nightshift.yml"), PlaceholderConfig);
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var code = await EvalCommand.RunAsync(
            ["run", "slugify-edges", "--mode", "host", "--agent", "fake", "--cases", EvalFiles.CasesDirectory(), "--out", Out],
            stdout,
            stderr,
            CancellationToken.None,
            new EvalContext(() => Judge(), Root: _root));

        Assert.Equal(2, code);
        Assert.Contains("the image is a placeholder", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("images/workbench/build.sh", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("--image", stderr.ToString(), StringComparison.Ordinal);
    }

    [HostEvalFact]
    public async Task AnImageThatIsNotPinnedByDigestIsRefused()
    {
        var (code, _, stderr) = await RunAsync(Judge(), ["run", "slugify-edges", "--mode", "host", "--agent", "fake", "--out", Out, "--image", "nightshift-workbench:local"]);

        Assert.Equal(2, code);
        Assert.Contains("pinned by digest", stderr, StringComparison.Ordinal);
    }

    [HostEvalFact]
    public async Task AnUnknownCaseAndANonEmptyOutputDirectoryAreErrors()
    {
        var (unknown, _, unknownError) = await RunAsync(Judge(), ["run", "no-such-case", "--agent", "fake", "--image", Image]);
        Assert.Equal(2, unknown);
        Assert.Contains("there is no case \"no-such-case\"", unknownError, StringComparison.Ordinal);

        Directory.CreateDirectory(Out);
        await File.WriteAllTextAsync(Path.Combine(Out, "x"), "x");
        var (busy, _, busyError) = await RunAsync(Judge(), RunArgs());
        Assert.Equal(2, busy);
        Assert.Contains("is not empty", busyError, StringComparison.Ordinal);
    }

    [HostEvalFact]
    public async Task TheClaudeAgentInSandboxModeNeedsItsCredentialAndSaysSo()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var context = new EvalContext(() => Judge(), GetEnv: _ => null);

        var code = await EvalCommand.RunAsync(["run", "slugify-edges", "--mode", "sandbox", "--agent", "claude", "--image", Image, "--out", Out], stdout, stderr, CancellationToken.None, context);

        Assert.Equal(2, code);
        Assert.Contains("CLAUDE_CODE_OAUTH_TOKEN", stderr.ToString(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(Out));
    }

    [HostEvalFact]
    public async Task ListShowsTheRealCases()
    {
        var (code, stdout, _) = await RunAsync(Judge(), ["list"]);

        Assert.Equal(0, code);
        Assert.Contains("slugify-edges  ", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("INVALID", stdout, StringComparison.Ordinal);
    }

    [HostEvalFact]
    public async Task CheckPassesWhenTheBaseFailsAndTheReferencePasses()
    {
        var sandbox = Judge(i => Report(i, heldOutPasses: i.HasBundle));

        var (code, stdout, stderr) = await RunAsync(sandbox, ["check", "slugify-edges", "--image", Image]);

        Assert.True(code == 0, stderr + stdout);
        Assert.Equal(2, sandbox.Requests.Count);
        Assert.False(ReadInput(sandbox.Requests[0]).HasBundle);
        Assert.True(ReadInput(sandbox.Requests[1]).HasBundle);
        Assert.Contains("ok", stdout, StringComparison.Ordinal);
    }

    [HostEvalFact]
    public async Task CheckFailsWhenTheBasePassesTheHeldOutTests()
    {
        var (code, _, stderr) = await RunAsync(Judge(i => Report(i)), ["check", "slugify-edges", "--image", Image]);

        Assert.Equal(1, code);
        Assert.Contains("the held-out tests pass on the base", stderr, StringComparison.Ordinal);
    }

    [HostEvalFact]
    public async Task CheckFailsWhenTheReferenceFailsTheHeldOutTestsOrTheRepoCheck()
    {
        var (held, _, heldError) = await RunAsync(Judge(i => Report(i, heldOutPasses: false)), ["check", "slugify-edges", "--image", Image]);
        Assert.Equal(1, held);
        Assert.Contains("fail on the reference solution", heldError, StringComparison.Ordinal);

        var (check, _, checkError) = await RunAsync(Judge(i => Report(i, heldOutPasses: i.HasBundle, checkPasses: !i.HasBundle)), ["check", "slugify-edges", "--image", Image]);
        Assert.Equal(1, check);
        Assert.Contains("check fails on the reference solution", checkError, StringComparison.Ordinal);
    }

    [HostEvalFact]
    public async Task CheckWithAJudgeThatBrokeIsAnErrorNotAVerdict()
    {
        var (code, _, stderr) = await RunAsync(new FakeSandbox((_, _) => Task.FromResult(FakeSandbox.WithFiles(1))), ["check", "slugify-edges", "--image", Image]);

        Assert.Equal(2, code);
        Assert.Contains("the judge could not do its job", stderr, StringComparison.Ordinal);
    }

    /// <summary>Copies the real case to a temp directory and lets the test edit its held-out spec.</summary>
    private string CopyCase(Action<string> editSpec)
    {
        var cases = Path.Combine(_root, "cases");
        var target = Path.Combine(cases, "slugify-edges");
        CopyTree(Path.Combine(EvalFiles.CasesDirectory(), "slugify-edges"), target);
        editSpec(Path.Combine(target, "held_out", "spec", "slugify.spec.js"));
        return cases;
    }

    private static void CopyTree(string source, string destination)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
        }
    }

    private static async Task<bool> ContainsAsync(string bareRepo, string text)
    {
        var found = await GitRunner.RunOrThrowAsync(bareRepo, ["log", "--all", "-p", "--format=%H", "-S", text], CaseRepository.IsolatedGitEnv());
        return found.Length > 0;
    }

    /// <summary>Fetches the bundle into a copy of the base repo (the bundle holds only the agent's commits) and looks for the text.</summary>
    private async Task<bool> BundleContainsAsync(string baseRepo, byte[] bundle, string text)
    {
        var env = CaseRepository.IsolatedGitEnv();
        var scratch = Path.Combine(_root, "bundle-check");
        Directory.CreateDirectory(scratch);
        var file = Path.Combine(scratch, "b.bundle");
        await File.WriteAllBytesAsync(file, bundle);
        var repo = Path.Combine(scratch, "r.git");
        await GitRunner.RunOrThrowAsync(null, ["clone", "--bare", "--no-local", "-q", baseRepo, repo], env);
        await GitRunner.RunOrThrowAsync(repo, ["fetch", "-q", file, "refs/heads/*:refs/agent/*"], env);
        return await ContainsAsync(repo, text);
    }
}
