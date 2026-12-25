using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nightshift.Core;
using Nightshift.Core.Config;
using Nightshift.Core.Credentials;
using Nightshift.Core.Evals;
using Nightshift.Sandbox;
using Nightshift.Sandbox.Docker;

namespace Nightshift.Cli.Evals;

/// <summary>The eval itself could not run (Docker is down, an image is missing, a file cannot be written). Exit code 2.</summary>
public sealed class EvalMachineryException : Exception
{
    public EvalMachineryException()
    {
    }

    public EvalMachineryException(string message)
        : base(message)
    {
    }

    public EvalMachineryException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>What <c>eval run</c> was asked to do.</summary>
public sealed record EvalRunOptions(string Mode, string Agent, string? Out, string? Image);

/// <summary>
/// The things an eval needs from outside, replaceable by tests. Nothing here is set from the command line.
/// </summary>
/// <param name="CreateSandbox">Makes the sandbox the judge (and a sandboxed agent) runs in. Default: Docker, from DOCKER_HOST or the platform default.</param>
/// <param name="Root">The Nightshift checkout. Default: found above the program.</param>
/// <param name="GetEnv">Reads an environment variable (for the model credential of <c>--agent claude</c>). Default: the process environment.</param>
/// <param name="FakeEnv">Extra variables for the fake CLI (FAKE_MODE, FAKE_WRITES, FAKE_EXTRA_COMMITS, FAKE_ECHO_PROMPT), set by tests.</param>
public sealed record EvalContext(
    Func<ISandbox>? CreateSandbox = null,
    string? Root = null,
    Func<string, string?>? GetEnv = null,
    IReadOnlyDictionary<string, string>? FakeEnv = null);

/// <summary>
/// Runs eval cases. An eval has two phases (docs/design.md, "Evals"): the agent works on the issue in a workbench that
/// has never seen the held-out tests, then a judge in a workbench with no network at all clones the base, verifies the
/// agent's bundle, copies the held-out tests in and runs them. The score comes from what the judge measured.
/// </summary>
public sealed partial class EvalRunner(EvalContext context, TextWriter stdout, TextWriter stderr)
{
    public const int PerCommandOutputLimit = 64 * 1024;
    public const string FakeToken = "eval-fake-token-0000000000";
    public const string FakeAgentDirectory = "fake-agent";
    public const string FakeAgentInputPath = "/etc/nightshift/" + FakeAgentDirectory;

    private static readonly string[] RefusedByCredentialCheck =
    [
        "ANTHROPIC_BASE_URL",
        "ANTHROPIC_AUTH_TOKEN",
        "ANTHROPIC_API_KEY",
        "CLAUDE_CODE_USE_BEDROCK",
        "CLAUDE_CODE_USE_VERTEX",
        "CLAUDE_CODE_USE_FOUNDRY",
        "ANTHROPIC_BEDROCK_BASE_URL",
        "ANTHROPIC_VERTEX_BASE_URL",
    ];

    private PlatformConfig? _config;
    private ISandbox? _sandbox;
    private bool _ownsSandbox;

    private string Root => context.Root ?? RunLocalCommand.FindNightshiftRoot()
        ?? throw new EvalMachineryException("cannot find the Nightshift repo (no Nightshift.slnx above this program); run it from a Nightshift checkout");

    private Func<string, string?> GetEnv => context.GetEnv ?? Environment.GetEnvironmentVariable;

    public static string CasesDirectory(string root) => Path.Combine(root, "evals", "cases");

    public async Task<int> ListAsync(string? casesDirectory)
    {
        var dir = casesDirectory ?? CasesDirectory(Root);
        if (!Directory.Exists(dir))
        {
            await stderr.WriteLineAsync($"error: there is no cases directory at {dir}");
            return ExitCodes.Machinery;
        }

        var bad = 0;
        foreach (var caseDir in Directory.GetDirectories(dir).Order(StringComparer.Ordinal))
        {
            try
            {
                var c = EvalCase.Load(caseDir);
                await stdout.WriteLineAsync($"{c.Id}  {c.Title}{(c.HasReferencePatch ? string.Empty : "  [no reference.patch]")}");
            }
            catch (EvalCaseException e)
            {
                bad++;
                await stdout.WriteLineAsync($"{Path.GetFileName(caseDir)}  INVALID: {string.Join("; ", e.Problems)}");
            }
        }

        return bad == 0 ? ExitCodes.Success : ExitCodes.ShiftFailed;
    }

    /// <summary>Loads one case by id from the cases directory. Reports the problems of an invalid case.</summary>
    public async Task<EvalCase?> LoadAsync(string caseId, string? casesDirectory)
    {
        var dir = casesDirectory ?? CasesDirectory(Root);
        var caseDir = Path.Combine(dir, caseId);
        if (!Directory.Exists(caseDir))
        {
            await stderr.WriteLineAsync($"error: there is no case \"{caseId}\" in {dir} (see `nightshift eval list`)");
            return null;
        }

        try
        {
            return EvalCase.Load(caseDir);
        }
        catch (EvalCaseException e)
        {
            await stderr.WriteLineAsync($"error: the case {caseId} is not valid:");
            foreach (var problem in e.Problems)
            {
                await stderr.WriteLineAsync($"  - {problem}");
            }

            return null;
        }
    }

    /// <summary>
    /// <c>eval check</c>: the case parses, the base fails the held-out tests, and the reference solution passes the held-out tests and
    /// the repo's own check, each judged in the network-less workbench. No agent runs. 0 valid, 1 not valid, 2 could not run.
    /// </summary>
    public async Task<int> CheckAsync(EvalCase evalCase, string? image, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evalCase);
        string? temp = null;
        try
        {
            if (!evalCase.HasReferencePatch)
            {
                return await InvalidAsync(evalCase, [$"there is no {EvalCase.ReferencePatchFileName}: a case needs a reference solution to prove it can be solved"]);
            }

            var judgeProfile = ResolveProfile("eval", image);
            temp = NewTempRoot("check");
            var prepared = await PrepareAsync(evalCase, temp, cancellationToken);
            byte[] reference;
            try
            {
                reference = await CaseRepository.ReferenceBundleAsync(evalCase, prepared.RepoDir, prepared.BaseSha, Path.Combine(temp, "scratch"), cancellationToken);
            }
            catch (InvalidOperationException e)
            {
                return await InvalidAsync(evalCase, [e.Message]);
            }

            var bare = Path.Combine(temp, "base.git");
            await CaseRepository.CloneBareAsync(prepared.RepoDir, bare, cancellationToken);
            await stderr.WriteLineAsync($"judging the base of {evalCase.Id} ({prepared.BaseSha[..7]}) with no agent work");
            var baseRun = await JudgeAsync(evalCase, prepared, judgeProfile, $"check-{Suffix()}-base", null, bare, cancellationToken);
            await stderr.WriteLineAsync("judging the reference solution");
            var referenceRun = await JudgeAsync(evalCase, prepared, judgeProfile, $"check-{Suffix()}-ref", reference, bare, cancellationToken);

            foreach (var run in new[] { baseRun, referenceRun })
            {
                if (run.Report is not { Status: JudgeReport.Complete })
                {
                    throw new EvalMachineryException($"the judge could not do its job: {run.Status}{(run.Problem is null ? string.Empty : $": {run.Problem}")}");
                }
            }

            var problems = new List<string>();
            var baseReport = baseRun.Report!;
            if (baseReport.Check is not { Passed: true })
            {
                problems.Add($"the repo's own check does not pass on the base ({Describe(baseReport.Check)}); a case must start from a green repo");
            }

            if (baseReport.HeldOut is null || baseReport.HeldOut.Passed)
            {
                problems.Add("the held-out tests pass on the base: the case tests nothing the issue asks for");
            }
            else if (baseReport.HeldOut is { TimedOut: true } or { Signal: not null } or { ExitCode: 126 or 127 })
            {
                problems.Add($"on the base the held-out command did not fail the way tests fail ({Describe(baseReport.HeldOut)}); is the command right?");
            }

            var referenceReport = referenceRun.Report!;
            if (!referenceReport.Bundle.Verified)
            {
                problems.Add($"the reference solution was refused as a bundle: {string.Join("; ", referenceReport.Bundle.Problems.Select(EvalReport.Cell))}");
            }
            else
            {
                if (referenceReport.Check is not { Passed: true })
                {
                    problems.Add($"the repo's own check fails on the reference solution ({Describe(referenceReport.Check)})");
                }

                if (referenceReport.HeldOut is not { Passed: true })
                {
                    problems.Add($"the held-out tests fail on the reference solution ({Describe(referenceReport.HeldOut)}): the case cannot be solved");
                }

                if (referenceReport.Bundle.Commits > prepared.MaxCommits(evalCase))
                {
                    problems.Add($"the reference solution has {referenceReport.Bundle.Commits} commits, over the limit of {prepared.MaxCommits(evalCase)}");
                }
            }

            await stdout.WriteLineAsync($"base:      repo check {Describe(baseReport.Check)}; held-out tests {Describe(baseReport.HeldOut)} (expected: fail)");
            await stdout.WriteLineAsync($"reference: repo check {Describe(referenceReport.Check)}; held-out tests {Describe(referenceReport.HeldOut)} (expected: pass both)");
            if (problems.Count == 0)
            {
                await stdout.WriteLineAsync($"case {evalCase.Id}: ok (the base fails the held-out tests, the reference solution passes them and the repo's check)");
                return ExitCodes.Success;
            }

            return await InvalidAsync(evalCase, problems);
        }
        catch (SandboxException e)
        {
            throw new EvalMachineryException($"the sandbox could not run the judge: {e.Message}", e);
        }
        finally
        {
            if (temp is not null)
            {
                RunLocalCommand.DeleteDirectory(temp);
            }
        }
    }

    /// <summary>
    /// <c>eval run</c>: the agent phase, then the judge phase, then the report. Returns 0 when the run completed, solved or not.
    /// </summary>
    /// <exception cref="EvalMachineryException">The eval could not run at all (exit code 2).</exception>
    public async Task<int> RunAsync(EvalCase evalCase, EvalRunOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evalCase);
        ArgumentNullException.ThrowIfNull(options);
        string? temp = null;
        try
        {
            if (evalCase.HasReferencePatch is false && options.Agent == EvalAgents.Fake)
            {
                throw new EvalMachineryException($"--agent fake applies {EvalCase.ReferencePatchFileName}, and this case has none");
            }

            // Every check that can fail cheaply comes first, so nothing is started for a run that cannot finish.
            var judgeProfile = ResolveProfile("eval", options.Image);
            var agentProfile = options.Mode == EvalModes.Sandbox ? ResolveProfile("claude", options.Image) : null;
            var credentials = options.Mode == EvalModes.Sandbox && options.Agent == EvalAgents.Claude ? ResolveCredentials(agentProfile!) : new Dictionary<string, string>(StringComparer.Ordinal);
            var scrubber = new SecretScrubber(credentials.Values);
            var started = DateTimeOffset.UtcNow;
            var destination = options.Out is not null
                ? Path.GetFullPath(options.Out)
                : Path.Combine(Root, "evals", "results", evalCase.Id, started.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
            if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
            {
                throw new EvalMachineryException($"the output directory {destination} is not empty");
            }

            var clock = Stopwatch.StartNew();
            temp = NewTempRoot("run");
            var prepared = await PrepareAsync(evalCase, temp, cancellationToken);
            var maxCommits = prepared.MaxCommits(evalCase);
            await stderr.WriteLineAsync($"case {evalCase.Id}: base commit {prepared.BaseSha[..7]}, agent {options.Agent}, mode {options.Mode}");

            var agent = options.Mode == EvalModes.Host
                ? await RunHostAgentAsync(evalCase, options, prepared, temp, cancellationToken)
                : await RunSandboxAgentAsync(evalCase, options, prepared, agentProfile!, credentials, scrubber, temp, cancellationToken);

            var bare = Path.Combine(temp, "base.git");
            await CaseRepository.CloneBareAsync(prepared.RepoDir, bare, cancellationToken);
            await stderr.WriteLineAsync("the agent is done; judging in a workbench with no network");
            var judge = await JudgeAsync(evalCase, prepared, judgeProfile, agent.ShiftId + "-judge", agent.Bundle, bare, cancellationToken);

            var score = EvalReport.ComputeScore(judge.Report is { Status: JudgeReport.Complete } ? judge.Report : null, maxCommits);
            var report = new EvalReport(
                1,
                evalCase.Id,
                evalCase.Title,
                started.ToString("o", CultureInfo.InvariantCulture),
                prepared.BaseSha,
                score.BundleVerified ? judge.Report!.Bundle.HeadSha : null,
                score,
                new AgentReport(
                    agent.Status,
                    EvalReport.Cell(scrubber.Scrub(agent.Reason ?? string.Empty)) is { Length: > 0 } reason ? reason : null,
                    agent.ClaimedCommits,
                    agent.RateLimited,
                    agent.RateLimitResetsAt is null ? null : EvalReport.Cell(agent.RateLimitResetsAt),
                    agent.Bundle is not null,
                    agent.TimedOut,
                    agent.DurationMs),
                judge.Status,
                judge.Problem,
                judge.DurationMs,
                clock.ElapsedMilliseconds,
                new EvalVersions(CliVersion(options), EvalReport.Cell(scrubber.Scrub(agent.Model ?? string.Empty)) is { Length: > 0 } model ? model : null, options.Mode == EvalModes.Sandbox ? agentProfile!.Image : null, agent.PromptHash, options.Mode, options.Agent));

            var markdown = report.ToMarkdown(judge.Report);
            Directory.CreateDirectory(destination);
            await File.WriteAllTextAsync(Path.Combine(destination, "report.json"), report.ToJson() + "\n", cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(destination, "report.md"), markdown, cancellationToken);
            await File.WriteAllBytesAsync(Path.Combine(destination, "transcript.jsonl"), agent.Transcript ?? [], cancellationToken);
            if (judge.RawJson is not null)
            {
                await File.WriteAllBytesAsync(Path.Combine(destination, SandboxFiles.JudgeJson), judge.RawJson, cancellationToken);
            }

            if (agent.ResultJson is not null)
            {
                await File.WriteAllBytesAsync(Path.Combine(destination, "agent-result.json"), agent.ResultJson, cancellationToken);
            }

            if (agent.Bundle is not null)
            {
                await File.WriteAllBytesAsync(Path.Combine(destination, SandboxFiles.ShiftBundle), agent.Bundle, cancellationToken);
            }

            await stdout.WriteLineAsync(markdown);
            await stdout.WriteLineAsync($"report written to {destination}");
            return ExitCodes.Success;
        }
        catch (SandboxException e)
        {
            throw new EvalMachineryException($"the sandbox could not run a workbench: {e.Message}", e);
        }
        catch (EvalCaseException e)
        {
            throw new EvalMachineryException($"the case cannot be used: {string.Join("; ", e.Problems)}", e);
        }
        catch (InvalidOperationException e)
        {
            throw new EvalMachineryException(e.Message, e);
        }
        catch (IOException e)
        {
            throw new EvalMachineryException(e.Message, e);
        }
        finally
        {
            if (temp is not null)
            {
                RunLocalCommand.DeleteDirectory(temp);
            }

            if (_ownsSandbox && _sandbox is IDisposable disposable)
            {
                disposable.Dispose();
                _sandbox = null;
            }
        }
    }

    // ---- the agent phase -------------------------------------------------------------------------------------------------

    private async Task<AgentPhase> RunHostAgentAsync(EvalCase evalCase, EvalRunOptions options, Prepared prepared, string temp, CancellationToken cancellationToken)
    {
        var agentOut = Path.Combine(temp, "agent-out");
        var hostEnv = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (options.Agent == EvalAgents.Fake)
        {
            // The fake CLI stands in for `claude`; the credential check refuses a proxy in the environment, which this one may have.
            foreach (var name in RefusedByCredentialCheck)
            {
                hostEnv[name] = null;
            }

            hostEnv["NIGHTSHIFT_CLAUDE_BIN"] = "node";
            hostEnv["NIGHTSHIFT_CLAUDE_ARGS_PREFIX"] = Path.Combine(Root, "agent-host", "test", "fixtures", "fake-claude.mjs");
            hostEnv["FAKE_MODE"] = "apply-patch";
            hostEnv["FAKE_PATCH"] = evalCase.ReferencePatchPath;
            foreach (var (name, value) in context.FakeEnv ?? new Dictionary<string, string>())
            {
                hostEnv[name] = value;
            }
        }

        // The model a sandbox run would get, so the two modes can be compared. Without one, NIGHTSHIFT_MODEL is left as it is.
        if (_config!.Workbenches.TryGetValue("claude", out var claude) && claude.Model is not null)
        {
            hostEnv["NIGHTSHIFT_MODEL"] = claude.Model;
        }

        var watch = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(evalCase.Timeout);
        var timedOut = false;
        int exit;
        try
        {
            exit = await RunLocalCommand.ExecuteAsync(new RunLocalOptions(prepared.RepoDir, evalCase.IssuePath, 0, prepared.BaseSha, agentOut), stderr, stderr, timeout.Token, hostEnv);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
            exit = ExitCodes.ShiftFailed;
        }

        if (exit == ExitCodes.Machinery)
        {
            throw new EvalMachineryException("run-local could not run the agent (see above)");
        }

        var phase = ReadAgentOutput(null, agentOut, timedOut, watch.ElapsedMilliseconds);
        return phase with { PromptHash = await PromptHashAsync(evalCase, prepared, cancellationToken) };
    }

    private async Task<AgentPhase> RunSandboxAgentAsync(
        EvalCase evalCase,
        EvalRunOptions options,
        Prepared prepared,
        WorkbenchProfile profile,
        IReadOnlyDictionary<string, string> credentials,
        SecretScrubber scrubber,
        string temp,
        CancellationToken cancellationToken)
    {
        var shiftId = ShiftId.CreateLocal(DateTimeOffset.UtcNow);
        var input = BuildShiftInput(evalCase, prepared, shiftId, profile.Auth ?? AuthModes.Subscription, out var issueProblem);
        if (input is null)
        {
            throw new EvalMachineryException($"the case's issue cannot be used: {issueProblem}");
        }

        var bare = Path.Combine(temp, "agent-base.git");
        await CaseRepository.CloneBareAsync(prepared.RepoDir, bare, cancellationToken);
        var env = new Dictionary<string, string>(credentials, StringComparer.Ordinal);
        Dictionary<string, byte[]>? extra = null;
        if (options.Agent == EvalAgents.Fake)
        {
            env["CLAUDE_CODE_OAUTH_TOKEN"] = FakeToken;
            env["NIGHTSHIFT_CLAUDE_BIN"] = "node";
            env["NIGHTSHIFT_CLAUDE_ARGS_PREFIX"] = $"{FakeAgentInputPath}/fake-claude.mjs";
            env["FAKE_MODE"] = "apply-patch";
            env["FAKE_PATCH"] = $"{FakeAgentInputPath}/{EvalCase.ReferencePatchFileName}";
            foreach (var (name, value) in context.FakeEnv ?? new Dictionary<string, string>())
            {
                env[name] = value;
            }

            extra = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [$"{FakeAgentDirectory}/fake-claude.mjs"] = await File.ReadAllBytesAsync(Path.Combine(Root, "agent-host", "test", "fixtures", "fake-claude.mjs"), cancellationToken),
                [$"{FakeAgentDirectory}/{EvalCase.ReferencePatchFileName}"] = await File.ReadAllBytesAsync(evalCase.ReferencePatchPath, cancellationToken),
            };
        }

        var timeout = evalCase.Timeout < profile.Timeout ? evalCase.Timeout : profile.Timeout;
        var inputJson = JsonSerializer.SerializeToUtf8Bytes(input, ShiftJson.Options);
        var request = new SandboxRequest(shiftId, 1, profile, inputJson, new SandboxCheckout(bare, prepared.BaseSha), env, timeout, extra);
        var watch = Stopwatch.StartNew();
        var outcome = await Sandbox().RunAsync(request, cancellationToken);
        var phase = ReadAgentOutput(outcome, null, outcome.TimedOut, watch.ElapsedMilliseconds, shiftId, scrubber);
        return phase with { PromptHash = await PromptHashAsync(evalCase, prepared, cancellationToken) };
    }

    /// <summary>
    /// Reads what an agent phase left. Everything in <c>result.json</c> is the agent host's claim and is only recorded. The bundle is
    /// kept if there is one, whatever the claims say, because the judge is the one who decides what it is worth.
    /// </summary>
    private static AgentPhase ReadAgentOutput(SandboxOutcome? outcome, string? directory, bool timedOut, long durationMs, string? expectedShiftId = null, SecretScrubber? scrubber = null)
    {
        byte[]? Get(string name)
        {
            if (outcome is not null)
            {
                return outcome.Files.TryGetValue(name, out var bytes) ? bytes : null;
            }

            var path = Path.Combine(directory!, name);
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }

        var resultBytes = Get(SandboxFiles.ResultJson);
        var bundle = Get(SandboxFiles.ShiftBundle);
        var transcript = Get(SandboxFiles.TranscriptJsonl);
        ShiftResult? result = null;
        string? problem = null;
        if (resultBytes is not null)
        {
            try
            {
                result = ShiftJson.Deserialize<ShiftResult>(Encoding.UTF8.GetString(resultBytes));
            }
            catch (JsonException e)
            {
                problem = $"result.json is not valid: {e.Message.Split('\n', 2)[0]}";
            }

            if (result is not null && expectedShiftId is not null && result.ShiftId != expectedShiftId)
            {
                result = null;
                problem = "result.json belongs to another shift";
            }
        }

        var shiftId = result?.ShiftId ?? expectedShiftId ?? "eval";
        if (result is null)
        {
            var why = timedOut ? "the agent phase timed out"
                : outcome is { OomKilled: true } ? "the workbench ran out of memory"
                : problem ?? (outcome is null ? "the agent host wrote no result.json" : $"the agent host wrote no result.json (exit {outcome.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "none"}): {Tail(scrubber?.Scrub(outcome.StderrTail) ?? outcome.StderrTail)}");
            return new AgentPhase(shiftId, ShiftStatus.Failed, why, 0, false, null, bundle, transcript, resultBytes, timedOut, durationMs, null, null);
        }

        return new AgentPhase(
            shiftId,
            timedOut ? ShiftStatus.Failed : result.Status,
            timedOut ? "the agent phase timed out" : result.Reason,
            result.Commits,
            result.RateLimited,
            result.RateLimitResetsAt,
            bundle,
            transcript,
            resultBytes,
            timedOut,
            durationMs,
            null,
            result.Model);
    }

    private static string Tail(string text)
    {
        var line = text.Trim().Split('\n').LastOrDefault(l => l.Trim().Length > 0) ?? string.Empty;
        return line.Length <= 300 ? line : line[..300];
    }

    private static ShiftInput? BuildShiftInput(EvalCase evalCase, Prepared prepared, string shiftId, string auth, out string? problem)
    {
        problem = null;
        if (!IssueFile.TryParse(File.ReadAllText(evalCase.IssuePath, Encoding.UTF8), out var issue, out var error))
        {
            problem = error;
            return null;
        }

        return new ShiftInput(
            shiftId,
            evalCase.Id,
            CaseRepository.Branch,
            prepared.BaseSha,
            new IssueInput(0, issue!.Title, issue.Body),
            prepared.Contract.Commands,
            ShiftInput.DefaultAdapter,
            auth,
            ShiftInput.DefaultMaxRehearsals);
    }

    /// <summary>The SHA-256 of the first prompt this case gives the agent, from the agent host's own prompt code. Null when node is unavailable.</summary>
    private async Task<string?> PromptHashAsync(EvalCase evalCase, Prepared prepared, CancellationToken cancellationToken)
    {
        var main = Path.Combine(Root, "agent-host", "dist", "main.js");
        if (!File.Exists(main))
        {
            return null;
        }

        var input = BuildShiftInput(evalCase, prepared, "shift", AuthModes.Subscription, out _);
        if (input is null)
        {
            return null;
        }

        var file = Path.Combine(Path.GetDirectoryName(prepared.RepoDir)!, "prompt-input.json");
        await File.WriteAllTextAsync(file, ShiftJson.Serialize(input), cancellationToken);
        var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add(main);
        info.ArgumentList.Add("prompt-hash");
        info.ArgumentList.Add(file);
        try
        {
            using var process = Process.Start(info);
            if (process is null)
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            _ = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            var hash = (await output).Trim();
            return process.ExitCode == 0 && Sha256().IsMatch(hash) ? hash : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    // ---- the judge phase -------------------------------------------------------------------------------------------------

    private async Task<JudgeRun> JudgeAsync(
        EvalCase evalCase,
        Prepared prepared,
        WorkbenchProfile profile,
        string shiftId,
        byte[]? bundle,
        string bareRepo,
        CancellationToken cancellationToken)
    {
        var perCommand = TimeSpan.FromSeconds(Math.Max(30, (profile.Timeout.TotalSeconds - 60) / 2));
        if (evalCase.Timeout < perCommand)
        {
            perCommand = evalCase.Timeout;
        }

        var sent = new JudgeInput(1, evalCase.Id, prepared.BaseSha, bundle is not null, prepared.Contract.Check, evalCase.HeldOutCommand, (int)perCommand.TotalSeconds, PerCommandOutputLimit);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["judge-input.json"] = JudgeJson.Serialize(sent) };
        if (bundle is not null)
        {
            files["shift.bundle"] = bundle;
        }

        // The held-out files enter the picture here and nowhere earlier: not the agent's workbench, not its prompt, not its repo.
        foreach (var file in Directory.EnumerateFiles(evalCase.HeldOutPath, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            files["held_out/" + Path.GetRelativePath(evalCase.HeldOutPath, file).Replace('\\', '/')] = await File.ReadAllBytesAsync(file, cancellationToken);
        }

        var request = new SandboxRequest(shiftId, 1, profile, "{}"u8.ToArray(), new SandboxCheckout(bareRepo, prepared.BaseSha), new Dictionary<string, string>(), profile.Timeout, files);
        var watch = Stopwatch.StartNew();
        var outcome = await Sandbox().RunAsync(request, cancellationToken);
        var duration = watch.ElapsedMilliseconds;

        if (outcome.Files.TryGetValue(SandboxFiles.JudgeJson, out var raw))
        {
            var report = JudgeJson.Parse(raw, sent, out var problems);
            if (report is null)
            {
                return new JudgeRun(null, raw, "invalid", string.Join("; ", problems.Select(EvalReport.Cell)), duration);
            }

            return new JudgeRun(report, raw, report.Status, report.Status == JudgeReport.Complete ? null : EvalReport.Cell(report.Error), duration);
        }

        var why = outcome.TimedOut ? "the judge timed out"
            : outcome.OomKilled ? "the judge ran out of memory"
            : $"the judge wrote no judge.json (exit {outcome.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "none"}): {Tail(outcome.StderrTail)}";
        return new JudgeRun(null, null, outcome.TimedOut ? "timed_out" : "missing", EvalReport.Cell(why), duration);
    }

    // ---- shared ------------------------------------------------------------------------------------------------------------

    private static async Task<Prepared> PrepareAsync(EvalCase evalCase, string temp, CancellationToken cancellationToken)
    {
        var repoDir = Path.Combine(temp, "repos", evalCase.Id);
        var sha = await CaseRepository.BuildAsync(evalCase, repoDir, cancellationToken);
        RepoContract contract;
        try
        {
            contract = await RepoContract.ReadFromBaseAsync(repoDir, sha, cancellationToken);
        }
        catch (RepoContractException e)
        {
            throw new EvalCaseException(e.Problems);
        }

        return new Prepared(repoDir, sha, contract);
    }

    private WorkbenchProfile ResolveProfile(string name, string? image)
    {
        _config ??= LoadConfig();
        if (!_config.Workbenches.TryGetValue(name, out var profile))
        {
            throw new EvalMachineryException($"nightshift.yml has no workbench named \"{name}\"");
        }

        if (image is not null)
        {
            if (!ImageDigest().IsMatch(image))
            {
                throw new EvalMachineryException("--image must be pinned by digest: name@sha256:<64 hex> (images/workbench/build.sh prints one)");
            }

            return profile with { Image = image, UnusableReason = null };
        }

        if (!profile.Usable)
        {
            throw new EvalMachineryException($"the {name} workbench cannot be used: {profile.UnusableReason}. Build the image with `bash images/workbench/build.sh` and pass the reference it prints as --image");
        }

        return profile;
    }

    private PlatformConfig LoadConfig()
    {
        try
        {
            return PlatformConfig.Load(Path.Combine(Root, PlatformConfig.FileName));
        }
        catch (PlatformConfigException e)
        {
            throw new EvalMachineryException($"nightshift.yml is not valid: {string.Join("; ", e.Problems)}", e);
        }
    }

    private Dictionary<string, string> ResolveCredentials(WorkbenchProfile profile)
    {
        var resolver = new CredentialResolver(GetEnv);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in profile.Credentials)
        {
            try
            {
                values[name] = resolver.Resolve(_config!.Credentials[name]);
            }
            catch (CredentialException e)
            {
                throw new EvalMachineryException($"{e.Message}. Set it in the terminal you run this from (for the model credential: `claude setup-token`), or use --agent fake", e);
            }
        }

        return values;
    }

    private ISandbox Sandbox()
    {
        if (_sandbox is not null)
        {
            return _sandbox;
        }

        if (context.CreateSandbox is not null)
        {
            _sandbox = context.CreateSandbox();
            return _sandbox;
        }

        var docker = DockerSandbox.Connect(Environment.GetEnvironmentVariable("DOCKER_HOST"));
        _sandbox = docker;
        _ownsSandbox = true;
        try
        {
            docker.PingAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (SandboxException e)
        {
            throw new EvalMachineryException(e.Message, e);
        }

        return docker;
    }

    private string? CliVersion(EvalRunOptions options)
    {
        if (options.Agent == EvalAgents.Fake)
        {
            return "fake";
        }

        if (options.Mode != EvalModes.Sandbox)
        {
            return null;
        }

        var dockerfile = Path.Combine(Root, "images", "workbench", "Dockerfile");
        if (!File.Exists(dockerfile))
        {
            return null;
        }

        var match = DockerfileCliVersion().Match(File.ReadAllText(dockerfile));
        return match.Success ? match.Groups[1].Value : null;
    }

    private async Task<int> InvalidAsync(EvalCase evalCase, IReadOnlyList<string> problems)
    {
        await stderr.WriteLineAsync($"case {evalCase.Id} is not valid:");
        foreach (var problem in problems)
        {
            await stderr.WriteLineAsync($"  - {problem}");
        }

        return ExitCodes.ShiftFailed;
    }

    private static string Describe(JudgeCommandRun? run) =>
        run is null ? "did not run" : run.TimedOut ? "timed out" : run.Signal is not null ? $"killed by {run.Signal}" : run.ExitCode == 0 ? "passes" : $"fails (exit {run.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "none"})";

    private static string NewTempRoot(string kind)
    {
        var path = Path.Combine(Path.GetTempPath(), $"nightshift-eval-{kind}-{Suffix()}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string Suffix() => Guid.NewGuid().ToString("N")[..8];

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._/-]*@sha256:[0-9a-f]{64}\z")]
    private static partial Regex ImageDigest();

    [GeneratedRegex(@"^[0-9a-f]{64}\z")]
    private static partial Regex Sha256();

    [GeneratedRegex(@"(?m)^ARG\s+CLAUDE_CODE_VERSION=(\S+)\s*$")]
    private static partial Regex DockerfileCliVersion();

    private sealed record Prepared(string RepoDir, string BaseSha, RepoContract Contract)
    {
        /// <summary>The case's own limit, or the repo contract's, whichever is smaller.</summary>
        public int MaxCommits(EvalCase evalCase) => Math.Min(evalCase.MaxCommits ?? int.MaxValue, Contract.MaxCommits);
    }

    private sealed record AgentPhase(
        string ShiftId,
        string Status,
        string? Reason,
        int ClaimedCommits,
        bool RateLimited,
        string? RateLimitResetsAt,
        byte[]? Bundle,
        byte[]? Transcript,
        byte[]? ResultJson,
        bool TimedOut,
        long DurationMs,
        string? PromptHash,
        string? Model);

    private sealed record JudgeRun(JudgeReport? Report, byte[]? RawJson, string Status, string? Problem, long DurationMs);
}
