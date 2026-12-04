using System.Net;
using Docker.DotNet;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nightshift.Core.Config;

namespace Nightshift.Sandbox.Docker;

/// <summary>What one pass of the reaper removed.</summary>
public sealed record ReapResult(IReadOnlyList<string> Containers, IReadOnlyList<string> Volumes);

/// <summary>
/// Removes what a crashed or killed Dispatcher left behind: containers and volumes labelled <c>nightshift.managed=true</c>
/// that are older than the longest a shift may take. A live run removes its own objects, so this is only a backstop.
/// It touches nothing without the label.
/// </summary>
public sealed partial class DockerReaper(IDockerClient client, ILogger? log = null)
{
    private readonly ILogger _log = log ?? NullLogger.Instance;

    /// <summary>2 x the longest workbench timeout, plus an hour.</summary>
    public static TimeSpan MaxAgeFor(PlatformConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var longest = config.Workbenches.Values.Select(w => w.Timeout).DefaultIfEmpty(TimeSpan.Zero).Max();
        return (longest * 2) + TimeSpan.FromHours(1);
    }

    public async Task<ReapResult> ReapAsync(TimeSpan maxAge, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var cutoff = now - maxAge;
        var label = new Dictionary<string, IDictionary<string, bool>>
        {
            ["label"] = new Dictionary<string, bool> { [$"{HardeningPolicy.ManagedLabel}=true"] = true },
        };

        var removedContainers = new List<string>();
        var containers = await client.Containers.ListContainersAsync(new ContainersListParameters { All = true, Filters = label }, cancellationToken);
        foreach (var container in containers.Where(c => new DateTimeOffset(DateTime.SpecifyKind(c.Created, DateTimeKind.Utc)) < cutoff))
        {
            try
            {
                await client.Containers.RemoveContainerAsync(container.ID, new ContainerRemoveParameters { Force = true, RemoveVolumes = false }, cancellationToken);
                removedContainers.Add(container.Names?.FirstOrDefault()?.TrimStart('/') ?? container.ID);
            }
            catch (DockerApiException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
            {
                // Gone already, or being removed.
            }
        }

        var removedVolumes = new List<string>();
        var volumes = await client.Volumes.ListAsync(new VolumesListParameters { Filters = label }, cancellationToken);
        foreach (var volume in (volumes.Volumes ?? []).Where(v => DateTimeOffset.TryParse(v.CreatedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var created) && created < cutoff))
        {
            try
            {
                await client.Volumes.RemoveAsync(volume.Name, true, cancellationToken);
                removedVolumes.Add(volume.Name);
            }
            catch (DockerApiException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
            {
                // Gone already, or still in use by a container that is not old enough.
            }
        }

        if (removedContainers.Count + removedVolumes.Count > 0)
        {
            LogReaped(removedContainers.Count, removedVolumes.Count);
        }

        return new ReapResult(removedContainers, removedVolumes);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reaped {Containers} leftover container(s) and {Volumes} volume(s) from earlier runs")]
    private partial void LogReaped(int containers, int volumes);
}
