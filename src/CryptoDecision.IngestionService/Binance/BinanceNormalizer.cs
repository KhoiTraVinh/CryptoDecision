using System.Globalization;
using CryptoDecision.IngestionService.Binance.Models;
using CryptoDecision.IngestionService.Models;
using CryptoDecision.IngestionService.Normalization;

namespace CryptoDecision.IngestionService.Binance;

/// <summary>Binance trade and kline messages to internal models.</summary>
public sealed class BinanceNormalizer : ITradeNormalizer<BinanceTradeMessage>
{
    public Trade Normalize(BinanceTradeMessage msg)
    {
        var price = decimal.Parse(msg.Price,    CultureInfo.InvariantCulture);
        var qty   = decimal.Parse(msg.Quantity, CultureInfo.InvariantCulture);

        return new Trade(
            Symbol:       msg.Symbol.ToUpperInvariant(),
            TradeId:      msg.TradeId,
            Price:        price,
            Quantity:     qty,
            QuoteQty:     price * qty,
            IsBuyerMaker: msg.IsBuyerMaker,
            TradeTime:    DateTimeOffset.FromUnixTimeMilliseconds(msg.TradeTime)
        );
    }

    public Kline NormalizeKline(BinanceKlineMessage msg)
    {
        var k = msg.Kline;
        return new Kline(
            Symbol:        msg.Symbol.ToUpperInvariant(),
            OpenTime:      DateTimeOffset.FromUnixTimeMilliseconds(k.OpenTime),
            CloseTime:     DateTimeOffset.FromUnixTimeMilliseconds(k.CloseTime),
            Open:          decimal.Parse(k.Open,        CultureInfo.InvariantCulture),
            High:          decimal.Parse(k.High,        CultureInfo.InvariantCulture),
            Low:           decimal.Parse(k.Low,         CultureInfo.InvariantCulture),
            Close:         decimal.Parse(k.Close,       CultureInfo.InvariantCulture),
            Volume:        decimal.Parse(k.Volume,      CultureInfo.InvariantCulture),
            QuoteVolume:   decimal.Parse(k.QuoteVolume, CultureInfo.InvariantCulture),
            NumberOfTrades: k.NumberOfTrades,
            IsClosed:      k.IsClosed
        );
    }
}
