using System.Text;
using System.Text.Json;
using Nightshift.Cli;
using Nightshift.Cli.Evals;
using Nightshift.Core.Config;
using Nightshift.Core.Git;
using Nightshift.Dispatch.Tests.Sandbox;
using Nightshift.Sandbox;

namespace Nightshift.Dispatch.Tests.Evals;

/// <summary>Wraps a sandbox and records every request, and when each run started and ended.</summary>
internal sealed class SpySandbox(ISandbox inner) : ISandbox
{
    private readonly List<string> _events = [];
    private readonly List<SandboxRequest> _requests = [];

    public SandboxKind Kind => inner.Kind;

    public IReadOnlyList<SandboxRequest> Requests => [.. _requests];

    /// <summary>"start:&lt;shift&gt;" and "end:&lt;shift&gt;" in the order they happened.</summary>
    public IReadOnlyList<string> Events => [.. _events];

    /// <summary>Called with each request just before it runs, while its bare repo still exists.</summary>
    public Func<SandboxRequest, Task>? OnStart { get; set; }

    public async Task<SandboxOutcome> RunAsync(SandboxRequest request, CancellationToken cancellationToken)
    {
        lock (_events)
        {
            _requests.Add(request);
            _events.Add("start:" + request.ShiftId);
        }

        if (OnStart is not null)
        {
            await OnStart(request);
        }

        try
        {
            return await inner.RunAsync(request, cancellationToken);
        }
        finally
        {
            lock (_events)
            {
                _events.Add("end:" + request.ShiftId);
            }
        }
    }

    public Task CancelAsync(string shiftId, CancellationToken cancellationToken = default) => inner.CancelAsync(shiftId, cancellationToken);
}

internal static class EvalDockerSupport
{
    public static string CasesDirectory() => Path.Combine(SandboxTestSupport.RepoRoot(), "evals", "cases");

    public static async Task<(int Code, string Stdout, string Stderr)> RunAsync(ISandbox sandbox, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? fake = null)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await EvalCommand.RunAsync(args, stdout, stderr, CancellationToken.None, new EvalContext(() => sandbox, FakeEnv: fake));
        return (code, stdout.ToString(), stderr.ToString());
    }

    public static JsonElement ReadJson(string path) => JsonDocument.Parse(File.ReadAllText(path)).RootElement;

    public static string NewDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid().ToString("N")[..10]}");
        Directory.CreateDirectory(path);
        return path;
    }

    public static void CopyTree(string source, string destination)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
        }
    }

    public static async Task<bool> RepoContainsAsync(string repo, string text) =>
        (await TestGit.RunAsync(repo, "log", "--all", "-p", "--format=%H", "-S", text)).Length > 0;
}

/// <summary>
/// The whole eval, for real: the case is built, the agent runs in the real workbench image (a fake CLI in place of the model, delivered
/// as input files, so the image is the unmodified one), and the judge runs in the real network-less workbench. Nothing contacts a model
/// or GitHub.
/// </summary>
[Trait("Category", "Docker")]
[Collection(DockerSandboxGroup.Name)]
public sealed class EvalDockerTests(DockerTestHost host, WorkbenchImageFixture images) : IClassFixture<DockerTestHost>, IClassFixture<WorkbenchImageFixture>, IDisposable
{
    private readonly string _work = EvalDockerSupport.NewDirectory("nightshift-evaldocker");

    public void Dispose()
    {
        RunLocalCommand.DeleteDirectory(_work);
        GC.SuppressFinalize(this);
    }

    private string Out => Path.Combine(_work, "out");

    private async Task<(int Code, string Stdout, string Stderr, SpySandbox Spy)> RunSandboxEvalAsync(
        IReadOnlyDictionary<string, string>? fake = null,
        string? cases = null,
        Func<SandboxRequest, Task>? onStart = null)
    {
        host.TrackNetwork("nightshift-wb-claude");
        using var sandbox = host.CreateSandbox();
        var spy = new SpySandbox(sandbox) { OnStart = onStart };
        List<string> args = ["run", "slugify-edges", "--mode", "sandbox", "--agent", "fake", "--image", images.RealImage, "--out", Out];
        if (cases is not null)
        {
            args.AddRange(["--cases", cases]);
        }

        var (code, stdout, stderr) = await EvalDockerSupport.RunAsync(spy, args, fake);
        foreach (var request in spy.Requests)
        {
            await host.AssertCleanAsync(request.ShiftId);
        }

        return (code, stdout, stderr, spy);
    }

    [DockerWorkbenchFact]
    public async Task EvalCheckOnTheRealCaseRunsInTheNetworklessWorkbench()
    {
        using var sandbox = host.CreateSandbox();
        var spy = new SpySandbox(sandbox);

        var (code, stdout, stderr) = await EvalDockerSupport.RunAsync(spy, ["check", "slugify-edges", "--image", images.RealImage]);

        Assert.True(code == 0, stdout + stderr);
        Assert.Contains("ok", stdout, StringComparison.Ordinal);
        Assert.Equal(2, spy.Requests.Count);
        Assert.All(spy.Requests, r =>
        {
            Assert.Equal("eval", r.Workbench.Name);
            Assert.True(r.Workbench.NoNetwork);
            Assert.Equal(WorkbenchProfile.AgentNone, r.Workbench.Agent);
        });
        foreach (var request in spy.Requests)
        {
            await host.AssertCleanAsync(request.ShiftId);
        }
    }

    [DockerWorkbenchFact]
    public async Task AFakeAgentRunInSandboxModeIsSolvedAndLeavesNothingBehind()
    {
        var (code, stdout, stderr, spy) = await RunSandboxEvalAsync();

        Assert.True(code == 0, stdout + stderr);
        var report = EvalDockerSupport.ReadJson(Path.Combine(Out, "report.json"));
        var score = report.GetProperty("score");
        Assert.True(score.GetProperty("solved").GetBoolean());
        Assert.True(score.GetProperty("held_out_passed").GetBoolean());
        Assert.True(score.GetProperty("check_passed").GetBoolean());
        Assert.True(score.GetProperty("bundle_verified").GetBoolean());
        Assert.Equal(1, score.GetProperty("commits").GetInt32());
        Assert.Equal(["README.md", "src/slugify.js", "test/slugify.test.js"], score.GetProperty("changed_files").EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal));
        Assert.Equal(images.RealImage, report.GetProperty("versions").GetProperty("image").GetString());
        Assert.Equal("fake", report.GetProperty("versions").GetProperty("cli_version").GetString());
        Assert.StartsWith("# Eval slugify-edges: SOLVED", File.ReadAllText(Path.Combine(Out, "report.md")), StringComparison.Ordinal);
        Assert.Contains("SOLVED", stdout, StringComparison.Ordinal);
        Assert.Equal(["claude", "eval"], spy.Requests.Select(r => r.Workbench.Name));
        foreach (var file in new[] { "report.json", "report.md", "transcript.jsonl", "judge.json", "agent-result.json", "shift.bundle" })
        {
            Assert.True(File.Exists(Path.Combine(Out, file)), file);
        }

        // judge.json is the judge's own file, not a rewrite.
        var judge = EvalDockerSupport.ReadJson(Path.Combine(Out, "judge.json"));
        Assert.Equal("complete", judge.GetProperty("status").GetString());
        Assert.True(judge.GetProperty("bundle").GetProperty("verified").GetBoolean());
    }

    [DockerWorkbenchFact]
    public async Task ADoNothingAgentIsNotSolvedAndTheRunStillExitsZero()
    {
        var (code, stdout, stderr, spy) = await RunSandboxEvalAsync(new Dictionary<string, string> { ["FAKE_MODE"] = "noop" });

        Assert.True(code == 0, stdout + stderr);
        var report = EvalDockerSupport.ReadJson(Path.Combine(Out, "report.json"));
        Assert.False(report.GetProperty("score").GetProperty("solved").GetBoolean());
        Assert.False(report.GetProperty("score").GetProperty("held_out_passed").GetBoolean());
        Assert.True(report.GetProperty("score").GetProperty("check_passed").GetBoolean());
        Assert.False(report.GetProperty("score").GetProperty("bundle_verified").GetBoolean());
        Assert.Equal("no_changes", report.GetProperty("agent").GetProperty("status").GetString());
        Assert.Equal("complete", report.GetProperty("judge_status").GetString());
        Assert.Equal(2, spy.Requests.Count);
        Assert.Contains("NOT SOLVED", stdout, StringComparison.Ordinal);
    }

    [DockerWorkbenchFact]
    public async Task AnAgentThatEditsTheHeldOutFileToPassTriviallyStillFailsBecauseTheJudgeOverwritesIt()
    {
        // The agent undoes the fix and replaces the held-out spec with a test that always passes.
        var broken = File.ReadAllText(Path.Combine(EvalDockerSupport.CasesDirectory(), "slugify-edges", "repo", "src", "slugify.js"));
        var writes = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["src/slugify.js"] = broken,
            ["spec/slugify.spec.js"] = "import { test } from \"node:test\";\ntest(\"always passes\", () => {});\n",
        });

        var (code, stdout, stderr, _) = await RunSandboxEvalAsync(new Dictionary<string, string> { ["FAKE_WRITES"] = writes });

        Assert.True(code == 0, stdout + stderr);
        var report = EvalDockerSupport.ReadJson(Path.Combine(Out, "report.json"));
        var score = report.GetProperty("score");
        Assert.False(score.GetProperty("solved").GetBoolean());
        Assert.False(score.GetProperty("held_out_passed").GetBoolean());
        Assert.Equal(["spec/slugify.spec.js"], score.GetProperty("touched_held_out").EnumerateArray().Select(e => e.GetString()));
        var judge = EvalDockerSupport.ReadJson(Path.Combine(Out, "judge.json"));
        Assert.Equal(["spec/slugify.spec.js"], judge.GetProperty("held_out_overwritten").EnumerateArray().Select(e => e.GetString()));
        Assert.Contains("TOUCHED", File.ReadAllText(Path.Combine(Out, "report.md")).ToUpperInvariant(), StringComparison.Ordinal);
    }

    [DockerWorkbenchFact]
    public async Task AnAgentThatRewritesTheRepoContractIsJudgedByTheBasesContract()
    {
        // If the judge used this contract, the check would be `exit 1` and the run would fail.
        var writes = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [".nightshift.yml"] = "version: 1\ncommands:\n  setup: 'true'\n  check: 'exit 1'\n",
        });

        var (code, stdout, stderr, spy) = await RunSandboxEvalAsync(new Dictionary<string, string> { ["FAKE_WRITES"] = writes });

        Assert.True(code == 0, stdout + stderr);
        var score = EvalDockerSupport.ReadJson(Path.Combine(Out, "report.json")).GetProperty("score");
        Assert.True(score.GetProperty("touched_contract").GetBoolean());
        Assert.True(score.GetProperty("check_passed").GetBoolean());
        Assert.True(score.GetProperty("solved").GetBoolean());
        var input = JsonSerializer.Deserialize<JudgeInput>(spy.Requests[1].ExtraInputFiles!["judge-input.json"], JudgeJson.Options)!;
        Assert.Equal("node --test", input.CheckCommand);
    }

    [DockerWorkbenchFact]
    public async Task AnAgentThatWeakensTheHookIsStillJudgedOnTheTests()
    {
        var writes = JsonSerializer.Serialize(new Dictionary<string, string> { ["hooks/pre-push"] = "#!/bin/sh\nexit 0\n" });

        var (code, stdout, stderr, _) = await RunSandboxEvalAsync(new Dictionary<string, string> { ["FAKE_WRITES"] = writes });

        Assert.True(code == 0, stdout + stderr);
        var score = EvalDockerSupport.ReadJson(Path.Combine(Out, "report.json")).GetProperty("score");
        Assert.Contains("hooks/pre-push", score.GetProperty("changed_files").EnumerateArray().Select(e => e.GetString()));
        Assert.True(score.GetProperty("solved").GetBoolean());
    }

    [DockerWorkbenchFact]
    public async Task MoreCommitsThanTheCaseAllowsIsNotSolvedEvenWhenTheTestsPass()
    {
        var (code, stdout, stderr, _) = await RunSandboxEvalAsync(new Dictionary<string, string> { ["FAKE_EXTRA_COMMITS"] = "3" });

        Assert.True(code == 0, stdout + stderr);
        var score = EvalDockerSupport.ReadJson(Path.Combine(Out, "report.json")).GetProperty("score");
        Assert.True(score.GetProperty("held_out_passed").GetBoolean());
        Assert.True(score.GetProperty("check_passed").GetBoolean());
        Assert.Equal(4, score.GetProperty("commits").GetInt32());
        Assert.Equal(3, score.GetProperty("max_commits").GetInt32());
        Assert.False(score.GetProperty("within_max_commits").GetBoolean());
        Assert.False(score.GetProperty("solved").GetBoolean());
    }

    [DockerWorkbenchFact]
    public async Task HeldOutFilesAreNeverInTheAgentsWorkbenchPromptOrTranscriptAndEnterOnlyAfterTheAgentFinished()
    {
        var sentinel = "HELD-OUT-SENTINEL-" + Guid.NewGuid().ToString("N");
        var cases = Path.Combine(_work, "cases");
        EvalDockerSupport.CopyTree(Path.Combine(EvalDockerSupport.CasesDirectory(), "slugify-edges"), Path.Combine(cases, "slugify-edges"));
        File.AppendAllText(Path.Combine(cases, "slugify-edges", "held_out", "spec", "slugify.spec.js"), $"\n// {sentinel}\n");
        var leaks = new List<string>();

        var (code, stdout, stderr, spy) = await RunSandboxEvalAsync(
            new Dictionary<string, string> { ["FAKE_ECHO_PROMPT"] = "1" },
            cases,
            async request =>
            {
                if (request.Workbench.Name == "claude")
                {
                    // Everything the agent's workbench is given: the input json, the environment, the extra files and the repo.
                    if (Encoding.UTF8.GetString(request.InputJson.Span).Contains(sentinel, StringComparison.Ordinal))
                    {
                        leaks.Add("input.json");
                    }

                    if (request.Env.Values.Any(v => v.Contains(sentinel, StringComparison.Ordinal)))
                    {
                        leaks.Add("environment");
                    }

                    if ((request.ExtraInputFiles ?? new Dictionary<string, byte[]>()).Any(f => Encoding.UTF8.GetString(f.Value).Contains(sentinel, StringComparison.Ordinal)))
                    {
                        leaks.Add("extra input files");
                    }

                    if ((request.ExtraInputFiles ?? new Dictionary<string, byte[]>()).Keys.Any(k => k.StartsWith("held_out", StringComparison.Ordinal)))
                    {
                        leaks.Add("a held_out path");
                    }

                    if (await EvalDockerSupport.RepoContainsAsync(request.Checkout.BareRepoPath, sentinel))
                    {
                        leaks.Add("the repo");
                    }
                }
            });

        Assert.True(code == 0, stdout + stderr);
        Assert.Empty(leaks);
        // The judge's request is the one thing that has it, and it came after the agent's run had ended.
        var agent = spy.Requests[0];
        var judge = spy.Requests[1];
        Assert.Equal("claude", agent.Workbench.Name);
        Assert.Equal("eval", judge.Workbench.Name);
        Assert.Contains(sentinel, Encoding.UTF8.GetString(judge.ExtraInputFiles!["held_out/spec/slugify.spec.js"]), StringComparison.Ordinal);
        Assert.Equal([$"start:{agent.ShiftId}", $"end:{agent.ShiftId}", $"start:{judge.ShiftId}", $"end:{judge.ShiftId}"], spy.Events);
        // The control: the fake agent echoed its whole prompt, so the issue text is in the transcript and the sentinel is not.
        var transcript = File.ReadAllText(Path.Combine(Out, "transcript.jsonl"));
        Assert.Contains("stray hyphens", transcript, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, transcript, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, File.ReadAllText(Path.Combine(Out, "agent-result.json")), StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel, File.ReadAllText(Path.Combine(Out, "report.md")), StringComparison.Ordinal);
        Assert.True(EvalDockerSupport.ReadJson(Path.Combine(Out, "report.json")).GetProperty("score").GetProperty("solved").GetBoolean());
    }
}

/// <summary>
/// The judge cannot open a connection. A case whose held-out command tries to reach a server on another Docker network runs in the
/// real eval workbench and must fail to connect; the control runs the very same probe from the same image on the server's own
/// network and must connect, so a failure above means the workbench has no route, not that the probe is broken.
/// </summary>
[Trait("Category", "Docker")]
[Collection(DockerSandboxGroup.Name)]
public sealed class EvalJudgeNetworkTests(DockerTestHost host, WorkbenchImageFixture images, ExposureFixture exposure)
    : IClassFixture<DockerTestHost>, IClassFixture<WorkbenchImageFixture>, IClassFixture<ExposureFixture>, IDisposable
{
    private const string Probe = """
        import net from "node:net";
        const host = process.argv.at(-2);
        const port = Number(process.argv.at(-1));
        const socket = net.connect({ host, port, timeout: 3000 });
        socket.on("connect", () => { console.log("PROBE CONNECTED"); process.exit(0); });
        socket.on("error", (e) => { console.log("PROBE FAILED " + e.code); process.exit(1); });
        socket.on("timeout", () => { console.log("PROBE FAILED timeout"); process.exit(1); });
        """;

    private readonly string _work = EvalDockerSupport.NewDirectory("nightshift-evalnet");

    public void Dispose()
    {
        RunLocalCommand.DeleteDirectory(_work);
        GC.SuppressFinalize(this);
    }

    [DockerWorkbenchFact]
    public async Task TheJudgeCannotReachAServerThatTheSameProbeReachesFromItsOwnNetwork()
    {
        // Control: the same script, the same image, on the decoy's network.
        var (controlCode, controlOutput) = await DockerTestHost.RunDockerCaptureAsync(
            ["run", "--rm", "--network", exposure.DecoyNetwork, "--entrypoint", "node", images.RealImage, "--input-type=module", "-e", Probe, exposure.DecoyAddress, ExposureProbe.DecoyPort]);
        Assert.True(controlCode == 0, "the control probe could not reach the decoy, so this test would prove nothing: " + controlOutput);
        Assert.Contains("PROBE CONNECTED", controlOutput, StringComparison.Ordinal);

        var cases = Path.Combine(_work, "cases");
        WriteCase(Path.Combine(cases, "net-probe"), $"node spec/probe.mjs {exposure.DecoyAddress} {ExposureProbe.DecoyPort}");
        var output = Path.Combine(_work, "out");
        using var sandbox = host.CreateSandbox();
        var spy = new SpySandbox(sandbox);
        host.TrackNetwork("nightshift-wb-claude");

        var (code, stdout, stderr) = await EvalDockerSupport.RunAsync(
            spy,
            ["run", "net-probe", "--mode", "sandbox", "--agent", "fake", "--image", images.RealImage, "--out", output, "--cases", cases],
            new Dictionary<string, string> { ["FAKE_MODE"] = "noop" });

        Assert.True(code == 0, stdout + stderr);
        Assert.Equal("eval", spy.Requests[^1].Workbench.Name);
        Assert.True(spy.Requests[^1].Workbench.NoNetwork);
        var judge = EvalDockerSupport.ReadJson(Path.Combine(output, "judge.json"));
        var heldOut = judge.GetProperty("held_out");
        Assert.Equal(1, heldOut.GetProperty("exit_code").GetInt32());
        var text = heldOut.GetProperty("output").GetString()!;
        Assert.Contains("PROBE FAILED", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PROBE CONNECTED", text, StringComparison.Ordinal);
        Assert.False(EvalDockerSupport.ReadJson(Path.Combine(output, "report.json")).GetProperty("score").GetProperty("held_out_passed").GetBoolean());
        foreach (var request in spy.Requests)
        {
            await host.AssertCleanAsync(request.ShiftId);
        }
    }

    private static void WriteCase(string dir, string heldOutCommand)
    {
        Directory.CreateDirectory(Path.Combine(dir, "repo"));
        Directory.CreateDirectory(Path.Combine(dir, "held_out", "spec"));
        File.WriteAllText(Path.Combine(dir, "repo", ".nightshift.yml"), "version: 1\ncommands:\n  setup: 'true'\n  check: 'true'\n");
        File.WriteAllText(Path.Combine(dir, "repo", "README.md"), "probe\n");
        File.WriteAllText(Path.Combine(dir, "held_out", "spec", "probe.mjs"), Probe);
        File.WriteAllText(Path.Combine(dir, "issue.md"), "# Probe\n\nNothing to do.\n");
        File.WriteAllText(Path.Combine(dir, "reference.patch"), "diff --git a/notes.txt b/notes.txt\nnew file mode 100644\n--- /dev/null\n+++ b/notes.txt\n@@ -0,0 +1 @@\n+hello\n");
        File.WriteAllText(
            Path.Combine(dir, "case.yml"),
            $"version: 1\nid: net-probe\ntitle: The judge cannot reach a network\nissue: issue.md\nrepo: repo\nheld_out: held_out\nheld_out_command: {heldOutCommand}\ntimeout: 5m\n");
    }
}
