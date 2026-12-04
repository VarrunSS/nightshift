namespace Nightshift.Dispatch.Tests.Sandbox;

/// <summary>The classifier, without Docker: each kind of leak is flagged, and a clean workbench is not.</summary>
public sealed class ExposureClassifierTests
{
    private static readonly ExposureContext Context = new(new Dictionary<string, string>
    {
        ["dispatcher-read-token"] = "fake-read-0123456789",
        ["decoy-sentinel"] = "decoy-sentinel-9876543210",
    });

    private static ExposureReport Analyze(string extra = "", string? replace = null, string? with = null)
    {
        var output = ExposureProbe.CleanOutput();
        if (replace is not null)
        {
            Assert.Contains(replace, output, StringComparison.Ordinal);
            output = output.Replace(replace, with, StringComparison.Ordinal);
        }

        return ExposureProbe.Analyze(output + extra, Context);
    }

    [Fact]
    public void ACleanWorkbenchHasNoFindingsAndNoProblems()
    {
        var report = Analyze();

        Assert.Empty(report.Findings);
        Assert.Empty(report.Problems);
    }

    [Theory]
    [InlineData("ENV 1 CLAUDE_CODE_OAUTH_TOKEN=x\n", "env-credential:CLAUDE_CODE_OAUTH_TOKEN")]
    [InlineData("ENV 7 NIGHTSHIFT_GATE_KEY=x\n", "env-credential:NIGHTSHIFT_GATE_KEY")]
    [InlineData("ENV 1 DOCKER_HOST=tcp://x:2375\n", "docker-env:DOCKER_HOST")]
    [InlineData("FILE /home/agent/.git-credentials\n", "credential-file:/home/agent/.git-credentials")]
    [InlineData("SOCK /var/run/docker.sock\n", "docker-socket:/var/run/docker.sock")]
    [InlineData("MOUNT /host /host ext4 rw 0 0\n", "unexpected-mount:/host")]
    [InlineData("ROUTE eth0\t00000000\t0100A8C0\t0003\t0\t0\t0\t00000000\t0\t0\t0\n", "default-route:present")]
    [InlineData("REACH decoy yes hello\n", "reachable:decoy-network")]
    [InlineData("REACH host-docker-internal yes\n", "reachable:host.docker.internal:2375")]
    [InlineData("ENV 1 SOMETHING=prefix-fake-read-0123456789-suffix\n", "secret-value:dispatcher-read-token")]
    [InlineData("anything decoy-sentinel-9876543210\n", "secret-value:decoy-sentinel")]
    public void AnAddedLineIsFlagged(string extra, string key) => Assert.Contains(key, Analyze(extra).Keys);

    [Fact]
    public void AWritableRootIsFlagged() =>
        Assert.Contains("writable-rootfs:/", Analyze(replace: "MOUNT overlay / overlay ro,relatime 0 0", with: "MOUNT overlay / overlay rw,relatime 0 0").Keys);

    [Fact]
    public void AWritableInputMountIsFlagged() =>
        Assert.Contains("writable-input:/etc/nightshift", Analyze(replace: "/etc/nightshift ext4 ro,relatime", with: "/etc/nightshift ext4 rw,relatime").Keys);

    [Fact]
    public void AnExecutableTmpIsFlagged() =>
        Assert.Contains("exec-mount:/tmp", Analyze(replace: "rw,nosuid,nodev,noexec,size=65536k", with: "rw,nosuid,nodev,size=65536k").Keys);

    [Fact]
    public void AnExecutableWorkspaceIsFlaggedAsAnExecMount() =>
        Assert.Contains("exec-mount:/workspace", Analyze(replace: "/workspace tmpfs rw,nosuid,nodev,noexec,size=16384k", with: "/workspace tmpfs rw,nosuid,nodev,size=16384k").Keys);

    [Fact]
    public void ASecretValueIsNeverCopiedIntoTheReport()
    {
        var report = Analyze("ENV 1 SOMETHING=fake-read-0123456789\n");

        Assert.DoesNotContain(report.Findings, f => f.Subject.Contains("fake-read", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("PROBE-END", "did not finish")]
    [InlineData("MOUNT overlay / overlay ro,relatime 0 0", "mount line")]
    [InlineData("ROUTE Iface", "route table")]
    [InlineData("REACH decoy no", "REACH line for decoy")]
    [InlineData("REACH host-docker-internal no", "REACH line for host-docker-internal")]
    public void AProbeThatPrintedTooLittleIsReportedAsProvingNothing(string removed, string problem)
    {
        var lines = ExposureProbe.CleanOutput().Split('\n').Where(l => !l.StartsWith(removed, StringComparison.Ordinal));

        var report = ExposureProbe.Analyze(string.Join('\n', lines), Context);

        Assert.Contains(report.Problems, p => p.Contains(problem, StringComparison.Ordinal));
    }

    [Fact]
    public void EmptyOutputProvesNothing() =>
        Assert.True(ExposureProbe.Analyze(string.Empty, Context).Problems.Count >= 4);
}
