using Cronos;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nightshift.Core.Config;
using Nightshift.Dispatcher.Readiness;
using Nightshift.Queue.Intake;

namespace Nightshift.Dispatcher.Intake;

/// <summary>Timing of the poller, bound from <c>Dispatcher:Poller</c>. The schedule itself is <c>poller.cron</c> in nightshift.yml.</summary>
public sealed class PollerOptions
{
    public const string Section = "Dispatcher:Poller";

    /// <summary>Each tick starts a random time after the cron instant, up to this long, so a fleet does not hit GitHub in step.</summary>
    public TimeSpan MaxJitter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>After a tick that failed, the next one waits this long extra, doubling per consecutive failure.</summary>
    public TimeSpan BackoffBase { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The extra wait never exceeds this.</summary>
    public TimeSpan BackoffMax { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>What one tick did. <see cref="Failed"/> counts repos that could not be listed and issues that could not be queued.</summary>
public sealed record PollResult(int Queued, int AlreadyQueued, int Skipped, int Failed)
{
    public bool Succeeded => Failed == 0;
}

/// <summary>
/// The fallback intake (design, "Intake"): on each <c>poller.cron</c> tick, lists the open issues labelled
/// <c>nightshift:ready</c> in every allow-listed repo and queues them through the same <see cref="IntakeService"/> as the
/// webhook and the CLI. It lives in the Dispatcher because the Dispatcher holds the read token; the Api never does.
/// <para>
/// Ticks never overlap (one loop), a failed tick backs off, and an empty allow-list turns it off. It reads only issue
/// numbers and label event ids: no title or body is fetched, stored or used. An issue whose label event is not among the
/// last 20 is skipped, because the Dispatcher would skip it at claim time too (nobody can be said to have approved it).
/// </para>
/// </summary>
public sealed partial class IssuePoller : BackgroundService
{
    private readonly PlatformConfig _config;
    private readonly IReadyIssueLister _lister;
    private readonly IntakeService _intake;
    private readonly string _label;
    private readonly PollerOptions _options;
    private readonly TimeProvider _time;
    private readonly Func<double> _random;
    private readonly ILogger<IssuePoller> _log;

    public IssuePoller(
        PlatformConfig config,
        IReadyIssueLister lister,
        IntakeService intake,
        DispatcherOptions dispatcher,
        PollerOptions options,
        TimeProvider time,
        Func<double> random,
        ILogger<IssuePoller> log)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(lister);
        ArgumentNullException.ThrowIfNull(intake);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(random);
        ArgumentNullException.ThrowIfNull(log);
        _config = config;
        _lister = lister;
        _intake = intake;
        _label = dispatcher.ReadyLabel;
        _options = options;
        _time = time;
        _random = random;
        _log = log;
    }

    /// <summary>How long to wait before the tick that follows <paramref name="consecutiveFailures"/> failed ones (0 for none).</summary>
    public TimeSpan Backoff(int consecutiveFailures)
    {
        if (consecutiveFailures <= 0)
        {
            return TimeSpan.Zero;
        }

        var factor = Math.Pow(2, Math.Min(consecutiveFailures - 1, 20));
        var seconds = Math.Min(_options.BackoffBase.TotalSeconds * factor, _options.BackoffMax.TotalSeconds);
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>The time of the next tick after <paramref name="now"/>, jitter included, or null if the schedule has no further instant.</summary>
    public DateTimeOffset? NextTick(DateTimeOffset now, int consecutiveFailures)
    {
        var cron = CronExpression.Parse(_config.Poller.Cron, CronFormat.Standard);
        if (cron.GetNextOccurrence(now, TimeZoneInfo.Utc) is not { } next)
        {
            return null;
        }

        var jitter = TimeSpan.FromSeconds(Math.Clamp(_random(), 0, 1) * _options.MaxJitter.TotalSeconds);
        return next + jitter + Backoff(consecutiveFailures);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_config.Poller.Repos.Count == 0)
        {
            LogOff(_log);
            return;
        }

        LogOn(_log, _config.Poller.Repos.Count, _config.Poller.Cron);
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = _time.GetUtcNow();
            if (NextTick(now, failures) is not { } due)
            {
                LogNoMoreTicks(_log);
                return;
            }

            try
            {
                await Task.Delay(due - now, _time, stoppingToken);
                var result = await TickAsync(stoppingToken);
                failures = result.Succeeded ? 0 : failures + 1;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>One pass over the allow-list. A repo that fails does not stop the others. Public so tests can drive it without a clock.</summary>
    public async Task<PollResult> TickAsync(CancellationToken cancellationToken)
    {
        int queued = 0, already = 0, skipped = 0, failed = 0;
        foreach (var repo in _config.Poller.Repos)
        {
            IReadOnlyList<ReadyIssue> issues;
            try
            {
                issues = await _lister.ListReadyAsync(repo.Name, _label, cancellationToken);
            }
            catch (IssueReadException e)
            {
                LogListFailed(_log, repo.Name, e.Message);
                failed++;
                continue;
            }

            foreach (var issue in issues)
            {
                if (issue.IsPullRequest)
                {
                    skipped++;
                    continue;
                }

                if (string.IsNullOrEmpty(issue.LabelEventId))
                {
                    LogNoLabelEvent(_log, repo.Name, issue.Number);
                    skipped++;
                    continue;
                }

                IntakeResult result;
                try
                {
                    result = await _intake.SubmitAsync(new IntakeRequest(repo.Name, issue.Number, "poller", issue.LabelEventId), cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // The database is the likely cause; say what failed, not the message (a connection error can echo its string).
                    LogEnqueueFailed(_log, repo.Name, issue.Number, e.GetType().Name);
                    failed++;
                    continue;
                }

                switch (result)
                {
                    case IntakeQueued q:
                        queued++;
                        LogQueued(_log, repo.Name, issue.Number, q.Id);
                        break;
                    case IntakeAlreadyQueued:
                        already++;
                        break;
                    case IntakeRefused refused:
                        skipped++;
                        LogRefused(_log, repo.Name, issue.Number, refused.Reason);
                        break;
                    default:
                        break;
                }
            }
        }

        LogTick(_log, queued, already, skipped, failed);
        return new PollResult(queued, already, skipped, failed);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The poller is off: poller.repos is empty")]
    private static partial void LogOff(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "The poller is on for {Repos} repo(s), cron \"{Cron}\" (UTC)")]
    private static partial void LogOn(ILogger logger, int repos, string cron);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The poller's schedule has no further instant; it stops")]
    private static partial void LogNoMoreTicks(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Poller: could not list {Repo}: {Error}")]
    private static partial void LogListFailed(ILogger logger, string repo, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Poller: {Repo}#{Issue} has the ready label but no label event among the last 20, so it is skipped (re-apply the label)")]
    private static partial void LogNoLabelEvent(ILogger logger, string repo, int issue);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Poller: could not queue {Repo}#{Issue} ({Error})")]
    private static partial void LogEnqueueFailed(ILogger logger, string repo, int issue, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Poller: queued {Repo}#{Issue} as shift {ShiftId}")]
    private static partial void LogQueued(ILogger logger, string repo, int issue, Guid shiftId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Poller: refused {Repo}#{Issue}: {Reason}")]
    private static partial void LogRefused(ILogger logger, string repo, int issue, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Poller tick: {Queued} queued, {Already} already queued, {Skipped} skipped, {Failed} failed")]
    private static partial void LogTick(ILogger logger, int queued, int already, int skipped, int failed);
}
