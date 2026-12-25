using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Nightshift.Tests;

/// <summary>
/// A <see cref="WebApplicationFactory{TEntryPoint}"/> that always reports why an app would not start. The app runs on its own
/// thread, and when its start fails <c>app.Run()</c> disposes the host. If that happens before the factory listens for the
/// start, the factory trips over the disposed host and the reason is lost, which a busy machine can do every time. So the
/// app's start is held until the factory is listening.
/// </summary>
internal sealed class StartupOrderedFactory<TEntryPoint> : WebApplicationFactory<TEntryPoint>
    where TEntryPoint : class
{
    /// <summary>Runs between building the host and listening for its start: a test makes this slow to stand in for a busy machine.</summary>
    public Action? AfterBuild { get; init; }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        var gate = new StartGate();
        builder.ConfigureServices(services => services.AddSingleton<IHostLifetime>(gate));
        var host = builder.Build();
        Task started;
        try
        {
            AfterBuild?.Invoke();

            // The factory's host only listens here (the app starts itself), and it is listening once this returns its task.
            started = host.StartAsync();
        }
        finally
        {
            gate.Open();
        }

        started.GetAwaiter().GetResult();
        return host;
    }

    /// <summary>The first thing a starting host waits for.</summary>
    private sealed class StartGate : IHostLifetime
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Open() => _open.TrySetResult();

        public Task WaitForStartAsync(CancellationToken cancellationToken) => _open.Task.WaitAsync(cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
