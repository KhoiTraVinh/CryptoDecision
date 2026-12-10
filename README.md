# CryptoDecision

A news-print strategy on the SOL perpetual. Every taker trade from Binance, Bybit and OKX
spot is collected and summed into 15-minute flow buckets in PostgreSQL. When 15 minutes of
volume crosses a threshold, the bot enters **with** the side that traded more, on OKX, with
a stop and target resting on the exchange.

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
| **Ingestion** | .NET 9 worker | 3 exchange WebSockets → Channels → Kafka |
| **Processor** | .NET 9 worker | Kafka → `COPY` → `trades`, `flow_bars_15m`, `klines_1m`; owns the base schema |
| **Bot** (`bot`, `bot-customer`) | .NET 9 worker | HV → risk engine → OKX orders (or paper). One container per trading account |
| **Polymarket** | .NET 9 worker | Separate esports bot; see `src/CryptoDecision.PolymarketService/README.md` |
| **Kafka** | KRaft | Trade + kline transport |
| **PostgreSQL** | 16 | `trades` partitioned daily, 7-day retention |
| **cloudflared** | quick tunnel | Public HTTPS for the phone app's client API |

Orders go to OKX only, and the price feed is OKX too: a stop derived from another venue's
book is a stop for a market the position is not in.

## The strategy: HV

One strategy trades: `XVENUE_FLOW`, the news-print rule ("HV"), implemented by
`CrossVenueFlowStrategy` with scoring in `CrossVenueFlowScorer`. Which registered strategies
trade is `bot_config.active_strategies`, a database edit rather than a redeploy.

Strategies tried and removed, with their measurements, are in git history and
`HYPOTHESES.md`: `CANDLE_REVERSAL` (buy a 0.60% dip; −0.10%/trade over 2,438 backtested
trades) and `VOLUME_BREAKOUT` (trend + up-bar volume spike, 4×ATR stop / 5R target; commit
`4ae724b`).

### Entry

When the spot volume of the three venues over 15 minutes reaches `HV_THRESHOLD_USD`
(default **$16M**), HV enters **with the side that traded more**, however narrow the lead.
Price is not read for the signal.

- **Live first.** The rolling 15 minutes is read straight off raw trades every cycle, so
  the entry does not wait up to 18 minutes for a bucket to close and settle.
- **Settled fallback.** Otherwise the last closed `flow_bars_15m` bucket is scored once it
  has settled for `RatioSettleMinutes` (3).
- **Reversal leg.** An entry on the opposite side to the previous HV trade is the flow
  turning over; it is recorded as `HIGH_VOLUME_REVERSAL` and gets its own hold limit.

`bot_trades.entry_path` records which path fired. Refusals carry named codes:

| code | meaning |
|---|---|
| `BELOW_NEWS_PRINT` | under the threshold |
| `BUCKET_NOT_SETTLED` | the bucket closed less than `RatioSettleMinutes` ago |
| `BUCKET_PERFECTLY_BALANCED` | threshold reached with buy exactly equal to sell |
| `ONE_SIDED_BUCKET` | no volume on one side at all; a data fault |
| `NO_CLOSED_BUCKET` / `NO_FLOW_BARS` | nothing to score yet |
| `FLOW_BARS_STALE` | newest bucket older than `MaxBarAge`; ingestion has stopped |

`strategy_verdicts` holds the current verdict, written every cycle.

### Limits between a signal and an order

    max_open_trades_per_strategy   2
    max_open_per_side              1   never two positions the same way
    max_open_high_volume           1   one news-print position at a time
    cooldown_seconds             900   15 min between entries; seeded from the last trade at startup
    stop-out block           12 h      no entry, either side, for 12 h after a stop (SL or EXCHANGE_SL)
    max_entries_per_day           20
    same-side loss block      60 min   after a losing trade on that side
    target lock                        after a target exit, the same side waits for the flow to turn

All but the last three are `bot_config` columns, applied live without a restart.

### Exits

    SL    2.00%   MinStopPct; the noise floor (1.5 x ATR never exceeds it on SOL)
    TP    4.00%   stop x TargetRiskMultiple (TARGET_RISK_MULTIPLE in .env, 2.0)
    hold  60 min  high_volume_max_hold_minutes (reversal legs: 180)

The stop and target rest on OKX as an OCO from the moment of entry, so they fire while the
bot is down. The bot also checks them each cycle and closes on the hold limit. There is no
other exit. With a 60-minute hold a 4% target is touched on roughly 10% of trades; most
close on the timer.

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
| `trades` | Raw taker trades, RANGE-partitioned by day, 7-day retention |
| `flow_bars_15m` | Per-venue 15-minute taker buckets: the strategy's input |
| `klines_1m` | 1-minute OHLCV; feeds the ATR reading |
| `bot_config` | One row per account: commands, limits, heartbeat, last refusal |
| `bot_trades` | Every trade with stop/target, entry path, rationale and realised P&L |
| `strategy_verdicts` | The current verdict per strategy |
| `signal_outcomes` | Every actionable signal, taken or refused, and what the market did next |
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
