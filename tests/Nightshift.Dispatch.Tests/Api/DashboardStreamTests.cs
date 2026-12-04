using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nightshift.Api;
using Nightshift.Api.Dashboard;
using Nightshift.Queue;

namespace Nightshift.Dispatch.Tests.Api;

/// <summary>A reader of one SSE response: the lines the server has sent, with a deadline so a missing one fails the test.</summary>
internal sealed class SseReader(HttpResponseMessage response, StreamReader reader) : IDisposable
{
    public HttpStatusCode Status => response.StatusCode;

    public HttpResponseMessage Response => response;

    public static async Task<SseReader> OpenAsync(HttpClient client, string url = "/api/v1/stream", string? lastEventId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (lastEventId is not null)
        {
            request.Headers.Add("Last-Event-ID", lastEventId);
        }

        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        return new SseReader(response, new StreamReader(await response.Content.ReadAsStreamAsync()));
    }

    /// <summary>The next line, or fails after ten seconds.</summary>
    public async Task<string> LineAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await reader.ReadLineAsync(timeout.Token) ?? throw new EndOfStreamException("the stream ended");
    }

    /// <summary>Reads lines until one starts with <paramref name="prefix"/>; returns everything read, that line last.</summary>
    public async Task<List<string>> UntilAsync(string prefix)
    {
        var lines = new List<string>();
        while (true)
        {
            var line = await LineAsync();
            lines.Add(line);
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                return lines;
            }
        }
    }

    /// <summary>The next complete message (the lines up to a blank one), skipping comments and the retry hint.</summary>
    public async Task<(string? Id, string Event, string Data)> MessageAsync()
    {
        string? id = null;
        var evt = string.Empty;
        var data = string.Empty;
        while (true)
        {
            var line = await LineAsync();
            if (line.Length == 0)
            {
                if (evt.Length > 0)
                {
                    return (id, evt, data);
                }

                continue;
            }

            if (line.StartsWith("id: ", StringComparison.Ordinal))
            {
                id = line[4..];
            }
            else if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                evt = line[7..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                data = line[6..];
            }
        }
    }

    public void Dispose()
    {
        reader.Dispose();
        response.Dispose();
    }
}

/// <summary>SSE against the real change listener on Postgres.</summary>
[Collection(PostgresTests.Name)]
[Trait("Category", "Docker")]
public sealed class DashboardStreamTests(PostgresFixture postgres)
{
    [DockerFact]
    public async Task AnInsertReachesAConnectedClientAsAnIdAndAKindWithNoText()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        using var client = world.Client();
        using var stream = await SseReader.OpenAsync(client);
        await world.Feed.Listening;
        Assert.Equal(HttpStatusCode.OK, stream.Status);
        Assert.Equal("text/event-stream", stream.Response.Content.Headers.ContentType!.MediaType);

        var id = await world.SeedAsync(issue: 4);
        var created = await stream.MessageAsync();
        await world.Queue.AppendEventAsync(id, "claimed", """{"text":"never on the stream"}""");
        var evt = await stream.MessageAsync();

        Assert.Equal("change", created.Event);
        Assert.Equal($$"""{"shift":"{{id:D}}","kind":"created"}""", created.Data);
        Assert.Equal($$"""{"shift":"{{id:D}}","kind":"event"}""", evt.Data);
        Assert.True(long.Parse(evt.Id!, System.Globalization.CultureInfo.InvariantCulture) > long.Parse(created.Id!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.DoesNotContain("never on the stream", evt.Data, StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task AStateChangeIsAChangeButAHeartbeatOfALeaseIsNot()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        var id = await world.SeedAsync();
        using var client = world.Client();
        using var stream = await SseReader.OpenAsync(client);
        await world.Feed.Listening;

        var claimed = (await world.Queue.ClaimAsync("d1", new ClaimCaps(5, 5, 5)))!;
        var change = await stream.MessageAsync();
        await world.Queue.HeartbeatAsync(id, "d1", claimed.Attempt);
        await world.Queue.CompleteAsync(id, "d1", claimed.Attempt, ShiftState.Succeeded, "ok");
        var next = await stream.MessageAsync();

        Assert.Contains("\"updated\"", change.Data, StringComparison.Ordinal);
        Assert.Contains("\"updated\"", next.Data, StringComparison.Ordinal);
        Assert.Equal(1, long.Parse(next.Id!, System.Globalization.CultureInfo.InvariantCulture) - long.Parse(change.Id!, System.Globalization.CultureInfo.InvariantCulture));
    }

    [DockerFact]
    public async Task AnIdleStreamGetsAHeartbeatCommentEveryInterval()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres, new() { ["Api:StreamHeartbeat"] = "00:00:00.150" });
        using var client = world.Client();
        using var stream = await SseReader.OpenAsync(client);

        var lines = await stream.UntilAsync(": keepalive");
        var more = await stream.UntilAsync(": keepalive");

        Assert.Contains("retry: 3000", lines);
        Assert.NotEmpty(more);
    }

    [DockerFact]
    public async Task LastEventIdReplaysOneChangePerShiftSinceThen()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        var a = await world.SeedAsync(issue: 1);
        var b = await world.SeedAsync(issue: 2);
        await world.Queue.AppendEventAsync(a, "claimed");
        var seenAll = await world.Queue.LatestChangeIdAsync();
        var c = await world.SeedAsync(issue: 3);
        await world.Queue.AppendEventAsync(b, "claimed");
        using var client = world.Client();

        using var stream = await SseReader.OpenAsync(client, lastEventId: seenAll.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var first = await stream.MessageAsync();
        var second = await stream.MessageAsync();

        Assert.Equal(new[] { c, b }.Select(i => i.ToString("D")).OrderBy(x => x, StringComparer.Ordinal), new[] { first, second }.Select(m => JsonDocument.Parse(m.Data).RootElement.GetProperty("shift").GetString()!).OrderBy(x => x, StringComparer.Ordinal));
        Assert.True(long.Parse(first.Id!, System.Globalization.CultureInfo.InvariantCulture) < long.Parse(second.Id!, System.Globalization.CultureInfo.InvariantCulture));
    }

    [DockerFact]
    public async Task ReconnectingAtTheLatestIdReplaysNothingAndThenFollowsLiveChanges()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        await world.SeedAsync(issue: 1);
        var latest = await world.Queue.LatestChangeIdAsync();
        using var client = world.Client();
        using var stream = await SseReader.OpenAsync(client, lastEventId: latest.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await world.Feed.Listening;

        var live = await world.SeedAsync(issue: 2);
        var message = await stream.MessageAsync();

        Assert.Contains(live.ToString("D"), message.Data, StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task AnIdFromBeforeADatabaseResetOrTooFarBackIsToldToResynchronise()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres, new() { ["Api:StreamReplayLimit"] = "2" });
        using var client = world.Client();

        for (var issue = 1; issue <= 4; issue++)
        {
            await world.SeedAsync(issue: issue);
        }

        using var tooFar = await SseReader.OpenAsync(client, lastEventId: "0");
        var resync = await tooFar.MessageAsync();
        using var fromTheFuture = await SseReader.OpenAsync(client, lastEventId: "999999");
        var future = await fromTheFuture.MessageAsync();

        Assert.Equal("resync", resync.Event);
        Assert.Equal("resync", future.Event);
    }

    [DockerFact]
    public async Task AMoreClientsThanTheCapIs503AndASlotFreesWhenAClientLeaves()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres, new() { ["Api:MaxStreamClients"] = "1" });
        using var client = world.Client();
        var first = await SseReader.OpenAsync(client);

        using (var second = await SseReader.OpenAsync(client))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, second.Status);
            Assert.True(second.Response.Headers.Contains("Retry-After"));
        }

        first.Dispose();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (world.Feed.ClientCount > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        using var third = await SseReader.OpenAsync(client);
        Assert.Equal(HttpStatusCode.OK, third.Status);
    }

    [DockerTheory]
    [InlineData("/api/v1/stream?token=TOKEN")]
    [InlineData("/api/v1/stream?access_token=TOKEN")]
    [InlineData("/api/v1/stream?Authorization=Bearer%20TOKEN")]
    public async Task ATokenInTheQueryStringIsNeverAccepted(string url)
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        using var client = world.Client(token: false);

        using var response = await client.GetAsync(url.Replace("TOKEN", world.World.Token, StringComparison.Ordinal), HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [DockerFact]
    public async Task TheStreamNeedsTheHostCheckToo()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        using var client = world.Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/stream");
        request.Headers.Host = "evil.example:8080";

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.MisdirectedRequest, response.StatusCode);
    }
}

/// <summary>The fan-out on its own: bounded buffers, the client cap and what it ignores. No database.</summary>
public sealed class ChangeFeedTests
{
    private static ChangeFeed Feed(int buffer = 3, int clients = 2) =>
        new(new ApiOptions { StreamBufferSize = buffer, MaxStreamClients = clients }, new ConfigurationBuilder().Build(), NullLogger<ChangeFeed>.Instance);

    private static ShiftChange Change(long id) => new(id, Guid.NewGuid(), "updated");

    [Fact]
    public void AClientThatDoesNotReadIsDroppedWhenItsBufferFillsAndTheOthersKeepGoing()
    {
        var feed = Feed(buffer: 3, clients: 3);
        using var slow = feed.TrySubscribe()!;
        using var keen = feed.TrySubscribe()!;

        for (var i = 1; i <= 5; i++)
        {
            feed.Publish(Change(i));
            Assert.True(keen.Reader.TryRead(out var seen));
            Assert.Equal(i, seen.Id);
        }

        Assert.True(slow.Dropped);
        Assert.False(keen.Dropped);
        Assert.Equal(1, feed.ClientCount);
        Assert.True(slow.Reader.Completion.IsCompleted || slow.Reader.TryPeek(out _), "its stream ends after what it had buffered");
    }

    [Fact]
    public void ThereIsAClientCapAndALeavingClientFreesASlot()
    {
        var feed = Feed(clients: 2);
        var one = feed.TrySubscribe();
        var two = feed.TrySubscribe();

        Assert.NotNull(one);
        Assert.NotNull(two);
        Assert.Null(feed.TrySubscribe());

        one.Dispose();

        using var three = feed.TrySubscribe();
        Assert.NotNull(three);
        two.Dispose();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"id":"x","shift":"y","kind":"z"}""")]
    [InlineData("""{"id":1,"shift":"not-a-guid","kind":"created"}""")]
    public void ANotificationThatIsNotOursIsIgnored(string payload)
    {
        var feed = Feed();
        using var client = feed.TrySubscribe()!;

        feed.OnNotification(payload);

        Assert.False(client.Reader.TryRead(out _));
    }

    [Fact]
    public void ANotificationIsPassedOnWithItsIdShiftAndKind()
    {
        var feed = Feed();
        using var client = feed.TrySubscribe()!;
        var shift = Guid.NewGuid();

        feed.OnNotification($$"""{"id":42,"shift":"{{shift}}","kind":"created"}""");

        Assert.True(client.Reader.TryRead(out var change));
        Assert.Equal(new ShiftChange(42, shift, "created"), change);
    }
}
