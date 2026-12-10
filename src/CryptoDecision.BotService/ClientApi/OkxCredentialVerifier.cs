using System.Text.Json;

namespace CryptoDecision.BotService.ClientApi;

/// <summary>What OKX said about a key the customer just handed us.</summary>
public sealed record OkxKeyCheck(bool Ok, string? Permissions, string? Uid, string? Error);

/// <summary>
/// Checks a customer-supplied OKX key by reading /api/v5/account/config with it. Kept off
/// <see cref="Exchanges.OkxSignedClient"/>, which signs for the traded account on the order path.
/// </summary>
public sealed class OkxCredentialVerifier(
    OkxReadClient okx,
    ILogger<OkxCredentialVerifier> log)
{
    public async Task<OkxKeyCheck> CheckAsync(
        string apiKey, string secret, string passphrase, CancellationToken ct)
    {
        var creds = new OkxCreds(apiKey, secret, passphrase);
        var res   = await okx.GetAsync(creds, "/api/v5/account/config", ct);

        if (!res.Ok)
        {
            log.LogInformation("[ClientApi] Key check refused by OKX, code {Code}", res.Code);
            return new OkxKeyCheck(false, null, null, res.Error);
        }

        string? perm = null, uid = null;
        if (res.Data.ValueKind == JsonValueKind.Array && res.Data.GetArrayLength() > 0)
        {
            var first = res.Data[0];
            perm = first.TryGetProperty("perm", out var p) ? p.GetString() : null;
            uid  = first.TryGetProperty("uid",  out var u) ? u.GetString() : null;
        }

        // A read-only key authenticates fine, then fails at the first order.
        if (perm is null || !perm.Contains("trade", StringComparison.OrdinalIgnoreCase))
        {
            return new OkxKeyCheck(false, perm, uid,
                $"This key has '{perm ?? "no"}' permission. It needs Trade as well as Read. "
              + "Create a new key with both ticked — leave Withdraw off.");
        }

        // Warn, don't refuse: a withdraw flag here is more likely a misread than a bad key.
        if (perm.Contains("withdraw", StringComparison.OrdinalIgnoreCase))
        {
            log.LogWarning(
                "[ClientApi] The linked key reports WITHDRAW permission ({Perm}). Nothing here "
              + "can withdraw, but the customer was told to leave it off and should be asked "
              + "to replace this key with a read+trade one.", perm);
        }

        return new OkxKeyCheck(true, perm, uid, null);
    }
}
