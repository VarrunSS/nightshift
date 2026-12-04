using System.Diagnostics;
using System.Net;
using Docker.DotNet;
using Docker.DotNet.Models;
using Nightshift.Sandbox.Docker;

namespace Nightshift.Dispatch.Tests.Sandbox;

/// <summary>Serialises the tests that start containers, so they do not compete for memory or for the same networks.</summary>
[CollectionDefinition(Name)]
public sealed class DockerSandboxGroup
{
    public const string Name = "docker-sandbox";
}

/// <summary>
/// The Docker side of the sandbox tests: a client, a way to find and remove what a test left behind (by label, never by guess),
/// and the images the tests need. Every Docker test cleans up in a finally or <see cref="IAsyncLifetime"/>.
/// </summary>
public sealed class DockerTestHost : IAsyncLifetime
{
    private readonly List<string> _shifts = [];
    private readonly List<string> _networks = [];

    public DockerTestHost()
    {
        Client = DockerSandbox.CreateClient(DockerEndpoint.Resolve(Environment.GetEnvironmentVariable("DOCKER_HOST")));
    }

    public IDockerClient Client { get; }

    public DockerSandbox CreateSandbox(DockerSandboxOptions? options = null) => new(Client, options);

    /// <summary>A shift id that is unique to this run and is cleaned up by label afterwards.</summary>
    public string NewShift(string prefix = "t")
    {
        var id = $"{prefix}-{Guid.NewGuid().ToString("N")[..10]}";
        lock (_shifts)
        {
            _shifts.Add(id);
        }

        return id;
    }

    public void TrackNetwork(string name)
    {
        lock (_networks)
        {
            _networks.Add(name);
        }
    }

    public async Task InitializeAsync()
    {
        await EnsureImageAsync(SandboxTestSupport.Busybox);
    }

    public async Task DisposeAsync()
    {
        foreach (var shift in _shifts.ToArray())
        {
            await SweepAsync(shift);
        }

        foreach (var network in _networks.ToArray())
        {
            try
            {
                await Client.Networks.DeleteNetworkAsync(network);
            }
            catch (DockerApiException)
            {
                // Already gone, or still in use by a container another test class is running.
            }
        }

        Client.Dispose();
    }

    /// <summary>Containers (any state) and volumes that carry this shift's label.</summary>
    public async Task<(IReadOnlyList<string> Containers, IReadOnlyList<string> Volumes)> LeftoversAsync(string shiftId)
    {
        var filters = new Dictionary<string, IDictionary<string, bool>> { ["label"] = new Dictionary<string, bool> { [$"nightshift.shift={shiftId}"] = true } };
        var containers = await Client.Containers.ListContainersAsync(new ContainersListParameters { All = true, Filters = filters });
        var volumes = await Client.Volumes.ListAsync(new VolumesListParameters { Filters = filters });
        return (containers.Select(c => c.Names?.FirstOrDefault() ?? c.ID).ToList(), (volumes.Volumes ?? []).Select(v => v.Name).ToList());
    }

    public async Task SweepAsync(string shiftId)
    {
        var filters = new Dictionary<string, IDictionary<string, bool>> { ["label"] = new Dictionary<string, bool> { [$"nightshift.shift={shiftId}"] = true } };
        foreach (var container in await Client.Containers.ListContainersAsync(new ContainersListParameters { All = true, Filters = filters }))
        {
            try
            {
                await Client.Containers.RemoveContainerAsync(container.ID, new ContainerRemoveParameters { Force = true });
            }
            catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                // Gone.
            }
        }

        foreach (var volume in (await Client.Volumes.ListAsync(new VolumesListParameters { Filters = filters })).Volumes ?? [])
        {
            try
            {
                await Client.Volumes.RemoveAsync(volume.Name, true);
            }
            catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                // Gone.
            }
        }
    }

    public async Task AssertCleanAsync(string shiftId)
    {
        var (containers, volumes) = await LeftoversAsync(shiftId);
        Assert.True(containers.Count == 0 && volumes.Count == 0, $"left behind: containers [{string.Join(", ", containers)}], volumes [{string.Join(", ", volumes)}]");
    }

    /// <summary>Makes sure a pinned image is on the Docker host, pulling it only if it is not.</summary>
    public static async Task EnsureImageAsync(string reference)
    {
        if (await RunDockerAsync(["image", "inspect", reference]) == 0)
        {
            return;
        }

        var pulled = await RunDockerAsync(["pull", reference]);
        if (pulled != 0)
        {
            throw new InvalidOperationException($"the image {reference} is not on this Docker host and could not be pulled");
        }
    }

    public static async Task<int> RunDockerAsync(IReadOnlyList<string> args, string? workingDirectory = null)
    {
        var (code, _) = await RunDockerCaptureAsync(args, workingDirectory);
        return code;
    }

    public static async Task<(int Code, string Output)> RunDockerCaptureAsync(IReadOnlyList<string> args, string? workingDirectory = null)
    {
        var info = new ProcessStartInfo("docker", args)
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

        using var process = Process.Start(info) ?? throw new InvalidOperationException("docker could not be started");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, (await stdout) + (await stderr));
    }
}
