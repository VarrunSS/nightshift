using Microsoft.Extensions.Options;
using Nightshift.Api;

namespace Nightshift.Dispatch.Tests.Api;

public sealed class ApiStartupTests
{
    // When startup throws, app.Run() disposes the host while WebApplicationFactory may still be using
    // it, so under load the factory can surface an ObjectDisposedException in place of the startup
    // error. Only that race is retried, with a fresh world; any other outcome is returned as is.
    private static string StartupFailure(Func<ApiWorld> create)
    {
        var text = string.Empty;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var world = create();
            var failure = Record.Exception(() => world.Factory.CreateClient());
            Assert.NotNull(failure);
            text = ChainText(failure) + failure;
            if (!IsDisposalRace(failure))
            {
                return text;
            }
        }

        return text;
    }

    private static string ChainText(Exception? e)
    {
        var text = new System.Text.StringBuilder();
        for (; e is not null; e = e.InnerException)
        {
            text.AppendLine(e.Message);
        }

        return text.ToString();
    }

    private static bool IsDisposalRace(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is ApiStartupException or OptionsValidationException or Nightshift.Core.Config.PlatformConfigException)
            {
                return false;
            }

            if (e is ObjectDisposedException)
            {
                return true;
            }
        }

        return false;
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
        var failure = Record.Exception(() => world.Factory.CreateClient());

        var text = failure is null ? string.Empty : ChainText(failure);
        Assert.DoesNotContain(world.WebhookSecret, text, StringComparison.Ordinal);
        Assert.DoesNotContain(world.Token, text, StringComparison.Ordinal);
    }
}
