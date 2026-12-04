using Nightshift.Queue;
using Nightshift.Queue.Artifacts;

namespace Nightshift.Dispatch.Tests.Dispatch;

/// <summary>Cleaning, capping and reading a patch: no database and no git needed.</summary>
public sealed class ArtifactTextTests
{
    [Fact]
    public void ControlCharactersAndNulBecomeSpacesAndLineEndingsAreNormalised()
    {
        var cleaned = ArtifactText.Clean("a\0b\u0007c\r\nd\re\tf", 100);

        Assert.Equal("a b c\nd\ne\tf".Replace("b c", "b c", StringComparison.Ordinal), cleaned);
        Assert.DoesNotContain('\0', cleaned);
    }

    [Fact]
    public void ALoneSurrogateIsReplacedSoPostgresWillTakeTheRow()
    {
        var cleaned = ArtifactText.Clean("x\uD800y", 100);

        Assert.Equal("x�y", cleaned);
    }

    [Fact]
    public void CleanLineIsOneLineAndCutToTheLimit()
    {
        Assert.Equal("one two", ArtifactText.CleanLine("one\ntwo\r\n", 100));
        Assert.Equal(5, ArtifactText.CleanLine(new string('x', 50), 5).Length);
    }

    [Fact]
    public void ATranscriptThatFitsIsKeptWhole()
    {
        var (text, truncated) = ArtifactText.CapTranscript("a\nb\nc\n", 100);

        Assert.Equal("a\nb\nc\n", text);
        Assert.False(truncated);
    }

    [Fact]
    public void ALongTranscriptKeepsItsEndFromALineStartAndSaysItWasCut()
    {
        var lines = Enumerable.Range(0, 1000).Select(i => $"line {i:D4}");
        var transcript = string.Join('\n', lines) + "\n";

        var (text, truncated) = ArtifactText.CapTranscript(transcript, 500);

        Assert.True(truncated);
        Assert.True(text.Length <= 500);
        Assert.StartsWith("line ", text, StringComparison.Ordinal);
        Assert.EndsWith("line 0999\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheStoredTranscriptCapIsHalfAMebibyteOfCharacters()
    {
        var (text, truncated) = ArtifactText.CapTranscript(new string('x', ArtifactLimits.TranscriptChars * 2) + "\nend\n");

        Assert.True(truncated);
        Assert.True(text.Length <= ArtifactLimits.TranscriptChars);
    }
}

public sealed class PatchStatTests
{
    private const string Signature = "-- ";
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    [Fact]
    public void FilesAndCountsComeFromTheHunkHeadersNotFromEveryPlusOrMinusLine()
    {
        var patch = $"""
            From {Sha} Mon Sep 17 00:00:00 2001
            Subject: [PATCH] Add things

            - a bullet in the commit message
            + another one
            ---
             a.txt | 3 ++-
            diff --git a/a.txt b/a.txt
            index 111..222 100644
            --- a/a.txt
            +++ b/a.txt
            @@ -1,2 +1,3 @@
             keep
            -old
            +new
            +more
            diff --git a/dir/b c.txt b/dir/b c.txt
            new file mode 100644
            --- /dev/null
            +++ b/dir/b c.txt
            @@ -0,0 +1 @@
            +hello
            {Signature}
            2.43.0

            """;

        var stats = PatchStat.Parse(patch);

        Assert.Equal(2, stats.Total);
        Assert.Equal(new ChangedFile("a.txt", 2, 1, false), stats.Files[0]);
        Assert.Equal(new ChangedFile("dir/b c.txt", 1, 0, false), stats.Files[1]);
    }

    [Fact]
    public void ABinaryFileHasNoCountsAndTheSameFileInTwoCommitsIsOneEntry()
    {
        var patch = $"""
            From {Sha} Mon Sep 17 00:00:00 2001
            diff --git a/x.txt b/x.txt
            --- a/x.txt
            +++ b/x.txt
            @@ -1 +1 @@
            -one
            +two
            From {Sha} Mon Sep 17 00:00:00 2001
            diff --git a/x.txt b/x.txt
            --- a/x.txt
            +++ b/x.txt
            @@ -1 +1,2 @@
             two
            +three
            diff --git a/img.png b/img.png
            new file mode 100644
            index 0000000..abc
            GIT binary patch
            literal 10
            Kc$~!ngcsf

            """;

        var stats = PatchStat.Parse(patch);

        Assert.Equal(new ChangedFile("x.txt", 2, 1, false), stats.Files[0]);
        Assert.Equal(new ChangedFile("img.png", null, null, true), stats.Files[1]);
    }

    [Fact]
    public void AtMostTwoHundredFilesAreListedAndTheTotalSaysHowManyThereWere()
    {
        var patch = string.Concat(Enumerable.Range(0, 250).Select(i => $"diff --git a/f{i}.txt b/f{i}.txt\n--- a/f{i}.txt\n+++ b/f{i}.txt\n@@ -1 +1 @@\n-a\n+b\n"));

        var stats = PatchStat.Parse(patch);

        Assert.Equal(250, stats.Total);
        Assert.Equal(ArtifactLimits.ChangedFiles, stats.Files.Count);
    }

    [Fact]
    public void GarbageIsNotAnErrorAndFindsNoFiles()
    {
        var stats = PatchStat.Parse("not a patch at all\n@@ -1 +1 @@\n+x\n");

        Assert.Empty(stats.Files);
        Assert.Equal(0, stats.Total);
    }
}

/// <summary>What a shift leaves for the dashboard, in the real database and through the real Dispatcher.</summary>
[Collection(PostgresTests.Name)]
[Trait("Category", "Docker")]
public sealed class ArtifactStorageTests(PostgresFixture postgres)
{
    private static async Task<Guid> NewShiftAsync(QueueDb db) =>
        Assert.IsType<Enqueued>(await db.Queue.EnqueueAsync(new EnqueueRequest("owner/app", 1, "acct", "claude", "test"))).Id;

    [DockerFact]
    public async Task ArtifactsAreAddedToWithinAnAttemptAndReplacedByALaterOneAndAnEarlierOneIsIgnored()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var id = await NewShiftAsync(db);

        await db.Queue.SaveArtifactsAsync(id, 1, new ArtifactWrite { Transcript = "one\ntwo\n", TranscriptBytes = 8 });
        await db.Queue.SaveArtifactsAsync(id, 1, new ArtifactWrite { Summary = "did it", Changes = new PatchStats([new ChangedFile("a.txt", 1, 0, false)], 1) });
        await db.Queue.SaveArtifactsAsync(id, 1, new ArtifactWrite { Verdict = "accepted", VerdictReasons = [], PrUrl = "https://github.com/o/r/pull/1" });
        var first = (await db.Queue.GetArtifactsAsync(id))!;

        Assert.Equal((true, 2, "did it", "accepted"), (first.HasTranscript, first.TranscriptLines, first.Summary, first.Verdict));
        Assert.Equal("a.txt", Assert.Single(first.ChangedFiles).Path);

        await db.Queue.SaveArtifactsAsync(id, 0, new ArtifactWrite { Summary = "stale worker" });
        Assert.Equal("did it", (await db.Queue.GetArtifactsAsync(id))!.Summary);

        await db.Queue.SaveArtifactsAsync(id, 2, new ArtifactWrite { Transcript = "second attempt\n", TranscriptBytes = 15 });
        var second = (await db.Queue.GetArtifactsAsync(id))!;
        Assert.Equal((2, 1, null, null), (second.Attempt, second.TranscriptLines, second.Summary, second.Verdict));
        Assert.Empty(second.ChangedFiles);
    }

    [DockerFact]
    public async Task ATranscriptIsServedAPageOfWholeLinesPerPageAndALongLineIsCut()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var id = await NewShiftAsync(db);
        var text = string.Join('\n', Enumerable.Range(0, 5).Select(i => $"l{i}")) + "\n" + new string('x', ArtifactLimits.ServedLineChars + 50) + "\n";
        await db.Queue.SaveArtifactsAsync(id, 1, new ArtifactWrite { Transcript = text, TranscriptBytes = text.Length, TranscriptTruncated = true });

        var first = (await db.Queue.GetTranscriptPageAsync(id, 0, 4))!;
        var second = (await db.Queue.GetTranscriptPageAsync(id, first.Next!.Value, 4))!;

        Assert.Equal(["l0", "l1", "l2", "l3"], first.Lines);
        Assert.Equal(4, first.Next);
        Assert.Equal(6, first.Total);
        Assert.True(first.Truncated);
        Assert.Equal("l4", second.Lines[0]);
        Assert.EndsWith(" [line cut]", second.Lines[1], StringComparison.Ordinal);
        Assert.Null(second.Next);
        Assert.Null(await db.Queue.GetTranscriptPageAsync(Guid.NewGuid(), 0, 4));
    }

    [DockerGitFact]
    public async Task TheDispatcherKeepsAScrubbedCappedTranscriptSummaryFilesAndVerdictForTheDashboard()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        var transcript = $"{{\"text\":\"token {DispatchWorld.OAuthToken}\"}}\n{{\"text\":\"<script>alert(1)</script>\"}}\n" + string.Concat(Enumerable.Repeat(new string('y', 1000) + "\n", 700)) + "{\"text\":\"last\"}\0\n";
        world.Sandbox.OnRun = (request, _) => world.ProduceChangesAsync(
            request,
            summary: $"It worked, with {DispatchWorld.OAuthToken} <img src=x onerror=alert(1)>",
            transcript: transcript);
        var id = await world.EnqueueAsync(5);
        await world.Service.StartAsync(CancellationToken.None);

        var shift = await world.WaitFinalAsync(id);

        Assert.Equal(ShiftState.Succeeded, shift.State);
        var artifacts = (await world.Queue.GetArtifactsAsync(id))!;
        Assert.Equal("accepted", artifacts.Verdict);
        Assert.Equal("https://github.com/owner/app/pull/7", artifacts.PrUrl);
        Assert.DoesNotContain(DispatchWorld.OAuthToken, artifacts.Summary!, StringComparison.Ordinal);
        Assert.Contains("[redacted]", artifacts.Summary!, StringComparison.Ordinal);
        Assert.Contains("<img src=x onerror=alert(1)>", artifacts.Summary!, StringComparison.Ordinal);
        var file = Assert.Single(artifacts.ChangedFiles);
        Assert.Equal(new ChangedFile("GREETING.md", 1, 0, false), file);

        Assert.True(artifacts.TranscriptTruncated);
        Assert.True(artifacts.TranscriptBytes > ArtifactLimits.TranscriptChars);
        var all = new List<string>();
        for (int? from = 0; from is not null;)
        {
            var page = (await world.Queue.GetTranscriptPageAsync(id, from.Value, 1000))!;
            all.AddRange(page.Lines);
            from = page.Next;
        }

        var joined = string.Join('\n', all);
        Assert.True(joined.Length <= ArtifactLimits.TranscriptChars);
        Assert.DoesNotContain(DispatchWorld.OAuthToken, joined, StringComparison.Ordinal);
        Assert.DoesNotContain('\0', joined);
        Assert.Contains("last", all[^1], StringComparison.Ordinal);
    }

    [DockerGitFact]
    public async Task ARefusalIsKeptWithItsReasonsAndNoPrUrl()
    {
        await using var world = await DispatchWorld.CreateAsync(postgres);
        world.Sandbox.OnRun = (request, _) => world.ProduceChangesAsync(request);
        world.Gate.Decide = _ => new Nightshift.Dispatcher.Gate.GateVerdict(Nightshift.Dispatcher.Gate.GateVerdictKind.Refused, ["touches CODEOWNERS", $"leaks {DispatchWorld.OAuthToken}"], null, null);
        var id = await world.EnqueueAsync(6);
        await world.Service.StartAsync(CancellationToken.None);

        var shift = await world.WaitFinalAsync(id);

        Assert.Equal(ShiftState.Failed, shift.State);
        var artifacts = (await world.Queue.GetArtifactsAsync(id))!;
        Assert.Equal("refused", artifacts.Verdict);
        Assert.Null(artifacts.PrUrl);
        Assert.Equal("touches CODEOWNERS", artifacts.VerdictReasons[0]);
        Assert.DoesNotContain(DispatchWorld.OAuthToken, artifacts.VerdictReasons[1], StringComparison.Ordinal);
    }

    [DockerFact]
    public async Task TheChangeLogRecordsIdsAndKindsOnlyAndAHeartbeatIsNotAChange()
    {
        await using var db = await postgres.CreateDatabaseAsync();
        var id = await NewShiftAsync(db);
        var caps = new ClaimCaps(5, 5, 5);
        var claimed = (await db.Queue.ClaimAsync("d1", caps))!;
        var afterClaim = await db.Queue.LatestChangeIdAsync();

        await db.Queue.HeartbeatAsync(id, "d1", claimed.Attempt);
        await db.Queue.AppendEventAsync(id, "claimed", """{"secret-looking":"text"}""");

        var change = Assert.Single(await db.Queue.ListChangesAfterAsync(0, 10));
        Assert.Equal((id, "event"), (change.ShiftId, change.Kind));
        Assert.True(change.Id > afterClaim, "the heartbeat added nothing; the event added one");
        Assert.Equal(3L, await db.ScalarAsync<long>("SELECT count(*) FROM shift_changes"));
        Assert.Equal(0, await db.Queue.PruneChangesAsync(TimeSpan.FromDays(1)));
        Assert.True(await db.Queue.PruneChangesAsync(TimeSpan.Zero) > 0);
    }
}
