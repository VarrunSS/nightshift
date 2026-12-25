using System.Text;
using System.Text.Json;
using Nightshift.Core;
using Nightshift.Core.Config;
using Nightshift.Dispatcher.Cloning;
using Nightshift.Sandbox;

namespace Nightshift.Dispatch.Tests.Sandbox;

/// <summary>
/// The real workbench image, the real agent host and the real hardened container, with a fake agent in place of the model: the
/// Dispatcher's own bare, shallow clone goes in, and a bundle comes out that git accepts. Nothing here contacts a model or GitHub.
/// </summary>
[Trait("Category", "Docker")]
[Collection(DockerSandboxGroup.Name)]
public sealed class WorkbenchEndToEndTests(DockerTestHost host, WorkbenchImageFixture images) : IClassFixture<DockerTestHost>, IClassFixture<WorkbenchImageFixture>
{
    private const string Contract = "version: 1\ncommands:\n  setup: sh scripts/install-hook.sh\n  check: echo check\n";

    // The hook fails until fixed.txt is in HEAD: the first push is refused, the fake agent fixes it when it is fed the output,
    // and that only works if the hook really ran, which on a noexec /workspace it would not.
    private const string PrePush = "#!/bin/sh\nif git cat-file -e HEAD:fixed.txt 2>/dev/null; then echo \"hook-ok\"; exit 0; fi\necho \"hook says: fixed.txt is missing\"\nexit 1\n";

    [DockerWorkbenchFact]
    public async Task AShiftRunsToABundleGitAccepts()
    {
        host.TrackNetwork("nightshift-wb-e2e");
        var shift = host.NewShift("e2e");
        var token = "fake-" + Guid.NewGuid().ToString("N");
        using var remote = await TestRemote.CreateAsync(Contract);
        Directory.CreateDirectory(Path.Combine(remote.WorkPath, "scripts"));
        await File.WriteAllTextAsync(Path.Combine(remote.WorkPath, "scripts", "pre-push"), PrePush, new UTF8Encoding(false));
        await File.WriteAllTextAsync(
            Path.Combine(remote.WorkPath, "scripts", "install-hook.sh"),
            "mkdir -p .git/hooks && cp scripts/pre-push .git/hooks/pre-push && chmod +x .git/hooks/pre-push\n",
            new UTF8Encoding(false));
        await TestGit.RunAsync(remote.WorkPath, "add", "-A");
        await TestGit.RunAsync(remote.WorkPath, "commit", "-m", "add hook scripts");
        await TestGit.RunAsync(remote.WorkPath, "push", "origin", "main");

        using var cloned = await new GitCloner(remote.BaseUrl, Path.Combine(remote.Root, "clones")).CloneAsync("owner/app", "main", CancellationToken.None);
        var input = new ShiftInput(
            shift,
            "owner/app",
            "main",
            cloned.BaseSha,
            new IssueInput(7, "Add a greeting", "Please add a greeting."),
            cloned.Contract.Commands,
            "claude-code",
            AuthModes.Subscription,
            ShiftInput.DefaultMaxRehearsals);
        var profile = new WorkbenchProfile(
            "e2e",
            WorkbenchProfile.AgentClaudeCode,
            AuthModes.Subscription,
            ["CLAUDE_CODE_OAUTH_TOKEN"],
            images.FakeImage,
            null,
            2L * 1024 * 1024 * 1024,
            1,
            256,
            512L * 1024 * 1024,
            TimeSpan.FromMinutes(5),
            true,
            null);
        var request = new SandboxRequest(
            shift,
            1,
            profile,
            JsonSerializer.SerializeToUtf8Bytes(input, ShiftJson.Options),
            new SandboxCheckout(cloned.Path, cloned.BaseSha),
            new Dictionary<string, string> { ["CLAUDE_CODE_OAUTH_TOKEN"] = token },
            profile.Timeout);
        using var sandbox = host.CreateSandbox();

        var outcome = await sandbox.RunAsync(request, CancellationToken.None);

        Assert.True(outcome.ExitCode == 0, $"exit {outcome.ExitCode}\nstdout: {outcome.StdoutTail}\nstderr: {outcome.StderrTail}");
        Assert.True(outcome.Files.ContainsKey("result.json"), outcome.StderrTail);
        var result = JsonSerializer.Deserialize<ShiftResult>(outcome.Files["result.json"], ShiftJson.Options)!;
        Assert.Equal(ShiftStatus.Changes, result.Status);
        Assert.Equal(shift, result.ShiftId);
        Assert.Equal(cloned.BaseSha, result.BaseSha);
        Assert.Equal(2, result.Commits);
        Assert.Equal([new RehearsalAttempt(1, false), new RehearsalAttempt(2, true)], result.Rehearsals);
        Assert.Equal("subscription", result.Auth);

        // The bundle is one ref off the base, and git accepts it against the Dispatcher's own clone.
        var bundlePath = Path.Combine(remote.Root, "shift.bundle");
        await File.WriteAllBytesAsync(bundlePath, outcome.Files["shift.bundle"]);
        await TestGit.RunAsync(cloned.Path, "bundle", "verify", bundlePath);
        var heads = (await TestGit.RunAsync(cloned.Path, "bundle", "list-heads", bundlePath)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var head = Assert.Single(heads);
        Assert.EndsWith($"refs/heads/nightshift/{shift}", head, StringComparison.Ordinal);
        Assert.StartsWith(result.HeadSha!, head, StringComparison.Ordinal);

        Assert.Contains("agent-change.txt", Encoding.UTF8.GetString(outcome.Files["changes.patch"]), StringComparison.Ordinal);

        // The fake agent echoed the token into its output; the host scrubbed it before it was written.
        var transcript = Encoding.UTF8.GetString(outcome.Files["transcript.jsonl"]);
        Assert.Contains("[redacted:CLAUDE_CODE_OAUTH_TOKEN]", transcript, StringComparison.Ordinal);
        Assert.DoesNotContain(token, transcript, StringComparison.Ordinal);
        Assert.DoesNotContain(token, Encoding.UTF8.GetString(outcome.Files["result.json"]), StringComparison.Ordinal);
        Assert.DoesNotContain(token, outcome.StdoutTail + outcome.StderrTail, StringComparison.Ordinal);

        await host.AssertCleanAsync(shift);
    }

    [DockerWorkbenchFact]
    public async Task AShiftThatReachesItsTimeLimitSavesItsWorkBeforeTheKill()
    {
        host.TrackNetwork("nightshift-wb-e2e");
        var shift = host.NewShift("e2e");
        using var remote = await TestRemote.CreateAsync();
        using var cloned = await new GitCloner(remote.BaseUrl, Path.Combine(remote.Root, "clones")).CloneAsync("owner/app", "main", CancellationToken.None);
        var input = new ShiftInput(shift, "owner/app", "main", cloned.BaseSha, new IssueInput(1, "t", "b"), cloned.Contract.Commands, "claude-code", AuthModes.Subscription, 3);
        var profile = new WorkbenchProfile("e2e", WorkbenchProfile.AgentClaudeCode, AuthModes.Subscription, ["CLAUDE_CODE_OAUTH_TOKEN"], images.FakeImage, null, 1L << 30, 1, 128, 256L << 20, TimeSpan.FromSeconds(20), true, null);

        // The fake agent commits one file, leaves another uncommitted and then never finishes.
        var env = new Dictionary<string, string> { ["CLAUDE_CODE_OAUTH_TOKEN"] = "fake-" + Guid.NewGuid().ToString("N"), ["FAKE_MODE"] = "hang" };
        var request = new SandboxRequest(shift, 1, profile, JsonSerializer.SerializeToUtf8Bytes(input, ShiftJson.Options), new SandboxCheckout(cloned.Path, cloned.BaseSha), env, profile.Timeout);
        using var sandbox = host.CreateSandbox();

        var outcome = await sandbox.RunAsync(request, CancellationToken.None);

        Assert.False(outcome.TimedOut, "the agent host must stop by itself before the sandbox kills it");
        Assert.Equal(1, outcome.ExitCode);
        var result = JsonSerializer.Deserialize<ShiftResult>(outcome.Files["result.json"], ShiftJson.Options)!;
        Assert.Equal(ShiftStatus.Failed, result.Status);
        Assert.Contains("ran out of time", result.Reason, StringComparison.Ordinal);
        var patch = Encoding.UTF8.GetString(outcome.Files["changes.patch"]);
        Assert.Contains("agent-change.txt", patch, StringComparison.Ordinal);
        Assert.Contains("uncommitted.txt", patch, StringComparison.Ordinal);
        await host.AssertCleanAsync(shift);
    }

    [DockerWorkbenchFact]
    public async Task TheAgentHostRefusesHostLoginInsideTheSandbox()
    {
        host.TrackNetwork("nightshift-wb-e2e");
        var shift = host.NewShift("e2e");
        using var remote = await TestRemote.CreateAsync();
        using var cloned = await new GitCloner(remote.BaseUrl, Path.Combine(remote.Root, "clones")).CloneAsync("owner/app", "main", CancellationToken.None);
        var input = new ShiftInput(shift, "owner/app", "main", cloned.BaseSha, new IssueInput(1, "t", "b"), cloned.Contract.Commands, "claude-code", AuthModes.HostLogin, 3);
        var profile = new WorkbenchProfile("e2e", WorkbenchProfile.AgentClaudeCode, AuthModes.HostLogin, [], images.FakeImage, null, 1L << 30, 1, 128, 256L << 20, TimeSpan.FromMinutes(2), true, null);
        var request = new SandboxRequest(shift, 1, profile, JsonSerializer.SerializeToUtf8Bytes(input, ShiftJson.Options), new SandboxCheckout(cloned.Path, cloned.BaseSha), new Dictionary<string, string>(), profile.Timeout);
        using var sandbox = host.CreateSandbox();

        var outcome = await sandbox.RunAsync(request, CancellationToken.None);

        Assert.Equal(1, outcome.ExitCode);
        var result = JsonSerializer.Deserialize<ShiftResult>(outcome.Files["result.json"], ShiftJson.Options)!;
        Assert.Equal(ShiftStatus.Failed, result.Status);
        Assert.Contains("host-login", result.Reason, StringComparison.Ordinal);
        await host.AssertCleanAsync(shift);
    }
}
