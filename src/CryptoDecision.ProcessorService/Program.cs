using CryptoDecision.ProcessorService.Health;
using CryptoDecision.ProcessorService.Kafka;
using CryptoDecision.ProcessorService.MarketContext;
using CryptoDecision.ProcessorService.Models;
using CryptoDecision.ProcessorService.Persistence;
using CryptoDecision.ProcessorService.Workers;
using Npgsql;
using Serilog;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = Host.CreateApplicationBuilder(args);

    builder.Services.AddSerilog((svc, cfg) =>
        cfg.ReadFrom.Configuration(builder.Configuration)
           .ReadFrom.Services(svc));

    builder.Services.Configure<ConsumerSettings>(
        builder.Configuration.GetSection(ConsumerSettings.Section));
    builder.Services.Configure<PartitionSettings>(
        builder.Configuration.GetSection(PartitionSettings.Section));
    builder.Services.Configure<FlowBarSettings>(
        builder.Configuration.GetSection(FlowBarSettings.Section));
    builder.Services.Configure<MarketContextSettings>(
        builder.Configuration.GetSection(MarketContextSettings.Section));

    // A missing section would leave Symbols empty and idle the pipeline while healthy.
    builder.Configuration.GetSection(FlowBarSettings.Section).Get<FlowBarSettings>()
        ?.Validate();

    var pgConnStr = builder.Configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres required");

    var ds = new NpgsqlDataSourceBuilder(pgConnStr).Build();
    builder.Services.AddSingleton(ds);

    builder.Services.AddSingleton<DatabaseInitializer>();
    builder.Services.AddSingleton<TradeRepository>();
    builder.Services.AddSingleton<MarketContextRepository>();

    builder.Services.AddHealthChecks()
        .AddCheck<PostgresHealthCheck>("postgres");

    builder.Services.AddSingleton<IMessageDeserializer<TradeBatch>, TradeBatchDeserializer>();
    builder.Services.AddSingleton<IMessageDeserializer<KlineBatch>, KlineBatchDeserializer>();

    builder.Services.AddHostedService<TradeProcessorWorker>();
    builder.Services.AddHostedService<KlineProcessorWorker>();
    builder.Services.AddHostedService<PartitionMaintenanceWorker>();
    builder.Services.AddHostedService<FlowBarAggregationWorker>();
    builder.Services.AddHostedService<MarketContextWorker>();
    builder.Services.AddHostedService<LiquidationStreamWorker>();
    builder.Services.AddHostedService<HealthCheckHttpServer>();

    var host = builder.Build();

    // Schema first, before workers start consuming.
    await host.Services.GetRequiredService<DatabaseInitializer>().InitializeAsync();

    await host.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "ProcessorService crashed on startup");
}
finally
{
    await Log.CloseAndFlushAsync();
}
