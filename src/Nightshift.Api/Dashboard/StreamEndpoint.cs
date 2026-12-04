using System.Globalization;
using System.Text;
using Nightshift.Queue;

namespace Nightshift.Api.Dashboard;

/// <summary>
/// <c>GET /api/v1/stream</c>: server-sent events for shift changes. Each message is an id and a kind only
/// (<c>id: 42 / event: change / data: {"shift":"...","kind":"updated"}</c>); the client fetches the shift itself, so this
/// stream carries no shift text. A comment line goes out every <see cref="ApiOptions.StreamHeartbeat"/> so proxies keep the
/// connection and a dead client is noticed. <c>Last-Event-ID</c> replays what happened since (one change per shift, from the
/// change log); if that is too much, or the id is from before the database was reset, the client gets <c>event: resync</c>
/// and refetches its list. It sits behind the <see cref="DashboardGuard"/> like every <c>/api/</c> route, so the token is in
/// the <c>Authorization</c> header: a browser's <c>EventSource</c> cannot send one, so the dashboard reads this with <c>fetch</c>.
/// </summary>
public static class StreamEndpoint
{
    public static async Task HandleAsync(HttpContext http, ChangeFeed feed, ShiftQueue queue, ApiOptions options)
    {
        var aborted = http.RequestAborted;
        using var subscriber = feed.TrySubscribe();
        if (subscriber is null)
        {
            http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            http.Response.Headers.RetryAfter = "10";
            return;
        }

        var response = http.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.Headers["X-Accel-Buffering"] = "no";

        try
        {
            await WriteAsync(http, options, "retry: 3000\n\n", aborted);

            var sent = 0L;
            if (long.TryParse(http.Request.Headers["Last-Event-ID"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var last))
            {
                sent = last;
                var changes = await queue.ListChangesAfterAsync(last, options.StreamReplayLimit, aborted);
                if (changes.Count > options.StreamReplayLimit || (changes.Count == 0 && last > await queue.LatestChangeIdAsync(aborted)))
                {
                    await WriteAsync(http, options, "event: resync\ndata: {}\n\n", aborted);
                    sent = Math.Max(last, await queue.LatestChangeIdAsync(aborted));
                }
                else
                {
                    foreach (var change in changes)
                    {
                        await WriteAsync(http, options, Message(change), aborted);
                        sent = Math.Max(sent, change.Id);
                    }
                }
            }

            while (!aborted.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(aborted);
                idle.CancelAfter(options.StreamHeartbeat);
                try
                {
                    if (!await subscriber.Reader.WaitToReadAsync(idle.Token))
                    {
                        // Ended by the feed: this client was too slow, or the host is stopping. It reconnects and replays.
                        return;
                    }

                    while (subscriber.Reader.TryRead(out var change))
                    {
                        if (change.Kind == ChangeFeed.ResyncKind)
                        {
                            await WriteAsync(http, options, "event: resync\ndata: {}\n\n", aborted);
                        }
                        else if (change.Id > sent)
                        {
                            await WriteAsync(http, options, Message(change), aborted);
                            sent = change.Id;
                        }
                    }
                }
                catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
                {
                    await WriteAsync(http, options, ": keepalive\n\n", aborted);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The client went away.
        }
        catch (IOException)
        {
            // The connection broke while writing.
        }
    }

    internal static string Message(ShiftChange change) =>
        string.Create(CultureInfo.InvariantCulture, $"id: {change.Id}\nevent: change\ndata: {{\"shift\":\"{change.ShiftId:D}\",\"kind\":\"{change.Kind}\"}}\n\n");

    /// <summary>Writes and flushes, giving up on (and aborting) a client that does not take the bytes within the write timeout.</summary>
    private static async Task WriteAsync(HttpContext http, ApiOptions options, string text, CancellationToken aborted)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        timeout.CancelAfter(options.StreamWriteTimeout);
        try
        {
            await http.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(text), timeout.Token);
            await http.Response.Body.FlushAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
        {
            http.Abort();
            throw;
        }
    }
}
