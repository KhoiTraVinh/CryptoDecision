using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CryptoDecision.PolymarketService.Polymarket;

/// <summary>Gamma, Polymarket's public catalogue: which esports match markets are open, and their volume.</summary>
public sealed class GammaClient(
    HttpClient http,
    IOptions<PolymarketOptions> options,
    ILogger<GammaClient> log)
{
    private readonly PolymarketOptions _opt = options.Value;

    /// <summary>Side-market kinds; a 1c ask on a handicap line is not the same bet as on a winner.</summary>
    private static readonly string[] ExcludedKinds =
        ["handicap", "over/under", "total rounds", "total maps", "games total", "correct score", "o/u", "spread"];

    /// <summary>Yes/No or Over/Under labels mark a side market; a winner market has two team names.</summary>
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
    /// Canonical game: question prefix, then event tags, then the raw prefix. The prefix wins
    /// because events are sometimes mis-tagged.
    /// </summary>
    private static string ResolveGame(string question, IReadOnlyList<string> tags)
    {
        var prefix = question.Split(':')[0].Trim();

        foreach (var (game, aliases) in GameAliases)
            if (aliases.Any(a => prefix.Equals(a, StringComparison.OrdinalIgnoreCase)))
                return game;

        foreach (var (game, aliases) in GameAliases)
            if (tags.Any(t => aliases.Contains(t, StringComparer.OrdinalIgnoreCase)))
                return game;

        return prefix;
    }

    /// <summary>Labels of the event's tags; they live on the event, not the market.</summary>
    private static IReadOnlyList<string> EventTags(JsonElement ev)
    {
        if (!ev.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array) return [];

        return tags.EnumerateArray().Select(t => Str(t, "label")).OfType<string>().ToList();
    }

    /// <summary>One page of 100 open esports events. related_tags=true includes the Esports child tags.</summary>
    private string EventsUrl(int offset) =>
        $"{_opt.GammaUrl}/events?tag_id={_opt.EsportsTagId}&related_tags=true&closed=false" +
        $"&limit=100&offset={offset}&order=startDate&ascending=false";

    /// <summary>Skip counters for one scan; a class because async methods cannot take refs.</summary>
    private sealed class Skipped
    {
        public int Kind, Volume, Window, Game;
    }

    /// <summary>Open esports markets worth watching.</summary>
    public async Task<IReadOnlyList<EsportsMarket>> FetchMarketsAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var results = new List<EsportsMarket>();
        var skipped = new Skipped();

        for (var offset = 0; offset < 2000; offset += 100)
        {
            int onPage;
            try
            {
                onPage = await ReadPageAsync(EventsUrl(offset), results, now, skipped, ct);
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

    private EsportsMarket? Map(JsonElement m, IReadOnlyList<string> eventTags, DateTimeOffset now, Skipped skipped)
    {
        if (Bool(m, "closed") == true) return null;
        if (Bool(m, "active") == false) return null;
        if (Bool(m, "enableOrderBook") == false) return null;
        if (Bool(m, "acceptingOrders") == false) return null;

        var conditionId = Str(m, "conditionId") ?? Str(m, "condition_id");
        var question = Str(m, "question") ?? "";
        if (string.IsNullOrEmpty(conditionId) || string.IsNullOrEmpty(question)) return null;

        var outcomes = JsonArrayOfStrings(m, "outcomes");
        var tokenIds = JsonArrayOfStrings(m, "clobTokenIds");

        // A mismatch means we cannot say which token is which outcome.
        if (tokenIds.Count != 2 || outcomes.Count != 2) return null;

        if (IsBinaryLabel(outcomes[0]) || IsBinaryLabel(outcomes[1]))
        {
            skipped.Kind++;
            return null;
        }

        var lower = question.ToLowerInvariant();
        if (ExcludedKinds.Any(k => lower.Contains(k)))
        {
            skipped.Kind++;
            return null;
        }

        var game = ResolveGame(question, eventTags);

        // Filter on the resolved game, so an unrecognised one is dropped instead of using fallback thresholds.
        if (!_opt.Games.Contains(game, StringComparer.OrdinalIgnoreCase))
        {
            skipped.Game++;
            return null;
        }

        var volume = Dec(m, "volumeNum") ?? Dec(m, "volume") ?? 0m;
        if (volume < _opt.MinVolumeUsd)
        {
            skipped.Volume++;
            return null;
        }

        var endDate = Date(m, "endDate") ?? Date(m, "end_date_iso");
        if (endDate is not null)
        {
            var minutesLeft = (endDate.Value - now).TotalMinutes;

            if (minutesLeft < _opt.MinMinutesToEnd || minutesLeft > _opt.MaxHoursToEnd * 60)
            {
                skipped.Window++;
                return null;
            }
        }

        return new EsportsMarket(
            conditionId, question, game,
            outcomes, tokenIds,
            Bool(m, "negRisk") ?? Bool(m, "neg_risk") ?? false,
            volume);
    }

    /// <summary>
    /// Maps one page of events in place and returns its event count. Mapped inside the
    /// JsonDocument scope so large pages are never cloned (memory limit).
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

            var eventTags = EventTags(ev);

            foreach (var m in markets.EnumerateArray())
                if (Map(m, eventTags, now, skipped) is { } market) results.Add(market);
        }

        return page.GetArrayLength();
    }

    /// <summary>
    /// Open BO3/BO5 series for <paramref name="games"/> that started in the last <paramref name="maxHours"/>
    /// hours: the series (moneyline) market and its game-winner (child_moneyline) markets.
    /// Throws on a failed page, so a read error never looks like "no series".
    /// </summary>
    public async Task<IReadOnlyList<EsportsSeries>> FetchSeriesAsync(
        IReadOnlySet<string> games, double maxHours, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var found = new List<EsportsSeries>();

        for (var offset = 0; offset < 2000; offset += 100)
        {
            using var response = await http.GetAsync(EventsUrl(offset), HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Gamma /events did not return an array");

            foreach (var ev in doc.RootElement.EnumerateArray())
                if (MapSeries(ev, games, now, maxHours) is { } s) found.Add(s);

            if (doc.RootElement.GetArrayLength() < 100) break;
        }

        return found;
    }

    private static EsportsSeries? MapSeries(JsonElement ev, IReadOnlySet<string> games, DateTimeOffset now, double maxHours)
    {
        if (!ev.TryGetProperty("markets", out var markets) || markets.ValueKind != JsonValueKind.Array) return null;

        var title = Str(ev, "title") ?? "";
        var game = ResolveGame(title, EventTags(ev));
        if (!games.Contains(game)) return null;

        JsonElement? series = null;
        var kids = new List<JsonElement>();
        foreach (var m in markets.EnumerateArray())
        {
            var kind = Str(m, "sportsMarketType");
            if (kind == "moneyline") { if (series is not null) return null; series = m; }
            else if (kind == "child_moneyline") kids.Add(m);
        }
        if (series is not { } s || kids.Count == 0) return null;

        var start = StartTime(s) ?? StartTime(ev);
        if (start is null || start > now || now - start > TimeSpan.FromHours(maxHours)) return null;

        var teams = JsonArrayOfStrings(s, "outcomes");
        var conditionId = Str(s, "conditionId");
        if (teams.Count != 2 || string.IsNullOrEmpty(conditionId)) return null;

        var gamesOut = new List<SeriesGame>();
        foreach (var m in kids)
        {
            var outs = JsonArrayOfStrings(m, "outcomes");
            var tokens = JsonArrayOfStrings(m, "clobTokenIds");
            if (string.IsNullOrEmpty(Str(m, "conditionId")) || outs.Count != 2 || tokens.Count != 2) continue;

            var open = Bool(m, "closed") != true && Bool(m, "active") != false
                       && Bool(m, "enableOrderBook") != false && Bool(m, "acceptingOrders") != false;
            gamesOut.Add(new SeriesGame(Str(m, "question") ?? "", outs, tokens,
                Bool(m, "negRisk") ?? false, open, StartTime(m) ?? start.Value));
        }

        return new EsportsSeries(title, game, start.Value, conditionId, teams, gamesOut);
    }

    /// <summary>
    /// Matches tagged <paramref name="tag"/> that started between <paramref name="from"/> and
    /// <paramref name="to"/>, open or closed. Throws on a failed page.
    /// </summary>
    public async Task<IReadOnlyList<FootballMatch>> FetchFootballAsync(
        string tag, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var found = new List<FootballMatch>();
        if (from >= to) return found;

        static string Iso(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        for (var offset = 0; offset < 5000; offset += 100)
        {
            using var response = await http.GetAsync(
                $"{_opt.GammaUrl}/events?tag_slug={Uri.EscapeDataString(tag)}&limit=100&offset={offset}" +
                $"&order=startTime&ascending=true&start_time_min={Iso(from)}&start_time_max={Iso(to)}",
                HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Gamma /events did not return an array");

            foreach (var ev in doc.RootElement.EnumerateArray())
                if (MapFootball(ev) is { } m && m.Start <= to) found.Add(m);

            if (doc.RootElement.GetArrayLength() < 100) break;
        }

        return found;
    }

    private static FootballMatch? MapFootball(JsonElement ev)
    {
        if (!ev.TryGetProperty("markets", out var markets) || markets.ValueKind != JsonValueKind.Array) return null;

        var teams = new List<FootballTeam>();
        var resolved = true;
        DateTimeOffset? start = null;
        foreach (var m in markets.EnumerateArray().Where(m => Str(m, "sportsMarketType") == "moneyline"))
        {
            var name = Str(m, "groupItemTitle") ?? "";
            if (name.StartsWith("Draw", StringComparison.OrdinalIgnoreCase)) continue;

            var tokens = JsonArrayOfStrings(m, "clobTokenIds");
            var prices = JsonArrayOfStrings(m, "outcomePrices");
            var outcomes = JsonArrayOfStrings(m, "outcomes");
            if (tokens.Count != 2 || outcomes.Count != 2 || !outcomes[0].Equals("Yes", StringComparison.OrdinalIgnoreCase)) return null;

            start ??= StartTime(m);
            var fee = m.TryGetProperty("feeSchedule", out var f) && f.ValueKind == JsonValueKind.Object ? Dec(f, "rate") ?? 0m : 0m;
            var closed = Bool(m, "closed") == true;
            resolved &= closed;
            bool? won = !closed || prices.Count != 2 ? null : prices[0] switch { "1" => true, "0" => false, _ => null };
            teams.Add(new FootballTeam(name, tokens[0], fee, won));
        }

        return teams.Count == 2 && start is { } s && Str(ev, "id") is { Length: > 0 } id
            ? new FootballMatch(id, Str(ev, "title") ?? "", s, teams[0], teams[1], resolved)
            : null;
    }

    /// <summary>gameStartTime ("2026-12-19 17:15:00+00"), else startTime.</summary>
    private static DateTimeOffset? StartTime(JsonElement p)
    {
        var s = Str(p, "gameStartTime") ?? Str(p, "startTime");
        if (string.IsNullOrEmpty(s)) return null;
        if (s.Length > 3 && (s[^3] == '+' || s[^3] == '-')) s += ":00";   // "+00" -> "+00:00"
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var d) ? d : null;
    }

    // Gamma returns some fields as JSON-encoded strings; read both shapes.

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
                // Unmappable market: skipped.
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
            JsonValueKind.String => decimal.TryParse(v.GetString(), NumberStyles.Any,
                CultureInfo.InvariantCulture, out var s) ? s : null,
            _ => null,
        };
    }

    private static DateTimeOffset? Date(JsonElement p, string name)
    {
        var s = Str(p, name);
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal, out var d) ? d : null;
    }
}
