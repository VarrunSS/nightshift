using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nightshift.Core.Config;
using Nightshift.Core.Credentials;
using Nightshift.Sandbox;
using Nightshift.Sandbox.Docker;

namespace Nightshift.Dispatcher;

/// <summary>
/// Runs first when the host starts: asks Docker to answer, and fails the start with a clear message if it does not.
/// It also warns about a usable agent workbench whose credential does not resolve (that shift would fail, the others would not).
/// </summary>
internal sealed partial class DockerStartupCheck(
    DockerSandbox sandbox,
    PlatformConfig config,
    ICredentialResolver resolver,
    Uri endpoint,
    ILogger<DockerStartupCheck> log) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var where = DockerEndpoint.Describe(endpoint);
        try
        {
            await sandbox.PingAsync(cancellationToken);
        }
        catch (SandboxException e)
        {
            throw new InvalidOperationException($"{e.Message} (endpoint {where})", e);
        }

        LogReachable(where);
        foreach (var workbench in config.Workbenches.Values.Where(w => w.Usable && w.Agent != WorkbenchProfile.AgentNone))
        {
            foreach (var name in workbench.Credentials)
            {
                try
                {
                    resolver.Resolve(config.Credentials[name]);
                }
                catch (CredentialException e)
                {
                    // The message names the reference, never a value.
                    LogCredential(workbench.Name, e.Message);
                }
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Information, Message = "Docker answers at {Endpoint}")]
    private partial void LogReachable(string endpoint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Workbench {Workbench} cannot get a credential, so its shifts will fail: {Problem}")]
    private partial void LogCredential(string workbench, string problem);
}

/// <summary>Removes the containers and volumes a crashed run left behind, once at start and then every few minutes.</summary>
internal sealed partial class SandboxReaperService(DockerReaper reaper, TimeSpan maxAge, TimeSpan interval, ILogger<SandboxReaperService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                await reaper.ReapAsync(maxAge, DateTimeOffset.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                LogFailed(e);
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The sandbox reaper could not finish a pass; it will try again")]
    private partial void LogFailed(Exception exception);
}
