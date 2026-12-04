namespace Nightshift.Queue;

/// <summary>The one operation intake needs from the queue. A seam so intake and the webhook can be tested without a database.</summary>
public interface IShiftEnqueuer
{
    Task<EnqueueResult> EnqueueAsync(EnqueueRequest request, CancellationToken cancellationToken = default);
}
