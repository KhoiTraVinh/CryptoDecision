using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using CryptoDecision.IngestionService.Binance.Models;
using CryptoDecision.IngestionService.Channels;
using CryptoDecision.IngestionService.Models;
using CryptoDecision.IngestionService.Serialization;
using CryptoDecision.IngestionService.Telemetry;
using CryptoDecision.IngestionService.WebSocket;
using Microsoft.Extensions.Options;

namespace CryptoDecision.IngestionService.Binance;

/// <summary>
/// Binance USD-M futures aggregate trades. Stored under a suffixed symbol (SOLUSDT_PERP) so
/// they can never be summed into the spot volume the HV trigger reads.
/// </summary>
public sealed class BinancePerpWebSocketClient(
    BinancePerpTradeChannel tradeChannel,
    IOptions<BinancePerpSettings> settings,
    FeedLiveness liveness,
    ILogger<BinancePerpWebSocketClient> logger) : ExchangeWebSocketClient(logger, liveness)
{
    protected override string ExchangeName => "BinancePerp";

    protected override Uri GetConnectionUri()
    {
        var cfg = settings.Value;
        return new Uri($"{cfg.BaseUrl}/stream?streams={string.Join("/", cfg.Streams)}");
    }

    protected override void ConfigureWebSocket(ClientWebSocket ws) =>
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

    protected override async ValueTask ProcessMessageAsync(MemoryStream ms, ClientWebSocket ws, CancellationToken ct)
    {
        CombinedStreamMessage? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize(ms, BinanceJsonContext.Default.CombinedStreamMessage);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Failed to deserialize Binance futures message");
            return;
        }

        if (envelope is null || !envelope.Stream.Contains("@aggTrade", StringComparison.OrdinalIgnoreCase)) return;

        var msg = envelope.Data.Deserialize(BinanceJsonContext.Default.BinanceAggTradeMessage);
        if (msg is null) return;

        var price = decimal.Parse(msg.Price,    CultureInfo.InvariantCulture);
        var qty   = decimal.Parse(msg.Quantity, CultureInfo.InvariantCulture);

        await tradeChannel.Writer.WriteAsync(new Trade(
            Symbol:       msg.Symbol.ToUpperInvariant() + settings.Value.SymbolSuffix,
            TradeId:      msg.AggTradeId,
            Price:        price,
            Quantity:     qty,
            QuoteQty:     price * qty,
            IsBuyerMaker: msg.IsBuyerMaker,
            TradeTime:    DateTimeOffset.FromUnixTimeMilliseconds(msg.TradeTime)), ct);
        MarkDataReceived();
    }
}

public sealed class BinancePerpSettings
{
    public const string Section = "BinancePerp";
    // aggTrade lives under /market; the legacy /stream path connects but sends nothing.
    public string   BaseUrl      { get; set; } = "wss://fstream.binance.com/market";
    public string[] Streams      { get; set; } = [];
    public string   SymbolSuffix { get; set; } = "_PERP";
}
