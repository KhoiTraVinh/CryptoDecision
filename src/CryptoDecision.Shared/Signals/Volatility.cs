namespace CryptoDecision.Shared.Signals;

/// <summary>One OHLC candle, as in klines_1m.</summary>
public sealed record Candle(
    DateTime OpenTime,
    decimal  Open,
    decimal  High,
    decimal  Low,
    decimal  Close);

/// <summary>Realised volatility over a candle series.</summary>
/// <param name="AtrPct">Typical true range over the lookback, as a percentage of the last close.</param>
public sealed record VolatilityRead(double AtrPct, int Samples)
{
    public bool IsUsable => Samples > 0 && AtrPct > 0.0;
}

/// <summary>True-range volatility, used to size stops against the market rather than a fixed percentage.</summary>
public static class Volatility
{
    /// <summary>
    /// Typical true range over the candles (oldest first), measured on bars of
    /// <paramref name="barMinutes"/> resampled from the input.
    ///
    /// The bar must match the holding period: per-minute ranges say nothing about how far
    /// price wanders over hours. The median, not the mean, so one violent bar cannot widen
    /// every stop for the next day.
    /// </summary>
    /// <param name="candles">1-minute candles, oldest first.</param>
    /// <param name="barMinutes">Bar size to resample onto. 1 measures the input as given.</param>
    public static VolatilityRead Measure(IReadOnlyList<Candle> candles, int barMinutes = 15)
    {
        var bars = barMinutes <= 1 ? candles : Resample(candles, barMinutes);

        if (bars.Count < 3)
            return new VolatilityRead(0.0, bars.Count);

        var last = bars[^1].Close;
        if (last <= 0m) return new VolatilityRead(0.0, bars.Count);

        var ranges = new List<double>(bars.Count - 1);

        for (var i = 1; i < bars.Count; i++)
        {
            var c         = bars[i];
            var prevClose = bars[i - 1].Close;

            // True range includes the gap from the previous close, which is where an
            // intrabar stop actually gets hit.
            ranges.Add(Math.Max(
                (double)(c.High - c.Low),
                Math.Max(
                    Math.Abs((double)(c.High - prevClose)),
                    Math.Abs((double)(c.Low  - prevClose)))));
        }

        var typical = Median(ranges);
        var atrPct  = typical / (double)last * 100.0;

        return new VolatilityRead(atrPct, bars.Count);
    }

    /// <summary>
    /// Aggregates 1-minute candles onto a coarser epoch-aligned grid, so every reader agrees
    /// where bar boundaries fall. The incomplete trailing bar is kept; callers that need only
    /// closed bars must drop it themselves.
    /// </summary>
    internal static List<Candle> Resample(IReadOnlyList<Candle> candles, int barMinutes)
    {
        var bars = new List<Candle>();
        if (candles.Count == 0) return bars;

        var width = TimeSpan.FromMinutes(Math.Max(1, barMinutes)).Ticks;

        DateTime bucket = default;
        decimal open = 0m, high = 0m, low = 0m, close = 0m;
        var started = false;

        foreach (var c in candles)
        {
            var start = new DateTime(c.OpenTime.Ticks - c.OpenTime.Ticks % width, c.OpenTime.Kind);

            if (!started || start != bucket)
            {
                if (started) bars.Add(new Candle(bucket, open, high, low, close));

                bucket  = start;
                open    = c.Open;
                high    = c.High;
                low     = c.Low;
                started = true;
            }
            else
            {
                if (c.High > high) high = c.High;
                if (c.Low  < low)  low  = c.Low;
            }

            close = c.Close;
        }

        if (started) bars.Add(new Candle(bucket, open, high, low, close));

        return bars;
    }

    private static double Median(List<double> values)
    {
        if (values.Count == 0) return 0.0;

        var sorted = values.ToArray();
        Array.Sort(sorted);

        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1
            ? sorted[mid]
            : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }
}

/// <summary>Where the stop and the target go for one entry.</summary>
/// <param name="StopPct">Adverse move that closes the position, as a fraction.</param>
/// <param name="TargetPct">Favourable move that closes it, as a fraction.</param>
/// <param name="RewardRisk">Net-of-fees win divided by net-of-fees loss.</param>
public sealed record StopGeometry(
    decimal StopPct,
    decimal TargetPct,
    decimal StopPrice,
    decimal TargetPrice,
    double  AtrPctUsed,
    decimal RewardRisk,
    string  Basis)
{
    /// <summary>
    /// Re-anchors the same distances onto the actual fill price. The percentages are the
    /// decision; the prices follow the real fill, which can differ from the signal price.
    /// </summary>
    public StopGeometry RebaseTo(decimal entryPrice, string side)
    {
        if (entryPrice <= 0m) return this;

        var isLong = string.Equals(side, "LONG", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(side, "BUY",  StringComparison.OrdinalIgnoreCase);

        return this with
        {
            StopPrice = isLong
                ? entryPrice * (1m - StopPct)
                : entryPrice * (1m + StopPct),
            TargetPrice = isLong
                ? entryPrice * (1m + TargetPct)
                : entryPrice * (1m - TargetPct),
            Basis = $"{Basis}, rebased to fill {entryPrice}",
        };
    }
}

/// <summary>
/// Volatility-scaled stop and target placement. The stop is a multiple of ATR, floored so it
/// sits outside both the fee band and the market's noise; the target is a multiple of the
/// stop, so reward:risk is a property of the configuration. When risk must come down, the
/// answer is a smaller position, not a tighter stop.
/// </summary>
public static class VolatilityStops
{
    /// <summary>
    /// Smallest stop ever returned, as a multiple of the round-trip fee. Inside the fee band a
    /// stop exits on cost rather than on price.
    /// </summary>
    public const decimal MinStopAsFeeMultiple = 4m;

    /// <summary>Stop at a multiple of ATR, target at a multiple of the stop.</summary>
    public static StopGeometry Resolve(
        decimal entryPrice,
        string  side,
        VolatilityRead volatility,
        decimal roundTripFeeRate,
        double  stopAtrMultiple   = 1.5,
        double  targetRiskMultiple = 2.0,
        decimal? maxStopPct       = null,
        decimal? minStopPct       = null)
    {
        if (entryPrice <= 0m)
            throw new ArgumentOutOfRangeException(
                nameof(entryPrice), entryPrice, "Entry price must be positive.");

        var basis = "atr";

        // With no volatility reading, fall back to the fee floor rather than a literal.
        var atrPct = volatility.IsUsable ? volatility.AtrPct : 0.0;
        if (!volatility.IsUsable) basis = "fee-floor (no volatility reading)";

        var stopPct = (decimal)(atrPct * stopAtrMultiple) / 100m;

        // Two floors kept apart (fees vs market noise) so the log says which one binds.
        var feeFloor   = roundTripFeeRate * MinStopAsFeeMultiple;
        var noiseFloor = minStopPct ?? 0m;
        var floor      = Math.Max(feeFloor, noiseFloor);

        if (stopPct < floor)
        {
            stopPct = floor;
            basis   = floor == noiseFloor && noiseFloor > feeFloor
                ? $"{basis}, raised to the {floor:P2} noise floor"
                : $"{basis}, raised to fee floor";
        }

        // A cap can put the stop inside the market's movement; sizing down is the better lever.
        if (maxStopPct is { } cap && stopPct > cap)
        {
            stopPct = cap;
            basis   = $"{basis}, capped at {cap:P2}";
        }

        var targetPct = stopPct * (decimal)targetRiskMultiple;

        var isLong = string.Equals(side, "LONG", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(side, "BUY",  StringComparison.OrdinalIgnoreCase);

        var stopPrice = isLong
            ? entryPrice * (1m - stopPct)
            : entryPrice * (1m + stopPct);

        var targetPrice = isLong
            ? entryPrice * (1m + targetPct)
            : entryPrice * (1m - targetPct);

        var netWin  = targetPct - roundTripFeeRate;
        var netLoss = stopPct   + roundTripFeeRate;

        return new StopGeometry(
            StopPct:     stopPct,
            TargetPct:   targetPct,
            StopPrice:   stopPrice,
            TargetPrice: targetPrice,
            AtrPctUsed:  atrPct,
            RewardRisk:  netLoss > 0m ? netWin / netLoss : 0m,
            Basis:       basis);
    }
}
