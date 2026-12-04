using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Nightshift.Dispatcher;
using Nightshift.Sandbox;

namespace Nightshift.Dispatch.Tests.Sandbox;

public sealed class DispatcherSandboxWiringTests
{
    private static ServiceCollection Register(string? sandbox, string environment, string? dockerHost = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["NIGHTSHIFT_DB"] = "Host=localhost;Database=unused",
            ["Dispatcher:ConfigPath"] = Path.Combine(SandboxTestSupport.RepoRoot(), "nightshift.yml"),
        };
        if (sandbox is not null)
        {
            settings["Dispatcher:Sandbox"] = sandbox;
        }

        if (dockerHost is not null)
        {
            settings["DOCKER_HOST"] = dockerHost;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDispatcher(configuration, new StubEnvironment(environment));
        return services;
    }

    [Fact]
    public void TheFakeSandboxIsRefusedOutsideTesting()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Register("fake", "Production"));

        Assert.Contains("Testing", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheFakeSandboxIsAcceptedInTesting()
    {
        using var provider = Register("fake", DispatcherRegistration.TestingEnvironment).BuildServiceProvider();

        Assert.IsType<FakeSandbox>(provider.GetRequiredService<ISandbox>());
    }

    [Fact]
    public void AnUnknownBackendIsRefused()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Register("none", "Production"));

        Assert.Contains("docker or fake", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DockerIsTheDefaultAndNoSandboxRefusalRemains()
    {
        using var provider = Register(null, "Production", "tcp://127.0.0.1:1").BuildServiceProvider();

        Assert.Equal(SandboxKind.Isolated, provider.GetRequiredService<ISandbox>().Kind);
        Assert.IsNotType<FakeSandbox>(provider.GetRequiredService<ISandbox>());
    }

    [Fact]
    public async Task AnUnreachableDockerStopsTheStartWithAClearMessage()
    {
        using var provider = Register(null, "Production", "tcp://127.0.0.1:1").BuildServiceProvider();
        var check = provider.GetServices<IHostedService>().First(s => s.GetType().Name == "DockerStartupCheck");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => check.StartAsync(CancellationToken.None));

        Assert.Contains("127.0.0.1:1", error.Message, StringComparison.Ordinal);
        Assert.Contains("Docker", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ABadDockerHostIsRefusedAtRegistration()
    {
        Assert.Throws<InvalidOperationException>(() => Register(null, "Production", "ftp://nope"));
    }

    private sealed class StubEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "test";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
