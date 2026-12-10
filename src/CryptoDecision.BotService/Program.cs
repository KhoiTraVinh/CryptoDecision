using CryptoDecision.Shared.Bot;
using CryptoDecision.BotService.Bot;
using CryptoDecision.BotService.ClientApi;
using CryptoDecision.BotService.Exchanges;
using CryptoDecision.BotService.Health;
using CryptoDecision.BotService.Infrastructure;
using CryptoDecision.BotService.Research;
using CryptoDecision.BotService.Strategies;
using CryptoDecision.Shared.Signals;
using Npgsql;
using Serilog;

var builder = Host.CreateApplicationBuilder(args);

// ─── Serilog ─────────────────────────────────────────────────────────────────
builder.Services.AddSerilog((_, cfg) =>
    cfg.ReadFrom.Configuration(builder.Configuration)
       .Enrich.FromLogContext()
       .Enrich.WithMachineName()
       .Enrich.WithEnvironmentName());

// ─── PostgreSQL ───────────────────────────────────────────────────────────────
var pgConnStr = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres required");

var ds = new NpgsqlDataSourceBuilder(pgConnStr).Build();
builder.Services.AddSingleton(ds);

// ─── Repositories ─────────────────────────────────────────────────────────────
builder.Services.AddSingleton<IFlowBarRepository, FlowBarRepository>();

builder.Services.AddSingleton<SignalOutcomeRepository>();

// ─── Trading strategies ───────────────────────────────────────────────────────
// bot_config.active_strategies picks which trade; names must be unique.
builder.Services.AddSingleton<FlowStrategyOptions>(sp =>
{
    var options = new FlowStrategyOptions();
    builder.Configuration.GetSection(FlowStrategyOptions.Section).Bind(options);
    return options;
});
builder.Services.AddSingleton<ITradingStrategy, CrossVenueFlowStrategy>();

// ─── Which account is this process? ───────────────────────────────────────────
// One process per account; unset means the operator. A bad value is fatal, since falling
// back to account 1 would trade the operator's funds.
var accountRaw = builder.Configuration["Bot:AccountId"];
var botAccount = BotAccount.Operator;
if (!string.IsNullOrWhiteSpace(accountRaw))
{
    if (!int.TryParse(accountRaw, out var parsedAccountId))
        throw new InvalidOperationException(
            $"Bot__AccountId is '{accountRaw}', which is not a number. It must match a "
          + "bot_config.id — 1 for the operator.");

    if (parsedAccountId <= 0)
        throw new InvalidOperationException(
            $"Bot__AccountId is {parsedAccountId}. It must be a positive bot_config.id. "
          + "There is no fallback, because falling back would mean trading account 1.");

    botAccount = new BotAccount(parsedAccountId);
}
builder.Services.AddSingleton(botAccount);

// ─── Trading Bot ──────────────────────────────────────────────────────────────
builder.Services.AddSingleton<BotStateService>();
builder.Services.AddSingleton<BotRepository>();
builder.Services.AddSingleton<BotConfigRepository>();
builder.Services.AddSingleton<StrategyEvaluator>();
builder.Services.AddHostedService<TradingBotService>();

// ─── Outcome labelling (research, never in the trading path) ─────────────────
builder.Services.AddSingleton<SignalLabelOptions>(sp =>
{
    var options = new SignalLabelOptions();
    builder.Configuration.GetSection(SignalLabelOptions.Section).Bind(options);
    return options;
});
// Writes tables shared by every account, so only the operator's process runs it.
if (botAccount.IsOperator)
    builder.Services.AddHostedService<SignalOutcomeLabeler>();

// ─── Order execution ──────────────────────────────────────────────────────────
// RoutingOrderEngine picks per order: paper_mode can change at runtime and an exit must
// reach the venue its entry used.
var okxOptions = builder.Configuration.GetSection("Okx").Get<OkxOptions>() ?? new OkxOptions();
builder.Services.AddSingleton(okxOptions);

builder.Services.AddHttpClient(OkxSignedClient.HttpClientName, c =>
{
    c.BaseAddress = new Uri(okxOptions.BaseUrl);
    c.Timeout     = TimeSpan.FromSeconds(okxOptions.TimeoutSeconds);
});

builder.Services.AddSingleton<OkxSignedClient>();
builder.Services.AddSingleton<OkxTradingClient>();
builder.Services.AddSingleton<OkxInstrumentCache>();

builder.Services.AddSingleton<PaperOrderEngine>();
builder.Services.AddSingleton<OkxOrderEngine>();
builder.Services.AddSingleton<IOrderEngine, RoutingOrderEngine>();

// ─── Price feeds ──────────────────────────────────────────────────────────────
// Resolved per cycle from bot_config.exchange, so prices come from the book orders fill on.
builder.Services.AddHttpClient("binance-public", c =>
{
    c.BaseAddress = new Uri("https://api.binance.com");
    c.Timeout = TimeSpan.FromSeconds(5);
});
builder.Services.AddSingleton<BinancePriceFeed>();
builder.Services.AddSingleton<OkxPriceFeed>();
builder.Services.AddSingleton<IPriceFeed>(sp => sp.GetRequiredService<BinancePriceFeed>());
builder.Services.AddSingleton<IPriceFeed>(sp => sp.GetRequiredService<OkxPriceFeed>());
builder.Services.AddSingleton<PriceFeedResolver>();

// ─── Health Checks ─────────────────────────────────────────────────────────────
builder.Services.AddHealthChecks()
    .AddNpgSql(pgConnStr, name: "postgres", tags: ["db"])
    .AddCheck<TradingLoopHealthCheck>("trading_loop", tags: ["bot"]);
builder.Services.AddHostedService<HealthCheckHttpServer>();

// ─── Client API: the phone app's endpoint ─────────────────────────────────────
// Off unless ClientApi:Enabled. ClientLinkStore refuses to start without ClientApi__EncryptionKey.
if (builder.Configuration.GetValue("ClientApi:Enabled", false))
{
    builder.Services.AddHttpClient(OkxReadClient.HttpClientName, c =>
    {
        c.BaseAddress = new Uri(okxOptions.BaseUrl);
        c.Timeout     = TimeSpan.FromSeconds(okxOptions.TimeoutSeconds);
    });
    builder.Services.AddSingleton<OkxReadClient>();

    // Some Polymarket endpoints answer 406 without gzip.
    var polyRead = new PolymarketReadSettings();
    builder.Configuration.GetSection(PolymarketReadSettings.Section).Bind(polyRead);
    builder.Services.AddSingleton(polyRead);
    builder.Services.AddHttpClient(PolymarketReadClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15))
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        });
    builder.Services.AddSingleton<PolymarketReadClient>();

    builder.Services.AddSingleton<OkxCredentialVerifier>();
    builder.Services.AddSingleton<ClientLinkStore>();
    builder.Services.AddSingleton<ClientApiQueries>();
    // One process serves every account's handset; the others set ServeHttp=false.
    if (builder.Configuration.GetValue("ClientApi:ServeHttp", true))
        builder.Services.AddHostedService<ClientApiHttpServer>();

    // One instance behind both types, so API handlers invalidate the cache the signer reads.
    builder.Services.AddSingleton<LinkedOkxCredentialSource>();
    builder.Services.AddSingleton<IOkxCredentialSource>(
        sp => sp.GetRequiredService<LinkedOkxCredentialSource>());
}
else
{
    builder.Services.AddSingleton<IOkxCredentialSource, ConfiguredOkxCredentialSource>();
}

var host = builder.Build();

// ─── Startup banner ───────────────────────────────────────────────────────────
var startupLog = host.Services.GetRequiredService<ILogger<Program>>();

var registered = host.Services.GetServices<ITradingStrategy>().ToList();
startupLog.LogWarning(
    "[Startup] {Count} strategy instance(s) registered: [{Names}]. Which of them trade is " +
    "bot_config.active_strategies -- a name missing there is registered and idle, and a name " +
    "there that is missing here logs \"Unknown strategy\" every cycle and trades nothing.",
    registered.Count, string.Join(", ", registered.Select(s => s.Name)));

foreach (var s in registered)
    startupLog.LogWarning("[Startup] {Name}: {Rule}", s.Name, s.DescribeRule());

// Primed before anything asks, so the banner can name the account being traded.
var credentialSource = host.Services.GetRequiredService<IOkxCredentialSource>();
await credentialSource.PrimeAsync(CancellationToken.None);

startupLog.LogWarning(
    "[Startup] This process trades {Account}, signing with {Source}.",
    botAccount, credentialSource.Describe());

var liveRefusal = okxOptions.DescribeRefusal() ?? credentialSource.DescribeRefusal();

if (liveRefusal is not null)
    startupLog.LogInformation(
        "[Startup] Live order placement is DISABLED — {Reason} The bot can only paper trade.",
        liveRefusal);
else
{
    startupLog.LogWarning(
        "[Startup] Live order placement is ARMED on OKX {Mode}. Per-order ceiling ${Cap}. " +
        "Orders are placed whenever bot_config.paper_mode is false.",
        okxOptions.DemoTrading ? "demo trading (simulated funds)" : "REAL FUNDS",
        okxOptions.MaxOrderNotionalUsd);

    // Signed read-only probe so bad credentials surface now, not mid-order. Never fatal.
    try
    {
        var probe  = host.Services.GetRequiredService<OkxTradingClient>();
        var config = await probe.GetAccountConfigAsync(CancellationToken.None);

        startupLog.LogInformation(
            "[Startup] OKX credentials authenticated. Account level {Level}, position mode {PosMode}.",
            config.AccountLevel, config.PosMode);

        if (!config.CanTrade)
            startupLog.LogCritical(
                "[Startup] This OKX API key is READ-ONLY (perm={Perm}). It authenticates and reads " +
                "balances fine, but every order will be refused with code 50123. Enable the Trade " +
                "permission on the key in the OKX API settings, or create one that has it. The bot " +
                "will refuse to start in live mode until then.",
                config.Permissions);

        // Account level 1 is spot-only and cannot hold a swap position.
        if (config.AccountLevel == "1")
            startupLog.LogError(
                "[Startup] OKX account is in Simple mode (acctLv=1), which cannot trade perpetual " +
                "swaps. Switch the account to Single-currency or Multi-currency margin in the OKX " +
                "app, or every order will be refused.");
    }
    catch (OkxApiException ex)
    {
        startupLog.LogCritical(
            "[Startup] OKX rejected the credential check — code {Code}: {Message} {Hint}",
            ex.Code, ex.Message, DescribeAuthFailure(ex.Code, okxOptions.DemoTrading));
    }
    catch (Exception ex)
    {
        startupLog.LogError(ex,
            "[Startup] Could not reach OKX to verify credentials. Trading will retry on demand.");
    }
}

// OKX auth error code -> what the operator has to change.
static string DescribeAuthFailure(string code, bool demoTrading) => code switch
{
    "50101" => demoTrading
        ? "This key was created for live trading, but Okx:DemoTrading is true. Demo trading " +
          "needs an API key created inside OKX's Demo Trading environment — a live key will " +
          "not authenticate there. Either create a demo key, or set OKX_DEMO_TRADING=false."
        : "This key belongs to OKX's demo environment, but Okx:DemoTrading is false. Set " +
          "OKX_DEMO_TRADING=true, or use a live API key.",
    "50102" => "The request timestamp was outside OKX's accepted window. The container clock has " +
               "drifted — check the host clock and Docker's time sync.",
    "50103" => "Request header OK-ACCESS-KEY is missing or empty.",
    "50104" => "Request header OK-ACCESS-PASSPHRASE is missing or empty.",
    "50105" => "Wrong passphrase. This is the phrase chosen when the API key was created, " +
               "not the account login password.",
    "50111" => "Invalid API key.",
    "50113" => "Invalid signature. The key and passphrase may be fine while the secret is wrong " +
               "or truncated — check for a trailing space or newline in the .env value.",
    "50110" => "The caller IP is not on this key's allowlist. Add the host's public IP to the " +
               "key in the OKX API settings, or remove the IP restriction.",
    "50119" => "API key does not exist.",
    "50123" => "This key is read-only. Enable the Trade permission on it in the OKX API settings, " +
               "or create a key that has it.",
    _       => "See the OKX API error code reference for this code.",
};

host.Run();
