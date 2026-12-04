using System.Collections.Concurrent;

namespace Nightshift.Gatekeeper;

/// <summary>Remembers the outcome per <c>(shift, attempt)</c> so a retried request gets the same answer.</summary>
public interface IVerdictStore
{
    Task<GateOutcome?> GetAsync(string shiftId, int attempt, CancellationToken cancellationToken);

    Task SaveAsync(string shiftId, int attempt, GateOutcome outcome, CancellationToken cancellationToken);
}

/// <summary>Process-memory store, for tests and for a Development run with no <c>Gatekeeper:DataDir</c>. <see cref="FileVerdictStore"/> is the durable one.</summary>
public sealed class InMemoryVerdictStore : IVerdictStore
{
    private readonly ConcurrentDictionary<(string, int), GateOutcome> _outcomes = new();

    public Task<GateOutcome?> GetAsync(string shiftId, int attempt, CancellationToken cancellationToken) =>
        Task.FromResult(_outcomes.TryGetValue((shiftId, attempt), out var found) ? found : null);

    public Task SaveAsync(string shiftId, int attempt, GateOutcome outcome, CancellationToken cancellationToken)
    {
        _outcomes[(shiftId, attempt)] = outcome;
        return Task.CompletedTask;
    }
}
