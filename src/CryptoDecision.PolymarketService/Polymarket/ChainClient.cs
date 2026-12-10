using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CryptoDecision.PolymarketService.Polymarket;

/// <summary>
/// Minimal Polygon JSON-RPC reads: collateral balance/allowance, EIP-712 domain, ERC-1155 approval.
/// Used instead of the CLOB's /balance-allowance, which reports legacy USDC.e and reads zero for pUSD accounts.
/// </summary>
public sealed class ChainClient(
    HttpClient http,
    IOptions<PolymarketOptions> options,
    ILogger<ChainClient> log)
{
    private readonly PolymarketOptions _opt = options.Value;

    // getCollateral() / balanceOf(address) / allowance(address,address) / decimals()
    private const string SelectorGetCollateral = "0x5c1548fb";
    private const string SelectorBalanceOf     = "0x70a08231";
    private const string SelectorAllowance     = "0xdd62ed3e";
    private const string SelectorDecimals      = "0x313ce567";

    /// <summary>
    /// The exchange's collateral token and the holder's balance and allowance for it. Fields are
    /// null when the RPC is unreachable, so unknown stays distinct from zero.
    /// </summary>
    public async Task<ChainAccountState> ReadAccountStateAsync(string exchange, string holder, CancellationToken ct)
    {
        var collateral = await CallAddressAsync(exchange, SelectorGetCollateral, ct);
        if (collateral is null)
        {
            log.LogWarning("Could not read getCollateral() from exchange {Exchange}; on-chain checks skipped", exchange);
            return new ChainAccountState(null, null, null, null);
        }

        var decimals = await CallIntAsync(collateral, SelectorDecimals, ct) ?? 6;
        var scale = (decimal)BigInteger.Pow(10, (int)decimals);

        var balance = await CallBigAsync(collateral, SelectorBalanceOf + Pad(holder), ct);
        var allowance = await CallBigAsync(collateral, SelectorAllowance + Pad(holder) + Pad(exchange), ct);

        return new ChainAccountState(
            collateral,
            await CallStringAsync(collateral, "0x95d89b41", ct),   // symbol()
            ToDecimal(balance, scale),
            ToDecimal(allowance, scale));

        // An unlimited approval (2^256-1) overflows decimal, so saturate; callers only test > 0.
        // Divide as decimal, not BigInteger, which would drop the cents.
        static decimal? ToDecimal(BigInteger? raw, decimal scale)
        {
            if (raw is null) return null;

            return raw.Value >= new BigInteger(decimal.MaxValue)
                ? decimal.MaxValue
                : (decimal)raw.Value / scale;
        }
    }

    /// <summary>
    /// The exchange's EIP-712 domain via ERC-5267 eip712Domain(): current exchanges report version
    /// "2" (published clients sign "1"). Null for legacy contracts, which mean the v1 domain.
    /// </summary>
    public async Task<(string Name, string Version)?> ReadEip712DomainAsync(string exchange, CancellationToken ct)
    {
        // eip712Domain() -> (bytes1, string, string, uint256, address, bytes32, uint256[])
        var hex = await CallAsync(exchange, "0x84b0196e", ct);
        if (hex is null) return null;

        try
        {
            var body = hex[2..];
            var name = ReadDynamicString(body, wordIndex: 1);
            var version = ReadDynamicString(body, wordIndex: 2);
            if (name is null || version is null) return null;

            log.LogInformation("Exchange {Exchange} declares EIP-712 domain name=\"{Name}\" version=\"{Version}\"", exchange, name, version);
            return (name, version);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Could not decode eip712Domain() from {Exchange}", exchange);
            return null;
        }
    }

    /// <summary>Reads an ABI dynamic string whose offset sits in head word <paramref name="wordIndex"/>.</summary>
    private static string? ReadDynamicString(string body, int wordIndex)
    {
        var offsetHex = body.Substring(wordIndex * 64, 64);
        var offset = (int)BigInteger.Parse("0" + offsetHex, NumberStyles.HexNumber) * 2;
        if (offset + 64 > body.Length) return null;

        var length = (int)BigInteger.Parse("0" + body.Substring(offset, 64), NumberStyles.HexNumber) * 2;
        if (length <= 0 || offset + 64 + length > body.Length) return null;

        return Encoding.UTF8.GetString(Convert.FromHexString(body.Substring(offset + 64, length)));
    }

    private async Task<string?> CallAsync(string to, string data, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "eth_call",
            @params = new object[] { new { to, data }, "latest" },
        });

        foreach (var endpoint in _opt.PolygonRpcUrls)
        {
            try
            {
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var response = await http.PostAsync(endpoint, content, ct);
                var text = await response.Content.ReadAsStringAsync(ct);

                using var doc = JsonDocument.Parse(text);
                var result = doc.RootElement.TryGetProperty("result", out var r) ? r.GetString() : null;
                if (!string.IsNullOrEmpty(result) && result != "0x") return result;

                // Refusals come back as 200 with an error body; log it or "unknown" has no cause.
                log.LogDebug("RPC {Endpoint} gave no result for {To}: {Body}", endpoint, to, text.Length > 200 ? text[..200] : text);
            }
            catch (Exception ex)
            {
                log.LogDebug(ex, "RPC {Endpoint} failed for {To}", endpoint, to);
            }
        }

        return null;
    }

    private async Task<BigInteger?> CallBigAsync(string to, string data, CancellationToken ct)
    {
        var hex = await CallAsync(to, data, ct);
        if (hex is null) return null;
        // Parse as unsigned: a leading byte >= 0x80 would otherwise read as negative.
        return BigInteger.Parse("0" + hex[2..], NumberStyles.HexNumber);
    }

    private async Task<string?> CallAddressAsync(string to, string data, CancellationToken ct)
    {
        var hex = await CallAsync(to, data, ct);
        return hex is null || hex.Length < 66 ? null : "0x" + hex[^40..];
    }

    private async Task<uint?> CallIntAsync(string to, string data, CancellationToken ct) =>
        (uint?)await CallBigAsync(to, data, ct);

    /// <summary>Best-effort ABI string decode; only used as a log label.</summary>
    private async Task<string?> CallStringAsync(string to, string data, CancellationToken ct)
    {
        var hex = await CallAsync(to, data, ct);
        if (hex is null || hex.Length < 130) return null;

        try
        {
            var length = (int)BigInteger.Parse("0" + hex.Substring(66, 64), NumberStyles.HexNumber);
            if (length is <= 0 or > 64) return null;

            var bytes = Convert.FromHexString(hex.Substring(130, length * 2));
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>ERC-1155 <c>isApprovedForAll(owner, operator)</c>; null means unknown, not "no".</summary>
    public async Task<bool?> IsApprovedForAllAsync(string token, string owner, string operatorAddress, CancellationToken ct)
    {
        var value = await CallBigAsync(token, "0xe985e9c5" + Pad(owner) + Pad(operatorAddress), ct);
        return value is null ? null : !value.Value.IsZero;
    }

    private static string Pad(string address) =>
        address.Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase).ToLowerInvariant().PadLeft(64, '0');
}

public sealed record ChainAccountState(string? CollateralToken, string? Symbol, decimal? Balance, decimal? Allowance);
