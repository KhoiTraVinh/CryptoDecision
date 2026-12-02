using System.Globalization;
using System.Text.Json.Serialization;

namespace CryptoDecision.BotService.Exchanges;

// OKX v5 response shapes. Every numeric field is a JSON string, and an inapplicable one is
// "" rather than null or 0 (an unfilled order reports avgPx: ""). Binding to decimal would
// throw on "", so numbers stay strings and are read through OkxNum.

/// <summary>Tolerant parsing for OKX's string-encoded numbers.</summary>
internal static class OkxNum
{
    /// <summary>Parse an OKX numeric string, treating empty/absent as zero.</summary>
    public static decimal Parse(string? raw)
        => decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0m;

    /// <summary>Parse an OKX numeric string, treating empty/absent as null.</summary>
    public static decimal? ParseOrNull(string? raw)
        => decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>
    /// Formats a size or price for OKX: invariant culture, plain notation. A comma separator
    /// or an exponent ("1E-05") is rejected as an invalid size.
    /// </summary>
    public static string Format(decimal value)
        => value.ToString("0.############################", CultureInfo.InvariantCulture);
}

// ── Instrument rules ─────────────────────────────────────────────────────────

/// <summary>
/// Trading rules for one instrument: a size off the lot grid or below the minimum is rejected.
/// </summary>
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
    /// <summary>Size increment, in contracts. Any order size must be a whole multiple of this.</summary>
    public decimal LotSize  => OkxNum.Parse(LotSzRaw);
    /// <summary>Smallest order the exchange accepts, in contracts.</summary>
    public decimal MinSize  => OkxNum.Parse(MinSzRaw);
    /// <summary>Price increment.</summary>
    public decimal TickSize => OkxNum.Parse(TickSzRaw);
    /// <summary>OKX reports "live" for a tradable instrument.</summary>
    public bool    IsLive   => string.Equals(State, "live", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Base currency. SWAP instruments leave baseCcy empty, so it falls back to ctValCcy, then
    /// to the instId.
    /// </summary>
    public string BaseCcy => !string.IsNullOrWhiteSpace(BaseCcyRaw)
        ? BaseCcyRaw!
        : !string.IsNullOrWhiteSpace(CtValCcy) ? CtValCcy!
        : InstId.Split('-') is { Length: > 0 } parts ? parts[0] : InstId;

    /// <summary>Currency the position is quoted and settled in — USDT for linear perps.</summary>
    public string QuoteCcy => !string.IsNullOrWhiteSpace(QuoteCcyRaw)
        ? QuoteCcyRaw!
        : !string.IsNullOrWhiteSpace(SettleCcy) ? SettleCcy!
        : InstId.Split('-') is { Length: > 1 } parts ? parts[1] : "USDT";

    /// <summary>
    /// Base-currency amount one contract represents (0.01 BTC for BTC-USDT-SWAP). Orders go
    /// out in contracts while risk is reasoned in base units. Falls back to 1 for spot.
    /// </summary>
    public decimal ContractValue => OkxNum.Parse(CtValRaw) is var v && v > 0m ? v : 1m;
}

// ── Account configuration ────────────────────────────────────────────────────

/// <summary>
/// Account-level trading configuration. <see cref="PosMode"/> decides whether orders must
/// name a position side: hedge mode ("long_short_mode") requires posSide, net mode rejects it.
/// </summary>
public sealed record OkxAccountConfig(
    [property: JsonPropertyName("posMode")] string? PosMode,
    [property: JsonPropertyName("acctLv")]  string? AccountLevel,
    [property: JsonPropertyName("perm")]    string? Permissions
)
{
    public bool IsHedgeMode =>
        string.Equals(PosMode, "long_short_mode", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether this key may place orders. A read-only key passes every read call and is only
    /// refused when an order is submitted, so this is checked from the permission list.
    /// </summary>
    public bool CanTrade =>
        Permissions is not null
        && Permissions.Split(',').Any(p => p.Trim().Equals("trade", StringComparison.OrdinalIgnoreCase));
}

/// <summary>What set-leverage echoes back, so the applied values can be read.</summary>
public sealed record OkxLeverageAck(
    [property: JsonPropertyName("instId")]  string? InstId,
    [property: JsonPropertyName("lever")]   string? LeverRaw,
    [property: JsonPropertyName("mgnMode")] string? MarginMode,
    [property: JsonPropertyName("posSide")] string? PosSide
)
{
    public decimal? Leverage => OkxNum.ParseOrNull(LeverRaw);
}

// ── Positions ────────────────────────────────────────────────────────────────

/// <summary>
/// An open derivatives position as the exchange sees it — the source of truth for whether a
/// futures position still exists.
/// </summary>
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
    /// <summary>Absolute contract count.</summary>
    public decimal AbsContracts => Math.Abs(Contracts);
    public decimal? AveragePrice => OkxNum.ParseOrNull(AvgPxRaw);
    public bool IsFlat => AbsContracts <= 0m;
}

// ── Order placement ──────────────────────────────────────────────────────────

/// <summary>
/// Acknowledgement of a submitted order. <see cref="SCode"/> is the per-order result and is
/// not implied by the envelope's outer code.
/// </summary>
public sealed record OkxOrderAck(
    [property: JsonPropertyName("ordId")]   string? OrdId,
    [property: JsonPropertyName("clOrdId")] string? ClOrdId,
    [property: JsonPropertyName("sCode")]   string? SCode,
    [property: JsonPropertyName("sMsg")]    string? SMsg
)
{
    public bool Accepted => SCode is null or "" or "0";
}

/// <summary>
/// An order as the exchange currently sees it — the only trustworthy source of what it filled
/// at and cost.
/// </summary>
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
    /// <summary>Amount filled so far, in contracts.</summary>
    public decimal FilledSize => OkxNum.Parse(AccFillSzRaw);

    /// <summary>Volume-weighted fill price, or null while nothing has filled.</summary>
    public decimal? AverageFillPrice => OkxNum.ParseOrNull(AvgPxRaw);

    /// <summary>
    /// Fee charged, unsigned. OKX reports it negative; the sign is dropped so a caller cannot
    /// add a negative fee and credit itself.
    /// </summary>
    public decimal FeeAbs => Math.Abs(OkxNum.Parse(FeeRaw));

    public bool IsFilled    => string.Equals(State, "filled",   StringComparison.OrdinalIgnoreCase);
    public bool IsCanceled  => string.Equals(State, "canceled", StringComparison.OrdinalIgnoreCase);

    /// <summary>True once the order can no longer change: filled, or cancelled.</summary>
    public bool IsTerminal  => IsFilled || IsCanceled;
}

// ── Algo (conditional) orders ────────────────────────────────────────────────

/// <summary>Acknowledgement of a submitted algo order. Same per-entry sCode rule as a normal order.</summary>
public sealed record OkxAlgoAck(
    [property: JsonPropertyName("algoId")]  string? AlgoId,
    [property: JsonPropertyName("clOrdId")] string? ClOrdId,
    [property: JsonPropertyName("sCode")]   string? SCode,
    [property: JsonPropertyName("sMsg")]    string? SMsg
)
{
    public bool Accepted => SCode is null or "" or "0";
}

/// <summary>
/// An OCO order as the exchange sees it. <c>live</c> while waiting; <c>effective</c> once a
/// trigger fired, at which point <see cref="OrdId"/> names the real order carrying the fill.
/// </summary>
public sealed record OkxAlgoOrder(
    [property: JsonPropertyName("algoId")] string? AlgoId,
    [property: JsonPropertyName("instId")] string? InstId,
    [property: JsonPropertyName("ordId")]  string? OrdId,
    [property: JsonPropertyName("state")]  string? State
)
{
    /// <summary>A trigger has fired and a real order exists.</summary>
    public bool HasTriggered =>
        string.Equals(State, "effective", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(OrdId);

    /// <summary>Still waiting, so the position it guards is presumed open.</summary>
    public bool IsWaiting =>
        string.Equals(State, "live",  StringComparison.OrdinalIgnoreCase)
        || string.Equals(State, "pause", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// A closed position from positions-history. <see cref="RealisedPnl"/> is the exchange's own
/// figure, including liquidation fill, liquidation fee and funding.
/// </summary>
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

    /// <summary>
    /// The position's entry fill. One of the keys for "is this row the position that just
    /// closed" — right after a close, the newest settled row is usually the previous one.
    /// </summary>
    public decimal? OpenAvgPx    => OkxNum.ParseOrNull(OpenAvgPxRaw);

    /// <summary>
    /// When the row settled (UTC). The other identity key: a row settled before a trade closed
    /// cannot be that trade's, since entry price alone is ambiguous for a rule that re-enters
    /// in a range.
    /// </summary>
    public DateTime? UpdatedAt =>
        long.TryParse(UpdatedAtRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime
            : null;

    /// <summary>OKX close type "3" is partial liquidation, "4" full liquidation.</summary>
    public bool WasLiquidated => CloseType is "3" or "4";
}

// ── Market data ──────────────────────────────────────────────────────────────

public sealed record OkxTicker(
    [property: JsonPropertyName("instId")] string? InstId,
    [property: JsonPropertyName("last")]   string? LastRaw,
    [property: JsonPropertyName("bidPx")]  string? BidRaw,
    [property: JsonPropertyName("askPx")]  string? AskRaw
)
{
    /// <summary>Last traded price, or null when the field is absent or empty.</summary>
    public decimal? Last => OkxNum.ParseOrNull(LastRaw);

    /// <summary>Best bid — the highest price a resting buyer will pay.</summary>
    public decimal? Bid => OkxNum.ParseOrNull(BidRaw);

    /// <summary>Best ask — the lowest price a resting seller will accept.</summary>
    public decimal? Ask => OkxNum.ParseOrNull(AskRaw);

    /// <summary>
    /// Both sides present and not crossed. A crossed book is a stale snapshot, and resting
    /// into it can turn a maker order into a taker one.
    /// </summary>
    public bool HasTwoSidedQuote => Bid is > 0m && Ask is > 0m && Bid <= Ask;

    /// <summary>Spread in basis points of the mid, or null without a two-sided quote.</summary>
    public double? SpreadBps
    {
        get
        {
            if (!HasTwoSidedQuote) return null;
            var mid = (Bid!.Value + Ask!.Value) / 2m;
            return mid > 0m ? (double)((Ask.Value - Bid.Value) / mid) * 10_000.0 : null;
        }
    }
}

// ── Account balance ──────────────────────────────────────────────────────────

public sealed record OkxBalanceResponse(
    [property: JsonPropertyName("details")] List<OkxBalanceDetail>? Details
);

public sealed record OkxBalanceDetail(
    [property: JsonPropertyName("ccy")]     string? Ccy,
    [property: JsonPropertyName("availBal")] string? AvailBalRaw,
    [property: JsonPropertyName("eq")]      string? EqRaw
)
{
    /// <summary>Free balance — what can actually be committed to a new order.</summary>
    public decimal Available => OkxNum.Parse(AvailBalRaw);
}
