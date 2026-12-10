using CryptoDecision.IngestionService.Models;

namespace CryptoDecision.IngestionService.Normalization;

/// <summary>Maps an exchange's wire-format trade to the internal <see cref="Trade"/>.</summary>
public interface ITradeNormalizer<in TRaw>
{
    Trade Normalize(TRaw raw);
}
