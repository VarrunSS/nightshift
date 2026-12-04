using Nightshift.Core.Config;

namespace Nightshift.Sandbox;

/// <summary>Whether the backend keeps the agent away from the host (Docker) or runs it as the user (host mode).</summary>
public enum SandboxKind
{
    Isolated,
    Host,
}

/// <summary>
/// Where the workbench gets the repo. The Dispatcher clones to a <em>bare</em> repo with no working
/// tree, and the workbench does the checkout of <see cref="BaseSha"/> itself, inside the sandbox
/// (ADR 0003): untrusted trees are never checked out on the host. A path, not a tar stream, so a large
/// repo is never held in memory; a Docker backend copies the directory into the container (a tar
/// built from the path) and the repo is deleted by the Dispatcher afterwards.
/// </summary>
public sealed record SandboxCheckout(string BareRepoPath, string BaseSha);

/// <summary>One run of a workbench. Everything in it is trusted input from the Dispatcher.</summary>
/// <param name="ShiftId">The shift id; with <paramref name="Attempt"/> it names the container.</param>
/// <param name="Attempt">The queue attempt (1-based). A rerun of a shift is a new attempt, so it gets a fresh container.</param>
/// <param name="Workbench">The profile: image, limits, timeout.</param>
/// <param name="InputJson">The bytes of <c>input.json</c> (a serialised <see cref="Nightshift.Core.ShiftInput"/>).</param>
/// <param name="Checkout">The bare repo and the base commit.</param>
/// <param name="Env">The credentials of this workbench only, as environment variables. Never logged.</param>
/// <param name="Timeout">How long the run may take before it is killed.</param>
/// <param name="ExtraInputFiles">
/// More regular files for the input volume, by path relative to it (<c>held_out/spec/a.js</c>), for a workbench that needs more than a repo
/// (the eval judge gets the agent's bundle and the held-out tests this way). Never set for a shift. Paths are checked when the
/// archive is built: no <c>..</c>, no absolute path, nothing named <c>input.json</c> or under <c>repo.git</c>.
/// </param>
public sealed record SandboxRequest(
    string ShiftId,
    int Attempt,
    WorkbenchProfile Workbench,
    ReadOnlyMemory<byte> InputJson,
    SandboxCheckout Checkout,
    IReadOnlyDictionary<string, string> Env,
    TimeSpan Timeout,
    IReadOnlyDictionary<string, byte[]>? ExtraInputFiles = null)
{
    public override string ToString() => $"SandboxRequest(ShiftId: {ShiftId}, Attempt: {Attempt}, Workbench: {Workbench.Name})";
}

/// <summary>
/// What came out of a run. <see cref="Files"/> holds only the allowed output files (see
/// <see cref="SandboxFiles"/>); everything in them is untrusted bytes from the workbench.
/// </summary>
public sealed record SandboxOutcome(
    int? ExitCode,
    bool TimedOut,
    bool OomKilled,
    bool Cancelled,
    string StdoutTail,
    string StderrTail,
    IReadOnlyDictionary<string, byte[]> Files,
    IReadOnlyList<string> Truncated)
{
    public static SandboxOutcome Exited(int exitCode, IReadOnlyDictionary<string, byte[]>? files = null, string stdout = "", string stderr = "") =>
        new(exitCode, false, false, false, stdout, stderr, files ?? new Dictionary<string, byte[]>(), []);
}

/// <summary>The only files taken out of a workbench, and the most of each that is kept.</summary>
public static class SandboxFiles
{
    public const string ResultJson = "result.json";
    public const string ShiftBundle = "shift.bundle";
    public const string TranscriptJsonl = "transcript.jsonl";
    public const string ChangesPatch = "changes.patch";

    /// <summary>The eval judge's report (slice 7). Any workbench may write it; only the eval runner reads it.</summary>
    public const string JudgeJson = "judge.json";

    public const long ResultJsonMax = 256 * 1024;
    public const long ShiftBundleMax = 50L * 1024 * 1024;
    public const long TranscriptMax = 50L * 1024 * 1024;
    public const long ChangesPatchMax = 10L * 1024 * 1024;
    public const long JudgeJsonMax = 1024 * 1024;

    public static IReadOnlyDictionary<string, long> Limits { get; } = new Dictionary<string, long>(StringComparer.Ordinal)
    {
        [ResultJson] = ResultJsonMax,
        [ShiftBundle] = ShiftBundleMax,
        [TranscriptJsonl] = TranscriptMax,
        [ChangesPatch] = ChangesPatchMax,
        [JudgeJson] = JudgeJsonMax,
    };
}

/// <summary>
/// The backend could not run the workbench at all: Docker is unreachable, the image is missing, the create request broke
/// the hardening floor. Not a failed agent (that is an <see cref="SandboxOutcome"/>). The message holds no credential value.
/// </summary>
public sealed class SandboxException : Exception
{
    public SandboxException()
    {
    }

    public SandboxException(string message)
        : base(message)
    {
    }

    public SandboxException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Runs one shift in a workbench and brings the output back. Backends: <see cref="FakeSandbox"/> and the Docker one.</summary>
public interface ISandbox
{
    SandboxKind Kind { get; }

    /// <summary>
    /// Runs the workbench to the end, the timeout or a cancel. Never throws for a failed agent: that is an outcome.
    /// <see cref="CancelAsync"/> gives an outcome with <c>Cancelled</c> set; cancelling <paramref name="cancellationToken"/>
    /// itself stops the run and throws <see cref="OperationCanceledException"/>. Either way the backend cleans up first.
    /// </summary>
    /// <exception cref="SandboxException">The workbench could not be run at all.</exception>
    Task<SandboxOutcome> RunAsync(SandboxRequest request, CancellationToken cancellationToken);

    /// <summary>Stops the run for this shift, if there is one. The pending <see cref="RunAsync"/> returns an outcome with <c>Cancelled</c> set.</summary>
    Task CancelAsync(string shiftId, CancellationToken cancellationToken = default);
}
