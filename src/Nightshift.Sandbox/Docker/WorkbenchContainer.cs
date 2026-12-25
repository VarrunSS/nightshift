using System.Globalization;
using Docker.DotNet.Models;
using Nightshift.Core.Config;

namespace Nightshift.Sandbox.Docker;

/// <summary>The names a shift's Docker objects get. All start with <c>nightshift-</c>, which the policy and the reaper rely on.</summary>
public sealed record WorkbenchNames(string Container, string InputVolume, string OutputVolume, string Network, string Loader)
{
    public static WorkbenchNames For(string shiftId, int attempt, string workbench)
    {
        var suffix = $"{shiftId}-a{attempt.ToString(CultureInfo.InvariantCulture)}";
        return new WorkbenchNames(
            $"nightshift-{suffix}",
            $"nightshift-in-{suffix}",
            $"nightshift-out-{suffix}",
            HardeningPolicy.NetworkPrefix + workbench,
            $"nightshift-load-{suffix}");
    }
}

/// <summary>
/// Builds the create requests for one shift from a profile. Nothing here decides what is allowed: every request it makes
/// goes through <see cref="HardeningPolicy"/> before it is sent, so a mistake here is refused, not run.
/// </summary>
public static class WorkbenchContainer
{
    /// <summary>The size of <c>/tmp</c>: scratch for git and the CLI, never for programs (it is noexec).</summary>
    public const long TmpBytes = 64L * 1024 * 1024;

    /// <summary>Where the agent host finds its inputs and puts its outputs inside the workbench.</summary>
    public const string InputFile = HardeningPolicy.InputMount + "/input.json";

    public const string RepoDirectoryName = "repo.git";

    public static string RepoPath => HardeningPolicy.InputMount + "/" + RepoDirectoryName;

    /// <summary>
    /// The environment the agent host reads, plus the credentials of this workbench and nothing else. The agent host gets the
    /// time limit so it can stop and write its output before the container is killed, and the profile's model if it names one.
    /// </summary>
    public static IReadOnlyList<string> Environment(IReadOnlyDictionary<string, string> credentials, TimeSpan timeout, string? model = null)
    {
        var env = new List<string>
        {
            "NIGHTSHIFT_MODE=sandbox",
            "NIGHTSHIFT_INPUT=" + InputFile,
            "NIGHTSHIFT_OUTPUT=" + HardeningPolicy.OutputMount,
            "NIGHTSHIFT_WORKDIR=" + HardeningPolicy.WorkspaceMount + "/repo",
            "HOME=" + HardeningPolicy.WorkspaceMount + "/home",
            "NIGHTSHIFT_TIME_LIMIT_MS=" + ((long)timeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
        };
        if (model is not null)
        {
            env.Add("NIGHTSHIFT_MODEL=" + model);
        }

        env.AddRange(credentials.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"));
        return env;
    }

    public static IDictionary<string, string> Labels(string shiftId, int attempt, string workbench) => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [HardeningPolicy.ManagedLabel] = "true",
        [HardeningPolicy.ShiftLabel] = shiftId,
        [HardeningPolicy.AttemptLabel] = attempt.ToString(CultureInfo.InvariantCulture),
        [HardeningPolicy.WorkbenchLabel] = workbench,
    };

    /// <summary>The final create request for a shift's workbench.</summary>
    public static CreateContainerParameters Create(SandboxRequest request, WorkbenchNames names, string user = HardeningPolicy.DefaultUser)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(names);
        var profile = request.Workbench;
        var split = user.Split(':');
        var memory = profile.MemoryBytes;
        return new CreateContainerParameters
        {
            Name = names.Container,
            Image = profile.Image,
            User = user,
            Env = [.. Environment(request.Env, request.Timeout, profile.Model)],
            Cmd = profile.Command is { Count: > 0 } ? [.. profile.Command] : null,
            Labels = Labels(request.ShiftId, request.Attempt, profile.Name),
            AttachStdin = false,
            OpenStdin = false,
            Tty = false,
            HostConfig = new HostConfig
            {
                Privileged = false,
                CapDrop = ["ALL"],
                SecurityOpt = ["no-new-privileges"],
                ReadonlyRootfs = true,
                Tmpfs = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [HardeningPolicy.TmpMount] = $"rw,noexec,nosuid,nodev,size={TmpBytes.ToString(CultureInfo.InvariantCulture)}",
                    [HardeningPolicy.WorkspaceMount] =
                        $"rw,exec,nosuid,nodev,size={profile.WorkspaceBytes.ToString(CultureInfo.InvariantCulture)},uid={split[0]},gid={split[1]}",
                },
                Mounts =
                [
                    new Mount { Type = "volume", Source = names.InputVolume, Target = HardeningPolicy.InputMount, ReadOnly = true },
                    new Mount { Type = "volume", Source = names.OutputVolume, Target = HardeningPolicy.OutputMount, ReadOnly = false },
                ],
                Memory = memory,
                MemorySwap = memory,
                NanoCPUs = (long)Math.Round(profile.Cpus * 1_000_000_000d),
                PidsLimit = profile.Pids,
                AutoRemove = false,
                NetworkMode = profile.NoNetwork ? HardeningPolicy.NoNetworkMode : names.Network,
                LogConfig = new LogConfig
                {
                    Type = "json-file",
                    Config = new Dictionary<string, string> { ["max-size"] = "10m", ["max-file"] = "2" },
                },
            },
            NetworkingConfig = profile.NoNetwork
                ? null
                : new NetworkingConfig
                {
                    EndpointsConfig = new Dictionary<string, EndpointSettings> { [names.Network] = new EndpointSettings() },
                },
        };
    }

    /// <summary>A never-started container that mounts the volumes writable, so the input can be uploaded into them.</summary>
    public static CreateContainerParameters CreateLoader(SandboxRequest request, WorkbenchNames names) => new()
    {
        Name = names.Loader,
        Image = request.Workbench.Image,
        User = HardeningPolicy.DefaultUser,
        Cmd = ["true"],
        Entrypoint = [],
        Labels = Labels(request.ShiftId, request.Attempt, request.Workbench.Name),
        NetworkDisabled = true,
        HostConfig = new HostConfig
        {
            Privileged = false,
            CapDrop = ["ALL"],
            SecurityOpt = ["no-new-privileges"],
            // Never started, so nothing can write to it; an upload at "/" (which hands the output mount point to the workbench
            // user) is refused by Docker on a read-only root.
            ReadonlyRootfs = false,
            NetworkMode = "none",
            Mounts =
            [
                new Mount { Type = "volume", Source = names.InputVolume, Target = HardeningPolicy.InputMount },
                new Mount { Type = "volume", Source = names.OutputVolume, Target = HardeningPolicy.OutputMount },
            ],
        },
    };

    public static VolumesCreateParameters CreateVolume(string name, string shiftId, int attempt, string workbench) => new()
    {
        Name = name,
        Labels = Labels(shiftId, attempt, workbench),
    };

    public static NetworksCreateParameters CreateNetwork(WorkbenchProfile profile) => new()
    {
        Name = HardeningPolicy.NetworkPrefix + profile.Name,
        Driver = "bridge",
        Internal = profile.Internal,
        Labels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [HardeningPolicy.ManagedLabel] = "true",
            [HardeningPolicy.WorkbenchLabel] = profile.Name,
        },
    };
}
