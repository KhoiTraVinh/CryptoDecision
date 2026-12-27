using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CryptoDecision.IngestionService.Channels;
using CryptoDecision.IngestionService.Configuration;
using CryptoDecision.IngestionService.Models;
using CryptoDecision.IngestionService.Telemetry;
using CryptoDecision.IngestionService.WebSocket;
using Microsoft.Extensions.Options;

namespace CryptoDecision.IngestionService.Bitget;

/// <summary>
/// Bitget v2 public spot "trade" channel. "side" is the taker's side. Needs a plain-text
/// "ping" at least every 30 s; the subscribe snapshot (recent history) is skipped.
/// </summary>
public sealed class BitgetWebSocketClient(
    BitgetTradeChannel tradeChannel,
    IOptions<MarketSubscriptionSettings> subscription,
    FeedLiveness liveness,
    ILogger<BitgetWebSocketClient> logger) : ExchangeWebSocketClient(logger, liveness)
{
    private static readonly byte[] PingMsg = Encoding.UTF8.GetBytes("ping");

    protected override string ExchangeName => "Bitget";

    protected override Uri GetConnectionUri() => new("wss://ws.bitget.com/v2/ws/public");

    protected override void ConfigureWebSocket(ClientWebSocket ws) => ws.Options.KeepAliveInterval = TimeSpan.Zero;

    protected override async Task OnConnectedAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var symbols = subscription.Value.CompactSymbols.ToArray();
        var args    = string.Join(",", symbols.Select(s => $"{{\"instType\":\"SPOT\",\"channel\":\"trade\",\"instId\":\"{s}\"}}"));
        var payload = Encoding.UTF8.GetBytes($"{{\"op\":\"subscribe\",\"args\":[{args}]}}");
        logger.LogInformation("[Bitget] Subscribing to trades: {Symbols}", string.Join(", ", symbols));
        await ws.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    protected override bool UsesAppLevelPing => true;
    protected override TimeSpan PingInterval => TimeSpan.FromSeconds(25);

    protected override async Task SendPingAsync(ClientWebSocket ws, CancellationToken ct) =>
        await ws.SendAsync(PingMsg, WebSocketMessageType.Text, endOfMessage: true, ct);

    protected override async ValueTask ProcessMessageAsync(MemoryStream ms, ClientWebSocket ws, CancellationToken ct)
    {
        if (ms.Length < 8) return;   // "pong"

        var trades = new List<Trade>();
        ms.Position = 0;
        try
        {
            using var doc = JsonDocument.Parse(ms);
            var root = doc.RootElement;
            if (!root.TryGetProperty("action", out var action) || action.GetString() != "update") return;

            var symbol = root.GetProperty("arg").GetProperty("instId").GetString()!.ToUpperInvariant();
            foreach (var t in root.GetProperty("data").EnumerateArray())
            {
                var price = decimal.Parse(t.GetProperty("price").GetString()!, CultureInfo.InvariantCulture);
                var size  = decimal.Parse(t.GetProperty("size").GetString()!,  CultureInfo.InvariantCulture);
                trades.Add(new Trade(
                    Symbol:       symbol,
                    TradeId:      long.Parse(t.GetProperty("tradeId").GetString()!, CultureInfo.InvariantCulture),
                    Price:        price,
                    Quantity:     size,
                    QuoteQty:     price * size,
                    IsBuyerMaker: t.GetProperty("side").GetString() == "sell",
                    TradeTime:    DateTimeOffset.FromUnixTimeMilliseconds(
                                      long.Parse(t.GetProperty("ts").GetString()!, CultureInfo.InvariantCulture))));
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or OverflowException)
        {
            logger.LogWarning(ex, "Bitget: unreadable trade message");
            return;
        }

        foreach (var trade in trades)
        {
            await tradeChannel.Writer.WriteAsync(trade, ct);
            MarkDataReceived();
        }
    }
}
