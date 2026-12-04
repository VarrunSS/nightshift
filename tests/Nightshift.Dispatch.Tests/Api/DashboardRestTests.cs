using System.Net;
using System.Text.Json;
using Nightshift.Queue;
using Nightshift.Queue.Artifacts;

namespace Nightshift.Dispatch.Tests.Api;

/// <summary>The dashboard's REST endpoints against the real queue on Postgres.</summary>
[Collection(PostgresTests.Name)]
[Trait("Category", "Docker")]
public sealed class DashboardRestTests(PostgresFixture postgres)
{
    private static IEnumerable<string> Ids(JsonElement page) => page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!);

    // ---- listing ----

    [DockerFact]
    public async Task TheShiftListIsNewestFirstWithKeysetPagingAndNoRepeats()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        var ids = new List<Guid>();
        for (var issue = 1; issue <= 5; issue++)
        {
            ids.Add(await world.SeedAsync(issue: issue));
        }

        var (status, first) = await world.GetAsync("/api/v1/shifts?limit=2");
        var (_, second) = await world.GetAsync($"/api/v1/shifts?limit=2&before={first.GetProperty("next").GetString()}");
        var (_, third) = await world.GetAsync($"/api/v1/shifts?limit=2&before={second.GetProperty("next").GetString()}");

        Assert.Equal(HttpStatusCode.OK, status);
        var all = Ids(first).Concat(Ids(second)).Concat(Ids(third)).ToList();
        Assert.Equal(ids.AsEnumerable().Reverse().Select(i => i.ToString("D")), all);
        Assert.Equal(JsonValueKind.Null, third.GetProperty("next").ValueKind);
        var item = first.GetProperty("items")[0];
        Assert.Equal(["id", "repo", "issue", "state", "workbench", "baseRef", "baseSha", "source", "attempt", "cancelRequested", "reason", "prUrl", "queuedAt", "finishedAt"], item.EnumerateObject().Select(p => p.Name));
        Assert.Equal(("owner/app", "queued", "test"), (item.GetProperty("repo").GetString(), item.GetProperty("state").GetString(), item.GetProperty("source").GetString()));
    }

    [DockerFact]
    public async Task TheListFiltersByStateAndRepoAndActiveMeansEverythingNotFinished()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        var queued = await world.SeedAsync(issue: 1);
        var running = await world.SeedAsync(issue: 2);
        var other = await world.SeedAsync("owner/own", 3, "smoke");
        var claimed = (await world.Queue.ClaimAsync("d1", new ClaimCaps(5, 5, 5)))!;
        Assert.Equal(queued, claimed.Id);
        await world.Queue.CompleteAsync(claimed.Id, "d1", claimed.Attempt, ShiftState.Failed, "boom");

        var (_, failed) = await world.GetAsync("/api/v1/shifts?state=failed");
        var (_, active) = await world.GetAsync("/api/v1/shifts?state=active");
        var (_, ownerOwn) = await world.GetAsync("/api/v1/shifts?repo=Owner/Own");
        var (_, both) = await world.GetAsync("/api/v1/shifts?state=queued&repo=owner/app");

        Assert.Equal([queued.ToString("D")], Ids(failed));
        Assert.Equal(new HashSet<string> { running.ToString("D"), other.ToString("D") }, Ids(active).ToHashSet());
        Assert.Equal([other.ToString("D")], Ids(ownerOwn));
        Assert.Equal([running.ToString("D")], Ids(both));
    }

    [DockerTheory]
    [InlineData("state=bogus")]
    [InlineData("repo=not-a-repo")]
    [InlineData("repo=../x")]
    [InlineData("limit=0")]
    [InlineData("limit=101")]
    [InlineData("limit=abc")]
    [InlineData("limit=-1")]
    [InlineData("before=not-a-guid")]
    [InlineData("before=00000000-0000-0000-0000-000000000000")]
    public async Task ABadFilterIs400WithFixedText(string query)
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);

        var (status, body) = await world.GetAsync($"/api/v1/shifts?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var echoed = query.Split('=')[1];
        Assert.True(echoed.Length < 4 || !body.GetProperty("error").GetString()!.Contains(echoed, StringComparison.Ordinal), "the error text never echoes the request");
    }

    [DockerFact]
    public async Task TheLimitMayBeAsHighAsOneHundred()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);

        var (status, _) = await world.GetAsync("/api/v1/shifts?limit=100");

        Assert.Equal(HttpStatusCode.OK, status);
    }

    // ---- detail and transcript ----

    [DockerFact]
    public async Task TheDetailHasTheShiftItsTimelineAndItsArtifacts()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        var id = await world.SeedAsync(issue: 9);
        await world.Queue.AppendEventAsync(id, "claimed", """{"dispatcher":"d1"}""");
        await world.Queue.AppendEventAsync(id, "refused", """{"reasons":["<b>bold</b>"]}""");
        await world.Queue.SaveArtifactsAsync(id, 1, new ArtifactWrite
        {
            Transcript = "a\nb\n",
            TranscriptBytes = 4,
            Summary = "<script>x</script> done",
            Changes = new PatchStats([new ChangedFile("src/a.cs", 3, 1, false), new ChangedFile("logo.png", null, null, true)], 2),
            Verdict = "refused",
            VerdictReasons = ["touches CODEOWNERS"],
        });

        var (status, body) = await world.GetAsync($"/api/v1/shifts/{id}");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["shift", "events", "eventsTruncated", "artifacts"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(9, body.GetProperty("shift").GetProperty("issue").GetInt32());
        var events = body.GetProperty("events").EnumerateArray().ToList();
        Assert.Equal(["claimed", "refused"], events.Select(e => e.GetProperty("kind").GetString()));
        Assert.Equal("<b>bold</b>", events[1].GetProperty("data").GetProperty("reasons")[0].GetString());
        var artifacts = body.GetProperty("artifacts");
        Assert.Equal("<script>x</script> done", artifacts.GetProperty("summary").GetString());
        Assert.Equal("refused", artifacts.GetProperty("verdict").GetString());
        Assert.Equal(["touches CODEOWNERS"], artifacts.GetProperty("verdictReasons").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal(2, artifacts.GetProperty("changedFilesTotal").GetInt32());
        Assert.Equal(3, artifacts.GetProperty("changedFiles")[0].GetProperty("added").GetInt32());
        Assert.True(artifacts.GetProperty("changedFiles")[1].GetProperty("binary").GetBoolean());
        Assert.Equal((true, 2), (artifacts.GetProperty("transcript").GetProperty("available").GetBoolean(), artifacts.GetProperty("transcript").GetProperty("lines").GetInt32()));
        Assert.False(artifacts.TryGetProperty("transcriptText", out _), "the transcript is fetched separately");
    }

    [DockerFact]
    public async Task ADetailWithoutArtifactsHasNullAndAnUnknownShiftIs404()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        var id = await world.SeedAsync();

        var (_, body) = await world.GetAsync($"/api/v1/shifts/{id}");
        var (unknown, _) = await world.GetAsync($"/api/v1/shifts/{Guid.NewGuid()}");
        var (malformed, _) = await world.GetAsync("/api/v1/shifts/not-a-guid");

        Assert.Equal(JsonValueKind.Null, body.GetProperty("artifacts").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, unknown);
        Assert.Equal(HttpStatusCode.NotFound, malformed);
    }

    [DockerFact]
    public async Task TheTranscriptIsJsonLinesPagedAndAMissingOneIs404()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        var id = await world.SeedAsync();
        var bare = await world.SeedAsync(issue: 2);
        await world.Queue.SaveArtifactsAsync(id, 1, new ArtifactWrite { Transcript = string.Join('\n', Enumerable.Range(0, 7).Select(i => $"<img src=x onerror=alert({i})>")) + "\n", TranscriptBytes = 100, TranscriptTruncated = true });

        var (_, first) = await world.GetAsync($"/api/v1/shifts/{id}/transcript?limit=5");
        var (_, rest) = await world.GetAsync($"/api/v1/shifts/{id}/transcript?from={first.GetProperty("next").GetInt32()}&limit=5");
        var (noTranscript, _) = await world.GetAsync($"/api/v1/shifts/{bare}/transcript");
        var (unknown, _) = await world.GetAsync($"/api/v1/shifts/{Guid.NewGuid()}/transcript");
        var (badLimit, _) = await world.GetAsync($"/api/v1/shifts/{id}/transcript?limit=1001");
        var (badFrom, _) = await world.GetAsync($"/api/v1/shifts/{id}/transcript?from=-3");

        Assert.Equal(5, first.GetProperty("lines").GetArrayLength());
        Assert.Equal(7, first.GetProperty("total").GetInt32());
        Assert.Equal(5, first.GetProperty("next").GetInt32());
        Assert.True(first.GetProperty("truncated").GetBoolean());
        Assert.Equal("<img src=x onerror=alert(0)>", first.GetProperty("lines")[0].GetString());
        Assert.Equal(2, rest.GetProperty("lines").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, rest.GetProperty("next").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, noTranscript);
        Assert.Equal(HttpStatusCode.NotFound, unknown);
        Assert.Equal(HttpStatusCode.BadRequest, badLimit);
        Assert.Equal(HttpStatusCode.BadRequest, badFrom);
    }

    // ---- enqueue ----

    [DockerFact]
    public async Task EnqueueQueuesAShiftWithTheDashboardSourceAndTheReposOwnWorkbenchAndBase()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);

        var (status, body) = await world.PostAsync("/api/v1/shifts", new { repo = "Owner/Own", issue = 12 });

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(("queued", "owner/own", "smoke", "develop"), (body.GetProperty("status").GetString(), body.GetProperty("repo").GetString(), body.GetProperty("workbench").GetString(), body.GetProperty("baseRef").GetString()));
        var row = await world.Db.ScalarAsync<string>("SELECT repo || '|' || issue || '|' || source || '|' || state || '|' || base_ref || '|' || workbench FROM shifts");
        Assert.Equal("owner/own|12|dashboard|queued|develop|smoke", row);
    }

    [DockerFact]
    public async Task EnqueueingTheSameIssueAgainIsAlreadyQueuedNotAnError()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        var (_, first) = await world.PostAsync("/api/v1/shifts", new { repo = "owner/app", issue = 3 });

        var (status, second) = await world.PostAsync("/api/v1/shifts", new { repo = "owner/app", issue = 3 });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("already_queued", second.GetProperty("status").GetString());
        Assert.Equal(first.GetProperty("id").GetString(), second.GetProperty("id").GetString());
        Assert.Equal(1L, await world.Db.ScalarAsync<long>("SELECT count(*) FROM shifts"));
    }

    [DockerFact]
    public async Task EnqueueRefusesARepoThatIsNotOnTheAllowListLikeEveryOtherWayIn()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);

        var (status, body) = await world.PostAsync("/api/v1/shifts", new { repo = "evil/repo", issue = 1 });

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("allow-list", body.GetProperty("error").GetString()!, StringComparison.Ordinal);
        Assert.Equal(0L, await world.Db.ScalarAsync<long>("SELECT count(*) FROM shifts"));
    }

    [DockerTheory]
    [InlineData("""{"repo":"owner/app"}""")]
    [InlineData("""{"issue":3}""")]
    [InlineData("""{"repo":"owner/app","issue":"3"}""")]
    [InlineData("""{"repo":"owner/app","issue":3.5}""")]
    [InlineData("""{"repo":"owner/app","issue":0}""")]
    [InlineData("""{"repo":"owner/app","issue":3,"workbench":"smoke"}""")]
    [InlineData("""{"repo":"../../etc","issue":3}""")]
    [InlineData("""[1,2]""")]
    [InlineData("""not json""")]
    [InlineData("")]
    public async Task EnqueueRefusesABodyThatIsNotExactlyRepoAndIssue(string body)
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        using var client = world.Client();
        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/api/v1/shifts", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0L, await world.Db.ScalarAsync<long>("SELECT count(*) FROM shifts"));
    }

    [DockerFact]
    public async Task EnqueueNeedsJson()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        using var client = world.Client();
        using var form = new StringContent("repo=owner/app&issue=1", System.Text.Encoding.UTF8, "application/x-www-form-urlencoded");

        using var response = await client.PostAsync("/api/v1/shifts", form);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal(0L, await world.Db.ScalarAsync<long>("SELECT count(*) FROM shifts"));
    }

    // ---- cancel ----

    [DockerFact]
    public async Task CancellingAQueuedShiftCancelsItAtOnce()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        var id = await world.SeedAsync();

        var (status, body) = await world.PostAsync($"/api/v1/shifts/{id}/cancel", new { });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("cancelled", body.GetProperty("status").GetString());
        Assert.Equal(ShiftState.Cancelled, (await world.Queue.GetAsync(id))!.State);
    }

    [DockerFact]
    public async Task CancellingARunningShiftAsksItToStopAndTheDispatcherSeesTheFlag()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        var id = await world.SeedAsync();
        var claimed = (await world.Queue.ClaimAsync("d1", new ClaimCaps(5, 5, 5)))!;

        var (status, body) = await world.PostAsync($"/api/v1/shifts/{id}/cancel", new { });

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal("cancel_requested", body.GetProperty("status").GetString());
        Assert.Equal(HeartbeatResult.CancelRequested, await world.Queue.HeartbeatAsync(id, "d1", claimed.Attempt));
    }

    [DockerFact]
    public async Task CancellingAFinishedShiftIs409AndAnUnknownOneIs404()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        var id = await world.SeedAsync();
        var claimed = (await world.Queue.ClaimAsync("d1", new ClaimCaps(5, 5, 5)))!;
        await world.Queue.CompleteAsync(id, "d1", claimed.Attempt, ShiftState.Succeeded, "done");

        var (finished, _) = await world.PostAsync($"/api/v1/shifts/{id}/cancel", new { });
        var (unknown, _) = await world.PostAsync($"/api/v1/shifts/{Guid.NewGuid()}/cancel", new { });
        var (malformed, _) = await world.PostAsync("/api/v1/shifts/xyz/cancel", new { });

        Assert.Equal(HttpStatusCode.Conflict, finished);
        Assert.Equal(HttpStatusCode.NotFound, unknown);
        Assert.Equal(HttpStatusCode.NotFound, malformed);
    }

    // ---- workbenches and health ----

    [DockerFact]
    public async Task WorkbenchesShowNamesAndLimitsAndLeakNoCredentialValueOrReference()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        using var client = world.Client();

        using var response = await client.GetAsync("/api/v1/workbenches");
        var text = await response.Content.ReadAsStringAsync();
        var list = JsonDocument.Parse(text).RootElement;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["claude", "smoke"], list.EnumerateArray().Select(w => w.GetProperty("name").GetString()));
        var claude = list[0];
        Assert.Equal(("claude-code", "subscription"), (claude.GetProperty("agent").GetString(), claude.GetProperty("auth").GetString()));
        Assert.Equal(["CLAUDE_CODE_OAUTH_TOKEN"], claude.GetProperty("credentials").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal(1024L * 1024 * 1024, claude.GetProperty("memoryBytes").GetInt64());
        Assert.Equal(300, claude.GetProperty("timeoutSeconds").GetInt32());
        Assert.True(list[1].GetProperty("internal").GetBoolean());

        // The values the Api itself holds, and the references from nightshift.yml, appear nowhere in the answer.
        Assert.DoesNotContain(DashboardWorld.OAuthToken, text, StringComparison.Ordinal);
        Assert.DoesNotContain(world.World.Token, text, StringComparison.Ordinal);
        Assert.DoesNotContain(world.World.WebhookSecret, text, StringComparison.Ordinal);
        Assert.DoesNotContain("env:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("file:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("user-secrets", text, StringComparison.Ordinal);
        Assert.DoesNotContain("reference", text, StringComparison.OrdinalIgnoreCase);
        Assert.All(list.EnumerateArray(), w => Assert.DoesNotContain(w.EnumerateObject(), p => p.Name is "env" or "command" or "value" or "secret"));
    }

    [DockerFact]
    public async Task HealthSaysTheDatabaseIsUpMigrationsAreAppliedAndWhichAccountsArePaused()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);
        await world.SeedAsync(issue: 1);
        var running = await world.SeedAsync(issue: 2);
        await world.Queue.ClaimAsync("d1", new ClaimCaps(5, 5, 5));
        await world.Queue.PauseAccountAsync("CLAUDE_CODE_OAUTH_TOKEN", DateTimeOffset.UtcNow.AddHours(1), "rate limited");

        var (status, body) = await world.GetAsync("/api/v1/health");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("ok", body.GetProperty("status").GetString());
        Assert.True(body.GetProperty("database").GetProperty("reachable").GetBoolean());
        Assert.True(body.GetProperty("database").GetProperty("migrationsApplied").GetBoolean());
        Assert.EndsWith("0003_dashboard.sql", body.GetProperty("database").GetProperty("latestMigration").GetString(), StringComparison.Ordinal);
        Assert.Equal(1, body.GetProperty("queued").GetInt32());
        Assert.Equal(1, body.GetProperty("dispatcher").GetProperty("activeShifts").GetInt32());
        Assert.InRange(body.GetProperty("dispatcher").GetProperty("heartbeatAgeSeconds").GetDouble(), 0, 30);
        var paused = Assert.Single(body.GetProperty("pausedAccounts").EnumerateArray());
        Assert.Equal("CLAUDE_CODE_OAUTH_TOKEN", paused.GetProperty("name").GetString());
        Assert.NotEqual(Guid.Empty, running);
    }

    [DockerFact]
    public async Task HealthWithNothingActiveHasNoHeartbeatAge()
    {
        await using var world = await DashboardWorld.CreateAsync(postgres);

        var (_, body) = await world.GetAsync("/api/v1/health");

        Assert.Equal(JsonValueKind.Null, body.GetProperty("dispatcher").GetProperty("heartbeatAgeSeconds").ValueKind);
        Assert.Equal(0, body.GetProperty("dispatcher").GetProperty("activeShifts").GetInt32());
        Assert.Empty(body.GetProperty("pausedAccounts").EnumerateArray());
    }
}

/// <summary>Health when the database cannot be reached: an answer, not a crash. No Docker needed.</summary>
public sealed class DashboardHealthWithoutDatabaseTests
{
    [Fact]
    public async Task AnUnreachableDatabaseIsReportedAsDegradedNotAsAnError()
    {
        using var world = new ApiWorld(config: new() { ["NIGHTSHIFT_DB"] = "Host=127.0.0.1;Port=1;Username=x;Password=y;Database=z;Timeout=2;Command Timeout=2" });
        using var client = world.Dashboard();

        using var response = await client.GetAsync("/api/v1/health");
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("degraded", body.GetProperty("status").GetString());
        Assert.False(body.GetProperty("database").GetProperty("reachable").GetBoolean());
    }
}
