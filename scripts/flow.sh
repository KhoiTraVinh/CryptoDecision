#!/usr/bin/env bash
# What HV reads: the trade-rate surge and the 15-minute volume floor, per bucket and live.
#     bash ~/cryptodecision/scripts/flow.sh          once
#     bash ~/cryptodecision/scripts/flow.sh -w       every 30s until Ctrl-C
# The bot's verdict is not refreshed while a position is open, in cooldown or disabled,
# so the trigger is also recomputed in SQL. Thresholds come from the running container.
set -euo pipefail

SYMBOL="${SYMBOL:-SOLUSDT}"
BOT="${BOT_CONTAINER:-bot}"

PSQL="docker exec -i postgres psql -U ${POSTGRES_USER:-crypto} -d ${POSTGRES_DB:-crypto} -qtA -P pager=off"
PSQLT="docker exec -i postgres psql -U ${POSTGRES_USER:-crypto} -d ${POSTGRES_DB:-crypto} -P pager=off -P border=0 -P footer=off"

bold() { printf '\033[1m%s\033[0m\n' "$1"; }
dim()  { printf '  \033[2m%s\033[0m\n' "$1"; }
m()    { awk "BEGIN{printf \"%.1f\", $1/1000000}"; }

# The compose env var wins over appsettings.json, as it does inside the bot.
setting() {
    local v
    v=$(docker exec "$BOT" printenv "$1" 2>/dev/null || true)
    [ -n "$v" ] || v=$(docker exec "$BOT" cat /app/appsettings.json 2>/dev/null \
        | sed -n "s/.*\"$2\"[[:space:]]*:[[:space:]]*\([0-9.]*\).*/\1/p" | head -1)
    printf '%s' "$v"
}

COUNTX=$(setting FlowStrategy__Signal__TradeCountSurgeMultiple TradeCountSurgeMultiple)
WINDOW=$(setting FlowStrategy__Signal__CountWindowMinutes CountWindowMinutes)
MINVOL=$(setting FlowStrategy__Signal__MinVolumeUsd MinVolumeUsd)
MAXPS=$(setting FlowStrategy__Signal__MaxPerpSpotRatio MaxPerpSpotRatio)
COUNTX=${COUNTX:-0}; WINDOW=${WINDOW:-5}; MINVOL=${MINVOL:-0}; MAXPS=${MAXPS:-0}
# Trigger venues as a SQL list, e.g. 'BINANCE','OKX','BYBIT'.
TV=$(docker exec "$BOT" printenv FlowStrategy__Signal__TriggerVenuesCsv 2>/dev/null || true)
TV=${TV:-BINANCE,OKX,BYBIT}
VENUES="'$(printf '%s' "$TV" | sed "s/ //g; s/,/','/g")'"
NVEN=$(printf '%s' "$TV" | tr ',' '\n' | grep -c .)

render() {
clear 2>/dev/null || true
bold "flow -- $SYMBOL -- $(date -u '+%Y-%m-%d %H:%M:%S') UTC"
if [ "$COUNTX" = "0" ]; then
    printf '  \033[31mNo trigger read from %s -- container down, or the trigger is off.\033[0m\n' "$BOT"
fi
echo

# -- 1. The scorer's own answer -----------------------------------------------
bold "1. VERDICT OF EACH ACTIVE STRATEGY (the scorer that actually ran -- authoritative)"
$PSQLT <<SQL
SELECT v.strategy,
       v.code,
       date_trunc('second', now() - v.updated_at)::text AS age,
       left(v.detail, 96) AS detail
FROM strategy_verdicts v, bot_config c
WHERE c.id = 1 AND c.active_strategies @> ARRAY[v.strategy] ORDER BY v.strategy;
SQL
row=$($PSQL <<SQL
SELECT enabled, (SELECT count(*) FROM bot_trades WHERE status='OPEN') FROM bot_config WHERE id=1;
SQL
)
IFS="|" read -r en open <<< "$row"
printf '  %s open position(s)\n' "$open"
if [ "$en" = "f" ]; then
    printf '  \033[31mFROZEN\033[0m  bot_config.enabled = false -- this will not update.\n'
fi
echo

# -- 2. Closed buckets --------------------------------------------------------
bold "2. CLOSED BUCKETS -- volume and trade count"
$PSQLT <<SQL
WITH b AS (
  SELECT bucket_start,
         sum(buy_volume_usd)  AS buy,
         sum(sell_volume_usd) AS sell,
         sum(buy_volume_usd + sell_volume_usd) AS vol,
         sum(buy_count + sell_count) AS trades,
         count(*) AS venues
  FROM flow_bars_15m WHERE symbol='$SYMBOL' AND exchange IN ($VENUES) AND bucket_start > now() - interval '7 days'
  GROUP BY bucket_start),
base AS (SELECT percentile_cont(0.5) WITHIN GROUP (ORDER BY trades) AS med
         FROM b WHERE venues = $NVEN),
g AS (SELECT to_timestamp(floor(extract(epoch from now())/900)*900) AS open_bar)
SELECT to_char(bucket_start,'HH24:MI') AS bucket,
       '\$' || to_char(vol/1e6,'FM990.00') || 'M' AS volume,
       to_char((buy-sell)/nullif(vol,0),'S0.000') AS ofi,
       trades,
       to_char(trades/nullif(base.med,0),'FM990.0') || 'x' AS vs_normal
FROM b, base, g
WHERE bucket_start < g.open_bar AND bucket_start > now() - interval '3 hours'
ORDER BY bucket_start DESC;
SQL
echo

# -- 3. What the trigger reads, live ------------------------------------------
bold "3. LIVE TRIGGER: last ${WINDOW} min trades >= ${COUNTX}x normal AND 15 min volume >= \$$(m "$MINVOL")M AND perp/spot < ${MAXPS}"
$PSQLT <<SQL
WITH b AS (
  SELECT bucket_start, sum(buy_count + sell_count) AS trades, count(*) AS venues
  FROM flow_bars_15m WHERE symbol='$SYMBOL' AND exchange IN ($VENUES) AND bucket_start > now() - interval '7 days'
  GROUP BY bucket_start),
base AS (SELECT percentile_cont(0.5) WITHIN GROUP (ORDER BY trades) * $WINDOW / 15.0 AS med
         FROM b WHERE venues = $NVEN),
t AS (SELECT sum(quote_qty) FILTER (WHERE symbol='$SYMBOL' AND exchange IN ($VENUES)) AS vol,
             count(*) FILTER (WHERE symbol='$SYMBOL' AND exchange IN ($VENUES) AND trade_time >= now() - interval '$WINDOW minutes') AS n,
             count(*) FILTER (WHERE symbol='$SYMBOL' AND exchange IN ($VENUES) AND trade_time >= now() - interval '$WINDOW minutes' AND NOT is_buyer_maker) AS nb,
             sum(quote_qty) FILTER (WHERE symbol='${SYMBOL}_PERP')
               / nullif(sum(quote_qty) FILTER (WHERE symbol='$SYMBOL' AND exchange='BINANCE'), 0) AS ps
      FROM trades WHERE symbol IN ('$SYMBOL', '${SYMBOL}_PERP') AND trade_time >= now() - interval '15 minutes')
SELECT n AS trades,
       to_char(n / nullif(base.med,0),'FM990.0') || 'x' AS vs_normal,
       '\$' || to_char(vol/1e6,'FM990.00') || 'M' AS volume_15m,
       coalesce(to_char(ps,'FM990.0'), 'no perp data') AS perp_spot,
       CASE WHEN $COUNTX > 0 AND n >= $COUNTX * base.med AND vol >= $MINVOL
                 AND ($MAXPS = 0 OR coalesce(ps, 999) < $MAXPS)
            THEN '>>> ' || CASE WHEN 2*nb >= n THEN 'LONG' ELSE 'SHORT' END
            ELSE 'no' END AS fires
FROM t, base;
SQL
echo

# -- 4. Per venue ------------------------------------------------------------
bold "4. PER VENUE, newest closed bucket"
$PSQLT <<SQL
WITH g AS (SELECT to_timestamp(floor(extract(epoch from now())/900)*900) AS open_bar),
l AS (SELECT max(bucket_start) AS bs FROM flow_bars_15m, g
      WHERE symbol='$SYMBOL' AND bucket_start < g.open_bar)
SELECT f.exchange AS venue,
       '\$' || to_char((f.buy_volume_usd+f.sell_volume_usd)/1e6,'FM990.00') || 'M' AS volume,
       to_char(greatest(f.buy_volume_usd,f.sell_volume_usd)
               / nullif(least(f.buy_volume_usd,f.sell_volume_usd),0),'FM990.00') || ':1 ' ||
         CASE WHEN f.buy_volume_usd >= f.sell_volume_usd THEN 'B' ELSE 'S' END AS imbalance,
       to_char((f.buy_volume_usd-f.sell_volume_usd)
               / nullif(f.buy_volume_usd+f.sell_volume_usd,0),'S0.000') AS ofi,
       f.buy_count + f.sell_count AS prints,
       '\$' || to_char(greatest(f.max_buy_usd,f.max_sell_usd),'FM999,999,999') AS largest_print
FROM flow_bars_15m f, l
WHERE f.symbol='$SYMBOL' AND f.bucket_start = l.bs
ORDER BY f.exchange;
SQL
dim "the triggers read the AGGREGATE. This shows whether one venue, or one print,"
dim "is carrying the whole move."
echo

# -- 5. Whether a signal could become a trade even if one fired ---------------
# A bot blocked by a cap looks like one with nothing to trade. row_to_json so a missing
# column prints "not migrated" instead of aborting the statement.
bold "5. POSITION BOOK -- can a signal even become a trade?"
$PSQLT <<SQL
WITH o AS (SELECT COALESCE(strategy,'?') s, COALESCE(entry_path,'(unmarked)') p, side
           FROM bot_trades WHERE status='OPEN'),
c AS (SELECT row_to_json(b) j FROM bot_config b WHERE b.id=1),
l AS (SELECT (j->>'max_open_trades_per_strategy')::int ps,
             (j->>'max_open_per_side')::int pd, (j->>'max_open_high_volume')::int hv FROM c),
r AS (
  SELECT 1 ord, 'per strategy' lim,
    COALESCE((SELECT max(n) FROM (SELECT count(*) n FROM o GROUP BY s) x),0)::int cur, ps cap FROM l
  UNION ALL SELECT 2, 'per side',
    COALESCE((SELECT max(n) FROM (SELECT count(*) n FROM o GROUP BY s,side) x),0)::int, pd FROM l
  UNION ALL SELECT 3, 'high-volume (HV)',
    (SELECT count(*) FROM o WHERE p IN ('HIGH_VOLUME','HIGH_VOLUME_REVERSAL','TRADE_COUNT'))::int, hv FROM l)
SELECT lim AS limit_on, cur AS open, COALESCE(cap::text,'--') AS cap,
       CASE WHEN cap IS NULL THEN 'not migrated'
            WHEN cap = 0 THEN 'disabled'
            WHEN cur >= cap THEN 'BLOCKING'
            ELSE 'room' END AS status
FROM r ORDER BY ord;
SQL

dim "the caps are gates in series: an HV position uses a per-strategy slot, never an extra one"

$PSQLT <<SQL
SELECT COALESCE(strategy,'?') AS strategy, COALESCE(entry_path,'(unmarked)') AS via,
       side, to_char(opened_at,'MM-DD HH24:MI') AS opened,
       round(entry_price,3) AS entry, round(stop_price,3) AS stop, round(target_price,3) AS target
FROM bot_trades WHERE status='OPEN' ORDER BY opened_at;
SQL
$PSQLT <<SQL
SELECT active_strategies::text AS trading, enabled, paper_mode,
       max_entries_per_day AS cap_per_day,
       cooldown_seconds AS cooldown_s
FROM bot_config WHERE id=1;
SQL
}

if [ "${1:-}" = "-w" ]; then
    while true; do render; sleep 30; done
else
    render
fi
