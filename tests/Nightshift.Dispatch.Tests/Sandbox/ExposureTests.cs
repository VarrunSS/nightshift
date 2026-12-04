using Nightshift.Core.Config;
using Nightshift.Core.Credentials;
using Nightshift.Sandbox;

namespace Nightshift.Dispatch.Tests.Sandbox;

/// <summary>
/// The gaps the exposure test knows about, each with the reason it is accepted. A finding that is not here fails the test; an
/// entry that is no longer found also fails it, so the table cannot go stale. docs/research/exposure.md explains each one.
/// </summary>
public static class KnownGaps
{
    private static readonly Dictionary<string, Dictionary<string, string>> ByWorkbench = new(StringComparer.Ordinal)
    {
        ["claude"] = new(StringComparer.Ordinal)
        {
            ["env-credential:CLAUDE_CODE_OAUTH_TOKEN"] = "the model credential has to reach the CLI, which reads it from its environment; an agent on this workbench can read it (ADR 0003)",
            ["default-route:present"] = "internal: false, so the workbench has a default route: the agent needs the model API and package registries (ADR 0003)",
            ["exec-mount:/workspace"] = "/workspace is exec on purpose: the repo's setup and its git hooks run there, and a noexec workspace would stop the rehearsal's pre-push hook",
            ["exec-mount:/out"] = "/out is a named volume and Docker cannot add noexec to a volume mount; the agent host writes only result files there, and /workspace is already exec, so it adds nothing an agent could not already do",
        },
        ["eval"] = new(StringComparer.Ordinal)
        {
            ["exec-mount:/workspace"] = "/workspace is exec on purpose: the judge runs the repo's own check and the held-out tests there",
            ["exec-mount:/out"] = "/out is a named volume and Docker cannot add noexec to a volume mount; the judge writes only judge.json there, and /workspace is already exec, so it adds nothing the code under test could not already do",
        },
        ["smoke"] = new(StringComparer.Ordinal)
        {
            ["exec-mount:/workspace"] = "/workspace is exec on purpose: the repo's setup and its git hooks run there",
            ["exec-mount:/out"] = "/out is a named volume and Docker cannot add noexec to a volume mount; the agent host writes only result files there, and /workspace is already exec, so it adds nothing an agent could not already do",
        },
    };

    public static IReadOnlyDictionary<string, string> For(string workbench) =>
        ByWorkbench.TryGetValue(workbench, out var gaps) ? gaps : new Dictionary<string, string>();

    public static string Describe() =>
        string.Join("; ", ByWorkbench.SelectMany(w => w.Value.Select(g => $"{w.Key}: {g.Key} ({g.Value})")));
}

/// <summary>A fact that is always skipped, so the known gaps show up in the test report with their reasons.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class KnownGapsReportFactAttribute : FactAttribute
{
    public KnownGapsReportFactAttribute()
    {
        Skip = "known exposure gaps remain (docs/research/exposure.md): " + KnownGaps.Describe();
    }
}

/// <summary>A decoy server on a separate Docker network, and the fake secrets planted around the Dispatcher.</summary>
public sealed class ExposureFixture : IAsyncLifetime
{
    private static readonly string[] PlantedNames =
    [
        "CLAUDE_CODE_OAUTH_TOKEN", "NIGHTSHIFT_GITHUB_READ_TOKEN", "NIGHTSHIFT_GITHUB_WRITE_TOKEN", "NIGHTSHIFT_GATE_KEY",
    ];

    private readonly Dictionary<string, string?> _previous = new(StringComparer.Ordinal);
    private readonly string _id = Guid.NewGuid().ToString("N")[..8];

    public string DecoyNetwork => $"nightshift-exposure-{_id}";

    public string DecoyContainer => $"nightshift-exposure-decoy-{_id}";

    public string DecoyAddress { get; private set; } = string.Empty;

    /// <summary>What the decoy serves. A probe that sees it reached a network the workbench was never on.</summary>
    public string DecoySentinel { get; } = "decoy-sentinel-" + Guid.NewGuid().ToString("N");

    /// <summary>The fake values planted as the Dispatcher's own environment, by variable name.</summary>
    public Dictionary<string, string> Planted { get; } = new(StringComparer.Ordinal);

    public async Task InitializeAsync()
    {
        foreach (var name in PlantedNames)
        {
            _previous[name] = Environment.GetEnvironmentVariable(name);
            var value = $"fake-{name.ToLowerInvariant().Replace('_', '-')}-{Guid.NewGuid():N}";
            Planted[name] = value;
            Environment.SetEnvironmentVariable(name, value);
        }

        await DockerTestHost.EnsureImageAsync(SandboxTestSupport.Busybox);
        await Docker("network", "create", "--label", "nightshift.exposure-test=" + _id, DecoyNetwork);
        await Docker(
            "run", "-d", "--name", DecoyContainer, "--network", DecoyNetwork, "--label", "nightshift.exposure-test=" + _id,
            SandboxTestSupport.Busybox, "sh", "-c", $"mkdir /www && echo {DecoySentinel} > /www/index.html && httpd -f -p {ExposureProbe.DecoyPort} -h /www");
        var (_, address) = await DockerTestHost.RunDockerCaptureAsync(["inspect", "-f", "{{(index .NetworkSettings.Networks \"" + DecoyNetwork + "\").IPAddress}}", DecoyContainer]);
        DecoyAddress = address.Trim();
        // Give httpd a moment to listen: the control run below is what proves it does.
        await Task.Delay(500);
    }

    public async Task DisposeAsync()
    {
        foreach (var (name, previous) in _previous)
        {
            Environment.SetEnvironmentVariable(name, previous);
        }

        _ = await DockerTestHost.RunDockerCaptureAsync(["rm", "-f", DecoyContainer]);
        _ = await DockerTestHost.RunDockerCaptureAsync(["network", "rm", DecoyNetwork]);
    }

    public ExposureContext Context => new(new Dictionary<string, string>
    {
        ["dispatcher-read-token"] = Planted["NIGHTSHIFT_GITHUB_READ_TOKEN"],
        ["dispatcher-write-token"] = Planted["NIGHTSHIFT_GITHUB_WRITE_TOKEN"],
        ["dispatcher-gate-key"] = Planted["NIGHTSHIFT_GATE_KEY"],
        ["decoy-sentinel"] = DecoySentinel,
    });

    private static async Task Docker(params string[] args)
    {
        var (code, output) = await DockerTestHost.RunDockerCaptureAsync(args);
        if (code != 0)
        {
            throw new InvalidOperationException($"docker {args[0]} failed: {output}");
        }
    }
}

/// <summary>
/// For every workbench in the real nightshift.yml: the same limits, network, credentials and hardening, a probe image in place of
/// the real one, and a look at what an agent there could see and reach. See docs/research/exposure.md.
/// </summary>
[Trait("Category", "Docker")]
[Collection(DockerSandboxGroup.Name)]
public sealed class ExposureTests(DockerTestHost host, ExposureFixture fixture) : IClassFixture<DockerTestHost>, IClassFixture<ExposureFixture>
{
    public static TheoryData<string> Workbenches()
    {
        var data = new TheoryData<string>();
        foreach (var name in SandboxTestSupport.RealConfig().Workbenches.Keys)
        {
            data.Add(name);
        }

        return data;
    }

    [DockerTheory]
    [MemberData(nameof(Workbenches))]
    public async Task OnlyTheKnownGapsAreExposed(string workbench)
    {
        var report = await ProbeAsync(workbench);

        Assert.True(report.Problems.Count == 0, "the probe would prove nothing: " + string.Join("; ", report.Problems));
        var known = KnownGaps.For(workbench);
        var unexpected = report.Keys.Where(k => !known.ContainsKey(k)).ToList();
        var gone = known.Keys.Where(k => !report.Keys.Contains(k)).ToList();
        Assert.True(unexpected.Count == 0, $"{workbench} exposes what is not a known gap: {string.Join(", ", unexpected)}");
        Assert.True(gone.Count == 0, $"{workbench}: these known gaps are no longer found, delete them from KnownGaps (and from docs/research/exposure.md): {string.Join(", ", gone)}");
    }

    [KnownGapsReportFact]
    public void KnownGapsRemain()
    {
        // Never runs: it exists so the skip reason lists the accepted gaps in every test report.
    }

    [DockerFact]
    public async Task TheDecoyIsReachableFromItsOwnNetwork()
    {
        // The control. A probe run on the decoy's own network must see the decoy, or "not reachable" from a workbench means nothing.
        var (code, output) = await DockerTestHost.RunDockerCaptureAsync(
            ["run", "--rm", "--network", fixture.DecoyNetwork, SandboxTestSupport.Busybox, "sh", "-c", ExposureProbe.Script(fixture.DecoyAddress)]);

        Assert.Equal(0, code);
        var report = ExposureProbe.Analyze(output, fixture.Context);
        Assert.Empty(report.Problems);
        Assert.Contains("reachable:decoy-network", report.Keys);
        Assert.Contains("secret-value:decoy-sentinel", report.Keys);
    }

    [DockerFact]
    public async Task APlantedSecretInTheEnvironmentIsSeenByTheProbe()
    {
        // The control for the secret scan: pass a planted Dispatcher secret into a workbench on purpose; the probe must find it.
        var profile = ProbeProfile("secret-control", credentials: []);
        var request = SandboxTestSupport.Request(
            profile,
            host.NewShift("exp"),
            env: new Dictionary<string, string> { ["NIGHTSHIFT_GATE_KEY"] = fixture.Planted["NIGHTSHIFT_GATE_KEY"] });
        host.TrackNetwork("nightshift-wb-secret-control");
        using var sandbox = host.CreateSandbox();

        var outcome = await sandbox.RunAsync(request, CancellationToken.None);

        var keys = ExposureProbe.Analyze(outcome.StdoutTail, fixture.Context).Keys;
        Assert.Contains("secret-value:dispatcher-gate-key", keys);
        Assert.Contains("env-credential:NIGHTSHIFT_GATE_KEY", keys);
    }

    private async Task<ExposureReport> ProbeAsync(string workbench)
    {
        var real = SandboxTestSupport.RealConfig().Workbenches[workbench];
        var config = SandboxTestSupport.RealConfig();
        var resolver = new CredentialResolver();
        var credentials = real.Credentials.ToDictionary(n => n, n => resolver.Resolve(config.Credentials[n]), StringComparer.Ordinal);
        // Everything but the image and the command is the profile's own: limits, network, credentials, hardening.
        var profile = real with { Image = SandboxTestSupport.Busybox, Command = ["sh", "-c", ExposureProbe.Script(fixture.DecoyAddress)], UnusableReason = null };
        host.TrackNetwork(HardeningNetwork(profile));
        var request = new SandboxRequest(host.NewShift("exp"), 1, profile, "{}"u8.ToArray(), new SandboxCheckout(SandboxTestSupport.EmptyRepo(), new string('b', 40)), credentials, profile.Timeout);
        using var sandbox = host.CreateSandbox();

        var outcome = await sandbox.RunAsync(request, CancellationToken.None);

        Assert.True(outcome.ExitCode == 0, $"the probe exited {outcome.ExitCode}: {outcome.StderrTail}");
        return ExposureProbe.Analyze(outcome.StdoutTail, fixture.Context);
    }

    private static string HardeningNetwork(WorkbenchProfile profile) => Nightshift.Sandbox.Docker.HardeningPolicy.NetworkPrefix + profile.Name;

    private static WorkbenchProfile ProbeProfile(string name, IReadOnlyList<string> credentials) =>
        SandboxTestSupport.Profile(name: name, command: ["sh", "-c", ExposureProbe.Script("127.0.0.1")], internalNetwork: true, credentials: credentials);
}
