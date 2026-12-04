using System.Formats.Tar;
using Nightshift.Sandbox.Docker;

namespace Nightshift.Dispatch.Tests.Sandbox;

public sealed class DockerEndpointTests
{
    [Fact]
    public void ThePlatformDefaultIsUsedWhenNothingIsSet()
    {
        var expected = OperatingSystem.IsWindows() ? DockerEndpoint.WindowsDefault : DockerEndpoint.UnixDefault;
        Assert.Equal(new Uri(expected), DockerEndpoint.Resolve(null));
        Assert.Equal(new Uri(expected), DockerEndpoint.Resolve("  "));
    }

    [Theory]
    [InlineData("tcp://docker-proxy:2375")]
    [InlineData("unix:///var/run/docker.sock")]
    [InlineData("npipe://./pipe/docker_engine")]
    public void ADockerSchemeIsAccepted(string value) => Assert.Equal(new Uri(value), DockerEndpoint.Resolve(value));

    [Theory]
    [InlineData("ftp://host/")]
    [InlineData("not a url")]
    [InlineData("docker-proxy:2375")]
    public void AnythingElseIsRefusedWithoutEchoingIt(string value)
    {
        var error = Assert.Throws<ArgumentException>(() => DockerEndpoint.Resolve(value));
        Assert.DoesNotContain(value, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UserInfoIsLeftOutOfTheDescription()
    {
        var text = DockerEndpoint.Describe(new Uri("tcp://user:hunter2@docker-proxy:2375"));
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.Contains("docker-proxy", text, StringComparison.Ordinal);
    }
}

public sealed class InputArchiveTests
{
    [Fact]
    public async Task TheInputArchiveHoldsTheJsonAndTheBareRepoOwnedByTheWorkbenchUser()
    {
        var repo = SandboxTestSupport.EmptyRepo();
        using var stream = new MemoryStream();

        await InputArchive.WriteInputAsync(stream, "{\"a\":1}"u8.ToArray(), repo, CancellationToken.None);

        var entries = await ReadAsync(stream);
        Assert.Contains("input.json", entries.Keys);
        Assert.Contains("repo.git/", entries.Keys.Select(k => k.TrimEnd('/') + "/"));
        Assert.Contains("repo.git/HEAD", entries.Keys);
        Assert.Contains("repo.git/objects/marker", entries.Keys);
        Assert.All(entries.Values, e => Assert.Equal((InputArchive.WorkbenchId, InputArchive.WorkbenchId), (e.Uid, e.Gid)));
        Assert.All(entries.Values, e => Assert.Equal(0, (int)(e.Mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite))));
        Assert.All(entries.Values, e => Assert.True(e.Type is TarEntryType.RegularFile or TarEntryType.Directory, $"{e.Name} is {e.Type}"));
    }

    [Fact]
    public async Task TheBareReposHooksDirectoryIsLeftOut()
    {
        using var stream = new MemoryStream();

        await InputArchive.WriteInputAsync(stream, "{}"u8.ToArray(), SandboxTestSupport.EmptyRepo(), CancellationToken.None);

        Assert.DoesNotContain(await ReadAsync(stream), e => e.Key.Contains("hooks", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheOutputRootIsOneDirectoryOwnedByTheWorkbenchUser()
    {
        using var stream = new MemoryStream();

        await InputArchive.WriteOutputRootAsync(stream, CancellationToken.None);

        var entry = Assert.Single(await ReadAsync(stream));
        Assert.Equal("out", entry.Key.TrimEnd('/'));
        Assert.Equal(TarEntryType.Directory, entry.Value.Type);
        Assert.Equal(InputArchive.WorkbenchId, entry.Value.Uid);
    }

    private static async Task<Dictionary<string, (TarEntryType Type, int Uid, int Gid, UnixFileMode Mode, string Name)>> ReadAsync(MemoryStream stream)
    {
        stream.Position = 0;
        var result = new Dictionary<string, (TarEntryType, int, int, UnixFileMode, string)>(StringComparer.Ordinal);
        await using var reader = new TarReader(stream, leaveOpen: true);
        while (await reader.GetNextEntryAsync() is { } entry)
        {
            result[entry.Name] = (entry.EntryType, entry.Uid, entry.Gid, entry.Mode, entry.Name);
        }

        return result;
    }
}
