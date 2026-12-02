namespace CryptoDecision.Shared.Signals;

/// <summary>
/// The 15-minute grid, defined once. It is the identity of a decision (signal_outcomes keys
/// on it) and the test for which bucket is still filling. ProcessorService keeps a deliberate
/// copy in FlowBarAggregationWorker.FloorTo15Minutes; change both together.
/// </summary>
public static class Buckets
{
    /// <summary>Width of one flow bucket. The signal grid, not a tunable.</summary>
    public static readonly TimeSpan Width = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Floors a timestamp onto the grid, dropping seconds and below. Always returns UTC kind,
    /// so Npgsql never treats it as local time.
    /// </summary>
    public static DateTime FloorUtc(DateTime utc) =>
        new(utc.Ticks - utc.Ticks % Width.Ticks, DateTimeKind.Utc);

    /// <summary>
    /// The bucket currently filling. Anything at or after this is partial and must not be
    /// scored: the aggregation worker keeps rewriting it.
    /// </summary>
    public static DateTime OpenBucketUtc(DateTime nowUtc) => FloorUtc(nowUtc);
}
