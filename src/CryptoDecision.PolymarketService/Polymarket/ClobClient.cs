using System.Globalization;
using System.Numerics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CryptoDecision.PolymarketService.Polymarket;

/// <summary>The CLOB: public order books, and signed GTC order entry, listing and cancels.</summary>
public sealed class ClobClient(
    HttpClient http,
    ChainClient chain,
    IOptions<PolymarketOptions> options,
    ILogger<ClobClient> log)
{
    private readonly PolymarketOptions _opt = options.Value;
    private readonly Dictionary<string, decimal> _tickSizes = new();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private PolymarketSigner? _signer;
    private ApiCreds? _creds;
    private ExchangeDomain? _regularDomain;
    private ExchangeDomain? _negRiskDomain;
    private ExchangeDomain? _v2Domain;

    /// <summary>Bits 40-103 of a token id; all zero on a v2 market's tokens.</summary>
    private static readonly BigInteger V2TokenMask = ((BigInteger.One << 64) - 1) << 40;

    public string? SignerAddress => _signer?.Address;

    /// <summary>The address holding the funds (the maker): FunderAddress for non-EOA types, else the wallet.</summary>
    public string HolderAddress =>
        _opt.SignatureType != 0 && !string.IsNullOrWhiteSpace(_opt.FunderAddress)
            ? _opt.FunderAddress
            : _signer?.Address ?? _opt.FunderAddress;

    /// <summary>Books in one batched call, so both sides of a market are read at the same moment.</summary>
    public async Task<Dictionary<string, OrderBook>> GetBooksAsync(IReadOnlyList<string> tokenIds, CancellationToken ct)
    {
        var books = new Dictionary<string, OrderBook>();

        for (var i = 0; i < tokenIds.Count; i += 100)
        {
            var chunk = tokenIds.Skip(i).Take(100).Select(id => new { token_id = id }).ToArray();
            try
            {
                var body = JsonSerializer.Serialize(chunk, Json);
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var response = await http.PostAsync(_opt.ClobUrl + "/books", content, ct);
                response.EnsureSuccessStatusCode();

                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;

                foreach (var raw in doc.RootElement.EnumerateArray())
                {
                    var assetId = raw.TryGetProperty("asset_id", out var a) ? a.GetString() : null;
                    if (!string.IsNullOrEmpty(assetId)) books[assetId] = Normalise(assetId, raw);
                }
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Book batch of {Count} failed; those tokens sit this cycle out", chunk.Length);
            }
        }

        return books;
    }

    private static OrderBook Normalise(string tokenId, JsonElement raw)
    {
        // Sorted here: the API's level order is not to be trusted, and BestAsk reads the first.
        var asks = Levels(raw, "asks").OrderBy(l => l.Price).ToList();
        return new OrderBook(tokenId, asks);
    }

    private static List<BookLevel> Levels(JsonElement raw, string name)
    {
        var result = new List<BookLevel>();
        if (!raw.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return result;

        foreach (var l in arr.EnumerateArray())
        {
            if (!TryDecimal(l, "price", out var price) || !TryDecimal(l, "size", out var size)) continue;
            // Valid prices are strictly inside (0, 1).
            if (price <= 0 || price >= 1 || size <= 0) continue;
            result.Add(new BookLevel(price, size));
        }
        return result;
    }

    private static bool TryDecimal(JsonElement parent, string name, out decimal value)
    {
        value = 0;
        if (!parent.TryGetProperty(name, out var v)) return false;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetDecimal(out value),
            JsonValueKind.String => decimal.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out value),
            _ => false,
        };
    }

    /// <summary>Cached tick size; off-tick orders are rejected and the tick sets the amount decimals.</summary>
    public async Task<decimal> GetTickSizeAsync(string tokenId, CancellationToken ct)
    {
        if (_tickSizes.TryGetValue(tokenId, out var cached)) return cached;

        var tick = 0.01m;
        try
        {
            using var response = await http.GetAsync($"{_opt.ClobUrl}/tick-size?token_id={Uri.EscapeDataString(tokenId)}", ct);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (TryDecimal(doc.RootElement, "minimum_tick_size", out var t) && t > 0) tick = t;
        }
        catch (Exception ex)
        {
            // 0.01 is common and conservative: never a finer grid than the market allows.
            log.LogWarning(ex, "Tick size lookup failed for {Token}; assuming 0.01", Short(tokenId));
        }

        _tickSizes[tokenId] = tick;
        return tick;
    }

    /// <summary>Loads the signer, resolves exchange domains and derives API creds. Throws if the wallet cannot authenticate.</summary>
    public async Task ConnectAsync(CancellationToken ct)
    {
        _regularDomain = await ResolveDomainAsync(_opt.ExchangeAddress, ct);
        _negRiskDomain = await ResolveDomainAsync(_opt.NegRiskExchangeAddress, ct);
        _v2Domain      = await ResolveDomainAsync(_opt.V2ExchangeAddress, ct);

        _signer = new PolymarketSigner(_opt.PrivateKey, _opt.ChainId);
        log.LogInformation("Wallet {Address} loaded (signature type {SigType})", _signer.Address, _opt.SignatureType);

        _creds = await CreateOrDeriveApiKeyAsync(ct);
        log.LogInformation("CLOB credentials ready (api key {Key})", Short(_creds.Key));
    }

    private async Task<ExchangeDomain> ResolveDomainAsync(string exchange, CancellationToken ct)
    {
        var declared = await chain.ReadEip712DomainAsync(exchange, ct);
        if (declared is not null)
            return new ExchangeDomain(exchange, declared.Value.Name, declared.Value.Version, Modern: true);

        log.LogInformation("Exchange {Exchange} does not implement ERC-5267; assuming the v1 domain", exchange);
        return new ExchangeDomain(exchange, "Polymarket CTF Exchange", "1", Modern: false);
    }

    private async Task<ApiCreds> CreateOrDeriveApiKeyAsync(CancellationToken ct)
    {
        // POST creates, GET derives an existing pair; which works depends on the wallet's history.
        foreach (var (method, path) in new[] { (HttpMethod.Post, "/auth/api-key"), (HttpMethod.Get, "/auth/derive-api-key") })
        {
            try
            {
                var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                using var request = new HttpRequestMessage(method, _opt.ClobUrl + path);
                request.Headers.TryAddWithoutValidation("POLY_ADDRESS", _signer!.Address);
                request.Headers.TryAddWithoutValidation("POLY_SIGNATURE", _signer.SignClobAuth(timestamp, 0));
                request.Headers.TryAddWithoutValidation("POLY_TIMESTAMP", timestamp.ToString());
                request.Headers.TryAddWithoutValidation("POLY_NONCE", "0");

                using var response = await http.SendAsync(request, ct);
                var text = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode)
                {
                    log.LogWarning("{Method} {Path} returned {Status}: {Body}", method, path, (int)response.StatusCode, Trim(text));
                    continue;
                }

                using var doc = JsonDocument.Parse(text);
                var key = doc.RootElement.TryGetProperty("apiKey", out var k) ? k.GetString() : null;
                var secret = doc.RootElement.TryGetProperty("secret", out var s) ? s.GetString() : null;
                var passphrase = doc.RootElement.TryGetProperty("passphrase", out var p) ? p.GetString() : null;

                if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(secret) && !string.IsNullOrEmpty(passphrase))
                    return new ApiCreds(key, secret, passphrase);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "{Method} {Path} failed", method, path);
            }
        }

        throw new InvalidOperationException(
            "Could not obtain CLOB API credentials. The usual cause is a wallet that has never been " +
            "connected to polymarket.com - make one manual trade there first, which also sets the " +
            "USDC approvals this bot cannot set for you.");
    }

    private HttpRequestMessage SignL2(HttpMethod method, string path, string query, string? body)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var request = new HttpRequestMessage(method, _opt.ClobUrl + path + query);

        // HMAC over the bare path; including the query gives a 401 that looks like a key problem.
        request.Headers.TryAddWithoutValidation("POLY_ADDRESS", _signer!.Address);
        request.Headers.TryAddWithoutValidation("POLY_SIGNATURE", PolymarketSigner.BuildHmac(_creds!.Secret, timestamp, method.Method, path, body));
        request.Headers.TryAddWithoutValidation("POLY_TIMESTAMP", timestamp.ToString());
        request.Headers.TryAddWithoutValidation("POLY_API_KEY", _creds.Key);
        request.Headers.TryAddWithoutValidation("POLY_PASSPHRASE", _creds.Passphrase);

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        return request;
    }

    /// <summary>
    /// Legacy USDC.e balance and allowance for the holder, in dollars. Nulls on failure, which
    /// usually means FunderAddress or SignatureType is wrong.
    /// </summary>
    public async Task<(decimal? Balance, decimal? Allowance)> GetBalanceAllowanceAsync(CancellationToken ct)
    {
        try
        {
            using var request = SignL2(HttpMethod.Get, "/balance-allowance",
                $"?asset_type=COLLATERAL&signature_type={_opt.SignatureType}", null);
            using var response = await http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                log.LogWarning("Balance check returned {Status}: {Body}", (int)response.StatusCode, Trim(text));
                return (null, null);
            }

            using var doc = JsonDocument.Parse(text);
            var balance = ToUsd(doc.RootElement, "balance");
            var allowance = ReadAllowance(doc.RootElement);

            // Field names have changed across versions, so show the raw body when it reads empty.
            if (balance is null or 0 || allowance is null)
                log.LogWarning("Balance/allowance came back empty or unparsed. Raw response: {Body}", Trim(text));

            return (balance, allowance);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Balance check failed");
            return (null, null);
        }

        // Base units, 6 decimals.
        static decimal? ToUsd(JsonElement root, string name) =>
            TryDecimal(root, name, out var v) ? v / 1_000_000m : null;

        // Has been a scalar, an array and a spender-keyed object; take the largest value.
        static decimal? ReadAllowance(JsonElement root)
        {
            var scalar = ToUsd(root, "allowance");
            if (scalar is not null) return scalar;

            if (!root.TryGetProperty("allowances", out var a)) return null;

            decimal? best = null;
            var values = a.ValueKind switch
            {
                JsonValueKind.Array => a.EnumerateArray(),
                JsonValueKind.Object => a.EnumerateObject().Select(p => p.Value),
                _ => Enumerable.Empty<JsonElement>(),
            };

            foreach (var v in values)
            {
                var text = v.ValueKind switch
                {
                    JsonValueKind.Number => v.GetRawText(),
                    JsonValueKind.String => v.GetString(),
                    _ => null,
                };
                if (text is null || !BigInteger.TryParse(text, out var raw)) continue;

                // An unlimited approval (2^256-1) overflows decimal; saturate.
                var scaled = raw >= new BigInteger(decimal.MaxValue)
                    ? decimal.MaxValue
                    : (decimal)raw / 1_000_000m;

                if (best is null || scaled > best) best = scaled;
            }

            return best;
        }
    }

    /// <summary>Rests a GTC buy; returns once the CLOB accepts it, not when it fills.</summary>
    public Task<OrderResult> PlaceRestingBuyAsync(string tokenId, decimal price, decimal shares, bool negRisk, CancellationToken ct) =>
        PlaceRestingAsync(tokenId, price, shares, negRisk, sell: false, ct);

    /// <summary>
    /// Rests a GTC sell of held shares. Needs the exchange approved to move our outcome tokens
    /// (ERC-1155 setApprovalForAll), a permission a buy never needs.
    /// </summary>
    public Task<OrderResult> PlaceRestingSellAsync(string tokenId, decimal price, decimal shares, bool negRisk, CancellationToken ct) =>
        PlaceRestingAsync(tokenId, price, shares, negRisk, sell: true, ct);

    public string ExchangeAddressFor(string tokenId, bool negRisk) => ExchangeFor(tokenId, negRisk).Address;

    /// <summary>The ERC-1155 contract holding this token; v2 tokens live on their own contract.</summary>
    public string OutcomeTokenContractFor(string tokenId) =>
        IsV2Token(tokenId) ? _opt.V2ConditionalTokensAddress : _opt.ConditionalTokensAddress;

    private async Task<OrderResult> PlaceRestingAsync(string tokenId, decimal price, decimal shares, bool negRisk, bool sell, CancellationToken ct)
    {
        if (_signer is null || _creds is null) return new OrderResult(false, 0, 0, null, "not connected");

        var tick = await GetTickSizeAsync(tokenId, ct);
        var (priceDecimals, amountDecimals) = RoundingFor(tick);

        // Never round against ourselves: bids round down, asks round up.
        var limit = sell
            ? Math.Min(1m - tick, Math.Ceiling(price / tick) * tick)
            : Math.Max(tick, Math.Floor(price / tick) * tick);
        limit = Math.Round(limit, priceDecimals, MidpointRounding.AwayFromZero);

        // Size is 2dp, rounded down.
        var size = Math.Floor(shares * 100m) / 100m;
        if (size <= 0) return new OrderResult(false, 0, 0, null, "size rounded to zero");

        // Collateral leg; on a sell rounded down so the amounts never imply a price above the limit.
        var usd = sell
            ? Math.Floor(size * limit * Pow10(amountDecimals)) / Pow10(amountDecimals)
            : Math.Round(size * limit, amountDecimals, MidpointRounding.AwayFromZero);

        var exchange = ExchangeFor(tokenId, negRisk);

        var order = new OrderStruct
        {
            // Within JavaScript's safe integer range: sent and parsed as a JSON number.
            Salt = Random.Shared.NextInt64(1, 1L << 52),
            Maker = HolderAddress,
            // A Deposit Wallet is both maker and signer; the EOA as signer gets
            // "maker address not allowed, please use the deposit wallet flow".
            Signer = _opt.SignatureType == PolymarketSigner.SignatureTypePoly1271
                ? HolderAddress
                : _signer.Address,
            TokenId = tokenId,
            // Maker leg is what we hand over: collateral on a buy, shares on a sell.
            MakerAmount = ToBaseUnits(sell ? size : usd),
            TakerAmount = ToBaseUnits(sell ? usd : size),
            SideCode = sell ? 1 : 0,
            SignatureType = _opt.SignatureType,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        };

        var signature = _signer.SignOrder(order, exchange);

        var payload = new SignedOrderPayload
        {
            Salt = order.Salt,
            Maker = order.Maker,
            Signer = order.Signer,
            TokenId = order.TokenId,
            MakerAmount = order.MakerAmount,
            TakerAmount = order.TakerAmount,
            Side = order.SideName,
            Expiration = order.Expiration,
            SignatureType = order.SignatureType,
            Signature = signature,

            // Only the fields the target exchange's own client fills in.
            Timestamp = exchange.Modern ? order.Timestamp : null,
            Metadata = exchange.Modern ? order.Metadata : null,
            Builder = exchange.Modern ? order.Builder : null,
            Taker = exchange.Modern ? null : order.Taker,
            Nonce = exchange.Modern ? null : order.Nonce,
            FeeRateBps = exchange.Modern ? null : order.FeeRateBps,
        };

        var body = JsonSerializer.Serialize(new PostOrderBody
        {
            DeferExec = false,
            Owner = _creds.Key,
            OrderType = "GTC",
            Order = payload,
        }, Json);

        try
        {
            // Sign and send the same string: the HMAC must cover the exact bytes on the wire.
            using var request = SignL2(HttpMethod.Post, "/order", string.Empty, body);
            using var response = await http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
                return new OrderResult(false, 0, 0, null, $"HTTP {(int)response.StatusCode}: {Trim(text)}");

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;

            var success = !(root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.False);
            var error = root.TryGetProperty("errorMsg", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            if (!success || !string.IsNullOrEmpty(error))
                return new OrderResult(false, 0, 0, null, string.IsNullOrEmpty(error) ? Trim(text) : error);

            var orderId = root.TryGetProperty("orderID", out var o) ? o.GetString() : null;

            // Matching nothing is normal for GTC; any immediate fill is reported.
            var filled = FirstDecimal(root, "takingAmount", "sizeMatched", "matchedSize");
            var notional = FirstDecimal(root, "makingAmount");
            if (notional <= 0) notional = filled * limit;

            return new OrderResult(true, filled, notional, orderId, null);
        }
        catch (Exception ex)
        {
            return new OrderResult(false, 0, 0, null, ex.Message);
        }
    }

    /// <summary>All resting orders for this wallet, read fresh: the exchange is the restart-safe record.</summary>
    public async Task<IReadOnlyList<OpenOrder>> GetOpenOrdersAsync(CancellationToken ct) =>
        await GetOpenOrdersAsync(strict: false, ct);

    /// <summary>
    /// As <see cref="GetOpenOrdersAsync(CancellationToken)"/>; <paramref name="strict"/> throws on a
    /// non-2xx or unreadable page instead of returning what was read so far, so "read failed"
    /// can never look like "nothing resting".
    /// </summary>
    public async Task<IReadOnlyList<OpenOrder>> GetOpenOrdersAsync(bool strict, CancellationToken ct)
    {
        if (_signer is null || _creds is null) return strict ? throw new InvalidOperationException("CLOB not connected") : [];

        var orders = new List<OpenOrder>();
        var cursor = "MA==";   // INITIAL_CURSOR; "LTE=" is the end marker

        for (var page = 0; page < 50 && cursor != "LTE="; page++)
        {
            using var request = SignL2(HttpMethod.Get, "/data/orders", $"?next_cursor={Uri.EscapeDataString(cursor)}", null);
            using var response = await http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                log.LogWarning("Open order read returned {Status}: {Body}", (int)response.StatusCode, Trim(text));
                if (strict) throw new HttpRequestException($"Open order read returned {(int)response.StatusCode}");
                break;
            }

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;

            // Either a bare array or a {data, next_cursor} envelope.
            var items = root.ValueKind == JsonValueKind.Array ? root
                      : root.TryGetProperty("data", out var d) ? d
                      : default;
            if (items.ValueKind != JsonValueKind.Array) { if (strict) throw new InvalidOperationException("Open order read: no order array"); break; }

            foreach (var o in items.EnumerateArray())
            {
                var id = Str(o, "id") ?? Str(o, "orderID") ?? Str(o, "order_id");
                var token = Str(o, "asset_id") ?? Str(o, "tokenID") ?? Str(o, "token_id");
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(token)) continue;

                TryDecimal(o, "price", out var price);
                TryDecimal(o, "original_size", out var size);
                if (size == 0) TryDecimal(o, "size", out size);
                TryDecimal(o, "size_matched", out var matched);

                orders.Add(new OpenOrder(id, token, (Str(o, "side") ?? "BUY").ToUpperInvariant(), price, size, matched));
            }

            cursor = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("next_cursor", out var c)
                ? c.GetString() ?? "LTE="
                : "LTE=";
        }

        return orders;
    }

    /// <summary>Cancels orders by id; returns the count on success, 0 on failure.</summary>
    public async Task<int> CancelOrdersAsync(IReadOnlyList<string> orderIds, CancellationToken ct)
    {
        if (_signer is null || _creds is null || orderIds.Count == 0) return 0;

        var body = JsonSerializer.Serialize(orderIds, Json);
        try
        {
            using var request = SignL2(HttpMethod.Delete, "/orders", string.Empty, body);
            using var response = await http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                log.LogWarning("Cancel of {Count} orders returned {Status}: {Body}", orderIds.Count, (int)response.StatusCode, Trim(text));
                return 0;
            }

            return orderIds.Count;
        }
        catch (Exception ex)
        {
            // A stale resting bid is real exposure, so this is an error, not a warning.
            log.LogError(ex, "Could not cancel {Count} resting orders - check them by hand on polymarket.com", orderIds.Count);
            return 0;
        }
    }

    private static string? Str(JsonElement p, string name) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// v2 tokens (bits 40-103 zero) trade on the v2 exchange (domain version "3") regardless of
    /// neg-risk, as in @polymarket/client 0.21; the wrong exchange gets "signature does not match order hash".
    /// </summary>
    private ExchangeDomain ExchangeFor(string tokenId, bool negRisk)
    {
        if (IsV2Token(tokenId)) return _v2Domain!;
        return negRisk ? _negRiskDomain! : _regularDomain!;
    }

    internal static bool IsV2Token(string tokenId) =>
        BigInteger.TryParse(tokenId, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
        && (id & V2TokenMask).IsZero;

    private static decimal Pow10(int n)
    {
        var v = 1m;
        for (var i = 0; i < n; i++) v *= 10m;
        return v;
    }

    /// <summary>
    /// Price and amount decimals per tick, from the official client's ROUNDING_CONFIG; more
    /// decimals than this and the exchange rejects the order.
    /// </summary>
    private static (int Price, int Amount) RoundingFor(decimal tick) => tick switch
    {
        >= 0.1m    => (1, 3),
        >= 0.01m   => (2, 4),
        >= 0.001m  => (3, 5),
        _          => (4, 6),
    };

    private static string ToBaseUnits(decimal amount) =>
        decimal.ToInt64(Math.Round(amount * 1_000_000m, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);

    private static decimal FirstDecimal(JsonElement root, params string[] names)
    {
        foreach (var n in names)
            if (TryDecimal(root, n, out var v)) return v;
        return 0m;
    }

    private static string Short(string s) => s.Length <= 12 ? s : s[..12];
    private static string Trim(string s) => s.Length <= 300 ? s : s[..300];
}
