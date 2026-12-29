using System.Globalization;
using System.Text.Json;

namespace CryptoDecision.ProcessorService.MarketContext;

/// <summary>USD resting within 10, 50 and 100 basis points of the mid price, on each side.</summary>
public sealed record BookDepth(
    decimal Mid, decimal SpreadBps,
    decimal Bid10, decimal Ask10, decimal Bid50, decimal Ask50, decimal Bid100, decimal Ask100)
{
    /// <summary>From Binance's depth reply: "bids" and "asks" as [price, quantity] strings, best first.</summary>
    public static BookDepth FromBinance(JsonElement root)
    {
        var bids = Levels(root.GetProperty("bids"));
        var asks = Levels(root.GetProperty("asks"));
        if (bids.Count == 0 || asks.Count == 0) throw new InvalidDataException("order book is empty on one side");

        var mid = (bids[0].Price + asks[0].Price) / 2m;
        decimal Bids(decimal bps) => bids.Where(l => l.Price >= mid * (1m - bps / 10_000m)).Sum(l => l.Price * l.Quantity);
        decimal Asks(decimal bps) => asks.Where(l => l.Price <= mid * (1m + bps / 10_000m)).Sum(l => l.Price * l.Quantity);

        return new BookDepth(mid, (asks[0].Price - bids[0].Price) / mid * 10_000m,
            Bids(10), Asks(10), Bids(50), Asks(50), Bids(100), Asks(100));
    }

    private static List<(decimal Price, decimal Quantity)> Levels(JsonElement side) =>
        side.EnumerateArray().Select(l => (Dec(l[0]), Dec(l[1]))).ToList();

    private static decimal Dec(JsonElement e) => decimal.Parse(e.GetString()!, CultureInfo.InvariantCulture);
}
