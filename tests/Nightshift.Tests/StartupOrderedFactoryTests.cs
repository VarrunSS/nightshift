using Microsoft.AspNetCore.Hosting;
using Nightshift.Gatekeeper;

namespace Nightshift.Tests;

public sealed class StartupOrderedFactoryTests
{
    [Fact]
    public void TheReasonAHostWillNotStartSurvivesASlowMachine()
    {
        // Long enough for the app's own thread to fail and dispose the host, if nothing holds it back.
        using var slow = new StartupOrderedFactory<GatekeeperApp> { AfterBuild = () => Thread.Sleep(500) };
        using var factory = slow.WithWebHostBuilder(b => b.UseEnvironment("Development").UseSetting("NIGHTSHIFT_GATE_KEY", string.Empty));

        var failure = Record.Exception(() => factory.CreateClient());

        Assert.NotNull(failure);
        Assert.Contains("NIGHTSHIFT_GATE_KEY is not set", failure.ToString(), StringComparison.Ordinal);
    }
}
