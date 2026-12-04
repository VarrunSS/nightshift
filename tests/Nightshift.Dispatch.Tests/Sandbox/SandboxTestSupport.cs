using Nightshift.Core.Config;
using Nightshift.Sandbox;

namespace Nightshift.Dispatch.Tests.Sandbox;

/// <summary>Shared pieces for the sandbox tests.</summary>
internal static class SandboxTestSupport
{
    /// <summary>busybox 1.37.0, pinned by digest like every image in the platform config.</summary>
    public const string Busybox = "busybox:1.37.0@sha256:bdf57e528e45e4433820e045b29b4597825a1c9e38353532d90a01445013f82e";

    public static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "nightshift.yml")) && Directory.Exists(Path.Combine(dir.FullName, "agent-host")))
            {
                return dir.FullName;
            }
        }

        throw new FileNotFoundException("the repository root (nightshift.yml) was not found above the test binaries");
    }

    public static PlatformConfig RealConfig() => PlatformConfig.Load(Path.Combine(RepoRoot(), "nightshift.yml"));

    /// <summary>A usable profile: 64 MiB of memory, 16 MiB of workspace, a one-minute timeout, no network.</summary>
    public static WorkbenchProfile Profile(
        string name = "conformance",
        string image = Busybox,
        IReadOnlyList<string>? command = null,
        bool internalNetwork = true,
        long memory = 64L * 1024 * 1024,
        TimeSpan? timeout = null,
        IReadOnlyList<string>? credentials = null) =>
        new(name, WorkbenchProfile.AgentNone, null, credentials ?? [], image, command, memory, 1, 64, 16L * 1024 * 1024, timeout ?? TimeSpan.FromMinutes(1), internalNetwork, null);

    public static SandboxRequest Request(
        WorkbenchProfile profile,
        string shift = "shift-1",
        int attempt = 1,
        string? repo = null,
        byte[]? input = null,
        IReadOnlyDictionary<string, string>? env = null,
        TimeSpan? timeout = null) =>
        new(
            shift,
            attempt,
            profile,
            input ?? "{\"hello\":\"world\"}"u8.ToArray(),
            new SandboxCheckout(repo ?? EmptyRepo(), new string('b', 40)),
            env ?? new Dictionary<string, string>(),
            timeout ?? profile.Timeout);

    private static string? _emptyRepo;

    /// <summary>A small directory standing in for the Dispatcher's bare clone (the sandbox only copies it).</summary>
    public static string EmptyRepo()
    {
        if (_emptyRepo is not null && Directory.Exists(_emptyRepo))
        {
            return _emptyRepo;
        }

        var dir = Path.Combine(Path.GetTempPath(), "nightshift-test-repo-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(dir, "objects"));
        Directory.CreateDirectory(Path.Combine(dir, "hooks"));
        File.WriteAllText(Path.Combine(dir, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(dir, "objects", "marker"), "bare-repo-marker\n");
        File.WriteAllText(Path.Combine(dir, "hooks", "post-checkout"), "#!/bin/sh\nexit 0\n");
        _emptyRepo = dir;
        return dir;
    }
}
