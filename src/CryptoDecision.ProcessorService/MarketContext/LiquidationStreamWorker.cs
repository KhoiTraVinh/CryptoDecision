using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CryptoDecision.ProcessorService.MarketContext;

/// <summary>
/// Liquidations from Bybit and Binance, which publish them only over WebSocket (OKX is polled by
/// <see cref="MarketContextWorker"/>). What happens while a socket is down is lost.
/// </summary>
public sealed class LiquidationStreamWorker(
    MarketContextRepository repository,
    IOptions<MarketContextSettings> settings,
    ILogger<LiquidationStreamWorker> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken ct)
    {
        var symbols = settings.Value.Coins.Select(c => c + "USDT").ToArray();
        if (symbols.Length == 0) return Task.CompletedTask;

        var topics  = string.Join(",", symbols.Select(s => $"\"allLiquidation.{s}\""));
        var streams = string.Join("/", symbols.Select(s => s.ToLowerInvariant() + "@forceOrder"));

        return Task.WhenAll(
            RunAsync("BYBIT_PERP", new Uri("wss://stream.bybit.com/v5/public/linear"),
                $$"""{"op":"subscribe","args":[{{topics}}]}""", """{"op":"ping"}""", FromBybit, ct),
            // Under /market like aggTrade: the legacy path connects but sends nothing.
            RunAsync("BINANCE_PERP", new Uri($"wss://fstream.binance.com/market/stream?streams={streams}"),
                null, null, FromBinance, ct));
    }

    private async Task RunAsync(
        string exchange, Uri uri, string? subscribe, string? ping,
        Func<JsonElement, IEnumerable<Liquidation>> parse, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var ws = new ClientWebSocket();
                // Hours can pass without a liquidation, so silence proves nothing; an unanswered ping does.
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                ws.Options.KeepAliveTimeout  = TimeSpan.FromSeconds(20);
                await ws.ConnectAsync(uri, ct);
                if (subscribe is not null) await SendAsync(ws, subscribe, ct);
                logger.LogInformation("{Exchange} liquidation stream connected", exchange);

                using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var pings = ping is null ? Task.CompletedTask : PingAsync(ws, ping, connection.Token);
                try { await ReceiveAsync(exchange, ws, parse, ct); }
                finally
                {
                    await connection.CancelAsync();
                    await pings;
                }
                logger.LogWarning("{Exchange} liquidation stream closed by the server; reconnecting", exchange);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogWarning("{Exchange} liquidation stream lost, reconnecting in 15 s: {Error}", exchange, ex.Message);
            }

            try { await Task.Delay(TimeSpan.FromSeconds(15), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task ReceiveAsync(
        string exchange, ClientWebSocket ws, Func<JsonElement, IEnumerable<Liquidation>> parse, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();

        while (true)
        {
            message.SetLength(0);
            WebSocketReceiveResult part;
            do
            {
                part = await ws.ReceiveAsync(buffer, ct);
                if (part.MessageType == WebSocketMessageType.Close) return;
                message.Write(buffer, 0, part.Count);
            }
            while (!part.EndOfMessage);

            try
            {
                using var doc = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                if (doc.RootElement.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.False)
                    logger.LogWarning("{Exchange} refused the liquidation subscription: {Reply}", exchange, doc.RootElement.GetRawText());

                await repository.InsertAsync(parse(doc.RootElement).ToList(), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad message or a database hiccup is not worth the connection.
                logger.LogWarning("{Exchange} liquidation not stored: {Error}", exchange, ex.Message);
            }
        }
    }

    private static async Task PingAsync(ClientWebSocket ws, string ping, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(ct)) await SendAsync(ws, ping, ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }   // the receive loop reports it
    }

    private static ValueTask SendAsync(ClientWebSocket ws, string text, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(), WebSocketMessageType.Text, endOfMessage: true, ct);

    /// <summary>"S" is the side of the position closed: Buy = a long.</summary>
    private static IEnumerable<Liquidation> FromBybit(JsonElement root)
    {
        if (!root.TryGetProperty("topic", out var topic) || !topic.GetString()!.StartsWith("allLiquidation.", StringComparison.Ordinal)) yield break;

        foreach (var l in root.GetProperty("data").EnumerateArray())
            yield return new Liquidation(l.GetProperty("s").GetString()!, "BYBIT_PERP",
                DateTimeOffset.FromUnixTimeMilliseconds(l.GetProperty("T").GetInt64()),
                l.GetProperty("S").GetString() == "Buy" ? "LONG" : "SHORT", Dec(l, "p"), Dec(l, "v"));
    }

    /// <summary>"S" is the side of the closing order: SELL closes a long. "ap" and "z" are what was filled.</summary>
    private static IEnumerable<Liquidation> FromBinance(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || !data.TryGetProperty("o", out var o)) yield break;

        yield return new Liquidation(o.GetProperty("s").GetString()!, "BINANCE_PERP",
            DateTimeOffset.FromUnixTimeMilliseconds(o.GetProperty("T").GetInt64()),
            o.GetProperty("S").GetString() == "SELL" ? "LONG" : "SHORT", Dec(o, "ap"), Dec(o, "z"));
    }

    private static decimal Dec(JsonElement e, string name) =>
        decimal.Parse(e.GetProperty(name).GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture);
}
