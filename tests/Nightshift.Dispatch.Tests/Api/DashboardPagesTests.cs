using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nightshift.Api.Dashboard;

namespace Nightshift.Dispatch.Tests.Api;

/// <summary>The built app is served on the dashboard listener without the token and with the Host check; /api/ keeps the token. No database needed.</summary>
public sealed class DashboardPagesTests : IDisposable
{
    private readonly string _dir = DashboardWorld.WritePages(Path.Combine(Path.GetTempPath(), "ns-pages-" + Guid.NewGuid().ToString("N")[..8]));
    private readonly ApiWorld _world;

    public DashboardPagesTests()
    {
        _world = new ApiWorld(config: new() { ["Api:DashboardDir"] = _dir });
    }

    public void Dispose()
    {
        _world.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Not worth failing a test.
        }
    }

    private static string Csp(HttpResponseMessage response) => response.Headers.GetValues("Content-Security-Policy").Single();

    [Theory]
    [InlineData("/")]
    [InlineData("/sign-in")]
    [InlineData("/shifts/6f1c1f4e-7b4e-4a0e-9f3b-1d2a3b4c5d6e")]
    [InlineData("/index.html")]
    public async Task ThePagesAndTheAppsRoutesAreServedWithoutAToken(string path)
    {
        using var client = _world.Dashboard(token: false);

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(DashboardWorld.IndexHtml, await response.Content.ReadAsStringAsync());
        Assert.Equal("text/html", response.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task AssetsAreServedWithTheirOwnTypeAndNoToken()
    {
        using var client = _world.Dashboard(token: false);

        using var js = await client.GetAsync("/main-TEST.js");
        using var css = await client.GetAsync("/styles-TEST.css");
        using var ico = await client.GetAsync("/favicon.ico");

        Assert.Equal(DashboardWorld.MainJs, await js.Content.ReadAsStringAsync());
        Assert.Equal("text/javascript", js.Content.Headers.ContentType!.MediaType);
        Assert.Equal("text/css", css.Content.Headers.ContentType!.MediaType);
        Assert.Equal(HttpStatusCode.OK, ico.StatusCode);
    }

    [Fact]
    public async Task PagesAndAssetsStillNeedTheHostCheck()
    {
        using var client = _world.Dashboard(token: false);
        foreach (var path in new[] { "/", "/main-TEST.js", "/shifts" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Host = "evil.example:8080";

            using var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.MisdirectedRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task HeadWorksAndOtherMethodsAreNotServed()
    {
        using var client = _world.Dashboard(token: false);
        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/"));
        using var post = await client.PostAsync("/", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        using var delete = await client.DeleteAsync("/main-TEST.js");

        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        Assert.NotEqual(HttpStatusCode.OK, post.StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, delete.StatusCode);
    }

    [Theory]
    [InlineData("/missing.js")]
    [InlineData("/assets/x.png")]
    [InlineData("/..%2fnightshift.yml")]
    [InlineData("/%2e%2e/nightshift.yml")]
    [InlineData("/..\\nightshift.yml")]
    [InlineData("/index.html/..%2f..%2fnightshift.yml")]
    public async Task AMissingFileOrAPathOutsideTheDirectoryIsNotServed(string path)
    {
        using var client = _world.Dashboard(token: false);

        using var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("poller", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api/")]
    [InlineData("/api/v1/shifts")]
    [InlineData("/API/V1/SHIFTS")]
    [InlineData("/api/v1/nothing")]
    [InlineData("/api/whatever.js")]
    [InlineData("/api/v1/stream")]
    public async Task EverythingUnderApiNeedsTheTokenEvenWhenItLooksLikeAFile(string path)
    {
        using var anonymous = _world.Dashboard(token: false);
        using var wrong = _world.Dashboard(token: false);
        wrong.DefaultRequestHeaders.Authorization = new("Bearer", "not-the-token");

        using var withoutToken = await anonymous.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
        using var wrongToken = await wrong.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.Unauthorized, withoutToken.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongToken.StatusCode);
    }

    [Fact]
    public async Task AnUnknownApiPathWithTheTokenIs404NotTheApp()
    {
        using var client = _world.Dashboard();

        using var response = await client.GetAsync("/api/v1/nothing");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("app-root", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThePagesGetThePageCspAndEverythingElseTheStrictOne()
    {
        using var anonymous = _world.Dashboard(token: false);
        using var authed = _world.Dashboard();
        using var page = await anonymous.GetAsync("/");
        using var route = await anonymous.GetAsync("/shifts/abc");
        using var js = await anonymous.GetAsync("/main-TEST.js");
        using var missing = await anonymous.GetAsync("/missing.js");
        using var wrongHost = await anonymous.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/") { Headers = { Host = "evil.example" } });
        using var unauthorised = await anonymous.GetAsync("/api/v1/whoami");
        using var json = await authed.GetAsync("/api/v1/whoami");
        using var notFound = await authed.GetAsync("/api/v1/nothing");
        using var livez = await anonymous.GetAsync("/livez");

        Assert.Equal(SecurityHeaders.PageCsp, Csp(page));
        Assert.Equal(SecurityHeaders.PageCsp, Csp(route));
        Assert.Equal(SecurityHeaders.PageCsp, Csp(js));
        foreach (var response in new[] { missing, wrongHost, unauthorised, json, notFound, livez })
        {
            Assert.Equal(SecurityHeaders.StrictCsp, Csp(response));
        }

        Assert.Equal("nosniff", page.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", page.Headers.GetValues("X-Frame-Options").Single());
    }

    [Fact]
    public void ThePageCspAllowsOnlyTheOwnOriginAndNothingInline()
    {
        Assert.Equal(
            "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; font-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'",
            SecurityHeaders.PageCsp);
        Assert.DoesNotContain("unsafe", SecurityHeaders.PageCsp, StringComparison.Ordinal);
        Assert.DoesNotContain("data:", SecurityHeaders.PageCsp, StringComparison.Ordinal);
        Assert.DoesNotContain("*", SecurityHeaders.PageCsp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheWebhookListenerServesNoPages()
    {
        using var client = _world.Webhook();

        using var response = await client.GetAsync("/");
        using var asset = await client.GetAsync("/main-TEST.js");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, asset.StatusCode);
    }

    // ---- every /api/ route is behind the guard ----

    [Fact]
    public async Task EveryRegisteredRouteIsUnderApiAndRefusesAnonymousWrongHostAndNonJsonWrites()
    {
        var routes = _world.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        Assert.True(routes.Count >= 9, $"expected the dashboard's routes in the endpoint data source, found {routes.Count}");

        foreach (var route in routes)
        {
            var pattern = route.RoutePattern.RawText!;
            Assert.StartsWith("/api/", pattern, StringComparison.Ordinal);
            var url = pattern.Replace("{id}", Guid.NewGuid().ToString("D"), StringComparison.Ordinal);
            Assert.DoesNotContain('{', url);
            var methods = route.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods;
            Assert.NotEmpty(methods);

            foreach (var method in methods)
            {
                using var anonymous = _world.Dashboard(token: false);
                using var noToken = new HttpRequestMessage(new HttpMethod(method), url);
                noToken.Content = HttpMethods.IsGet(method) ? null : new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
                using var refused = await anonymous.SendAsync(noToken, HttpCompletionOption.ResponseHeadersRead);
                Assert.True(refused.StatusCode == HttpStatusCode.Unauthorized, $"{method} {url} answered {(int)refused.StatusCode} without a token");

                using var withToken = _world.Dashboard();
                using var wrongHost = new HttpRequestMessage(new HttpMethod(method), url);
                wrongHost.Headers.Host = "evil.example:8080";
                using var misdirected = await withToken.SendAsync(wrongHost, HttpCompletionOption.ResponseHeadersRead);
                Assert.True(misdirected.StatusCode == HttpStatusCode.MisdirectedRequest, $"{method} {url} answered {(int)misdirected.StatusCode} for a foreign Host");

                if (!HttpMethods.IsGet(method))
                {
                    using var form = new HttpRequestMessage(new HttpMethod(method), url) { Content = new StringContent("a=b", System.Text.Encoding.UTF8, "application/x-www-form-urlencoded") };
                    using var notJson = await withToken.SendAsync(form, HttpCompletionOption.ResponseHeadersRead);
                    Assert.True(notJson.StatusCode == HttpStatusCode.UnsupportedMediaType, $"{method} {url} answered {(int)notJson.StatusCode} to a form");
                }
            }
        }
    }

    [Fact]
    public async Task TheTokenInTheQueryStringOrACookieOpensNothing()
    {
        using var client = _world.Dashboard(token: false);
        using var query = await client.GetAsync($"/api/v1/whoami?token={_world.Token}&access_token={_world.Token}");
        using var cookie = new HttpRequestMessage(HttpMethod.Get, "/api/v1/whoami");
        cookie.Headers.Add("Cookie", $"token={_world.Token}; Authorization=Bearer {_world.Token}");
        using var withCookie = await client.SendAsync(cookie);

        Assert.Equal(HttpStatusCode.Unauthorized, query.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, withCookie.StatusCode);
    }
}

/// <summary>Without <c>Api:DashboardDir</c> there are no pages; with one that has no index.html the Api will not start.</summary>
public sealed class DashboardPagesConfigTests
{
    [Fact]
    public async Task WithoutADashboardDirTheListenerServesTheApiAndNoPages()
    {
        using var world = new ApiWorld();
        using var client = world.Dashboard(token: false);

        using var page = await client.GetAsync("/");
        using var live = await client.GetAsync("/livez");

        Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
    }

    [Fact]
    public void ADashboardDirWithoutAnIndexWillNotStart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ns-empty-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                using var world = new ApiWorld(config: new() { ["Api:DashboardDir"] = dir });
                var failure = Record.Exception(() => world.Factory.CreateClient());
                Assert.NotNull(failure);
                var text = failure.ToString();

                // When startup throws, app.Run() disposes the host while WebApplicationFactory may still use it (see
                // ApiStartupTests): only that race is retried.
                if (text.Contains("index.html", StringComparison.Ordinal))
                {
                    return;
                }

                Assert.Contains("ObjectDisposedException", text, StringComparison.Ordinal);
            }

            Assert.Fail("the startup error never surfaced");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
