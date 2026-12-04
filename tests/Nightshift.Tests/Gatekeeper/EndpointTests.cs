using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Nightshift.Gatekeeper;
using Nightshift.Gatekeeper.Publishing;
using Nightshift.Gatekeeper.Scanning;

namespace Nightshift.Tests.Gatekeeper;

public sealed class EndpointTests : IDisposable
{
    private const string Key = "test-gate-key-0123456789";
    private readonly List<IDisposable> _disposables = [];

    private WebApplicationFactory<GatekeeperApp> Factory(
        GateWorld? world = null,
        FakePullRequests? pulls = null,
        FakeScanner? scanner = null,
        Dictionary<string, string?>? config = null,
        bool development = true)
    {
        var settings = new Dictionary<string, string?>
        {
            ["NIGHTSHIFT_GATE_KEY"] = Key,
            ["Gatekeeper:AllowedRepos:0"] = GateWorld.Repo,
            ["Gatekeeper:WorkRoot"] = world?.ScratchPath ?? Path.Combine(Path.GetTempPath(), "nightshift-endpoint-" + Guid.NewGuid().ToString("N")[..8]),
        };
        foreach (var (name, value) in config ?? [])
        {
            settings[name] = value;
        }

        var factory = new WebApplicationFactory<GatekeeperApp>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(development ? "Development" : "Production");
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(settings));
            builder.ConfigureTestServices(services =>
            {
                if (world is not null)
                {
                    services.RemoveAll<IRemoteUrls>();
                    services.AddSingleton<IRemoteUrls>(new FakeRemoteUrls(world.RemoteUrl));
                }

                services.RemoveAll<IPullRequests>();
                services.AddSingleton<IPullRequests>(pulls ?? new FakePullRequests());
                services.RemoveAll<ISecretScanner>();
                services.AddSingleton<ISecretScanner>(scanner ?? new FakeScanner());
            });
        });
        _disposables.Add(factory);
        return factory;
    }

    private static MultipartFormDataContent Form(string metadataJson, byte[] bundle, byte[] result)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(metadataJson, Encoding.UTF8), "metadata" },
            { new ByteArrayContent(bundle), "bundle", "shift.bundle" },
            { new ByteArrayContent(result), "result", "result.json" },
        };
        return form;
    }

    private static string Metadata(GateWorld world, int attempt = 1) =>
        JsonSerializer.Serialize(new
        {
            shift_id = world.ShiftId,
            repo = GateWorld.Repo,
            base_ref = "main",
            base_sha = world.BaseSha,
            issue_number = 7,
            attempt,
        });

    private static HttpClient Authorised(WebApplicationFactory<GatekeeperApp> factory, string? key = Key)
    {
        var client = factory.CreateClient();
        if (key is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        return client;
    }

    [Fact]
    public async Task LivezAnswersWithoutAKey()
    {
        using var client = Factory().CreateClient();

        var response = await client.GetAsync("/livez");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [GitFact]
    public async Task PublishWithoutAnAuthorizationHeaderIsUnauthorisedWithNoDetail()
    {
        using var world = await GateWorld.CreateAsync();
        using var client = Authorised(Factory(world), key: null);
        using var form = Form(Metadata(world), [1], [1]);

        var response = await client.PostAsync("/v1/publish", form);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
    }

    [GitTheory]
    [InlineData("wrong-key")]
    [InlineData("")]
    [InlineData("test-gate-key-012345678")]
    [InlineData("test-gate-key-01234567890")]
    public async Task PublishWithTheWrongKeyIsUnauthorisedWithNoDetail(string key)
    {
        using var world = await GateWorld.CreateAsync();
        using var client = Authorised(Factory(world), key);
        using var form = Form(Metadata(world), [1], [1]);

        var response = await client.PostAsync("/v1/publish", form);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(string.Empty, await response.Content.ReadAsStringAsync());
    }

    [GitFact]
    public async Task PublishWithANonBearerSchemeIsUnauthorised()
    {
        using var world = await GateWorld.CreateAsync();
        using var client = Factory(world).CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(Key)));
        using var form = Form(Metadata(world), [1], [1]);

        var response = await client.PostAsync("/v1/publish", form);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [GitFact]
    public async Task AnOversizeBundleIsRejectedBeforeAnyGitRuns()
    {
        using var world = await GateWorld.CreateAsync();
        var pulls = new FakePullRequests();
        using var client = Authorised(Factory(world, pulls, config: new() { ["Gatekeeper:MaxBundleBytes"] = "1024" }));
        using var form = Form(Metadata(world), new byte[2048], Encoding.UTF8.GetBytes(world.ResultJson()));

        var response = await client.PostAsync("/v1/publish", form);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(pulls.Calls);
        Assert.Empty(world.Clones());
    }

    [GitFact]
    public async Task AnOversizeResultJsonIsRejected()
    {
        using var world = await GateWorld.CreateAsync();
        using var client = Authorised(Factory(world, config: new() { ["Gatekeeper:MaxResultBytes"] = "64" }));
        using var form = Form(Metadata(world), [1, 2, 3], new byte[200]);

        var response = await client.PostAsync("/v1/publish", form);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [GitFact]
    public async Task APublishMissingAPartIsABadRequest()
    {
        using var world = await GateWorld.CreateAsync();
        using var client = Authorised(Factory(world));
        using var form = new MultipartFormDataContent { { new StringContent(Metadata(world)), "metadata" } };

        var response = await client.PostAsync("/v1/publish", form);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [GitFact]
    public async Task APublishWithUnreadableMetadataIsABadRequest()
    {
        using var world = await GateWorld.CreateAsync();
        using var client = Authorised(Factory(world));
        using var form = Form("{not json", [1], [1]);

        var response = await client.PostAsync("/v1/publish", form);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [GitFact]
    public async Task ACleanBundleIsAcceptedPushedAndAnsweredWithTheVerdictHeadAndPrUrl()
    {
        using var world = await GateWorld.CreateAsync();
        var head = await world.CommitCleanChangeAsync();
        var pulls = new FakePullRequests();
        using var client = Authorised(Factory(world, pulls));
        using var form = Form(Metadata(world), await world.BundleAsync(), Encoding.UTF8.GetBytes(world.ResultJson()));

        var response = await client.PostAsync("/v1/publish", form);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("accepted", json.RootElement.GetProperty("verdict").GetString());
        Assert.Equal(head, json.RootElement.GetProperty("head_sha").GetString());
        Assert.Equal(pulls.Url, json.RootElement.GetProperty("pr_url").GetString());
        Assert.Equal(0, json.RootElement.GetProperty("reasons").GetArrayLength());
        Assert.Equal(head, await world.RemoteBranchShaAsync(world.Branch));
        Assert.Single(pulls.Calls);
    }

    [GitFact]
    public async Task TheStoredVerdictOfAPublishedShiftCanBeLookedUp()
    {
        using var world = await GateWorld.CreateAsync();
        await world.CommitCleanChangeAsync();
        var pulls = new FakePullRequests();
        using var client = Authorised(Factory(world, pulls));
        using var form = Form(Metadata(world), await world.BundleAsync(), Encoding.UTF8.GetBytes(world.ResultJson()));
        (await client.PostAsync("/v1/publish", form)).EnsureSuccessStatusCode();

        var stored = await client.GetStringAsync($"/v1/verdict/{world.ShiftId}/1");
        var missing = await client.GetStringAsync($"/v1/verdict/{world.ShiftId}/2");

        using var found = JsonDocument.Parse(stored);
        Assert.Equal("accepted", found.RootElement.GetProperty("verdict").GetString());
        Assert.Equal(pulls.Url, found.RootElement.GetProperty("pr_url").GetString());
        using var none = JsonDocument.Parse(missing);
        Assert.Equal("none", none.RootElement.GetProperty("verdict").GetString());
    }

    [Fact]
    public async Task AVerdictLookupNeedsTheKey()
    {
        using var client = Authorised(Factory(), key: null);

        var response = await client.GetAsync("/v1/verdict/local-20261204-101500-abc123/1");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [GitFact]
    public async Task ARefusedBundleIsAnsweredWithTheReasonsAndNoPrUrl()
    {
        using var world = await GateWorld.CreateAsync();
        await world.WriteAndCommitAsync("CODEOWNERS", "* @evil\n", "Take over");
        using var client = Authorised(Factory(world));
        using var form = Form(Metadata(world), await world.BundleAsync(), Encoding.UTF8.GetBytes(world.ResultJson()));

        var response = await client.PostAsync("/v1/publish", form);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("refused", json.RootElement.GetProperty("verdict").GetString());
        Assert.Contains(json.RootElement.GetProperty("reasons").EnumerateArray(), r => r.GetString()!.Contains("CODEOWNERS", StringComparison.Ordinal));
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("pr_url").ValueKind);
    }

    [Fact]
    public void TheServiceWillNotStartWithoutAGateKey()
    {
        var failure = StartupFailure(() => Factory(config: new() { ["NIGHTSHIFT_GATE_KEY"] = string.Empty }));

        Assert.Contains("NIGHTSHIFT_GATE_KEY", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void TheWriteTokenMayBeAbsentInDevelopmentButNotInProduction()
    {
        using var development = Factory(development: true).CreateClient();
        Assert.NotNull(development);

        var failure = StartupFailure(() => Factory(development: false, config: new() { ["NIGHTSHIFT_GITHUB_WRITE_TOKEN"] = string.Empty }));

        Assert.Contains("NIGHTSHIFT_GITHUB_WRITE_TOKEN", failure, StringComparison.Ordinal);
    }

    // When startup throws, app.Run() disposes the host while WebApplicationFactory may still be using
    // it, so under load the factory can surface an ObjectDisposedException in place of the startup
    // error. Only that race is retried, with a fresh factory; any other outcome is returned as is.
    private static string StartupFailure(Func<WebApplicationFactory<GatekeeperApp>> create)
    {
        string text = string.Empty;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var failure = Record.Exception(() => create().CreateClient());
            Assert.NotNull(failure);
            text = ChainText(failure) + failure;
            if (!IsDisposalRace(failure))
            {
                return text;
            }
        }

        return text;
    }

    private static bool IsDisposalRace(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is OptionsValidationException)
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
    public void TheKeyAndTokenAreNeverPartOfTheOptionsText()
    {
        using var factory = Factory(config: new() { ["NIGHTSHIFT_GITHUB_WRITE_TOKEN"] = "ghp_secretsecretsecret" });
        using var client = factory.CreateClient();

        var options = factory.Services.GetRequiredService<IOptions<GatekeeperOptions>>().Value;

        Assert.Equal(Key, options.GateKey);
        Assert.Equal("ghp_secretsecretsecret", options.WriteToken);
        Assert.DoesNotContain("ghp_secret", options.ToString(), StringComparison.Ordinal);
    }

    private static string ChainText(Exception? e)
    {
        var text = new StringBuilder();
        for (; e is not null; e = e.InnerException)
        {
            text.AppendLine(e.Message);
        }

        return text.ToString();
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }
    }
}
