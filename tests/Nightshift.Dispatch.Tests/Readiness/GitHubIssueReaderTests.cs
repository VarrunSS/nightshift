using System.Net;
using System.Text;
using Nightshift.Core.Credentials;
using Nightshift.Dispatcher.Readiness;

namespace Nightshift.Dispatch.Tests.Readiness;

/// <summary>
/// Only canned responses: nothing here talks to GitHub, and the real reader is NOT verified against live GitHub.
/// </summary>
public sealed class GitHubIssueReaderTests
{
    private const string IssueResponse = """
        {"data":{"repository":{"issueOrPullRequest":{
          "__typename":"Issue",
          "state":"OPEN",
          "title":"Fix the thing",
          "body":"It is broken.",
          "lastEditedAt":"2026-12-04T09:00:00Z",
          "author":{"login":"alice"},
          "labels":{"nodes":[{"name":"bug"},{"name":"nightshift:ready"}]},
          "timelineItems":{"nodes":[
            {"id":"LE_old","createdAt":"2026-12-03T09:00:00Z","label":{"name":"nightshift:ready"}},
            {"id":"LE_other","createdAt":"2026-12-04T12:00:00Z","label":{"name":"bug"}},
            {"id":"LE_new","createdAt":"2026-12-04T10:00:00Z","label":{"name":"nightshift:ready"}}
          ]}
        }}}}
        """;

    [Fact]
    public void AnIssueResponseBecomesASnapshotWithTheLatestReadyLabelEvent()
    {
        var snapshot = GitHubIssueReader.Parse(IssueResponse);

        Assert.Equal("OPEN", snapshot.State);
        Assert.False(snapshot.IsPullRequest);
        Assert.Equal("Fix the thing", snapshot.Title);
        Assert.Equal("It is broken.", snapshot.Body);
        Assert.Equal("alice", snapshot.Author);
        Assert.Equal(["bug", "nightshift:ready"], snapshot.Labels);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero), snapshot.LastEditedAt);
        Assert.Equal("LE_new", snapshot.ReadyLabelEventId);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero), snapshot.ReadyLabeledAt);
    }

    [Fact]
    public void ANeverEditedIssueHasNoEditTime()
    {
        var snapshot = GitHubIssueReader.Parse(IssueResponse.Replace("\"lastEditedAt\":\"2026-12-04T09:00:00Z\"", "\"lastEditedAt\":null", StringComparison.Ordinal));
        Assert.Null(snapshot.LastEditedAt);
    }

    [Fact]
    public void APullRequestIsNotAnIssue()
    {
        var snapshot = GitHubIssueReader.Parse("""{"data":{"repository":{"issueOrPullRequest":{"__typename":"PullRequest"}}}}""");
        Assert.True(snapshot.IsPullRequest);
        Assert.IsType<Skip>(ReadinessCheck.Evaluate("o/r", snapshot, ["o/r"]));
    }

    [Theory]
    [InlineData("""{"data":{"repository":{"issueOrPullRequest":null}}}""", "not found")]
    [InlineData("""{"data":{"repository":null}}""", "not found")]
    [InlineData("""{"errors":[{"message":"Bad credentials"}]}""", "Bad credentials")]
    [InlineData("not json", "not JSON")]
    public void ProblemsBecomeIssueReadExceptions(string body, string expected)
    {
        var e = Assert.Throws<IssueReadException>(() => GitHubIssueReader.Parse(body));
        Assert.Contains(expected, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRequestIsAGraphQlPostWithTheReadTokenAsBearer()
    {
        HttpRequestMessage? seen = null;
        string? sentBody = null;
        var handler = new StubHandler(async request =>
        {
            seen = request;
            sentBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(IssueResponse, Encoding.UTF8, "application/json") };
        });
        var resolver = new CredentialResolver(name => name == "READ" ? "ghs_readtoken1234" : null);
        var reader = new GitHubIssueReader(new HttpClient(handler), resolver, "env:READ");

        var snapshot = await reader.ReadAsync("Owner/App", 12, CancellationToken.None);

        Assert.Equal("LE_new", snapshot.ReadyLabelEventId);
        Assert.Equal(HttpMethod.Post, seen!.Method);
        Assert.Equal("https://api.github.com/graphql", seen.RequestUri!.ToString());
        Assert.Equal("Bearer", seen.Headers.Authorization!.Scheme);
        Assert.Equal("ghs_readtoken1234", seen.Headers.Authorization.Parameter);
        Assert.Contains("\"owner\":\"Owner\"", sentBody, StringComparison.Ordinal);
        Assert.Contains("\"number\":12", sentBody, StringComparison.Ordinal);
        Assert.Contains("LABELED_EVENT", sentBody, StringComparison.Ordinal);
        Assert.DoesNotContain("ghs_readtoken1234", sentBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFailedRequestNeverShowsTheToken()
    {
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        var reader = new GitHubIssueReader(new HttpClient(handler), new CredentialResolver(_ => "ghs_readtoken1234"), "env:READ");

        var e = await Assert.ThrowsAsync<IssueReadException>(() => reader.ReadAsync("o/r", 1, CancellationToken.None));

        Assert.Contains("401", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ghs_readtoken1234", e.Message, StringComparison.Ordinal);
    }

    private const string ListPage1 = """
        {"data":{"repository":{"issues":{
          "pageInfo":{"hasNextPage":true,"endCursor":"CURSOR1"},
          "nodes":[
            {"number":3,"timelineItems":{"nodes":[
              {"id":"LE_old","createdAt":"2026-12-03T09:00:00Z","label":{"name":"nightshift:ready"}},
              {"id":"LE_new","createdAt":"2026-12-04T10:00:00Z","label":{"name":"nightshift:ready"}},
              {"id":"LE_bug","createdAt":"2026-12-04T11:00:00Z","label":{"name":"bug"}}]}},
            {"number":4,"timelineItems":{"nodes":[]}}
          ]}}}}
        """;

    private const string ListPage2 = """
        {"data":{"repository":{"issues":{
          "pageInfo":{"hasNextPage":false,"endCursor":null},
          "nodes":[{"number":9,"timelineItems":{"nodes":[{"id":"LE_9","createdAt":"2026-12-02T09:00:00Z","label":{"name":"nightshift:ready"}}]}}]}}}}
        """;

    [Fact]
    public void AListingResponseBecomesIssueNumbersWithTheLatestReadyLabelEventAndNoText()
    {
        var (issues, next) = GitHubIssueReader.ParseList(ListPage1, "nightshift:ready");

        Assert.Equal("CURSOR1", next);
        Assert.Equal([new ReadyIssue(3, false, "LE_new"), new ReadyIssue(4, false, null)], issues);
    }

    [Theory]
    [InlineData("""{"data":{"repository":null}}""", "not found")]
    [InlineData("""{"errors":[{"message":"Bad credentials"}]}""", "Bad credentials")]
    [InlineData("not json", "not JSON")]
    public void AListingProblemBecomesAnIssueReadException(string body, string expected)
    {
        var e = Assert.Throws<IssueReadException>(() => GitHubIssueReader.ParseList(body, "nightshift:ready"));
        Assert.Contains(expected, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ListingReadsEveryPageWithTheReadTokenAndAsksOnlyForOpenIssuesWithTheLabel()
    {
        var bodies = new List<string>();
        var handler = new StubHandler(async request =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync());
            Assert.Equal("ghs_readtoken1234", request.Headers.Authorization!.Parameter);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(bodies.Count == 1 ? ListPage1 : ListPage2, Encoding.UTF8, "application/json") };
        });
        var reader = new GitHubIssueReader(new HttpClient(handler), new CredentialResolver(_ => "ghs_readtoken1234"), "env:READ");

        var issues = await reader.ListReadyAsync("Owner/App", "nightshift:ready", CancellationToken.None);

        Assert.Equal([3, 4, 9], issues.Select(i => i.Number));
        Assert.Equal(2, bodies.Count);
        Assert.Contains("states: OPEN", bodies[0], StringComparison.Ordinal);
        Assert.Contains("\"label\":\"nightshift:ready\"", bodies[0], StringComparison.Ordinal);
        Assert.Contains("\"after\":null", bodies[0], StringComparison.Ordinal);
        Assert.Contains("\"after\":\"CURSOR1\"", bodies[1], StringComparison.Ordinal);
        Assert.DoesNotContain("title", bodies[0].Replace("timelineItems", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain("body", bodies[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task AListingNeverReadsMoreThanTheMaximumNumberOfPages()
    {
        var calls = 0;
        var handler = new StubHandler(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ListPage1, Encoding.UTF8, "application/json") });
        });
        var reader = new GitHubIssueReader(new HttpClient(handler), new CredentialResolver(_ => "ghs_readtoken1234"), "env:READ");

        await reader.ListReadyAsync("o/r", "nightshift:ready", CancellationToken.None);

        Assert.Equal(GitHubIssueReader.MaxListPages, calls);
    }
}

internal sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
}
