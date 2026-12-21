using System.Net;
using CryptoDecision.PolymarketService;
using CryptoDecision.PolymarketService.Polymarket;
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

    builder.Services.Configure<PolymarketOptions>(builder.Configuration.GetSection(PolymarketOptions.Section));

    // Fail at startup, not mid-match on the first order.
    var settings = builder.Configuration.GetSection(PolymarketOptions.Section).Get<PolymarketOptions>() ?? new PolymarketOptions();
    settings.Validate();

    // Short timeouts so a hung call cannot stall the scan loop. Compression is required:
    // Gamma answers /events pages over 50 with 406 {"error":"gzip_required"}.
    static void Compressed(IHttpClientBuilder b) =>
        b.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        });

    Compressed(builder.Services.AddHttpClient<GammaClient>(c => c.Timeout = TimeSpan.FromSeconds(20)));
    Compressed(builder.Services.AddHttpClient<ClobClient>(c => c.Timeout = TimeSpan.FromSeconds(20)));
    Compressed(builder.Services.AddHttpClient<DataApiClient>(c => c.Timeout = TimeSpan.FromSeconds(20)));
    Compressed(builder.Services.AddHttpClient<ChainClient>(c => c.Timeout = TimeSpan.FromSeconds(15)));

    builder.Services.AddHostedService<EsportsEntryWorker>();
    builder.Services.AddHostedService<FavouriteLadderWorker>();

    await builder.Build().RunAsync();
    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "PolymarketService terminated unexpectedly");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}
