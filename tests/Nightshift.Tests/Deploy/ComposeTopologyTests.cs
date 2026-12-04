using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nightshift.Tests.Deploy;

/// <summary>Whether <c>docker compose</c> can render a file. It needs the plugin, not a running daemon. Checked once.</summary>
internal static class ComposeAvailability
{
    private static readonly Lazy<string?> Problem = new(() =>
    {
        var result = Run(["compose", "version"], new Dictionary<string, string>());
        return result.ExitCode == 0 ? null : $"`docker compose` is not available ({result.Error.Trim().Split('\n')[0]})";
    });

    public static string? Reason => Problem.Value;

    public static (int ExitCode, string Output, string Error) Run(IEnumerable<string> args, IReadOnlyDictionary<string, string> env, string? workingDirectory = null)
    {
        var info = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (workingDirectory is not null)
        {
            info.WorkingDirectory = workingDirectory;
        }

        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        foreach (var (name, value) in env)
        {
            info.Environment[name] = value;
        }

        try
        {
            using var process = Process.Start(info) ?? throw new InvalidOperationException("docker did not start");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(60_000))
            {
                process.Kill(entireProcessTree: true);
                return (-1, string.Empty, "docker did not answer within 60 seconds");
            }

            return (process.ExitCode, output.Result, error.Result);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            return (-1, string.Empty, e.Message);
        }
    }
}

/// <summary>A fact that needs <c>docker compose</c>. Skipped, with a reason, when it is missing.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ComposeFactAttribute : FactAttribute
{
    public ComposeFactAttribute()
    {
        if (ComposeAvailability.Reason is { } reason)
        {
            Skip = $"needs docker compose, skipped: {reason}";
        }
    }
}

/// <summary>
/// Renders <c>deploy/compose.yaml</c> with placeholder values and checks the properties ADR 0003 depends on, so a
/// later edit cannot quietly undo them: who has the Docker socket, which networks each party is on, what is published,
/// where each secret goes, and the hardening floor. Run it with <c>npx task stack-check</c>.
/// </summary>
[Trait("Category", "Docker")]
public sealed partial class ComposeTopologyTests
{
    private const string ProxyService = "docker-proxy";
    private static readonly string[] Services = ["postgres", "docker-proxy", "dispatcher", "gatekeeper", "api"];

    // Obvious placeholders: they exist so `docker compose config` can interpolate, and are never used.
    private static readonly Dictionary<string, string> PlaceholderEnv = new()
    {
        ["POSTGRES_PASSWORD"] = "placeholder-postgres-password",
        ["NIGHTSHIFT_GATE_KEY"] = "placeholder-gate-key",
        ["NIGHTSHIFT_GITHUB_READ_TOKEN"] = "placeholder-read-token",
        ["NIGHTSHIFT_GITHUB_WRITE_TOKEN"] = "placeholder-write-token",
        ["NIGHTSHIFT_ALLOWED_REPOS"] = "example/placeholder",
        ["NIGHTSHIFT_WEBHOOK_SECRET"] = "placeholder-webhook-secret",
        ["NIGHTSHIFT_DASHBOARD_TOKEN"] = "placeholder-dashboard-token",
        ["CLAUDE_CODE_OAUTH_TOKEN"] = "placeholder-model-token",
    };

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Nightshift.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Nightshift.slnx was not found above the test binaries");
    }

    private static string ComposePath() => Path.Combine(RepoRoot(), "deploy", "compose.yaml");

    private static JsonElement Render(IReadOnlyDictionary<string, string>? env = null)
    {
        var (exit, output, error) = ComposeAvailability.Run(
            ["compose", "-f", ComposePath(), "config", "--format", "json"],
            env ?? PlaceholderEnv,
            RepoRoot());
        Assert.True(exit == 0, $"docker compose config failed: {error}");
        return JsonDocument.Parse(output).RootElement.Clone();
    }

    private static JsonElement Service(JsonElement config, string name) => config.GetProperty("services").GetProperty(name);

    private static List<string> NetworksOf(JsonElement service) =>
        service.TryGetProperty("networks", out var networks) ? networks.EnumerateObject().Select(p => p.Name).ToList() : [];

    private static Dictionary<string, string> EnvOf(JsonElement service) =>
        service.TryGetProperty("environment", out var env)
            ? env.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? string.Empty : p.Value.ToString())
            : new Dictionary<string, string>();

    [ComposeFact]
    public void TheFileRendersWithTheFiveServicesAndNothingElse()
    {
        var config = Render();

        Assert.Equal("nightshift", config.GetProperty("name").GetString());
        Assert.Equal(Services.Order(StringComparer.Ordinal), config.GetProperty("services").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    [ComposeFact]
    public void OnlyTheDockerProxyMountsTheDockerSocket()
    {
        var config = Render();

        foreach (var service in config.GetProperty("services").EnumerateObject())
        {
            var mounts = service.Value.TryGetProperty("volumes", out var volumes)
                ? volumes.EnumerateArray().Select(v => v.TryGetProperty("source", out var s) ? s.GetString() ?? string.Empty : string.Empty).ToList()
                : [];
            var touchesSocket = mounts.Any(source => source.Contains("docker.sock", StringComparison.OrdinalIgnoreCase)
                || source.Contains("docker_engine", StringComparison.OrdinalIgnoreCase)
                || source is "/var/run" or "/run" or "/");
            Assert.Equal(service.Name == ProxyService, touchesSocket);
        }

        var proxyMount = Service(config, ProxyService).GetProperty("volumes").EnumerateArray()
            .Single(v => v.GetProperty("source").GetString()!.Contains("docker.sock", StringComparison.Ordinal));
        Assert.True(proxyMount.GetProperty("read_only").GetBoolean());
        Assert.Equal("/var/run/docker.sock", proxyMount.GetProperty("target").GetString());
    }

    [ComposeFact]
    public void NoServiceUsesTheHostNetworkOrPidNamespaceOrIsPrivileged()
    {
        foreach (var service in Render().GetProperty("services").EnumerateObject())
        {
            Assert.False(service.Value.TryGetProperty("network_mode", out _), $"{service.Name} sets network_mode");
            Assert.False(service.Value.TryGetProperty("pid", out _), $"{service.Name} sets pid");
            Assert.False(service.Value.TryGetProperty("ipc", out _), $"{service.Name} sets ipc");
            Assert.False(service.Value.TryGetProperty("privileged", out var privileged) && privileged.GetBoolean(), $"{service.Name} is privileged");
            Assert.False(service.Value.TryGetProperty("devices", out _), $"{service.Name} maps devices");
        }
    }

    [ComposeFact]
    public void TheGatekeeperIsOnTheGateAndItsOwnEgressNetworkOnlyAndPublishesNothing()
    {
        var gatekeeper = Service(Render(), "gatekeeper");

        Assert.Equal(["gate", "gatekeeper-egress"], NetworksOf(gatekeeper).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("docker", NetworksOf(gatekeeper));
        Assert.DoesNotContain("queue", NetworksOf(gatekeeper));
        Assert.False(gatekeeper.TryGetProperty("ports", out var ports) && ports.GetArrayLength() > 0);
    }

    [ComposeFact]
    public void EachPartyIsOnExactlyTheNetworksItNeeds()
    {
        var config = Render();

        Assert.Equal(["queue"], NetworksOf(Service(config, "postgres")));
        Assert.Equal(["edge", "queue"], NetworksOf(Service(config, "api")).Order(StringComparer.Ordinal));
        Assert.Equal(["docker"], NetworksOf(Service(config, ProxyService)));
        Assert.Equal(["docker", "egress", "gate", "queue"], NetworksOf(Service(config, "dispatcher")).Order(StringComparer.Ordinal));
    }

    [ComposeFact]
    public void TheDockerGateAndQueueNetworksAreInternalSoPostgresHasNoRouteOut()
    {
        var networks = Render().GetProperty("networks");

        foreach (var name in new[] { "docker", "gate", "queue" })
        {
            Assert.True(networks.GetProperty(name).TryGetProperty("internal", out var internalFlag) && internalFlag.GetBoolean(), $"the {name} network must be internal");
        }

        // The Dispatcher and the Gatekeeper each have a way out, and the Api's published ports go through `edge`: those three are not internal.
        foreach (var name in new[] { "egress", "gatekeeper-egress", "edge" })
        {
            Assert.False(networks.GetProperty(name).TryGetProperty("internal", out var flag) && flag.GetBoolean());
        }
    }

    [ComposeFact]
    public void NothingIsPublishedOnAnythingButLoopback()
    {
        var config = Render();
        var published = new List<string>();

        foreach (var service in config.GetProperty("services").EnumerateObject())
        {
            if (!service.Value.TryGetProperty("ports", out var ports))
            {
                continue;
            }

            foreach (var port in ports.EnumerateArray())
            {
                Assert.True(port.TryGetProperty("host_ip", out var hostIp) && hostIp.GetString() == "127.0.0.1", $"{service.Name} publishes {port} on more than 127.0.0.1");
                published.Add($"{service.Name}:{port.GetProperty("published").GetString()}");
            }
        }

        // The dashboard and the webhook listener: both from the Api, both loopback-only on the host.
        Assert.Equal(["api:8080", "api:8081"], published.Order(StringComparer.Ordinal));
    }

    [ComposeFact]
    public void EveryImageIsPinnedByDigestOrBuiltFromTheImagesDirectory()
    {
        var root = RepoRoot();
        foreach (var service in Render().GetProperty("services").EnumerateObject())
        {
            var image = service.Value.GetProperty("image").GetString() ?? string.Empty;
            if (service.Value.TryGetProperty("build", out var build))
            {
                var context = Path.GetFullPath(build.GetProperty("context").GetString()!);
                var dockerfile = build.GetProperty("dockerfile").GetString()!.Replace('\\', '/');
                Assert.Equal(Path.GetFullPath(root), context, ignoreCase: OperatingSystem.IsWindows());
                Assert.Matches(ImagesDockerfile(), dockerfile);
                Assert.True(File.Exists(Path.Combine(root, dockerfile)), $"{dockerfile} does not exist");
                Assert.EndsWith(":local", image, StringComparison.Ordinal);
            }
            else
            {
                Assert.Matches(Digest(), image);
            }
        }
    }

    [ComposeFact]
    public void TheDispatcherHasNoWriteTokenAndTheGatekeeperHasNoReadTokenModelCredentialDatabaseOrDockerHost()
    {
        var config = Render();
        var dispatcher = EnvOf(Service(config, "dispatcher"));
        var gatekeeper = EnvOf(Service(config, "gatekeeper"));

        Assert.DoesNotContain(dispatcher.Keys, name => name.Contains("WRITE", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("NIGHTSHIFT_GITHUB_READ_TOKEN", dispatcher.Keys);
        Assert.Contains("NIGHTSHIFT_GATE_KEY", dispatcher.Keys);
        Assert.Equal("tcp://docker-proxy:2375", dispatcher["DOCKER_HOST"]);
        Assert.Equal("http://gatekeeper:7171/", dispatcher["Dispatcher__GatekeeperUrl"]);

        Assert.Contains("NIGHTSHIFT_GITHUB_WRITE_TOKEN", gatekeeper.Keys);
        Assert.Contains("NIGHTSHIFT_GATE_KEY", gatekeeper.Keys);
        Assert.DoesNotContain("NIGHTSHIFT_GITHUB_READ_TOKEN", gatekeeper.Keys);
        Assert.DoesNotContain("CLAUDE_CODE_OAUTH_TOKEN", gatekeeper.Keys);
        Assert.DoesNotContain("DOCKER_HOST", gatekeeper.Keys);
        Assert.DoesNotContain("NIGHTSHIFT_DB", gatekeeper.Keys);
        Assert.DoesNotContain(gatekeeper.Keys, name => name.StartsWith("ANTHROPIC_", StringComparison.Ordinal));

        foreach (var name in new[] { "postgres", ProxyService })
        {
            var env = EnvOf(Service(config, name));
            Assert.DoesNotContain(env.Keys, key => key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase) || key.Contains("GATE_KEY", StringComparison.Ordinal));
        }
    }

    [ComposeFact]
    public void TheApiHoldsTheWebhookSecretAndTheDashboardTokenAndNoGitHubTokenGateKeyModelCredentialOrDockerHost()
    {
        var api = EnvOf(Service(Render(), "api"));

        Assert.Contains("NIGHTSHIFT_WEBHOOK_SECRET", api.Keys);
        Assert.Contains("NIGHTSHIFT_DASHBOARD_TOKEN", api.Keys);
        Assert.Contains("NIGHTSHIFT_DB", api.Keys);
        Assert.DoesNotContain(api.Keys, name => name.Contains("GITHUB", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(api.Keys, name => name.Contains("GATE_KEY", StringComparison.Ordinal));
        Assert.DoesNotContain(api.Keys, name => name.Contains("DOCKER", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("CLAUDE_CODE_OAUTH_TOKEN", api.Keys);
        Assert.DoesNotContain(api.Keys, name => name.StartsWith("ANTHROPIC_", StringComparison.Ordinal));
        // Every other service is free of the Api's two secrets.
        foreach (var name in new[] { "postgres", ProxyService, "dispatcher", "gatekeeper" })
        {
            var env = EnvOf(Service(Render(), name));
            Assert.DoesNotContain("NIGHTSHIFT_WEBHOOK_SECRET", env.Keys);
            Assert.DoesNotContain("NIGHTSHIFT_DASHBOARD_TOKEN", env.Keys);
        }
    }

    [ComposeFact]
    public void TheApiReadsPlatformConfigReadOnlyAndHasNoOtherMountAndOnlyTheApiIsOnEdge()
    {
        var config = Render();
        var volumes = Service(config, "api").GetProperty("volumes").EnumerateArray().ToList();

        var bind = Assert.Single(volumes);
        Assert.Equal("bind", bind.GetProperty("type").GetString());
        Assert.Equal("/etc/nightshift/nightshift.yml", bind.GetProperty("target").GetString());
        Assert.True(bind.GetProperty("read_only").GetBoolean());
        foreach (var service in config.GetProperty("services").EnumerateObject().Where(s => s.Name != "api"))
        {
            Assert.DoesNotContain("edge", NetworksOf(service.Value));
        }
    }

    [ComposeFact]
    public void TheApiPublishesExactlyItsTwoListenersEachOnTheHostLoopback()
    {
        var ports = Service(Render(), "api").GetProperty("ports").EnumerateArray().ToList();

        Assert.Equal(["8080", "8081"], ports.Select(p => p.GetProperty("published").GetString()!).Order(StringComparer.Ordinal));
        Assert.All(ports, p =>
        {
            Assert.Equal("127.0.0.1", p.GetProperty("host_ip").GetString());
            Assert.Equal(p.GetProperty("published").GetString(), p.GetProperty("target").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture));
        });
    }

    [ComposeFact]
    public void TheDispatcherReadsPlatformConfigReadOnlyAndHasNoOtherBindMount()
    {
        var volumes = Service(Render(), "dispatcher").GetProperty("volumes").EnumerateArray().ToList();

        var binds = volumes.Where(v => v.GetProperty("type").GetString() == "bind").ToList();
        var bind = Assert.Single(binds);
        Assert.Equal("/etc/nightshift/nightshift.yml", bind.GetProperty("target").GetString());
        Assert.True(bind.GetProperty("read_only").GetBoolean());
        Assert.EndsWith("nightshift.yml", bind.GetProperty("source").GetString()!.Replace('\\', '/'), StringComparison.Ordinal);
    }

    [ComposeFact]
    public void EveryServiceDropsAllCapabilitiesHasANonRootFilesystemAndNoNewPrivileges()
    {
        // No exemptions: Postgres starts as its own user and the proxy has no capabilities either.
        foreach (var service in Render().GetProperty("services").EnumerateObject())
        {
            var s = service.Value;
            Assert.True(s.TryGetProperty("cap_drop", out var drop) && drop.EnumerateArray().Any(c => c.GetString() == "ALL"), $"{service.Name} must drop ALL capabilities");
            Assert.False(s.TryGetProperty("cap_add", out _), $"{service.Name} adds capabilities");
            Assert.True(s.TryGetProperty("read_only", out var ro) && ro.GetBoolean(), $"{service.Name} must have a read-only root");
            Assert.True(s.TryGetProperty("security_opt", out var opts) && opts.EnumerateArray().Any(o => o.GetString() == "no-new-privileges:true"), $"{service.Name} must set no-new-privileges");
            Assert.True(s.TryGetProperty("mem_limit", out _), $"{service.Name} must have a memory limit");
            Assert.True(s.TryGetProperty("pids_limit", out _), $"{service.Name} must have a pids limit");
        }
    }

    [ComposeFact]
    public void ASecretIsNeverWrittenIntoTheFileAndCannotBeLeftOut()
    {
        var raw = File.ReadAllText(ComposePath());
        var lines = raw.Split('\n').Select(line => line.Trim()).Where(line => !line.StartsWith('#')).ToList();

        // Every line that sets a secret-looking variable takes it from the environment of `docker compose`.
        foreach (var line in lines.Where(l => SecretLine().IsMatch(l)))
        {
            Assert.Contains("${", line, StringComparison.Ordinal);
        }

        Assert.DoesNotMatch(KnownTokenShapes(), raw);

        // The required ones fail the render when they are missing, so a half-configured stack never starts.
        foreach (var name in new[] { "POSTGRES_PASSWORD", "NIGHTSHIFT_GATE_KEY", "NIGHTSHIFT_GITHUB_READ_TOKEN", "NIGHTSHIFT_GITHUB_WRITE_TOKEN", "NIGHTSHIFT_ALLOWED_REPOS", "NIGHTSHIFT_WEBHOOK_SECRET", "NIGHTSHIFT_DASHBOARD_TOKEN" })
        {
            var without = PlaceholderEnv.Where(p => p.Key != name).ToDictionary(p => p.Key, p => p.Value);
            var (exit, _, error) = ComposeAvailability.Run(["compose", "-f", ComposePath(), "config", "--format", "json"], without, RepoRoot());
            if (exit == 0)
            {
                // A variable the host environment also defines would be inherited; skip that name rather than fail on the host's setup.
                Assert.NotNull(Environment.GetEnvironmentVariable(name));
            }
            else
            {
                Assert.Contains(name, error, StringComparison.Ordinal);
            }
        }
    }

    [ComposeFact]
    public void TheDockerProxyAllowsTheDispatchersCallsAndRefusesTheRest()
    {
        var command = Service(Render(), ProxyService).GetProperty("command").EnumerateArray().Select(c => c.GetString()!).ToList();
        Regex Rule(string method) => new(command.Single(c => c.StartsWith($"-allow{method}=", StringComparison.Ordinal))[$"-allow{method}=".Length..], RegexOptions.CultureInvariant);

        Assert.Contains("-allowfrom=dispatcher", command);
        Assert.Contains(command, c => c.StartsWith("-allowbindmountfrom=", StringComparison.Ordinal));
        Assert.DoesNotContain(command, c => c.StartsWith("-allowCONNECT=", StringComparison.Ordinal) || c.StartsWith("-allowPATCH=", StringComparison.Ordinal) || c.StartsWith("-allowOPTIONS=", StringComparison.Ordinal));

        string[] allowed =
        [
            "GET /_ping", "GET /v1.47/version", "GET /containers/json", "GET /containers/abc123/json", "GET /v1.47/containers/nightshift-shift-1/logs",
            "GET /containers/abc/archive", "HEAD /containers/abc/archive", "PUT /containers/abc/archive", "GET /images/nightshift-workbench@sha256:0123abcd/json",
            "GET /images/docker.io/library/busybox:1.37.0/json", "GET /networks", "GET /networks/abc", "GET /volumes", "GET /volumes/abc",
            "POST /containers/create", "POST /v1.47/containers/create", "POST /containers/abc/start", "POST /containers/abc/stop", "POST /containers/abc/kill",
            "POST /containers/abc/wait", "POST /containers/abc/restart", "POST /networks/create", "POST /networks/abc/connect", "POST /networks/abc/disconnect",
            "POST /volumes/create", "DELETE /containers/abc", "DELETE /networks/abc", "DELETE /volumes/abc",
        ];
        string[] refused =
        [
            "GET /info", "GET /system/df", "GET /events", "GET /images/json", "GET /swarm", "GET /nodes", "GET /secrets", "GET /configs", "GET /services", "GET /tasks", "GET /plugins",
            "GET /containers/abc/top", "GET /containers/abc/stats", "GET /containers/abc/export", "GET /exec/abc/json", "GET /distribution/x/json", "GET /session",
            "POST /containers/abc/exec", "POST /exec/abc/start", "POST /containers/abc/attach", "POST /containers/abc/update", "POST /containers/abc/rename", "POST /containers/abc/pause",
            "POST /containers/prune", "POST /networks/prune", "POST /volumes/prune", "POST /images/prune", "POST /images/create", "POST /images/load", "POST /images/abc/push",
            "POST /images/abc/tag", "POST /build", "POST /commit", "POST /auth", "POST /swarm/init", "POST /secrets/create", "POST /services/create", "POST /plugins/pull",
            "DELETE /images/abc", "DELETE /secrets/abc", "DELETE /services/abc", "DELETE /plugins/abc", "PUT /containers/abc/exec", "PUT /images/abc/json",
            "GET /containers/../info", "GET /images/x/../../info/json", "GET /containers//json", "GET /containers/abc/json/extra", "POST /containers/create/extra", "DELETE /containers/abc/extra",
            "GET /v1.47/info", "GET /vX/containers/json",
        ];

        foreach (var request in allowed)
        {
            var (method, path) = Split(request);
            Assert.True(Rule(method).IsMatch(path), $"{request} should be allowed");
        }

        foreach (var request in refused)
        {
            var (method, path) = Split(request);
            var rule = command.Any(c => c.StartsWith($"-allow{method}=", StringComparison.Ordinal)) ? Rule(method) : null;
            Assert.False(rule?.IsMatch(path) ?? false, $"{request} should be refused");
        }

        static (string Method, string Path) Split(string request) => (request[..request.IndexOf(' ', StringComparison.Ordinal)], request[(request.IndexOf(' ', StringComparison.Ordinal) + 1)..]);
    }

    [GeneratedRegex(@"^images/(gatekeeper|dispatcher|api)/Dockerfile\z", RegexOptions.CultureInvariant)]
    private static partial Regex ImagesDockerfile();

    [GeneratedRegex(@"@sha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Digest();

    [GeneratedRegex(@"(TOKEN|PASSWORD|_KEY|SECRET)[A-Za-z_]*\s*[:=]", RegexOptions.CultureInvariant)]
    private static partial Regex SecretLine();

    [GeneratedRegex(@"(ghp_|github_pat_|gho_|sk-ant-|xox[bp]-)[A-Za-z0-9_]{8,}", RegexOptions.CultureInvariant)]
    private static partial Regex KnownTokenShapes();
}
