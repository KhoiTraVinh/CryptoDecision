using System.Collections.Concurrent;

namespace CryptoDecision.IngestionService.Telemetry;

/// <summary>
/// Per-feed clocks that tell a dead feed from a quiet market. Frames (any traffic) detect a
/// half-open socket; data (a trade or kline reaching a channel) detects a live socket subscribed to nothing.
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

    /// <summary>Registers a feed up front, so one that never connects still fails the health check.</summary>
    public void Expect(string exchange) => _feeds.GetOrAdd(exchange, _ => new FeedState());

    public void RecordConnected(string exchange)
    {
        var s = _feeds.GetOrAdd(exchange, _ => new FeedState());
        Interlocked.Exchange(ref s.ConnectedAtTicks, DateTime.UtcNow.Ticks);
        Interlocked.Exchange(ref s.LastFrameAtTicks, DateTime.UtcNow.Ticks);
        Interlocked.Increment(ref s.Connections);
    }

    public void RecordFrame(string exchange)
    {
        var s = _feeds.GetOrAdd(exchange, _ => new FeedState());
        Interlocked.Exchange(ref s.LastFrameAtTicks, DateTime.UtcNow.Ticks);
    }

    public void RecordData(string exchange)
    {
        var s = _feeds.GetOrAdd(exchange, _ => new FeedState());
        Interlocked.Exchange(ref s.LastDataAtTicks, DateTime.UtcNow.Ticks);
    }

    /// <summary>Time since the last frame, or null if the feed never connected.</summary>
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
                SinceData:      Elapsed(Interlocked.Read(ref s.LastDataAtTicks), now),
                Connections:    Interlocked.Read(ref s.Connections));
        }).ToList();

        static TimeSpan? Elapsed(long ticks, DateTime now) =>
            ticks == 0 ? null : now - new DateTime(ticks, DateTimeKind.Utc);
    }
}

/// <param name="SinceData">Null means the feed has never produced data.</param>
public sealed record FeedSnapshot(
    string    Exchange,
    TimeSpan? SinceConnected,
    TimeSpan? SinceData,
    long      Connections);
