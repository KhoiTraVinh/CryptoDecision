using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Nethereum.ABI.EIP712;
using Nethereum.Signer;
using Nethereum.Signer.EIP712;
using Nethereum.Util;

namespace CryptoDecision.PolymarketService.Polymarket;

/// <summary>
/// Polymarket signatures: L1 EIP-712 ClobAuth (fetch API creds), L2 HMAC (private calls), and
/// EIP-712 Order. Constants match the official clients byte for byte; any change is rejected silently.
/// </summary>
public sealed class PolymarketSigner
{
    private const string AuthMessage = "This message attests that I control the given wallet";

    private readonly EthECKey _key;
    private readonly int _chainId;

    public string Address { get; }

    public PolymarketSigner(string privateKey, int chainId)
    {
        if (string.IsNullOrWhiteSpace(privateKey))
            throw new ArgumentException("private key is empty", nameof(privateKey));

        var normalised = privateKey.Trim();
        if (!normalised.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            normalised = "0x" + normalised;

        _key = new EthECKey(normalised);
        _chainId = chainId;
        Address = _key.GetPublicAddress();
    }

    /// <summary>ClobAuth signature for /auth/*. The domain has NO verifyingContract; adding one breaks recovery.</summary>
    public string SignClobAuth(long timestamp, int nonce)
    {
        var raw = new TypedDataRaw
        {
            Types = new Dictionary<string, MemberDescription[]>
            {
                ["EIP712Domain"] =
                [
                    new MemberDescription { Name = "name",    Type = "string"  },
                    new MemberDescription { Name = "version", Type = "string"  },
                    new MemberDescription { Name = "chainId", Type = "uint256" },
                ],
                ["ClobAuth"] =
                [
                    new MemberDescription { Name = "address",   Type = "address" },
                    new MemberDescription { Name = "timestamp", Type = "string"  },
                    new MemberDescription { Name = "nonce",     Type = "uint256" },
                    new MemberDescription { Name = "message",   Type = "string"  },
                ],
            },
            PrimaryType = "ClobAuth",
            DomainRawValues =
            [
                new MemberValue { TypeName = "string",  Value = "ClobAuthDomain" },
                new MemberValue { TypeName = "string",  Value = "1" },
                new MemberValue { TypeName = "uint256", Value = new BigInteger(_chainId) },
            ],
            Message =
            [
                new MemberValue { TypeName = "address", Value = Address },
                // A string, not a number: must match the POLY_TIMESTAMP header text exactly.
                new MemberValue { TypeName = "string",  Value = timestamp.ToString() },
                new MemberValue { TypeName = "uint256", Value = new BigInteger(nonce) },
                new MemberValue { TypeName = "string",  Value = AuthMessage },
            ],
        };

        return SignRaw(raw);
    }

    /// <summary>
    /// L2 HMAC over the bare path (no host, no query). The secret is base64-URL, which .NET
    /// will not decode as-is; the output is base64-URL but keeps its '=' padding.
    /// </summary>
    public static string BuildHmac(string secret, long timestamp, string method, string requestPath, string? body)
    {
        var normalised = secret.Replace('-', '+').Replace('_', '/');

        // Restore stripped padding, or FromBase64String throws.
        switch (normalised.Length % 4)
        {
            case 2: normalised += "=="; break;
            case 3: normalised += "="; break;
        }

        var message = timestamp.ToString() + method + requestPath + (body ?? string.Empty);

        using var hmac = new HMACSHA256(Convert.FromBase64String(normalised));
        var digest = hmac.ComputeHash(Encoding.UTF8.GetBytes(message));

        return Convert.ToBase64String(digest).Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Hashed for the typehash and sent verbatim inside an ERC-7739 signature.</summary>
    private const string ModernOrderType =
        "Order(uint256 salt,address maker,address signer,uint256 tokenId,uint256 makerAmount," +
        "uint256 takerAmount,uint8 side,uint8 signatureType,uint256 timestamp,bytes32 metadata,bytes32 builder)";

    private const string DomainType = "EIP712Domain(string name,string version,uint256 chainId,address verifyingContract)";

    /// <summary>ERC-7739 wrapper; the referenced Order type is appended after the primary type.</summary>
    private const string TypedDataSignType =
        "TypedDataSign(Order contents,string name,string version,uint256 chainId,address verifyingContract,bytes32 salt)"
        + ModernOrderType;

    /// <summary>Deposit Wallet (smart account) domain, as the official client declares it.</summary>
    private const string DepositWalletName = "DepositWallet";
    private const string DepositWalletVersion = "1";

    /// <summary>Deposit Wallet signature type: a contract account verified via ERC-1271.</summary>
    public const int SignatureTypePoly1271 = 3;

    /// <summary>
    /// Deposit Wallet order: ERC-7739 nested typed data (exchange domain outside, wallet domain in
    /// the message), suffixed with domain separator, contents hash, type string and its uint16 length.
    /// </summary>
    private string SignOrderAsDepositWallet(OrderStruct order, ExchangeDomain exchange)
    {
        var orderHash = Keccak(Concat(
            Keccak(Utf8(ModernOrderType)),
            Word(new BigInteger(order.Salt)),
            Word(order.Maker),
            Word(order.Signer),
            Word(BigInteger.Parse(order.TokenId)),
            Word(BigInteger.Parse(order.MakerAmount)),
            Word(BigInteger.Parse(order.TakerAmount)),
            Word(new BigInteger(order.SideCode)),
            Word(new BigInteger(order.SignatureType)),
            Word(BigInteger.Parse(order.Timestamp)),
            Bytes32(order.Metadata),
            Bytes32(order.Builder)));

        var domainSeparator = Keccak(Concat(
            Keccak(Utf8(DomainType)),
            Keccak(Utf8(exchange.Name)),
            Keccak(Utf8(exchange.Version)),
            Word(new BigInteger(_chainId)),
            Word(exchange.Address)));

        // The wallet's own domain travels inside the message, not as the outer domain.
        var wrapperHash = Keccak(Concat(
            Keccak(Utf8(TypedDataSignType)),
            orderHash,
            Keccak(Utf8(DepositWalletName)),
            Keccak(Utf8(DepositWalletVersion)),
            Word(new BigInteger(_chainId)),
            Word(order.Signer),
            Bytes32(Zero.Bytes32)));

        var digest = Keccak(Concat([0x19, 0x01], domainSeparator, wrapperHash));
        var signature = EthECDSASignature.CreateStringSignature(_key.SignAndCalculateV(digest));

        var typeBytes = Utf8(ModernOrderType);
        var length = ((ushort)typeBytes.Length).ToString("x4");

        return signature
             + Convert.ToHexString(domainSeparator).ToLowerInvariant()
             + Convert.ToHexString(orderHash).ToLowerInvariant()
             + Convert.ToHexString(typeBytes).ToLowerInvariant()
             + length;
    }

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
    private static byte[] Keccak(byte[] data) => Sha3Keccack.Current.CalculateHash(data);
    private static byte[] Bytes32(string hex) => Convert.FromHexString(hex[2..]);

    /// <summary>Left-pads to a 32-byte abi.encode word.</summary>
    private static byte[] Word(BigInteger value)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        var word = new byte[32];
        bytes.CopyTo(word, 32 - bytes.Length);
        return word;
    }

    private static byte[] Word(string address)
    {
        var word = new byte[32];
        Convert.FromHexString(address[2..]).CopyTo(word, 12);
        return word;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var result = new byte[parts.Sum(p => p.Length)];
        var offset = 0;
        foreach (var p in parts) { p.CopyTo(result, offset); offset += p.Length; }
        return result;
    }

    /// <summary>
    /// Signs the Order against <paramref name="exchange"/>. The wrong exchange yields
    /// "signature does not match order hash".
    /// </summary>
    public string SignOrder(OrderStruct order, ExchangeDomain exchange)
    {
        if (order.SignatureType == SignatureTypePoly1271)
            return SignOrderAsDepositWallet(order, exchange);

        // The legacy struct at a modern exchange gets "invalid order version".
        var (fields, values) = exchange.Modern ? ModernOrder(order) : LegacyOrder(order);

        var raw = new TypedDataRaw
        {
            Types = new Dictionary<string, MemberDescription[]>
            {
                ["EIP712Domain"] =
                [
                    new MemberDescription { Name = "name",              Type = "string"  },
                    new MemberDescription { Name = "version",           Type = "string"  },
                    new MemberDescription { Name = "chainId",           Type = "uint256" },
                    new MemberDescription { Name = "verifyingContract", Type = "address" },
                ],
                ["Order"] = fields,
            },
            PrimaryType = "Order",
            DomainRawValues = Domain(exchange),
            Message = values,
        };

        return SignRaw(raw);
    }

    /// <summary>The modern struct (<see cref="ModernOrderType"/>), typehash 0xbb86318a…18589.</summary>
    private static (MemberDescription[], MemberValue[]) ModernOrder(OrderStruct o) =>
    ([
        new MemberDescription { Name = "salt",          Type = "uint256" },
        new MemberDescription { Name = "maker",         Type = "address" },
        new MemberDescription { Name = "signer",        Type = "address" },
        new MemberDescription { Name = "tokenId",       Type = "uint256" },
        new MemberDescription { Name = "makerAmount",   Type = "uint256" },
        new MemberDescription { Name = "takerAmount",   Type = "uint256" },
        new MemberDescription { Name = "side",          Type = "uint8"   },
        new MemberDescription { Name = "signatureType", Type = "uint8"   },
        new MemberDescription { Name = "timestamp",     Type = "uint256" },
        new MemberDescription { Name = "metadata",      Type = "bytes32" },
        new MemberDescription { Name = "builder",       Type = "bytes32" },
    ],
    [
        new MemberValue { TypeName = "uint256", Value = new BigInteger(o.Salt) },
        new MemberValue { TypeName = "address", Value = o.Maker },
        new MemberValue { TypeName = "address", Value = o.Signer },
        new MemberValue { TypeName = "uint256", Value = BigInteger.Parse(o.TokenId) },
        new MemberValue { TypeName = "uint256", Value = BigInteger.Parse(o.MakerAmount) },
        new MemberValue { TypeName = "uint256", Value = BigInteger.Parse(o.TakerAmount) },
        new MemberValue { TypeName = "uint8",   Value = o.SideCode },
        new MemberValue { TypeName = "uint8",   Value = o.SignatureType },
        new MemberValue { TypeName = "uint256", Value = BigInteger.Parse(o.Timestamp) },
        new MemberValue { TypeName = "bytes32", Value = Convert.FromHexString(o.Metadata[2..]) },
        new MemberValue { TypeName = "bytes32", Value = Convert.FromHexString(o.Builder[2..]) },
    ]);

    /// <summary>The legacy struct, typehash 0xa852566c…9767c.</summary>
    private static (MemberDescription[], MemberValue[]) LegacyOrder(OrderStruct o) =>
    ([
        new MemberDescription { Name = "salt",          Type = "uint256" },
        new MemberDescription { Name = "maker",         Type = "address" },
        new MemberDescription { Name = "signer",        Type = "address" },
        new MemberDescription { Name = "taker",         Type = "address" },
        new MemberDescription { Name = "tokenId",       Type = "uint256" },
        new MemberDescription { Name = "makerAmount",   Type = "uint256" },
        new MemberDescription { Name = "takerAmount",   Type = "uint256" },
        new MemberDescription { Name = "expiration",    Type = "uint256" },
        new MemberDescription { Name = "nonce",         Type = "uint256" },
        new MemberDescription { Name = "feeRateBps",    Type = "uint256" },
        new MemberDescription { Name = "side",          Type = "uint8"   },
        new MemberDescription { Name = "signatureType", Type = "uint8"   },
    ],
    [
        new MemberValue { TypeName = "uint256", Value = new BigInteger(o.Salt) },
        new MemberValue { TypeName = "address", Value = o.Maker },
        new MemberValue { TypeName = "address", Value = o.Signer },
        new MemberValue { TypeName = "address", Value = o.Taker },
        new MemberValue { TypeName = "uint256", Value = BigInteger.Parse(o.TokenId) },
        new MemberValue { TypeName = "uint256", Value = BigInteger.Parse(o.MakerAmount) },
        new MemberValue { TypeName = "uint256", Value = BigInteger.Parse(o.TakerAmount) },
        new MemberValue { TypeName = "uint256", Value = BigInteger.Parse(o.Expiration) },
        new MemberValue { TypeName = "uint256", Value = BigInteger.Parse(o.Nonce) },
        new MemberValue { TypeName = "uint256", Value = BigInteger.Parse(o.FeeRateBps) },
        new MemberValue { TypeName = "uint8",   Value = o.SideCode },
        new MemberValue { TypeName = "uint8",   Value = o.SignatureType },
    ]);

    private MemberValue[] Domain(ExchangeDomain exchange) =>
    [
        new MemberValue { TypeName = "string",  Value = exchange.Name },
        new MemberValue { TypeName = "string",  Value = exchange.Version },
        new MemberValue { TypeName = "uint256", Value = new BigInteger(_chainId) },
        new MemberValue { TypeName = "address", Value = exchange.Address },
    ];

    private string SignRaw(TypedDataRaw raw)
    {
        // EncodeTypedDataRaw returns 0x1901 || domainSeparator || hashStruct.
        var encoded = Eip712TypedDataSigner.Current.EncodeTypedDataRaw(raw);
        var hash = Sha3Keccack.Current.CalculateHash(encoded);
        return EthECDSASignature.CreateStringSignature(_key.SignAndCalculateV(hash));
    }
}
