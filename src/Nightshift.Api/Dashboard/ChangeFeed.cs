using System.Text.Json;
using System.Threading.Channels;
using Nightshift.Queue;
using Npgsql;

namespace Nightshift.Api.Dashboard;

/// <summary>
/// Postgres <c>LISTEN/NOTIFY</c> fanned out to the dashboard's SSE clients. One connection of the Api's own listens on the
/// <c>nightshift_changes</c> channel (the database's triggers send only a change id, a shift id and a kind, never text); each
/// client has a bounded buffer, and one that does not keep up is dropped rather than slowing the rest (it reconnects with
/// <c>Last-Event-ID</c> and catches up from the change log). If the listening connection is lost and re-made, every client
/// gets a <see cref="ResyncKind"/> change, because notifications sent in between are gone.
/// </summary>
public sealed partial class ChangeFeed(ApiOptions options, IConfiguration configuration, ILogger<ChangeFeed> log)
{
    public const string Channel = "nightshift_changes";
    public const string ResyncKind = "resync";

    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Subscriber> _subscribers = [];
    private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the first <c>LISTEN</c> is in place (for tests, so a change made after it is seen).</summary>
    public Task Listening => _listening.Task;

    public int ClientCount
    {
        get
        {
            lock (_gate)
            {
                return _subscribers.Count;
            }
        }
    }

    /// <summary>A new client, or null when <see cref="ApiOptions.MaxStreamClients"/> are connected.</summary>
    public Subscriber? TrySubscribe()
    {
        lock (_gate)
        {
            if (_subscribers.Count >= options.MaxStreamClients)
            {
                return null;
            }

            var subscriber = new Subscriber(this, options.StreamBufferSize);
            _subscribers[subscriber.Id] = subscriber;
            return subscriber;
        }
    }

    /// <summary>Hands a change to every client. A client whose buffer is full is dropped (its stream ends).</summary>
    public void Publish(ShiftChange change)
    {
        List<Subscriber>? slow = null;
        lock (_gate)
        {
            foreach (var subscriber in _subscribers.Values)
            {
                if (!subscriber.Writer.TryWrite(change))
                {
                    (slow ??= []).Add(subscriber);
                }
            }

            foreach (var subscriber in slow ?? [])
            {
                _subscribers.Remove(subscriber.Id);
                subscriber.Writer.TryComplete();
                subscriber.Dropped = true;
            }
        }

        if (slow is { Count: > 0 })
        {
            LogDropped(log, slow.Count);
        }
    }

    /// <summary>Listens until stopped, reconnecting (with a growing pause) if the connection is lost.</summary>
    public async Task RunAsync(CancellationToken stopping)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(ApiDatabase.ConnectionString(configuration))
        {
            // A connection that only listens must not come from the pool, and must notice a silent network drop.
            Pooling = false,
            KeepAlive = 30,
        }.ConnectionString;
        var pause = TimeSpan.FromSeconds(1);
        var reconnecting = false;
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(stopping);
                connection.Notification += (_, e) => OnNotification(e.Payload);
                await using (var listen = new NpgsqlCommand($"LISTEN {Channel}", connection))
                {
                    await listen.ExecuteNonQueryAsync(stopping);
                }

                _listening.TrySetResult();
                if (reconnecting)
                {
                    LogReconnected(log);
                    Publish(new ShiftChange(0, Guid.Empty, ResyncKind));
                }

                pause = TimeSpan.FromSeconds(1);
                while (true)
                {
                    await connection.WaitAsync(stopping);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e) when (e is NpgsqlException or System.Net.Sockets.SocketException or IOException or TimeoutException or InvalidOperationException)
            {
                reconnecting = true;
                LogLost(log, e.GetType().Name, pause.TotalSeconds);
                try
                {
                    await Task.Delay(pause, stopping);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                pause = TimeSpan.FromSeconds(Math.Min(pause.TotalSeconds * 2, 30));
            }
        }

        lock (_gate)
        {
            foreach (var subscriber in _subscribers.Values)
            {
                subscriber.Writer.TryComplete();
            }

            _subscribers.Clear();
        }
    }

    public void OnNotification(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            Publish(new ShiftChange(root.GetProperty("id").GetInt64(), root.GetProperty("shift").GetGuid(), root.GetProperty("kind").GetString() ?? "updated"));
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // Not one of ours (nothing else sends on this channel): ignore it.
        }
    }

    private void Remove(Subscriber subscriber)
    {
        lock (_gate)
        {
            _subscribers.Remove(subscriber.Id);
        }

        subscriber.Writer.TryComplete();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dropped {Count} dashboard stream client(s) that did not keep up; they will reconnect and catch up")]
    private static partial void LogDropped(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The change listener lost its database connection ({Error}); trying again in {Seconds} s")]
    private static partial void LogLost(ILogger logger, string error, double seconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "The change listener reconnected; stream clients are told to resynchronise")]
    private static partial void LogReconnected(ILogger logger);

    /// <summary>One connected stream: a bounded buffer of changes. Dispose it when the client goes.</summary>
    public sealed class Subscriber : IDisposable
    {
        private readonly ChangeFeed _owner;
        private readonly Channel<ShiftChange> _channel;

        internal Subscriber(ChangeFeed owner, int capacity)
        {
            _owner = owner;
            _channel = System.Threading.Channels.Channel.CreateBounded<ShiftChange>(new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
            });
        }

        public Guid Id { get; } = Guid.NewGuid();

        public ChannelReader<ShiftChange> Reader => _channel.Reader;

        internal ChannelWriter<ShiftChange> Writer => _channel.Writer;

        /// <summary>True when the feed ended this client because its buffer was full.</summary>
        public bool Dropped { get; internal set; }

        public void Dispose() => _owner.Remove(this);
    }
}

/// <summary>Runs the <see cref="ChangeFeed"/>'s listening loop for the life of the host.</summary>
public sealed class ChangeFeedRunner(ChangeFeed feed) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => feed.RunAsync(stoppingToken);
}

/// <summary>Deletes change-log rows older than the retention, once at start and then hourly.</summary>
public sealed partial class ChangePruner(ShiftQueue queue, ApiOptions options, ILogger<ChangePruner> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                var removed = await queue.PruneChangesAsync(options.ChangeRetention, stoppingToken);
                if (removed > 0)
                {
                    LogPruned(log, removed);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogFailed(log, e.GetType().Name);
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pruned {Count} change-log row(s)")]
    private static partial void LogPruned(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pruning the change log failed ({Error})")]
    private static partial void LogFailed(ILogger logger, string error);
}
