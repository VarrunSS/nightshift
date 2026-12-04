using Nightshift.Core.Config;
using Nightshift.Dispatch.Tests.Api;
using Nightshift.Queue;
using Nightshift.Queue.Intake;

namespace Nightshift.Dispatch.Tests.Intake;

public sealed class IntakeServiceTests
{
    private readonly FakeEnqueuer _queue = new();
    private readonly IntakeService _intake;

    public IntakeServiceTests()
    {
        _intake = new IntakeService(PlatformConfig.Parse(ApiWorld.Yaml), _queue);
    }

    [Fact]
    public async Task AnAllowListedRepoIsQueuedWithItsOwnWorkbenchBaseAndTrust()
    {
        var result = await _intake.SubmitAsync(new IntakeRequest("OWNER/own", 4, "poller", "LE_9"));

        var queued = Assert.IsType<IntakeQueued>(result);
        Assert.Equal(("owner/own", "smoke", "develop", RepoTrust.Owner), (queued.Repo, queued.Workbench, queued.BaseRef, queued.Trust));
        var request = Assert.Single(_queue.Requests);
        Assert.Equal(new EnqueueRequest("Owner/Own", 4, "none:smoke", "smoke", "poller", "develop", "LE_9"), request);
    }

    [Fact]
    public async Task TheDefaultsAreMainAndTheClaudeWorkbenchAndSandboxTrust()
    {
        var queued = Assert.IsType<IntakeQueued>(await _intake.SubmitAsync(new IntakeRequest("owner/app", 1, "cli")));

        Assert.Equal(("claude", "main", RepoTrust.Sandbox), (queued.Workbench, queued.BaseRef, queued.Trust));
    }

    [Fact]
    public async Task TheCliMayOverrideTheWorkbenchAndTheBase()
    {
        var queued = Assert.IsType<IntakeQueued>(await _intake.SubmitAsync(new IntakeRequest("owner/app", 1, "cli", Workbench: "smoke", BaseRef: "release")));

        Assert.Equal(("smoke", "release"), (queued.Workbench, queued.BaseRef));
    }

    [Fact]
    public async Task ARepoNotInThePollerReposListIsRefusedAndNothingIsQueued()
    {
        var result = await _intake.SubmitAsync(new IntakeRequest("stranger/other", 1, "webhook"));

        Assert.Equal(IntakeRefusal.RepoNotAllowed, Assert.IsType<IntakeRefused>(result).Kind);
        Assert.Empty(_queue.Requests);
    }

    [Fact]
    public async Task AnUnknownWorkbenchIsRefused()
    {
        var result = await _intake.SubmitAsync(new IntakeRequest("owner/app", 1, "cli", Workbench: "nope"));

        Assert.Equal(IntakeRefusal.UnknownWorkbench, Assert.IsType<IntakeRefused>(result).Kind);
        Assert.Empty(_queue.Requests);
    }

    [Theory]
    [InlineData("owner/app\n", 1)]
    [InlineData("owner/app", 0)]
    [InlineData("owner/app", -3)]
    [InlineData("owner", 1)]
    [InlineData("../app", 1)]
    [InlineData("", 1)]
    public async Task AMalformedRequestIsRefused(string repo, int issue)
    {
        var result = await _intake.SubmitAsync(new IntakeRequest(repo, issue, "webhook"));

        Assert.Equal(IntakeRefusal.Malformed, Assert.IsType<IntakeRefused>(result).Kind);
        Assert.Empty(_queue.Requests);
    }

    [Fact]
    public async Task ADuplicateFromTheQueueIsAlreadyQueuedNotAnError()
    {
        var existing = Guid.NewGuid();
        _queue.Respond = _ => new Duplicate(existing, "a shift for this issue is already queued or running");

        var result = await _intake.SubmitAsync(new IntakeRequest("owner/app", 1, "poller", "LE_1"));

        Assert.Equal(existing, Assert.IsType<IntakeAlreadyQueued>(result).ExistingId);
    }
}
