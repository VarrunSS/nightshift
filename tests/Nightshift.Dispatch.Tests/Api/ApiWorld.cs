using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Nightshift.Api;
using Nightshift.Api.Dashboard;
using Nightshift.Api.Webhook;
using Nightshift.Queue;
using Nightshift.Tests;

namespace Nightshift.Dispatch.Tests.Api;

/// <summary>Records what intake asked the queue to do. Answers <see cref="Enqueued"/> unless told otherwise.</summary>
internal sealed class FakeEnqueuer : IShiftEnqueuer
{
    public List<EnqueueRequest> Requests { get; } = [];

    public Func<EnqueueRequest, EnqueueResult>? Respond { get; set; }

    public Exception? Throw { get; set; }

    public Task<EnqueueResult> EnqueueAsync(EnqueueRequest request, CancellationToken cancellationToken = default)
    {
        if (Throw is not null)
        {
            throw Throw;
        }

        lock (Requests)
        {
            Requests.Add(request);
        }

        return Task.FromResult(Respond?.Invoke(request) ?? new Enqueued(Guid.NewGuid()));
    }
}

internal sealed class FakeDeliveries : IWebhookDeliveries
{
    public HashSet<string> Seen { get; } = [];

    public Task<bool> TryBeginAsync(string deliveryId, CancellationToken cancellationToken = default)
    {
        lock (Seen)
        {
            return Task.FromResult(Seen.Add(deliveryId));
        }
    }

    public Task ForgetAsync(string deliveryId, CancellationToken cancellationToken = default)
    {
        lock (Seen)
        {
            Seen.Remove(deliveryId);
        }

        return Task.CompletedTask;
    }

    public Task<int> PruneAsync(TimeSpan age, CancellationToken cancellationToken = default) => Task.FromResult(0);
}

/// <summary>Test-only: lets a request say which local port it "arrived" on, because TestServer has no real listeners.</summary>
internal sealed class LocalPortFilter : IStartupFilter
{
    public const string Header = "X-Test-Local-Port";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use((http, step) =>
        {
            if (int.TryParse(http.Request.Headers[Header], out var port))
            {
                http.Connection.LocalPort = port;
            }

            return step(http);
        });
        next(app);
    };
}

/// <summary>An Api in a test host, with a generated secret and token, a temp nightshift.yml and (by default) fake queue and delivery stores.</summary>
internal sealed class ApiWorld : IDisposable
{
    public const int DashboardPort = 8080;
    public const int WebhookPort = 8081;

    public const string Yaml = """
        limits: {global: 2, per_repo: 1, per_account: 1}
        poller:
          repos:
            - name: owner/app
            - name: Owner/Own
              base: develop
              workbench: smoke
              trust: owner
        credentials:
          CLAUDE_CODE_OAUTH_TOKEN: env:CLAUDE_CODE_OAUTH_TOKEN
          NIGHTSHIFT_WEBHOOK_SECRET: env:NIGHTSHIFT_WEBHOOK_SECRET
          NIGHTSHIFT_DASHBOARD_TOKEN: env:NIGHTSHIFT_DASHBOARD_TOKEN
        workbenches:
          claude:
            agent: claude-code
            auth: subscription
            credentials: [CLAUDE_CODE_OAUTH_TOKEN]
            image: wb@sha256:bdf57e528e45e4433820e045b29b4597825a1c9e38353532d90a01445013f82e
            memory: 1GiB
            cpus: 1
            pids: 64
            workspace: 256MiB
            timeout: 5m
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

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ns-api-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly WebApplicationFactory<ApiApp> _factory;

    public ApiWorld(bool development = true, Dictionary<string, string?>? config = null, bool fakes = true, string? yaml = null)
    {
        Directory.CreateDirectory(_dir);
        ConfigPath = Path.Combine(_dir, "nightshift.yml");
        File.WriteAllText(ConfigPath, yaml ?? Yaml);
        var settings = new Dictionary<string, string?>
        {
            ["Api:ConfigPath"] = ConfigPath,
            ["NIGHTSHIFT_WEBHOOK_SECRET"] = WebhookSecret,
            ["NIGHTSHIFT_DASHBOARD_TOKEN"] = Token,
            ["NIGHTSHIFT_DB"] = "Host=unused;Database=unused",
        };
        foreach (var (name, value) in config ?? [])
        {
            settings[name] = value;
        }

        _factory = new StartupOrderedFactory<ApiApp>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(development ? "Development" : "Production");
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(settings));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IStartupFilter, LocalPortFilter>();
                if (fakes)
                {
                    services.RemoveAll<IShiftEnqueuer>();
                    services.AddSingleton<IShiftEnqueuer>(Queue);
                    services.RemoveAll<IWebhookDeliveries>();
                    services.AddSingleton<IWebhookDeliveries>(Deliveries);
                    RemoveDatabaseServices(services);
                }
            });
        });
    }

    public string WebhookSecret { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    public string Token { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

    public string ConfigPath { get; }

    public FakeEnqueuer Queue { get; } = new();

    public FakeDeliveries Deliveries { get; } = new();

    public WebApplicationFactory<ApiApp> Factory => _factory;

    /// <summary>The services that need a real database: the migrations, the pruning timers and the change listener.</summary>
    public static void RemoveDatabaseServices(IServiceCollection services)
    {
        foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService) && (d.ImplementationType == typeof(ApiMigrationRunner) || d.ImplementationType == typeof(DeliveryPruner) || d.ImplementationType == typeof(ChangeFeedRunner) || d.ImplementationType == typeof(ChangePruner))).ToList())
        {
            services.Remove(descriptor);
        }
    }

    /// <summary>A client whose requests arrive on the dashboard listener (port 8080, Host 127.0.0.1:8080), with the token unless told not to.</summary>
    public HttpClient Dashboard(bool token = true)
    {
        var client = Client(DashboardPort);
        if (token)
        {
            client.DefaultRequestHeaders.Authorization = new("Bearer", Token);
        }

        return client;
    }

    /// <summary>A client whose requests arrive on the webhook listener (port 8081).</summary>
    public HttpClient Webhook() => Client(WebhookPort);

    public HttpClient Client(int port)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri($"http://127.0.0.1:{port}") });
        client.DefaultRequestHeaders.Add(LocalPortFilter.Header, port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return client;
    }

    public void Dispose()
    {
        _factory.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Not worth failing a test.
        }
    }

    // ---- webhook helpers ----

    public static string Payload(string repo = "owner/app", int issue = 7, string action = "labeled", string label = "nightshift:ready", bool pullRequest = false, string title = "Fix the thing", string body = "It is broken.") =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["action"] = action,
            ["label"] = new { name = label, color = "ededed" },
            ["issue"] = pullRequest
                ? new Dictionary<string, object?> { ["number"] = issue, ["title"] = title, ["body"] = body, ["pull_request"] = new { url = "https://example.invalid/pr" } }
                : new Dictionary<string, object?> { ["number"] = issue, ["title"] = title, ["body"] = body },
            ["repository"] = new { full_name = repo },
            ["sender"] = new { login = "alice" },
        });

    public HttpRequestMessage Delivery(
        string payload,
        string? evt = "issues",
        string? delivery = null,
        string? secret = null,
        string? signature = null,
        string contentType = "application/json",
        byte[]? signedBytes = null)
    {
        var bytes = Encoding.UTF8.GetBytes(payload);
        var request = new HttpRequestMessage(HttpMethod.Post, WebhookEndpoint.Path) { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        if (evt is not null)
        {
            request.Headers.Add("X-GitHub-Event", evt);
        }

        request.Headers.Add("X-GitHub-Delivery", delivery ?? Guid.NewGuid().ToString("D"));
        var sig = signature ?? WebhookSignature.Compute(Encoding.UTF8.GetBytes(secret ?? WebhookSecret), signedBytes ?? bytes);
        request.Headers.Add("X-Hub-Signature-256", sig);
        return request;
    }
}
