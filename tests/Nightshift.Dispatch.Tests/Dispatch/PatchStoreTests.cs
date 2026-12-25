using System.Text;
using Nightshift.Core.Credentials;
using Nightshift.Dispatcher;

namespace Nightshift.Dispatch.Tests.Dispatch;

/// <summary>Keeping a shift's patch as a file: no database, no git and no Docker needed.</summary>
public sealed class PatchStoreTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), $"ns-patches-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task APatchIsKeptPerShiftAndAttempt()
    {
        var first = await PatchStore.SaveAsync(_dataDir, "shift-1", 1, "one\n"u8.ToArray(), SecretScrubber.Empty);
        var second = await PatchStore.SaveAsync(_dataDir, "shift-1", 2, "two\n"u8.ToArray(), SecretScrubber.Empty);

        Assert.Equal(Path.Combine(_dataDir, "patches", "shift-1-attempt1.patch"), first);
        Assert.Equal("one\n", await File.ReadAllTextAsync(first));
        Assert.Equal("two\n", await File.ReadAllTextAsync(second));
    }

    [Fact]
    public async Task ASecretInThePatchIsReplaced()
    {
        var path = await PatchStore.SaveAsync(_dataDir, "shift-1", 1, "+token=secret-value-123\n"u8.ToArray(), new SecretScrubber(["secret-value-123"]));

        Assert.Equal("+token=[redacted]\n", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task BytesThatAreNotUtf8SurviveSoThePatchStillApplies()
    {
        byte[] patch = [.. "+caf"u8, 0xE9, .. "\r\n+ok "u8, 0xC3, 0xA9, (byte)'\n'];

        var path = await PatchStore.SaveAsync(_dataDir, "shift-1", 1, patch, new SecretScrubber(["secret-value-123"]));

        Assert.Equal(patch, await File.ReadAllBytesAsync(path));
    }
}
