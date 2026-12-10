using System.Globalization;
using System.Text.Json.Serialization;

namespace CryptoDecision.BotService.Exchanges;

// OKX v5 response shapes. Numbers arrive as strings and may be "" (binding to decimal would
// throw), so they stay strings and are read through OkxNum.

/// <summary>Tolerant parsing for OKX's string-encoded numbers.</summary>
internal static class OkxNum
{
    /// <summary>Empty or absent reads as zero.</summary>
    public static decimal Parse(string? raw)
        => decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0m;

    /// <summary>Empty or absent reads as null.</summary>
    public static decimal? ParseOrNull(string? raw)
        => decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>Invariant plain notation; OKX rejects comma separators and exponents.</summary>
    public static string Format(decimal value)
        => value.ToString("0.############################", CultureInfo.InvariantCulture);
}

/// <summary>Trading rules for one instrument.</summary>
public sealed record OkxInstrument(
    [property: JsonPropertyName("instId")]    string  InstId,
    [property: JsonPropertyName("baseCcy")]   string? BaseCcyRaw,
    [property: JsonPropertyName("quoteCcy")]  string? QuoteCcyRaw,
    [property: JsonPropertyName("settleCcy")] string? SettleCcy,
    [property: JsonPropertyName("ctVal")]     string? CtValRaw,
    [property: JsonPropertyName("ctValCcy")]  string? CtValCcy,
    [property: JsonPropertyName("lotSz")]     string? LotSzRaw,
    [property: JsonPropertyName("minSz")]     string? MinSzRaw,
    [property: JsonPropertyName("tickSz")]    string? TickSzRaw,
    [property: JsonPropertyName("state")]     string? State
)
{
    /// <summary>Size increment, in contracts.</summary>
    public decimal LotSize  => OkxNum.Parse(LotSzRaw);
    /// <summary>Smallest order, in contracts.</summary>
    public decimal MinSize  => OkxNum.Parse(MinSzRaw);
    public decimal TickSize => OkxNum.Parse(TickSzRaw);
    public bool    IsLive   => string.Equals(State, "live", StringComparison.OrdinalIgnoreCase);

    /// <summary>SWAP instruments leave baseCcy empty, hence the ctValCcy / instId fallbacks.</summary>
    public string BaseCcy => !string.IsNullOrWhiteSpace(BaseCcyRaw)
        ? BaseCcyRaw!
        : !string.IsNullOrWhiteSpace(CtValCcy) ? CtValCcy!
        : InstId.Split('-') is { Length: > 0 } parts ? parts[0] : InstId;

    /// <summary>Quote and settle currency: USDT for linear perps.</summary>
    public string QuoteCcy => !string.IsNullOrWhiteSpace(QuoteCcyRaw)
        ? QuoteCcyRaw!
        : !string.IsNullOrWhiteSpace(SettleCcy) ? SettleCcy!
        : InstId.Split('-') is { Length: > 1 } parts ? parts[1] : "USDT";

    /// <summary>Base units per contract (0.01 BTC for BTC-USDT-SWAP); 1 for spot.</summary>
    public decimal ContractValue => OkxNum.Parse(CtValRaw) is var v && v > 0m ? v : 1m;
}

/// <summary>Account config. Hedge mode ("long_short_mode") requires posSide; net mode rejects it.</summary>
public sealed record OkxAccountConfig(
    [property: JsonPropertyName("posMode")] string? PosMode,
    [property: JsonPropertyName("acctLv")]  string? AccountLevel,
    [property: JsonPropertyName("perm")]    string? Permissions
)
{
    public bool IsHedgeMode =>
        string.Equals(PosMode, "long_short_mode", StringComparison.OrdinalIgnoreCase);

    /// <summary>A read-only key passes every read and fails only at the first order.</summary>
    public bool CanTrade =>
        Permissions is not null
        && Permissions.Split(',').Any(p => p.Trim().Equals("trade", StringComparison.OrdinalIgnoreCase));
}

/// <summary>What set-leverage echoes back.</summary>
public sealed record OkxLeverageAck(
    [property: JsonPropertyName("instId")]  string? InstId,
    [property: JsonPropertyName("lever")]   string? LeverRaw,
    [property: JsonPropertyName("mgnMode")] string? MarginMode,
    [property: JsonPropertyName("posSide")] string? PosSide
);

/// <summary>An open position as the exchange sees it: the source of truth.</summary>
public sealed record OkxPosition(
    [property: JsonPropertyName("instId")]  string? InstId,
    [property: JsonPropertyName("posSide")] string? PosSide,
    [property: JsonPropertyName("pos")]     string? PosRaw,
    [property: JsonPropertyName("avgPx")]   string? AvgPxRaw,
    [property: JsonPropertyName("lever")]   string? LeverRaw
)
{
    /// <summary>Signed contract count: positive long, negative short, zero flat.</summary>
    public decimal Contracts => OkxNum.Parse(PosRaw);
    public decimal AbsContracts => Math.Abs(Contracts);
    public bool IsFlat => AbsContracts <= 0m;
}

/// <summary>Order acknowledgement. <see cref="SCode"/> is the per-order result, independent of the envelope.</summary>
public sealed record OkxOrderAck(
    [property: JsonPropertyName("ordId")]   string? OrdId,
    [property: JsonPropertyName("clOrdId")] string? ClOrdId,
    [property: JsonPropertyName("sCode")]   string? SCode,
    [property: JsonPropertyName("sMsg")]    string? SMsg
)
{
    public bool Accepted => SCode is null or "" or "0";
}

/// <summary>An order as the exchange sees it: the only trustworthy fill price and fee.</summary>
public sealed record OkxOrderDetail(
    [property: JsonPropertyName("ordId")]     string? OrdId,
    [property: JsonPropertyName("instId")]    string? InstId,
    [property: JsonPropertyName("side")]      string? Side,
    [property: JsonPropertyName("state")]     string? State,
    [property: JsonPropertyName("sz")]        string? SzRaw,
    [property: JsonPropertyName("accFillSz")] string? AccFillSzRaw,
    [property: JsonPropertyName("avgPx")]     string? AvgPxRaw,
    [property: JsonPropertyName("fee")]       string? FeeRaw,
    [property: JsonPropertyName("feeCcy")]    string? FeeCcy
)
{
    /// <summary>Contracts filled so far.</summary>
    public decimal FilledSize => OkxNum.Parse(AccFillSzRaw);

    /// <summary>Null while nothing has filled.</summary>
    public decimal? AverageFillPrice => OkxNum.ParseOrNull(AvgPxRaw);

    /// <summary>OKX reports fees negative; unsigned so no caller credits itself a fee.</summary>
    public decimal FeeAbs => Math.Abs(OkxNum.Parse(FeeRaw));

    public bool IsFilled    => string.Equals(State, "filled",   StringComparison.OrdinalIgnoreCase);
    public bool IsCanceled  => string.Equals(State, "canceled", StringComparison.OrdinalIgnoreCase);
    public bool IsTerminal  => IsFilled || IsCanceled;
}

/// <summary>Algo order acknowledgement; same per-entry sCode rule as <see cref="OkxOrderAck"/>.</summary>
public sealed record OkxAlgoAck(
    [property: JsonPropertyName("algoId")]  string? AlgoId,
    [property: JsonPropertyName("clOrdId")] string? ClOrdId,
    [property: JsonPropertyName("sCode")]   string? SCode,
    [property: JsonPropertyName("sMsg")]    string? SMsg
)
{
    public bool Accepted => SCode is null or "" or "0";
}

/// <summary>An OCO order. Once <c>effective</c>, <see cref="OrdId"/> names the order carrying the fill.</summary>
public sealed record OkxAlgoOrder(
    [property: JsonPropertyName("algoId")] string? AlgoId,
    [property: JsonPropertyName("instId")] string? InstId,
    [property: JsonPropertyName("ordId")]  string? OrdId,
    [property: JsonPropertyName("state")]  string? State
)
{
    public bool HasTriggered =>
        string.Equals(State, "effective", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(OrdId);

    /// <summary>Still waiting, so the guarded position is presumed open.</summary>
    public bool IsWaiting =>
        string.Equals(State, "live",  StringComparison.OrdinalIgnoreCase)
        || string.Equals(State, "pause", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A closed position from positions-history; RealisedPnl includes fees, funding and liquidation.</summary>
public sealed record OkxPositionHistory(
    [property: JsonPropertyName("instId")]      string? InstId,
    [property: JsonPropertyName("posSide")]     string? PosSide,
    [property: JsonPropertyName("realizedPnl")] string? RealisedPnlRaw,
    [property: JsonPropertyName("closeAvgPx")]  string? CloseAvgPxRaw,
    [property: JsonPropertyName("openAvgPx")]   string? OpenAvgPxRaw,
    [property: JsonPropertyName("type")]        string? CloseType,
    [property: JsonPropertyName("uTime")]       string? UpdatedAtRaw
)
{
    public decimal? RealisedPnl  => OkxNum.ParseOrNull(RealisedPnlRaw);
    public decimal? CloseAvgPx   => OkxNum.ParseOrNull(CloseAvgPxRaw);

    /// <summary>Identity key: right after a close the newest row is often the previous position.</summary>
    public decimal? OpenAvgPx    => OkxNum.ParseOrNull(OpenAvgPxRaw);

    /// <summary>Settle time (UTC), the other identity key: entry price alone is ambiguous.</summary>
    public DateTime? UpdatedAt =>
        long.TryParse(UpdatedAtRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
            : null;

    /// <summary>OKX close type "3" is partial liquidation, "4" full liquidation.</summary>
    public bool WasLiquidated => CloseType is "3" or "4";
}

public sealed record OkxTicker(
    [property: JsonPropertyName("instId")] string? InstId,
    [property: JsonPropertyName("last")]   string? LastRaw,
    [property: JsonPropertyName("bidPx")]  string? BidRaw,
    [property: JsonPropertyName("askPx")]  string? AskRaw
)
{
    public decimal? Last => OkxNum.ParseOrNull(LastRaw);
    public decimal? Bid  => OkxNum.ParseOrNull(BidRaw);
    public decimal? Ask  => OkxNum.ParseOrNull(AskRaw);

    /// <summary>Both sides present and not crossed; a crossed book is a stale snapshot.</summary>
    public bool HasTwoSidedQuote => Bid is > 0m && Ask is > 0m && Bid <= Ask;
}

public sealed record OkxBalanceResponse(
    [property: JsonPropertyName("details")] List<OkxBalanceDetail>? Details
);

public sealed record OkxBalanceDetail(
    [property: JsonPropertyName("ccy")]     string? Ccy,
    [property: JsonPropertyName("availBal")] string? AvailBalRaw,
    [property: JsonPropertyName("eq")]      string? EqRaw
)
{
    /// <summary>Free balance a new order can commit.</summary>
    public decimal Available => OkxNum.Parse(AvailBalRaw);
}
