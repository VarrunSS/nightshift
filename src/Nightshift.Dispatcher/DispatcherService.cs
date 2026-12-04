using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nightshift.Core.Config;
using Nightshift.Dispatcher.Gate;
using Nightshift.Queue;

namespace Nightshift.Dispatcher;

/// <summary>
/// The Dispatcher loop: <c>limits.global</c> claim loops and one reaper. A claim loop asks the queue for work
/// (every 2 s when idle) and runs each shift to its end with <see cref="ShiftProcessor"/>.
/// </summary>
public sealed partial class DispatcherService : BackgroundService
{
    private readonly ShiftQueue _queue;
    private readonly ShiftProcessor _processor;
    private readonly IGatekeeperClient _gate;
    private readonly PlatformConfig _config;
    private readonly DispatcherOptions _options;
    private readonly string _dispatcherId;
    private readonly ILogger<DispatcherService> _log;

    public DispatcherService(
        ShiftQueue queue,
        ShiftProcessor processor,
        IGatekeeperClient gate,
        PlatformConfig config,
        DispatcherOptions options,
        string dispatcherId,
        ILogger<DispatcherService> log)
    {
        _queue = queue;
        _processor = processor;
        _gate = gate;
        _config = config;
        _options = options;
        _dispatcherId = dispatcherId;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogStarted(_dispatcherId, _config.Limits.Global);
        var loops = Enumerable.Range(0, _config.Limits.Global).Select(_ => ClaimLoopAsync(stoppingToken)).ToList();
        loops.Add(ReaperLoopAsync(stoppingToken));
        try
        {
            await Task.WhenAll(loops);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    private async Task ClaimLoopAsync(CancellationToken stop)
    {
        var caps = new ClaimCaps(_config.Limits.Global, _config.Limits.PerRepo, _config.Limits.PerAccount);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var shift = await _queue.ClaimAsync(_dispatcherId, caps, stop);
                if (shift is null)
                {
                    await Task.Delay(_options.PollInterval, stop);
                    continue;
                }

                await _processor.ProcessAsync(shift, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                LogLoopError(e);
                await DelayQuietlyAsync(_options.PollInterval, stop);
            }
        }
    }

    private async Task ReaperLoopAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await ReapOnceAsync(stop);
                await Task.Delay(_options.ReapInterval, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                LogLoopError(e);
                await DelayQuietlyAsync(_options.ReapInterval, stop);
            }
        }
    }

    /// <summary>One pass of the reaper. Public so tests can run it without waiting a minute.</summary>
    public async Task ReapOnceAsync(CancellationToken cancellationToken)
    {
        var reaped = await _queue.ReapExpiredLeasesAsync(_options.MaxAttempts, cancellationToken);
        foreach (var shift in reaped)
        {
            LogReaped(shift.ShiftId, shift.Attempt, shift.Outcome.ToString());
            await EventAsync(shift, "lease_expired", new { attempt = shift.Attempt, outcome = shift.Outcome.ToString() });
            if (shift.NeedsVerdict)
            {
                await SettleFromGatekeeperAsync(shift, cancellationToken);
            }
        }
    }

    // A shift that was already with the Gatekeeper must not be run again if the Gatekeeper decided.
    private async Task SettleFromGatekeeperAsync(ReapedShift shift, CancellationToken ct)
    {
        GateVerdict? verdict;
        try
        {
            verdict = await _gate.GetVerdictAsync(shift.ShiftId, shift.Attempt, ct);
        }
        catch (GatekeeperException e)
        {
            // Leave it expired; the next pass asks again.
            LogGateUnavailable(shift.ShiftId, e.Message);
            return;
        }

        if (verdict is null)
        {
            var outcome = await _queue.RequeueReapedAsync(shift.Id, shift.Attempt, _options.MaxAttempts, ct);
            var what = outcome?.ToString() ?? "unchanged";
            LogRequeued(shift.ShiftId, what);
        }
        else if (verdict.Accepted)
        {
            await _queue.ResolveReapedAsync(shift.Id, shift.Attempt, ShiftState.Succeeded, "a draft pull request was opened (settled from the Gatekeeper's verdict)", verdict.PrUrl, ct);
        }
        else
        {
            var reasons = ShiftProcessor.Sanitise(string.Join("; ", verdict.Reasons));
            await _queue.ResolveReapedAsync(shift.Id, shift.Attempt, ShiftState.Failed, $"the Gatekeeper refused the changes: {reasons}", null, ct);
        }
    }

    private async Task EventAsync(ReapedShift shift, string kind, object data)
    {
        try
        {
            await _queue.AppendEventAsync(shift.Id, kind, System.Text.Json.JsonSerializer.Serialize(data));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LogLoopError(e);
        }
    }

    private static async Task DelayQuietlyAsync(TimeSpan delay, CancellationToken stop)
    {
        try
        {
            await Task.Delay(delay, stop);
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Dispatcher {DispatcherId} started with {Loops} claim loop(s)")]
    private partial void LogStarted(string dispatcherId, int loops);

    [LoggerMessage(Level = LogLevel.Error, Message = "The Dispatcher loop hit an error and will retry")]
    private partial void LogLoopError(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shift {ShiftId} (attempt {Attempt}) lost its lease: {Outcome}")]
    private partial void LogReaped(string shiftId, int attempt, string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shift {ShiftId}: the Gatekeeper could not be asked for its verdict: {Error}")]
    private partial void LogGateUnavailable(string shiftId, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Shift {ShiftId} had no Gatekeeper verdict: {Outcome}")]
    private partial void LogRequeued(string shiftId, string outcome);
}
