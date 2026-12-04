// A host for the dashboard's Playwright test (dashboard/e2e). It starts Postgres in a container, runs the real Api (the
// real guard, REST, SSE and the built Angular files) on it, and opens a small control listener so the test can change the
// queue directly, the way the Dispatcher would. Everything it uses is generated for the run: no real token, no GitHub.
//
//   dotnet run --project tests/Nightshift.E2eHost -- --pages dashboard/dist/dashboard/browser
//
// It prints one line, `READY {json}`, when it is up, and stops when its standard input closes (the test's parent went away).
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nightshift.Api;
using Nightshift.Queue;
using Nightshift.Queue.Artifacts;
using Testcontainers.PostgreSql;

const string Image = "postgres:17@sha256:97fb53376be3e4fb1a8a61421daa69dcc3bf2fa39bda3259f5245f9a455af1a9";
const string Digest = "sha256:bdf57e528e45e4433820e045b29b4597825a1c9e38353532d90a01445013f82e";

var pages = ArgValue("--pages") ?? throw new InvalidOperationException("--pages <the built dashboard directory> is required");
pages = Path.GetFullPath(pages);
if (!File.Exists(Path.Combine(pages, "index.html")))
{
    throw new InvalidOperationException($"{pages} has no index.html: build the dashboard first (npx task build-dashboard)");
}

var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
var webhookSecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
var work = Path.Combine(Path.GetTempPath(), "ns-e2e-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(work);
var configPath = Path.Combine(work, "nightshift.yml");
await File.WriteAllTextAsync(configPath, $$"""
    limits: {global: 2, per_repo: 1, per_account: 1}
    poller:
      repos:
        - name: owner/app
    credentials:
      CLAUDE_CODE_OAUTH_TOKEN: env:CLAUDE_CODE_OAUTH_TOKEN
      NIGHTSHIFT_WEBHOOK_SECRET: env:NIGHTSHIFT_WEBHOOK_SECRET
      NIGHTSHIFT_DASHBOARD_TOKEN: env:NIGHTSHIFT_DASHBOARD_TOKEN
    workbenches:
      claude:
        agent: claude-code
        auth: subscription
        credentials: [CLAUDE_CODE_OAUTH_TOKEN]
        image: wb@{{Digest}}
        memory: 1GiB
        cpus: 1
        pids: 64
        workspace: 256MiB
        timeout: 5m
    """);

await using var postgres = new PostgreSqlBuilder(Image).Build();
await postgres.StartAsync();
var dashboardPort = FreePort();
var webhookPort = FreePort();

var api = ApiHost.Build(
    [],
    builder =>
    {
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Api:ConfigPath"] = configPath,
            ["Api:DashboardDir"] = pages,
            ["Api:DashboardPort"] = dashboardPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Api:WebhookPort"] = webhookPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Api:BindAddress"] = "127.0.0.1",
            ["NIGHTSHIFT_DB"] = postgres.GetConnectionString(),
            ["NIGHTSHIFT_DASHBOARD_TOKEN"] = token,
            ["NIGHTSHIFT_WEBHOOK_SECRET"] = webhookSecret,
            ["CLAUDE_CODE_OAUTH_TOKEN"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24)),
        });
    });
await api.StartAsync();
var queue = api.Services.GetRequiredService<ShiftQueue>();

// The control listener: what the Dispatcher would do to the queue, one step at a time, for the test to drive.
var control = WebApplication.CreateSlimBuilder();
control.Logging.SetMinimumLevel(LogLevel.Warning);
control.WebHost.UseUrls("http://127.0.0.1:0");
var controlApp = control.Build();
controlApp.MapPost("/enqueue", async (EnqueueBody body) =>
{
    var result = await queue.EnqueueAsync(new EnqueueRequest(body.Repo, body.Issue, "CLAUDE_CODE_OAUTH_TOKEN", "claude", "cli"));
    return result is Enqueued enqueued ? Results.Json(new { id = enqueued.Id }) : Results.Conflict();
});
controlApp.MapPost("/claim", async () =>
{
    var shift = await queue.ClaimAsync("e2e-dispatcher", new ClaimCaps(5, 5, 5));
    if (shift is not null)
    {
        await queue.AppendEventAsync(shift.Id, "claimed", JsonSerializer.Serialize(new { dispatcher = "e2e-dispatcher", attempt = shift.Attempt }));
    }

    return shift is null ? Results.NotFound() : Results.Json(new { id = shift.Id, attempt = shift.Attempt });
});
controlApp.MapPost("/finish", async (FinishBody body) =>
{
    var shift = await queue.GetAsync(body.Id) ?? throw new InvalidOperationException("no such shift");
    var (transcript, cut) = ArtifactText.CapTranscript(body.Transcript);
    await queue.SaveArtifactsAsync(shift.Id, shift.Attempt, new ArtifactWrite
    {
        Transcript = transcript,
        TranscriptBytes = body.Transcript.Length,
        TranscriptTruncated = cut,
        Summary = body.Summary,
        Changes = new PatchStats([new ChangedFile("GREETING.md", 3, 0, false)], 1),
        Verdict = "accepted",
        VerdictReasons = [],
        PrUrl = body.PrUrl,
    });
    await queue.AppendEventAsync(shift.Id, "published", JsonSerializer.Serialize(new { pr_url = body.PrUrl }));
    var done = await queue.CompleteAsync(shift.Id, "e2e-dispatcher", shift.Attempt, ShiftState.Succeeded, "a draft pull request was opened", body.PrUrl);
    return Results.Json(new { done });
});
await controlApp.StartAsync();
var controlUrl = controlApp.Urls.First();

Console.Out.WriteLine("READY " + JsonSerializer.Serialize(new
{
    url = $"http://127.0.0.1:{dashboardPort}",
    token,
    control = controlUrl,
}));
Console.Out.Flush();

// Run until the test's runner closes our standard input (or we are told to stop).
var stopping = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopping.TrySetResult();
};
_ = Task.Run(() =>
{
    while (Console.In.ReadLine() is not null)
    {
        // Nothing is read from the runner; EOF is the signal.
    }

    stopping.TrySetResult();
});
await stopping.Task;

await controlApp.StopAsync();
await api.StopAsync();
await api.DisposeAsync();
await controlApp.DisposeAsync();
try
{
    Directory.Delete(work, recursive: true);
}
catch (IOException)
{
    // Not worth failing the run.
}

static int FreePort()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
}

string? ArgValue(string name)
{
    var args = Environment.GetCommandLineArgs();
    var at = Array.IndexOf(args, name);
    return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
}

internal sealed record EnqueueBody(string Repo, int Issue);

internal sealed record FinishBody(Guid Id, string Transcript, string Summary, string PrUrl);
