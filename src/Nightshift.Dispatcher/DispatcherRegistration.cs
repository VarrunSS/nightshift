using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Nightshift.Core.Config;
using Nightshift.Core.Credentials;
using Nightshift.Dispatcher.Cloning;
using Nightshift.Dispatcher.Gate;
using Nightshift.Dispatcher.Intake;
using Nightshift.Dispatcher.Readiness;
using Nightshift.Queue;
using Nightshift.Queue.Intake;
using Nightshift.Sandbox;
using Nightshift.Sandbox.Docker;

namespace Nightshift.Dispatcher;

public static class DispatcherRegistration
{
    public const string TestingEnvironment = "Testing";

    /// <summary>
    /// Registers the Dispatcher. Fails, with a message that says why, if the config is invalid, the database is not
    /// configured, a workbench profile breaks the hardening floor, or the sandbox backend is not usable (the fake one is only
    /// accepted in the Testing environment). Whether Docker answers is checked when the host starts, before any claim loop.
    /// </summary>
    /// <exception cref="PlatformConfigException">nightshift.yml is invalid.</exception>
    /// <exception cref="InvalidOperationException">A required setting or the sandbox backend is missing or unusable.</exception>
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

        var useDocker = options.Sandbox switch
        {
            DispatcherOptions.SandboxDocker => true,
            DispatcherOptions.SandboxFake when environment.IsEnvironment(TestingEnvironment) => false,
            DispatcherOptions.SandboxFake => throw new InvalidOperationException(
                "Dispatcher:Sandbox=fake runs no container and is only accepted in the Testing environment; use docker"),
            _ => throw new InvalidOperationException("Dispatcher:Sandbox must be docker or fake"),
        };

        var resolver = new CredentialResolver(userSecrets: UserSecretsLookup.Create());
        var dispatcherId = options.DispatcherId ?? $"{Environment.MachineName.ToLowerInvariant()}-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..6]}";

        services.AddSingleton(options);
        services.AddSingleton(config);
        services.AddSingleton<ICredentialResolver>(resolver);
        services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
        services.AddSingleton(sp => new ShiftQueue(sp.GetRequiredService<NpgsqlDataSource>()));
        if (useDocker)
        {
            AddDockerSandbox(services, configuration, config, options, resolver);
        }
        else
        {
            services.AddSingleton<ISandbox>(new FakeSandbox());
        }

        services.AddSingleton<ICloner>(_ => new GitCloner(
            options.GitBaseUrl,
            token: () => TryResolve(resolver, config, "NIGHTSHIFT_GITHUB_READ_TOKEN")));
        services.AddSingleton(_ => new GitHubIssueReader(
            new HttpClient(),
            resolver,
            ReferenceOrThrow(config, "NIGHTSHIFT_GITHUB_READ_TOKEN")));
        services.AddSingleton<IIssueReader>(sp => sp.GetRequiredService<GitHubIssueReader>());
        services.AddSingleton<IReadyIssueLister>(sp => sp.GetRequiredService<GitHubIssueReader>());
        var pollerOptions = new PollerOptions();
        configuration.GetSection(PollerOptions.Section).Bind(pollerOptions);
        services.AddSingleton(pollerOptions);
        services.AddSingleton(sp => new IntakeService(config, sp.GetRequiredService<ShiftQueue>()));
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
        // After the claim loop, so a stack that starts with a backlog serves claims first. Off while poller.repos is empty.
        services.AddHostedService(sp => new IssuePoller(
            config,
            sp.GetRequiredService<IReadyIssueLister>(),
            sp.GetRequiredService<IntakeService>(),
            options,
            sp.GetRequiredService<PollerOptions>(),
            TimeProvider.System,
            Random.Shared.NextDouble,
            sp.GetRequiredService<ILogger<IssuePoller>>()));
        return services;
    }

    private static void AddDockerSandbox(IServiceCollection services, IConfiguration configuration, PlatformConfig config, DispatcherOptions options, ICredentialResolver resolver)
    {
        // The floor is judged on a sample request per workbench, so a bad profile stops the process here, not at its first shift.
        var problems = HardeningProbe.Check(config);
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"the workbench profiles break the hardening floor: {string.Join("; ", problems)}");
        }

        Uri endpoint;
        try
        {
            endpoint = DockerEndpoint.Resolve(configuration["DOCKER_HOST"]);
        }
        catch (ArgumentException e)
        {
            throw new InvalidOperationException(e.Message, e);
        }

        services.AddSingleton(sp => new DockerSandbox(DockerSandbox.CreateClient(endpoint), log: sp.GetRequiredService<ILogger<DockerSandbox>>(), ownsClient: true));
        services.AddSingleton<ISandbox>(sp => sp.GetRequiredService<DockerSandbox>());
        // Registered before the migrations and the claim loops: if Docker does not answer, nothing else starts.
        services.AddHostedService(sp => new DockerStartupCheck(
            sp.GetRequiredService<DockerSandbox>(),
            config,
            resolver,
            endpoint,
            sp.GetRequiredService<ILogger<DockerStartupCheck>>()));
        services.AddHostedService(sp => new SandboxReaperService(
            new DockerReaper(sp.GetRequiredService<DockerSandbox>().Client, sp.GetRequiredService<ILogger<DockerReaper>>()),
            DockerReaper.MaxAgeFor(config),
            options.SandboxReapInterval,
            sp.GetRequiredService<ILogger<SandboxReaperService>>()));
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
