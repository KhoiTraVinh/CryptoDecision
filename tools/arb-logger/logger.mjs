// Read-only logger for cross-market "cover" pairs on Polymarket esports matches.
//
// Question it answers: does a pair of markets on the same match that together pay at
// least $1 in every outcome ever cost less than $1 at prices you can actually BUY - the
// best asks, with sizes, after the taker fee?
//
// Historical minute midpoints cannot answer that: on thin handicap books they sit near
// 0.50 or lag the series, and showed ~1,000 "opportunities" that the live book never
// confirmed (2026-12-05 study). Only asks and sizes logged over time can.
//
// Pairs, for a match between A and B:
//   series+hcp  Series X + Handicap Y(+k.5), Y != X   pays $1, or $2 if X wins narrowly
//   hcp+hcp     A(+k.5) + B(+k.5)                       pays $1 or $2
//   partition   A(-1.5) + B(-1.5) + Over 2.5 (BO3)      pays exactly $1
//
// Never signs, never posts an order, never reads a key. GET Gamma, POST /books only.

import fs from 'node:fs';
import path from 'node:path';

const GAMMA = 'https://gamma-api.polymarket.com';
const CLOB = 'https://clob.polymarket.com';
const TAGS = (process.env.TAGS || 'dota-2,league-of-legends,counter-strike,valorant').split(',');
const POLL_S = Number(process.env.POLL_SECONDS || 20);
const REFRESH_S = Number(process.env.REFRESH_SECONDS || 120);
const OUT = process.env.OUT_DIR || '/data';
const ONCE = process.env.ONCE === '1';

// Taker fee measured from the account's own fills: 5% x p x (1 - p) per share.
const fee = (p) => 0.05 * p * (1 - p);

const log = (...a) => console.log(new Date().toISOString().slice(0, 19) + 'Z', ...a);
const day = () => new Date().toISOString().slice(0, 10);
const write = (kind, obj) => fs.appendFileSync(path.join(OUT, `${kind}-${day()}.jsonl`), JSON.stringify(obj) + '\n');

async function get(url) {
  const r = await fetch(url, { headers: { 'accept-encoding': 'gzip' }, signal: AbortSignal.timeout(20000) });
  if (!r.ok) throw new Error(`${r.status} ${url.slice(0, 90)}`);
  return r.json();
}

async function post(url, body) {
  const r = await fetch(url, {
    method: 'POST',
    headers: { 'content-type': 'application/json', 'accept-encoding': 'gzip' },
    body: JSON.stringify(body),
    signal: AbortSignal.timeout(20000),
  });
  if (!r.ok) throw new Error(`${r.status} ${url}`);
  return r.json();
}

const parse = (s) => { try { return JSON.parse(s); } catch { return []; } };

// -- Which pairs exist right now ------------------------------------------------

let pairs = [];

async function refresh() {
  const next = [];
  const game = { 'dota-2': 'Dota 2', 'league-of-legends': 'LoL', 'counter-strike': 'Counter-Strike', valorant: 'Valorant' };

  for (const tag of TAGS) {
    for (let off = 0; off < 1000; off += 50) {
      let page;
      try { page = await get(`${GAMMA}/events?tag_slug=${tag}&closed=false&limit=50&offset=${off}`); }
      catch (e) { log('gamma', tag, off, e.message); break; }
      if (!page.length) break;

      for (const ev of page) {
        const open = (ev.markets || []).filter((m) => !m.closed && m.acceptingOrders !== false);
        const series = open.find((m) => /\(BO\d\)/.test(m.question) && !/Game \d|Handicap|Total/i.test(m.question));
        const hcps = open.filter((m) => /^Game Handicap:.*\(-\d\.5\).*\(\+\d\.5\)/.test(m.question));
        if (!series || !hcps.length) continue;

        const so = parse(series.outcomes), st = parse(series.clobTokenIds);
        const base = { game: game[tag] || tag, event: ev.title, slug: ev.slug };

        // outcome[0] is the -k.5 side, outcome[1] the +k.5 side.
        const H = hcps.map((h) => {
          const ho = parse(h.outcomes), ht = parse(h.clobTokenIds);
          return { q: h.question, k: h.question.match(/\(\+(\d)\.5\)/)[1], minusTeam: ho[0], minusTok: ht[0], plusTeam: ho[1], plusTok: ht[1] };
        });

        for (const h of H) {
          const si = so.indexOf(h.plusTeam);
          if (si < 0) continue;
          next.push({ ...base, kind: 'series+hcp', id: `${st[1 - si]}|${h.plusTok}`,
            legs: [{ tok: st[1 - si], label: `Series ${so[1 - si]}` }, { tok: h.plusTok, label: `${h.plusTeam} +${h.k}.5` }] });
        }

        for (let i = 0; i < H.length; i++)
          for (let j = i + 1; j < H.length; j++)
            if (H[i].plusTeam !== H[j].plusTeam && H[i].k === H[j].k)
              next.push({ ...base, kind: 'hcp+hcp', id: `${H[i].plusTok}|${H[j].plusTok}`,
                legs: [{ tok: H[i].plusTok, label: `${H[i].plusTeam} +${H[i].k}.5` }, { tok: H[j].plusTok, label: `${H[j].plusTeam} +${H[j].k}.5` }] });

        const total = open.find((m) => /^Games Total: O\/U 2\.5/.test(m.question));
        const m15 = H.filter((h) => h.k === '1');
        if (total && m15.length >= 2 && m15[0].minusTeam !== m15[1].minusTeam) {
          const to = parse(total.outcomes), tt = parse(total.clobTokenIds);
          const over = tt[to.indexOf('Over')];
          if (over)
            next.push({ ...base, kind: 'partition', id: `${m15[0].minusTok}|${m15[1].minusTok}|${over}`,
              legs: [{ tok: m15[0].minusTok, label: `${m15[0].minusTeam} -1.5` }, { tok: m15[1].minusTok, label: `${m15[1].minusTeam} -1.5` }, { tok: over, label: 'Over 2.5' }] });
        }
      }
    }
  }

  pairs = next;
  log(`refresh: ${pairs.length} pairs on ${new Set(pairs.map((p) => p.slug)).size} matches`);
}

// -- Books -------------------------------------------------------------------------

async function books(tokens) {
  const out = {};
  for (let i = 0; i < tokens.length; i += 100) {
    const chunk = tokens.slice(i, i + 100).map((t) => ({ token_id: t }));
    let res;
    try { res = await post(`${CLOB}/books`, chunk); } catch (e) { log('books', e.message); continue; }
    for (const b of res || []) {
      const asks = (b.asks || []).map((x) => ({ p: +x.price, s: +x.size })).sort((a, c) => a.p - c.p);
      out[b.asset_id] = asks;
    }
  }
  return out;
}

// Average price to buy `shares` walking up the asks; null when the book is too thin.
function vwap(asks, shares) {
  let left = shares, cost = 0;
  for (const a of asks) {
    const take = Math.min(left, a.s);
    cost += take * a.p; left -= take;
    if (left <= 1e-9) return cost / shares;
  }
  return null;
}

// -- Poll --------------------------------------------------------------------------

const hourly = new Map();   // pair id -> { min, polls, pair }
let hourStamp = new Date().toISOString().slice(0, 13);

function flushHour() {
  for (const [id, v] of hourly)
    write('stats', { hour: hourStamp, game: v.pair.game, event: v.pair.event, kind: v.pair.kind,
      legs: v.pair.legs.map((l) => l.label), polls: v.polls, minCostWithFee: +v.min.toFixed(4) });
  hourly.clear();
}

async function poll() {
  if (!pairs.length) return;
  const toks = [...new Set(pairs.flatMap((p) => p.legs.map((l) => l.tok)))];
  const bk = await books(toks);
  const t = new Date().toISOString();
  let opps = 0, priced = 0;

  for (const pr of pairs) {
    const tops = pr.legs.map((l) => (bk[l.tok] || [])[0]);
    if (tops.some((x) => !x)) continue;
    priced++;

    const cost = tops.reduce((s, x) => s + x.p, 0);
    const f = tops.reduce((s, x) => s + fee(x.p), 0);
    const h = hourly.get(pr.id) || { min: 9, polls: 0, pair: pr };
    h.min = Math.min(h.min, cost + f); h.polls++;
    hourly.set(pr.id, h);

    if (cost + f >= 1) continue;
    opps++;

    // How many shares the edge survives: walk each leg's asks for a few sizes.
    const depth = {};
    for (const n of [10, 50, 100]) {
      const v = pr.legs.map((l) => vwap(bk[l.tok], n));
      depth[n] = v.some((x) => x === null) ? null : +(1 - v.reduce((s, x) => s + x + fee(x), 0)).toFixed(4);
    }

    write('opps', { t, game: pr.game, event: pr.event, slug: pr.slug, kind: pr.kind, id: pr.id,
      legs: pr.legs.map((l, i) => ({ label: l.label, tok: l.tok, ask: tops[i].p, size: tops[i].s })),
      cost: +cost.toFixed(4), fee: +f.toFixed(4), net: +(1 - cost - f).toFixed(4),
      topSize: Math.min(...tops.map((x) => x.s)), netAt: depth });
  }

  log(`poll: ${priced}/${pairs.length} pairs priced, ${opps} under $1 after fees`);
}

// -- Loop --------------------------------------------------------------------------

fs.mkdirSync(OUT, { recursive: true });
log(`arb-logger: tags=${TAGS.join(',')} poll=${POLL_S}s refresh=${REFRESH_S}s out=${OUT}`);

let refreshedAt = 0;
for (;;) {
  try {
    if (Date.now() - refreshedAt > REFRESH_S * 1000) { await refresh(); refreshedAt = Date.now(); }
    await poll();
    const hs = new Date().toISOString().slice(0, 13);
    if (hs !== hourStamp) { flushHour(); hourStamp = hs; }
  } catch (e) { log('cycle failed:', e.message); }
  if (ONCE) { flushHour(); break; }
  await new Promise((r) => setTimeout(r, POLL_S * 1000));
}
