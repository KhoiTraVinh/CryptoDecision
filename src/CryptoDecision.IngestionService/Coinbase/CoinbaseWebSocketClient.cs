using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CryptoDecision.IngestionService.Channels;
using CryptoDecision.IngestionService.Models;
using CryptoDecision.IngestionService.Telemetry;
using CryptoDecision.IngestionService.WebSocket;
using Microsoft.Extensions.Options;

namespace CryptoDecision.IngestionService.Coinbase;

/// <summary>
/// Coinbase Exchange public "matches" channel. "side" is the MAKER's side, so a "buy" match
/// means the taker sold. Products are USD-quoted ("SOL-USD") and stored as "SOLUSDT" so they
/// join the other venues' symbol.
/// </summary>
public sealed class CoinbaseWebSocketClient(
    CoinbaseTradeChannel tradeChannel,
    IOptions<CoinbaseSettings> settings,
    FeedLiveness liveness,
    ILogger<CoinbaseWebSocketClient> logger) : ExchangeWebSocketClient(logger, liveness)
{
    protected override string ExchangeName => "Coinbase";

    protected override Uri GetConnectionUri() => new(settings.Value.Url);

    protected override void ConfigureWebSocket(ClientWebSocket ws) =>
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

    protected override async Task OnConnectedAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var products = string.Join(",", settings.Value.Products.Select(p => $"\"{p}\""));
        var payload  = Encoding.UTF8.GetBytes(
            $"{{\"type\":\"subscribe\",\"product_ids\":[{products}],\"channels\":[\"matches\"]}}");
        logger.LogInformation("[Coinbase] Subscribing to matches: {Products}", string.Join(", ", settings.Value.Products));
        await ws.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    protected override async ValueTask ProcessMessageAsync(MemoryStream ms, ClientWebSocket ws, CancellationToken ct)
    {
        ms.Position = 0;
        Trade trade;
        try
        {
            using var doc = JsonDocument.Parse(ms);
            var m = doc.RootElement;
            // "last_match" replays the previous trade on subscribe; only live matches count.
            if (!m.TryGetProperty("type", out var type) || type.GetString() != "match") return;

            var price = decimal.Parse(m.GetProperty("price").GetString()!, CultureInfo.InvariantCulture);
            var size  = decimal.Parse(m.GetProperty("size").GetString()!,  CultureInfo.InvariantCulture);
            trade = new Trade(
                Symbol:       ToSymbol(m.GetProperty("product_id").GetString()!),
                TradeId:      m.GetProperty("trade_id").GetInt64(),
                Price:        price,
                Quantity:     size,
                QuoteQty:     price * size,
                IsBuyerMaker: m.GetProperty("side").GetString() == "buy",
                TradeTime:    DateTimeOffset.Parse(m.GetProperty("time").GetString()!, CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Coinbase: unreadable match message");
            return;
        }

        await tradeChannel.Writer.WriteAsync(trade, ct);
        MarkDataReceived();
    }

    /// <summary>"SOL-USD" -> "SOLUSDT".</summary>
    private static string ToSymbol(string product) =>
        product.Replace("-USD", "USDT", StringComparison.OrdinalIgnoreCase).Replace("-", "").ToUpperInvariant();
}

public sealed class CoinbaseSettings
{
    public const string Section = "Coinbase";
    public string   Url      { get; set; } = "wss://ws-feed.exchange.coinbase.com";
    public string[] Products { get; set; } = [];
}
