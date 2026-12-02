using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CryptoDecision.PolymarketService.Polymarket;

/// <summary>
/// Gamma is Polymarket's public catalogue - no key, no auth. This bot asks it which esports
/// match markets are open right now and how much has traded through them.
/// </summary>
public sealed class GammaClient(
    HttpClient http,
    IOptions<PolymarketOptions> options,
    ILogger<GammaClient> log)
{
    private readonly PolymarketOptions _opt = options.Value;

    /// <summary>
    /// Market kinds that are not a match/map/series winner. Their prices mean something else,
    /// so a 1c ask on a handicap line is not the same bet.
    /// </summary>
    private static readonly string[] ExcludedKinds =
        ["handicap", "over/under", "total rounds", "total maps", "games total", "correct score", "o/u", "spread"];

    /// <summary>
    /// Whether an outcome label is a Yes/No or Over/Under leg rather than a team name — what
    /// separates a match winner from a side market.
    /// </summary>
    private static bool IsBinaryLabel(string outcome) =>
        outcome.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
        outcome.Equals("no", StringComparison.OrdinalIgnoreCase) ||
        outcome.Equals("over", StringComparison.OrdinalIgnoreCase) ||
        outcome.Equals("under", StringComparison.OrdinalIgnoreCase);

    /// <summary>Canonical game names and the prefixes/tag labels that map to them.</summary>
    private static readonly (string Game, string[] Aliases)[] GameAliases =
    [
        ("Counter-Strike", ["counter-strike", "counter strike", "counter strike 2", "cs", "cs2", "csgo"]),
        ("LoL",            ["lol", "league of legends", "msi", "lol worlds", "lec"]),
        ("Dota 2",         ["dota 2", "dota2", "dota"]),
        ("Valorant",       ["valorant", "vct"]),
    ];

    /// <summary>
    /// The canonical game for a market: question prefix first, event tags second, raw prefix
    /// if neither matches. The prefix wins because events are sometimes mis-tagged; tags only
    /// matter for tournament-named markets whose question does not name the game.
    /// </summary>
    private static string ResolveGame(string question, IReadOnlyList<(int Id, string Label)> tags)
    {
        var prefix = question.Split(':')[0].Trim();

        foreach (var (game, aliases) in GameAliases)
            if (aliases.Any(a => prefix.Equals(a, StringComparison.OrdinalIgnoreCase)))
                return game;

        foreach (var (game, aliases) in GameAliases)
            if (tags.Any(t => aliases.Any(a => t.Label.Equals(a, StringComparison.OrdinalIgnoreCase))))
                return game;

        return prefix;
    }

    /// <summary>The tags on an event (id and label), where Gamma records the competition.</summary>
    private static IReadOnlyList<(int Id, string Label)> EventTags(JsonElement ev)
    {
        if (!ev.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array) return [];

        var found = new List<(int, string)>();
        foreach (var t in tags.EnumerateArray())
        {
            if (!t.TryGetProperty("id", out var idEl)) continue;

            // Gamma returns tag ids as strings on events and as numbers elsewhere.
            var id = idEl.ValueKind switch
            {
                JsonValueKind.Number => idEl.TryGetInt32(out var n) ? n : 0,
                JsonValueKind.String => int.TryParse(idEl.GetString(), out var s) ? s : 0,
                _ => 0,
            };
            if (id == 0) continue;

            var label = t.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String
                ? l.GetString()!
                : id.ToString();

            found.Add((id, label));
        }

        return found;
    }

    /// <summary>Counters for one scan. A class rather than ref parameters, which async forbids.</summary>
    private sealed class Skipped
    {
        public int Kind, Volume, Window, Game;
    }

    /// <summary>
    /// Every open esports market worth watching. related_tags=true pulls the children of the
    /// Esports tag without enumerating them.
    /// </summary>
    public async Task<IReadOnlyList<EsportsMarket>> FetchMarketsAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var results = new List<EsportsMarket>();
        var skipped = new Skipped();

        for (var offset = 0; offset < 2000; offset += 100)
        {
            var url = $"{_opt.GammaUrl}/events?tag_id={_opt.EsportsTagId}&related_tags=true&closed=false" +
                      $"&limit=100&offset={offset}&order=startDate&ascending=false";

            int onPage;
            try
            {
                onPage = await ReadPageAsync(url, results, now, skipped, ct);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Gamma page at offset {Offset} failed; using what we have", offset);
                break;
            }

            if (onPage < 100) break;
        }

        log.LogInformation(
            "Gamma scan: {Kept} markets kept; skipped {Kind} by kind, {Game} by game, " +
            "{Volume} under ${MinVolume} volume, {Window} outside the time window",
            results.Count, skipped.Kind, skipped.Game, skipped.Volume, _opt.MinVolumeUsd, skipped.Window);

        return results;
    }

    private EsportsMarket? Map(JsonElement m, IReadOnlyList<(int Id, string Label)> leagues, DateTimeOffset now, Skipped skipped)
    {
        ref var skippedKind = ref skipped.Kind;
        ref var skippedVolume = ref skipped.Volume;
        ref var skippedWindow = ref skipped.Window;
        ref var skippedGame = ref skipped.Game;
        if (Bool(m, "closed") == true) return null;
        if (Bool(m, "active") == false) return null;
        if (Bool(m, "enableOrderBook") == false) return null;
        if (Bool(m, "acceptingOrders") == false) return null;

        var conditionId = Str(m, "conditionId") ?? Str(m, "condition_id");
        var question = Str(m, "question") ?? "";
        if (string.IsNullOrEmpty(conditionId) || string.IsNullOrEmpty(question)) return null;

        var outcomes = JsonArrayOfStrings(m, "outcomes");
        var tokenIds = JsonArrayOfStrings(m, "clobTokenIds");

        // A mismatch means we cannot say which token is which outcome. Never guess.
        if (tokenIds.Count == 0 || tokenIds.Count != outcomes.Count) return null;

        // Two outcomes only, so the other side is the complement.
        if (tokenIds.Count != 2) return null;

        string? game;

        {
            // A winner market's outcomes are two team names; side markets carry Yes/No or
            // Over/Under. This catches tournament-named matches a prefix list would miss.
            if (IsBinaryLabel(outcomes[0]) || IsBinaryLabel(outcomes[1]))
            {
                skippedKind++;
                return null;
            }

            var lower = question.ToLowerInvariant();
            if (ExcludedKinds.Any(k => lower.Contains(k)))
            {
                skippedKind++;
                return null;
            }

            game = ResolveGame(question, leagues);
        }

        // The Esports tag admits every title Polymarket lists; only configured games are
        // played. Applied to the resolved game (prefix or tags), not the raw prefix, so an
        // unrecognised game is dropped rather than silently using fallback thresholds.
        if (_opt.Games.Length > 0 && !_opt.Games.Contains(game, StringComparer.OrdinalIgnoreCase))
        {
            skippedGame++;
            return null;
        }

        var volume = Dec(m, "volumeNum") ?? Dec(m, "volume") ?? 0m;
        if (volume < _opt.MinVolumeUsd)
        {
            skippedVolume++;
            return null;
        }

        var endDate = Date(m, "endDate") ?? Date(m, "end_date_iso");
        if (endDate is not null)
        {
            var minutesLeft = (endDate.Value - now).TotalMinutes;

            if (minutesLeft < _opt.MinMinutesToEnd || minutesLeft > _opt.MaxHoursToEnd * 60)
            {
                skippedWindow++;
                return null;
            }
        }

        return new EsportsMarket(
            conditionId, question, Str(m, "slug") ?? "", game,
            outcomes, tokenIds,
            Bool(m, "negRisk") ?? Bool(m, "neg_risk") ?? false,
            endDate, volume);
    }

    /// <summary>
    /// Reads one page of events and maps it in place, returning how many events it held.
    /// Mapping happens inside the JsonDocument's scope so the page is never cloned onto the
    /// heap — large pages can exceed the container's memory limit.
    /// </summary>
    private async Task<int> ReadPageAsync(
        string url, List<EsportsMarket> results, DateTimeOffset now, Skipped skipped, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        var page = doc.RootElement;
        if (page.ValueKind != JsonValueKind.Array) return 0;

        foreach (var ev in page.EnumerateArray())
        {
            if (!ev.TryGetProperty("markets", out var markets) || markets.ValueKind != JsonValueKind.Array)
                continue;

            // Competition lives on the event, not the market, so it is read once here.
            var leagues = EventTags(ev);

            foreach (var m in markets.EnumerateArray())
            {
                var outcome = Map(m, leagues, now, skipped);
                if (outcome is not null) results.Add(outcome);
            }
        }

        return page.GetArrayLength();
    }

    // -- Gamma returns some fields as JSON-encoded strings; read both shapes. ---

    private static IReadOnlyList<string> JsonArrayOfStrings(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var v)) return [];

        if (v.ValueKind == JsonValueKind.Array)
            return v.EnumerateArray().Select(x => x.ToString()).ToList();

        if (v.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var doc = JsonDocument.Parse(v.GetString() ?? "[]");
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    return doc.RootElement.EnumerateArray().Select(x => x.ToString()).ToList();
            }
            catch (JsonException)
            {
                // A market we cannot map is a market we skip.
            }
        }

        return [];
    }

    private static string? Str(JsonElement p, string name) =>
        p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Bool(JsonElement p, string name) =>
        p.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static decimal? Dec(JsonElement p, string name)
    {
        if (!p.TryGetProperty(name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetDecimal(out var d) ? d : null,
            JsonValueKind.String => decimal.TryParse(v.GetString(), System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : null,
            _ => null,
        };
    }

    private static DateTimeOffset? Date(JsonElement p, string name)
    {
        var s = Str(p, name);
        return DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal, out var d) ? d : null;
    }
}
