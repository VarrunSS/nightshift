using System.Diagnostics;
using System.Text;
using Nightshift.Core.Config;
using Nightshift.Sandbox;

namespace Nightshift.Dispatch.Tests.Sandbox;

/// <summary>
/// What every container <see cref="ISandbox"/> backend must do, written once. A backend's test class derives from this, supplies
/// the sandbox, a unique shift id and a way to check nothing was left behind, and inherits every test. The workbench is a pinned
/// busybox whose command is a shell script, so the tests look at the sandbox from inside (the user, the mounts, the network) and
/// from outside (the outcome, what is left on the host).
/// </summary>
public abstract class SandboxConformanceSuite
{
    protected abstract ISandbox Sandbox { get; }

    /// <summary>A shift id no other test uses; the backend's test class removes whatever carries it when the test ends.</summary>
    protected abstract string NewShift();

    /// <summary>Fails unless nothing of the shift's run (container, volumes) remains.</summary>
    protected abstract Task AssertCleanAsync(string shiftId);

    protected static WorkbenchProfile Profile(string script, bool internalNetwork = true, long memory = 64L * 1024 * 1024, TimeSpan? timeout = null, string name = "conformance") =>
        SandboxTestSupport.Profile(name: name, command: ["sh", "-c", script], internalNetwork: internalNetwork, memory: memory, timeout: timeout);

    protected static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    [DockerFact]
    public async Task ItReportsTheExitCodeAndTheLogs()
    {
        var shift = NewShift();
        var request = SandboxTestSupport.Request(Profile("echo out-line; echo err-line >&2; exit 7"), shift);

        var outcome = await Sandbox.RunAsync(request, CancellationToken.None);

        Assert.Equal(7, outcome.ExitCode);
        Assert.False(outcome.TimedOut);
        Assert.False(outcome.OomKilled);
        Assert.False(outcome.Cancelled);
        Assert.Contains("out-line", outcome.StdoutTail, StringComparison.Ordinal);
        Assert.Contains("err-line", outcome.StderrTail, StringComparison.Ordinal);
        Assert.DoesNotContain("err-line", outcome.StdoutTail, StringComparison.Ordinal);
        await AssertCleanAsync(shift);
    }

    [DockerFact]
    public async Task TheInputFileAndTheRepoAreVisibleAndReadOnly()
    {
        var shift = NewShift();
        const string script = """
            cat /etc/nightshift/input.json; echo
            cat /etc/nightshift/repo.git/objects/marker
            ls /etc/nightshift/repo.git
            if touch /etc/nightshift/new-file 2>/dev/null; then echo INPUT-WRITABLE; else echo input-readonly; fi
            if [ -e /etc/nightshift/repo.git/hooks ]; then echo HOOKS-PRESENT; else echo no-hooks; fi
            """;
        var request = SandboxTestSupport.Request(Profile(script), shift, input: "{\"hello\":\"input-marker\"}"u8.ToArray());

        var outcome = await Sandbox.RunAsync(request, CancellationToken.None);

        Assert.Equal(0, outcome.ExitCode);
        Assert.Contains("{\"hello\":\"input-marker\"}", outcome.StdoutTail, StringComparison.Ordinal);
        Assert.Contains("bare-repo-marker", outcome.StdoutTail, StringComparison.Ordinal);
        Assert.Contains("HEAD", outcome.StdoutTail, StringComparison.Ordinal);
        Assert.Contains("input-readonly", outcome.StdoutTail, StringComparison.Ordinal);
        Assert.DoesNotContain("INPUT-WRITABLE", outcome.StdoutTail, StringComparison.Ordinal);
        // A hooks directory in the clone is not copied in: nothing executable from the outside enters the workbench.
        Assert.Contains("no-hooks", outcome.StdoutTail, StringComparison.Ordinal);
        await AssertCleanAsync(shift);
    }

    [DockerFact]
    public async Task OnlyTheNamedOutputFilesAreReadBack()
    {
        var shift = NewShift();
        const string script = """
            echo '{"status":"ok"}' > /out/result.json
            echo bundle-bytes > /out/shift.bundle
            echo transcript > /out/transcript.jsonl
            echo ignored > /out/other.txt
            """;

        var outcome = await Sandbox.RunAsync(SandboxTestSupport.Request(Profile(script), shift), CancellationToken.None);

        Assert.Equal(0, outcome.ExitCode);
        Assert.Equal("{\"status\":\"ok\"}\n", Text(outcome.Files["result.json"]));
        Assert.Equal("bundle-bytes\n", Text(outcome.Files["shift.bundle"]));
        Assert.Equal("transcript\n", Text(outcome.Files["transcript.jsonl"]));
        Assert.False(outcome.Files.ContainsKey("other.txt"));
        Assert.False(outcome.Files.ContainsKey("changes.patch"));
        await AssertCleanAsync(shift);
    }

    [DockerFact]
    public async Task OutputSurvivesAFailingStep()
    {
        var shift = NewShift();

        var outcome = await Sandbox.RunAsync(
            SandboxTestSupport.Request(Profile("echo '{\"status\":\"failed\"}' > /out/result.json; echo boom >&2; exit 3"), shift),
            CancellationToken.None);

        Assert.Equal(3, outcome.ExitCode);
        Assert.Equal("{\"status\":\"failed\"}\n", Text(outcome.Files["result.json"]));
        Assert.Contains("boom", outcome.StderrTail, StringComparison.Ordinal);
        await AssertCleanAsync(shift);
    }

    [DockerFact]
    public async Task AnOutputArchiveWithALinkIsRefusedWholeAndSaysSo()
    {
        var shift = NewShift();

        var outcome = await Sandbox.RunAsync(
            SandboxTestSupport.Request(Profile("echo '{}' > /out/result.json; ln -s /etc/passwd /out/shift.bundle"), shift),
            CancellationToken.None);

        Assert.Equal(0, outcome.ExitCode);
        Assert.Empty(outcome.Files);
        Assert.Contains("the output was refused", outcome.StderrTail, StringComparison.Ordinal);
        await AssertCleanAsync(shift);
    }

    [DockerFact]
    public async Task ARunThatOutlastsItsTimeoutIsKilled()
    {
        var shift = NewShift();
        var request = SandboxTestSupport.Request(Profile("echo started; sleep 120"), shift, timeout: TimeSpan.FromSeconds(3));
        var clock = Stopwatch.StartNew();

        var outcome = await Sandbox.RunAsync(request, CancellationToken.None);

        Assert.True(outcome.TimedOut);
        Assert.False(outcome.Cancelled);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"took {clock.Elapsed}");
        Assert.Contains("started", outcome.StdoutTail, StringComparison.Ordinal);
        await AssertCleanAsync(shift);
    }

    [DockerFact]
    public async Task CancelAsyncKillsTheRunAndTheOutcomeSaysCancelled()
    {
        var shift = NewShift();
        var run = Sandbox.RunAsync(SandboxTestSupport.Request(Profile("echo started; sleep 120"), shift), CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(4));

        await Sandbox.CancelAsync(shift);
        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(outcome.Cancelled);
        Assert.False(outcome.TimedOut);
        await AssertCleanAsync(shift);
    }

    [DockerFact]
    public async Task CancellingTheTokenStopsTheRunCleansUpAndThrows()
    {
        var shift = NewShift();
        using var source = new CancellationTokenSource();
        var run = Sandbox.RunAsync(SandboxTestSupport.Request(Profile("sleep 120"), shift), source.Token);
        await Task.Delay(TimeSpan.FromSeconds(4));

        await source.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(60)));
        await AssertCleanAsync(shift);
    }

    [DockerFact]
    public async Task CancellingAnUnknownShiftIsNotAnError()
    {
        await Sandbox.CancelAsync("no-such-shift-" + Guid.NewGuid().ToString("N")[..8]);
    }

    [DockerFact]
    public async Task TwoConcurrentRunsOfOneShiftShareOneContainer()
    {
        var shift = NewShift();
        // The script prints what only one container can print twice: its own hostname and a random number it drew once.
        var request = SandboxTestSupport.Request(Profile("echo \"id=$(hostname)-$(head -c 8 /dev/urandom | od -An -tx1 | tr -d ' \\n')\"; sleep 3"), shift);

        var first = Sandbox.RunAsync(request, CancellationToken.None);
        var second = Sandbox.RunAsync(request, CancellationToken.None);
        var outcomes = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(90));

        Assert.Equal(0, outcomes[0].ExitCode);
        var ids = outcomes.Select(o => o.StdoutTail.Split('\n').First(l => l.StartsWith("id=", StringComparison.Ordinal))).Distinct().ToList();
        Assert.Single(ids);
        await AssertCleanAsync(shift);
    }

    [DockerFact]
    public async Task ARerunWithTheSameAttemptOrANewOneStartsFresh()
    {
        var shift = NewShift();
        const string script = "if [ -e /out/state ]; then echo STALE; else echo fresh; fi; echo seen > /out/state";

        var first = await Sandbox.RunAsync(SandboxTestSupport.Request(Profile(script), shift, attempt: 1), CancellationToken.None);
        var sameAttemptAgain = await Sandbox.RunAsync(SandboxTestSupport.Request(Profile(script), shift, attempt: 1), CancellationToken.None);
        var nextAttempt = await Sandbox.RunAsync(SandboxTestSupport.Request(Profile(script), shift, attempt: 2), CancellationToken.None);

        foreach (var outcome in new[] { first, sameAttemptAgain, nextAttempt })
        {
            Assert.Contains("fresh", outcome.StdoutTail, StringComparison.Ordinal);
            Assert.DoesNotContain("STALE", outcome.StdoutTail, StringComparison.Ordinal);
        }

        await AssertCleanAsync(shift);
    }

    [DockerFact]
    public async Task OutOfMemoryIsReported()
    {
        var shift = NewShift();
        // The shell doubles a string until the 32 MiB limit kills it.
        var profile = Profile("a=xxxxxxxx; while true; do a=\"$a$a\"; done", memory: 32L * 1024 * 1024, timeout: TimeSpan.FromSeconds(90));

        var outcome = await Sandbox.RunAsync(SandboxTestSupport.Request(profile, shift), CancellationToken.None);

        Assert.True(outcome.OomKilled, $"exit {outcome.ExitCode}, stderr {outcome.StderrTail}");
        Assert.False(outcome.TimedOut);
        await AssertCleanAsync(shift);
    }

    [DockerFact]
    public async Task TheWorkbenchIsLockedDownFromInside()
    {
        var shift = NewShift();
        const string script = """
            echo "id: $(id)"
            if touch /rootfile 2>/dev/null; then echo ROOTFS-WRITABLE; else echo rootfs-readonly; fi
            if echo x > /workspace/w 2>/dev/null; then echo workspace-writable; else echo WORKSPACE-NOT-WRITABLE; fi
            cp /bin/busybox /workspace/busybox && /workspace/busybox true && echo workspace-exec
            cp /bin/busybox /tmp/busybox 2>/dev/null; if /tmp/busybox true 2>/dev/null; then echo TMP-EXEC; else echo tmp-noexec; fi
            if echo x > /tmp/t 2>/dev/null; then echo tmp-writable; else echo TMP-NOT-WRITABLE; fi
            if [ -e /var/run/docker.sock ]; then echo DOCKER-SOCK; else echo no-docker-sock; fi
            grep -E '^(CapEff|CapPrm|CapBnd|NoNewPrivs):' /proc/self/status | tr '\t' ' '
            grep -E ' /(workspace|tmp|out|etc/nightshift) ' /proc/mounts | cut -d' ' -f2,4
            cut -d' ' -f2,4 /proc/mounts | grep -E '^/ '
            ls -ld /workspace /out | cut -c1-10,16-
            echo "pids: $(cat /sys/fs/cgroup/pids.max 2>/dev/null)"
            """;

        var outcome = await Sandbox.RunAsync(SandboxTestSupport.Request(Profile(script), shift), CancellationToken.None);

        var log = outcome.StdoutTail;
        Assert.Equal(0, outcome.ExitCode);
        Assert.Contains("uid=20001 gid=20001", log, StringComparison.Ordinal);
        Assert.Contains("rootfs-readonly", log, StringComparison.Ordinal);
        Assert.Contains("workspace-writable", log, StringComparison.Ordinal);
        Assert.Contains("workspace-exec", log, StringComparison.Ordinal);
        Assert.Contains("tmp-noexec", log, StringComparison.Ordinal);
        Assert.Contains("tmp-writable", log, StringComparison.Ordinal);
        Assert.Contains("no-docker-sock", log, StringComparison.Ordinal);
        Assert.Contains("CapEff: 0000000000000000", log, StringComparison.Ordinal);
        Assert.Contains("CapPrm: 0000000000000000", log, StringComparison.Ordinal);
        Assert.Contains("NoNewPrivs: 1", log, StringComparison.Ordinal);
        Assert.DoesNotContain("ROOTFS-WRITABLE", log, StringComparison.Ordinal);
        Assert.DoesNotContain("TMP-EXEC", log, StringComparison.Ordinal);
        Assert.DoesNotContain("DOCKER-SOCK", log, StringComparison.Ordinal);
        Assert.DoesNotContain("WORKSPACE-NOT-WRITABLE", log, StringComparison.Ordinal);
        var mounts = log.Split('\n');
        Assert.Contains(mounts, l => l.StartsWith("/workspace ", StringComparison.Ordinal) && !l.Contains("noexec", StringComparison.Ordinal) && l.Contains("nosuid", StringComparison.Ordinal));
        Assert.Contains(mounts, l => l.StartsWith("/tmp ", StringComparison.Ordinal) && l.Contains("noexec", StringComparison.Ordinal));
        Assert.Contains(mounts, l => l.StartsWith("/etc/nightshift ", StringComparison.Ordinal) && l.Contains("ro", StringComparison.Ordinal));
        Assert.Contains(mounts, l => l.StartsWith("/ ", StringComparison.Ordinal) && l.Contains("ro,", StringComparison.Ordinal));
        await AssertCleanAsync(shift);
    }

    [DockerFact]
    public async Task AnInternalNetworkHasNoRouteOut()
    {
        var shift = NewShift();
        const string script = """
            echo "routes: $(ip route | wc -l)"
            if ip route | grep -q default; then echo DEFAULT-ROUTE; else echo no-default-route; fi
            if nc -w 2 -z 1.1.1.1 53 2>/dev/null; then echo REACHED-INTERNET; else echo no-internet; fi
            """;

        var outcome = await Sandbox.RunAsync(SandboxTestSupport.Request(Profile(script, internalNetwork: true, name: "conformance-internal"), shift), CancellationToken.None);

        Assert.Equal(0, outcome.ExitCode);
        Assert.Contains("no-default-route", outcome.StdoutTail, StringComparison.Ordinal);
        Assert.Contains("no-internet", outcome.StdoutTail, StringComparison.Ordinal);
        Assert.DoesNotContain("DEFAULT-ROUTE", outcome.StdoutTail, StringComparison.Ordinal);
        Assert.DoesNotContain("REACHED-INTERNET", outcome.StdoutTail, StringComparison.Ordinal);
        await AssertCleanAsync(shift);
    }

    [DockerFact]
    public async Task OnlyTheWorkbenchCredentialsAreInTheEnvironment()
    {
        var shift = NewShift();
        var profile = SandboxTestSupport.Profile(
            name: "conformance",
            command: ["sh", "-c", "env | cut -d= -f1 | sort"],
            credentials: ["FAKE_MODEL_CREDENTIAL"]);
        var request = SandboxTestSupport.Request(profile, shift, env: new Dictionary<string, string> { ["FAKE_MODEL_CREDENTIAL"] = "fake-value-123456789" });

        var outcome = await Sandbox.RunAsync(request, CancellationToken.None);

        var names = outcome.StdoutTail.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("FAKE_MODEL_CREDENTIAL", names);
        Assert.Contains("NIGHTSHIFT_MODE", names);
        Assert.DoesNotContain(names, n => n.Contains("GITHUB", StringComparison.Ordinal) || n.Contains("GATE_KEY", StringComparison.Ordinal) || n.Contains("DOCKER", StringComparison.Ordinal));
        await AssertCleanAsync(shift);
    }

    [DockerFact]
    public async Task AnImageThatIsNotPinnedIsRefusedBeforeDockerIsTouched()
    {
        var shift = NewShift();
        var profile = SandboxTestSupport.Profile(image: "busybox:1.37.0", command: ["true"]);

        var e = await Assert.ThrowsAsync<SandboxException>(() => Sandbox.RunAsync(SandboxTestSupport.Request(profile, shift), CancellationToken.None));

        Assert.Contains("pinned by digest", e.Message, StringComparison.Ordinal);
        await AssertCleanAsync(shift);
    }

    [DockerFact]
    public async Task AnImageThatIsMissingFailsClearlyAndLeavesNothing()
    {
        var shift = NewShift();
        var profile = SandboxTestSupport.Profile(image: "nightshift-no-such-image@sha256:" + new string('1', 64), command: ["true"]);

        var e = await Assert.ThrowsAsync<SandboxException>(() => Sandbox.RunAsync(SandboxTestSupport.Request(profile, shift), CancellationToken.None));

        Assert.Contains("not present", e.Message, StringComparison.Ordinal);
        await AssertCleanAsync(shift);
    }
}
