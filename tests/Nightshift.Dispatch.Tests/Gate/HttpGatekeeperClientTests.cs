using System.Net;
using System.Text;
using System.Text.Json;
using Nightshift.Core.Credentials;
using Nightshift.Dispatcher.Gate;
using Nightshift.Dispatch.Tests.Readiness;

namespace Nightshift.Dispatch.Tests.Gate;

public sealed class HttpGatekeeperClientTests
{
    private const string Key = "gate-key-0123456789";
    private static readonly PublishMetadata Metadata = new("0a1b2c3d-0000-4000-8000-000000000001", "owner/app", "main", new string('a', 40), 42, 2);

    private static HttpGatekeeperClient Client(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) =>
        new(new HttpClient(new StubHandler(respond)), new Uri("http://gate.test:7171/"), new CredentialResolver(name => name == "GATE" ? Key : null), "env:GATE");

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task PublishSendsAMultipartWithMetadataBundleAndResultAndTheBearerKey()
    {
        var parts = new Dictionary<string, (string? FileName, byte[] Bytes)>();
        HttpRequestMessage? seen = null;
        var client = Client(async request =>
        {
            seen = request;
            var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
            foreach (var part in multipart)
            {
                parts[part.Headers.ContentDisposition!.Name!.Trim('"')] = (part.Headers.ContentDisposition.FileName?.Trim('"'), await part.ReadAsByteArrayAsync());
            }

            return Json("""{"verdict":"accepted","reasons":[],"head_sha":"abc123","pr_url":"https://github.com/owner/app/pull/9"}""");
        });

        var verdict = await client.PublishAsync(Metadata, "BUNDLE-BYTES"u8.ToArray(), "{\"status\":\"changes\"}"u8.ToArray(), CancellationToken.None);

        Assert.Equal(HttpMethod.Post, seen!.Method);
        Assert.Equal("http://gate.test:7171/v1/publish", seen.RequestUri!.ToString());
        Assert.Equal("Bearer", seen.Headers.Authorization!.Scheme);
        Assert.Equal(Key, seen.Headers.Authorization.Parameter);
        Assert.StartsWith("multipart/form-data", seen.Content!.Headers.ContentType!.MediaType, StringComparison.Ordinal);

        Assert.Equal(["bundle", "metadata", "result"], parts.Keys.Order(StringComparer.Ordinal));
        Assert.Null(parts["metadata"].FileName); // a form field, as the Gatekeeper reads it
        Assert.Equal("shift.bundle", parts["bundle"].FileName);
        Assert.Equal("result.json", parts["result"].FileName);
        Assert.Equal("BUNDLE-BYTES", Encoding.UTF8.GetString(parts["bundle"].Bytes));
        Assert.Equal("{\"status\":\"changes\"}", Encoding.UTF8.GetString(parts["result"].Bytes));

        using var metadata = JsonDocument.Parse(parts["metadata"].Bytes);
        var root = metadata.RootElement;
        Assert.Equal(["attempt", "base_ref", "base_sha", "issue_number", "repo", "shift_id"], root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(Metadata.ShiftId, root.GetProperty("shift_id").GetString());
        Assert.Equal("owner/app", root.GetProperty("repo").GetString());
        Assert.Equal("main", root.GetProperty("base_ref").GetString());
        Assert.Equal(new string('a', 40), root.GetProperty("base_sha").GetString());
        Assert.Equal(42, root.GetProperty("issue_number").GetInt32());
        Assert.Equal(2, root.GetProperty("attempt").GetInt32());

        Assert.True(verdict.Accepted);
        Assert.Equal("abc123", verdict.HeadSha);
        Assert.Equal("https://github.com/owner/app/pull/9", verdict.PrUrl);
    }

    [Fact]
    public async Task ARefusalCarriesItsReasons()
    {
        var client = Client(_ => Task.FromResult(Json("""{"verdict":"refused","reasons":["protected path .github/workflows/ci.yml","secret found"],"head_sha":null,"pr_url":null}""")));

        var verdict = await client.PublishAsync(Metadata, new byte[1], new byte[1], CancellationToken.None);

        Assert.False(verdict.Accepted);
        Assert.Equal(["protected path .github/workflows/ci.yml", "secret found"], verdict.Reasons);
        Assert.Null(verdict.PrUrl);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, false)]
    public async Task OnlyServerSideTroubleIsWorthRetrying(HttpStatusCode status, bool retriable)
    {
        var client = Client(_ => Task.FromResult(new HttpResponseMessage(status)));

        var e = await Assert.ThrowsAsync<GatekeeperException>(() => client.PublishAsync(Metadata, new byte[1], new byte[1], CancellationToken.None));

        Assert.Equal(retriable, e.Retriable);
        Assert.DoesNotContain(Key, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANetworkFailureIsRetriable()
    {
        var client = Client(_ => throw new HttpRequestException("connection refused"));
        var e = await Assert.ThrowsAsync<GatekeeperException>(() => client.PublishAsync(Metadata, new byte[1], new byte[1], CancellationToken.None));
        Assert.True(e.Retriable);
    }

    [Theory]
    [InlineData("""{"verdict":"maybe","reasons":[]}""")]
    [InlineData("""{"verdict":"accepted","reasons":[],"pr_url":null}""")]
    [InlineData("not json")]
    [InlineData("null")]
    public async Task AnswersThatAreNotAVerdictAreErrors(string body)
    {
        var client = Client(_ => Task.FromResult(Json(body)));
        var e = await Assert.ThrowsAsync<GatekeeperException>(() => client.PublishAsync(Metadata, new byte[1], new byte[1], CancellationToken.None));
        Assert.False(e.Retriable);
    }

    [Fact]
    public async Task ANoCredentialFailsBeforeAnythingIsSent()
    {
        var sent = false;
        var client = new HttpGatekeeperClient(
            new HttpClient(new StubHandler(_ =>
            {
                sent = true;
                return Task.FromResult(Json("{}"));
            })),
            new Uri("http://gate.test/"),
            new CredentialResolver(_ => null),
            "env:GATE");

        await Assert.ThrowsAsync<GatekeeperException>(() => client.PublishAsync(Metadata, new byte[1], new byte[1], CancellationToken.None));
        Assert.False(sent);
    }

    [Fact]
    public async Task GetVerdictAsksForTheShiftAndAttemptAndMapsNoneToNullAndAMissingEndpointToAnError()
    {
        HttpRequestMessage? seen = null;
        var found = Client(request =>
        {
            seen = request;
            return Task.FromResult(Json("""{"verdict":"refused","reasons":["no"],"head_sha":null,"pr_url":null}"""));
        });

        var verdict = await found.GetVerdictAsync(Metadata.ShiftId, 3, CancellationToken.None);

        Assert.Equal(HttpMethod.Get, seen!.Method);
        Assert.Equal($"http://gate.test:7171/v1/verdict/{Metadata.ShiftId}/3", seen.RequestUri!.ToString());
        Assert.Equal(Key, seen.Headers.Authorization!.Parameter);
        Assert.False(verdict!.Accepted);

        var none = Client(_ => Task.FromResult(Json("""{"verdict":"none"}""")));
        Assert.Null(await none.GetVerdictAsync(Metadata.ShiftId, 3, CancellationToken.None));

        // A 404 means the endpoint does not exist: never read that as "no verdict", which would rerun a shift that may be published.
        var missing = Client(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        await Assert.ThrowsAsync<GatekeeperException>(() => missing.GetVerdictAsync(Metadata.ShiftId, 3, CancellationToken.None));
    }
}
