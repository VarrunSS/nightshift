using Docker.DotNet.Models;
using Nightshift.Core.Config;
using Nightshift.Sandbox.Docker;

namespace Nightshift.Dispatch.Tests.Sandbox;

public sealed class ReaperAgeTests
{
    [Fact]
    public void TheAgeIsTwiceTheLongestTimeoutPlusAnHour()
    {
        var config = SandboxTestSupport.RealConfig();
        var longest = config.Workbenches.Values.Max(w => w.Timeout);

        Assert.Equal((longest * 2) + TimeSpan.FromHours(1), DockerReaper.MaxAgeFor(config));
    }
}

[Trait("Category", "Docker")]
[Collection(DockerSandboxGroup.Name)]
public sealed class DockerReaperTests(DockerTestHost host) : IClassFixture<DockerTestHost>
{
    [DockerFact]
    public async Task OldManagedObjectsAreRemovedAndYoungOrForeignOnesAreNot()
    {
        var managed = host.NewShift("reap");
        var foreign = "nightshift-foreign-" + Guid.NewGuid().ToString("N")[..8];
        var labels = new Dictionary<string, string> { ["nightshift.managed"] = "true", ["nightshift.shift"] = managed };
        var containerName = $"nightshift-{managed}-a1";
        var volumeName = $"nightshift-in-{managed}-a1";
        await host.Client.Volumes.CreateAsync(new VolumesCreateParameters { Name = volumeName, Labels = labels });
        await host.Client.Volumes.CreateAsync(new VolumesCreateParameters { Name = foreign });
        var created = await host.Client.Containers.CreateContainerAsync(new CreateContainerParameters
        {
            Name = containerName,
            Image = SandboxTestSupport.Busybox,
            Cmd = ["true"],
            Labels = labels,
        });
        var reaper = new DockerReaper(host.Client);

        try
        {
            var young = await reaper.ReapAsync(TimeSpan.FromHours(1), DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.DoesNotContain(containerName, young.Containers);
            Assert.DoesNotContain(volumeName, young.Volumes);

            var old = await reaper.ReapAsync(TimeSpan.FromHours(1), DateTimeOffset.UtcNow.AddHours(2), CancellationToken.None);
            Assert.Contains(containerName, old.Containers);
            Assert.Contains(volumeName, old.Volumes);
            Assert.DoesNotContain(foreign, old.Volumes);
            await host.AssertCleanAsync(managed);
            Assert.NotNull(await host.Client.Volumes.InspectAsync(foreign));
        }
        finally
        {
            await host.Client.Volumes.RemoveAsync(foreign, true);
            _ = created;
        }
    }
}
