namespace CryptoDecision.PolymarketService;

/// <summary>
/// Everything the esports entry bot needs. Bound from the "Polymarket" configuration
/// section; every value is overridable with a <c>Polymarket__Name</c> environment
/// variable, which is how the secrets are expected to arrive.
/// </summary>
public sealed class PolymarketOptions
{
    public const string Section = "Polymarket";

    // ── Wallet ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Private key of the self-custody wallet. An exchange login cannot sign Polymarket
    /// orders: the CLOB needs an EIP-712 signature. Supply as <c>Polymarket__PrivateKey</c>;
    /// never commit it.
    /// </summary>
    public string PrivateKey { get; set; } = "";

    /// <summary>
    /// How Polymarket should interpret the signature:
    ///   0 = EOA              — trade straight from the wallet address
    ///   1 = POLY_PROXY       — email / Magic link sign-up
    ///   2 = POLY_GNOSIS_SAFE — browser wallet with a Safe proxy holding the collateral
    ///   3 = POLY_1271        — Deposit Wallet (ERC-1271); its address is both maker and signer
    /// If orders are rejected or the preflight balance reads 0, check this and
    /// <see cref="FunderAddress"/> first.
    /// </summary>
    public int SignatureType { get; set; } = 2;

    /// <summary>
    /// The address that holds the USDC and shares — the maker on every order. For type 2,
    /// the Safe proxy shown on Polymarket's Deposit page; for type 0, leave empty. A wrong
    /// value signs orders for an account with no money in it.
    /// </summary>
    public string FunderAddress { get; set; } = "";

    // ── Safety ────────────────────────────────────────────────────────────────

    /// <summary>
    /// When true the bot scans and decides but sends nothing. Turn off only after a
    /// preflight run shows the right address and a non-zero balance.
    /// </summary>
    public bool DryRun { get; set; } = true;

    /// <summary>USD per entry, treated as a ceiling: 20 whole shares at 1c, 6 at 3c ($0.18).</summary>
    public decimal StakeUsd { get; set; } = 0.20m;

    /// <summary>
    /// Per-game override of <see cref="StakeUsd"/>, as <c>"Dota 2=5,LoL=5"</c>. Unnamed
    /// games use <see cref="StakeUsd"/>.
    /// </summary>
    public string StakeByGameCsv { get; set; } = "";

    /// <summary>Parsed form of <see cref="StakeByGameCsv"/>.</summary>
    public Dictionary<string, decimal> StakeByGame { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Stake used during the overnight window instead of <see cref="StakeUsd"/>.
    /// 0 disables the schedule.
    /// </summary>
    public decimal NightStakeUsd { get; set; } = 0m;

    /// <summary>Start of the reduced-stake window, local hour, inclusive.</summary>
    public int NightStartHour { get; set; } = 22;

    /// <summary>
    /// End of the reduced-stake window, local hour, exclusive. A value below
    /// <see cref="NightStartHour"/> wraps past midnight.
    /// </summary>
    public int NightEndHour { get; set; } = 6;

    /// <summary>
    /// Hours to add to UTC for the local clock the window is expressed in (7 = Vietnam).
    /// A fixed offset because the runtime image has no tzdata, so time zone lookups throw
    /// there. Wrong by an hour anywhere that observes DST.
    /// </summary>
    public int LocalUtcOffsetHours { get; set; } = 7;

    /// <summary>
    /// Per-game override of <see cref="NightStakeUsd"/>, as <c>"Dota 2=0.5,LoL=0.5"</c>.
    /// Keys are resolved game names as in <see cref="Games"/>.
    /// </summary>
    public string NightStakeByGameCsv { get; set; } = "";

    /// <summary>Parsed form of <see cref="NightStakeByGameCsv"/>.</summary>
    public Dictionary<string, decimal> NightStakeByGame { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The stake for <paramref name="game"/> at <paramref name="utcNow"/>. Read at placement,
    /// so a resting order keeps its size: re-sizing would mean re-posting and losing queue
    /// position.
    /// </summary>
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

    /// <summary>One line for the startup log describing the stake schedule.</summary>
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

    /// <summary>
    /// Ceiling on USD spent per UTC day. Counted in memory, so a restart resets it: a
    /// runaway brake, not an accounting record. 0 disables it.
    /// </summary>
    public decimal MaxDailyUsd { get; set; } = 15m;

    // ── Strategy ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Price levels to buy at. Each level is a disjoint band: 0.03 fires for an ask in
    /// (0.01, 0.03], 0.01 for an ask at or below 0.01, so a token can trigger each once.
    ///
    /// Empty on purpose: configuration binding appends to an existing collection rather
    /// than replacing it. Defaults are applied in <see cref="Validate"/>.
    /// </summary>
    public decimal[] EntryPrices { get; set; } = [];

    /// <summary>
    /// Comma-separated replacement for <see cref="EntryPrices"/>, e.g. "0.01". Indexed
    /// environment variables for an array leave stale entries behind when the list shrinks.
    /// </summary>
    public string EntryPricesCsv { get; set; } = "";

    /// <summary>
    /// Never place a level below this: at sub-cent prices one tick is a large fraction of
    /// the position's value.
    /// </summary>
    public decimal MinAskPrice { get; set; } = 0.01m;

    /// <summary>
    /// Arm a side only once its ask has fallen to this price, so the bet is on a comeback
    /// in a game still being played rather than a resting bid on a mere underdog.
    ///
    /// Units are dollars: 1.0 means "arm immediately", not one cent. The level the order
    /// rests at is <see cref="EntryPrices"/>. A market below <see cref="MinVolumeUsd"/> is
    /// not eligible however early this would arm it.
    /// </summary>
    public decimal ArmBelowAsk { get; set; } = 0.09m;

    /// <summary>
    /// Rest on both outcomes of a match instead of one. The second side is only armed if
    /// the match swings and it collapses in turn.
    /// </summary>
    public bool RestBothSides { get; set; } = true;

    /// <summary>
    /// Skip markets that have traded less than this, measured at entry.
    /// </summary>
    public decimal MinVolumeUsd { get; set; } = 25_000m;

    /// <summary>
    /// Games to play, matched against the market's resolved game. Empty by default for the
    /// binding reason on <see cref="EntryPrices"/>.
    /// </summary>
    public string[] Games { get; set; } = [];

    /// <summary>
    /// <see cref="Games"/> as a comma-separated string, e.g. <c>"Dota 2,LoL"</c>. When set it
    /// replaces <see cref="Games"/>, so a game can be dropped with a one-line .env change.
    /// </summary>
    public string GamesCsv { get; set; } = "";

    /// <summary>
    /// Games whose entry level may be armed again after the exchange cancels the resting
    /// order, as <c>"Dota 2,LoL"</c>. Empty disables re-arming. See
    /// EsportsEntryWorker.ReleaseVanishedOrders for the guards that stop a fill being
    /// mistaken for a cancel.
    /// </summary>
    public string ReArmGamesCsv { get; set; } = "";

    /// <summary>Parsed form of <see cref="ReArmGamesCsv"/>.</summary>
    public HashSet<string> ReArmGames { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// TEST STRATEGY, added 2026-12-07 at the user's request: rest a buy at the same level x
    /// on BOTH sides of a match while its price sits between x and 1-x, e.g. 0.49/0.49 to
    /// lock 2c a pair if both fill. Games as <c>"Dota 2,LoL"</c>; empty turns it off.
    ///
    /// Measured before building, on the real trade tapes of 500 Dota 2/LoL markets: no edge
    /// (49/49 -1.1c to -2.9c per pair). A leg that fills alone is always the loser - had it
    /// won, its price would have pulled the other leg's through. Run small.
    /// </summary>
    public string PairGamesCsv { get; set; } = "";

    /// <summary>Parsed form of <see cref="PairGamesCsv"/>.</summary>
    public HashSet<string> PairGames { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Levels to test, e.g. <c>"0.49,0.48,0.47,0.45"</c>. Each market gets ONE, chosen from
    /// its condition id so a restart picks the same one and the levels share the sample.
    /// </summary>
    public string PairLevelsCsv { get; set; } = "0.49,0.48,0.47,0.45";

    /// <summary>Parsed form of <see cref="PairLevelsCsv"/>.</summary>
    public List<decimal> PairLevels { get; } = [];

    /// <summary>Shares per leg. Polymarket's minimum is 5.</summary>
    public decimal PairShares { get; set; } = 5m;

    /// <summary>
    /// Whether a position looks like a pair leg rather than a 1c entry, from its average
    /// price. Pair legs are kept out of the 1c strategy's re-entry block and out of the
    /// take-profit ladder: they are held to resolution.
    /// </summary>
    public bool IsPairLeg(decimal avgPrice) => avgPrice >= PairFloor;

    /// <summary>The price from which a buy counts as a pair leg; unreachable when the test is off.</summary>
    public decimal PairFloor =>
        PairGames.Count > 0 && PairLevels.Count > 0 ? PairLevels.Min() - 0.05m : decimal.MaxValue;

    /// <summary>
    /// Games whose positions get a take-profit ladder, e.g. <c>"Dota 2"</c>. Empty turns the
    /// whole sell path off and the bot is buy-and-hold, as it was before 2026-12-04.
    ///
    /// Measured 2026-12-04 on 1,544 Dota 2 positions bought at 1c (ours and @greenworld's):
    /// of those that ever traded at 0.80, 84.6% won; at 0.90, 91.7%; at 0.95, 100%. So a
    /// take-profit is roughly break-even against holding - within about one trade either
    /// way over the whole sample. What it buys is lower variance, not higher expectancy:
    /// a comeback to 0.90 that then throws is locked in instead of going to zero. Below
    /// 0.80 holding wins clearly (by 9-21 cents a share), so no rung should sit there.
    /// </summary>
    public string TakeProfitGamesCsv { get; set; } = "";

    /// <summary>Parsed form of <see cref="TakeProfitGamesCsv"/>.</summary>
    public HashSet<string> TakeProfitGames { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Take-profit rungs as <c>price:fraction</c> pairs, e.g. <c>"0.90:0.5"</c> or
    /// <c>"0.80:0.25,0.90:0.25"</c>. Each fraction is of the position as first filled, and
    /// each rung is its own resting sell placed the moment the buy completes - so a rung
    /// fills whenever the market trades through it, with no reaction time involved.
    /// The fractions must sum to at most 1; whatever is left rides to resolution.
    /// </summary>
    public string TakeProfitLadderCsv { get; set; } = "";

    /// <summary>Parsed form of <see cref="TakeProfitLadderCsv"/>, cheapest rung first.</summary>
    public List<(decimal Price, decimal Fraction)> TakeProfitLadder { get; } = [];

    /// <summary>
    /// Polymarket's Conditional Tokens (ERC-1155) contract on Polygon. A sell needs the
    /// exchange approved here to move our outcome tokens - a permission a buy never needs.
    /// </summary>
    public string ConditionalTokensAddress { get; set; } = "0x4D97DCd97eC945f40cF65F87097ACe5EA0476045";

    /// <summary>
    /// The ERC-1155 contract that holds the outcome tokens of v2 markets - NOT
    /// <see cref="ConditionalTokensAddress"/>. Found 2026-12-04 from the TransferSingle log
    /// of a v2 fill: the wallet held 50 shares here and zero on the classic contract.
    /// Checking approval on the classic contract for a v2 token reads "not approved"
    /// forever, which is exactly what the first take-profit build did.
    /// </summary>
    public string V2ConditionalTokensAddress { get; set; } = "0x006f54f7f9a22e0000cc2ab60031000000ae9fef";

    /// <summary>
    /// Per-game arming ceilings as "Game=price" pairs. CS2 and Valorant collapse in one step
    /// when a map ends; LoL and Dota bleed out over minutes, so a higher ceiling is useful.
    /// Unmatched games fall back to <see cref="ArmBelowAsk"/>.
    /// </summary>
    public string ArmBelowAskByGameCsv { get; set; } = "";

    /// <summary>Parsed form of <see cref="ArmBelowAskByGameCsv"/>.</summary>
    public Dictionary<string, decimal> ArmBelowAskByGame { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The arming threshold that applies to one market.</summary>
    public decimal ArmFor(string game) =>
        ArmBelowAskByGame.TryGetValue(game, out var v) ? v : ArmBelowAsk;

    /// <summary>
    /// Floor of the arming band: a side is armed only while its ask is at or above this.
    /// A side first seen below the floor is usually a map that has already ended. 0 disables.
    /// </summary>
    public decimal ArmAboveAsk { get; set; } = 0m;

    /// <summary>Per-game override of <see cref="ArmAboveAsk"/>, same "Game=price" form.</summary>
    public string ArmAboveAskByGameCsv { get; set; } = "";

    /// <summary>Parsed form of <see cref="ArmAboveAskByGameCsv"/>.</summary>
    public Dictionary<string, decimal> ArmAboveAskByGame { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The arming floor that applies to one market. 0 means no floor.</summary>
    public decimal ArmFloorFor(string game) =>
        ArmAboveAskByGame.TryGetValue(game, out var v) ? v : ArmAboveAsk;

    /// <summary>One-line summary of the thresholds, for the startup log.</summary>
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

    /// <summary>Ignore matches scheduled to end further out than this. Cuts the scan universe.</summary>
    public double MaxHoursToEnd { get; set; } = 24;

    /// <summary>Don't enter in the dying minutes; the book is thin and resolution is a coin-flip away.</summary>
    public double MinMinutesToEnd { get; set; } = 2;

    // ── Cadence ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Order-book scan interval. The last leg of a collapse can take only seconds, so a
    /// slow scan can miss the arming band entirely. Gamma scans run on their own clocks.
    /// </summary>
    public int ScanIntervalSeconds { get; set; } = 5;
    public int MarketRefreshSeconds { get; set; } = 120;
    public int PositionRefreshSeconds { get; set; } = 300;

    // ── Endpoints ─────────────────────────────────────────────────────────────

    public string ClobUrl { get; set; } = "https://clob.polymarket.com";
    public string GammaUrl { get; set; } = "https://gamma-api.polymarket.com";
    public string DataApiUrl { get; set; } = "https://data-api.polymarket.com";
    public int ChainId { get; set; } = 137;

    /// <summary>Gamma tag id for Esports. Children (CS2, LoL, Dota 2, Valorant) come with related_tags=true.</summary>
    public int EsportsTagId { get; set; } = 64;

    /// <summary>
    /// The CTF Exchange an order is signed against (the EIP-712 verifyingContract).
    /// Configurable because Polymarket is migrating to pUSD-collateralised exchanges; a
    /// funded account whose /balance-allowance reads zero is the symptom of being on the
    /// other rails.
    /// </summary>
    public string ExchangeAddress { get; set; } = "0x4bFb41d5B3570DeFd03C39a9A4D8dE6Bd8B8982E";

    /// <summary>The exchange used for neg-risk (multi-outcome) markets. See <see cref="ExchangeAddress"/>.</summary>
    public string NegRiskExchangeAddress { get; set; } = "0xC5d563A36AE78145C45a50134d48A1215220f80a";

    /// <summary>
    /// The exchange for markets the CLOB lists as version "v2" (EIP-712 domain version "3"),
    /// neg-risk or not. Which exchange a token uses is read from its id; see
    /// ClobClient.ExchangeFor.
    /// </summary>
    public string V2ExchangeAddress { get; set; } = "0xe3333700cA9d93003F00f0F71f8515005F6c00Aa";

    /// <summary>
    /// Read-only Polygon RPC endpoints, tried in order, used at startup to check the on-chain
    /// balance and approval. The CLOB's /balance-allowance cannot be trusted for a pUSD
    /// account, and free endpoints refuse traffic unpredictably. Empty by default for the
    /// binding reason on <see cref="EntryPrices"/>.
    /// </summary>
    public string[] PolygonRpcUrls { get; set; } = [];

    public void Validate()
    {
        // Binding unions arrays with existing content, so they start empty and are filled here.
        if (!string.IsNullOrWhiteSpace(EntryPricesCsv))
            EntryPrices = EntryPricesCsv
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => decimal.TryParse(s, System.Globalization.NumberStyles.Any,
                            System.Globalization.CultureInfo.InvariantCulture, out var d)
                        ? d
                        : throw new InvalidOperationException($"Polymarket:EntryPricesCsv has \"{s}\", which is not a number"))
                .ToArray();

        if (EntryPrices.Length == 0) EntryPrices = [0.01m];

        // GamesCsv (from .env) wins over the appsettings array.
        if (!string.IsNullOrWhiteSpace(GamesCsv))
            Games = GamesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (Games.Length == 0) Games = ["Counter-Strike", "LoL", "Dota 2", "Valorant"];

        if (ArmBelowAskByGame.Count == 0)
        {
            var csv = string.IsNullOrWhiteSpace(ArmBelowAskByGameCsv)
                ? "Counter-Strike=0.03,Valorant=0.03,LoL=0.09,Dota 2=0.09"
                : ArmBelowAskByGameCsv;

            foreach (var pair in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = pair.LastIndexOf('=');
                if (eq <= 0)
                    throw new InvalidOperationException($"Polymarket:ArmBelowAskByGameCsv has \"{pair}\", expected Game=price");

                var name = pair[..eq].Trim();
                if (!decimal.TryParse(pair[(eq + 1)..].Trim(), System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var price))
                    throw new InvalidOperationException($"Polymarket:ArmBelowAskByGameCsv has \"{pair}\", which is not a number");

                if (price <= 0m || price > 1m)
                    throw new InvalidOperationException($"Polymarket:ArmBelowAskByGameCsv has {name}={price}; must be in (0, 1]");

                ArmBelowAskByGame[name] = price;
            }
        }

        if (ArmAboveAskByGame.Count == 0 && !string.IsNullOrWhiteSpace(ArmAboveAskByGameCsv))
        {
            foreach (var pair in ArmAboveAskByGameCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = pair.LastIndexOf('=');
                if (eq <= 0)
                    throw new InvalidOperationException($"Polymarket:ArmAboveAskByGameCsv has \"{pair}\", expected Game=price");

                var name = pair[..eq].Trim();
                if (!decimal.TryParse(pair[(eq + 1)..].Trim(), System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var price))
                    throw new InvalidOperationException($"Polymarket:ArmAboveAskByGameCsv has \"{pair}\", which is not a number");

                if (price < 0m || price >= 1m)
                    throw new InvalidOperationException($"Polymarket:ArmAboveAskByGameCsv has {name}={price}; must be in [0, 1)");

                ArmAboveAskByGame[name] = price;
            }
        }

        if (StakeByGame.Count == 0 && !string.IsNullOrWhiteSpace(StakeByGameCsv))
        {
            foreach (var pair in StakeByGameCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = pair.LastIndexOf('=');
                if (eq <= 0)
                    throw new InvalidOperationException($"Polymarket:StakeByGameCsv has \"{pair}\", expected Game=usd");

                var name = pair[..eq].Trim();
                if (!decimal.TryParse(pair[(eq + 1)..].Trim(), System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var usd))
                    throw new InvalidOperationException($"Polymarket:StakeByGameCsv has \"{pair}\", which is not a number");

                if (usd <= 0m)
                    throw new InvalidOperationException(
                        $"Polymarket:StakeByGameCsv has {name}={usd}; must be > 0 (omit the game to use StakeUsd)");

                StakeByGame[name] = usd;
            }
        }

        foreach (var game in StakeByGame.Keys)
            if (Games.Length > 0 && !Games.Contains(game, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Polymarket:StakeByGameCsv names \"{game}\", which is not in Games ({string.Join(", ", Games)})");

        if (TakeProfitGames.Count == 0 && !string.IsNullOrWhiteSpace(TakeProfitGamesCsv))
            foreach (var name in TakeProfitGamesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                TakeProfitGames.Add(name);

        foreach (var game in TakeProfitGames)
            if (Games.Length > 0 && !Games.Contains(game, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Polymarket:TakeProfitGamesCsv names \"{game}\", which is not in Games ({string.Join(", ", Games)})");

        if (TakeProfitLadder.Count == 0 && !string.IsNullOrWhiteSpace(TakeProfitLadderCsv))
        {
            foreach (var pair in TakeProfitLadderCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = pair.Split(':', StringSplitOptions.TrimEntries);
                if (parts.Length != 2
                    || !decimal.TryParse(parts[0], System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var price)
                    || !decimal.TryParse(parts[1], System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var fraction))
                    throw new InvalidOperationException($"Polymarket:TakeProfitLadderCsv has \"{pair}\", expected price:fraction");

                if (price is <= 0m or >= 1m)
                    throw new InvalidOperationException($"Polymarket:TakeProfitLadderCsv has price {price}; must be in (0, 1)");
                if (fraction is <= 0m or > 1m)
                    throw new InvalidOperationException($"Polymarket:TakeProfitLadderCsv has fraction {fraction}; must be in (0, 1]");

                TakeProfitLadder.Add((price, fraction));
            }

            TakeProfitLadder.Sort((a, b) => a.Price.CompareTo(b.Price));
        }

        if (TakeProfitLadder.Sum(r => r.Fraction) > 1m)
            throw new InvalidOperationException(
                $"Polymarket:TakeProfitLadderCsv fractions sum to {TakeProfitLadder.Sum(r => r.Fraction)}; must be at most 1");

        // Games without a ladder would silently sell nothing - the failure that looks like a
        // working feature. Refuse it where the setting is visible.
        if (TakeProfitGames.Count > 0 && TakeProfitLadder.Count == 0)
            throw new InvalidOperationException("Polymarket:TakeProfitGamesCsv is set but TakeProfitLadderCsv is empty");

        if (ReArmGames.Count == 0 && !string.IsNullOrWhiteSpace(ReArmGamesCsv))
            foreach (var name in ReArmGamesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                ReArmGames.Add(name);

        foreach (var game in ReArmGames)
            if (Games.Length > 0 && !Games.Contains(game, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Polymarket:ReArmGamesCsv names \"{game}\", which is not in Games ({string.Join(", ", Games)})");

        if (PairGames.Count == 0 && !string.IsNullOrWhiteSpace(PairGamesCsv))
            foreach (var name in PairGamesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                PairGames.Add(name);

        foreach (var game in PairGames)
            if (Games.Length > 0 && !Games.Contains(game, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Polymarket:PairGamesCsv names \"{game}\", which is not in Games ({string.Join(", ", Games)})");

        if (PairLevels.Count == 0 && !string.IsNullOrWhiteSpace(PairLevelsCsv))
            foreach (var s in PairLevelsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!decimal.TryParse(s, System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var level) || level is < 0.20m or >= 0.50m)
                    throw new InvalidOperationException($"Polymarket:PairLevelsCsv has \"{s}\"; each level must be in [0.20, 0.50)");
                PairLevels.Add(level);
            }

        if (PairGames.Count > 0 && PairLevels.Count == 0)
            throw new InvalidOperationException("Polymarket:PairGamesCsv is set but PairLevelsCsv is empty");

        if (PairGames.Count > 0 && PairShares < 5m)
            throw new InvalidOperationException($"Polymarket:PairShares is {PairShares}; Polymarket's minimum is 5");

        if (NightStakeByGame.Count == 0 && !string.IsNullOrWhiteSpace(NightStakeByGameCsv))
        {
            foreach (var pair in NightStakeByGameCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = pair.LastIndexOf('=');
                if (eq <= 0)
                    throw new InvalidOperationException($"Polymarket:NightStakeByGameCsv has \"{pair}\", expected Game=usd");

                var name = pair[..eq].Trim();
                if (!decimal.TryParse(pair[(eq + 1)..].Trim(), System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var usd))
                    throw new InvalidOperationException($"Polymarket:NightStakeByGameCsv has \"{pair}\", which is not a number");

                if (usd <= 0m)
                    throw new InvalidOperationException(
                        $"Polymarket:NightStakeByGameCsv has {name}={usd}; must be > 0 (omit the game to use NightStakeUsd)");

                NightStakeByGame[name] = usd;
            }
        }

        // A game name the scanner never produces is a typo that would silently do nothing.
        foreach (var game in NightStakeByGame.Keys)
            if (Games.Length > 0 && !Games.Contains(game, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Polymarket:NightStakeByGameCsv names \"{game}\", which is not in Games ({string.Join(", ", Games)})");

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
        // that TryPlaceAsync would reject.
        var highestLevel = EntryPrices.Length > 0 ? EntryPrices.Max() : 0m;
        foreach (var game in ArmAboveAskByGame.Keys)
            if (ArmAboveAskByGame[game] > 0m && ArmAboveAskByGame[game] <= highestLevel)
                throw new InvalidOperationException(
                    $"Polymarket: arming floor for {game} is {ArmAboveAskByGame[game]}, at or below the entry level {highestLevel}; " +
                    "nothing in that range can rest on the book");

        if (PolygonRpcUrls.Length == 0)
            PolygonRpcUrls =
            [
                "https://polygon-bor-rpc.publicnode.com",
                "https://polygon.drpc.org",
                "https://polygon-rpc.com",
            ];

        EntryPrices = EntryPrices.Distinct().OrderByDescending(p => p).ToArray();
        Games = Games.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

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
        if (EntryPrices.Length > 0)
        {
            var cheapest = EntryPrices.Min();

            if (NightStakeUsd > 0 && Math.Floor(NightStakeUsd / cheapest) < 5m)
                throw new InvalidOperationException(
                    $"Polymarket:NightStakeUsd ${NightStakeUsd} buys only {Math.Floor(NightStakeUsd / cheapest)} whole shares " +
                    $"at {cheapest}, under Polymarket's 5-share minimum");

            foreach (var (csv, map) in new[] { ("StakeByGameCsv", StakeByGame), ("NightStakeByGameCsv", NightStakeByGame) })
                foreach (var (game, usd) in map)
                    if (Math.Floor(usd / cheapest) < 5m)
                        throw new InvalidOperationException(
                            $"Polymarket:{csv} has {game}=${usd}, which buys only " +
                            $"{Math.Floor(usd / cheapest)} whole shares at {cheapest}, under Polymarket's 5-share minimum");
        }
        foreach (var p in EntryPrices)
            if (p < MinAskPrice || p >= 1m)
                throw new InvalidOperationException($"Polymarket:EntryPrices has {p}; must be in [{MinAskPrice}, 1)");

        if (!DryRun && string.IsNullOrWhiteSpace(PrivateKey))
            throw new InvalidOperationException("Polymarket:DryRun is false but no PrivateKey was supplied");
        if (SignatureType is not (0 or 1 or 2 or 3))
            throw new InvalidOperationException($"Polymarket:SignatureType {SignatureType} is not 0, 1, 2 or 3");
    }
}
