// RL: after a reload everything is still there and the history sync catches up: DMs from an old number decrypt even when
// its thread is opened first, channel history is shown, renumbered numbers stay hidden. And a page closed in the middle
// of a large stream resumes where it was and loses no NodeInfo (docs/history-sync-plan.md §4, §6 "Persistence").
// Needs 03-radio.mjs first (the kept LongFast and the DM with the old number).
import { open, ok, done, closeAll, sleep, nodeCards, openConversation, waitSynced, syncState, radios, A_URL } from './lib.mjs';

await closeAll();
let A = await open(A_URL);
ok('RL.0 after the reload the history sync finishes ("Up to date")', await waitSynced(A, 60000), JSON.stringify(await syncState(A)));
let t = await openConversation(A, '5eed0015');
ok('RL.1 DM thread with the old number opened first: both DMs decrypt', /dm before renumber/.test(t) && /dm after renumber/.test(t), (t.match(/dm (before|after) renumber/g) || []).join(',') || (t.match(/Waiting for[^\n]*/) || [''])[0]);
t = await openConversation(A, 'LongFast');
ok('RL.2 LongFast shows the radio text', /hello from radio one/.test(t));
const cards = await nodeCards(A);
ok('RL.3 renumbered old numbers stay hidden after their NodeInfos are handled again', !/!5eed001[125]/.test(cards), cards.split('\n').filter(l => /5eed/.test(l)).join(' // '));
ok('RL.4 the number with another key is still there', cards.includes('!5eed0014'));
t = await openConversation(A, '5eed0015');
ok('RL.5 the DM thread still decrypts', /dm before renumber/.test(t) && /dm after renumber/.test(t));

// ---- A page closed in the middle of a large stream ----
// Many radios announce themselves while the browser is closed: one big hole on the next connect. The page's socket is
// wrapped so that, after 90 WebSocket messages from the relay (each may carry several packets), everything is held back: the stream stops mid-way (the relay waits
// for acknowledgments that never come, as it would from a dying link) and the tab is closed there. The next load must
// resume from what was handled and end with every node.
const N = 200, LIMIT = 90, GAP = 'Gap04-';
const name = i => GAP + String(i).padStart(3, '0');
const gapCards = async p => (await nodeCards(p)).split('\n').filter(l => l.includes(GAP)).length;
const GATE = `(() => {
  const Real = window.WebSocket;
  const g = window.__gate = { limit: ${LIMIT}, passed: 0, held: 0 };
  const hasMesh = b => new TextDecoder('latin1').decode(b).includes('msh/'); // it may hold several packets, the stream's start marker first
  window.WebSocket = class extends Real {
    constructor(url, protocols) {
      super(url, protocols);
      if (!String(url).includes(':5000/msh')) return;
      // Registered before the app's own listeners, so stopping here hides the packet from the app.
      this.addEventListener('message', e => {
        const b = new Uint8Array(e.data);
        if ((b[0] >> 4) !== 3) return;
        if (g.held === 0 && hasMesh(b)) { if (g.passed < g.limit) { g.passed++; return; } }
        else if (g.held === 0) return;
        g.held++; e.stopImmediatePropagation();
      });
    }
  };
})();`;

await A.close();
await closeAll();
await radios(Array.from({ length: N }, (_, i) => ['nodeinfo', 'canon', `G04N${i}`, name(i)]));

A = await open(A_URL, { init: GATE });
const stalled = await A.waitFor(`window.__gate.held > 0`, 30000);
await sleep(3000); // the router handles what it was given
const gate = await A.ev(`window.__gate`);
const loading = await syncState(A);
const mid = await gapCards(A);
ok('RL.6 a large stream is cut off part of the way', stalled && loading.state === 'loading' && mid > 0 && mid < N, JSON.stringify({ gate, loading: loading.state, nodesShown: mid, of: N }));
await A.close();
await sleep(1500);

A = await open(A_URL); // no gate now
const synced = await waitSynced(A, 120000);
ok('RL.7 the next load resumes the stream and finishes ("Up to date")', synced, JSON.stringify(await syncState(A)));
const shown = await gapCards(A);
ok('RL.8 the node list holds all ' + N + ' nodes announced while the page was closed or cut off, none lost', shown === N, `${shown} of ${N} (${mid} before the page was closed)`);
await sleep(3000); // the saved state is written on a timer and when the page hides
const saved = await A.ev(`(()=>{ const j = JSON.parse(localStorage.getItem('history_sync') || 'null'); return j ? (j.Holes ?? j.holes ?? []).length : null })()`);
const nodesSaved = await A.ev(`(()=>{ const db = JSON.parse(localStorage.getItem('node_db') || 'null'); return (db?.Nodes ?? db?.nodes ?? []).filter(n => String(n.LongName ?? n.longName ?? n.User?.LongName ?? '').startsWith('${GAP}')).length })()`);
ok('RL.9 the saved sync state has no hole left, and the saved node database holds all of them', saved === 0 && nodesSaved === N, `holes ${saved}, saved nodes ${nodesSaved}`);
await A.close();
done();
