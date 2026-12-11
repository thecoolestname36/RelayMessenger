// NT: web notifications (docs/web-notifications-plan.md). The Settings switch and the header bell in every state, the test
// notification, and what notifies while the page is hidden: one notification per conversation (the tag), replaced by the next
// message, nothing for a visible page, history, our own messages, a channel switched off; tapping one opens its thread; opening
// the thread, or the switch, clears them. Also the new Settings order and History on the Connection tab.
//
// Real notifications: the permission the browser holds is set over DevTools (Browser.grantPermissions / setPermission) and
// showNotification and getNotifications() are the browser's own. What the page is told is staged by the init script:
//   window.__np  Notification.requestPermission waits (a pending promise, the "asking" state) until the script answers it
//                (np.pending(answer)); Notification.permission reads np.perm; np.none removes Notification (an unsupported browser);
//                np.noWorker makes navigator.serviceWorker.getRegistration() find nothing (showing fails). It is kept in sessionStorage
//                so a reload of the tab keeps it.
//   window.__net the page's visibility (as in 30-history-recovery: visibilityState and hidden are stubbed, show(v) dispatches
//                visibilitychange) and a WebSocket wrapper that can go offline and pace the relay's messages (a slow stream).
// A tap is a NotificationEvent('notificationclick') dispatched in the service worker's own DevTools target. A dispatched event is
// not trusted, so inside it waitUntil, focus() and openWindow() throw (the worker handles that); the script asserts on the page's
// reaction and on the notification being gone.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { open, sleep, ok, done, closeAll, identity, radio, radioTry, openConversation, waitSynced, A_URL, CDP, RUN } from './lib.mjs';

const TAG = crypto.randomBytes(3).toString('hex').slice(0, 5);
const origin = new URL(A_URL).origin;
const KEYFILE = path.join(RUN, 'admin.key');
const channel = name => ({ name: `${name}${TAG}`, key: crypto.randomBytes(32).toString('base64') });
const CH = channel('Nt'), OFF = channel('No');
const on = c => ['--channel', `${c.name}:${c.key}`];
const xor = b => b.reduce((a, x) => a ^ x, 0);
const convId = c => `ch:${xor(Buffer.from(c.name, 'utf8')) ^ xor(Buffer.from(c.key, 'base64'))}:${c.name}`;
const CHID = `c:${CH.name}`, OFFID = `c:${OFF.name}`; // the app's conversation ids (MessageTombstones.ConversationId)
const run = Date.now().toString(36);
const SENDER = /(Notify Radio|NTR)/;

// Wording of the plan (docs/web-notifications-plan.md, "Permission and the switch").
const NOTE = {
  never: "Get a notification for new messages when the app isn't in front. Your browser will ask for permission.",
  asking: "Waiting for your browser's permission…",
  allowed: "On: you'll be notified of new messages when the app isn't in front.",
  closed: 'The question was closed without an answer. Turn this on to try again.',
  refused: "Your browser blocks notifications for this site and won't ask again. Allow them as described here, then turn this on again.",
  nowDenied: 'Your browser now blocks notifications for this site. Allow them as described here, then turn this off and on again.',
  nowDefault: 'Your browser no longer allows notifications for this site. Turn this off and on again to allow them.',
  failed: "Couldn't show a notification:",
};
const DESKTOP_STEPS = 'Computer: click the icon at the left end of the address bar, allow Notifications or reset the permission, then reload the page.';
const UNSUPPORTED = "This browser can't show notifications. Try a current Chrome, Safari, Firefox or Edge.";
const TEST_BODY = "Notifications are on. You'll get them while the app is running.";

const me = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: fs.readFileSync(KEYFILE, 'utf8').trim() }));
const quiet = { PositionPrecision: 13, BroadcastPosition: false, PositionRequests: false };
const chans = JSON.stringify([{ Name: 'LongFast', Psk: 'AQ==', ...quiet }, { Name: CH.name, Psk: CH.key, ...quiet }, { Name: OFF.name, Psk: OFF.key, ...quiet, Notify: false }]);
const init = `try { if (localStorage.getItem('staged37') !== '${TAG}') { localStorage.setItem('staged37', '${TAG}'); localStorage.setItem('mesh_identity', ${me}); localStorage.setItem('mesh_channels', ${JSON.stringify(chans)}); localStorage.setItem('mesh_participating', '1'); localStorage.removeItem('notify_prefs'); localStorage.removeItem('history_sync'); localStorage.removeItem('mesh_held_dms'); sessionStorage.removeItem('__np'); } } catch {}
(() => {
  // What the browser tells the page about notifications.
  const np = window.__np = Object.assign({ perm: 'default', none: false, noWorker: false, asked: 0, pending: null }, (() => { try { return JSON.parse(sessionStorage.getItem('__np')) ?? {}; } catch { return {}; } })());
  np.save = () => { try { sessionStorage.setItem('__np', JSON.stringify({ perm: np.perm, none: np.none, noWorker: np.noWorker })); } catch {} };
  if (np.none) delete window.Notification;
  else {
    Object.defineProperty(Notification, 'permission', { get: () => np.perm, configurable: true });
    Notification.requestPermission = function (cb) {
      np.asked++;
      return new Promise(res => { np.pending = answer => { np.pending = null; if (answer !== 'default') np.perm = answer; np.save(); if (typeof cb === 'function') cb(answer); res(answer); }; });
    };
  }
  const sw = navigator.serviceWorker;
  if (sw) { const real = sw.getRegistration.bind(sw); sw.getRegistration = (...a) => np.noWorker ? Promise.resolve(undefined) : real(...a); }
  // The page's visibility, and a WebSocket that can be cut off and slowed down.
  const Real = window.WebSocket;
  const net = window.__net = { refuse: false, pace: 0, sockets: [], queue: [], visible: true, replay: 0 };
  Object.defineProperty(document, 'visibilityState', { get: () => net.visible ? 'visible' : 'hidden' });
  Object.defineProperty(document, 'hidden', { get: () => !net.visible });
  net.show = v => { net.visible = v; document.dispatchEvent(new Event('visibilitychange')); };
  net.offline = () => { net.refuse = true; net.sockets.forEach(s => { if (s.readyState <= 1) s.close(); }); };
  let last = 0; // pace = the milliseconds between two paced messages
  setInterval(() => { if (net.pace && Date.now() - last < net.pace) return; last = Date.now(); const n = net.pace ? 1 : net.queue.length; for (const [s, data] of net.queue.splice(0, n)) { const e = new MessageEvent('message', { data }); e.paced = true; s.dispatchEvent(e); } }, 25);
  window.WebSocket = class extends Real {
    constructor(url, protocols) {
      const relay = String(url).includes(':5000/msh');
      super(relay && net.refuse ? 'ws://127.0.0.1:1/msh' : url, protocols);
      if (!relay) return;
      net.sockets.push(this);
      this.addEventListener('message', e => { if (e.paced) return; try { if (new TextDecoder('latin1').decode(e.data).includes('relay-replay')) net.replay++; } catch {} if (net.pace || net.queue.length) { e.stopImmediatePropagation(); net.queue.push([this, e.data]); } });
    }
  };
})();`;

// ---- helpers (all in this script: lib.mjs is shared) ----
const np = (p, o) => p.ev(`(Object.assign(window.__np, ${JSON.stringify(o)}), window.__np.save(), true)`);
const net = (p, js) => p.ev(`(window.__net.${js}, true)`);
const setVisible = (p, v) => net(p, `show(${v})`);
const reload = async p => { await p.send('Page.reload'); await p.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(4000); };
/** The notifications the browser holds for this app: tag, title, body, data, renotify, icon (the test notification is left out unless asked). */
const notes = async (p, { all = false } = {}) => {
  const list = await p.ev(`Promise.race([navigator.serviceWorker.ready.then(r => r.getNotifications()).then(a => a.map(n => ({ tag: n.tag, title: n.title, body: n.body, data: n.data, renotify: n.renotify, icon: n.icon, badge: n.badge }))), new Promise(r => setTimeout(() => r(null), 5000))])`);
  return (list ?? []).filter(n => all || n.tag !== 'relay-test');
};
/** Waits until the predicate holds for the notifications of the tab; returns them (also when it timed out). */
const waitNotes = async (p, pred, ms = 15000) => { const end = Date.now() + ms; let ns = await notes(p); while (!pred(ns) && Date.now() < end) { await sleep(300); ns = await notes(p); } return ns; };
const clearNotes = p => p.ev(`navigator.serviceWorker.ready.then(r => r.getNotifications()).then(a => { a.forEach(n => n.close()); return a.length; })`);
const tagged = (ns, tag) => ns.filter(n => n.tag === tag);
const say = (seed, text, ...flags) => radio('text', 'canon', seed, text, ...flags);
/** Evaluates in the service worker's own DevTools target (found by its url in /json/list). */
async function inWorker(expr) {
  for (let i = 0; i < 20; i++) {
    const list = await (await fetch(`${CDP}/json/list`)).json();
    const t = list.find(x => x.type === 'service_worker' && x.url.startsWith(origin) && x.url.endsWith('/service-worker.js'));
    if (t) {
      const ws = new WebSocket(t.webSocketDebuggerUrl);
      await new Promise(r => ws.onopen = r);
      let id = 0; const pending = {};
      ws.onmessage = e => { const m = JSON.parse(e.data); if (m.id && pending[m.id]) pending[m.id](m.result ?? m.error); };
      const send = (method, params = {}) => new Promise(r => { pending[++id] = r; ws.send(JSON.stringify({ id, method, params })); });
      await send('Runtime.enable');
      const r = await send('Runtime.evaluate', { expression: expr, returnByValue: true, awaitPromise: true });
      ws.close();
      return r?.result?.value ?? r?.exceptionDetails?.exception?.description ?? JSON.stringify(r);
    }
    await sleep(500);
  }
  return 'no service worker target';
}
/** A tap on the notification with this tag: a dispatched notificationclick; the page's reaction comes through the worker's message. */
async function tap(tagName) {
  const r = await inWorker(`(async () => { const n = (await self.registration.getNotifications({ tag: ${JSON.stringify(tagName)} }))[0]; if (!n) return 'no notification'; self.dispatchEvent(new NotificationEvent('notificationclick', { notification: n })); return 'dispatched'; })()`);
  await sleep(500); // the handler's work goes on after the dispatch returns
  return r;
}
const text = p => p.ev(`document.body.innerText`);
const bell = '.app-bar .app-notify';
/** The Settings switch, its note, the bell and the accordion's summary. Opens them with the bell (it opens the Notifications group). */
async function look(p) {
  await p.ev(`document.querySelector('${bell}')?.click(); true`);
  await p.waitFor(`!!document.querySelector('[data-testid=notify-switch]')`, 8000);
  await sleep(500);
  await snap(p, 'settings-' + (await p.ev(`document.querySelector('[data-testid=settings-notifications] .pref-summary')?.textContent.trim().replace(/[^a-z]+/gi, '-')`)));
  return p.ev(`(() => {
    const q = t => document.querySelector('[data-testid=' + t + ']'), sw = q('notify-switch'), b = document.querySelector('${bell}'), i = b?.querySelector('i');
    const flat = e => e ? e.textContent.trim().replace(/\\s+/g, ' ') : null;
    const top = e => e ? Math.round(e.getBoundingClientRect().top) : null;
    return {
      on: sw?.checked ?? null, disabled: sw?.disabled ?? null, tint: (sw?.parentElement.className.match(/pref-switch-(red|yellow)/) || [])[1] ?? '',
      note: flat(q('notify-switch-note')), noteHeight: Math.round(q('notify-switch-note')?.getBoundingClientRect().height ?? -1),
      steps: flat(q('notify-steps')), unavailable: flat(q('notify-unavailable')), footer: flat(q('notify-footer')), footerTop: top(q('notify-footer')),
      summary: flat(q('settings-notifications')?.querySelector('.pref-summary')),
      colour: (b?.className.match(/\\b(ok|wait|off|idle)\\b/) || [])[1], icon: (i?.className.match(/bi-bell(-fill|-slash)?/) || [])[0], title: b?.title, label: b?.getAttribute('aria-label'),
    };
  })()`);
}
const J = JSON.stringify;
// Optional screenshots for a visual check (not a test): SHOTS_W=412 (or 1280) writes run/shots-<width>/NN-name.png.
const SHOTS_W = Number(process.env.SHOTS_W || 0);
let shotN = 0;
async function snap(p, name) {
  if (!SHOTS_W) return;
  const dir = path.join(RUN, `shots-${SHOTS_W}`); fs.mkdirSync(dir, { recursive: true });
  fs.writeFileSync(path.join(dir, `${String(++shotN).padStart(2, '0')}-${name}.png`), Buffer.from((await p.send('Page.captureScreenshot', { format: 'png' })).data, 'base64'));
}
const flip = p => p.ev(`document.querySelector('[data-testid=notify-switch]').click(); true`);
const asking = p => p.waitFor(`typeof window.__np.pending === 'function'`, 8000);
/** Answers the browser's question: 'granted' also gives the browser the real permission (showNotification checks it). */
async function answer(p, a) {
  if (a === 'granted') await p.send('Browser.grantPermissions', { origin, permissions: ['notifications'] });
  await p.ev(`window.__np.pending('${a}'); true`);
  await sleep(1200);
}
/** Taps the switch and answers the question. */
async function turnOn(p, a) { await look(p); await flip(p); await asking(p); await answer(p, a); }
const wantSwitch = (s, on, tint) => s.on === on && s.tint === tint;

await closeAll();
const lease = radioTry('weblease', '--keyfile', KEYFILE, convId(CH)); // the relay stores CH from here on: history for the history check
const A = await open(A_URL, { seed: false, init });
if (SHOTS_W) await A.send('Emulation.setDeviceMetricsOverride', { width: SHOTS_W, height: 892, deviceScaleFactor: 1, mobile: SHOTS_W < 600 });
await A.send('Browser.resetPermissions');
const admin = await identity(A);
radio('nodeinfo', 'canon', 'NT-a', 'Notify Radio', '--short', 'NTR', ...on(CH));
radio('nodeinfo', 'canon', 'NT-dm', 'Dm Sender', '--short', 'DMS');
await sleep(1500);

// ---- NT.1 the states of the switch and the bell ----
let s = await look(A);
ok('NT.1a never tried: the switch is off and grey, the note says the browser will ask, the bell is grey and crossed out, nothing asked on load',
  wantSwitch(s, false, '') && s.note === NOTE.never && s.steps === null && s.unavailable === null && s.colour === 'idle' && s.icon === 'bi-bell-slash' && /Off/.test(s.summary)
  && /Open notification settings\./.test(s.title) && s.label === s.title && await A.ev(`window.__np.asked`) === 0, J(s));

await flip(A); await asking(A); await sleep(500);
s = await look(A);
ok('NT.1b asking: the switch is on and yellow, the note waits for the browser, the bell is yellow and hollow', wantSwitch(s, true, 'yellow') && s.note === NOTE.asking && s.colour === 'wait' && s.icon === 'bi-bell' && /Waiting for permission/.test(s.summary), J(s));

await answer(A, 'default'); // the question is closed without an answer
s = await look(A);
ok('NT.1d question closed: the switch is off and red, the note says to try again, the bell is red and crossed out', wantSwitch(s, false, 'red') && s.note === NOTE.closed && s.steps === null && s.colour === 'off' && s.icon === 'bi-bell-slash', J(s));

await flip(A); await asking(A); await answer(A, 'denied');
s = await look(A);
ok('NT.1e refused: off and red, the note says the browser blocks the site, the steps for this computer sit under it, the bell is red and crossed out',
  wantSwitch(s, false, 'red') && s.note === NOTE.refused && s.steps === DESKTOP_STEPS && s.colour === 'off' && s.icon === 'bi-bell-slash' && /Blocked by the browser/.test(s.summary), J(s));

// ---- NT.2 a retry from blocked does not move the text ----
const before = s;
await flip(A); await asking(A); await sleep(500);
const during = await look(A);
ok('NT.2 retrying from blocked: the steps stay, the footer does not move and the line under the title keeps its height',
  during.on === true && during.steps === DESKTOP_STEPS && during.footerTop === before.footerTop && during.noteHeight === before.noteHeight && during.footer === before.footer, J({ before, during }));

await answer(A, 'granted');
s = await look(A);
ok('NT.1c allowed: the switch is on and green, the note says on, the bell is green and filled, the footer says it works while the app is open',
  wantSwitch(s, true, '') && s.note === NOTE.allowed && s.steps === null && s.colour === 'ok' && s.icon === 'bi-bell-fill' && /On · when the app isn't in front/.test(s.summary)
  && /Works while the app is open or just in the background/.test(s.footer ?? ''), J(s));
const prefs = await A.ev(`JSON.parse(localStorage.getItem('notify_prefs') ?? 'null')`);
ok('NT.1c2 allowed and tested: saved as notify_prefs {Enabled: true, ShowText: true}', prefs?.Enabled === true && prefs?.ShowText === true, J(prefs));

// ---- NT.3 the test notification ----
const test = tagged(await notes(A, { all: true }), 'relay-test');
ok('NT.3 turning the switch on showed one test notification (even with the page in front)', test.length === 1 && test[0].title === 'Relay Messenger' && test[0].body === TEST_BODY, J(test));

// ---- NT.1f/g the permission taken away later ----
await np(A, { perm: 'denied' });
await A.send('Browser.setPermission', { origin, permission: { name: 'notifications' }, setting: 'denied' });
await A.ev(`document.dispatchEvent(new Event('visibilitychange')); true`); await sleep(1200);
s = await look(A);
ok('NT.1f was on, now blocked: still on, red, the note says to turn it off and on again, the steps show, the bell is red and filled',
  wantSwitch(s, true, 'red') && s.note === NOTE.nowDenied && s.steps === DESKTOP_STEPS && s.colour === 'off' && s.icon === 'bi-bell-fill' && /Blocked by the browser/.test(s.summary), J(s));
await np(A, { perm: 'default' });
await A.send('Browser.setPermission', { origin, permission: { name: 'notifications' }, setting: 'prompt' });
await A.ev(`document.dispatchEvent(new Event('visibilitychange')); true`); await sleep(1200);
s = await look(A);
ok('NT.1g was on, now not allowed (the browser would ask again): on, red, the note says to turn it off and on again, no steps, the bell is red and filled',
  wantSwitch(s, true, 'red') && s.note === NOTE.nowDefault && s.steps === null && s.colour === 'off' && s.icon === 'bi-bell-fill' && /Needs permission again/.test(s.summary), J(s));

// ---- NT.1h showing fails ----
await flip(A); await sleep(800); // off
await np(A, { noWorker: true });
await flip(A); await asking(A); await answer(A, 'granted');
await A.waitFor(`/Couldn't show a notification:/.test(document.querySelector('[data-testid=notify-switch-note]')?.textContent ?? '')`, 20000);
s = await look(A);
ok('NT.1h showing failed (no service worker): off and red, the note says it could not show one and why, the bell is red and crossed out',
  wantSwitch(s, false, 'red') && !!s.note?.startsWith(NOTE.failed) && s.note.length > NOTE.failed.length + 1 && s.colour === 'off' && s.icon === 'bi-bell-slash'
  && (await A.ev(`JSON.parse(localStorage.getItem('notify_prefs') ?? '{}')`)).Enabled !== true, J(s));
await np(A, { noWorker: false });

// ---- NT.4 unavailable ----
await np(A, { none: true }); await reload(A);
s = await look(A);
ok('NT.4 a browser without notifications: the switch is disabled and says why, the bell is grey and crossed out', s.disabled === true && s.on === false && s.unavailable === UNSUPPORTED && s.colour === 'idle' && s.icon === 'bi-bell-slash' && /Not available here/.test(s.summary), J(s));
await np(A, { none: false }); await reload(A);

// ---- NT.5 on again; a load never asks ----
await turnOn(A, 'granted');
s = await look(A);
const savedOn = s.on === true && s.colour === 'ok';
await reload(A);
s = await look(A);
ok('NT.5 reloaded with notifications on: still on and green, and the browser was not asked', savedOn && wantSwitch(s, true, '') && s.colour === 'ok' && s.icon === 'bi-bell-fill' && await A.ev(`window.__np.asked`) === 0, J(s));
ok('NT.5b the bell opens the Notifications group in Settings', await A.ev(`document.querySelector('.app-tab.active .app-tab-label')?.textContent.trim()`) === 'Settings'
  && await A.ev(`document.querySelector('[data-testid=settings-notifications]')?.closest('details')?.open === true`));
ok('NT.5c the sidebar bell exists with its own label (shown from 600 px wide)', await A.ev(`(() => { const b = document.querySelector('[data-testid=side-notify]'); return !!b && /Open notification settings\\./.test(b.title) && b.className.includes('ok'); })()`));

// ---- Messages while the page is hidden ----
await waitSynced(A, 60000);
await clearNotes(A);
await A.tab('Conversations');
await setVisible(A, false);

const first = `first ${run}`, second = `second ${run}`;
say('NT-a', first, ...on(CH));
let ns = await waitNotes(A, n => tagged(n, CHID).length > 0);
let n1 = tagged(ns, CHID)[0];
ok('NT.6 a live channel text while the page is hidden: one notification with the conversation as its tag, the channel as its title, "Sender: text" as its body, the app icon, no badge',
  ns.length === 1 && n1?.title === CH.name && new RegExp(`^${SENDER.source}: ${first}$`).test(n1?.body ?? '') && n1?.data?.conversation === CHID && n1?.icon?.endsWith('icon-192.png') && n1?.renotify === true && !n1?.badge, J(ns));
say('NT-a', second, ...on(CH));
ns = await waitNotes(A, n => tagged(n, CHID)[0]?.body?.endsWith(second));
ok('NT.7 the next message replaces it: still one notification, with the new text', ns.length === 1 && tagged(ns, CHID)[0]?.body?.endsWith(second), J(ns));

// A notification the user did not open stays when the page comes back, unless the thread is on screen (NT.14); here it is on the list.
await clearNotes(A);
await setVisible(A, true);
say('NT-a', `visible ${run}`, ...on(CH)); await sleep(4000);
ok('NT.8 nothing is shown while the page is in front', (await notes(A)).length === 0, J(await notes(A)));

// History is never notified: the relay streams what was missed while offline, slowly, and the page is hidden while it arrives.
await net(A, 'offline()');
await A.waitFor(`['Connected','Loading history'].indexOf(document.querySelector('.conn-glyph')?.title) < 0`, 15000);
for (let i = 1; i <= 20; i++) say('NT-a', `hist ${i} ${run}`, ...on(CH));
await net(A, 'refuse = false'); await net(A, 'pace = 300'); await setVisible(A, true);
const queued = await A.waitFor(`window.__net.replay >= 2 && window.__net.queue.length > 2`, 60000); // the stream is running and slow
await setVisible(A, false);
await A.waitFor(`window.__net.queue.length === 0`, 40000); await sleep(1500);
await net(A, 'pace = 0');
ns = await notes(A);
await setVisible(A, true); await sleep(1500);
const arrived = await A.waitFor(`document.body.innerText.includes('hist 20 ${run}')`, 15000);
ok('NT.9 history that arrives while the page is hidden notifies nothing (and did arrive)', lease.code === 0 && queued && arrived && ns.length === 0, J({ lease, queued, arrived, ns }));
await clearNotes(A);

// Our own messages.
await openConversation(A, CH.name);
await setVisible(A, false);
const mine = `mine ${run}`;
await A.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${J(mine)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`); await sleep(300);
await A.ev(`document.querySelector('.conv-send').click(); true`);
await A.waitFor(`document.body.innerText.includes(${J(mine)})`, 10000); await sleep(4000);
ns = await notes(A);
ok('NT.10 a message of our own (and its copy coming back from the relay) notifies nothing', ns.length === 0, J(ns));
await setVisible(A, true);

// Show message text off.
await look(A);
await A.ev(`document.querySelector('[data-testid=notify-show-text]').click(); true`); await sleep(600);
const textPref = await A.ev(`JSON.parse(localStorage.getItem('notify_prefs') ?? 'null')`);
await A.tab('Conversations'); await setVisible(A, false);
const secret = `secret ${run}`;
say('NT-a', secret, ...on(CH));
ns = await waitNotes(A, n => tagged(n, CHID).length > 0);
n1 = tagged(ns, CHID)[0];
ok('NT.11 "Show message text" off (saved at once): the body only says who wrote, never the text', textPref?.ShowText === false && new RegExp(`^New message from ${SENDER.source}$`).test(n1?.body ?? ''), J({ textPref, ns }));
await setVisible(A, true); await look(A);
await A.ev(`document.querySelector('[data-testid=notify-show-text]').click(); true`); await sleep(600);
await clearNotes(A);

// A channel switched off: nothing; a channel left on notifies at the same time.
await A.tab('Conversations'); await setVisible(A, false);
say('NT-a', `off ${run}`, ...on(OFF)); await sleep(1500);
say('NT-a', `on ${run}`, ...on(CH));
ns = await waitNotes(A, n => tagged(n, CHID).length > 0);
ok('NT.12 a channel with "Notify me about this channel" off shows nothing, the one beside it does', tagged(ns, OFFID).length === 0 && tagged(ns, CHID).length === 1, J(ns));
await clearNotes(A);

// A direct message: the sender's name, only the text, and a tag of its own.
await setVisible(A, true);
radio('dm', 'canon', 'NT-dm', admin.node.slice(1), admin.pub, `dm ${run}`);
await sleep(2500); await clearNotes(A);
await setVisible(A, false);
radio('dm', 'canon', 'NT-dm', admin.node.slice(1), admin.pub, `dm hidden ${run}`);
ns = await waitNotes(A, n => n.some(x => x.tag.startsWith('d:')));
const dm = ns.find(x => x.tag.startsWith('d:'));
ok('NT.13 a direct message while hidden: a notification of its own conversation, the sender as title, the text as body', ns.length === 1 && dm?.title === 'Dm Sender' && dm?.body === `dm hidden ${run}` && dm?.data?.conversation === dm?.tag, J(ns));
await clearNotes(A);

// ---- Opening ----
// Back in front with the thread on screen: it closes. Hidden with the thread open it stays (the read marker moves anyway).
await setVisible(A, true);
await openConversation(A, CH.name);
await setVisible(A, false);
say('NT-a', `thread ${run}`, ...on(CH));
ns = await waitNotes(A, n => tagged(n, CHID).length > 0);
const stayed = tagged(ns, CHID).length === 1;
await setVisible(A, true);
ns = await waitNotes(A, n => tagged(n, CHID).length === 0, 8000);
ok('NT.14 a notification stays while the page is hidden, even with its thread open, and closes when the page comes back to that thread', stayed && tagged(ns, CHID).length === 0, J(ns));

// Back in front on another tab: it stays; opening the thread clears it.
await A.tab('Nodes');
await setVisible(A, false);
say('NT-a', `other tab ${run}`, ...on(CH));
await waitNotes(A, n => tagged(n, CHID).length > 0);
await setVisible(A, true); await sleep(2000);
const kept = tagged(await notes(A), CHID).length === 1;
await A.tab('Conversations'); await sleep(1500);
ns = await waitNotes(A, n => tagged(n, CHID).length === 0, 8000);
ok('NT.15 back in front on another tab the notification stays; opening its thread clears it', kept && tagged(ns, CHID).length === 0, J({ kept, ns }));

// A tap opens the thread.
await A.ev(`document.querySelector('.conv-thread .conv-back')?.click(); true`);
await A.tab('Nodes');
await setVisible(A, false);
say('NT-a', `tap ${run}`, ...on(CH));
await waitNotes(A, n => tagged(n, CHID).length > 0);
const tapped = await tap(CHID);
await A.waitFor(`!!document.querySelector('.conv-thread .conv-composer')`, 8000);
const view = await A.ev(`({ tab: document.querySelector('.app-tab.active .app-tab-label')?.textContent.trim(), thread: !!document.querySelector('.conv-thread .conv-composer'), title: document.querySelector('.conv-thread')?.innerText.slice(0, 200) })`);
ns = await notes(A);
ok('NT.16 tapping a notification (a dispatched notificationclick in the service worker) opens that conversation and closes the notification',
  tapped === 'dispatched' && view.tab === 'Conversations' && view.thread && (view.title ?? '').includes(CH.name) && tagged(ns, CHID).length === 0, J({ tapped, view, ns }));
await setVisible(A, true);

// Switching off closes them all.
await A.tab('Nodes');
await setVisible(A, false);
say('NT-a', `last ${run}`, ...on(CH));
await waitNotes(A, n => tagged(n, CHID).length > 0);
await setVisible(A, true);
await look(A); await flip(A); await sleep(1500);
ns = await notes(A, { all: true });
s = await look(A);
ok('NT.17 turning the switch off closes every notification, saves Enabled false and greys the bell', ns.length === 0 && !s.on && s.colour === 'idle' && (await A.ev(`JSON.parse(localStorage.getItem('notify_prefs') ?? '{}')`)).Enabled === false, J({ ns, s }));

// ---- The channel editor and where things moved ----
await openConversation(A, OFF.name);
await A.ev(`document.querySelector('[data-testid=channel-settings-button]')?.click(); true`);
await A.waitFor(`!!document.querySelector('[data-testid=channel-notify]')`, 10000); await sleep(500);
await A.ev(`document.querySelector('[data-testid=channel-notify]')?.scrollIntoView({ block: 'center' }); true`); await sleep(300);
await snap(A, 'channel-editor-notify-hint');
const hint = await A.ev(`(() => { const q = t => document.querySelector('[data-testid=' + t + ']'); return { checked: q('channel-notify')?.checked, hint: q('channel-notify-hint')?.textContent.trim().replace(/\\s+/g, ' ') ?? null }; })()`);
ok('NT.18 the channel editor: the switch for a channel left off is off, and with the device switch off an amber hint says so, with a link to Settings',
  hint.checked === false && hint.hint?.includes('Notifications are off on this device.') && hint.hint.includes('Turn them on in Settings'), J(hint));
await A.ev(`(() => { const h = document.querySelector('[data-testid=channel-notify-hint]'); (h.querySelector('a, button') ?? h).click(); return true; })()`);
await A.waitFor(`!!document.querySelector('[data-testid=notify-switch]')`, 8000);
ok('NT.18b the hint\'s link opens the Notifications group in Settings', await A.ev(`document.querySelector('.app-tab.active .app-tab-label')?.textContent.trim()`) === 'Settings' && await A.ev(`document.querySelector('[data-testid=settings-notifications]')?.closest('details')?.open === true`));
await A.tab('Conversations'); await A.ev(`document.querySelector('.conv-thread .conv-back')?.click(); true`);
await openConversation(A, CH.name);
await A.ev(`document.querySelector('[data-testid=channel-settings-button]')?.click(); true`);
await A.waitFor(`!!document.querySelector('[data-testid=channel-notify]')`, 10000); await sleep(500);
const chOn = await A.ev(`document.querySelector('[data-testid=channel-notify]')?.checked`);
ok('NT.18c a channel that was never switched off has its notify switch on (old saved data loads as on)', chOn === true);
await A.ev(`document.querySelector('.pref-page-head .pref-back')?.click(); true`); await sleep(500);

await A.tab('Settings'); await A.ev(`document.querySelector('.app-tab.active')?.click(); true`); await sleep(800);
await snap(A, 'settings-page');
const order = await A.ev(`[...document.querySelectorAll('.app-content .pref-view > .pref-section-title, .app-content .pref-view > .pref-acc > .pref-acc-head .pref-title')].map(e => e.textContent.trim())`);
ok('NT.19 Settings: Node (User, Security, Channels), Device (Position, Notifications, Node database); no History accordion',
  J(order) === J(['Node', 'User', 'Security', 'Channels', 'Device', 'Position', 'Notifications', 'Node database']), J(order));

await A.tab('Connection'); await sleep(800);
await A.ev(`document.querySelector('[data-testid=history-section]')?.scrollIntoView({ block: 'start' }); true`); await sleep(300);
await snap(A, 'connection-tab-history');
const conn = await A.ev(`(() => {
  const heading = t => [...document.querySelectorAll('.pref-section-title')].find(h => h.textContent.trim() === t);
  const radio = heading('Set up a radio'), history = document.querySelector('[data-testid=history-section]'), admin = heading('Admin');
  const after = (a, b) => !!a && !!b && !!(a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING);
  return { titles: [...document.querySelectorAll('.pref-section-title')].map(h => h.textContent.trim()), historyText: history?.textContent.trim(), radioThenHistory: after(radio, history), historyThenAdmin: after(history, admin) };
})()`);
ok('NT.20 Connection: History sits between "Set up a radio" and Admin, titled History', conn.historyText === 'History' && conn.radioThenHistory && conn.historyThenAdmin, J(conn));

done();
