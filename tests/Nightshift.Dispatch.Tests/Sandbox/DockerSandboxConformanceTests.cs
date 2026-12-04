using Nightshift.Sandbox;
using Nightshift.Sandbox.Docker;

namespace Nightshift.Dispatch.Tests.Sandbox;

/// <summary>The conformance suite, run against <see cref="DockerSandbox"/> and a pinned busybox.</summary>
[Trait("Category", "Docker")]
[Collection(DockerSandboxGroup.Name)]
public sealed class DockerSandboxConformanceTests : SandboxConformanceSuite, IClassFixture<DockerTestHost>, IDisposable
{
    private readonly DockerTestHost _host;
    private readonly DockerSandbox _sandbox;

    public DockerSandboxConformanceTests(DockerTestHost host)
    {
        _host = host;
        _sandbox = host.CreateSandbox();
        host.TrackNetwork("nightshift-wb-conformance");
        host.TrackNetwork("nightshift-wb-conformance-internal");
    }

    protected override ISandbox Sandbox => _sandbox;

    protected override string NewShift() => _host.NewShift("conf");

    protected override Task AssertCleanAsync(string shiftId) => _host.AssertCleanAsync(shiftId);

    public void Dispose()
    {
        // The client belongs to the host fixture; the sandbox only holds locks.
        _sandbox.Dispose();
    }
}
