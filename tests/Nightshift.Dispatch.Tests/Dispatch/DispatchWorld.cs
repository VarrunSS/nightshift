using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nightshift.Core;
using Nightshift.Core.Config;
using Nightshift.Core.Credentials;
using Nightshift.Dispatcher;
using Nightshift.Dispatcher.Cloning;
using Nightshift.Dispatcher.Gate;
using Nightshift.Dispatcher.Readiness;
using Nightshift.Queue;
using Nightshift.Sandbox;

namespace Nightshift.Dispatch.Tests.Dispatch;

internal sealed class FakeIssues : IIssueReader
{
    public static readonly DateTimeOffset LabelledAt = DateTimeOffset.UtcNow.AddHours(-1);

    public Func<string, int, IssueSnapshot> Respond { get; set; } = (_, _) => Ready();

    public int Reads;

    public static IssueSnapshot Ready() => new("OPEN", false, ["nightshift:ready"], "Add a greeting", "Please add a greeting.", "alice", null, LabelledAt, "LE_1");

    public Task<IssueSnapshot> ReadAsync(string repo, int number, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Reads);
        return Task.FromResult(Respond(repo, number));
    }
}

internal sealed class FakeGate : IGatekeeperClient
{
    public List<(PublishMetadata Metadata, byte[] Bundle, byte[] Result)> Calls { get; } = [];

    public Dictionary<(string, int), GateVerdict> Stored { get; } = [];

    public Func<int, GateVerdict> Decide { get; set; } = _ => new GateVerdict(GateVerdictKind.Accepted, [], "headsha", "https://github.com/owner/app/pull/7");

    public Task<GateVerdict> PublishAsync(PublishMetadata metadata, ReadOnlyMemory<byte> bundle, ReadOnlyMemory<byte> result, CancellationToken cancellationToken)
    {
        lock (Calls)
        {
            Calls.Add((metadata, bundle.ToArray(), result.ToArray()));
            return Task.FromResult(Decide(Calls.Count));
        }
    }

    public Task<GateVerdict?> GetVerdictAsync(string shiftId, int attempt, CancellationToken cancellationToken) =>
        Task.FromResult(Stored.TryGetValue((shiftId, attempt), out var verdict) ? verdict : null);
}

/// <summary>Everything an end-to-end test needs: a migrated database, a local git "remote", and fakes for GitHub, the sandbox and the Gatekeeper.</summary>
internal sealed class DispatchWorld : IAsyncDisposable
{
    public const string OAuthToken = "oauth-token-secret-value-123";
    private const string Digest = "sha256:bdf57e528e45e4433820e045b29b4597825a1c9e38353532d90a01445013f82e";

    private DispatchWorld(QueueDb db, TestRemote remote, PlatformConfig config, string dataDir)
    {
        Db = db;
        Remote = remote;
        Config = config;
        DataDir = dataDir;
        Options = new DispatcherOptions
        {
            DataDir = dataDir,
            PollInterval = TimeSpan.FromMilliseconds(40),
            HeartbeatInterval = TimeSpan.FromMilliseconds(100),
            ReapInterval = TimeSpan.FromHours(1),
            GateRetryDelay = TimeSpan.FromMilliseconds(10),
        };
        Resolver = new CredentialResolver(name => name switch
        {
            "CLAUDE_CODE_OAUTH_TOKEN" => OAuthToken,
            "NIGHTSHIFT_GITHUB_READ_TOKEN" => "ghs_read_token_value_123",
            "NIGHTSHIFT_GATE_KEY" => "gate-key-value-123456",
            _ => null,
        });
        CloneRoot = Path.Combine(dataDir, "clones");
        Processor = new ShiftProcessor(
            db.Queue,
            Sandbox,
            Issues,
            new GitCloner(remote.BaseUrl, CloneRoot),
            Gate,
            config,
            Resolver,
            Options,
            "test-dispatcher",
            NullLogger<ShiftProcessor>.Instance);
        Service = new DispatcherService(db.Queue, Processor, Gate, config, Options, "test-dispatcher", NullLogger<DispatcherService>.Instance);
    }

    public QueueDb Db { get; }

    public TestRemote Remote { get; }

    public PlatformConfig Config { get; }

    public string DataDir { get; }

    public string CloneRoot { get; }

    public DispatcherOptions Options { get; }

    public CredentialResolver Resolver { get; }

    public FakeSandbox Sandbox { get; } = new();

    public FakeIssues Issues { get; } = new();

    public FakeGate Gate { get; } = new();

    public ShiftProcessor Processor { get; }

    public DispatcherService Service { get; }

    public ShiftQueue Queue => Db.Queue;

    public static string ConfigYaml(string trust, string image) => $$"""
        limits: {global: 2, per_repo: 1, per_account: 1}
        poller:
          repos:
            - name: owner/app
              trust: {{trust}}
        credentials:
          CLAUDE_CODE_OAUTH_TOKEN: env:CLAUDE_CODE_OAUTH_TOKEN
          NIGHTSHIFT_GITHUB_READ_TOKEN: env:NIGHTSHIFT_GITHUB_READ_TOKEN
          NIGHTSHIFT_GATE_KEY: env:NIGHTSHIFT_GATE_KEY
        workbenches:
          claude:
            agent: claude-code
            auth: subscription
            credentials: [CLAUDE_CODE_OAUTH_TOKEN]
            image: {{image}}
            memory: 1GiB
            cpus: 1
            pids: 64
            workspace: 256MiB
            timeout: 5m
        """;

    public static async Task<DispatchWorld> CreateAsync(
        PostgresFixture postgres,
        string trust = "sandbox",
        string? image = null,
        int extraCommits = 0)
    {
        var db = await postgres.CreateDatabaseAsync();
        var remote = await TestRemote.CreateAsync(extraCommits: extraCommits);
        var dataDir = Path.Combine(Path.GetTempPath(), $"ns-data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        var config = PlatformConfig.Parse(ConfigYaml(trust, image ?? $"wb@{Digest}"));
        return new DispatchWorld(db, remote, config, dataDir);
    }

    public async Task<Guid> EnqueueAsync(int issue = 1, string workbench = "claude") =>
        Assert.IsType<Enqueued>(await Queue.EnqueueAsync(new EnqueueRequest("owner/app", issue, "CLAUDE_CODE_OAUTH_TOKEN", workbench, "test", "main", $"LE_{issue}"))).Id;

    public async Task<Shift> WaitForAsync(Guid id, Func<Shift, bool> done, int seconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var shift = (await Queue.GetAsync(id))!;
            if (done(shift))
            {
                return shift;
            }

            if (DateTime.UtcNow > deadline)
            {
                var events = string.Join(", ", (await Queue.ListEventsAsync(id)).Select(e => e.Kind));
                throw new TimeoutException($"shift stayed {shift.State} ({shift.Reason}); events: {events}");
            }

            await Task.Delay(50);
        }
    }

    public Task<Shift> WaitFinalAsync(Guid id) => WaitForAsync(id, s => ShiftState.IsFinal(s.State));

    public async Task<IReadOnlyList<string>> EventKindsAsync(Guid id) => [.. (await Queue.ListEventsAsync(id)).Select(e => e.Kind)];

    /// <summary>The script of a workbench that did its job: a real commit on a branch at the base, as a real bundle.</summary>
    public async Task<SandboxOutcome> ProduceChangesAsync(SandboxRequest request, string? forgedBase = null, bool rateLimited = false, string summary = "added a greeting", string? transcript = null)
    {
        var baseSha = request.Checkout.BaseSha;
        var work = Path.Combine(DataDir, $"agent-{Guid.NewGuid():N}");
        var branch = $"nightshift/{request.ShiftId}";
        await TestGit.RunAsync(null, "clone", request.Checkout.BareRepoPath, work);
        await TestGit.RunAsync(work, "checkout", "-b", branch, baseSha);
        await File.WriteAllTextAsync(Path.Combine(work, "GREETING.md"), "hello\n");
        await TestGit.RunAsync(work, "add", "-A");
        await TestGit.RunAsync(work, "commit", "-m", "Add a greeting");
        var head = await TestGit.RunAsync(work, "rev-parse", "HEAD");
        var bundlePath = Path.Combine(DataDir, $"{request.ShiftId}.bundle");
        await TestGit.RunAsync(work, "bundle", "create", bundlePath, $"refs/heads/{branch}", $"^{baseSha}");

        var result = new ShiftResult(
            request.ShiftId,
            rateLimited ? ShiftStatus.Failed : ShiftStatus.Changes,
            rateLimited ? "rate limited" : null,
            forgedBase ?? baseSha,
            rateLimited ? null : head,
            rateLimited ? 0 : 1,
            summary,
            [new RehearsalAttempt(1, true)],
            rateLimited,
            rateLimited ? DateTimeOffset.UtcNow.AddHours(2).ToString("O") : null,
            "claude-code",
            "subscription");
        transcript ??= $"{{\"type\":\"text\",\"text\":\"my token is {OAuthToken}\"}}\n";
        var patch = await TestGit.RunAsync(work, "format-patch", "--stdout", "--binary", $"{baseSha}..refs/heads/{branch}");
        return FakeSandbox.WithFiles(
            rateLimited ? 1 : 0,
            (SandboxFiles.ResultJson, JsonSerializer.SerializeToUtf8Bytes(result, ShiftJson.Options)),
            (SandboxFiles.ShiftBundle, await File.ReadAllBytesAsync(bundlePath)),
            (SandboxFiles.TranscriptJsonl, Encoding.UTF8.GetBytes(transcript)),
            (SandboxFiles.ChangesPatch, Encoding.UTF8.GetBytes(patch)));
    }

    public static SandboxOutcome ResultOnly(SandboxRequest request, string status, string? reason = null)
    {
        var result = new ShiftResult(request.ShiftId, status, reason, request.Checkout.BaseSha, null, 0, null, [], false, null, "claude-code", "subscription");
        return FakeSandbox.WithFiles(status == ShiftStatus.Failed ? 1 : 0, (SandboxFiles.ResultJson, JsonSerializer.SerializeToUtf8Bytes(result, ShiftJson.Options)));
    }

    public async ValueTask DisposeAsync()
    {
        await Service.StopAsync(CancellationToken.None);
        await Db.DisposeAsync();
        Remote.Dispose();
        try
        {
            foreach (var file in Directory.EnumerateFiles(DataDir, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(DataDir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not worth failing a test.
        }
    }
}
