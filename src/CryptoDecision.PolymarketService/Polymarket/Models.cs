using System.Text.Json.Serialization;

namespace CryptoDecision.PolymarketService.Polymarket;

/// <summary>A tradable match market, reduced to what the entry rule reads.</summary>
public sealed record EsportsMarket(
    string ConditionId,
    string Question,
    string Game,
    IReadOnlyList<string> Outcomes,
    IReadOnlyList<string> TokenIds,
    bool NegRisk,
    decimal VolumeUsd);

/// <summary>A BO3/BO5 series: its moneyline (series winner) market and its game-winner markets.</summary>
public sealed record EsportsSeries(
    string Title,
    string Game,
    DateTimeOffset Start,
    string SeriesConditionId,
    IReadOnlyList<string> Teams,
    IReadOnlyList<SeriesGame> Games);

/// <summary>One game-winner market of a series (Game 1, Game 2, ...).</summary>
public sealed record SeriesGame(
    string Question,
    IReadOnlyList<string> Outcomes,
    IReadOnlyList<string> TokenIds,
    bool NegRisk,
    bool Open,
    DateTimeOffset Start);

/// <summary>One team's "will X win" market; <paramref name="Won"/> is null until resolved, or when refunded. A buyer pays FeeRate x price x (1 - price) a share.</summary>
public sealed record FootballTeam(string Name, string YesToken, decimal FeeRate, bool? Won);

/// <summary>A football match: a win market per team (the draw market is left out).</summary>
public sealed record FootballMatch(
    string Id, string Title, DateTimeOffset Start, FootballTeam Home, FootballTeam Away, bool Resolved);

/// <summary>What the entry rules read of an order book; no ask means nothing is offered.</summary>
public sealed record OrderBook(decimal? BestAsk);

/// <summary>CLOB API credentials, derived once from the wallet key.</summary>
public sealed record ApiCreds(string Key, string Secret, string Passphrase);

/// <summary>
/// An exchange and its EIP-712 domain, read via ERC-5267 because live exchanges report
/// version "2" while published clients sign "1". <paramref name="Modern"/> = implements ERC-5267 (new Order struct).
/// </summary>
public sealed record ExchangeDomain(string Address, string Name, string Version, bool Modern);

/// <summary>
/// The exchange Order struct; amounts are integer strings in 6-decimal base units. Holds both
/// shapes: modern contracts sign Timestamp/Metadata/Builder instead of Taker/Nonce/FeeRateBps,
/// and no longer sign Expiration (still sent in the body).
/// </summary>
public sealed class OrderStruct
{
    public long Salt { get; init; }
    public string Maker { get; init; } = "";
    public string Signer { get; init; } = "";
    public string Taker { get; init; } = Zero.Address;
    public string TokenId { get; init; } = "";
    public string MakerAmount { get; init; } = "0";
    public string TakerAmount { get; init; } = "0";
    public string Expiration { get; init; } = "0";
    public string Nonce { get; init; } = "0";
    public string FeeRateBps { get; init; } = "0";

    /// <summary>Unix milliseconds.</summary>
    public string Timestamp { get; init; } = "0";

    public string Metadata { get; init; } = Zero.Bytes32;
    public string Builder { get; init; } = Zero.Bytes32;

    /// <summary>0 = BUY, 1 = SELL. Signed as a number, sent as <see cref="SideName"/>.</summary>
    public int SideCode { get; init; }

    public string SideName => SideCode == 0 ? "BUY" : "SELL";

    public int SignatureType { get; init; }
}

public static class Zero
{
    public const string Address = "0x0000000000000000000000000000000000000000";
    public const string Bytes32 = "0x0000000000000000000000000000000000000000000000000000000000000000";
}

/// <summary>
/// POST /order body. Fields the target exchange does not use are left null (they are still
/// serialized as null: the Web serializer defaults do not drop nulls).
/// </summary>
public sealed class SignedOrderPayload
{
    [JsonPropertyName("salt")]          public long Salt { get; init; }
    [JsonPropertyName("maker")]         public string Maker { get; init; } = "";
    [JsonPropertyName("signer")]        public string Signer { get; init; } = "";
    [JsonPropertyName("tokenId")]       public string TokenId { get; init; } = "";
    [JsonPropertyName("makerAmount")]   public string MakerAmount { get; init; } = "";
    [JsonPropertyName("takerAmount")]   public string TakerAmount { get; init; } = "";
    [JsonPropertyName("side")]          public string Side { get; init; } = "BUY";
    [JsonPropertyName("expiration")]    public string Expiration { get; init; } = "0";
    [JsonPropertyName("signatureType")] public int SignatureType { get; init; }
    [JsonPropertyName("signature")]     public string Signature { get; init; } = "";

    [JsonPropertyName("timestamp")]  public string? Timestamp { get; init; }
    [JsonPropertyName("metadata")]   public string? Metadata { get; init; }
    [JsonPropertyName("builder")]    public string? Builder { get; init; }

    [JsonPropertyName("taker")]      public string? Taker { get; init; }
    [JsonPropertyName("nonce")]      public string? Nonce { get; init; }
    [JsonPropertyName("feeRateBps")] public string? FeeRateBps { get; init; }
}

public sealed class PostOrderBody
{
    [JsonPropertyName("deferExec")] public bool DeferExec { get; init; }
    [JsonPropertyName("order")]     public SignedOrderPayload Order { get; init; } = new();
    [JsonPropertyName("owner")]     public string Owner { get; init; } = "";
    [JsonPropertyName("orderType")] public string OrderType { get; init; } = "GTC";
}

/// <summary>POST /order outcome. For GTC, <see cref="Ok"/> means accepted, not filled.</summary>
public sealed record OrderResult(bool Ok, decimal FilledShares, decimal NotionalUsd, string? OrderId, string? Error);

public sealed record OpenOrder(string Id, string TokenId, string Side, decimal Price, decimal OriginalSize, decimal SizeMatched);

/// <summary>One fill of ours: maker or taker, buy or sell.</summary>
public sealed record Trade(string Token, string? Side, decimal Price, decimal Size);

public sealed record ExchangePosition(string TokenId, string ConditionId, string Outcome, decimal Size, decimal AvgPrice);
