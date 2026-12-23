// 27-startup: the app starts quickly, and without one long freeze, with the saved-message store as full as it can get
// (MessageArchive.MaxTotal = 10,000). Those limits were chosen by start-up time on an old phone; this guards them.
// The client here is a Debug build at full speed, which reads messages about as fast as a Release build at 5-6x CPU
// throttling (measured 2026-12-10: 10,000 messages add about 2 s here, 3.6-4.2 s to a Release build at 6x).
import { open, A_URL, ok, done, sleep, longTasks, LONGTASK_INIT } from './lib.mjs';

const PER = 1000, CONVS = 12, TOTAL = 10000; // 12,000 rows: over the total, so the limit is checked too
const rowCount = p => p.ev(`relayMessenger.messageStore.getPage(null, 100000).then(r => r.length)`);

// Reloads and returns when the list showed \`ready\` (ms since navigation) and the longest main-thread task until a little after.
async function start(p, ready) {
  await p.send('Page.reload');
  await sleep(300);
  const shown = await p.waitFor(ready, 60000);
  const ms = Math.round(await p.ev(`performance.now()`));
  await sleep(1500);
  return { shown, ms, longest: Math.round((await longTasks(p))?.max ?? -1) };
}
const median = a => a.toSorted((x, y) => x.ms - y.ms)[a.length >> 1];
async function measure(p, ready) { const r = []; for (let i = 0; i < 3; i++) r.push(await start(p, ready)); return median(r); }

const p = await open(A_URL, { init: LONGTASK_INIT });
await sleep(4000);
await p.ev(`relayMessenger.messageStore.clear().then(() => true)`);
const empty = await measure(p, `document.querySelectorAll('.conv-card').length > 0`);

await p.ev(`(async () => {
  const now = Date.now() - 3600000;
  for (let c = 0; c < ${CONVS}; c++)
    await relayMessenger.messageStore.write(Array.from({ length: ${PER} }, (_, i) => { const ts = now - (${PER} - i) * 1000; return {
      from: 0x10000000 + c, id: i + 1, to: 0x22222222, fromName: 'Node ' + c, text: 'Saved message ' + i + ' with about sixty characters of ordinary chat',
      channel: null, isMessage: true, out: false, ts, pending: false, relayMs: ts }; }), []);
  return true; })()`);
const ready = `[...document.querySelectorAll('.conv-card')].filter(c => c.innerText.includes('Saved message ${PER - 1} ')).length >= ${CONVS}`;
await start(p, ready); // the first load trims to the limit
await sleep(2000);
const rows = await rowCount(p);
ok('ST.1 over 10,000 saved messages are cut to the total limit, spread over the conversations', rows <= TOTAL && rows >= TOTAL - CONVS, `${CONVS * PER} -> ${rows}`);

const full = await measure(p, ready);
ok('ST.2 a full store shows every conversation within a few seconds of an empty one', full.shown && full.ms - empty.ms < 5000, `empty ${empty.ms} ms, full ${full.ms} ms`);
ok('ST.3 loading it never freezes the page for long (it is read in pages)', full.longest >= 0 && full.longest < empty.longest + 500, `longest task: empty ${empty.longest} ms, full ${full.longest} ms`);

await p.ev(`relayMessenger.messageStore.clear().then(() => true)`);
await p.send('Page.reload'); await sleep(3000);
done();
