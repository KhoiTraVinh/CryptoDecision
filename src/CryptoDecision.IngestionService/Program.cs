using System.Diagnostics;
using CryptoDecision.IngestionService.Binance;
using CryptoDecision.IngestionService.Bybit;
using CryptoDecision.IngestionService.Bitget;
using CryptoDecision.IngestionService.Coinbase;
using CryptoDecision.IngestionService.Channels;
using CryptoDecision.IngestionService.Configuration;
using CryptoDecision.IngestionService.Health;
using CryptoDecision.IngestionService.Kafka;
using CryptoDecision.IngestionService.OKX;
using CryptoDecision.IngestionService.Telemetry;
using CryptoDecision.IngestionService.Workers;
using Serilog;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = Host.CreateApplicationBuilder(args);

    builder.Services.AddSerilog((services, cfg) =>
        cfg.ReadFrom.Configuration(builder.Configuration)
           .ReadFrom.Services(services)
           .Enrich.FromLogContext()
           .Enrich.WithMachineName()
           .Enrich.WithEnvironmentName());

    builder.Services.Configure<CoinbaseSettings>(
        builder.Configuration.GetSection(CoinbaseSettings.Section));
    builder.Services.Configure<BinancePerpSettings>(
        builder.Configuration.GetSection(BinancePerpSettings.Section));
    builder.Services.Configure<BinanceSettings>(
        builder.Configuration.GetSection(BinanceSettings.Section));
    builder.Services.Configure<KafkaProducerSettings>(
        builder.Configuration.GetSection(KafkaProducerSettings.Section));
    builder.Services.Configure<MarketSubscriptionSettings>(
        builder.Configuration.GetSection(MarketSubscriptionSettings.Section));

    // Fail at startup rather than run healthy with nothing subscribed.
    var subscription = builder.Configuration
        .GetSection(MarketSubscriptionSettings.Section)
        .Get<MarketSubscriptionSettings>() ?? new MarketSubscriptionSettings();
    subscription.Validate();
    Log.Information("Market subscription: {Pairs}", string.Join(", ", subscription.Pairs));
    builder.Services.Configure<BatchSettings>(
        builder.Configuration.GetSection(BatchSettings.Section));

    builder.Services.AddSingleton<TradeChannel>();
    builder.Services.AddSingleton<KlineChannel>();
    builder.Services.AddSingleton<OkxTradeChannel>();
    builder.Services.AddSingleton<BybitTradeChannel>();

    builder.Services.AddSingleton(new ActivitySource("CryptoDecision.Ingestion"));
    builder.Services.AddSingleton<FeedLiveness>();

    builder.Services.AddSingleton<IngestionMetrics>(sp =>
    {
        var m = new IngestionMetrics();
        m.RegisterChannelDepth("trades", () => sp.GetRequiredService<TradeChannel>().PendingCount);
        m.RegisterChannelDepth("klines", () => sp.GetRequiredService<KlineChannel>().PendingCount);
        return m;
    });

    builder.Services.AddSingleton<KafkaProducerService>();

    builder.Services.AddSingleton<BinanceNormalizer>();
    builder.Services.AddSingleton<OkxNormalizer>();
    builder.Services.AddSingleton<BybitNormalizer>();

    builder.Services.AddSingleton<BinanceWebSocketClient>();
    builder.Services.AddSingleton<OkxWebSocketClient>();
    builder.Services.AddSingleton<BybitWebSocketClient>();
    builder.Services.AddSingleton<BinancePerpTradeChannel>();
    builder.Services.AddSingleton<BinancePerpWebSocketClient>();
    builder.Services.AddSingleton<CoinbaseTradeChannel>();
    builder.Services.AddSingleton<CoinbaseWebSocketClient>();
    builder.Services.AddSingleton<BitgetTradeChannel>();
    builder.Services.AddSingleton<BitgetWebSocketClient>();

    // Per venue: WebSocket -> channel -> Kafka publisher.
    builder.Services.AddHostedService<BinanceIngestionWorker>();
    builder.Services.AddHostedService<KafkaBatchPublisherWorker>();
    builder.Services.AddHostedService<KlinePublisherWorker>();

    builder.Services.AddHostedService<OkxIngestionWorker>();
    builder.Services.AddHostedService<OkxKafkaBatchPublisherWorker>();

    builder.Services.AddHostedService<BybitIngestionWorker>();
    builder.Services.AddHostedService<BybitKafkaBatchPublisherWorker>();

    // Binance futures, logged as perp/spot with each entry: stored as SOLUSDT_PERP, never summed into spot.
    builder.Services.AddHostedService<BinancePerpIngestionWorker>();
    builder.Services.AddHostedService<BinancePerpKafkaBatchPublisherWorker>();

    builder.Services.AddHostedService<CoinbaseIngestionWorker>();
    builder.Services.AddHostedService<CoinbaseKafkaBatchPublisherWorker>();

    builder.Services.AddHostedService<BitgetIngestionWorker>();
    builder.Services.AddHostedService<BitgetKafkaBatchPublisherWorker>();

    // Opposite failure modes: "channels" catches Kafka falling behind, "feeds" catches a
    // socket delivering nothing (which leaves the channels empty).
    builder.Services.AddHealthChecks()
        .AddCheck<ChannelHealthCheck>("channels")
        .AddCheck<FeedLivenessHealthCheck>("feeds");

    builder.Services.AddHostedService<HealthCheckHttpServer>();

    var host = builder.Build();
    await host.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "IngestionService crashed on startup");
}
finally
{
    await Log.CloseAndFlushAsync();
}
