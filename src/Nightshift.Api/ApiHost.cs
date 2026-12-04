using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using Nightshift.Api.Dashboard;
using Nightshift.Api.Webhook;
using Nightshift.Core.Config;
using Nightshift.Queue;
using Nightshift.Queue.Intake;
using Npgsql;

namespace Nightshift.Api;

/// <summary>
/// Builds the Api: two Kestrel listeners (dashboard and webhook) in one process, and a pipeline that picks the branch by the
/// connection's <b>local port</b>, not by anything in the request. A route that is not mapped in a branch does not exist
/// there, so the webhook route cannot be reached on the dashboard port or the other way round, whatever <c>Host</c> says.
/// </summary>
public static class ApiHost
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        // Everything below reads configuration lazily (inside factories and callbacks), so a test host's settings apply.
        builder.Services.AddOptions<ApiOptions>().Bind(builder.Configuration.GetSection(ApiOptions.Section));
        builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<ApiOptions>>().Value);
        builder.Services.AddSingleton(sp => PlatformConfig.Load(sp.GetRequiredService<ApiOptions>().ConfigPath));
        builder.Services.AddSingleton(sp => ApiSecrets.Resolve(
            sp.GetRequiredService<PlatformConfig>(),
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<IHostEnvironment>()));
        builder.Services.AddSingleton(sp => NpgsqlDataSource.Create(ApiDatabase.ConnectionString(sp.GetRequiredService<IConfiguration>())));
        builder.Services.AddSingleton<IShiftEnqueuer>(sp => new ShiftQueue(sp.GetRequiredService<NpgsqlDataSource>()));
        builder.Services.AddSingleton<IWebhookDeliveries>(sp => new WebhookDeliveries(sp.GetRequiredService<NpgsqlDataSource>()));
        builder.Services.AddSingleton(sp => new IntakeService(sp.GetRequiredService<PlatformConfig>(), sp.GetRequiredService<IShiftEnqueuer>()));

        // Registration order is start order: the checks and migrations run before the listeners open.
        builder.Services.AddHostedService<ApiStartupCheck>();
        builder.Services.AddHostedService<ApiMigrationRunner>();
        builder.Services.AddHostedService<DeliveryPruner>();

        builder.WebHost.ConfigureKestrel((context, kestrel) =>
        {
            var options = new ApiOptions();
            context.Configuration.GetSection(ApiOptions.Section).Bind(options);
            var address = IPAddress.Parse(options.BindAddress);
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = options.MaxWebhookBodyBytes;
            kestrel.Listen(address, options.DashboardPort);
            if (options.WebhookPort != options.DashboardPort)
            {
                kestrel.Listen(address, options.WebhookPort);
            }
        });

        configure?.Invoke(builder);
        var app = builder.Build();
        MapListeners(app);
        return app;
    }

    private static void MapListeners(WebApplication app)
    {
        var options = app.Services.GetRequiredService<ApiOptions>();
        app.UseMiddleware<SecurityHeaders>();

        // The webhook listener: one route. Every other path and method is 404.
        app.MapWhen(
            http => http.Connection.LocalPort == options.WebhookPort,
            webhook => webhook.Run(WebhookEndpoint.HandleAsync));

        // The dashboard listener: the guard, then the REST endpoints. Slice 6 adds its pages and endpoints here.
        app.MapWhen(
            http => http.Connection.LocalPort == options.DashboardPort,
            dashboard =>
            {
                dashboard.UseMiddleware<DashboardGuard>();
                dashboard.UseRouting();
                dashboard.UseEndpoints(endpoints => endpoints.MapGet("/api/v1/whoami", () => Results.Json(new { ok = true })));
            });

        // Any other local port (a misconfigured proxy, a new listener nobody mapped) gets nothing.
        app.Run(http =>
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        });
    }
}

/// <summary>Fails the start, with every problem listed, when the config, the secrets or the database setting are unusable.</summary>
public sealed partial class ApiStartupCheck(ApiOptions options, PlatformConfig config, ApiSecrets secrets, IConfiguration configuration, ILogger<ApiStartupCheck> log) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Resolving the three singletons above already threw if anything was wrong; what is left are cross-checks.
        _ = ApiDatabase.ConnectionString(configuration);
        if (options.WebhookPort is < 1 or > 65535 || options.DashboardPort is < 1 or > 65535)
        {
            throw new ApiStartupException("Api:DashboardPort and Api:WebhookPort must be ports from 1 to 65535");
        }

        if (options.WebhookPort == options.DashboardPort)
        {
            // Both branches would answer on one port: the webhook branch wins, so the dashboard would be unreachable.
            throw new ApiStartupException("Api:DashboardPort and Api:WebhookPort must differ: they are separate listeners");
        }

        if (!IPAddress.TryParse(options.BindAddress, out _))
        {
            throw new ApiStartupException("Api:BindAddress must be an IP address");
        }

        if (options.MaxWebhookBodyBytes < 1024)
        {
            throw new ApiStartupException("Api:MaxWebhookBodyBytes must be at least 1024");
        }

        LogRepos(log, config.Poller.Repos.Count);
        if (secrets.WebhookSecret is null)
        {
            LogNoWebhookSecret(log);
        }

        if (secrets.DashboardToken is null)
        {
            LogNoDashboardToken(log);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "The Api accepts work for {Repos} allow-listed repo(s)")]
    private static partial void LogRepos(ILogger logger, int repos);

    [LoggerMessage(Level = LogLevel.Warning, Message = "NIGHTSHIFT_WEBHOOK_SECRET is not set (Development): the webhook answers 503")]
    private static partial void LogNoWebhookSecret(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "NIGHTSHIFT_DASHBOARD_TOKEN is not set (Development): the dashboard listener requires no token")]
    private static partial void LogNoDashboardToken(ILogger logger);
}
