// Summarises what logger.mjs collected. Usage: node report.mjs [dataDir]
//
// An "episode" is one pair staying under $1 (after fees) across consecutive polls. The
// guaranteed profit of an episode is counted at its first poll, on the shares the top of
// both books could fill (capped at 50), ignoring the $2 bonus case - a floor, not a guess.

import fs from 'node:fs';
import path from 'node:path';

const dir = process.argv[2] || '/data';
const read = (prefix) => fs.readdirSync(dir).filter((f) => f.startsWith(prefix)).sort()
  .flatMap((f) => fs.readFileSync(path.join(dir, f), 'utf8').trim().split('\n').filter(Boolean).map(JSON.parse));

const stats = read('stats-'), opps = read('opps-');
const q = (a, p) => (a.length ? a[Math.min(a.length - 1, Math.floor(p * a.length))] : NaN);

const hours = new Set(stats.map((s) => s.hour));
const pairs = new Set(stats.map((s) => s.event + '|' + s.legs.join('+')));
console.log(`Data: ${hours.size} hours, ${pairs.size} pairs watched, ${stats.reduce((s, x) => s + x.polls, 0)} pair-polls priced`);

const mins = stats.map((s) => s.minCostWithFee).sort((a, b) => a - b);
console.log('Cheapest cost+fee per pair-hour: ' +
  ['0', '1', '5', '25', '50'].map((p) => `p${p}=${q(mins, p / 100).toFixed(3)}`).join('  '));
for (const kind of ['series+hcp', 'hcp+hcp', 'partition']) {
  const m = stats.filter((s) => s.kind === kind).map((s) => s.minCostWithFee).sort((a, b) => a - b);
  if (m.length) console.log(`  ${kind.padEnd(11)} n=${m.length}  min=${m[0].toFixed(3)}  median=${q(m, 0.5).toFixed(3)}`);
}

console.log(`\nPolls under $1 after fees: ${opps.length}`);
if (!opps.length) process.exit(0);

const byId = new Map();
for (const o of opps) (byId.get(o.id) || byId.set(o.id, []).get(o.id)).push(o);
const episodes = [];
for (const rows of byId.values()) {
  rows.sort((a, b) => a.t.localeCompare(b.t));
  let cur = [rows[0]];
  for (let i = 1; i < rows.length; i++) {
    const gap = (Date.parse(rows[i].t) - Date.parse(rows[i - 1].t)) / 1000;
    if (gap <= 90) cur.push(rows[i]); else { episodes.push(cur); cur = [rows[i]]; }
  }
  episodes.push(cur);
}

console.log(`Episodes: ${episodes.length} on ${new Set(opps.map((o) => o.slug)).size} matches`);
let total = 0;
for (const e of episodes.sort((a, b) => b[0].net - a[0].net)) {
  const f = e[0], secs = (Date.parse(e[e.length - 1].t) - Date.parse(f.t)) / 1000;
  const shares = Math.min(50, f.topSize);
  total += shares * f.net;
  console.log(`  ${f.t.slice(5, 16)}  ${f.game.padEnd(8)} ${f.kind.padEnd(11)} net ${(100 * f.net).toFixed(1)}c  ` +
    `top ${Math.round(f.topSize)} sh  lasted ${Math.round(secs)}s (${e.length} polls)  ` +
    `net@10/50/100: ${[10, 50, 100].map((n) => (f.netAt[n] == null ? '-' : (100 * f.netAt[n]).toFixed(1) + 'c')).join('/')}  | ${f.event.slice(0, 40)}`);
}
console.log(`\nGuaranteed floor if every episode had been taken at its first poll (<=50 sh): $${total.toFixed(2)}`);
