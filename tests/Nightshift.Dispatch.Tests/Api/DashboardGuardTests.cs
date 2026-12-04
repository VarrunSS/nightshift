using System.Net;
using System.Text;
using Nightshift.Api.Dashboard;

namespace Nightshift.Dispatch.Tests.Api;

public sealed class DashboardGuardTests : IDisposable
{
    private readonly ApiWorld _world = new();

    public void Dispose() => _world.Dispose();

    [Fact]
    public async Task WhoamiAnswersOkWithTheTokenAndTheRightHost()
    {
        using var client = _world.Dashboard();

        using var response = await client.GetAsync("/api/v1/whoami");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"ok":true}""", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task EveryResponseCarriesTheSecurityHeaders()
    {
        using var client = _world.Dashboard();

        foreach (var path in new[] { "/api/v1/whoami", "/api/v1/nothing", "/livez" })
        {
            using var response = await client.GetAsync(path);

            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
            Assert.Equal(SecurityHeaders.StrictCsp, response.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Equal("no-store", response.Headers.GetValues("Cache-Control").Single());
            Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
            Assert.False(response.Headers.Contains("Set-Cookie"), "no cookies");
        }

        using var unauthorised = await _world.Dashboard(token: false).GetAsync("/api/v1/whoami");
        Assert.Equal("no-store", unauthorised.Headers.GetValues("Cache-Control").Single());
    }

    [Fact]
    public async Task TheStrictCspAllowsNothing()
    {
        Assert.Contains("default-src 'none'", SecurityHeaders.StrictCsp, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", SecurityHeaders.StrictCsp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe", SecurityHeaders.StrictCsp, StringComparison.Ordinal);
        await Task.CompletedTask;
    }

    [Theory]
    [InlineData("evil.example")]
    [InlineData("evil.example:8080")]
    [InlineData("127.0.0.1:9999")]
    [InlineData("127.0.0.1")]
    [InlineData("localhost.evil.example:8080")]
    [InlineData("[::1]:8080")]
    [InlineData("127.0.0.1:8081")]
    public async Task AHostThatIsNotOnTheAllowListIs421EvenWithTheToken(string host)
    {
        using var client = _world.Dashboard();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/whoami");
        request.Headers.Host = host;

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.MisdirectedRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("localhost:8080")]
    [InlineData("LOCALHOST:8080")]
    [InlineData("127.0.0.1:8080")]
    public async Task TheLoopbackNamesAreAccepted(string host)
    {
        using var client = _world.Dashboard();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/whoami");
        request.Headers.Host = host;

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task TheHostListIsConfigurable()
    {
        using var world = new ApiWorld(config: new() { ["Api:DashboardAllowedHosts:0"] = "nightshift.internal:8080" });
        using var client = world.Dashboard();
        using var allowed = new HttpRequestMessage(HttpMethod.Get, "/api/v1/whoami");
        allowed.Headers.Host = "nightshift.internal:8080";
        using var defaults = new HttpRequestMessage(HttpMethod.Get, "/api/v1/whoami");

        using var yes = await client.SendAsync(allowed);
        using var no = await client.SendAsync(defaults);

        Assert.Equal(HttpStatusCode.OK, yes.StatusCode);
        Assert.Equal(HttpStatusCode.MisdirectedRequest, no.StatusCode);
    }

    [Fact]
    public async Task ARequestWithoutTheTokenIs401()
    {
        using var response = await _world.Dashboard(token: false).GetAsync("/api/v1/whoami");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer", response.Headers.WwwAuthenticate.Single().Scheme);
    }

    [Fact]
    public async Task AWrongTokenIs401()
    {
        using var client = _world.Dashboard(token: false);
        client.DefaultRequestHeaders.Authorization = new("Bearer", _world.Token + "x");

        using var response = await client.GetAsync("/api/v1/whoami");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task OnlyAnAuthorizationBearerHeaderCountsNotAQueryStringACookieOrBasicAuth()
    {
        using var client = _world.Dashboard(token: false);

        using var query = await client.GetAsync($"/api/v1/whoami?token={_world.Token}&access_token={_world.Token}");
        using var cookie = new HttpRequestMessage(HttpMethod.Get, "/api/v1/whoami");
        cookie.Headers.Add("Cookie", $"token={_world.Token}; nightshift_token={_world.Token}");
        using var cookieResponse = await client.SendAsync(cookie);
        using var basic = new HttpRequestMessage(HttpMethod.Get, "/api/v1/whoami");
        basic.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"x:{_world.Token}")));
        using var basicResponse = await client.SendAsync(basic);

        Assert.Equal(HttpStatusCode.Unauthorized, query.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, cookieResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, basicResponse.StatusCode);
    }

    [Fact]
    public async Task LivezNeedsNeitherTheTokenNorAKnownHost()
    {
        using var client = _world.Dashboard(token: false);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/livez");
        request.Headers.Host = "anything.example";

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task OnlyGetAndHeadOfLivezAreUnauthenticated()
    {
        using var client = _world.Dashboard(token: false);

        using var response = await client.PostAsync("/livez", new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("POST", "application/x-www-form-urlencoded")]
    [InlineData("POST", "text/plain")]
    [InlineData("PUT", "multipart/form-data; boundary=x")]
    [InlineData("PATCH", "text/plain")]
    [InlineData("DELETE", "text/plain")]
    public async Task AStateChangingMethodWithoutJsonIs415SoAFormPostCannotBeForged(string method, string contentType)
    {
        using var client = _world.Dashboard();
        using var request = new HttpRequestMessage(new HttpMethod(method), "/api/v1/whoami") { Content = new StringContent("a=b", Encoding.UTF8) };
        request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task AStateChangingMethodWithNoContentTypeAtAllIs415()
    {
        using var client = _world.Dashboard();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/whoami");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task AJsonPostPassesTheGuardAndReachesRouting()
    {
        using var client = _world.Dashboard();

        using var response = await client.PostAsync("/api/v1/whoami", new StringContent("{}", Encoding.UTF8, "application/json"));

        // whoami is GET only: past the guard, so 405 and not 415.
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task ACrossOriginPreflightGetsNoCorsHeadersWhateverItIsAnsweredWith()
    {
        foreach (var token in new[] { true, false })
        {
            using var client = _world.Dashboard(token);
            using var request = new HttpRequestMessage(HttpMethod.Options, "/api/v1/whoami");
            request.Headers.Add("Origin", "https://evil.example");
            request.Headers.Add("Access-Control-Request-Method", "POST");
            request.Headers.Add("Access-Control-Request-Headers", "authorization, content-type");

            using var response = await client.SendAsync(request);

            Assert.False(response.IsSuccessStatusCode, $"a preflight must not succeed (was {(int)response.StatusCode})");
            var all = response.Headers.Concat(response.Content.Headers).Select(h => h.Key);
            Assert.DoesNotContain(all, name => name.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task ASimpleRequestFromAnotherOriginGetsNoCorsHeadersEither()
    {
        using var client = _world.Dashboard();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/whoami");
        request.Headers.Add("Origin", "https://evil.example");

        using var response = await client.SendAsync(request);

        Assert.DoesNotContain(response.Headers.Select(h => h.Key), name => name.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task InDevelopmentWithoutATokenNoTokenIsRequiredButTheHostCheckStillApplies()
    {
        using var world = new ApiWorld(config: new() { ["NIGHTSHIFT_DASHBOARD_TOKEN"] = null });
        using var client = world.Dashboard(token: false);
        using var bad = new HttpRequestMessage(HttpMethod.Get, "/api/v1/whoami");
        bad.Headers.Host = "evil.example";

        using var ok = await client.GetAsync("/api/v1/whoami");
        using var rejected = await client.SendAsync(bad);

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(HttpStatusCode.MisdirectedRequest, rejected.StatusCode);
    }

    [Fact]
    public async Task OutsideDevelopmentTheTokenIsRequired()
    {
        using var world = new ApiWorld(development: false);
        using var withToken = await world.Dashboard().GetAsync("/api/v1/whoami");
        using var without = await world.Dashboard(token: false).GetAsync("/api/v1/whoami");

        Assert.Equal(HttpStatusCode.OK, withToken.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, without.StatusCode);
    }
}
