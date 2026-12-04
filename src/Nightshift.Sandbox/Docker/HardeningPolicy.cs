using System.Globalization;
using System.Text.RegularExpressions;
using Docker.DotNet.Models;

namespace Nightshift.Sandbox.Docker;

/// <summary>
/// The hardening floor (ADR 0003) as a check on the FINAL container create request, not on the profile that
/// produced it: whatever the builder, a profile or a later change did, a request that breaks the floor never reaches
/// the Docker API. <see cref="Validate(CreateContainerParameters)"/> returns every violation, not the first, so one
/// run shows everything that is wrong. Messages name fields and never repeat an environment value (they hold credentials).
/// </summary>
public static partial class HardeningPolicy
{
    public const string ManagedLabel = "nightshift.managed";
    public const string ShiftLabel = "nightshift.shift";
    public const string AttemptLabel = "nightshift.attempt";
    public const string WorkbenchLabel = "nightshift.workbench";
    public const string ObjectPrefix = "nightshift-";
    public const string NetworkPrefix = "nightshift-wb-";

    /// <summary>
    /// Docker's own "no network" mode: the container gets a loopback interface and nothing else. Accepted in place of the workbench's
    /// network, for a profile with <c>network: none</c> (the eval judge). It is the one value besides <c>nightshift-wb-&lt;workbench&gt;</c>:
    /// it can only take away reach, never add any, and it comes with no endpoint settings.
    /// </summary>
    public const string NoNetworkMode = "none";

    public const string InputMount = "/etc/nightshift";
    public const string OutputMount = "/out";
    public const string TmpMount = "/tmp";
    public const string WorkspaceMount = "/workspace";

    /// <summary>The numeric user the agent runs as: matches no host user, is not 0 and is not the stock <c>node</c> 1000.</summary>
    public const string DefaultUser = "20001:20001";

    /// <summary>The only runtime besides the daemon's default that is accepted (gVisor), as an extra layer.</summary>
    public const string GVisorRuntime = "runsc";

    private static readonly string[] SharedNamespaceModes = ["", "private"];

    /// <summary>Returns every way the request breaks the floor; empty means it holds.</summary>
    public static IReadOnlyList<string> Validate(CreateContainerParameters request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var problems = new List<string>();
        var host = request.HostConfig;
        if (host is null)
        {
            return ["HostConfig is missing, so no limit or restriction is set"];
        }

        CheckName(request.Name, problems);
        var user = CheckUser(request.User, problems);
        CheckImage(request.Image, problems);
        CheckPrivileges(host, problems);
        CheckRuntime(host, problems);
        CheckFilesystem(host, user, problems);
        CheckMounts(request, host, problems);
        CheckDevicesAndKernel(request, host, problems);
        CheckNamespaces(host, problems);
        CheckInteractive(request, problems);
        CheckResources(host, problems);
        CheckLifecycle(host, problems);
        CheckNetwork(request, host, problems);
        CheckLabels(request.Labels, problems);
        CheckEnvironment(request.Env, problems);
        return problems;
    }

    /// <summary>Checks a volume create: only Nightshift's own named volumes, the local driver, no options.</summary>
    public static IReadOnlyList<string> ValidateVolume(VolumesCreateParameters request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var problems = new List<string>();
        if (string.IsNullOrEmpty(request.Name) || !request.Name.StartsWith(ObjectPrefix, StringComparison.Ordinal))
        {
            problems.Add($"volume name must start with {ObjectPrefix}");
        }

        if (!string.IsNullOrEmpty(request.Driver) && request.Driver != "local")
        {
            problems.Add($"volume driver {Show(request.Driver)} is not allowed (only the local driver)");
        }

        if (request.DriverOpts is { Count: > 0 })
        {
            problems.Add("volume driver options are not allowed (they can bind a host path)");
        }

        CheckLabels(request.Labels, problems, shiftRequired: false);
        return problems;
    }

    /// <summary>Checks a network create: a Nightshift workbench network on the bridge driver, no host exposure.</summary>
    public static IReadOnlyList<string> ValidateNetwork(NetworksCreateParameters request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var problems = new List<string>();
        if (string.IsNullOrEmpty(request.Name) || !request.Name.StartsWith(NetworkPrefix, StringComparison.Ordinal))
        {
            problems.Add($"network name must start with {NetworkPrefix}");
        }

        if (!string.IsNullOrEmpty(request.Driver) && request.Driver != "bridge")
        {
            problems.Add($"network driver {Show(request.Driver)} is not allowed (only bridge)");
        }

        if (request.Attachable || request.Ingress || request.ConfigOnly)
        {
            problems.Add("a workbench network must not be attachable, ingress or config-only");
        }

        if (request.Options is { Count: > 0 })
        {
            problems.Add("network options are not allowed");
        }

        CheckLabels(request.Labels, problems, shiftRequired: false);
        return problems;
    }

    /// <summary>
    /// A container that is created to receive the input files and is never started: it mounts the same two volumes
    /// writable (a read-only mount refuses an archive upload) with no network and no command.
    /// </summary>
    public static IReadOnlyList<string> ValidateLoader(CreateContainerParameters request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var problems = new List<string>();
        var host = request.HostConfig;
        if (host is null)
        {
            return ["HostConfig is missing"];
        }

        CheckName(request.Name, problems);
        CheckImage(request.Image, problems);
        CheckPrivileges(host, problems);
        CheckRuntime(host, problems);
        if (host.Binds is { Count: > 0 } || host.VolumesFrom is { Count: > 0 } || request.Volumes is { Count: > 0 })
        {
            problems.Add("a loader must not use binds, volumes-from or anonymous volumes");
        }

        var mounts = host.Mounts ?? [];
        if (mounts.Count != 2 || mounts.Any(m => m.Type != "volume" || m.Source is null || !m.Source.StartsWith(ObjectPrefix, StringComparison.Ordinal)))
        {
            problems.Add($"a loader mounts exactly two {ObjectPrefix} volumes");
        }
        else if (!mounts.Select(m => m.Target).Order(StringComparer.Ordinal).SequenceEqual([InputMount, OutputMount]))
        {
            problems.Add($"a loader mounts its volumes at {InputMount} and {OutputMount} only");
        }

        if (request.NetworkDisabled != true || host.NetworkMode != "none")
        {
            problems.Add("a loader has no network (NetworkMode none, NetworkDisabled true)");
        }

        if (host.PortBindings is { Count: > 0 } || request.ExposedPorts is { Count: > 0 } || host.PublishAllPorts)
        {
            problems.Add("a loader publishes no ports");
        }

        CheckLabels(request.Labels, problems);
        return problems;
    }

    /// <summary>Sizes in tmpfs options: bytes, or a number with a k, m or g suffix.</summary>
    internal static bool TryParseSize(string text, out long bytes)
    {
        bytes = 0;
        var match = SizeText().Match(text);
        if (!match.Success)
        {
            return false;
        }

        var number = long.Parse(match.Groups["n"].Value, CultureInfo.InvariantCulture);
        var factor = match.Groups["u"].Value.ToLowerInvariant() switch
        {
            "k" => 1024L,
            "m" => 1024L * 1024,
            "g" => 1024L * 1024 * 1024,
            _ => 1L,
        };
        try
        {
            bytes = checked(number * factor);
        }
        catch (OverflowException)
        {
            return false;
        }

        return bytes > 0;
    }

    private static void CheckName(string? name, List<string> problems)
    {
        if (string.IsNullOrEmpty(name) || !name.StartsWith(ObjectPrefix, StringComparison.Ordinal))
        {
            problems.Add($"container name must start with {ObjectPrefix} (the reaper and the labels rely on it)");
        }
    }

    private static (int Uid, int Gid)? CheckUser(string? user, List<string> problems)
    {
        var match = user is null ? Match.Empty : NumericUser().Match(user);
        if (!match.Success)
        {
            problems.Add($"User must be a numeric non-root uid:gid such as {DefaultUser}, not {Show(user)}");
            return null;
        }

        var uid = int.Parse(match.Groups["u"].Value, CultureInfo.InvariantCulture);
        var gid = int.Parse(match.Groups["g"].Value, CultureInfo.InvariantCulture);
        if (uid == 0 || gid == 0)
        {
            problems.Add("User must not be root (uid or gid 0)");
        }

        return (uid, gid);
    }

    private static void CheckImage(string? image, List<string> problems)
    {
        if (string.IsNullOrEmpty(image) || !ImageDigest().IsMatch(image))
        {
            problems.Add($"Image must be pinned by digest (name@sha256:<64 hex>), not {Show(image)}");
        }
    }

    private static void CheckPrivileges(HostConfig host, List<string> problems)
    {
        if (host.Privileged)
        {
            problems.Add("Privileged must be false");
        }

        if (host.CapAdd is { Count: > 0 })
        {
            problems.Add($"CapAdd must be empty, not {string.Join(",", host.CapAdd)}");
        }

        if (host.CapDrop is null || host.CapDrop.Count != 1 || !string.Equals(host.CapDrop[0], "ALL", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("CapDrop must be exactly ALL");
        }

        var security = host.SecurityOpt ?? [];
        if (!security.Any(IsNoNewPrivileges))
        {
            problems.Add("SecurityOpt must contain no-new-privileges");
        }

        foreach (var option in security.Where(o => !IsNoNewPrivileges(o)))
        {
            problems.Add($"SecurityOpt {Show(option)} is not allowed (only no-new-privileges)");
        }
    }

    private static void CheckRuntime(HostConfig host, List<string> problems)
    {
        if (!string.IsNullOrEmpty(host.Runtime) && host.Runtime != GVisorRuntime)
        {
            problems.Add($"Runtime {Show(host.Runtime)} is not allowed (the default or {GVisorRuntime})");
        }

        if (!string.IsNullOrEmpty(host.Isolation) && host.Isolation != "default")
        {
            problems.Add($"Isolation {Show(host.Isolation)} is not allowed");
        }
    }

    private static void CheckFilesystem(HostConfig host, (int Uid, int Gid)? user, List<string> problems)
    {
        if (!host.ReadonlyRootfs)
        {
            problems.Add("ReadonlyRootfs must be true");
        }

        var tmpfs = host.Tmpfs ?? new Dictionary<string, string>();
        foreach (var extra in tmpfs.Keys.Where(k => k is not (TmpMount or WorkspaceMount)))
        {
            problems.Add($"tmpfs {Show(extra)} is not allowed (only {TmpMount} and {WorkspaceMount})");
        }

        if (!tmpfs.TryGetValue(TmpMount, out var tmp))
        {
            problems.Add($"tmpfs {TmpMount} is missing");
        }
        else
        {
            CheckTmpfs(TmpMount, tmp, executable: false, user, problems);
        }

        if (!tmpfs.TryGetValue(WorkspaceMount, out var workspace))
        {
            problems.Add($"tmpfs {WorkspaceMount} is missing");
        }
        else
        {
            CheckTmpfs(WorkspaceMount, workspace, executable: true, user, problems);
        }
    }

    // /workspace is exec because git skips a hook it cannot execute (docs/research/workbench-spike.md); /tmp stays noexec.
    private static void CheckTmpfs(string path, string options, bool executable, (int Uid, int Gid)? user, List<string> problems)
    {
        var tokens = options.Split(',', StringSplitOptions.TrimEntries);
        var flags = tokens.Where(t => !t.Contains('=', StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var values = tokens.Where(t => t.Contains('=', StringComparison.Ordinal))
            .Select(t => t.Split('=', 2))
            .GroupBy(p => p[0], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(p => p[1]).ToList(), StringComparer.Ordinal);

        if (executable)
        {
            if (!flags.Contains("exec"))
            {
                problems.Add($"tmpfs {path} must be mounted exec (git skips hooks it cannot execute)");
            }

            if (flags.Contains("noexec"))
            {
                problems.Add($"tmpfs {path} must not be noexec (git would silently skip the repo's hooks)");
            }
        }
        else
        {
            if (!flags.Contains("noexec"))
            {
                problems.Add($"tmpfs {path} must be noexec");
            }

            if (flags.Contains("exec"))
            {
                problems.Add($"tmpfs {path} must not be exec");
            }
        }

        foreach (var required in new[] { "nosuid", "nodev" })
        {
            if (!flags.Contains(required))
            {
                problems.Add($"tmpfs {path} must be {required}");
            }
        }

        foreach (var flag in flags.Where(f => f is not ("rw" or "exec" or "noexec" or "nosuid" or "nodev")))
        {
            problems.Add($"tmpfs {path} option {Show(flag)} is not allowed");
        }

        if (!values.TryGetValue("size", out var sizes) || sizes.Count != 1 || !TryParseSize(sizes[0], out _))
        {
            problems.Add($"tmpfs {path} must set a size= limit");
        }

        foreach (var key in values.Keys.Where(k => k is not ("size" or "uid" or "gid" or "mode")))
        {
            problems.Add($"tmpfs {path} option {Show(key)} is not allowed");
        }

        if (executable)
        {
            // The user's own uid and gid own the workspace, so the agent host can write into it as that user.
            foreach (var (key, expected) in new[] { ("uid", user?.Uid), ("gid", user?.Gid) })
            {
                var ok = values.TryGetValue(key, out var found)
                    && found.Count == 1
                    && expected is not null
                    && found[0] == expected.Value.ToString(CultureInfo.InvariantCulture);
                if (!ok)
                {
                    problems.Add($"tmpfs {path} must set {key}= to the container user's id");
                }
            }
        }
        else if (values.ContainsKey("uid") || values.ContainsKey("gid"))
        {
            problems.Add($"tmpfs {path} must not set uid or gid");
        }
    }

    private static void CheckMounts(CreateContainerParameters request, HostConfig host, List<string> problems)
    {
        if (host.Binds is { Count: > 0 })
        {
            problems.Add("Binds must be empty (no host paths)");
        }

        if (host.VolumesFrom is { Count: > 0 })
        {
            problems.Add("VolumesFrom must be empty");
        }

        if (!string.IsNullOrEmpty(host.VolumeDriver))
        {
            problems.Add("VolumeDriver must not be set");
        }

        if (request.Volumes is { Count: > 0 })
        {
            problems.Add("anonymous Volumes must be empty");
        }

        if (host.StorageOpt is { Count: > 0 })
        {
            problems.Add("StorageOpt must be empty");
        }

        var mounts = host.Mounts ?? [];
        var input = false;
        var output = false;
        foreach (var mount in mounts)
        {
            if (mount.Type != "volume")
            {
                problems.Add($"mount {Show(mount.Target)} has type {Show(mount.Type)}; only named volumes are allowed");
                continue;
            }

            if (mount.Source is null || !mount.Source.StartsWith(ObjectPrefix, StringComparison.Ordinal))
            {
                problems.Add($"mount {Show(mount.Target)} must use a Nightshift-managed named volume ({ObjectPrefix}...), not {Show(mount.Source)}");
            }

            if (mount.BindOptions is not null || mount.TmpfsOptions is not null || mount.ImageOptions is not null || mount.ClusterOptions is not null)
            {
                problems.Add($"mount {Show(mount.Target)} must not carry bind, tmpfs, image or cluster options");
            }

            var options = mount.VolumeOptions;
            if (options is not null
                && (!string.IsNullOrEmpty(options.Subpath) || options.DriverConfig is not null || options.NoCopy == true || options.Labels is { Count: > 0 }))
            {
                problems.Add($"mount {Show(mount.Target)} must not set volume options (subpath, driver config, nocopy or labels)");
            }

            switch (mount.Target)
            {
                case InputMount:
                    input = true;
                    if (mount.ReadOnly != true)
                    {
                        problems.Add($"{InputMount} must be mounted read-only for the step");
                    }

                    break;
                case OutputMount:
                    output = true;
                    if (mount.ReadOnly == true)
                    {
                        problems.Add($"{OutputMount} must be writable (it is where the output goes)");
                    }

                    break;
                default:
                    problems.Add($"mount target {Show(mount.Target)} is not allowed (only {InputMount} and {OutputMount})");
                    break;
            }
        }

        if (!input)
        {
            problems.Add($"the input volume at {InputMount} is missing");
        }

        if (!output)
        {
            problems.Add($"the output volume at {OutputMount} is missing");
        }

        if (mounts.Count(m => m.Target == InputMount) > 1 || mounts.Count(m => m.Target == OutputMount) > 1)
        {
            problems.Add("a volume target is mounted more than once");
        }
    }

    private static void CheckDevicesAndKernel(CreateContainerParameters request, HostConfig host, List<string> problems)
    {
        if (host.Devices is { Count: > 0 })
        {
            problems.Add("Devices must be empty");
        }

        if (host.DeviceRequests is { Count: > 0 })
        {
            problems.Add("DeviceRequests must be empty (no GPUs)");
        }

        if (host.DeviceCgroupRules is { Count: > 0 })
        {
            problems.Add("DeviceCgroupRules must be empty");
        }

        if (host.Sysctls is { Count: > 0 })
        {
            problems.Add("Sysctls must be empty");
        }

        if (host.GroupAdd is { Count: > 0 })
        {
            problems.Add("GroupAdd must be empty (no extra groups)");
        }

        if (host.PortBindings is { Count: > 0 } || request.ExposedPorts is { Count: > 0 })
        {
            problems.Add("no ports may be published or exposed");
        }

        if (host.PublishAllPorts)
        {
            problems.Add("PublishAllPorts must be false");
        }

        if (host.MaskedPaths is not null || host.ReadonlyPaths is not null)
        {
            problems.Add("MaskedPaths and ReadonlyPaths must be left to the daemon's defaults");
        }

        if (host.OomKillDisable == true)
        {
            problems.Add("OomKillDisable must not be true");
        }

        if (host.OomScoreAdj < 0)
        {
            problems.Add("OomScoreAdj must not be negative");
        }

        if (host.Annotations is { Count: > 0 })
        {
            problems.Add("Annotations must be empty");
        }

        if (host.Links is { Count: > 0 })
        {
            problems.Add("Links must be empty");
        }
    }

    private static void CheckNamespaces(HostConfig host, List<string> problems)
    {
        CheckMode("PidMode", host.PidMode, [""], problems);
        CheckMode("IpcMode", host.IpcMode, SharedNamespaceModes.Concat(["none"]).ToArray(), problems);
        CheckMode("UTSMode", host.UTSMode, [""], problems);
        CheckMode("UsernsMode", host.UsernsMode, [""], problems);
        CheckMode("CgroupnsMode", host.CgroupnsMode, SharedNamespaceModes, problems);
        if (!string.IsNullOrEmpty(host.Cgroup))
        {
            problems.Add("Cgroup must not join another container's cgroup");
        }

        if (!string.IsNullOrEmpty(host.CgroupParent))
        {
            problems.Add("CgroupParent must not be set");
        }
    }

    private static void CheckMode(string field, string? value, string[] allowed, List<string> problems)
    {
        if (!allowed.Contains(value ?? string.Empty, StringComparer.Ordinal))
        {
            problems.Add($"{field} {Show(value)} is not allowed (no host or shared namespaces)");
        }
    }

    private static void CheckInteractive(CreateContainerParameters request, List<string> problems)
    {
        if (request.AttachStdin || request.OpenStdin || request.StdinOnce)
        {
            problems.Add("stdin must be closed (AttachStdin, OpenStdin and StdinOnce must be false)");
        }

        if (request.Tty)
        {
            problems.Add("Tty must be false");
        }
    }

    private static void CheckResources(HostConfig host, List<string> problems)
    {
        if (host.Memory <= 0)
        {
            problems.Add("Memory must be set");
        }

        if (host.MemorySwap != host.Memory || host.MemorySwap <= 0)
        {
            problems.Add("MemorySwap must equal Memory (no swap)");
        }

        if (host.NanoCPUs <= 0)
        {
            problems.Add("NanoCpus must be set");
        }

        if (host.PidsLimit is null or <= 0)
        {
            problems.Add("PidsLimit must be set to a positive number");
        }
    }

    private static void CheckLifecycle(HostConfig host, List<string> problems)
    {
        if (host.AutoRemove)
        {
            problems.Add("AutoRemove must be false (the output is read after the container stops)");
        }

        var restart = host.RestartPolicy?.Name.ToString();
        if (!string.IsNullOrEmpty(restart) && !string.Equals(restart, "no", StringComparison.OrdinalIgnoreCase) && !string.Equals(restart, "Undefined", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"RestartPolicy {Show(restart)} is not allowed");
        }

        var driver = host.LogConfig?.Type;
        if (driver is not ("json-file" or "local"))
        {
            problems.Add($"LogConfig type must be json-file or local, not {Show(driver)}");
        }
    }

    private static void CheckNetwork(CreateContainerParameters request, HostConfig host, List<string> problems)
    {
        var workbench = request.Labels is not null && request.Labels.TryGetValue(WorkbenchLabel, out var w) ? w : null;
        var expected = workbench is null ? null : NetworkPrefix + workbench;
        var none = host.NetworkMode == NoNetworkMode;
        if (!none && (expected is null || host.NetworkMode != expected))
        {
            problems.Add($"NetworkMode must be {NetworkPrefix}<workbench> (the label {WorkbenchLabel} names it) or {NoNetworkMode}, not {Show(host.NetworkMode)}");
        }

        var endpoints = request.NetworkingConfig?.EndpointsConfig;
        if (none)
        {
            if (endpoints is { Count: > 0 })
            {
                problems.Add($"NetworkMode {NoNetworkMode} takes no network endpoints");
            }
        }
        else if (endpoints is { Count: > 0 } && (endpoints.Count != 1 || !endpoints.ContainsKey(host.NetworkMode ?? string.Empty)))
        {
            problems.Add("exactly one network is allowed");
        }

        if (endpoints is not null)
        {
            foreach (var endpoint in endpoints.Values.Where(e => e is not null))
            {
                if (endpoint.Links is { Count: > 0 } || endpoint.IPAMConfig is not null || endpoint.DriverOpts is { Count: > 0 })
                {
                    problems.Add("network endpoint settings (links, fixed addresses, driver options) are not allowed");
                }
            }
        }

        if (host.DNS is { Count: > 0 } || host.DNSOptions is { Count: > 0 } || host.DNSSearch is { Count: > 0 })
        {
            problems.Add("DNS overrides are not allowed");
        }

        if (host.ExtraHosts is { Count: > 0 })
        {
            problems.Add("ExtraHosts must be empty");
        }
    }

    private static void CheckLabels(IDictionary<string, string>? labels, List<string> problems, bool shiftRequired = true)
    {
        if (labels is null || !labels.TryGetValue(ManagedLabel, out var managed) || managed != "true")
        {
            problems.Add($"label {ManagedLabel}=true is required");
        }

        if (!shiftRequired)
        {
            return;
        }

        foreach (var name in new[] { ShiftLabel, WorkbenchLabel })
        {
            if (labels is null || !labels.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value))
            {
                problems.Add($"label {name} is required");
            }
        }
    }

    private static void CheckEnvironment(IList<string>? env, List<string> problems)
    {
        foreach (var entry in env ?? [])
        {
            var name = entry.Split('=', 2)[0];
            if (entry.Contains("docker.sock", StringComparison.OrdinalIgnoreCase) || entry.Contains("DOCKER_HOST", StringComparison.OrdinalIgnoreCase))
            {
                // Only the variable's name is shown: the value may be a credential.
                problems.Add($"environment variable {Show(name)} mentions docker.sock or DOCKER_HOST");
            }
        }
    }

    private static bool IsNoNewPrivileges(string option) =>
        option is "no-new-privileges" or "no-new-privileges:true" or "no-new-privileges=true";

    private static string Show(string? value) =>
        value is null ? "(not set)" : value.Length == 0 ? "(empty)" : $"\"{(value.Length > 80 ? value[..80] + "..." : value)}\"";

    [GeneratedRegex("^(?<u>[0-9]{1,10}):(?<g>[0-9]{1,10})\\z")]
    private static partial Regex NumericUser();

    [GeneratedRegex("^[^@\\s]+@sha256:[0-9a-f]{64}\\z")]
    private static partial Regex ImageDigest();

    [GeneratedRegex("^(?<n>[0-9]{1,15})(?<u>[kKmMgG]?)\\z")]
    private static partial Regex SizeText();
}
