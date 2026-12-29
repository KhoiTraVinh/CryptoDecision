# CryptoDecision

A trade-rate strategy on the SOL perpetual. Every taker trade from Binance, Bybit and OKX
spot is collected into PostgreSQL. When the number of trades surges far above normal, the
bot enters **with** the side that traded more often, on OKX, with a stop and target resting
on the exchange.

It trades **real funds** on the operator's OKX account.

```
Binance ┐
Bybit   ├─WebSocket─▶ Ingestion ─Kafka─▶ Processor ─▶ PostgreSQL
OKX     ┘                                              │  trades → flow_bars_15m
                                                       ▼
                                   Bot (one container per account)
                                     │ HV signal → stop/target → sizing
                                     ▼
                                   OKX  ─ post-only entry + OCO exit
```

## Services

| Service | Runtime | Role |
|---|---|---|
| **Ingestion** | .NET 9 worker | 5 spot WebSockets (Binance, OKX, Bybit, Coinbase, Bitget) + Binance futures → Kafka |
| **Processor** | .NET 9 worker | Kafka → `COPY` → `trades`, `flow_bars_15m`, `klines_1m`; owns the base schema. Also polls depth, funding, open interest and liquidations (`MarketContext:Coins`, empty = off) |
| **Bot** (`bot`, `bot-customer`) | .NET 9 worker | HV → risk engine → OKX orders (or paper). One container per trading account |
| **Polymarket** | .NET 9 worker | Separate esports bot; see `src/CryptoDecision.PolymarketService/README.md` |
| **Kafka** | KRaft | Trade + kline transport |
| **PostgreSQL** | 16 | `trades` partitioned daily, 60-day retention |
| **cloudflared** | quick tunnel | Public HTTPS for the phone app's client API |

Orders go to OKX only, and the price feed is OKX too: a stop derived from another venue's
book is a stop for a market the position is not in.

## The strategy: HV

One strategy trades: `XVENUE_FLOW` ("HV"), implemented by `CrossVenueFlowStrategy`. Which
registered strategies trade is `bot_config.active_strategies`, a database edit rather than
a redeploy.

Strategies tried and removed, with their measurements, are in git history and
`HYPOTHESES.md`: `CANDLE_REVERSAL` (buy a 0.60% dip; −0.10%/trade over 2,438 backtested
trades) and `VOLUME_BREAKOUT` (trend + up-bar volume spike; commit `4ae724b`).

### Entry

Read live off raw trades every cycle (30 s):

- trades across the venues in `HV_TRIGGER_VENUES` (Binance, OKX, Bybit; Coinbase and Bitget
  are ingested but join only after 7 days of history) in the last `TRADE_COUNT_WINDOW_MINUTES` (5) reach
  `TRADE_COUNT_SURGE_MULTIPLE` (4) × the 7-day normal rate (median 15-minute bucket ÷ 3), and
- 15-minute volume is at least `HV_MIN_VOLUME_USD` ($3.3M), and
- the surge is **spot-led**: Binance perp volume over 15 minutes is under
  `HV_MAX_PERP_SPOT_RATIO` (5) × Binance spot volume. Perp trades are ingested as
  `SOLUSDT_PERP` (exchange `BINANCE_PERP`) and read only for this ratio.

The spot-led filter was off for a day (12-15 to 12-16) and came back: the 4 entries it would
have refused (perp/spot 6.5-10.7x) all timed out in sideways markets, −$2.25 together, while
the one it allowed (3.2x) made +$0.36. The 6 surges it refused the day before would mostly
have lost as well.

HV then enters **with the side that made more trades** in the window, recorded as
`TRADE_COUNT`. On 7 weeks of our own data the surge fired a median 6 minutes before each of
the 9 moves of 4% in 60 minutes (5% of the move done); the former $16M volume trigger fired
37 minutes in. On two years of Binance SOL the spot-led filter kept 245 of 545 entries and
took the result from +$18 to +$63 ($90 a trade; +$17 on the held-out last third). It did not
hold on BTC or ETH, so treat it as SOL-specific.

An entry opposite to the previous HV trade is the flow turning over: recorded as
`HIGH_VOLUME_REVERSAL`, with its own hold limit. `HIGH_VOLUME` marks older volume-trigger
trades. Refusals carry named codes:

| code | meaning |
|---|---|
| `BELOW_TRIGGER` | trade rate or volume under the trigger |
| `COUNT_PERFECTLY_BALANCED` | trigger reached with buys exactly equal to sells |
| `PERP_LED` | trigger reached, but perp volume dominates: a leverage-led surge |
| `NO_PERP_DATA` | no Binance perp or spot volume in 15 min; check the BinancePerp feed |
| `NO_COUNT_BASELINE` | under two days of `flow_bars_15m` history |
| `NO_FLOW_BARS` / `FLOW_BARS_STALE` | aggregation has not run, or has stopped |

`strategy_verdicts` holds the current verdict, written every cycle.

### Limits between a signal and an order

    max_open_trades_per_strategy   2
    max_open_per_side              1   never two positions the same way
    max_open_high_volume           1   one HV position at a time
    cooldown_seconds             900   between entries; seeded from the last trade at startup
    stop-out block           12 h      after a stop (SL/EXCHANGE_SL), the only long block (since 12-15)
    max_entries_per_day           20
    same-side loss block      60 min   after a losing trade on that side
    target lock                        after a target exit, the same side waits for the flow to turn

All but the last three are `bot_config` columns, applied live without a restart.

### Exits

    SL    2.00%   MinStopPct; the noise floor (1.5 x ATR never exceeds it on SOL)
    TP    4.00%   stop x TargetRiskMultiple (TARGET_RISK_MULTIPLE in .env, 2.0)
    hold  180 min high_volume_max_hold_minutes and high_volume_reversal_max_hold_minutes (since 12-16)

The stop and target rest on OKX as an OCO from the moment of entry, so they fire while the
bot is down. The bot also checks them each cycle and closes on the hold limit. There is no
other exit. On the trade-count trigger (58 episodes, 7 weeks) a 4% target was reached before
the stop 2% of the time at a 60-minute hold and 7% at 180, and the 180-minute hold was the
only change that turned the sample positive; a 1/2/4% TP ladder made less than one 4% TP.

Two floors sit under the stop: the **fee** floor (`roundTripFeeRate × MinStopAsFeeMultiple`,
0.40%) and the **noise** floor (`MinStopPct`, 2.00%).

## Sizing and risk

Each order is the account's **amount per trade** (`bot_config.fixed_notional_usd`, set from
the phone app; $90 on account 1) at `Okx__Leverage` (3x isolated), capped by
`Okx__MaxOrderNotionalUsd`. With no fixed amount the bot sizes by risk:
`capital × risk_pct / stop_pct`.

`RiskEngine.Validate` judges the geometry the strategy will actually place and refuses to
start on a configuration that cannot profit after fees, logging why and re-checking every
30 s. Circuit breakers stop trading on the daily loss limit, a consecutive-loss streak or
realised drawdown. A breach writes `enabled = false` **to the database**, so a restart
cannot clear it; re-arming is a deliberate `UPDATE`.

## Accounts and the client API

One bot container per account: `bot` trades account 1 (the operator), `bot-customer`
account 2. Each reads its own `bot_config` row (`id` = account) and signs with the OKX key
linked through the phone app (`client_link`, AES-GCM encrypted). The client API listens on
8090 in `bot` only and is reached through the cloudflared quick tunnel, whose URL changes
whenever cloudflared restarts.

## Deploying

A push to `main` runs `.github/workflows/deploy.yml`: it builds the images to GHCR, joins
the tailnet, rsyncs the compose files, `sql/` and `scripts/` to the LAN box, and runs
`docker compose` there. The box's `.env` is hand-managed and never written by CI; every
setting that should survive a deploy belongs there.

Startup order: `postgres → db-check → processor → db-migrate → bot`. `DatabaseInitializer`
(in Processor) owns the base tables; `sql/*.sql` are increments on top of them.

## Migrations

`sql/migrate.sh` (the `db-migrate` service) applies `sql/*.sql` in filename order, **once
each**, recorded in `schema_migrations` with SHA-256 checksums. Never edit an applied file:
the checksum mismatch fails the deploy. `MIGRATE_BASELINE=1` records without executing;
`CHECK_ONLY=1` stops after the credential check.

## Database

| Table | Contents |
|---|---|
| `trades` | Raw taker trades, RANGE-partitioned by day, 60-day retention |
| `flow_bars_15m` | Per-venue 15-minute taker buckets: the strategy's input. Binance perp sits under `SOLUSDT_PERP`, for research |
| `klines_1m` | 1-minute OHLCV; feeds the ATR reading |
| `perp_context` | Funding, open interest, mark/index price per futures venue (Binance, OKX, Bybit), every minute. Research only |
| `order_book_depth` | USD resting within 10/50/100 bps of the price on Binance spot and futures, every 20 s. Research only |
| `liquidations` | Forced closes on OKX, Bybit and Binance futures (Binance publishes only a sample). Research only |
| `bot_config` | One row per account: commands, limits, heartbeat, last refusal |
| `bot_trades` | Every trade with stop/target, entry path, rationale and realised P&L |
| `strategy_verdicts` | The current verdict per strategy |
| `signal_outcomes` | Every signal and what the market did next. `refused_by` names the filter that stopped it (`PERP_LED`, `NO_PERP_DATA`); NULL = the rule allowed it |
| `client_link` | Linked OKX keys per account, encrypted |

## Arming

Real money needs **three** switches open:

| switch | where | meaning |
|---|---|---|
| `bot_config.paper_mode` | database | `true` = internal simulation, OKX never called |
| `Okx__EnableLiveTrading` | env | the arm switch |
| `Okx__DemoTrading` | env | `true` = OKX's simulated endpoint, not real funds |

The OKX key is **IP-bound**: code `50110` means the caller's public address is not on its
allowlist.

## Operating the bot

`bot_config` is the control surface.

```sql
-- start / stop account 1
UPDATE bot_config SET enabled = true  WHERE id = 1;
UPDATE bot_config SET enabled = false WHERE id = 1;

-- is it alive, and why did it last refuse?
SELECT enabled, paper_mode, active_strategies, last_heartbeat, open_trade_count,
       total_trades, total_pnl_usd, last_refusal_reason, last_refusal_at, last_sizing_note
FROM bot_config WHERE id = 1;

-- what is HV seeing right now?
SELECT code, detail, updated_at FROM strategy_verdicts;
```

The worker picks up changes within one poll (`eval_interval_seconds`, default 30).

Scripts:

- `scripts/health.sh` — service health, the three arming switches, verdicts; non-zero on FAIL.
- `scripts/flow.sh` — every closed bucket with its volume, split and imbalance, scored
  against the deployed threshold.
- `scripts/rules.sql` — results by `strategy` and `entry_path`, both sample halves and
  without the best trade, plus the position book against every cap.

## Known constraints

**Postgres is the control surface and has no application-level auth.** Anything that can
reach `5432` can start the bot. Keep it off the network; use an SSH tunnel.

**OKX aggregates same-side positions** on one instrument, so two bot trades show in the OKX
app as one position at the weighted average entry. `bot_trades` holds the individual
positions; per-trade reduce-only OCOs sum correctly.

**Closing a position by hand in the OKX app cancels its OCO.** The bot then records the trade
as `RECONCILE_EXTERNAL` with the exchange's P&L. It does not stop the next entry.

**`sql/*.sql` cannot build a database from empty** in filename order (006 alters a table
008 creates); `DatabaseInitializer` creating the base tables first is what makes a fresh
start work.
