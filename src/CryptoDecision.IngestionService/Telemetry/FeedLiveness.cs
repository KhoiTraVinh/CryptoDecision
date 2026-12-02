using System.Collections.Concurrent;

namespace CryptoDecision.IngestionService.Telemetry;

/// <summary>
/// When each exchange feed last said anything, and when it last said anything that
/// mattered. The one place that can tell a dead feed from a quiet market: a dead feed
/// leaves the channels empty, which a depth check reads as healthy.
///
/// Two clocks, not one:
/// <b>Frames</b> is any traffic, pongs included — "is this socket alive". The read watchdog
/// uses it to detect a half-open connection, where ReceiveAsync blocks forever with no
/// exception to reconnect on.
/// <b>Data</b> is a trade or kline reaching a channel — "is this feed useful". A connection
/// that answers every ping but is subscribed to nothing is alive and useless.
/// </summary>
public sealed class FeedLiveness
{
    private sealed class FeedState
    {
        public long ConnectedAtTicks;
        public long LastFrameAtTicks;
        public long LastDataAtTicks;
        public long Connections;
    }

    private readonly ConcurrentDictionary<string, FeedState> _feeds =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Declare that a feed is supposed to exist, before it has produced anything; otherwise
    /// an exchange that never connects has no entry and the health check passes it by.
    /// </summary>
    public void Expect(string exchange) => _feeds.GetOrAdd(exchange, _ => new FeedState());

    public void RecordConnected(string exchange)
    {
        var s = _feeds.GetOrAdd(exchange, _ => new FeedState());
        Interlocked.Exchange(ref s.ConnectedAtTicks, DateTime.UtcNow.Ticks);
        Interlocked.Exchange(ref s.LastFrameAtTicks, DateTime.UtcNow.Ticks);
        Interlocked.Increment(ref s.Connections);
    }

    /// <summary>Any frame from the venue, control messages included.</summary>
    public void RecordFrame(string exchange)
    {
        var s = _feeds.GetOrAdd(exchange, _ => new FeedState());
        Interlocked.Exchange(ref s.LastFrameAtTicks, DateTime.UtcNow.Ticks);
    }

    /// <summary>A trade or kline that reached a channel.</summary>
    public void RecordData(string exchange)
    {
        var s = _feeds.GetOrAdd(exchange, _ => new FeedState());
        Interlocked.Exchange(ref s.LastDataAtTicks, DateTime.UtcNow.Ticks);
    }

    /// <summary>
    /// How long since this feed last delivered a frame, or null when it has never
    /// connected. Read by the socket watchdog.
    /// </summary>
    public TimeSpan? SinceLastFrame(string exchange)
    {
        if (!_feeds.TryGetValue(exchange, out var s)) return null;

        var ticks = Interlocked.Read(ref s.LastFrameAtTicks);
        return ticks == 0 ? null : DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc);
    }

    public IReadOnlyList<FeedSnapshot> Snapshot()
    {
        var now = DateTime.UtcNow;

        return _feeds.Select(kv =>
        {
            var s = kv.Value;

            return new FeedSnapshot(
                Exchange:       kv.Key,
                SinceConnected: Elapsed(Interlocked.Read(ref s.ConnectedAtTicks), now),
                SinceFrame:     Elapsed(Interlocked.Read(ref s.LastFrameAtTicks), now),
                SinceData:      Elapsed(Interlocked.Read(ref s.LastDataAtTicks), now),
                Connections:    Interlocked.Read(ref s.Connections));
        }).ToList();

        static TimeSpan? Elapsed(long ticks, DateTime now) =>
            ticks == 0 ? null : now - new DateTime(ticks, DateTimeKind.Utc);
    }
}

/// <param name="SinceData">
/// Null means this feed has never produced a trade or a kline — the failure itself, not
/// "quiet lately".
/// </param>
public sealed record FeedSnapshot(
    string    Exchange,
    TimeSpan? SinceConnected,
    TimeSpan? SinceFrame,
    TimeSpan? SinceData,
    long      Connections);
