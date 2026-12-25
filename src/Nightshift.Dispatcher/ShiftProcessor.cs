using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nightshift.Core;
using Nightshift.Core.Config;
using Nightshift.Core.Credentials;
using Nightshift.Dispatcher.Cloning;
using Nightshift.Dispatcher.Gate;
using Nightshift.Dispatcher.Readiness;
using Nightshift.Queue;
using Nightshift.Queue.Artifacts;
using Nightshift.Sandbox;

namespace Nightshift.Dispatcher;

/// <summary>
/// Runs one claimed shift from readiness to a final state: the trusted half of a shift. Everything the
/// workbench hands back is untrusted: <c>result.json</c> is parsed strictly and its base must equal the
/// one this process recorded before launch, and only the Gatekeeper's verdict can make a shift succeed
/// with changes. Every write after the claim is fenced by (id, claimed_by, attempt), so a worker that
/// lost its lease changes nothing.
/// </summary>
public sealed partial class ShiftProcessor
{
    private const int ReasonLimit = 1000;

    private static readonly JsonSerializerOptions StrictResult = new(ShiftJson.Options)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        // The host leaves out undefined optional fields, so a missing field is not an error here; the required ones are checked below.
        RespectRequiredConstructorParameters = false,
        WriteIndented = false,
    };

    private readonly ShiftQueue _queue;
    private readonly ISandbox _sandbox;
    private readonly IIssueReader _issues;
    private readonly ICloner _cloner;
    private readonly IGatekeeperClient _gate;
    private readonly PlatformConfig _config;
    private readonly ICredentialResolver _credentials;
    private readonly DispatcherOptions _options;
    private readonly string _dispatcherId;
    private readonly ILogger<ShiftProcessor> _log;

    public ShiftProcessor(
        ShiftQueue queue,
        ISandbox sandbox,
        IIssueReader issues,
        ICloner cloner,
        IGatekeeperClient gate,
        PlatformConfig config,
        ICredentialResolver credentials,
        DispatcherOptions options,
        string dispatcherId,
        ILogger<ShiftProcessor> log)
    {
        _queue = queue;
        _sandbox = sandbox;
        _issues = issues;
        _cloner = cloner;
        _gate = gate;
        _config = config;
        _credentials = credentials;
        _options = options;
        _dispatcherId = dispatcherId;
        _log = log;
    }

    /// <summary>Runs the shift to its end. Never throws for a shift's own failure; a host shutdown leaves the lease to expire.</summary>
    public async Task ProcessAsync(Shift shift, CancellationToken hostStopping)
    {
        ArgumentNullException.ThrowIfNull(shift);
        var state = new RunState(shift);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(hostStopping);
        using var heartbeatStop = new CancellationTokenSource();
        LogClaimed(shift.ShiftId, shift.Repo, shift.Issue, shift.Attempt);
        var heartbeat = Task.Run(() => HeartbeatLoopAsync(state, run, heartbeatStop.Token), CancellationToken.None);
        try
        {
            await RunAsync(state, run.Token);
        }
        catch (OperationCanceledException) when (state.LeaseLost)
        {
            LogLeaseLost(shift.ShiftId);
        }
        catch (OperationCanceledException) when (state.CancelRequested)
        {
            await FinishAsync(state, ShiftState.Cancelled, "cancelled by the owner");
        }
        catch (OperationCanceledException) when (hostStopping.IsCancellationRequested)
        {
            LogShuttingDown(shift.ShiftId);
        }
        catch (Exception e)
        {
            LogUnexpected(e, shift.ShiftId);
            await FinishAsync(state, ShiftState.Failed, $"internal error in the Dispatcher: {e.GetType().Name}");
        }
        finally
        {
            await heartbeatStop.CancelAsync();
            try
            {
                await heartbeat;
            }
            catch (OperationCanceledException)
            {
                // The heartbeat was told to stop.
            }
        }
    }

    private async Task RunAsync(RunState state, CancellationToken ct)
    {
        var shift = state.Shift;
        await EventAsync(shift, "claimed", new { dispatcher = _dispatcherId, attempt = shift.Attempt });

        if (!_config.Workbenches.TryGetValue(shift.Workbench, out var workbench))
        {
            await FinishAsync(state, ShiftState.Failed, $"the workbench \"{shift.Workbench}\" is not defined in nightshift.yml");
            return;
        }

        if (!workbench.Usable)
        {
            await FinishAsync(state, ShiftState.Failed, $"the workbench \"{workbench.Name}\" cannot be used: {workbench.UnusableReason}");
            return;
        }

        if (workbench.Agent != WorkbenchProfile.AgentClaudeCode)
        {
            await FinishAsync(state, ShiftState.Failed, $"the workbench \"{workbench.Name}\" runs no agent, so it cannot work an issue");
            return;
        }

        // Readiness: a fresh read, judged and then used as it is, so nothing changes in between.
        IssueSnapshot snapshot;
        try
        {
            snapshot = await _issues.ReadAsync(shift.Repo, shift.Issue, ct);
        }
        catch (IssueReadException e)
        {
            await EventAsync(shift, "issue_read_failed", new { error = e.Message });
            await FinishAsync(state, ShiftState.Failed, $"the issue could not be read: {e.Message}");
            return;
        }

        var allowList = _config.Poller.Repos.Select(r => r.Name).ToList();
        var verdict = ReadinessCheck.Evaluate(shift.Repo, snapshot, allowList, _options.ReadyLabel);
        if (verdict is Skip skip)
        {
            await EventAsync(shift, "skipped", new { reason = skip.Reason });
            await FinishAsync(state, ShiftState.Skipped, skip.Reason);
            return;
        }

        // The label event is what a human approved. Intake stored a placeholder (a webhook delivery id, or nothing); the
        // real event id goes in now, and the unique index makes "this approval was already acted on" exact across paths.
        var labelOutcome = await _queue.RecordLabelEventAsync(shift.Id, _dispatcherId, shift.Attempt, snapshot.ReadyLabelEventId!, ct);
        if (labelOutcome == LabelEventOutcome.LeaseLost)
        {
            state.LeaseLost = true;
            LogLeaseLost(shift.ShiftId);
            return;
        }

        if (labelOutcome == LabelEventOutcome.AlreadyHandled)
        {
            const string handled = "this label event was already handled by another shift; remove and re-apply the label to run the issue again";
            await EventAsync(shift, "skipped", new { reason = handled });
            await FinishAsync(state, ShiftState.Skipped, handled);
            return;
        }

        await EventAsync(shift, "ready", new { labelled_at = snapshot.ReadyLabeledAt, last_edited_at = snapshot.LastEditedAt });

        var repoConfig = _config.FindRepo(shift.Repo)!;
        if (repoConfig.Trust == RepoTrust.Sandbox && _sandbox.Kind == SandboxKind.Host)
        {
            await FinishAsync(
                state,
                ShiftState.Failed,
                $"the repo {shift.Repo} has trust: sandbox, but this Dispatcher can only run the agent in host mode; use a sandbox backend or, for your own repos, set trust: owner");
            return;
        }

        // Safe clone: bare, no checkout, nothing run. The base commit is the Dispatcher's, recorded before launch.
        ClonedRepo clone;
        try
        {
            clone = await _cloner.CloneAsync(shift.Repo, shift.BaseRef, ct);
        }
        catch (CloneException e)
        {
            await EventAsync(shift, "clone_failed", new { error = Sanitise(e.Message) });
            await FinishAsync(state, ShiftState.Failed, $"the repo could not be cloned: {Sanitise(e.Message)}");
            return;
        }
        catch (RepoContractException e)
        {
            await EventAsync(shift, "contract_invalid", new { problems = e.Problems });
            await FinishAsync(state, ShiftState.Failed, Sanitise(e.Message));
            return;
        }

        using (clone)
        {
            if (!await _queue.RecordBaseShaAsync(shift.Id, _dispatcherId, shift.Attempt, clone.BaseSha, ct))
            {
                state.LeaseLost = true;
                LogLeaseLost(shift.ShiftId);
                return;
            }

            await EventAsync(shift, "cloned", new { base_ref = shift.BaseRef, base_sha = clone.BaseSha });
            await RunWorkbenchAsync(state, workbench, snapshot, clone, ct);
        }
    }

    private async Task RunWorkbenchAsync(RunState state, WorkbenchProfile workbench, IssueSnapshot snapshot, ClonedRepo clone, CancellationToken ct)
    {
        var shift = state.Shift;
        var sid = shift.ShiftId;

        // Only this workbench's credentials, resolved just now.
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var name in workbench.Credentials)
            {
                env[name] = _credentials.Resolve(_config.Credentials[name]);
            }
        }
        catch (CredentialException e)
        {
            await FinishAsync(state, ShiftState.Failed, e.Message);
            return;
        }

        var scrubber = BuildScrubber(env);
        var input = new ShiftInput(
            sid,
            shift.Repo,
            shift.BaseRef,
            clone.BaseSha,
            new IssueInput(shift.Issue, snapshot.Title, snapshot.Body),
            clone.Contract.Commands,
            workbench.Agent,
            workbench.Auth ?? AuthModes.Subscription,
            ShiftInput.DefaultMaxRehearsals);
        var inputJson = JsonSerializer.SerializeToUtf8Bytes(input, ShiftJson.Options);

        await EventAsync(shift, "sandbox_started", new { workbench = workbench.Name, timeout_seconds = (int)workbench.Timeout.TotalSeconds });
        var request = new SandboxRequest(sid, shift.Attempt, workbench, inputJson, new SandboxCheckout(clone.Path, clone.BaseSha), env, workbench.Timeout);
        SandboxOutcome outcome;
        try
        {
            outcome = await _sandbox.RunAsync(request, ct);
        }
        catch (SandboxException e)
        {
            // The backend could not run the workbench at all (Docker unreachable, image missing). Its messages hold no
            // credential value, but the scrubber still sees them on the way out.
            await EventAsync(shift, "sandbox_failed", new { error = Sanitise(scrubber.Scrub(e.Message), 500) });
            await FinishAsync(state, ShiftState.Failed, $"the sandbox could not run the workbench: {Sanitise(scrubber.Scrub(e.Message), 500)}");
            return;
        }

        await EventAsync(
            shift,
            "sandbox_finished",
            new
            {
                exit_code = outcome.ExitCode,
                timed_out = outcome.TimedOut,
                oom_killed = outcome.OomKilled,
                cancelled = outcome.Cancelled,
                stderr_tail = Sanitise(scrubber.Scrub(outcome.StderrTail), 500),
                truncated = outcome.Truncated,
            });

        if (state.LeaseLost)
        {
            return;
        }

        await StoreTranscriptAsync(shift, outcome, scrubber);
        await StorePatchAsync(shift, outcome, scrubber);

        if (outcome.Cancelled || state.CancelRequested)
        {
            await FinishAsync(state, ShiftState.Cancelled, "cancelled by the owner");
            return;
        }

        if (outcome.TimedOut)
        {
            await FinishAsync(state, ShiftState.Failed, $"the shift did not finish within {workbench.Timeout.TotalMinutes:0.#} minutes and was stopped");
            return;
        }

        if (outcome.OomKilled)
        {
            await FinishAsync(state, ShiftState.Failed, "the workbench ran out of memory");
            return;
        }

        if (!outcome.Files.TryGetValue(SandboxFiles.ResultJson, out var resultBytes))
        {
            var tail = Sanitise(scrubber.Scrub(outcome.StderrTail), 300);
            await FinishAsync(state, ShiftState.Failed, $"the workbench exited ({outcome.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "no code"}) without a result.json: {tail}");
            return;
        }

        var parsed = ParseResult(resultBytes, out var parseError);
        if (parsed is null)
        {
            await FinishAsync(state, ShiftState.Failed, $"result.json is not valid: {Sanitise(scrubber.Scrub(parseError ?? string.Empty), 300)}");
            return;
        }

        // The workbench is untrusted: its result must describe this shift and this base, or it is forged.
        if (parsed.ShiftId != sid || parsed.BaseSha != clone.BaseSha)
        {
            await EventAsync(shift, "result_mismatch", new { claimed_shift = Sanitise(parsed.ShiftId, 80), claimed_base = Sanitise(parsed.BaseSha, 80), recorded_base = clone.BaseSha });
            await FinishAsync(state, ShiftState.Failed, "result.json does not match this shift (its shift id or base_sha differs from what the Dispatcher recorded), so nothing was published");
            return;
        }

        await StoreSummaryAsync(shift, parsed, outcome, scrubber);

        if (parsed.RateLimited && parsed.Status != ShiftStatus.Changes)
        {
            await PauseAndRequeueAsync(state, parsed);
            return;
        }

        if (parsed.RateLimited)
        {
            await PauseAccountAsync(shift, parsed);
        }

        switch (parsed.Status)
        {
            case ShiftStatus.Failed:
                await FinishAsync(state, ShiftState.Failed, Sanitise(scrubber.Scrub(parsed.Reason ?? "the agent host reported a failure")));
                return;
            case ShiftStatus.NoChanges:
                await FinishAsync(state, ShiftState.Succeeded, Sanitise(scrubber.Scrub(parsed.Reason ?? "the agent made no changes")));
                return;
            case ShiftStatus.Changes:
                await PublishAsync(state, clone, resultBytes, outcome, scrubber, ct);
                return;
            default:
                await FinishAsync(state, ShiftState.Failed, "result.json has an unknown status");
                return;
        }
    }

    private async Task PublishAsync(RunState state, ClonedRepo clone, byte[] resultBytes, SandboxOutcome outcome, SecretScrubber scrubber, CancellationToken ct)
    {
        var shift = state.Shift;
        if (!outcome.Files.TryGetValue(SandboxFiles.ShiftBundle, out var bundle) || bundle.Length == 0)
        {
            var why = outcome.Truncated.Contains(SandboxFiles.ShiftBundle) ? "shift.bundle was larger than 50 MiB" : "there is no shift.bundle";
            await FinishAsync(state, ShiftState.Failed, $"the agent reported changes but {why}");
            return;
        }

        // Past this point the shift is being gated: a cancel no longer interrupts a publish.
        state.Committed = true;
        if (!await _queue.MarkGatingAsync(shift.Id, _dispatcherId, shift.Attempt, ct))
        {
            state.LeaseLost = true;
            LogLeaseLost(shift.ShiftId);
            return;
        }

        await EventAsync(shift, "gating", new { bundle_bytes = bundle.Length });
        var metadata = new PublishMetadata(shift.ShiftId, shift.Repo, shift.BaseRef, clone.BaseSha, shift.Issue, shift.Attempt);

        GateVerdict verdict;
        try
        {
            verdict = await PublishWithRetriesAsync(metadata, bundle, resultBytes, ct);
        }
        catch (GatekeeperException e)
        {
            await EventAsync(shift, "gate_unavailable", new { error = e.Message });
            await FinishAsync(state, ShiftState.Failed, $"the Gatekeeper could not decide: {Sanitise(e.Message)}");
            return;
        }

        await SaveArtifactsAsync(
            shift,
            new ArtifactWrite
            {
                Verdict = verdict.Accepted ? "accepted" : "refused",
                VerdictReasons = [.. verdict.Reasons.Take(ArtifactLimits.Reasons).Select(r => ArtifactText.CleanLine(scrubber.Scrub(r), ArtifactLimits.ReasonChars))],
                PrUrl = verdict.Accepted ? verdict.PrUrl : null,
            });

        if (verdict.Accepted)
        {
            await EventAsync(shift, "published", new { head_sha = verdict.HeadSha, pr_url = verdict.PrUrl });
            await FinishAsync(state, ShiftState.Succeeded, "a draft pull request was opened", verdict.PrUrl);
            return;
        }

        var reasons = Sanitise(scrubber.Scrub(string.Join("; ", verdict.Reasons)));
        await EventAsync(shift, "refused", new { reasons = verdict.Reasons.Select(r => Sanitise(scrubber.Scrub(r), 300)).ToList() });
        await FinishAsync(state, ShiftState.Failed, $"the Gatekeeper refused the changes: {reasons}");
    }

    private async Task<GateVerdict> PublishWithRetriesAsync(PublishMetadata metadata, byte[] bundle, byte[] result, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await _gate.PublishAsync(metadata, bundle, result, ct);
            }
            catch (GatekeeperException e) when (e.Retriable && attempt < _options.GateAttempts)
            {
                LogGateRetry(metadata.ShiftId, attempt, e.Message);
                await Task.Delay(_options.GateRetryDelay, ct);
            }
        }
    }

    private async Task PauseAndRequeueAsync(RunState state, ShiftResult result)
    {
        var shift = state.Shift;
        var until = await PauseAccountAsync(shift, result);
        if (await _queue.RequeueRateLimitedAsync(shift.Id, _dispatcherId, shift.Attempt, until))
        {
            await EventAsync(shift, "requeued_rate_limited", new { not_before = until });
        }
        else
        {
            state.LeaseLost = true;
            LogLeaseLost(shift.ShiftId);
        }
    }

    private async Task<DateTimeOffset> PauseAccountAsync(Shift shift, ShiftResult result)
    {
        var requested = DateTimeOffset.TryParse(result.RateLimitResetsAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var reset) && reset > DateTimeOffset.UtcNow
            ? reset
            : DateTimeOffset.UtcNow + _options.DefaultRateLimitPause;
        var until = await _queue.PauseAccountAsync(shift.Account, requested, $"rate limited by shift {shift.ShiftId}");
        LogPaused(shift.Account, until);
        await EventAsync(shift, "account_paused", new { account = shift.Account, until });
        return until;
    }

    private async Task StoreTranscriptAsync(Shift shift, SandboxOutcome outcome, SecretScrubber scrubber)
    {
        if (!outcome.Files.TryGetValue(SandboxFiles.TranscriptJsonl, out var bytes))
        {
            return;
        }

        var scrubbed = scrubber.Scrub(Encoding.UTF8.GetString(bytes));

        // The Api reads only the database, so the dashboard's copy is capped; the file on the Dispatcher's volume is whole.
        var (kept, cut) = ArtifactText.CapTranscript(scrubbed);
        await SaveArtifactsAsync(
            shift,
            new ArtifactWrite { Transcript = kept, TranscriptBytes = bytes.Length, TranscriptTruncated = cut || outcome.Truncated.Contains(SandboxFiles.TranscriptJsonl) });

        try
        {
            var directory = Path.Combine(_options.DataDir, "transcripts");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"{shift.ShiftId}-attempt{shift.Attempt}.jsonl");
            await File.WriteAllTextAsync(path, scrubbed);
            await EventAsync(shift, "transcript_stored", new { path, bytes = bytes.Length, truncated = outcome.Truncated.Contains(SandboxFiles.TranscriptJsonl) });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogTranscriptFailed(shift.ShiftId, e.GetType().Name);
        }
    }

    /// <summary>Kept whatever the outcome: a shift can still fail, or be refused by the Gatekeeper, after this.</summary>
    private async Task StorePatchAsync(Shift shift, SandboxOutcome outcome, SecretScrubber scrubber)
    {
        if (outcome.Truncated.Contains(SandboxFiles.ChangesPatch))
        {
            await EventAsync(shift, "patch_too_large", new { limit_bytes = SandboxFiles.ChangesPatchMax });
            return;
        }

        if (!outcome.Files.TryGetValue(SandboxFiles.ChangesPatch, out var patch))
        {
            return;
        }

        try
        {
            var path = await PatchStore.SaveAsync(_options.DataDir, shift.ShiftId, shift.Attempt, patch, scrubber);
            await EventAsync(shift, "patch_stored", new { path, bytes = patch.Length });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogPatchFailed(shift.ShiftId, e.GetType().Name);
        }
    }

    /// <summary>The agent's summary and the files its patch touched, for the dashboard. Both are untrusted text: scrubbed, cleaned and capped.</summary>
    private async Task StoreSummaryAsync(Shift shift, ShiftResult parsed, SandboxOutcome outcome, SecretScrubber scrubber)
    {
        PatchStats? changes = null;
        if (outcome.Files.TryGetValue(SandboxFiles.ChangesPatch, out var patch))
        {
            changes = PatchStat.Parse(scrubber.Scrub(Encoding.UTF8.GetString(patch)));
        }

        var summary = parsed.Summary is null ? null : ArtifactText.Clean(scrubber.Scrub(parsed.Summary), ArtifactLimits.SummaryChars);
        if (summary is not null || changes is not null)
        {
            await SaveArtifactsAsync(shift, new ArtifactWrite { Summary = summary, Changes = changes });
        }
    }

    private async Task SaveArtifactsAsync(Shift shift, ArtifactWrite write)
    {
        try
        {
            await _queue.SaveArtifactsAsync(shift.Id, shift.Attempt, write);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The dashboard's copy is a convenience; the shift's outcome does not depend on it.
            LogArtifactsFailed(e, shift.ShiftId);
        }
    }

    private SecretScrubber BuildScrubber(Dictionary<string, string> workbenchEnv)
    {
        var secrets = workbenchEnv.Values.ToList();

        // The Dispatcher's own secrets must never reach a transcript or an event either.
        foreach (var name in new[] { "NIGHTSHIFT_GITHUB_READ_TOKEN", "NIGHTSHIFT_GATE_KEY" })
        {
            if (_config.Credentials.TryGetValue(name, out var reference))
            {
                try
                {
                    secrets.Add(_credentials.Resolve(reference));
                }
                catch (CredentialException)
                {
                    // Not configured here: nothing to scrub.
                }
            }
        }

        return new SecretScrubber(secrets);
    }

    private static ShiftResult? ParseResult(byte[] bytes, out string? error)
    {
        error = null;
        try
        {
            var result = JsonSerializer.Deserialize<ShiftResult>(bytes, StrictResult);
            if (result is null)
            {
                error = "it is empty";
                return null;
            }

            if (result.ShiftId is null || result.Status is null || result.BaseSha is null || result.Adapter is null || result.Auth is null || result.Rehearsals is null)
            {
                error = "a required field is missing (shift_id, status, base_sha, rehearsals, adapter or auth)";
                return null;
            }

            if (result.Status is not (ShiftStatus.Changes or ShiftStatus.NoChanges or ShiftStatus.Failed))
            {
                error = "the status is not changes, no_changes or failed";
                return null;
            }

            return result;
        }
        catch (JsonException e)
        {
            error = e.Message;
            return null;
        }
    }

    private async Task HeartbeatLoopAsync(RunState state, CancellationTokenSource run, CancellationToken stop)
    {
        var shift = state.Shift;
        using var timer = new PeriodicTimer(_options.HeartbeatInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
            {
                try
                {
                    var result = await _queue.HeartbeatAsync(shift.Id, _dispatcherId, shift.Attempt, stop);
                    if (result == HeartbeatResult.LeaseLost)
                    {
                        state.LeaseLost = true;
                        LogLeaseLost(shift.ShiftId);
                        await StopRunAsync(shift, run);
                        return;
                    }

                    if (result == HeartbeatResult.CancelRequested && !state.Committed && !state.CancelRequested)
                    {
                        state.CancelRequested = true;
                        LogCancelRequested(shift.ShiftId);
                        await StopRunAsync(shift, run);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // A failed heartbeat is not a lost lease: try again at the next tick.
                    LogHeartbeatFailed(e, shift.ShiftId);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The shift ended.
        }
    }

    private async Task StopRunAsync(Shift shift, CancellationTokenSource run)
    {
        try
        {
            await _sandbox.CancelAsync(shift.ShiftId);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogHeartbeatFailed(e, shift.ShiftId);
        }

        await run.CancelAsync();
    }

    private async Task FinishAsync(RunState state, string finalState, string reason, string? prUrl = null)
    {
        var shift = state.Shift;
        var applied = await _queue.CompleteAsync(shift.Id, _dispatcherId, shift.Attempt, finalState, Sanitise(reason), prUrl);
        if (applied)
        {
            var shown = Sanitise(reason, 200);
            LogFinished(shift.ShiftId, finalState, shown);
            await EventAsync(shift, finalState, new { reason = Sanitise(reason), pr_url = prUrl });
        }
        else
        {
            state.LeaseLost = true;
            LogLeaseLost(shift.ShiftId);
        }
    }

    private async Task EventAsync(Shift shift, string kind, object data)
    {
        try
        {
            await _queue.AppendEventAsync(shift.Id, kind, JsonSerializer.Serialize(data));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogEventFailed(e, shift.ShiftId, kind);
        }
    }

    /// <summary>Makes untrusted or long text safe to store and show: no control characters, a length limit.</summary>
    internal static string Sanitise(string text, int limit = ReasonLimit)
    {
        var builder = new StringBuilder(Math.Min(text.Length, limit));
        foreach (var c in text)
        {
            if (builder.Length >= limit)
            {
                break;
            }

            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        return builder.ToString().Trim();
    }

    private sealed class RunState(Shift shift)
    {
        public Shift Shift { get; } = shift;

        public volatile bool LeaseLost;
        public volatile bool CancelRequested;
        public volatile bool Committed;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Shift {ShiftId} claimed ({Repo}#{Issue}, attempt {Attempt})")]
    private partial void LogClaimed(string shiftId, string repo, int issue, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Shift {ShiftId} finished as {State}: {Reason}")]
    private partial void LogFinished(string shiftId, string state, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shift {ShiftId} lost its lease; it is no longer this worker's and nothing more is written")]
    private partial void LogLeaseLost(string shiftId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Shift {ShiftId}: the owner asked for it to stop")]
    private partial void LogCancelRequested(string shiftId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Shift {ShiftId} interrupted by shutdown; the lease will expire and the shift will be requeued")]
    private partial void LogShuttingDown(string shiftId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Shift {ShiftId} failed unexpectedly")]
    private partial void LogUnexpected(Exception exception, string shiftId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Heartbeat for shift {ShiftId} failed; will retry")]
    private partial void LogHeartbeatFailed(Exception exception, string shiftId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not record event {Kind} for shift {ShiftId}")]
    private partial void LogEventFailed(Exception exception, string shiftId, string kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account {Account} paused until {Until}")]
    private partial void LogPaused(string account, DateTimeOffset until);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shift {ShiftId}: the Gatekeeper was not reachable (try {Attempt}): {Error}")]
    private partial void LogGateRetry(string shiftId, int attempt, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shift {ShiftId}: its artifacts could not be stored for the dashboard")]
    private partial void LogArtifactsFailed(Exception exception, string shiftId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shift {ShiftId}: the transcript could not be stored ({Error})")]
    private partial void LogTranscriptFailed(string shiftId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shift {ShiftId}: the patch could not be stored ({Error})")]
    private partial void LogPatchFailed(string shiftId, string error);
}
