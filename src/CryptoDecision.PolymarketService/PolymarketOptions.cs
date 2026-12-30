using System.Globalization;

namespace CryptoDecision.PolymarketService;

/// <summary>Esports bot settings, bound from "Polymarket"; each is overridable as <c>Polymarket__Name</c>.</summary>
public sealed class PolymarketOptions
{
    public const string Section = "Polymarket";

    /// <summary>Polymarket's minimum order size, in shares.</summary>
    public const decimal MinOrderShares = 5m;

    // Wallet

    /// <summary>Self-custody wallet key (the CLOB needs EIP-712 signatures). Never commit it.</summary>
    public string PrivateKey { get; set; } = "";

    /// <summary>
    /// 0 = EOA, 1 = POLY_PROXY (email/Magic), 2 = POLY_GNOSIS_SAFE (Safe proxy holds funds),
    /// 3 = POLY_1271 (Deposit Wallet, both maker and signer). Check with FunderAddress first when orders fail.
    /// </summary>
    public int SignatureType { get; set; } = 2;

    /// <summary>The address holding funds and shares (the maker): the Deposit-page address; empty for type 0.</summary>
    public string FunderAddress { get; set; } = "";

    // Safety

    /// <summary>Scan and decide but send nothing.</summary>
    public bool DryRun { get; set; } = true;

    /// <summary>USD per entry, a ceiling: whole shares only (20 at 1c, 6 at 3c).</summary>
    public decimal StakeUsd { get; set; } = 0.20m;

    // Favourite ladder (FavouriteLadderWorker), independent of the 1c entries above

    /// <summary>Games the favourite ladder runs on, e.g. "Dota 2,LoL"; empty = off.</summary>
    public string LadderGamesCsv { get; set; } = "";
    public HashSet<string> LadderGames { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The ladder's own arm switch; true logs the orders it would rest and sends nothing.</summary>
    public bool LadderDryRun { get; set; } = true;

    /// <summary>Series (BO3/BO5) price just before the start that makes a team the favourite.</summary>
    public decimal LadderMinSeriesPrice { get; set; } = 0.75m;

    /// <summary>"price:shares" rungs on the favourite in each game market, highest first.</summary>
    public string LadderRungsCsv { get; set; } = "0.25:5,0.20:5,0.15:6,0.10:10,0.05:20";
    public List<(decimal Price, decimal Shares)> LadderRungs { get; } = [];

    /// <summary>
    /// "price:fraction" take-profits, each a fraction of the shares the ladder BOUGHT on that token;
    /// what is left is held to resolution. Empty = hold everything. Each level sells once (at least
    /// 5 shares, the exchange minimum, while that many are left).
    /// </summary>
    public string LadderTakeProfitCsv { get; set; } = "0.80:0.2,0.85:0.2,0.90:0.2,0.95:0.2";
    public List<(decimal Price, decimal Fraction)> LadderTakeProfit { get; } = [];

    /// <summary>
    /// Most the ladder keeps resting at once, in USD, counted from the open orders the exchange
    /// reports (not a daily sum: rungs that never fill are cancelled when their game ends). 0 = no cap.
    /// </summary>
    public decimal LadderMaxOpenUsd { get; set; } = 60m;

    /// <summary>Series that started longer ago than this are left alone.</summary>
    public double LadderMaxSeriesHours { get; set; } = 10;

    /// <summary>A resting buy of <see cref="FavouriteLadderWorker"/>; the 1c entry logic leaves these alone.</summary>
    public bool IsLadderOrderPrice(decimal price) =>
        IsBothSidesPrice(price) || (LadderGames.Count > 0 && LadderRungs.Any(r => Math.Abs(r.Price - price) < 0.0005m));

    // Both sides (FavouriteLadderWorker, armed by LadderDryRun): one cheap buy on each team of every game

    /// <summary>Games that get one buy per team at <see cref="BothSidesPrice"/>, e.g. "LoL"; empty = off.</summary>
    public string BothSidesGamesCsv { get; set; } = "";
    public HashSet<string> BothSidesGames { get; } = new(StringComparer.OrdinalIgnoreCase);

    public decimal BothSidesPrice { get; set; } = 0.05m;
    public decimal BothSidesShares { get; set; } = 20m;

    /// <summary>
    /// Everything bought is sold here. Must differ from every 1c take-profit price: the price is
    /// what tells the two strategies' sales on one token apart.
    /// </summary>
    public decimal BothSidesExitPrice { get; set; } = 0.71m;

    /// <summary>Most these bids keep resting at once, in USD, apart from <see cref="LadderMaxOpenUsd"/>. 0 = no cap.</summary>
    public decimal BothSidesMaxOpenUsd { get; set; } = 40m;

    public bool IsBothSidesPrice(decimal price) =>
        BothSidesGames.Count > 0 && Math.Abs(price - BothSidesPrice) < 0.0005m;

    /// <summary>A sale at a 1c take-profit price: the 1c entries', not the both-sides buys'.</summary>
    public bool IsOneCentSalePrice(decimal price) =>
        TakeProfitLadder.Any(r => Math.Abs(r.Price - price) < 0.005m);

    // Football trial (FootballTrialWorker): logs only, there is no switch that makes it trade

    /// <summary>Polymarket tag of the competition to follow, e.g. "ucl"; empty = off.</summary>
    public string FootballTag { get; set; } = "";

    /// <summary>USD imagined on the weaker team per match, and the most a share may cost (at 0.20, $1 buys 5).</summary>
    public decimal FootballStakeUsd { get; set; } = 1m;
    public decimal FootballMaxPrice { get; set; } = 0.20m;

    /// <summary>Matches from this day on count towards the trial's totals.</summary>
    public DateTimeOffset FootballSince { get; set; } = new(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Per-game <see cref="StakeUsd"/>, as <c>"Dota 2=5,LoL=5"</c>.</summary>
    public string StakeByGameCsv { get; set; } = "";

    public Dictionary<string, decimal> StakeByGame { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Stake during the night window instead of <see cref="StakeUsd"/>; 0 disables the schedule.</summary>
    public decimal NightStakeUsd { get; set; } = 0m;

    /// <summary>Night window start, local hour, inclusive.</summary>
    public int NightStartHour { get; set; } = 22;

    /// <summary>Night window end, local hour, exclusive; below the start it wraps past midnight.</summary>
    public int NightEndHour { get; set; } = 6;

    /// <summary>Local clock offset from UTC (7 = Vietnam). Fixed because the runtime image has no tzdata.</summary>
    public int LocalUtcOffsetHours { get; set; } = 7;

    /// <summary>Per-game <see cref="NightStakeUsd"/>, as <c>"Dota 2=0.5,LoL=0.5"</c>.</summary>
    public string NightStakeByGameCsv { get; set; } = "";

    public Dictionary<string, decimal> NightStakeByGame { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Stake for a game at a time. Read at placement only, so resting orders keep their queue position.</summary>
    public decimal StakeFor(DateTimeOffset utcNow, string game)
    {
        var day = StakeByGame.TryGetValue(game, out var perGame) ? perGame : StakeUsd;

        var scheduled = NightStakeUsd > 0 || NightStakeByGame.Count > 0;
        if (!scheduled || NightStartHour == NightEndHour) return day;

        var hour = utcNow.ToOffset(TimeSpan.FromHours(LocalUtcOffsetHours)).Hour;
        var inWindow = NightStartHour < NightEndHour
            ? hour >= NightStartHour && hour < NightEndHour
            : hour >= NightStartHour || hour < NightEndHour;

        if (!inWindow) return day;
        if (NightStakeByGame.TryGetValue(game, out var night)) return night;

        // With no global night stake, the window applies only to games that named themselves.
        return NightStakeUsd > 0 ? NightStakeUsd : day;
    }

    public string StakeSummary()
    {
        var byGame = StakeByGame.Count == 0
            ? ""
            : " (" + string.Join(", ", StakeByGame
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{kv.Key}=${kv.Value}")) + ")";

        if ((NightStakeUsd <= 0 && NightStakeByGame.Count == 0) || NightStartHour == NightEndHour)
            return $"${StakeUsd}{byGame} all day";

        var window = $"{NightStartHour:00}:00-{NightEndHour:00}:00 (UTC{LocalUtcOffsetHours:+#;-#;+0})";
        var overrides = NightStakeByGame.Count == 0
            ? ""
            : ", except " + string.Join(", ", NightStakeByGame
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{kv.Key}=${kv.Value}"));
        var baseline = NightStakeUsd > 0 ? $"${NightStakeUsd}" : $"${StakeUsd}";

        return $"{baseline} in {window}{overrides}, ${StakeUsd}{byGame} otherwise";
    }

    /// <summary>USD cap per UTC day, counted in memory (a restart resets it); 0 disables.</summary>
    public decimal MaxDailyUsd { get; set; } = 15m;

    // Strategy

    /// <summary>
    /// Buy levels, each a disjoint band (0.03 fires for asks in (0.01, 0.03]). Arrays default
    /// empty because the binder appends to existing items; defaults are set in <see cref="Validate"/>.
    /// </summary>
    public decimal[] EntryPrices { get; set; } = [];

    /// <summary>CSV replacement for <see cref="EntryPrices"/>; indexed env vars leave stale entries when a list shrinks.</summary>
    public string EntryPricesCsv { get; set; } = "";

    /// <summary>Lowest allowed level: below a cent one tick is a large fraction of the value.</summary>
    public decimal MinAskPrice { get; set; } = 0.01m;

    /// <summary>Arm a side once its ask falls to this (dollars; 1.0 arms immediately).</summary>
    public decimal ArmBelowAsk { get; set; } = 0.09m;

    /// <summary>Allow resting on both outcomes when the match swings.</summary>
    public bool RestBothSides { get; set; } = true;

    /// <summary>Skip markets that have traded less than this.</summary>
    public decimal MinVolumeUsd { get; set; } = 25_000m;

    /// <summary>Games to play, matched against the resolved game.</summary>
    public string[] Games { get; set; } = [];

    /// <summary>CSV form of <see cref="Games"/>, e.g. <c>"Dota 2,LoL"</c>; replaces it when set.</summary>
    public string GamesCsv { get; set; } = "";

    /// <summary>Games whose level may be re-armed after the exchange cancels the order; empty disables.</summary>
    public string ReArmGamesCsv { get; set; } = "";

    public HashSet<string> ReArmGames { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Games that get a take-profit ladder; empty means buy-and-hold. Backtest: break-even vs
    /// holding at 0.80+ (lower variance only), and holding wins clearly below 0.80.
    /// </summary>
    public string TakeProfitGamesCsv { get; set; } = "";

    public HashSet<string> TakeProfitGames { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Rungs as <c>price:fraction</c>, e.g. <c>"0.80:0.25,0.90:0.25"</c>; fractions of the original
    /// position, summing to at most 1. The remainder rides to resolution.
    /// </summary>
    public string TakeProfitLadderCsv { get; set; } = "";

    /// <summary>Parsed ladder, cheapest rung first.</summary>
    public List<(decimal Price, decimal Fraction)> TakeProfitLadder { get; } = [];

    /// <summary>Conditional Tokens (ERC-1155) for v1 markets; sells need the exchange approved here.</summary>
    public string ConditionalTokensAddress { get; set; } = "0x4D97DCd97eC945f40cF65F87097ACe5EA0476045";

    /// <summary>ERC-1155 contract holding v2 market tokens, NOT <see cref="ConditionalTokensAddress"/>.</summary>
    public string V2ConditionalTokensAddress { get; set; } = "0x006f54f7f9a22e0000cc2ab60031000000ae9fef";

    /// <summary>
    /// Per-game arm ceilings as "Game=price". CS2/Valorant collapse in one step at map end;
    /// LoL/Dota bleed out over minutes, so they get a higher ceiling.
    /// </summary>
    public string ArmBelowAskByGameCsv { get; set; } = "";

    public Dictionary<string, decimal> ArmBelowAskByGame { get; } = new(StringComparer.OrdinalIgnoreCase);

    public decimal ArmFor(string game) =>
        ArmBelowAskByGame.TryGetValue(game, out var v) ? v : ArmBelowAsk;

    /// <summary>Arming floor; a side first seen below it is usually a finished map. 0 disables.</summary>
    public decimal ArmAboveAsk { get; set; } = 0m;

    /// <summary>Per-game <see cref="ArmAboveAsk"/>, as "Game=price".</summary>
    public string ArmAboveAskByGameCsv { get; set; } = "";

    public Dictionary<string, decimal> ArmAboveAskByGame { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The arming floor for a game; 0 means none.</summary>
    public decimal ArmFloorFor(string game) =>
        ArmAboveAskByGame.TryGetValue(game, out var v) ? v : ArmAboveAsk;

    public string ArmSummary()
    {
        var games = ArmBelowAskByGame.Keys.Union(ArmAboveAskByGame.Keys, StringComparer.OrdinalIgnoreCase);
        var parts = games.Select(g =>
        {
            var floor = ArmFloorFor(g);
            return floor > 0m ? $"{g}={floor}-{ArmFor(g)}" : $"{g}={ArmFor(g)}";
        });
        return string.Join(", ", parts.Append(
            ArmAboveAsk > 0m ? $"other={ArmAboveAsk}-{ArmBelowAsk}" : $"other={ArmBelowAsk}"));
    }

    /// <summary>Ignore matches ending further out than this.</summary>
    public double MaxHoursToEnd { get; set; } = 24;

    /// <summary>Don't enter in the last minutes, when the book is thin.</summary>
    public double MinMinutesToEnd { get; set; } = 2;

    // Cadence

    /// <summary>Book scan interval; the last leg of a collapse can take seconds.</summary>
    public int ScanIntervalSeconds { get; set; } = 5;
    public int MarketRefreshSeconds { get; set; } = 120;
    public int PositionRefreshSeconds { get; set; } = 300;

    // Endpoints

    public string ClobUrl { get; set; } = "https://clob.polymarket.com";
    public string GammaUrl { get; set; } = "https://gamma-api.polymarket.com";
    public string DataApiUrl { get; set; } = "https://data-api.polymarket.com";
    public int ChainId { get; set; } = 137;

    /// <summary>Gamma Esports tag; child games come with related_tags=true.</summary>
    public int EsportsTagId { get; set; } = 64;

    /// <summary>
    /// CTF Exchange orders are signed against (EIP-712 verifyingContract). A funded account reading
    /// zero allowance usually means the wrong rails (USDC.e vs pUSD).
    /// </summary>
    public string ExchangeAddress { get; set; } = "0x4bFb41d5B3570DeFd03C39a9A4D8dE6Bd8B8982E";

    /// <summary>Exchange for neg-risk (multi-outcome) markets.</summary>
    public string NegRiskExchangeAddress { get; set; } = "0xC5d563A36AE78145C45a50134d48A1215220f80a";

    /// <summary>Exchange for CLOB version "v2" markets (EIP-712 domain version "3"), neg-risk or not.</summary>
    public string V2ExchangeAddress { get; set; } = "0xe3333700cA9d93003F00f0F71f8515005F6c00Aa";

    /// <summary>Read-only Polygon RPC endpoints, tried in order; free endpoints refuse traffic unpredictably.</summary>
    public string[] PolygonRpcUrls { get; set; } = [];

    /// <summary>Applies defaults, parses the CSV settings and throws on a bad value. Call once, after binding.</summary>
    public void Validate()
    {
        // Binding appends to arrays, so they start empty and get defaults here.
        if (!string.IsNullOrWhiteSpace(EntryPricesCsv))
            EntryPrices = Items(EntryPricesCsv).Select(s => Number(nameof(EntryPricesCsv), s, s)).ToArray();

        if (EntryPrices.Length == 0) EntryPrices = [0.01m];

        // GamesCsv (from .env) wins over the appsettings array.
        if (!string.IsNullOrWhiteSpace(GamesCsv)) Games = Items(GamesCsv);

        if (Games.Length == 0) Games = ["Counter-Strike", "LoL", "Dota 2", "Valorant"];

        EntryPrices = EntryPrices.Distinct().OrderByDescending(p => p).ToArray();
        Games = Games.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        if (PolygonRpcUrls.Length == 0)
            PolygonRpcUrls =
            [
                "https://polygon-bor-rpc.publicnode.com",
                "https://polygon.drpc.org",
                "https://polygon-rpc.com",
            ];

        foreach (var p in EntryPrices)
            if (p < MinAskPrice || p >= 1m)
                throw new InvalidOperationException($"Polymarket:EntryPrices has {p}; must be in [{MinAskPrice}, 1)");

        ParseArming();
        ParseStakes();
        ParseTakeProfit();
        ParseLadder();
        ParseBothSides();

        if (FootballMaxPrice is <= 0m or >= 1m || FootballStakeUsd <= 0m)
            throw new InvalidOperationException(
                $"Polymarket:FootballMaxPrice {FootballMaxPrice} must be in (0, 1) and FootballStakeUsd {FootballStakeUsd} above 0");

        ReArmGames.UnionWith(Items(ReArmGamesCsv));
        RequireKnownGames(nameof(ReArmGamesCsv), ReArmGames);

        if (!DryRun && string.IsNullOrWhiteSpace(PrivateKey))
            throw new InvalidOperationException("Polymarket:DryRun is false but no PrivateKey was supplied");
        if (SignatureType is not (0 or 1 or 2 or 3))
            throw new InvalidOperationException($"Polymarket:SignatureType {SignatureType} is not 0, 1, 2 or 3");
    }

    private void ParseArming()
    {
        var ceilings = string.IsNullOrWhiteSpace(ArmBelowAskByGameCsv)
            ? "Counter-Strike=0.03,Valorant=0.03,LoL=0.09,Dota 2=0.09"
            : ArmBelowAskByGameCsv;

        ParseByGame(ArmBelowAskByGame, nameof(ArmBelowAskByGameCsv), ceilings, "price",
            v => v is > 0m and <= 1m, "must be in (0, 1]");
        ParseByGame(ArmAboveAskByGame, nameof(ArmAboveAskByGameCsv), ArmAboveAskByGameCsv, "price",
            v => v is >= 0m and < 1m, "must be in [0, 1)");

        // An empty band would silently arm nothing for every market of that game.
        foreach (var game in ArmAboveAskByGame.Keys.Union(ArmBelowAskByGame.Keys, StringComparer.OrdinalIgnoreCase))
        {
            var floor = ArmFloorFor(game);
            if (floor > 0m && floor >= ArmFor(game))
                throw new InvalidOperationException(
                    $"Polymarket: arming band for {game} is {floor}-{ArmFor(game)}; the floor must be below the ceiling");
        }

        if (ArmAboveAsk > 0m && ArmAboveAsk >= ArmBelowAsk)
            throw new InvalidOperationException(
                $"Polymarket: arming band is {ArmAboveAsk}-{ArmBelowAsk}; the floor must be below the ceiling");

        // The order rests above the entry level, so a floor at or below it admits only asks
        // that the scan would reject.
        var highestLevel = EntryPrices.Max();
        foreach (var (game, floor) in ArmAboveAskByGame)
            if (floor > 0m && floor <= highestLevel)
                throw new InvalidOperationException(
                    $"Polymarket: arming floor for {game} is {floor}, at or below the entry level {highestLevel}; " +
                    "nothing in that range can rest on the book");
    }

    private void ParseStakes()
    {
        ParseByGame(StakeByGame, nameof(StakeByGameCsv), StakeByGameCsv, "usd",
            v => v > 0m, "must be > 0 (omit the game to use StakeUsd)");
        ParseByGame(NightStakeByGame, nameof(NightStakeByGameCsv), NightStakeByGameCsv, "usd",
            v => v > 0m, "must be > 0 (omit the game to use NightStakeUsd)");

        RequireKnownGames(nameof(StakeByGameCsv), StakeByGame.Keys);
        RequireKnownGames(nameof(NightStakeByGameCsv), NightStakeByGame.Keys);

        if (StakeUsd <= 0) throw new InvalidOperationException("Polymarket:StakeUsd must be > 0");

        if (NightStakeUsd < 0)
            throw new InvalidOperationException("Polymarket:NightStakeUsd must be >= 0 (0 disables the schedule)");
        if (NightStartHour is < 0 or > 23)
            throw new InvalidOperationException($"Polymarket:NightStartHour is {NightStartHour}; must be 0-23");
        if (NightEndHour is < 0 or > 23)
            throw new InvalidOperationException($"Polymarket:NightEndHour is {NightEndHour}; must be 0-23");
        if (LocalUtcOffsetHours is < -12 or > 14)
            throw new InvalidOperationException($"Polymarket:LocalUtcOffsetHours is {LocalUtcOffsetHours}; must be -12..14");

        // A stake below the 5-share exchange minimum would silently place nothing.
        var cheapest = EntryPrices.Min();

        if (NightStakeUsd > 0 && Math.Floor(NightStakeUsd / cheapest) < MinOrderShares)
            throw new InvalidOperationException(
                $"Polymarket:NightStakeUsd ${NightStakeUsd} buys only {Math.Floor(NightStakeUsd / cheapest)} whole shares " +
                $"at {cheapest}, under Polymarket's 5-share minimum");

        foreach (var (setting, stakes) in new[] { (nameof(StakeByGameCsv), StakeByGame), (nameof(NightStakeByGameCsv), NightStakeByGame) })
            foreach (var (game, usd) in stakes)
                if (Math.Floor(usd / cheapest) < MinOrderShares)
                    throw new InvalidOperationException(
                        $"Polymarket:{setting} has {game}=${usd}, which buys only " +
                        $"{Math.Floor(usd / cheapest)} whole shares at {cheapest}, under Polymarket's 5-share minimum");
    }

    private void ParseTakeProfit()
    {
        TakeProfitGames.UnionWith(Items(TakeProfitGamesCsv));
        RequireKnownGames(nameof(TakeProfitGamesCsv), TakeProfitGames);

        foreach (var (price, fraction) in Pairs(nameof(TakeProfitLadderCsv), TakeProfitLadderCsv, "price:fraction"))
        {
            if (price is <= 0m or >= 1m)
                throw new InvalidOperationException($"Polymarket:TakeProfitLadderCsv has price {price}; must be in (0, 1)");
            if (fraction is <= 0m or > 1m)
                throw new InvalidOperationException($"Polymarket:TakeProfitLadderCsv has fraction {fraction}; must be in (0, 1]");

            TakeProfitLadder.Add((price, fraction));
        }
        TakeProfitLadder.Sort((a, b) => a.Price.CompareTo(b.Price));

        if (TakeProfitLadder.Sum(r => r.Fraction) > 1m)
            throw new InvalidOperationException(
                $"Polymarket:TakeProfitLadderCsv fractions sum to {TakeProfitLadder.Sum(r => r.Fraction)}; must be at most 1");

        // Games without a ladder would silently sell nothing.
        if (TakeProfitGames.Count > 0 && TakeProfitLadder.Count == 0)
            throw new InvalidOperationException("Polymarket:TakeProfitGamesCsv is set but TakeProfitLadderCsv is empty");
    }

    private void ParseLadder()
    {
        LadderGames.UnionWith(Items(LadderGamesCsv));

        foreach (var (price, shares) in Pairs(nameof(LadderRungsCsv), LadderRungsCsv, "price:shares"))
        {
            if (price is <= 0.01m or >= 0.5m)
                throw new InvalidOperationException($"Polymarket:LadderRungsCsv price {price} must be above 0.01 and under 0.50");
            if (shares < MinOrderShares)
                throw new InvalidOperationException($"Polymarket:LadderRungsCsv has {shares} shares at {price}, under Polymarket's 5-share minimum");

            LadderRungs.Add((price, Math.Floor(shares)));
        }
        LadderRungs.Sort((a, b) => b.Price.CompareTo(a.Price));

        foreach (var (price, fraction) in Pairs(nameof(LadderTakeProfitCsv), LadderTakeProfitCsv, "price:fraction"))
        {
            if (price is <= 0.3m or >= 1m || fraction is <= 0m or > 1m)
                throw new InvalidOperationException(
                    $"Polymarket:LadderTakeProfitCsv has {price}:{fraction}; the price must be in (0.3, 1) and the fraction in (0, 1]");

            LadderTakeProfit.Add((price, fraction));
        }
        LadderTakeProfit.Sort((a, b) => a.Price.CompareTo(b.Price));

        if (LadderTakeProfit.Sum(t => t.Fraction) > 1m)
            throw new InvalidOperationException("Polymarket:LadderTakeProfitCsv fractions add up to more than 1");
        if (LadderGames.Count > 0 && LadderRungs.Count == 0)
            throw new InvalidOperationException("Polymarket:LadderGamesCsv is set but LadderRungsCsv is empty");
        if (LadderMinSeriesPrice is < 0.5m or >= 1m)
            throw new InvalidOperationException($"Polymarket:LadderMinSeriesPrice is {LadderMinSeriesPrice}; must be in [0.5, 1)");
    }

    private void ParseBothSides()
    {
        BothSidesGames.UnionWith(Items(BothSidesGamesCsv));
        if (BothSidesGames.Count == 0) return;
        RequireKnownGames(nameof(BothSidesGamesCsv), BothSidesGames);

        if (BothSidesPrice <= EntryPrices.Max() + 0.005m || BothSidesPrice >= 0.5m)
            throw new InvalidOperationException($"Polymarket:BothSidesPrice is {BothSidesPrice}; must be above the 1c entry levels and under 0.50");
        if (BothSidesShares < MinOrderShares)
            throw new InvalidOperationException($"Polymarket:BothSidesShares is {BothSidesShares}; Polymarket's minimum is 5");
        if (BothSidesExitPrice <= BothSidesPrice || BothSidesExitPrice >= 1m || IsOneCentSalePrice(BothSidesExitPrice))
            throw new InvalidOperationException(
                $"Polymarket:BothSidesExitPrice is {BothSidesExitPrice}; must be above BothSidesPrice, under 1 and not a TakeProfitLadderCsv price");
    }

    // CSV parsing

    private static string[] Items(string csv) =>
        csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Parses <paramref name="text"/>, naming the setting and the CSV item it came from on failure.</summary>
    private static decimal Number(string setting, string item, string text) =>
        decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidOperationException($"Polymarket:{setting} has \"{item}\", which is not a number");

    /// <summary>Reads <c>"Game=number,..."</c> into <paramref name="target"/>.</summary>
    private static void ParseByGame(
        Dictionary<string, decimal> target, string setting, string csv, string unit, Predicate<decimal> valid, string rule)
    {
        foreach (var item in Items(csv))
        {
            var eq = item.LastIndexOf('=');
            if (eq <= 0)
                throw new InvalidOperationException($"Polymarket:{setting} has \"{item}\", expected Game={unit}");

            var game  = item[..eq].Trim();
            var value = Number(setting, item, item[(eq + 1)..]);
            if (!valid(value))
                throw new InvalidOperationException($"Polymarket:{setting} has {game}={value}; {rule}");

            target[game] = value;
        }
    }

    /// <summary>Reads <c>"number:number,..."</c>.</summary>
    private static IEnumerable<(decimal First, decimal Second)> Pairs(string setting, string csv, string shape)
    {
        foreach (var item in Items(csv))
        {
            var parts = item.Split(':');
            if (parts.Length != 2)
                throw new InvalidOperationException($"Polymarket:{setting} has \"{item}\", expected {shape}");

            yield return (Number(setting, item, parts[0]), Number(setting, item, parts[1]));
        }
    }

    /// <summary>A game name the scanner never produces is a typo that would silently do nothing.</summary>
    private void RequireKnownGames(string setting, IEnumerable<string> games)
    {
        foreach (var game in games)
            if (!Games.Contains(game, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Polymarket:{setting} names \"{game}\", which is not in Games ({string.Join(", ", Games)})");
    }
}
