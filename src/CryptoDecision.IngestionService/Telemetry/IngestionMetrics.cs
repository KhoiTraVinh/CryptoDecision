using System.Diagnostics.Metrics;

namespace CryptoDecision.IngestionService.Telemetry;

/// <summary>Ingestion counters and histograms, exported via the OTel meter <see cref="MeterName"/>.</summary>
public sealed class IngestionMetrics : IDisposable
{
    public static readonly string MeterName = "CryptoDecision.Ingestion";

    private readonly Meter _meter;

    public readonly Counter<long> TradesIngested;

    public readonly Histogram<double> BatchSize;

    public IngestionMetrics()
    {
        _meter         = new Meter(MeterName, "1.0.0");
        TradesIngested = _meter.CreateCounter<long>(
            "trades_ingested_total",
            unit:        "trades",
            description: "Total number of trades ingested per exchange and symbol");
        BatchSize      = _meter.CreateHistogram<double>(
            "trades_batch_size",
            unit:        "trades",
            description: "Number of trades per Kafka batch flush");
    }

    /// <summary>Registers a gauge read on each scrape. Call once per channel.</summary>
    public void RegisterChannelDepth(string channelName, Func<int> getDepth)
    {
        _meter.CreateObservableGauge<int>(
            $"channel_depth_{channelName}",
            observeValue:  getDepth,
            unit:          "trades",
            description:   $"Number of pending items in the {channelName} channel");
    }

    public void Dispose() => _meter.Dispose();
}
