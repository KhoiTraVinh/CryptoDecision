using System.Threading.Channels;
using CryptoDecision.IngestionService.Models;

namespace CryptoDecision.IngestionService.Channels;

/// <summary>
/// Bounded trade buffer between a WebSocket and its Kafka publisher. A full channel blocks
/// the writer, which is the backpressure.
/// </summary>
public class TradeChannel
{
    private readonly Channel<Trade> _channel;

    public TradeChannel(int capacity = 50_000)
    {
        _channel = Channel.CreateBounded<Trade>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false
        });
    }

    public ChannelWriter<Trade>  Writer => _channel.Writer;
    public ChannelReader<Trade>  Reader => _channel.Reader;

    public int PendingCount => _channel.Reader.Count;
}

public sealed class OkxTradeChannel() : TradeChannel(50_000);

public sealed class BybitTradeChannel() : TradeChannel(50_000);

public sealed class BinancePerpTradeChannel() : TradeChannel(50_000);

public sealed class CoinbaseTradeChannel() : TradeChannel(50_000);

public sealed class BitgetTradeChannel() : TradeChannel(50_000);

/// <summary>Bounded kline buffer; klines are low volume, so it is small.</summary>
public sealed class KlineChannel
{
    private readonly Channel<Kline> _channel;

    public KlineChannel(int capacity = 1_000)
    {
        _channel = Channel.CreateBounded<Kline>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false
        });
    }

    public ChannelWriter<Kline>  Writer => _channel.Writer;
    public ChannelReader<Kline>  Reader => _channel.Reader;

    public int PendingCount => _channel.Reader.Count;
}
