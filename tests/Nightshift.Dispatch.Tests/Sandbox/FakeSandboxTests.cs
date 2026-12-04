using Nightshift.Core.Config;
using Nightshift.Sandbox;

namespace Nightshift.Dispatch.Tests.Sandbox;

public sealed class FakeSandboxTests
{
    private static readonly WorkbenchProfile Profile = new(
        "claude", "claude-code", "subscription", ["CLAUDE_CODE_OAUTH_TOKEN"], "img@sha256:" + new string('a', 64), null,
        1 << 30, 1, 64, 1 << 20, TimeSpan.FromMinutes(1), false, null);

    private static SandboxRequest Request(string id = "s1") =>
        new(id, 1, Profile, "{}"u8.ToArray(), new SandboxCheckout("C:/repo.git", new string('b', 40)), new Dictionary<string, string> { ["K"] = "v" }, TimeSpan.FromMinutes(1));

    [Fact]
    public async Task ItRecordsRequestsAndReturnsTheScriptedOutcome()
    {
        var sandbox = new FakeSandbox((request, _) => Task.FromResult(FakeSandbox.WithFiles(0, FakeSandbox.File("result.json", "{}"))));

        var outcome = await sandbox.RunAsync(Request("a"), CancellationToken.None);

        Assert.Equal(0, outcome.ExitCode);
        Assert.Equal("{}", System.Text.Encoding.UTF8.GetString(outcome.Files["result.json"]));
        Assert.Equal("a", Assert.Single(sandbox.Requests).ShiftId);
        Assert.Equal(SandboxKind.Isolated, sandbox.Kind);
    }

    [Fact]
    public async Task CancelAsyncStopsARunningScriptAndTheOutcomeSaysCancelled()
    {
        var started = new TaskCompletionSource();
        var sandbox = new FakeSandbox(async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return SandboxOutcome.Exited(0);
        });

        var run = sandbox.RunAsync(Request("a"), CancellationToken.None);
        await started.Task;
        await sandbox.CancelAsync("a");
        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(outcome.Cancelled);
        Assert.Equal(["a"], sandbox.CancelledShifts);
    }

    [Fact]
    public async Task CancellingAnotherShiftDoesNothing()
    {
        var release = new TaskCompletionSource();
        var sandbox = new FakeSandbox(async (_, _) =>
        {
            await release.Task;
            return SandboxOutcome.Exited(0);
        });
        var run = sandbox.RunAsync(Request("a"), CancellationToken.None);

        await sandbox.CancelAsync("other");
        release.SetResult();

        Assert.False((await run).Cancelled);
    }

    [Fact]
    public void TheLimitsMatchTheDocumentedOutputFiles()
    {
        Assert.Equal(256 * 1024, SandboxFiles.ResultJsonMax);
        Assert.Equal(50L * 1024 * 1024, SandboxFiles.ShiftBundleMax);
        Assert.Equal(50L * 1024 * 1024, SandboxFiles.TranscriptMax);
        Assert.Equal(10L * 1024 * 1024, SandboxFiles.ChangesPatchMax);
        Assert.Equal(1024 * 1024, SandboxFiles.JudgeJsonMax);
        Assert.Equal(5, SandboxFiles.Limits.Count);
    }
}
