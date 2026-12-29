// RC: coming back to the app reconnects at once, whatever left it disconnected; the Connection icon and row say while the
// missed time is loading; and a wake streams only the time that was missed, newest first (docs/history-sync-plan.md). The channel
// is LongFast on Broadcast; the admin approves its history first, so the server holds what is sent while the app is away.
// A phone's screen lock cannot be had headless, so the page's WebSocket to the relay is wrapped instead (window.__net):
// a link can go silent (nothing in or out, never closing), be refused, or never finish opening, and the
// history pages of Relay Services can be held back, so the loading stays running. "Coming back" is the
// visibilitychange / online events the app listens for, or a DevTools freeze.
import { open, ok, done, closeAll, sleep, radio, openConversation, nodeCards, waitSynced, syncState, askApproval, channelSpec, A_URL } from './lib.mjs';

const NET = `(() => {
  const Real = window.WebSocket;
  const net = window.__net = { sockets: [], made: 0, opened: 0, refuse: false, hangNext: 0, holdPages: false, held: [] };
  const realFetch = window.fetch;
  // A held history page waits for release(): the loading stays cut off mid-way, the way a slow or dying link would.
  window.fetch = async (input, init) => {
    const url = String(typeof input === 'string' || input instanceof URL ? input : input.url);
    if (net.holdPages && url.includes('/history/page')) await new Promise(r => net.held.push(r));
    return realFetch(input, init);
  };
  window.WebSocket = class extends Real {
    constructor(url, protocols) {
      const relay = String(url).includes(':5000/msh');
      super(relay && net.refuse ? 'ws://127.0.0.1:1/msh' : url, protocols);
      if (!relay) return;
      net.made++;
      this.silent = false;
      if (net.hangNext > 0) { net.hangNext--; this.silent = true; }
      net.sockets.push(this);
      // Registered before the app's own listeners, so stopping here hides the event from the app.
      const swallow = e => { if (this.silent) e.stopImmediatePropagation(); };
      this.addEventListener('open', e => { swallow(e); if (!this.silent) net.opened++; });
      this.addEventListener('close', swallow);
      this.addEventListener('error', swallow);
      this.addEventListener('message', swallow);
    }
    send(data) { if (!this.silent) super.send(data); }
    close(...args) { if (!this.silent) super.close(...args); }
  };
  net.silence = () => net.sockets.forEach(s => { if (s.readyState <= 1) s.silent = true; });
  net.drop = () => net.sockets.forEach(s => { if (s.readyState <= 1 && !s.silent) s.close(); });
  net.release = () => { net.holdPages = false; for (const r of net.held.splice(0)) r(); };
})();`;

const state = p => p.ev(`document.querySelector('.conn-glyph')?.title ?? ''`);
const UP = `['Connected','Loading history'].includes(document.querySelector('.conn-glyph')?.title)`;
const counts = p => p.ev(`({ made: window.__net.made, opened: window.__net.opened })`);
const comeBack = (p, what = 'visibility') => p.ev(what === 'online'
  ? `(window.dispatchEvent(new Event('online')), true)`
  : `(document.dispatchEvent(new Event('visibilitychange')), true)`);
/**
 * Leaves the app, lets its page sleep for a while, and comes back, as on a phone. The window is minimised and restored for it: Chromium leaves a
 * thawed page hidden (Page.bringToFront too), and the app takes only a visible one as "back". Returns whether it is.
 */
async function sleepPage(p, ms) {
  const { windowId } = await p.send('Browser.getWindowForTarget');
  await p.send('Browser.setWindowBounds', { windowId, bounds: { windowState: 'minimized' } });
  await p.send('Page.setWebLifecycleState', { state: 'frozen' });
  await sleep(ms);
  await p.send('Page.setWebLifecycleState', { state: 'active' });
  await p.send('Browser.setWindowBounds', { windowId, bounds: { windowState: 'normal' } });
  return p.waitFor(`document.visibilityState === 'visible'`, 3000);
}
/** Waits until a socket opened after `before` and the app says it is connected; returns the seconds it took, or null. */
const reconnected = async (p, before, ms) => {
  const start = Date.now();
  const yes = await p.waitFor(`window.__net.opened > ${before} && ${UP}`, ms);
  return yes ? ((Date.now() - start) / 1000).toFixed(1) : null;
};
const logs = [];
const approved = askApproval('history', channelSpec('LongFast', 'AQ=='));
/** Waits until the tab knows that LongFast's history is kept and is up to date: Services have then seen its member certificate. */
async function joined(p) {
  await p.tab('Conversations');
  const known = await p.waitFor(`!![...document.querySelectorAll('.conv-card')].find(c => c.querySelector('.conv-title')?.textContent.trim() === 'LongFast')?.querySelector('[data-testid=conv-mark-history]')`, 20000);
  const synced = await waitSynced(p, 30000);
  await sleep(3000);
  return known && synced;
}
/** A fresh app tab with the wrapped socket. Each case gets its own, so one stuck client cannot spoil the next. */
async function fresh(extra = '') {
  await closeAll();
  const p = await open(A_URL, { init: NET + extra });
  await p.send('Runtime.enable');
  logs.length = 0;
  p.on('Runtime.consoleAPICalled', e => logs.push(e.args.map(a => a.value ?? a.description ?? '').join(' ').split('\n')[0].slice(0, 160)));
  return p;
}
const detail = async (p, extra) => `${extra}; state ${await state(p)}; ${JSON.stringify(await counts(p))}; log: ${logs.slice(-3).join(' / ')}`;

// 1. A link that only looks connected (the phone slept; the socket died without telling anyone).
let p = await fresh();
ok('RC.0 the app is connected', await p.waitFor(UP, 30000), await state(p));
await sleep(31000); // longer than the app trusts a link it has just heard from (30 s)
let before = (await counts(p)).opened;
await p.ev(`(window.__net.silence(), true)`);
await comeBack(p);
let took = await reconnected(p, before, 12000);
ok('RC.1 a silent link is noticed and replaced within seconds of coming back', took !== null, await detail(p, `took ${took}s`));

// 2. A dropped link whose retries have backed off to 30 s.
p = await fresh();
await p.waitFor(UP, 30000);
await p.ev(`(window.__net.refuse = true, window.__net.drop(), true)`);
await sleep(33000); // attempts after 2, 6, 14 and 30 s; the next is not due before 60 s
ok('RC.2a while the relay cannot be reached the app says so', (await state(p)) !== 'Connected', await state(p));
before = (await counts(p)).opened;
await p.ev(`(window.__net.refuse = false, true)`);
await comeBack(p);
took = await reconnected(p, before, 8000);
ok('RC.2 coming back reconnects at once instead of waiting out the backoff', took !== null, await detail(p, `took ${took}s`));

// 3. A connect attempt that never finishes, left alone.
p = await fresh();
await p.waitFor(UP, 30000);
before = (await counts(p)).opened;
await p.ev(`(window.__net.hangNext = 1, window.__net.drop(), true)`);
took = await reconnected(p, before, 40000);
ok('RC.3 a connect attempt that hangs is given up and a later one succeeds', took !== null, await detail(p, `took ${took}s`));

// 4. The same, but the app comes back while the attempt is hanging.
p = await fresh();
await p.waitFor(UP, 30000);
before = (await counts(p)).opened;
await p.ev(`(window.__net.hangNext = 1, window.__net.drop(), true)`);
await p.waitFor(`window.__net.hangNext === 0`, 15000);
await sleep(6000);
await comeBack(p);
took = await reconnected(p, before, 8000);
ok('RC.4 coming back abandons an old hanging attempt and connects', took !== null, await detail(p, `took ${took}s`));

// 4b. The same, but the app comes back just after the attempt began: it may hang all the same, and must not use up its 20 s.
p = await fresh();
await p.waitFor(UP, 30000);
before = (await counts(p)).opened;
await p.ev(`(window.__net.hangNext = 1, window.__net.drop(), true)`);
await p.waitFor(`window.__net.hangNext === 0`, 15000);
await comeBack(p);
took = await reconnected(p, before, 10000);
ok('RC.4b an attempt that hangs as the app comes back is given up within seconds', took !== null, await detail(p, `took ${took}s`));

// 5. A frozen page (an idle app in the background), longer than the relay keeps a silent session.
p = await fresh();
await p.waitFor(UP, 30000);
let front = await sleepPage(p, 40000);
await comeBack(p);
ok('RC.5 a page frozen for 40 s is connected again within seconds of thawing', front && await p.waitFor(UP, 15000), await detail(p, `visible ${front}`));

// 5b. The same with a socket that died and does not say so: the relay dropped the session long ago, so nobody waits for its answer (5 s).
p = await fresh();
await p.waitFor(UP, 30000);
before = (await counts(p)).opened;
await p.ev(`(window.__net.silence(), true)`);
front = await sleepPage(p, 30000);
await comeBack(p);
took = await reconnected(p, before, 4000);
ok('RC.5b after a sleep of 30 s a dead link is replaced without asking it first', front && took !== null, await detail(p, `visible ${front}, took ${took}s`));

// 6. A fresh load (as after the system discarded the app) that cannot reach the relay at first.
p = await fresh('window.__net.refuse = true;');
await sleep(30000);
before = (await counts(p)).opened;
await p.ev(`(window.__net.refuse = false, true)`);
await comeBack(p, 'online');
took = await reconnected(p, before, 8000);
ok('RC.6 a load that could not connect does as soon as the network is back', took !== null, await detail(p, `took ${took}s`));

// 7. A wake whose stream is still running: the Connection icon spins and its row says "Loading history…"; the Map tab has
// no banner or bar of its own, and nothing on it moves. (Replaces the old map loading bar and "Loading history" banner.)
p = await fresh();
await p.waitFor(UP, 30000);
const joined7 = await joined(p);
await p.ev(`(window.__net.refuse = true, window.__net.drop(), true)`);
await p.waitFor(`!(${UP})`, 15000);
for (const n of [1, 2, 3]) radio('text', 'canon', 'RC21', `rc21 map gap ${n}`);
await p.tab('Map');
await sleep(1000);
const stageTop = () => p.ev(`document.querySelector('.map-stage')?.getBoundingClientRect().top`);
const top0 = await stageTop();
await p.ev(`(window.__net.refuse = false, window.__net.holdPages = true, true)`);
await comeBack(p);
const streaming = await p.waitFor(`${UP} && window.__net.held.length > 0`, 20000);
const syncing = await p.waitFor(`!!document.querySelector('.conn-glyph .conn-sync') && document.querySelector('.conn-glyph')?.title === 'Loading history'`, 6000);
const row = await syncState(p, { stay: true });
await p.tab('Map');
await sleep(500);
const during = await p.ev(`({ bar: !!document.querySelector('[data-testid=map-loading]'), banner: !!document.querySelector('.app-sync'), tab: document.querySelector('.app-tab.active .app-tab-label')?.textContent.trim() })`);
const top1 = await stageTop();
ok('RC.7 while the missed time streams the Connection icon spins ("Loading history") and its row says loading', approved.code === 0 && joined7 && streaming && syncing && row.state === 'loading' && row.syncing, JSON.stringify({ approved: approved.out, joined7, streaming, syncing, row }));
ok('RC.7b the Map tab shows no loading bar or banner of its own, and the map does not move', during.tab === 'Map' && !during.bar && !during.banner && top1 === top0, JSON.stringify({ during, top0, top1 }));
await p.ev(`(window.__net.release(), true)`);
const synced = await waitSynced(p, 30000);
await p.tab('Map');
await sleep(500);
const top2 = await stageTop();
const after = await p.ev(`({ syncing: !!document.querySelector('.conn-glyph .conn-sync'), title: document.querySelector('.conn-glyph')?.title })`);
ok('RC.7c when the stream ends the row says "Up to date", the sync arrows go and the map never moved', synced && !after.syncing && after.title === 'Connected' && top2 === top0, JSON.stringify({ synced, after, top0, top2 }));

// 8. The very first connect of a load hangs: start-up must still finish, so that mesh traffic arrives once connected.
p = await fresh('window.__net.hangNext = 1;');
took = await reconnected(p, 0, 45000);
await sleep(2000);
radio('text', 'canon', 'RC21', 'after a hung start');
await p.tab('Conversations');
ok('RC.8 after a first connect that hung, the app connects and receives messages',
  took !== null && await p.waitFor(`document.body.innerText.includes('after a hung start')`, 15000), await detail(p, `connected after ${took}s`));

// 9. A wake streams only the time that was missed, newest first. Packets the device already has (older than the 60 s
// overlap before the last packet it heard) are not sent again. The Debug packet stream tags every packet the relay streams
// "history" and shows it before the dedupe, so it shows exactly what was delivered.
p = await fresh();
await p.waitFor(UP, 30000);
await joined(p);
radio('text', 'canon', 'RC21', 'rc21 old A');
radio('text', 'canon', 'RC21', 'rc21 old B');
await p.tab('Conversations');
await p.waitFor(`document.body.innerText.includes('rc21 old B')`, 15000);
await sleep(70000); // so the two are older than the overlap by the time the device last hears anything
radio('text', 'canon', 'RC21', 'rc21 beat'); // the last thing heard before the device leaves
await p.waitFor(`document.body.innerText.includes('rc21 beat')`, 15000);
await sleep(1000);
await p.tab('Connection');
await p.ev(`(()=>{ const i = document.querySelector('[data-testid=packet-stream-switch]'); if (i && !i.checked) i.click(); return true })()`);
await p.waitFor(`!!document.querySelector('.settings-packet')`, 5000);
await p.clickText('button', 'Clear');
await p.ev(`(window.__net.refuse = true, window.__net.drop(), true)`);
await p.waitFor(`!(${UP})`, 15000);
ok('RC.9.0 the device is away', !(await p.ev(UP)), await state(p));
for (const n of [1, 2, 3]) radio('text', 'canon', 'RC21', `rc21 gap ${n}`);
radio('nodeinfo', 'canon', 'RC21G', 'Rc21Gap');
await p.ev(`(window.__net.refuse = false, true)`);
await comeBack(p);
ok('RC.9.1 coming back reconnects', await p.waitFor(UP, 15000), await state(p));
const wokeSynced = await waitSynced(p, 60000);
const hist = (await p.ev(`[...document.querySelectorAll('.settings-packet')].filter(li => li.querySelector('.packet-history')).map(li => li.querySelectorAll('.small')[1]?.textContent.trim() ?? '')`)).reverse(); // arrival order
const at = t => hist.findIndex(h => h.includes(t));
ok('RC.9a the missed packets (three texts and a NodeInfo) were streamed to the device', wokeSynced && ['rc21 gap 1', 'rc21 gap 2', 'rc21 gap 3', 'Rc21Gap'].every(t => at(t) >= 0), JSON.stringify({ wokeSynced, hist }));
ok('RC.9b newest first: the last missed text arrives before the earlier ones', at('rc21 gap 3') >= 0 && at('rc21 gap 3') < at('rc21 gap 2') && at('rc21 gap 2') < at('rc21 gap 1'), JSON.stringify(hist));
ok('RC.9c nothing older than the gap (and its overlap) is sent again', at('rc21 old') < 0 && hist.length <= 8, JSON.stringify(hist));
const thread = await openConversation(p, 'LongFast');
const times = t => thread.split(t).length - 1;
ok('RC.9d every text shows exactly once in the thread', ['rc21 old A', 'rc21 old B', 'rc21 beat', 'rc21 gap 1', 'rc21 gap 2', 'rc21 gap 3'].every(t => times(t) === 1),
  ['rc21 old A', 'rc21 old B', 'rc21 beat', 'rc21 gap 1', 'rc21 gap 2', 'rc21 gap 3'].map(t => `${t}: ${times(t)}`).join(', '));
ok('RC.9e the node announced while away is in the Nodes list', (await nodeCards(p)).includes('Rc21Gap'));

await p.close();
done();
