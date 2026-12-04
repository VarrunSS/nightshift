using System.Collections.Concurrent;
using Nightshift.Gatekeeper.Publishing;

namespace Nightshift.Gatekeeper;

/// <summary>
/// One request, start to finish: return the stored outcome if this <c>(shift, attempt)</c> was
/// already decided, otherwise verify, publish if accepted, and store the outcome.
/// </summary>
public sealed class GatekeeperService(BundleVerifier verifier, Publisher publisher, IVerdictStore store)
{
    private readonly ConcurrentDictionary<(string, int), SemaphoreSlim> _locks = new();

    public async Task<GateOutcome> HandleAsync(PublishRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var key = (request.ShiftId ?? string.Empty, request.Attempt);
        var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var stored = await store.GetAsync(key.Item1, key.Item2, cancellationToken);
            if (stored is not null)
            {
                return stored;
            }

            using var verdict = await verifier.VerifyAsync(request, cancellationToken);
            var outcome = await publisher.PublishAsync(request, verdict, cancellationToken);
            await store.SaveAsync(key.Item1, key.Item2, outcome, cancellationToken);
            return outcome;
        }
        finally
        {
            gate.Release();
        }
    }
}
