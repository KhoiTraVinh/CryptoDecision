using System.Diagnostics;
using CryptoDecision.ProcessorService.Health;
using CryptoDecision.ProcessorService.Kafka;
using CryptoDecision.ProcessorService.Models;
using CryptoDecision.ProcessorService.Persistence;
using CryptoDecision.ProcessorService.Telemetry;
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
           .ReadFrom.Services(svc)
           .Enrich.FromLogContext()
           .Enrich.WithMachineName());

    builder.Services.Configure<ConsumerSettings>(
        builder.Configuration.GetSection(ConsumerSettings.Section));
    builder.Services.Configure<PartitionSettings>(
        builder.Configuration.GetSection(PartitionSettings.Section));
    builder.Services.Configure<FlowBarSettings>(
        builder.Configuration.GetSection(FlowBarSettings.Section));

    // A missing section would leave Symbols empty and idle the pipeline while healthy.
    builder.Configuration.GetSection(FlowBarSettings.Section).Get<FlowBarSettings>()
        ?.Validate();

    var pgConnStr = builder.Configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres required");

    var ds = new NpgsqlDataSourceBuilder(pgConnStr).Build();
    builder.Services.AddSingleton(ds);

    builder.Services.AddSingleton(new ActivitySource("CryptoDecision.Processor"));
    builder.Services.AddSingleton<ProcessorMetrics>();

    builder.Services.AddSingleton<DatabaseInitializer>();
    builder.Services.AddSingleton<TradeRepository>();

    builder.Services.AddHealthChecks()
        .AddCheck<PostgresHealthCheck>("postgres");

    builder.Services.AddSingleton<IMessageDeserializer<TradeBatch>, TradeBatchDeserializer>();
    builder.Services.AddSingleton<IMessageDeserializer<KlineBatch>, KlineBatchDeserializer>();

    builder.Services.AddHostedService<TradeProcessorWorker>();
    builder.Services.AddHostedService<KlineProcessorWorker>();
    builder.Services.AddHostedService<PartitionMaintenanceWorker>();
    builder.Services.AddHostedService<FlowBarAggregationWorker>();
    builder.Services.AddHostedService<HealthCheckHttpServer>();

    var host = builder.Build();

    // Schema first, before workers start consuming.
    using (var scope = host.Services.CreateScope())
    {
        var init = scope.ServiceProvider.GetRequiredService<DatabaseInitializer>();
        await init.InitializeAsync();
    }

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
