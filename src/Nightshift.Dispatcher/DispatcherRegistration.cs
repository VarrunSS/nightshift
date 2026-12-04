using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Nightshift.Core.Config;
using Nightshift.Core.Credentials;
using Nightshift.Dispatcher.Cloning;
using Nightshift.Dispatcher.Gate;
using Nightshift.Dispatcher.Readiness;
using Nightshift.Queue;
using Nightshift.Sandbox;

namespace Nightshift.Dispatcher;

public static class DispatcherRegistration
{
    public const string TestingEnvironment = "Testing";

    /// <summary>
    /// Registers the Dispatcher. Fails, with a message that says why, if the config is invalid, the database is not
    /// configured, or there is no sandbox backend (only the Testing environment gets the fake one: the real one is slice 4).
    /// </summary>
    /// <exception cref="PlatformConfigException">nightshift.yml is invalid.</exception>
    /// <exception cref="InvalidOperationException">A required setting or the sandbox backend is missing.</exception>
    public static IServiceCollection AddDispatcher(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        var options = new DispatcherOptions();
        configuration.GetSection(DispatcherOptions.Section).Bind(options);
        var config = PlatformConfig.Load(options.ConfigPath);

        var connectionString = configuration["NIGHTSHIFT_DB"] ?? configuration.GetConnectionString("Queue");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("no database configured: set NIGHTSHIFT_DB or ConnectionStrings:Queue");
        }

        if (!environment.IsEnvironment(TestingEnvironment))
        {
            throw new InvalidOperationException("no sandbox backend configured (slice 4): the Docker backend does not exist yet");
        }

        var resolver = new CredentialResolver(userSecrets: UserSecretsLookup.Create());
        var dispatcherId = options.DispatcherId ?? $"{Environment.MachineName.ToLowerInvariant()}-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..6]}";

        services.AddSingleton(options);
        services.AddSingleton(config);
        services.AddSingleton<ICredentialResolver>(resolver);
        services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
        services.AddSingleton(sp => new ShiftQueue(sp.GetRequiredService<NpgsqlDataSource>()));
        services.AddSingleton<ISandbox>(new FakeSandbox());
        services.AddSingleton<ICloner>(_ => new GitCloner(
            options.GitBaseUrl,
            token: () => TryResolve(resolver, config, "NIGHTSHIFT_GITHUB_READ_TOKEN")));
        services.AddSingleton<IIssueReader>(_ => new GitHubIssueReader(
            new HttpClient(),
            resolver,
            ReferenceOrThrow(config, "NIGHTSHIFT_GITHUB_READ_TOKEN")));
        services.AddSingleton<IGatekeeperClient>(_ => new HttpGatekeeperClient(
            new HttpClient { Timeout = TimeSpan.FromMinutes(10) },
            new Uri(options.GatekeeperUrl.EndsWith('/') ? options.GatekeeperUrl : options.GatekeeperUrl + "/"),
            resolver,
            ReferenceOrThrow(config, "NIGHTSHIFT_GATE_KEY")));
        services.AddSingleton(sp => new ShiftProcessor(
            sp.GetRequiredService<ShiftQueue>(),
            sp.GetRequiredService<ISandbox>(),
            sp.GetRequiredService<IIssueReader>(),
            sp.GetRequiredService<ICloner>(),
            sp.GetRequiredService<IGatekeeperClient>(),
            config,
            resolver,
            options,
            dispatcherId,
            sp.GetRequiredService<ILogger<ShiftProcessor>>()));
        // Hosted services start in registration order: the migrations run before the claim loops.
        services.AddHostedService(sp => new MigrationRunner(connectionString, sp.GetRequiredService<ILogger<MigrationRunner>>()));
        services.AddHostedService(sp => new DispatcherService(
            sp.GetRequiredService<ShiftQueue>(),
            sp.GetRequiredService<ShiftProcessor>(),
            sp.GetRequiredService<IGatekeeperClient>(),
            config,
            options,
            dispatcherId,
            sp.GetRequiredService<ILogger<DispatcherService>>()));
        return services;
    }

    private static string ReferenceOrThrow(PlatformConfig config, string name) =>
        config.Credentials.TryGetValue(name, out var reference)
            ? reference
            : throw new InvalidOperationException($"nightshift.yml must define the credential {name}");

    private static string? TryResolve(CredentialResolver resolver, PlatformConfig config, string name)
    {
        if (!config.Credentials.TryGetValue(name, out var reference))
        {
            return null;
        }

        return resolver.Resolve(reference);
    }
}

/// <summary>Applies the queue migrations before the claim loops run (hosted services start in registration order).</summary>
internal sealed partial class MigrationRunner(string connectionString, ILogger<MigrationRunner> log) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        QueueMigrator.Migrate(connectionString);
        LogMigrated(log);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "Queue migrations are up to date")]
    private static partial void LogMigrated(ILogger logger);
}
