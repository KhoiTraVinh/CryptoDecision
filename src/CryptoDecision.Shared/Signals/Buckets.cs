namespace CryptoDecision.Shared.Signals;

/// <summary>
/// The 15-minute decision grid. FlowBarAggregationWorker.FloorTo15Minutes is a deliberate
/// copy; change both together.
/// </summary>
public static class Buckets
{
    /// <summary>Width of one flow bucket; not a tunable.</summary>
    public static readonly TimeSpan Width = TimeSpan.FromMinutes(15);

    /// <summary>Floors a timestamp onto the grid; UTC kind so Npgsql never treats it as local.</summary>
    public static DateTime FloorUtc(DateTime utc) =>
        new(utc.Ticks - utc.Ticks % Width.Ticks, DateTimeKind.Utc);

    /// <summary>The bucket still filling; anything at or after it is partial and must not be scored.</summary>
    public static DateTime OpenBucketUtc(DateTime nowUtc) => FloorUtc(nowUtc);
}
