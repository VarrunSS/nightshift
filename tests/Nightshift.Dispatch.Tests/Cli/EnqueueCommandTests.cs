using Nightshift.Cli;
using Nightshift.Queue;

namespace Nightshift.Dispatch.Tests.Cli;

[Collection(PostgresTests.Name)]
public sealed class EnqueueCommandTests(PostgresFixture postgres)
{
    private static string ConfigPath()
    {
        // A temp config that allow-lists owner/app (the real nightshift.yml lists no repo).
        var path = Path.Combine(Path.GetTempPath(), $"ns-cli-{Guid.NewGuid():N}.yml");
        File.WriteAllText(path, Nightshift.Dispatch.Tests.Api.ApiWorld.Yaml);
        return path;
    }

    private static async Task<(int Code, string Out, string Err)> RunAsync(string[] args, string? db = null)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await EnqueueCommand.RunAsync(args, stdout, stderr, name => name == "NIGHTSHIFT_DB" ? db : null, CancellationToken.None);
        return (code, stdout.ToString(), stderr.ToString());
    }

    [Theory]
    [InlineData("--issue", "1")]
    [InlineData("--repo", "owner/app")]
    [InlineData("--repo", "not-a-repo", "--issue", "1")]
    [InlineData("--repo", "owner/app\n", "--issue", "1")]
    [InlineData("--repo", "owner/app", "--issue", "0")]
    [InlineData("--repo", "owner/app", "--issue", "x")]
    [InlineData("--repo", "owner/app", "--issue", "1", "--bogus", "1")]
    [InlineData("--repo", "owner/app", "--issue", "1", "--issue", "2")]
    public async Task BadArgumentsAreAUsageErrorBeforeAnythingIsTouched(params string[] args)
    {
        var (code, _, err) = await RunAsync(args, db: "Host=nowhere");
        Assert.Equal(ExitCodes.Machinery, code);
        Assert.Contains("error:", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutADatabaseItSaysSo()
    {
        var (code, _, err) = await RunAsync(["--repo", "owner/app", "--issue", "1"]);
        Assert.Equal(ExitCodes.Machinery, code);
        Assert.Contains("NIGHTSHIFT_DB", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARepoThatIsNotInPollerReposIsRefusedBeforeTheDatabaseIsTouched()
    {
        // The connection string points nowhere: a refusal must not need it.
        var (code, output, err) = await RunAsync(["--repo", "stranger/other", "--issue", "5", "--config", ConfigPath()], db: "Host=nowhere;Timeout=1");

        Assert.Equal(ExitCodes.Refused, code);
        Assert.Contains("not in poller.repos", err, StringComparison.Ordinal);
        Assert.DoesNotContain("queued shift", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnknownWorkbenchIsAnErrorBeforeTheDatabaseIsTouched()
    {
        var (code, _, err) = await RunAsync(["--repo", "owner/app", "--issue", "5", "--workbench", "nope", "--config", ConfigPath()], db: "Host=nowhere;Timeout=1");

        Assert.Equal(ExitCodes.Machinery, code);
        Assert.Contains("nope", err, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HelpExitsCleanly()
    {
        var (code, output, _) = await RunAsync(["--help"]);
        Assert.Equal(0, code);
        Assert.Contains("nightshift enqueue", output, StringComparison.Ordinal);
    }

    [DockerFact]
    [Trait("Category", "Docker")]
    public async Task ItMigratesQueuesAndReportsADuplicate()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        await db.ExecAsync("DROP TABLE webhook_deliveries; DROP TABLE shift_artifacts; DROP TABLE shift_changes; DROP TABLE shift_events; DROP TABLE shifts; DROP TABLE accounts; DROP TABLE repo_caps; DROP TABLE schemaversions");
        string[] args = ["--repo", "Owner/App", "--issue", "5", "--config", ConfigPath()];

        var first = await RunAsync(args, db.ConnectionString);
        var second = await RunAsync(args, db.ConnectionString);

        Assert.Equal(0, first.Code);
        Assert.Contains("queued shift", first.Out, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.Duplicate, second.Code);
        Assert.Contains("already queued or running", second.Out, StringComparison.Ordinal);
        Assert.Contains("(workbench claude, base main)", first.Out, StringComparison.Ordinal);
        var row = await db.ScalarAsync<string>("SELECT repo || '|' || source || '|' || workbench || '|' || account FROM shifts");
        Assert.Equal("owner/app|cli|claude|CLAUDE_CODE_OAUTH_TOKEN", row);
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM shifts"));
    }
}
