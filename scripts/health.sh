#!/usr/bin/env bash
# Health check, run on the stack host:
#     bash ~/cryptodecision/scripts/health.sh
# Checks that each invariant actually holds, not just that containers are up.
# Services are derived from the compose file, never hardcoded.

set -uo pipefail
cd "$(dirname "$0")/.." || exit 1

if docker compose version >/dev/null 2>&1; then C="docker compose"; else C="docker-compose"; fi
PSQL="docker exec -i postgres psql -U ${POSTGRES_USER:-crypto} -d ${POSTGRES_DB:-crypto} -qtA"

# Compose lowercases the project name: CryptoDecision/ -> cryptodecision.
PROJECT=${COMPOSE_PROJECT_NAME:-$(basename "$PWD" | tr '[:upper:]' '[:lower:]' | tr -cd 'a-z0-9_-')}

fails=0
warns=0

# Never `docker logs | grep -q`: grep exits early, docker logs takes SIGPIPE and
# pipefail reports a present pattern as absent. grep -c reads all input.
log_has() { # service  since  pattern
    local n
    n=$(docker logs "$1" --since "$2" 2>/dev/null | grep -c -- "$3") || true
    [ "${n:-0}" -gt 0 ]
}
ok()    { printf '  \033[32mOK\033[0m    %s\n' "$1"; }
warn()  { printf '  \033[33mWARN\033[0m  %s\n' "$1"; warns=$((warns + 1)); }
fail()  { printf '  \033[31mFAIL\033[0m  %s\n' "$1"; fails=$((fails + 1)); }
title() { printf '\n\033[1m%s\033[0m\n' "$1"; }

# --------------------------------------------------------------- 1 containers
title "1. Containers"
services=$($C config --services 2>/dev/null | sort)
if [ -z "$services" ]; then
    fail "compose config returned no services -- wrong directory, or compose is broken"
else
    for s in $services; do
        # By label: `compose ps -aq <svc>` says "no such service" when it has no container.
        cid=$(docker ps -aq \
            --filter "label=com.docker.compose.project=$PROJECT" \
            --filter "label=com.docker.compose.service=$s" | head -1)
        if [ -z "$cid" ]; then
            fail "$s: no container at all -- never started, or removed"
            continue
        fi
        # Pipe-delimited: an empty RestartPolicy.Name would collapse under word-splitting.
        info=$(docker inspect "$cid" --format '{{.State.Status}}|{{.State.ExitCode}}|{{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}|{{.HostConfig.RestartPolicy.Name}}|{{.RestartCount}}')
        IFS='|' read -r state code health policy restarts <<<"$info"

        # Docker's default policy ("no" or "") equals an explicit `restart: "no"`, so only an
        # explicit long-running policy is trusted; otherwise accept a clean exit or a healthy process.
        case "$policy" in
            unless-stopped | always | on-failure) longrunning=1 ;;
            *)                                    longrunning=0 ;;
        esac

        if [ "$longrunning" -eq 0 ]; then
            case "$state:$code:$health" in
                exited:0:*)       ok   "$s: completed (exit 0)" ;;
                exited:*:*)       fail "$s: exited $code -- docker logs $s" ;;
                running:*:healthy) ok  "$s: running, healthy" ;;
                running:*:none)   ok   "$s: running (no healthcheck defined)" ;;
                running:*:starting) warn "$s: running, health check still starting" ;;
                running:*:*)      fail "$s: running but health=$health -- docker logs $s" ;;
                *)                warn "$s: $state" ;;
            esac
            # Running with no restart policy: will not survive a reboot (warned below).
            if [ "$state" = "running" ]; then
                norestart="${norestart:-} $s"
            fi
        else
            case "$state:$health" in
                running:healthy)  ok   "$s: running, healthy" ;;
                running:none)     ok   "$s: running (no healthcheck defined)" ;;
                # `starting` is the start_period, not a failure.
                running:starting) warn "$s: running, health check still starting -- re-run in a minute" ;;
                running:*)        fail "$s: running but health=$health -- docker logs $s" ;;
                *)                fail "$s: $state (exit $code) -- docker logs $s" ;;
            esac
            if [ "${restarts:-0}" -gt 0 ]; then
                warn "$s: has restarted $restarts time(s) -- crash-looping, or OOM-killed"
            fi
        fi
    done

    if [ -n "${norestart:-}" ]; then
        warn "no restart policy on:${norestart} -- these will NOT come back after a reboot"
        printf '        Everything downstream of them fails while looking like a bot problem.\n'
        printf '        Fix the running containers now, with no downtime and no data loss:\n'
        printf '            docker update --restart unless-stopped%s\n' "$norestart"
        printf '        The compose file needs the same change to survive a recreate.\n'
    fi
fi

# --------------------------------------------------------------- 2 the loop
title "2. Bot loop (this has stalled silently twice)"
row=$($PSQL -c "SELECT enabled, paper_mode, symbol, COALESCE(EXTRACT(EPOCH FROM now() - last_eval_at)::INT, -1), eval_interval_seconds FROM bot_config WHERE id = 1;" 2>/dev/null)
if [ -z "$row" ]; then
    fail "cannot read bot_config -- postgres unreachable, or the password does not match"
else
    IFS='|' read -r enabled paper symbol age interval <<<"$row"
    limit=$(( ${interval:-60} * 3 ))
    if [ "$enabled" != "t" ]; then
        fail "bot_config.enabled = false. Either you stopped it, or A CIRCUIT BREAKER TRIPPED."
        printf '        why:    docker logs bot --since 24h | grep -i "circuit breaker"\n'
        printf '        re-arm: docker exec postgres psql -U crypto -d crypto -c "UPDATE bot_config SET enabled = true WHERE id = 1;"\n'
    elif [ "$age" -lt 0 ]; then
        fail "enabled = true but last_eval_at is NULL -- the loop has never completed a cycle"
    elif [ "$age" -gt "$limit" ]; then
        fail "loop is STALLED: last cycle ${age}s ago, interval ${interval}s (limit ${limit}s)"
    else
        ok "loop alive: last cycle ${age}s ago (interval ${interval}s)"
    fi
    if [ "$paper" = "t" ]; then
        ok "paper_mode = true (no real money at risk)"
    else
        warn "paper_mode = FALSE -- this is trading real money"
    fi
    ok "symbol = $symbol"
fi

# --------------------------------------------------------------- 3 ingestion
title "3. Ingestion -- all three venues, right now"
# A dead venue socket logs no error; it only shows up as missing trades.
ing=$($PSQL -c "SELECT exchange, COUNT(*) FROM trades WHERE trade_time > now() - INTERVAL '5 minutes' GROUP BY exchange;" 2>/dev/null)
live=0
for venue in BINANCE BYBIT OKX; do
    n=$(printf '%s\n' "$ing" | awk -F'|' -v v="$venue" '$1 == v { print $2 }')
    if [ -n "${n:-}" ] && [ "$n" -gt 0 ]; then
        ok "$venue: $n trades in the last 5 min"
        live=$((live + 1))
    else
        fail "$venue: NO trades in the last 5 min -- socket dead or unsubscribed"
    fi
done
if [ "$live" -lt 2 ]; then
    warn "only $live venue(s) printing. Check which venue is missing above."
fi
if ! printf '%s\n' "$ing" | grep -q '^BINANCE'; then
    fail "BINANCE is not printing."
fi

# --------------------------------------------------------------- 4 readiness
title "4. Signal readiness (can the strategy score at all?)"
r=$($PSQL -c "SELECT bars_available, bars_required, enough_bars, bars_fresh, ready, eta, newest_bucket_age FROM v_flow_signal_readiness;" 2>/dev/null)
if [ -z "$r" ]; then
    warn "v_flow_signal_readiness returned no rows -- no flow bars for this symbol yet"
else
    IFS='|' read -r have need enough fresh ready eta bage <<<"$r"
    if [ "$ready" = "t" ]; then
        ok "ready: $have/$need bars, newest bar $bage old"
    else
        warn "NOT ready: $have/$need bars (enough=$enough fresh=$fresh), eta $eta, newest bar $bage old"
    fi
fi

# --------------------------------------------------------------- 5 results
mode=$([ "${paper:-t}" = "t" ] && echo PAPER || echo LIVE)
title "5. $mode results, last 24h"
t=$($PSQL -c "SELECT COUNT(*), COALESCE(ROUND(SUM(pnl_usd), 4), 0), (COUNT(*) FILTER (WHERE pnl_usd > 0)), (COUNT(*) FILTER (WHERE status IN ('OPEN', 'PENDING'))) FROM bot_trades WHERE mode = '$mode' AND opened_at > now() - INTERVAL '24 hours';" 2>/dev/null)
IFS='|' read -r n pnl wins open <<<"${t:-0|0|0|0}"
ok "${n:-0} trades, ${wins:-0} winners, PnL ${pnl:-0} USDT, ${open:-0} still open"
open_now=${open:-0}
if [ "${n:-0}" = "0" ]; then
    printf '        Zero trades is normal here -- the abstain reasons below say why.\n'
fi

# --------------------------------------------------------------- 5b verdict
title "5b. The strategy's verdict right now"
# From strategy_verdicts, not the log: the log is throttled (code change, then every
# 120th repeat), so its newest line can be an hour old.
if [ "$($PSQL -c "SELECT to_regclass('public.strategy_verdicts') IS NOT NULL")" != "t" ]; then
    warn "strategy_verdicts missing -- apply sql/034 and restart the bot"
else
    rows=0
    while IFS='|' read -r sv_strat sv_code sv_age sv_detail; do
        [ -z "$sv_strat" ] && continue
        rows=$((rows + 1))
        ok "$sv_strat  $sv_code  (${sv_age}s ago)"
        printf '        %s\n' "$sv_detail"
    done < <($PSQL -c "SELECT strategy, code, round(extract(epoch FROM now()-updated_at))::int, left(detail,150) FROM strategy_verdicts ORDER BY strategy")

    [ "$rows" -eq 0 ] && warn "no verdict recorded yet -- the bot has not completed a cycle since sql/034"

    # Against the freshest row: all active strategies are written in the same cycle,
    # so one current row means the loop is reaching the strategies.
    vage=$($PSQL -c "SELECT COALESCE(MIN(EXTRACT(EPOCH FROM now()-updated_at))::INT, 99999) FROM strategy_verdicts")

    # At the per-strategy open limit the loop skips the strategy, so staleness is expected.
    if [ "${vage:-0}" -gt 300 ]; then
        if [ "${open_now:-0}" -gt 0 ]; then
            printf '        Stale because %s position(s) are open: at the per-strategy limit the\n' "$open_now"
            printf '        loop stops evaluating entries, so no new verdict is formed. Expected.\n'
        else
            fail "verdict is ${vage}s old with no position open -- cycles are running without reaching the strategy"
        fi
    fi
fi

# ------------------------------------------------- 5c position book and limits
title "5c. Position book against the caps"
# A signal blocked by a cap looks like no signal. Read via row_to_json so a missing
# column prints instead of aborting the statement.
limits=$($PSQL <<SQL
WITH o AS (SELECT COALESCE(strategy,'?') s, COALESCE(entry_path,'') p, side
           FROM bot_trades WHERE status='OPEN'),
c AS (SELECT row_to_json(b) j FROM bot_config b WHERE b.id=1)
SELECT COALESCE((SELECT max(n) FROM (SELECT count(*) n FROM o GROUP BY s) x),0),
       COALESCE((j->>'max_open_trades_per_strategy'),'-'),
       (SELECT count(*) FROM o WHERE p IN ('HIGH_VOLUME','HIGH_VOLUME_REVERSAL','TRADE_COUNT')),
       COALESCE((j->>'max_open_high_volume'),'-'),
       COALESCE((j->>'active_strategies'),'?')
FROM c;
SQL
)
if [ -n "$limits" ]; then
    IFS='|' read -r lStrat lStratCap lHv lHvCap lActive <<<"$limits"
    ok "open $lStrat/$lStratCap   ·   high-volume $lHv/$lHvCap"
    printf '        trading: %s\n' "$lActive"
else
    warn "could not read the position book"
fi

# --------------------------------------------------------------- 6 abstains
title "6. Why it is not entering (abstain codes logged in 24h)"
# Log lines, not decisions: an abstention is logged on code change and then every 120th
# repeat, so counts show which reasons are in play, not how often.
# Filtered on the strategies' SourceContext: [Risk] and the circuit breaker also log "Code".
counted=$(docker logs bot --since 24h 2>/dev/null \
    | grep '"SourceContext":"CryptoDecision.BotService.Strategies' \
    | grep -o '"Code":"[A-Z_]*"' | sed 's/.*://; s/"//g' \
    | sort | uniq -c | sort -rn | head -8 \
    | awk '{ printf "        %-34s %s\n", $2, $1 }')
if [ -n "$counted" ]; then
    printf '%s\n' "$counted"
else
    printf '        no abstain codes logged -- either it is entering, or the loop is not running\n'
fi

# --------------------------------------------------------------- 7 errors
title "7. Errors and fatals, last hour"
for svc in bot processor ingestion; do
    n=$(docker logs "$svc" --since 1h 2>/dev/null | grep -c '"@l":"\(Error\|Fatal\|Critical\)"')
    if [ "${n:-0}" -eq 0 ]; then
        ok "$svc: clean"
    else
        warn "$svc: $n error/fatal line(s)"
        # Serilog templates: placeholder values live in sibling JSON properties.
        docker logs "$svc" --since 1h 2>&1 | grep '"@l":"\(Error\|Fatal\|Critical\)"' \
            | grep -o '"@mt":"[^"]*"' | sed 's/"@mt":"//; s/"$//' | sort -u | head -3 \
            | sed 's/^/          . /'
        printf '          full detail: docker logs %s --since 1h | grep '"'"'"@l":"Error"'"'"'\n' "$svc"
    fi
done
# 50110 is harmless until paper_mode = false, hence WARN. Match the JSON field: the bare
# number appears in Serilog timestamp fractions.
if log_has bot 24h '"sCode":"50110"'; then
    warn "OKX 50110: this host's IP is NOT on the API key whitelist."
    printf '        Harmless while paper_mode = true. Blocks every order the moment it is false.\n'
fi
if log_has bot 24h 'credentials authenticated'; then
    ok "OKX credentials authenticated"
fi

# Known deploy race: processor starts before db-migrate creates the SQL functions and
# retries only after its 60-min interval. Match "42883: function", not the bare number.
if log_has processor 1h '42883: function'; then
    up=$(docker inspect "$(docker ps -aq --filter "label=com.docker.compose.project=$PROJECT" --filter "label=com.docker.compose.service=processor" | head -1)" --format '{{.State.StartedAt}}' 2>/dev/null)
    warn "processor hit 42883 (SQL function missing) -- the known deploy race, started $up"
    printf '        Expected right after a deploy and it self-heals, but the next\n'
    printf '        aggregation attempt is a full interval away, so up to an hour of\n'
    printf '        flow bars is lost per deploy. If it is still appearing an hour\n'
    printf '        after the deploy, db-migrate did NOT apply -- check that first.\n'
fi

# --------------------------------------------------------------- 8 arming
title "8. Live-trading gates (all three, by name)"
# A defaulted ${VAR:-} substitution is silent, so show whether each is set.
# A key linked from the app (client_link) takes the place of the env key.
linked=$($PSQL -c "SELECT count(*) FROM client_link WHERE id = 1;" 2>/dev/null)
if [ "${linked:-0}" -gt 0 ]; then
    ok "OKX key: linked from the app (client_link, account 1)"
else
    for v in Okx__ApiKey Okx__ApiSecret Okx__Passphrase; do
        val=$(docker exec bot printenv "$v" 2>/dev/null || true)
        if [ -n "$val" ]; then
            ok "$v: set (${#val} chars)"
        else
            warn "$v: EMPTY and no app-linked key -- no OKX order can be placed"
        fi
    done
fi
# Three independent switches gate real money; print all three together.
pm=$($PSQL -c "SELECT paper_mode FROM bot_config WHERE id = 1;" 2>/dev/null)
lt=$(docker exec bot printenv Okx__EnableLiveTrading 2>/dev/null || echo "unset")
dt=$(docker exec bot printenv Okx__DemoTrading 2>/dev/null || echo "unset")
printf '        bot_config.paper_mode   = %s   (true = internal simulation, OKX never called)\n' "${pm:-?}"
printf '        Okx__EnableLiveTrading  = %s   (the arm switch)\n' "${lt:-unset}"
printf '        Okx__DemoTrading        = %s   (true = OKX simulated endpoint, not real funds)\n' "${dt:-unset}"
if [ "${pm:-t}" = "f" ] && [ "${lt:-}" = "true" ] && [ "${dt:-}" = "false" ]; then
    warn "all three gates open: this is REAL MONEY"
else
    ok "real money is NOT reachable in this configuration"
fi

# --------------------------------------------------------------- 9 resources
title "9. Host resources"
df -h / | awk 'NR == 2 { u = $5 + 0; printf "  %s    disk %s used of %s\n", (u > 85 ? "\033[31mFAIL\033[0m" : (u > 70 ? "\033[33mWARN\033[0m" : "\033[32mOK\033[0m  ")), $5, $2 }'
if command -v free >/dev/null 2>&1; then
    free -m | awk 'NR == 2 { p = int(100 * ($2 - $7) / $2); printf "  %s    memory %d%% committed (%d MB available of %d MB)\n", (p > 92 ? "\033[31mFAIL\033[0m" : (p > 85 ? "\033[33mWARN\033[0m" : "\033[32mOK\033[0m  ")), p, $7, $2 }'
else
    printf '        (no `free` on this platform -- host memory not checked)\n'
fi
printf '\n  per-container memory:\n'
docker stats --no-stream --format '        {{.Name}}  {{.MemUsage}}  {{.MemPerc}}' 2>/dev/null | sort
# Planner estimate: counting 60 days of trades would read the whole table.
rows=$($PSQL -c "SELECT COALESCE(SUM(GREATEST(c.reltuples, 0)), 0)::BIGINT FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid WHERE i.inhparent = 'trades'::regclass;" 2>/dev/null)
size=$($PSQL -c "SELECT pg_size_pretty(pg_database_size(current_database()));" 2>/dev/null)
printf '        postgres: about %s rows in trades, database %s -- 60-day retention settles near 20 GB\n' "${rows:-?}" "${size:-?}"

# --------------------------------------------------------------- verdict
printf '\n'
if [ "$fails" -gt 0 ]; then
    printf '\033[31m%d FAIL, %d WARN -- something is actually broken, see above.\033[0m\n' "$fails" "$warns"
    exit 1
fi
if [ "$warns" -gt 0 ]; then
    printf '\033[33m0 FAIL, %d WARN -- running, but read the warnings.\033[0m\n' "$warns"
    exit 0
fi
printf '\033[32mAll checks passed.\033[0m\n'
exit 0
