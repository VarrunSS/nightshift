using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nightshift.Core.Config;
using Nightshift.Dispatch.Tests.Api;
using Nightshift.Dispatcher;
using Nightshift.Dispatcher.Intake;
using Nightshift.Dispatcher.Readiness;
using Nightshift.Queue;
using Nightshift.Queue.Intake;

namespace Nightshift.Dispatch.Tests.Intake;

internal sealed class FakeGitHub : IReadyIssueLister
{
    public Dictionary<string, List<ReadyIssue>> Issues { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> Failing { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(string Repo, string Label)> Calls { get; } = [];

    public TaskCompletionSource? Gate { get; set; }

    public int Running;

    public int MaxRunning;

    public async Task<IReadOnlyList<ReadyIssue>> ListReadyAsync(string repo, string label, CancellationToken cancellationToken)
    {
        var now = Interlocked.Increment(ref Running);
        MaxRunning = Math.Max(MaxRunning, now);
        try
        {
            lock (Calls)
            {
                Calls.Add((repo, label));
            }

            if (Gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            if (Failing.Contains(repo))
            {
                throw new IssueReadException("GitHub answered HTTP 502 for the issue listing");
            }

            return Issues.TryGetValue(repo, out var list) ? list : [];
        }
        finally
        {
            Interlocked.Decrement(ref Running);
        }
    }
}

public sealed class IssuePollerTests
{
    private const string TwoRepos = """
        limits: {global: 2, per_repo: 1, per_account: 1}
        poller:
          cron: "*/5 * * * *"
          repos:
            - name: owner/one
              workbench: smoke
            - name: owner/two
              workbench: smoke
              base: develop
        credentials: {}
        workbenches:
          smoke:
            agent: none
            image: busybox:1.37.0@sha256:bdf57e528e45e4433820e045b29b4597825a1c9e38353532d90a01445013f82e
            memory: 64MiB
            cpus: 1
            pids: 64
            workspace: 16MiB
            timeout: 1m
            internal: true
        """;

    private static readonly DateTimeOffset Start = new(2026, 12, 4, 10, 0, 30, TimeSpan.Zero);

    private readonly FakeGitHub _github = new();
    private readonly FakeEnqueuer _queue = new();
    private readonly FakeTimeProvider _clock = new(Start);

    private IssuePoller Poller(string? yaml = null, double jitter = 0.5, PollerOptions? options = null)
    {
        var config = PlatformConfig.Parse(yaml ?? TwoRepos);
        return new IssuePoller(
            config,
            _github,
            new IntakeService(config, _queue),
            new DispatcherOptions(),
            options ?? new PollerOptions(),
            _clock,
            () => jitter,
            NullLogger<IssuePoller>.Instance);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("the condition was not met");
            }

            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task ATickQueuesEveryReadyIssueOfEveryAllowListedRepoWithTheLabelEventAndTheRepoSettings()
    {
        _github.Issues["owner/one"] = [new ReadyIssue(1, false, "LE_a"), new ReadyIssue(2, false, "LE_b")];
        _github.Issues["owner/two"] = [new ReadyIssue(9, false, "LE_c")];

        var result = await Poller().TickAsync(CancellationToken.None);

        Assert.Equal(new PollResult(3, 0, 0, 0), result);
        Assert.Equal(
            [("owner/one", 1, "LE_a", "main"), ("owner/one", 2, "LE_b", "main"), ("owner/two", 9, "LE_c", "develop")],
            _queue.Requests.Select(r => (r.Repo, r.Issue, r.LabelEventId!, r.BaseRef)));
        Assert.All(_queue.Requests, r => Assert.Equal("poller", r.Source));
        Assert.All(_github.Calls, c => Assert.Equal("nightshift:ready", c.Label));
    }

    [Fact]
    public async Task PullRequestsAndIssuesWithoutALabelEventAreSkipped()
    {
        _github.Issues["owner/one"] = [new ReadyIssue(1, true, "LE_pr"), new ReadyIssue(2, false, null), new ReadyIssue(3, false, "LE_ok")];

        var result = await Poller().TickAsync(CancellationToken.None);

        Assert.Equal(new PollResult(1, 0, 2, 0), result);
        Assert.Equal(3, Assert.Single(_queue.Requests).Issue);
    }

    [Fact]
    public async Task AnIssueThatIsAlreadyQueuedIsCountedAndNotAnError()
    {
        _github.Issues["owner/one"] = [new ReadyIssue(1, false, "LE_a")];
        _queue.Respond = _ => new Duplicate(Guid.NewGuid(), "a shift for this issue is already queued or running");

        var result = await Poller().TickAsync(CancellationToken.None);

        Assert.Equal(new PollResult(0, 1, 0, 0), result);
        Assert.True(result.Succeeded);
    }

    [Fact]
    public async Task ARepoThatCannotBeListedFailsTheTickButTheOthersAreStillQueued()
    {
        _github.Failing.Add("owner/one");
        _github.Issues["owner/two"] = [new ReadyIssue(4, false, "LE_x")];

        var result = await Poller().TickAsync(CancellationToken.None);

        Assert.Equal(new PollResult(1, 0, 0, 1), result);
        Assert.False(result.Succeeded);
        Assert.Equal("owner/two", Assert.Single(_queue.Requests).Repo);
    }

    [Fact]
    public async Task AQueueFailureIsCountedNotThrown()
    {
        _github.Issues["owner/one"] = [new ReadyIssue(1, false, "LE_a")];
        _queue.Throw = new InvalidOperationException("Host=db;Password=hunter2");

        var result = await Poller().TickAsync(CancellationToken.None);

        Assert.Equal(new PollResult(0, 0, 0, 1), result);
    }

    [Fact]
    public async Task WithNoReposThePollerIsOffAndNeverCallsGitHub()
    {
        var empty = Poller(EmptyYaml());
        await empty.StartAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromHours(2));
        await Task.Delay(50);
        await empty.StopAsync(CancellationToken.None);

        Assert.Empty(_github.Calls);
        Assert.Empty(_queue.Requests);
    }

    private static string EmptyYaml()
    {
        var start = TwoRepos.IndexOf("  repos:", StringComparison.Ordinal);
        var end = TwoRepos.IndexOf("credentials:", StringComparison.Ordinal);
        return TwoRepos[..start] + "  repos: []\n" + TwoRepos[end..];
    }

    [Fact]
    public void TheNextTickIsTheNextCronInstantPlusJitter()
    {
        var poller = Poller(jitter: 0.5);

        // 10:00:30 -> the next */5 instant is 10:05:00, plus half of the 30 s maximum jitter.
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 10, 5, 15, TimeSpan.Zero), poller.NextTick(Start, 0));
        // On an instant, the next one is five minutes on, not the same one again.
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 10, 10, 15, TimeSpan.Zero), poller.NextTick(new DateTimeOffset(2026, 12, 4, 10, 5, 0, TimeSpan.Zero), 0));
    }

    [Fact]
    public void JitterIsBetweenZeroAndTheConfiguredMaximum()
    {
        var instant = new DateTimeOffset(2026, 12, 4, 10, 5, 0, TimeSpan.Zero);

        Assert.Equal(instant, Poller(jitter: 0).NextTick(Start, 0));
        Assert.Equal(instant.AddSeconds(30), Poller(jitter: 1).NextTick(Start, 0));
        Assert.Equal(instant.AddSeconds(30), Poller(jitter: 7).NextTick(Start, 0));
        Assert.Equal(instant, Poller(jitter: -3).NextTick(Start, 0));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(3, 120)]
    [InlineData(6, 900)]
    [InlineData(50, 900)]
    public void AFailedTickBacksOffExponentiallyUpToTheCap(int failures, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), Poller().Backoff(failures));
        Assert.Equal(Poller(jitter: 0).NextTick(Start, 0)!.Value.AddSeconds(seconds), Poller(jitter: 0).NextTick(Start, failures));
    }

    [Fact]
    public async Task TheLoopTicksAtTheCronInstantAndNotBefore()
    {
        _github.Issues["owner/one"] = [new ReadyIssue(1, false, "LE_a")];
        var poller = Poller(jitter: 0.5);
        await poller.StartAsync(CancellationToken.None);
        await Task.Delay(50);

        _clock.Advance(TimeSpan.FromSeconds(4 * 60) + TimeSpan.FromSeconds(44)); // 10:05:14, a second before the tick
        await Task.Delay(100);
        Assert.Empty(_github.Calls);

        _clock.Advance(TimeSpan.FromSeconds(2)); // 10:05:16
        await UntilAsync(() => _github.Calls.Count == 2);
        Assert.Equal(["owner/one", "owner/two"], _github.Calls.Select(c => c.Repo));
        await poller.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AFailedTickDelaysTheNextOneByTheBackoff()
    {
        _github.Failing.Add("owner/one");
        _github.Failing.Add("owner/two");
        var poller = Poller(jitter: 0);
        await poller.StartAsync(CancellationToken.None);
        await Task.Delay(50);
        _clock.Advance(TimeSpan.FromSeconds(270)); // 10:05:00, the first tick
        await UntilAsync(() => _github.Calls.Count == 2);
        await Task.Delay(100);

        // The next cron instant is 10:10:00; one failure adds 30 s, so nothing happens at 10:10:00.
        _clock.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(100);
        Assert.Equal(2, _github.Calls.Count);

        _clock.Advance(TimeSpan.FromSeconds(31));
        await UntilAsync(() => _github.Calls.Count == 4);
        await poller.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TicksNeverOverlapWhileOneIsStillRunningTheSchedulePassesIt()
    {
        _github.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var poller = Poller(jitter: 0);
        await poller.StartAsync(CancellationToken.None);
        await Task.Delay(50);
        _clock.Advance(TimeSpan.FromSeconds(270)); // 10:05:00
        await UntilAsync(() => _github.Calls.Count == 1);

        // Three more cron instants pass while the first tick is stuck on GitHub.
        _clock.Advance(TimeSpan.FromMinutes(16));
        await Task.Delay(150);
        Assert.Single(_github.Calls);
        Assert.Equal(1, _github.MaxRunning);

        _github.Gate.SetResult();
        await UntilAsync(() => _github.Calls.Count == 2); // the second repo of the same tick
        await Task.Delay(100);
        Assert.Equal(1, _github.MaxRunning);
        Assert.Equal(2, _github.Calls.Count);

        // The loop then waits for the next instant after now, not for the ones it missed.
        _clock.Advance(TimeSpan.FromMinutes(5));
        await UntilAsync(() => _github.Calls.Count == 4);
        await poller.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StoppingCancelsAWaitingPollerCleanly()
    {
        var poller = Poller();
        await poller.StartAsync(CancellationToken.None);
        await Task.Delay(50);

        await poller.StopAsync(CancellationToken.None);

        Assert.Empty(_github.Calls);
    }
}
