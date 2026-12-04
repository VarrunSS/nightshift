using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Nightshift.Gatekeeper;

namespace Nightshift.Tests.Gatekeeper;

public sealed class StartupCheckTests : IDisposable
{
    private const string Token = "ghp_notarealtokennotarealtoken0000";
    private const string Key = "test-gate-key-0123456789";
    private readonly List<IDisposable> _disposables = [];
    private readonly string _data = Path.Combine(Path.GetTempPath(), "nightshift-startup-" + Guid.NewGuid().ToString("N")[..8]);

    private sealed class FakeProbe(string? version) : IGitleaksProbe
    {
        public Task<string?> ReadVersionAsync(string gitleaksPath, CancellationToken cancellationToken) => Task.FromResult(version);
    }

    private sealed class CollectingLogger : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue($"{logLevel}: {formatter(state, exception)}");

        public void Dispose()
        {
        }
    }

    private WebApplicationFactory<GatekeeperApp> Factory(string? gitleaksVersion, bool development, CollectingLogger? logs = null, string? token = Token, bool withDataDir = true)
    {
        var settings = new Dictionary<string, string?>
        {
            ["NIGHTSHIFT_GATE_KEY"] = Key,
            ["NIGHTSHIFT_GITHUB_WRITE_TOKEN"] = token,
            ["Gatekeeper:AllowedRepos:0"] = "acme/widgets",
            ["Gatekeeper:AllowedRepos:1"] = "acme/gadgets",
            ["Gatekeeper:WorkRoot"] = Path.Combine(_data, "work"),
        };
        if (withDataDir)
        {
            settings["Gatekeeper:DataDir"] = _data;
        }

        var factory = new WebApplicationFactory<GatekeeperApp>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(development ? "Development" : "Production");
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(settings));
            builder.ConfigureLogging(l =>
            {
                if (logs is not null)
                {
                    l.AddProvider(logs);
                }
            });
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IGitleaksProbe>();
                services.AddSingleton<IGitleaksProbe>(new FakeProbe(gitleaksVersion));
            });
        });
        _disposables.Add(factory);
        return factory;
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

    [Theory]
    [InlineData("8.30.1", "8.30.1", false)]
    [InlineData("8.30.1\n", "8.30.1", false)]
    [InlineData("v8.31.0", "8.30.1", false)]
    [InlineData("9.0.0", "8.30.1", false)]
    [InlineData("8.30.0", "8.30.1", true)]
    [InlineData("8.9.9", "8.30.1", true)]
    [InlineData("7.99.99", "8.30.1", true)]
    public void VersionsCompareByNumberNotByText(string found, string minimum, bool older)
    {
        Assert.True(ToolVersion.TryParse(found, out var f));
        Assert.True(ToolVersion.TryParse(minimum, out var m));

        Assert.Equal(older, f.IsOlderThan(m));
    }

    [Theory]
    [InlineData("")]
    [InlineData("gitleaks version 8.30.1")]
    [InlineData("8.30")]
    [InlineData("8.30.1-rc1")]
    [InlineData("8.30.1 extra")]
    [InlineData("latest")]
    public void TextThatIsNotAVersionIsNotParsed(string text)
    {
        Assert.False(ToolVersion.TryParse(text, out _));
    }

    [Fact]
    public void ProductionRefusesToStartWithoutGitleaks()
    {
        var failure = Record.Exception(() => Factory(gitleaksVersion: null, development: false).CreateClient());

        Assert.NotNull(failure);
        Assert.Contains("gitleaks is missing", ChainText(failure), StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionRefusesToStartWithAGitleaksBelowThePinnedVersion()
    {
        var failure = Record.Exception(() => Factory(gitleaksVersion: "8.18.4", development: false).CreateClient());

        Assert.NotNull(failure);
        Assert.Contains("older than the pinned 8.30.1", ChainText(failure), StringComparison.Ordinal);
    }

    [Fact]
    public void ProductionRefusesToStartWithoutTheWriteToken()
    {
        var failure = Record.Exception(() => Factory("8.30.1", development: false, token: string.Empty).CreateClient());

        Assert.NotNull(failure);
        Assert.Contains("NIGHTSHIFT_GITHUB_WRITE_TOKEN", ChainText(failure), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProductionStartsWithThePinnedGitleaksAndLogsTheAllowListWithoutAnySecret()
    {
        var logs = new CollectingLogger();
        using var client = Factory("8.30.1", development: false, logs).CreateClient();

        var response = await client.GetAsync("/livez");

        Assert.True(response.IsSuccessStatusCode);
        var text = string.Join('\n', logs.Lines);
        Assert.Contains("Allow-listed repos (2): acme/widgets, acme/gadgets", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, text, StringComparison.Ordinal);
        Assert.DoesNotContain("Warning", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DevelopmentStartsWithoutGitleaksOrTokenAndWarns()
    {
        var logs = new CollectingLogger();
        using var client = Factory(gitleaksVersion: null, development: true, logs, token: null, withDataDir: false).CreateClient();

        var response = await client.GetAsync("/livez");

        Assert.True(response.IsSuccessStatusCode);
        var text = string.Join('\n', logs.Lines);
        Assert.Contains("gitleaks is missing", text, StringComparison.Ordinal);
        Assert.Contains("Gatekeeper:DataDir is not set", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheFlatAllowListFromTheEnvironmentIsAddedToTheConfiguredOne()
    {
        var factory = Factory("8.30.1", development: true).WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["NIGHTSHIFT_ALLOWED_REPOS"] = "acme/widgets, other/repo;third/one,,",
            })));
        using var client = factory.CreateClient();

        var options = factory.Services.GetRequiredService<GatekeeperOptions>();

        Assert.Equal(["acme/widgets", "acme/gadgets", "other/repo", "third/one"], options.AllowedRepos);
    }

    [Fact]
    public void ADataDirGivesTheDurableStoreAndNoneGivesTheInMemoryOne()
    {
        var durable = Factory("8.30.1", development: true);
        using var client = durable.CreateClient();
        var memory = Factory("8.30.1", development: true, withDataDir: false);
        using var client2 = memory.CreateClient();

        Assert.IsType<FileVerdictStore>(durable.Services.GetRequiredService<IVerdictStore>());
        Assert.IsType<InMemoryVerdictStore>(memory.Services.GetRequiredService<IVerdictStore>());
        Assert.True(Directory.Exists(Path.Combine(_data, "verdicts")));
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }
}
