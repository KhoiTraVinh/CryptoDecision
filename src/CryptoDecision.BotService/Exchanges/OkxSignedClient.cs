using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CryptoDecision.BotService.Exchanges;

/// <summary>An error OKX reported, carrying the exchange's own error code.</summary>
public sealed class OkxApiException(string code, string message) : Exception(message)
{
    /// <summary>OKX error code, or <c>HTTP_nnn</c> when the response was not an OKX envelope.</summary>
    public string Code { get; } = code;
}

/// <summary>
/// Signed transport for the OKX v5 REST API. Failures arrive as HTTP 200 with a non-zero
/// <c>code</c>, or per entry as <c>sCode</c>; the outer code is checked here, entries by callers.
/// </summary>
public sealed class OkxSignedClient(
    IHttpClientFactory factory,
    OkxOptions         opts,
    IOkxCredentialSource credentials,
    ILogger<OkxSignedClient> log)
{
    public const string HttpClientName = "okx";

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>GET a public (unauthenticated) endpoint.</summary>
    public Task<List<T>> GetPublicAsync<T>(string pathWithQuery, CancellationToken ct)
        => SendAsync<T>(HttpMethod.Get, pathWithQuery, body: null, signed: false, ct);

    /// <summary>GET a signed account endpoint.</summary>
    public Task<List<T>> GetPrivateAsync<T>(string pathWithQuery, CancellationToken ct)
        => SendAsync<T>(HttpMethod.Get, pathWithQuery, body: null, signed: true, ct);

    /// <summary>POST to a signed account endpoint.</summary>
    public Task<List<T>> PostPrivateAsync<T>(string path, object payload, CancellationToken ct)
        => SendAsync<T>(HttpMethod.Post, path, JsonSerializer.Serialize(payload, Json), signed: true, ct);

    private async Task<List<T>> SendAsync<T>(
        HttpMethod method, string pathWithQuery, string? body, bool signed, CancellationToken ct)
    {
        var http = factory.CreateClient(HttpClientName);

        using var req = new HttpRequestMessage(method, pathWithQuery);

        if (body is not null)
        {
            // No charset: OKX matches this header literally when validating a signed body.
            req.Content = new StringContent(body, Encoding.UTF8);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        if (signed)
        {
            var creds = await credentials.GetAsync(ct)
                ?? throw new OkxApiException("NO_CREDENTIALS",
                    "No OKX credentials are available, so no signed request can be made — "
                  + (credentials.DescribeRefusal() ?? "reason unknown."));

            // timestamp + verb + path-with-query + raw body; the secret is the raw HMAC key.
            var timestamp = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            var prehash   = timestamp + method.Method.ToUpperInvariant() + pathWithQuery + (body ?? "");

            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(creds.Secret));
            var signature  = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(prehash)));

            req.Headers.Add("OK-ACCESS-KEY",        creds.ApiKey);
            req.Headers.Add("OK-ACCESS-SIGN",       signature);
            req.Headers.Add("OK-ACCESS-TIMESTAMP",  timestamp);
            req.Headers.Add("OK-ACCESS-PASSPHRASE", creds.Passphrase);
        }

        // On public calls too, so instrument rules come from the book orders match against.
        if (opts.DemoTrading)
            req.Headers.Add("x-simulated-trading", "1");

        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);

        OkxEnvelope<T>? envelope = null;
        try
        {
            envelope = JsonSerializer.Deserialize<OkxEnvelope<T>>(text, Json);
        }
        catch (JsonException ex)
        {
            log.LogWarning("[OKX] Unparseable response from {Method} {Path}: {Err}",
                method.Method, pathWithQuery, ex.Message);
        }

        if (envelope is null)
            throw new OkxApiException(
                $"HTTP_{(int)resp.StatusCode}",
                $"OKX {method.Method} {pathWithQuery} returned {(int)resp.StatusCode} " +
                $"with a body that is not an OKX envelope: {Truncate(text)}");

        if (envelope.Code != "0")
        {
            // A failed order returns code "1"; the actionable reason is in data[0].sCode / sMsg.
            var entryCode    = (string?)null;
            var entryMessage = (string?)null;

            if (DescribePerEntryFailure(text) is { } detail)
            {
                entryCode    = detail.Code;
                entryMessage = detail.Message;
            }

            throw new OkxApiException(
                entryCode ?? envelope.Code,
                $"OKX rejected {method.Method} {pathWithQuery}: code={envelope.Code} " +
                $"msg={envelope.Msg ?? "(none)"}" +
                (entryCode is not null ? $" — sCode={entryCode} sMsg={entryMessage}" : "") +
                $" [raw: {Truncate(text)}]");
        }

        return envelope.Data ?? [];
    }

    /// <summary>First per-entry failure in a body, read from raw JSON since entry shapes differ per endpoint.</summary>
    private static (string Code, string Message)? DescribePerEntryFailure(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);

            if (!doc.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var entry in data.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;

                var sCode = entry.TryGetProperty("sCode", out var c) ? c.GetString() : null;
                if (string.IsNullOrEmpty(sCode) || sCode == "0") continue;

                var sMsg = entry.TryGetProperty("sMsg", out var m) ? m.GetString() : null;
                return (sCode, sMsg ?? "(no sMsg)");
            }
        }
        catch (JsonException) { /* the raw body is already in the caller's message */ }

        return null;
    }

    private static string Truncate(string s, int max = 300)
        => string.IsNullOrEmpty(s) ? "(empty)"
         : s.Length <= max ? s
         : s[..max] + "…";
}

/// <summary>The OKX v5 response wrapper; <c>code</c> "0" means success.</summary>
internal sealed record OkxEnvelope<T>(
    [property: JsonPropertyName("code")] string   Code,
    [property: JsonPropertyName("msg")]  string?  Msg,
    [property: JsonPropertyName("data")] List<T>? Data
);
