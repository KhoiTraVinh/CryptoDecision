using CryptoDecision.IngestionService.Binance;
using CryptoDecision.IngestionService.Channels;

namespace CryptoDecision.IngestionService.Workers;

/// <summary>Runs the Binance WebSocket, logs channel depth every 30s, completes channels on shutdown.</summary>
public sealed class BinanceIngestionWorker(
    BinanceWebSocketClient wsClient,
    TradeChannel tradeChannel,
    KlineChannel klineChannel,
    ILogger<BinanceIngestionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("BinanceIngestionWorker starting");

        var metricsTask = ReportMetricsAsync(stoppingToken);
        var wsTask      = wsClient.RunAsync(stoppingToken);

        await Task.WhenAll(wsTask, metricsTask);

        // Lets the downstream publishers drain and exit.
        tradeChannel.Writer.TryComplete();
        klineChannel.Writer.TryComplete();

        logger.LogInformation("BinanceIngestionWorker stopped");
    }

    private async Task ReportMetricsAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (!ct.IsCancellationRequested && await timer.WaitForNextTickAsync(ct))
        {
            logger.LogInformation(
                "Channel depth — trades: {TradePending}, klines: {KlinePending}",
                tradeChannel.PendingCount,
                klineChannel.PendingCount);
        }
    }
}
