using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nightshift.Api.Dashboard;
using Nightshift.Queue;

namespace Nightshift.Dispatch.Tests.Api;

/// <summary>An Api on a real, migrated Postgres: the real queue, intake and change listener.</summary>
internal sealed class DashboardWorld : IAsyncDisposable
{
    public const string IndexHtml = "<!doctype html><html><head><title>Nightshift</title></head><body><app-root></app-root><script src=\"main-TEST.js\" type=\"module\"></script></body></html>";
    public const string MainJs = "console.log('app');";
    public const string OAuthToken = "generated-model-token-for-tests-1234";

    private DashboardWorld(QueueDb db, ApiWorld world)
    {
        Db = db;
        World = world;
    }

    public QueueDb Db { get; }

    public ApiWorld World { get; }

    public ShiftQueue Queue => Db.Queue;

    public ChangeFeed Feed => World.Factory.Services.GetRequiredService<ChangeFeed>();

    public static async Task<DashboardWorld> CreateAsync(PostgresFixture postgres, Dictionary<string, string?>? config = null)
    {
        var db = await postgres.CreateDatabaseAsync();
        var settings = new Dictionary<string, string?>
        {
            ["NIGHTSHIFT_DB"] = db.ConnectionString,
            ["CLAUDE_CODE_OAUTH_TOKEN"] = OAuthToken,
        };
        foreach (var (name, value) in config ?? [])
        {
            settings[name] = value;
        }

        return new DashboardWorld(db, new ApiWorld(fakes: false, config: settings));
    }

    public HttpClient Client(bool token = true) => World.Dashboard(token);

    public async Task<Guid> SeedAsync(string repo = "owner/app", int issue = 1, string workbench = "claude") =>
        Assert.IsType<Enqueued>(await Queue.EnqueueAsync(new EnqueueRequest(repo, issue, "CLAUDE_CODE_OAUTH_TOKEN", workbench, "test", "main"))).Id;

    public async Task<(System.Net.HttpStatusCode Status, JsonElement Body)> GetAsync(string url)
    {
        using var client = Client();
        using var response = await client.GetAsync(url);
        return (response.StatusCode, await Parse(response));
    }

    public async Task<(System.Net.HttpStatusCode Status, JsonElement Body)> PostAsync(string url, object? body)
    {
        using var client = Client();
        using var response = await client.PostAsJsonAsync(url, body);
        return (response.StatusCode, await Parse(response));
    }

    public async ValueTask DisposeAsync()
    {
        World.Dispose();
        await Db.DisposeAsync();
    }

    /// <summary>Writes a small stand-in for the built Angular app and returns its directory (for <c>Api:DashboardDir</c>).</summary>
    public static string WritePages(string directory)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "index.html"), IndexHtml);
        File.WriteAllText(Path.Combine(directory, "main-TEST.js"), MainJs);
        File.WriteAllText(Path.Combine(directory, "styles-TEST.css"), "body{margin:0}");
        File.WriteAllText(Path.Combine(directory, "favicon.ico"), "icon");
        return directory;
    }

    private static async Task<JsonElement> Parse(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }
}
