using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nightshift.Api;
using Nightshift.Api.Webhook;
using Nightshift.Queue;

namespace Nightshift.Dispatch.Tests.Api;

/// <summary>The two listeners must not leak routes into each other. First against TestServer, then against real Kestrel sockets.</summary>
public sealed class ListenerTests : IDisposable
{
    private readonly ApiWorld _world = new();

    public void Dispose() => _world.Dispose();

    [Theory]
    [InlineData("GET", "/webhook/github")]
    [InlineData("PUT", "/webhook/github")]
    [InlineData("DELETE", "/webhook/github")]
    [InlineData("POST", "/webhook/github/")]
    [InlineData("POST", "/Webhook/GitHub")]
    [InlineData("POST", "/webhook")]
    [InlineData("POST", "/")]
    [InlineData("GET", "/")]
    [InlineData("GET", "/livez")]
    [InlineData("GET", "/api/v1/whoami")]
    [InlineData("POST", "/api/v1/whoami")]
    [InlineData("OPTIONS", "/webhook/github")]
    public async Task OnTheWebhookPortEveryOtherPathAndMethodIs404(string method, string path)
    {
        using var client = _world.Webhook();
        using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TheWebhookRouteDoesNotExistOnTheDashboardPortEvenForAValidSignedDeliveryWithTheToken()
    {
        using var client = _world.Dashboard();
        using var request = _world.Delivery(ApiWorld.Payload());

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(_world.Queue.Requests);
    }

    [Fact]
    public async Task AForgedWebhookHostHeaderOnTheDashboardPortDoesNotReachTheWebhook()
    {
        using var client = _world.Dashboard();
        using var request = _world.Delivery(ApiWorld.Payload());
        request.Headers.Host = "127.0.0.1:8081";

        using var response = await client.SendAsync(request);

        Assert.NotEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Empty(_world.Queue.Requests);
    }

    [Fact]
    public async Task APortThatIsNeitherListenerGetsNothing()
    {
        using var client = _world.Client(9999);

        using var response = await client.GetAsync("/api/v1/whoami");
        using var hook = await client.SendAsync(_world.Delivery(ApiWorld.Payload()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, hook.StatusCode);
        Assert.Empty(_world.Queue.Requests);
    }

    [Fact]
    public async Task ARequestWithNoLocalPortAtAllFailsClosed()
    {
        using var client = _world.Factory.CreateClient();

        using var response = await client.GetAsync("/api/v1/whoami");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public async Task RealKestrelSocketsKeepTheRoutesApart()
    {
        int dashboard = FreePort(), webhook = FreePort();
        var queue = new FakeEnqueuer();
        var secret = _world.WebhookSecret;
        var token = _world.Token;
        var app = ApiHost.Build(
            [
                "--environment=Development",
                $"--Api:ConfigPath={_world.ConfigPath}",
                $"--Api:DashboardPort={dashboard}",
                $"--Api:WebhookPort={webhook}",
                $"--NIGHTSHIFT_WEBHOOK_SECRET={secret}",
                $"--NIGHTSHIFT_DASHBOARD_TOKEN={token}",
                "--NIGHTSHIFT_DB=Host=unused;Database=unused",
            ],
            builder =>
            {
                builder.Services.RemoveAll<IShiftEnqueuer>();
                builder.Services.AddSingleton<IShiftEnqueuer>(queue);
                builder.Services.RemoveAll<IWebhookDeliveries>();
                builder.Services.AddSingleton<IWebhookDeliveries>(new FakeDeliveries());
                ApiWorld.RemoveDatabaseServices(builder.Services);
            });
        await app.StartAsync();
        try
        {
            using var http = new HttpClient();
            http.DefaultRequestHeaders.Authorization = new("Bearer", token);
            var hook = new Uri($"http://127.0.0.1:{webhook}/webhook/github");

            // The webhook route works on its own port.
            using (var good = _world.Delivery(ApiWorld.Payload()))
            {
                good.RequestUri = hook;
                using var response = await http.SendAsync(good);
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            }

            // The dashboard routes do not exist there, and the webhook route does not exist on the dashboard port.
            using (var response = await http.GetAsync($"http://127.0.0.1:{webhook}/api/v1/whoami"))
            {
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }

            using (var response = await http.GetAsync($"http://127.0.0.1:{webhook}/livez"))
            {
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }

            using (var leak = _world.Delivery(ApiWorld.Payload(issue: 8)))
            {
                leak.RequestUri = new Uri($"http://127.0.0.1:{dashboard}/webhook/github");
                using var response = await http.SendAsync(leak);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }

            using (var response = await http.GetAsync($"http://127.0.0.1:{dashboard}/api/v1/whoami"))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            using (var response = await new HttpClient().GetAsync($"http://127.0.0.1:{dashboard}/api/v1/whoami"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }

            using (var rebinding = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{dashboard}/api/v1/whoami"))
            {
                rebinding.Headers.Host = "attacker.example";
                using var response = await http.SendAsync(rebinding);
                Assert.Equal(HttpStatusCode.MisdirectedRequest, response.StatusCode);
            }

            // Only the one delivery to the webhook port was queued.
            Assert.Single(queue.Requests);

            // Both listeners are bound to loopback.
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
            Assert.Equal(2, addresses.Count);
            Assert.All(addresses, a => Assert.StartsWith("http://127.0.0.1:", a, StringComparison.Ordinal));
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
