using Nightshift.Tests;

namespace Nightshift.Dispatch.Tests.Api;

public sealed class ApiStartupTests
{
    private static string StartupFailure(Func<ApiWorld> create)
    {
        using var world = create();
        return HostStartup.Failure(() => world.Factory.CreateClient());
    }

    [Fact]
    public void OutsideDevelopmentItWillNotStartWithoutTheWebhookSecret()
    {
        var failure = StartupFailure(() => new ApiWorld(development: false, config: new() { ["NIGHTSHIFT_WEBHOOK_SECRET"] = null }));

        Assert.Contains("NIGHTSHIFT_WEBHOOK_SECRET", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void OutsideDevelopmentItWillNotStartWithAnEmptyWebhookSecret()
    {
        var failure = StartupFailure(() => new ApiWorld(development: false, config: new() { ["NIGHTSHIFT_WEBHOOK_SECRET"] = string.Empty }));

        Assert.Contains("NIGHTSHIFT_WEBHOOK_SECRET", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void OutsideDevelopmentItWillNotStartWithoutTheDashboardToken()
    {
        var failure = StartupFailure(() => new ApiWorld(development: false, config: new() { ["NIGHTSHIFT_DASHBOARD_TOKEN"] = null }));

        Assert.Contains("NIGHTSHIFT_DASHBOARD_TOKEN", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void OutsideDevelopmentItWillNotStartWhenNightshiftYmlDoesNotDefineTheCredentials()
    {
        var yaml = ApiWorld.Yaml.Replace("  NIGHTSHIFT_WEBHOOK_SECRET: env:NIGHTSHIFT_WEBHOOK_SECRET\n", string.Empty, StringComparison.Ordinal);

        var failure = StartupFailure(() => new ApiWorld(development: false, yaml: yaml));

        Assert.Contains("NIGHTSHIFT_WEBHOOK_SECRET is not defined", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void ATooShortSecretIsRefusedInEveryEnvironmentAndNeverRepeated()
    {
        var failure = StartupFailure(() => new ApiWorld(config: new() { ["NIGHTSHIFT_WEBHOOK_SECRET"] = "short-s3cret" }));

        Assert.Contains("at least 16 characters", failure, StringComparison.Ordinal);
        Assert.DoesNotContain("short-s3cret", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingOrInvalidPlatformConfigStopsTheStart()
    {
        var failure = StartupFailure(() => new ApiWorld(yaml: "limits: nonsense"));

        Assert.Contains("nightshift.yml", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTwoListenersMustBeOnDifferentPorts()
    {
        var failure = StartupFailure(() => new ApiWorld(config: new() { ["Api:WebhookPort"] = "8080" }));

        Assert.Contains("must differ", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void ItStartsInProductionWithBothSecretsSet()
    {
        using var world = new ApiWorld(development: false);

        using var client = world.Dashboard(token: false);

        Assert.NotNull(client);
    }

    [Fact]
    public void ASecretIsNeverPartOfTheStartupText()
    {
        using var world = new ApiWorld(development: false, config: new() { ["Api:WebhookPort"] = "0" });

        var text = HostStartup.Failure(() => world.Factory.CreateClient());

        Assert.Contains("Api:WebhookPort", text, StringComparison.Ordinal);
        Assert.DoesNotContain(world.WebhookSecret, text, StringComparison.Ordinal);
        Assert.DoesNotContain(world.Token, text, StringComparison.Ordinal);
    }
}
