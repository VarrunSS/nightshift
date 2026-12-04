using System.Collections.Concurrent;
using System.Text;

namespace Nightshift.Sandbox;

/// <summary>
/// A scriptable <see cref="ISandbox"/> for tests: it runs a delegate instead of a container and
/// records what it was asked. The script gets a token that <see cref="CancelAsync"/> cancels.
/// </summary>
public sealed class FakeSandbox : ISandbox
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<SandboxRequest> _requests = new();
    private readonly ConcurrentQueue<string> _cancelled = new();
    private readonly ConcurrentDictionary<string, bool> _cancelRequested = new(StringComparer.Ordinal);

    public delegate Task<SandboxOutcome> Script(SandboxRequest request, CancellationToken cancellationToken);

    public FakeSandbox(Script? script = null, SandboxKind kind = SandboxKind.Isolated)
    {
        OnRun = script ?? ((_, _) => Task.FromResult(SandboxOutcome.Exited(0)));
        Kind = kind;
    }

    public SandboxKind Kind { get; }

    /// <summary>What a run does. Replace it between runs to script a different behaviour.</summary>
    public Script OnRun { get; set; }

    public IReadOnlyList<SandboxRequest> Requests => [.. _requests];

    public IReadOnlyList<string> CancelledShifts => [.. _cancelled];

    public async Task<SandboxOutcome> RunAsync(SandboxRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        _requests.Enqueue(request);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _running[request.ShiftId] = linked;
        try
        {
            return await OnRun(request, linked.Token);
        }
        catch (OperationCanceledException) when (_cancelRequested.ContainsKey(request.ShiftId) || cancellationToken.IsCancellationRequested)
        {
            return new SandboxOutcome(null, false, false, true, string.Empty, string.Empty, new Dictionary<string, byte[]>(), []);
        }
        finally
        {
            _running.TryRemove(request.ShiftId, out _);
        }
    }

    public Task CancelAsync(string shiftId, CancellationToken cancellationToken = default)
    {
        _cancelled.Enqueue(shiftId);
        _cancelRequested[shiftId] = true;
        if (_running.TryGetValue(shiftId, out var source))
        {
            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The run finished first.
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>An outcome that exited with <paramref name="exitCode"/> and left these output files.</summary>
    public static SandboxOutcome WithFiles(int exitCode, params (string Name, byte[] Content)[] files) =>
        SandboxOutcome.Exited(exitCode, files.ToDictionary(f => f.Name, f => f.Content, StringComparer.Ordinal));

    public static (string Name, byte[] Content) File(string name, string text) => (name, Encoding.UTF8.GetBytes(text));
}
