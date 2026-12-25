// Docker.DotNet's models are not null-annotated (every collection starts out null), so these mutations switch nullability checks off.
#nullable disable
using System.Text.Json;
using Docker.DotNet.Models;
using Nightshift.Core.Config;
using Nightshift.Sandbox;
using Nightshift.Sandbox.Docker;

namespace Nightshift.Dispatch.Tests.Sandbox;

/// <summary>One way to break the floor: what to change in a good request, and what the violation must say.</summary>
public sealed record Mutation(string Name, Action<CreateContainerParameters> Apply, string Expected);

public sealed class HardeningPolicyTests
{
    private static readonly IReadOnlyList<Mutation> Mutations =
    [
        // image and name
        new("image by tag only", p => p.Image = "busybox:1.37.0", "pinned by digest"),
        new("image with a short digest", p => p.Image = "busybox@sha256:abc123", "pinned by digest"),
        new("image with an uppercase digest", p => p.Image = "busybox@sha256:" + new string('A', 64), "pinned by digest"),
        new("empty image", p => p.Image = "", "pinned by digest"),
        new("container name outside the prefix", p => p.Name = "web", "container name must start with nightshift-"),

        // user
        new("root user", p => p.User = "0:0", "must not be root"),
        new("root gid", p => p.User = "20001:0", "must not be root"),
        new("named user", p => p.User = "root", "numeric non-root"),
        new("uid without gid", p => p.User = "20001", "numeric non-root"),
        new("no user at all", p => p.User = null, "numeric non-root"),
        new("user with a trailing newline", p => p.User = "20001:20001\n", "numeric non-root"),

        // capabilities and privileges
        new("capabilities not dropped", p => p.HostConfig.CapDrop = null, "CapDrop must be exactly ALL"),
        new("only one capability dropped", p => p.HostConfig.CapDrop = ["NET_RAW"], "CapDrop must be exactly ALL"),
        new("a capability added", p => p.HostConfig.CapAdd = ["SYS_ADMIN"], "CapAdd must be empty"),
        new("privileged", p => p.HostConfig.Privileged = true, "Privileged must be false"),
        new("no-new-privileges missing", p => p.HostConfig.SecurityOpt = [], "no-new-privileges"),
        new("seccomp unconfined", p => p.HostConfig.SecurityOpt = ["no-new-privileges", "seccomp=unconfined"], "seccomp=unconfined"),
        new("apparmor unconfined", p => p.HostConfig.SecurityOpt = ["no-new-privileges", "apparmor=unconfined"], "apparmor=unconfined"),
        new("an unknown runtime", p => p.HostConfig.Runtime = "nvidia", "Runtime"),
        new("process isolation", p => p.HostConfig.Isolation = "process", "Isolation"),

        // filesystem
        new("writable root filesystem", p => p.HostConfig.ReadonlyRootfs = false, "ReadonlyRootfs must be true"),
        new("no /tmp tmpfs", p => p.HostConfig.Tmpfs.Remove("/tmp"), "tmpfs /tmp is missing"),
        new("/tmp exec", p => p.HostConfig.Tmpfs["/tmp"] = "rw,exec,nosuid,nodev,size=67108864", "tmpfs /tmp must be noexec"),
        new("/tmp without noexec", p => p.HostConfig.Tmpfs["/tmp"] = "rw,nosuid,nodev,size=67108864", "tmpfs /tmp must be noexec"),
        new("/tmp without size", p => p.HostConfig.Tmpfs["/tmp"] = "rw,noexec,nosuid,nodev", "tmpfs /tmp must set a size"),
        new("/tmp with a zero size", p => p.HostConfig.Tmpfs["/tmp"] = "rw,noexec,nosuid,nodev,size=0", "tmpfs /tmp must set a size"),
        new("/tmp suid", p => p.HostConfig.Tmpfs["/tmp"] = "rw,noexec,suid,nodev,size=67108864", "tmpfs /tmp must be nosuid"),
        new("/tmp with devices", p => p.HostConfig.Tmpfs["/tmp"] = "rw,noexec,nosuid,dev,size=67108864", "tmpfs /tmp must be nodev"),
        new("/tmp owned by the user", p => p.HostConfig.Tmpfs["/tmp"] = "rw,noexec,nosuid,nodev,size=67108864,uid=20001", "tmpfs /tmp must not set uid or gid"),
        new("no /workspace tmpfs", p => p.HostConfig.Tmpfs.Remove("/workspace"), "tmpfs /workspace is missing"),
        new("/workspace noexec", p => p.HostConfig.Tmpfs["/workspace"] = "rw,noexec,nosuid,nodev,size=1048576,uid=20001,gid=20001", "tmpfs /workspace must be mounted exec"),
        new("/workspace without exec", p => p.HostConfig.Tmpfs["/workspace"] = "rw,nosuid,nodev,size=1048576,uid=20001,gid=20001", "tmpfs /workspace must be mounted exec"),
        new("/workspace without size", p => p.HostConfig.Tmpfs["/workspace"] = "rw,exec,nosuid,nodev,uid=20001,gid=20001", "tmpfs /workspace must set a size"),
        new("/workspace without uid", p => p.HostConfig.Tmpfs["/workspace"] = "rw,exec,nosuid,nodev,size=1048576,gid=20001", "tmpfs /workspace must set uid="),
        new("/workspace with another gid", p => p.HostConfig.Tmpfs["/workspace"] = "rw,exec,nosuid,nodev,size=1048576,uid=20001,gid=1", "tmpfs /workspace must set gid="),
        new("/workspace with an unknown option", p => p.HostConfig.Tmpfs["/workspace"] = "rw,exec,nosuid,nodev,size=1048576,uid=20001,gid=20001,nr_inodes=0", "option \"nr_inodes\""),
        new("an extra tmpfs", p => p.HostConfig.Tmpfs["/var"] = "rw,noexec,nosuid,nodev,size=1048576", "tmpfs \"/var\" is not allowed"),

        // volumes and mounts
        new("a bind", p => p.HostConfig.Binds = ["/:/host"], "Binds must be empty"),
        new("a bind of the Docker socket", p => p.HostConfig.Binds = ["/var/run/docker.sock:/var/run/docker.sock"], "Binds must be empty"),
        new("volumes from another container", p => p.HostConfig.VolumesFrom = ["postgres"], "VolumesFrom must be empty"),
        new("an anonymous volume", p => p.Volumes = new Dictionary<string, EmptyStruct> { ["/data"] = default }, "anonymous Volumes"),
        new("a volume driver", p => p.HostConfig.VolumeDriver = "local-persist", "VolumeDriver"),
        new("storage options", p => p.HostConfig.StorageOpt = new Dictionary<string, string> { ["size"] = "100G" }, "StorageOpt"),
        new("a bind-type mount", p => p.HostConfig.Mounts[1] = new Mount { Type = "bind", Source = "/", Target = "/out" }, "only named volumes"),
        new("a tmpfs-type mount", p => p.HostConfig.Mounts[1] = new Mount { Type = "tmpfs", Target = "/out" }, "only named volumes"),
        new("a named pipe mount", p => p.HostConfig.Mounts[1] = new Mount { Type = "npipe", Source = "//./pipe/docker_engine", Target = "/out" }, "only named volumes"),
        new("a volume outside the prefix", p => p.HostConfig.Mounts[1].Source = "pgdata", "Nightshift-managed named volume"),
        new("a writable input", p => p.HostConfig.Mounts[0].ReadOnly = false, "/etc/nightshift must be mounted read-only"),
        new("an unspecified input mode", p => p.HostConfig.Mounts[0].ReadOnly = null, "/etc/nightshift must be mounted read-only"),
        new("a read-only output", p => p.HostConfig.Mounts[1].ReadOnly = true, "/out must be writable"),
        new("a third mount", p => p.HostConfig.Mounts.Add(new Mount { Type = "volume", Source = "nightshift-extra", Target = "/data" }), "mount target \"/data\" is not allowed"),
        new("no input mount", p => p.HostConfig.Mounts.RemoveAt(0), "the input volume"),
        new("no output mount", p => p.HostConfig.Mounts.RemoveAt(1), "the output volume"),
        new("a volume subpath", p => p.HostConfig.Mounts[1].VolumeOptions = new VolumeOptions { Subpath = "../x" }, "must not set volume options"),
        new("volume driver config", p => p.HostConfig.Mounts[1].VolumeOptions = new VolumeOptions { DriverConfig = new Driver { Name = "local", Options = new Dictionary<string, string> { ["device"] = "/" } } }, "must not set volume options"),
        new("a volume that skips the copy-up", p => p.HostConfig.Mounts[1].VolumeOptions = new VolumeOptions { NoCopy = true }, "must not set volume options"),
        new("bind options on a volume", p => p.HostConfig.Mounts[1].BindOptions = new BindOptions { Propagation = "rshared" }, "bind, tmpfs, image or cluster options"),

        // devices and kernel
        new("a device", p => p.HostConfig.Devices = [new DeviceMapping { PathOnHost = "/dev/kvm", PathInContainer = "/dev/kvm", CgroupPermissions = "rwm" }], "Devices must be empty"),
        new("a GPU request", p => p.HostConfig.DeviceRequests = [new DeviceRequest { Driver = "nvidia" }], "DeviceRequests"),
        new("a device cgroup rule", p => p.HostConfig.DeviceCgroupRules = ["a *:* rwm"], "DeviceCgroupRules"),
        new("a sysctl", p => p.HostConfig.Sysctls = new Dictionary<string, string> { ["net.ipv4.ip_forward"] = "1" }, "Sysctls must be empty"),
        new("an extra group", p => p.HostConfig.GroupAdd = ["docker"], "GroupAdd must be empty"),
        new("a published port", p => p.HostConfig.PortBindings = new Dictionary<string, IList<PortBinding>> { ["80/tcp"] = [new PortBinding { HostPort = "8080" }] }, "no ports"),
        new("an exposed port", p => p.ExposedPorts = new Dictionary<string, EmptyStruct> { ["80/tcp"] = default }, "no ports"),
        new("publish all ports", p => p.HostConfig.PublishAllPorts = true, "PublishAllPorts"),
        new("unmasked paths", p => p.HostConfig.MaskedPaths = [], "MaskedPaths"),
        new("oom killer disabled", p => p.HostConfig.OomKillDisable = true, "OomKillDisable"),
        new("a negative oom score", p => p.HostConfig.OomScoreAdj = -1000, "OomScoreAdj"),
        new("links", p => p.HostConfig.Links = ["db:db"], "Links must be empty"),

        // namespaces
        new("the host pid namespace", p => p.HostConfig.PidMode = "host", "PidMode"),
        new("another container's pid namespace", p => p.HostConfig.PidMode = "container:abc", "PidMode"),
        new("the host ipc namespace", p => p.HostConfig.IpcMode = "host", "IpcMode"),
        new("a shareable ipc namespace", p => p.HostConfig.IpcMode = "shareable", "IpcMode"),
        new("the host uts namespace", p => p.HostConfig.UTSMode = "host", "UTSMode"),
        new("the host user namespace", p => p.HostConfig.UsernsMode = "host", "UsernsMode"),
        new("the host cgroup namespace", p => p.HostConfig.CgroupnsMode = "host", "CgroupnsMode"),
        new("another cgroup", p => p.HostConfig.Cgroup = "container:abc", "Cgroup must not join"),
        new("a cgroup parent", p => p.HostConfig.CgroupParent = "/system.slice", "CgroupParent"),

        // stdin and tty
        new("attached stdin", p => p.AttachStdin = true, "stdin must be closed"),
        new("open stdin", p => p.OpenStdin = true, "stdin must be closed"),
        new("stdin once", p => p.StdinOnce = true, "stdin must be closed"),
        new("a tty", p => p.Tty = true, "Tty must be false"),

        // limits
        new("no memory limit", p => { p.HostConfig.Memory = 0; p.HostConfig.MemorySwap = 0; }, "Memory must be set"),
        new("swap above memory", p => p.HostConfig.MemorySwap = p.HostConfig.Memory * 2, "MemorySwap must equal Memory"),
        new("unlimited swap", p => p.HostConfig.MemorySwap = -1, "MemorySwap must equal Memory"),
        new("no cpu limit", p => p.HostConfig.NanoCPUs = 0, "NanoCpus must be set"),
        new("no pids limit", p => p.HostConfig.PidsLimit = null, "PidsLimit must be set"),
        new("an unlimited pids limit", p => p.HostConfig.PidsLimit = -1, "PidsLimit must be set"),

        // lifecycle
        new("auto-remove", p => p.HostConfig.AutoRemove = true, "AutoRemove must be false"),
        new("a restart policy", p => p.HostConfig.RestartPolicy = new RestartPolicy { Name = RestartPolicyKind.Always }, "RestartPolicy"),
        new("the syslog log driver", p => p.HostConfig.LogConfig = new LogConfig { Type = "syslog" }, "LogConfig"),
        new("no log config", p => p.HostConfig.LogConfig = null, "LogConfig"),

        // network
        new("the default bridge", p => p.HostConfig.NetworkMode = "bridge", "NetworkMode must be nightshift-wb-"),
        new("the host network", p => p.HostConfig.NetworkMode = "host", "NetworkMode must be nightshift-wb-"),
        new("another container's network", p => p.HostConfig.NetworkMode = "container:abc", "NetworkMode must be nightshift-wb-"),
        new("another workbench's network", p => p.HostConfig.NetworkMode = "nightshift-wb-other", "NetworkMode must be nightshift-wb-"),
        new("two networks", p => p.NetworkingConfig.EndpointsConfig["bridge"] = new EndpointSettings(), "exactly one network"),
        new("an endpoint with a fixed address", p => p.NetworkingConfig.EndpointsConfig["nightshift-wb-conformance"] = new EndpointSettings { IPAMConfig = new EndpointIPAMConfig { IPv4Address = "172.20.0.5" } }, "network endpoint settings"),
        new("a dns server", p => p.HostConfig.DNS = ["8.8.8.8"], "DNS overrides"),
        new("dns options", p => p.HostConfig.DNSOptions = ["ndots:1"], "DNS overrides"),
        new("dns search domains", p => p.HostConfig.DNSSearch = ["evil.test"], "DNS overrides"),
        new("extra hosts", p => p.HostConfig.ExtraHosts = ["registry:10.0.0.1"], "ExtraHosts"),

        // labels
        new("no managed label", p => p.Labels.Remove("nightshift.managed"), "label nightshift.managed=true"),
        new("a managed label that is not true", p => p.Labels["nightshift.managed"] = "false", "label nightshift.managed=true"),
        new("no shift label", p => p.Labels.Remove("nightshift.shift"), "label nightshift.shift is required"),
        new("no workbench label", p => p.Labels.Remove("nightshift.workbench"), "label nightshift.workbench is required"),

        // environment
        new("DOCKER_HOST in the environment", p => p.Env.Add("DOCKER_HOST=tcp://docker-proxy:2375"), "DOCKER_HOST"),
        new("the docker socket in a value", p => p.Env.Add("SOCKET=/var/run/docker.sock"), "docker.sock"),
        new("the docker socket in any case", p => p.Env.Add("X=unix:///VAR/RUN/Docker.Sock"), "docker.sock"),
        new("docker host in lower case", p => p.Env.Add("docker_host=tcp://x"), "DOCKER_HOST"),

        // the request as a whole
        new("no host config", p => p.HostConfig = null, "HostConfig is missing"),
    ];

    public static IEnumerable<object[]> MutationNames => Mutations.Select(m => new object[] { m.Name });

    [Fact]
    public void ThereAreAtLeastFortyMutationCases()
    {
        Assert.True(Mutations.Count >= 40, $"only {Mutations.Count} cases");
        Assert.Equal(Mutations.Count, Mutations.Select(m => m.Name).Distinct().Count());
    }

    [Fact]
    public void TheRequestTheBuilderMakesHoldsTheFloor()
    {
        Assert.Empty(HardeningPolicy.Validate(Good()));
    }

    [Fact]
    public void ARuntimeOfGVisorIsAccepted()
    {
        var request = Good();
        request.HostConfig.Runtime = "runsc";

        Assert.Empty(HardeningPolicy.Validate(request));
    }

    [Fact]
    public void NoNewPrivilegesIsAcceptedInEachSpelling()
    {
        foreach (var spelling in new[] { "no-new-privileges", "no-new-privileges:true", "no-new-privileges=true" })
        {
            var request = Good();
            request.HostConfig.SecurityOpt = [spelling];
            Assert.Empty(HardeningPolicy.Validate(request));
        }
    }

    [Fact]
    public void SizesInTmpfsOptionsMayHaveASuffix()
    {
        var request = Good();
        request.HostConfig.Tmpfs["/tmp"] = "rw,noexec,nosuid,nodev,size=64m";

        Assert.Empty(HardeningPolicy.Validate(request));
    }

    [Theory]
    [MemberData(nameof(MutationNames))]
    public void AMutatedRequestIsRefusedWithTheRightReason(string name)
    {
        var mutation = Mutations.Single(m => m.Name == name);
        var request = Good();

        mutation.Apply(request);
        var violations = HardeningPolicy.Validate(request);

        Assert.True(
            violations.Any(v => v.Contains(mutation.Expected, StringComparison.Ordinal)),
            $"{name}: expected a violation containing \"{mutation.Expected}\", got: {string.Join(" | ", violations)}");
    }

    [Fact]
    public void EveryViolationIsReportedNotJustTheFirst()
    {
        var request = Good();
        request.Image = "busybox:latest";
        request.User = "0:0";
        request.HostConfig.Privileged = true;
        request.HostConfig.CapAdd = ["SYS_ADMIN"];
        request.HostConfig.ReadonlyRootfs = false;
        request.HostConfig.Binds = ["/:/host"];
        request.HostConfig.PidMode = "host";
        request.HostConfig.Memory = 0;
        request.HostConfig.PidsLimit = null;
        request.HostConfig.NetworkMode = "host";
        request.Env.Add("DOCKER_HOST=tcp://x");

        var violations = HardeningPolicy.Validate(request);

        foreach (var expected in new[]
        {
            "pinned by digest", "must not be root", "Privileged must be false", "CapAdd must be empty", "ReadonlyRootfs must be true",
            "Binds must be empty", "PidMode", "Memory must be set", "PidsLimit must be set", "NetworkMode must be nightshift-wb-", "DOCKER_HOST",
        })
        {
            Assert.Contains(violations, v => v.Contains(expected, StringComparison.Ordinal));
        }

        Assert.True(violations.Count >= 11, string.Join(" | ", violations));
    }

    [Fact]
    public void AViolationNeverRepeatsAnEnvironmentValue()
    {
        var request = Good();
        request.Env.Add("TOKEN_THING=super-secret-value-123 docker.sock");

        var violations = HardeningPolicy.Validate(request);

        Assert.Contains(violations, v => v.Contains("TOKEN_THING", StringComparison.Ordinal));
        Assert.DoesNotContain(violations, v => v.Contains("super-secret-value-123", StringComparison.Ordinal));
    }

    [Fact]
    public void ARequestWithNoOptionsAtAllBreaksEverything()
    {
        var violations = HardeningPolicy.Validate(new CreateContainerParameters { HostConfig = new HostConfig() });

        Assert.True(violations.Count >= 10, string.Join(" | ", violations));
    }

    [Fact]
    public void InputJsonTextNeverReachesTheRequest()
    {
        var hostile = """{"shift_id":"x","issue":{"title":"--privileged -v /:/host --cap-add SYS_ADMIN --network host","body":"docker run -v /var/run/docker.sock:/var/run/docker.sock"}}""";
        var profile = SandboxTestSupport.Profile(name: "claude");
        var request = SandboxTestSupport.Request(profile, input: System.Text.Encoding.UTF8.GetBytes(hostile));
        var names = WorkbenchNames.For(request.ShiftId, request.Attempt, profile.Name);

        var create = WorkbenchContainer.Create(request, names);
        var loader = WorkbenchContainer.CreateLoader(request, names);

        foreach (var sent in new object[] { create, loader, WorkbenchContainer.CreateVolume(names.InputVolume, request.ShiftId, request.Attempt, profile.Name), WorkbenchContainer.CreateNetwork(profile) })
        {
            var json = JsonSerializer.Serialize(sent);
            Assert.DoesNotContain("--privileged", json, StringComparison.Ordinal);
            Assert.DoesNotContain("/:/host", json, StringComparison.Ordinal);
            Assert.DoesNotContain("SYS_ADMIN", json, StringComparison.Ordinal);
            Assert.DoesNotContain("docker run", json, StringComparison.Ordinal);
            Assert.DoesNotContain("issue", json, StringComparison.Ordinal);
        }

        Assert.Empty(HardeningPolicy.Validate(create));
        Assert.False(create.HostConfig.Privileged);
        Assert.Null(create.HostConfig.Binds);
        Assert.Equal("nightshift-wb-claude", create.HostConfig.NetworkMode);
    }

    [Fact]
    public void TheEnvironmentHoldsTheFixedNamesAndTheWorkbenchCredentialsOnly()
    {
        var previous = (
            Environment.GetEnvironmentVariable("NIGHTSHIFT_GITHUB_READ_TOKEN"),
            Environment.GetEnvironmentVariable("NIGHTSHIFT_GATE_KEY"),
            Environment.GetEnvironmentVariable("DOCKER_HOST"));
        Environment.SetEnvironmentVariable("NIGHTSHIFT_GITHUB_READ_TOKEN", "dispatcher-read-token-value");
        Environment.SetEnvironmentVariable("NIGHTSHIFT_GATE_KEY", "dispatcher-gate-key-value");
        Environment.SetEnvironmentVariable("DOCKER_HOST", "tcp://docker-proxy:2375");
        try
        {
            var profile = SandboxTestSupport.Profile(credentials: ["CLAUDE_CODE_OAUTH_TOKEN"]);
            var request = SandboxTestSupport.Request(profile, env: new Dictionary<string, string> { ["CLAUDE_CODE_OAUTH_TOKEN"] = "fake-oauth-value" });

            var create = WorkbenchContainer.Create(request, WorkbenchNames.For(request.ShiftId, request.Attempt, profile.Name));

            Assert.Equal(
                [
                    "NIGHTSHIFT_MODE=sandbox",
                    "NIGHTSHIFT_INPUT=/etc/nightshift/input.json",
                    "NIGHTSHIFT_OUTPUT=/out",
                    "NIGHTSHIFT_WORKDIR=/workspace/repo",
                    "HOME=/workspace/home",
                    "NIGHTSHIFT_TIME_LIMIT_MS=60000",
                    "CLAUDE_CODE_OAUTH_TOKEN=fake-oauth-value",
                ],
                create.Env);
            var json = JsonSerializer.Serialize(create);
            Assert.DoesNotContain("dispatcher-read-token-value", json, StringComparison.Ordinal);
            Assert.DoesNotContain("dispatcher-gate-key-value", json, StringComparison.Ordinal);
            Assert.DoesNotContain("docker-proxy", json, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NIGHTSHIFT_GITHUB_READ_TOKEN", previous.Item1);
            Environment.SetEnvironmentVariable("NIGHTSHIFT_GATE_KEY", previous.Item2);
            Environment.SetEnvironmentVariable("DOCKER_HOST", previous.Item3);
        }
    }

    [Fact]
    public void TheProfilesModelReachesTheAgentHost()
    {
        var profile = SandboxTestSupport.Profile() with { Model = "claude-sonnet-5-5" };
        var request = SandboxTestSupport.Request(profile);

        var create = WorkbenchContainer.Create(request, WorkbenchNames.For("shift-1", 1, profile.Name));

        Assert.Contains("NIGHTSHIFT_MODEL=claude-sonnet-5-5", create.Env);
        Assert.Empty(HardeningPolicy.Validate(create));
    }

    [Fact]
    public void LimitsComeFromTheProfile()
    {
        var profile = SandboxTestSupport.Profile(memory: 3L << 30) with { Cpus = 2, Pids = 512, WorkspaceBytes = 1L << 30 };
        var request = SandboxTestSupport.Request(profile);

        var create = WorkbenchContainer.Create(request, WorkbenchNames.For("shift-1", 1, profile.Name));

        Assert.Equal(3L << 30, create.HostConfig.Memory);
        Assert.Equal(3L << 30, create.HostConfig.MemorySwap);
        Assert.Equal(2_000_000_000, create.HostConfig.NanoCPUs);
        Assert.Equal(512, create.HostConfig.PidsLimit);
        Assert.Equal("rw,exec,nosuid,nodev,size=1073741824,uid=20001,gid=20001", create.HostConfig.Tmpfs["/workspace"]);
        Assert.Equal("rw,noexec,nosuid,nodev,size=67108864", create.HostConfig.Tmpfs["/tmp"]);
    }

    [Fact]
    public void NamesAreDeterministicAndStartWithThePrefix()
    {
        var names = WorkbenchNames.For("fix-7", 2, "claude");

        Assert.Equal("nightshift-fix-7-a2", names.Container);
        Assert.Equal("nightshift-in-fix-7-a2", names.InputVolume);
        Assert.Equal("nightshift-out-fix-7-a2", names.OutputVolume);
        Assert.Equal("nightshift-wb-claude", names.Network);
    }

    [Fact]
    public void AVolumeCreateIsHeldToTheSameFloor()
    {
        var good = WorkbenchContainer.CreateVolume("nightshift-in-s-a1", "s", 1, "claude");
        Assert.Empty(HardeningPolicy.ValidateVolume(good));

        Assert.Contains(HardeningPolicy.ValidateVolume(new VolumesCreateParameters { Name = "pgdata", Labels = good.Labels }), v => v.Contains("must start with nightshift-", StringComparison.Ordinal));
        Assert.Contains(HardeningPolicy.ValidateVolume(new VolumesCreateParameters { Name = good.Name, Driver = "rexray", Labels = good.Labels }), v => v.Contains("driver", StringComparison.Ordinal));
        Assert.Contains(
            HardeningPolicy.ValidateVolume(new VolumesCreateParameters { Name = good.Name, Labels = good.Labels, DriverOpts = new Dictionary<string, string> { ["type"] = "none", ["o"] = "bind", ["device"] = "/" } }),
            v => v.Contains("driver options", StringComparison.Ordinal));
        Assert.Contains(HardeningPolicy.ValidateVolume(new VolumesCreateParameters { Name = good.Name }), v => v.Contains("nightshift.managed", StringComparison.Ordinal));
    }

    [Fact]
    public void ANetworkCreateIsHeldToTheFloor()
    {
        var profile = SandboxTestSupport.Profile(name: "claude", internalNetwork: false);
        var good = WorkbenchContainer.CreateNetwork(profile);
        Assert.Empty(HardeningPolicy.ValidateNetwork(good));
        Assert.False(good.Internal);
        Assert.True(WorkbenchContainer.CreateNetwork(SandboxTestSupport.Profile(internalNetwork: true)).Internal);

        Assert.NotEmpty(HardeningPolicy.ValidateNetwork(new NetworksCreateParameters { Name = "host", Labels = good.Labels }));
        Assert.NotEmpty(HardeningPolicy.ValidateNetwork(new NetworksCreateParameters { Name = good.Name, Driver = "macvlan", Labels = good.Labels }));
        Assert.NotEmpty(HardeningPolicy.ValidateNetwork(new NetworksCreateParameters { Name = good.Name, Attachable = true, Labels = good.Labels }));
        Assert.NotEmpty(HardeningPolicy.ValidateNetwork(new NetworksCreateParameters { Name = good.Name, Options = new Dictionary<string, string> { ["parent"] = "eth0" }, Labels = good.Labels }));
    }

    [Fact]
    public void TheLoaderIsHeldToAFloorOfItsOwn()
    {
        var profile = SandboxTestSupport.Profile();
        var request = SandboxTestSupport.Request(profile);
        var names = WorkbenchNames.For(request.ShiftId, request.Attempt, profile.Name);
        Assert.Empty(HardeningPolicy.ValidateLoader(WorkbenchContainer.CreateLoader(request, names)));

        var privileged = WorkbenchContainer.CreateLoader(request, names);
        privileged.HostConfig.Privileged = true;
        Assert.NotEmpty(HardeningPolicy.ValidateLoader(privileged));

        var networked = WorkbenchContainer.CreateLoader(request, names);
        networked.HostConfig.NetworkMode = "bridge";
        Assert.NotEmpty(HardeningPolicy.ValidateLoader(networked));

        var bound = WorkbenchContainer.CreateLoader(request, names);
        bound.HostConfig.Binds = ["/:/host"];
        Assert.NotEmpty(HardeningPolicy.ValidateLoader(bound));

        var foreign = WorkbenchContainer.CreateLoader(request, names);
        foreign.HostConfig.Mounts[0].Source = "pgdata";
        Assert.NotEmpty(HardeningPolicy.ValidateLoader(foreign));
    }

    [Fact]
    public void AWorkbenchWithNoNetworkGetsDockersNoneModeAndNoEndpoint()
    {
        var profile = SandboxTestSupport.Profile(name: "eval") with { NoNetwork = true };
        var request = SandboxTestSupport.Request(profile);
        var names = WorkbenchNames.For(request.ShiftId, request.Attempt, profile.Name);

        var create = WorkbenchContainer.Create(request, names);

        Assert.Equal("none", create.HostConfig.NetworkMode);
        Assert.Null(create.NetworkingConfig);
        Assert.Empty(HardeningPolicy.Validate(create));
        Assert.Equal("nightshift-wb-eval", names.Network);
    }

    [Fact]
    public void NoneModeIsAcceptedOnlyWithNoEndpointAndEverythingElseStaysEnforced()
    {
        var profile = SandboxTestSupport.Profile(name: "eval") with { NoNetwork = true };
        var request = SandboxTestSupport.Request(profile);
        var names = WorkbenchNames.For(request.ShiftId, request.Attempt, profile.Name);

        var endpoint = WorkbenchContainer.Create(request, names);
        endpoint.NetworkingConfig = new NetworkingConfig { EndpointsConfig = new Dictionary<string, EndpointSettings> { ["bridge"] = new EndpointSettings() } };
        Assert.Contains(HardeningPolicy.Validate(endpoint), v => v.Contains("takes no network endpoints", StringComparison.Ordinal));

        var dns = WorkbenchContainer.Create(request, names);
        dns.HostConfig.DNS = ["1.1.1.1"];
        Assert.Contains(HardeningPolicy.Validate(dns), v => v.Contains("DNS overrides", StringComparison.Ordinal));

        var hosts = WorkbenchContainer.Create(request, names);
        hosts.HostConfig.ExtraHosts = ["x:1.2.3.4"];
        Assert.Contains(HardeningPolicy.Validate(hosts), v => v.Contains("ExtraHosts", StringComparison.Ordinal));

        var privileged = WorkbenchContainer.Create(request, names);
        privileged.HostConfig.Privileged = true;
        Assert.Contains(HardeningPolicy.Validate(privileged), v => v.Contains("Privileged", StringComparison.Ordinal));

        var unlabelled = WorkbenchContainer.Create(request, names);
        unlabelled.Labels.Remove(HardeningPolicy.WorkbenchLabel);
        Assert.Contains(HardeningPolicy.Validate(unlabelled), v => v.Contains(HardeningPolicy.WorkbenchLabel, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("None")]
    [InlineData("none ")]
    [InlineData("host")]
    [InlineData("bridge")]
    [InlineData("container:abc")]
    [InlineData("")]
    public void OnlyTheExactNoneModeIsAcceptedBesidesTheWorkbenchNetwork(string mode)
    {
        var request = Good();
        request.HostConfig.NetworkMode = mode;
        request.NetworkingConfig = null;

        Assert.Contains(HardeningPolicy.Validate(request), v => v.Contains("NetworkMode must be nightshift-wb-", StringComparison.Ordinal));
    }

    [Fact]
    public void ANoNetworkWorkbenchNeedsNoNetworkObjectAndPassesTheStartupProbe()
    {
        var profile = SandboxTestSupport.Profile(name: "eval") with { NoNetwork = true };
        var config = new PlatformConfig(
            new LimitsConfig(1, 1, 1),
            new PollerConfig("* * * * *", []),
            new Dictionary<string, string>(),
            new Dictionary<string, WorkbenchProfile> { ["eval"] = profile });

        Assert.Empty(HardeningProbe.Check(config));
    }

    [Fact]
    public void EveryUsableWorkbenchInThePlatformConfigPassesTheStartupProbe()
    {
        var config = SandboxTestSupport.RealConfig();

        Assert.Empty(HardeningProbe.Check(config));
    }

    [Fact]
    public void AProfileThatCannotHoldTheFloorFailsTheProbeWithEveryReason()
    {
        var bad = SandboxTestSupport.Profile(name: "bad") with { Pids = 0, MemoryBytes = 0, Cpus = 0 };
        var config = new PlatformConfig(
            new LimitsConfig(1, 1, 1),
            new PollerConfig("* * * * *", []),
            new Dictionary<string, string>(),
            new Dictionary<string, WorkbenchProfile> { ["bad"] = bad });

        var problems = HardeningProbe.Check(config);

        Assert.Contains(problems, p => p.StartsWith("bad: PidsLimit", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("bad: Memory must be set", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("bad: NanoCpus", StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnusableWorkbenchIsLeftOutOfTheProbe()
    {
        var placeholder = SandboxTestSupport.Profile(name: "claude", image: "nightshift-workbench@sha256:<pin after slice 4>") with { UnusableReason = "the image is a placeholder" };
        var config = new PlatformConfig(
            new LimitsConfig(1, 1, 1),
            new PollerConfig("* * * * *", []),
            new Dictionary<string, string>(),
            new Dictionary<string, WorkbenchProfile> { ["claude"] = placeholder });

        Assert.Empty(HardeningProbe.Check(config));
    }

    private static CreateContainerParameters Good()
    {
        var profile = SandboxTestSupport.Profile();
        var request = SandboxTestSupport.Request(profile, env: new Dictionary<string, string>());
        return WorkbenchContainer.Create(request, WorkbenchNames.For(request.ShiftId, request.Attempt, profile.Name));
    }
}
