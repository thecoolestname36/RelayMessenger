// SD: Relay Services go away in the middle of a session (docs/relay-services-plan.md, "Isolation": Services down leaves chat, map
// and DMs working). The relay stays up. The app must keep chatting, show the one "Relay Services offline" state wherever Services
// would act (Connection tab, History section, notification row, the thread's bell), let no history or notification control act, and
// recover by itself when Services are back (the sync row says "Up to date", the statuses return). The old relay served history and
// access itself, so it had no such state: nothing here can pass on it.
// A is the admin (staged with run/admin.key). The Services process is stopped and started with scripts/start-services.sh.
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { open, sleep, ok, done, closeAll, identity, access, radio, radioKey, nodeCards, openConversation, openHistory, closeHistory, historyState, stubMapHost, waitSynced, syncState, A_URL, PROJECT, RUN } from './lib.mjs';

const services = how => execFileSync(path.join(PROJECT, 'scripts', 'start-services.sh'), [how], { stdio: ['ignore', 'ignore', 'inherit'] });
const TAG = Date.now().toString(36);
const OFFLINE = 'Relay Services offline';
const ADMIN_KEY = fs.readFileSync(path.join(RUN, 'admin.key'), 'utf8').trim();
const me = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: ADMIN_KEY }));
const init = `try { if (localStorage.getItem('staged37') !== '${TAG}') { localStorage.setItem('staged37', '${TAG}'); localStorage.setItem('mesh_identity', ${me}); localStorage.setItem('mesh_participating', '1'); localStorage.removeItem('history_sync'); } } catch {}`;

const has = (p, t, ms = 20000) => p.waitFor(`[...document.querySelectorAll('.conv-text')].some(e => e.textContent === ${JSON.stringify(t)})`, ms);
async function send(p, t) {
  await p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(t)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
  await p.waitFor(`document.querySelector('.conv-send')?.disabled === false`, 5000);
  await p.ev(`document.querySelector('.conv-send').click(); true`);
}
const sentIcon = (p, t) => p.ev(`[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(t)})?.querySelector('.conv-status')?.className ?? ''`);
/** The Connection tab: the services row, the sync row and the access row, as text (also inside collapsed groups). */
async function connection(p) {
  await p.tab('Connection');
  return p.ev(`({ text: document.body.textContent, sync: !!document.querySelector('[data-testid=sync-row]') })`);
}
/** What the open thread's settings page shows (a channel's editor): history controls and the notification row. */
const settingsPage = p => p.ev(`(() => {
  const q = s => document.querySelector('[data-testid=' + s + ']');
  return { historyOffline: q('history-offline')?.textContent.trim() ?? null, status: q('history-status')?.textContent.trim() ?? null,
    load: q('history-load')?.disabled ?? null, keeper: q('history-keeper')?.disabled ?? null,
    notifyState: q('notify-icon')?.getAttribute('data-state') ?? null, notifyStatus: q('notify-status')?.textContent.trim() ?? null,
    notifySwitch: q('notify-switch')?.disabled ?? null, notifyAction: q('notify-action')?.disabled ?? null };
})()`);
const bell = p => p.ev(`document.querySelector('.conv-thread [data-testid=conv-bell]')?.className ?? null`);

await closeAll();
radio('nodeinfo', 'canon', 'SD37', `Sd ${TAG}`, '--short', 'SD37');
const A = await open(A_URL, { init });
const meNode = (await identity(A)).node;
const stubbed = await stubMapHost(A); void stubbed;
const synced = await waitSynced(A, 60000);
let c = await connection(A);
ok('SD.0 setup: Services are up: Admin, the sync row says "Up to date", no offline row', synced && (await access(A)) === 'Admin' && c.sync && !c.text.includes(OFFLINE), meNode);
await openConversation(A, 'LongFast');
await openHistory(A);
let s = await settingsPage(A);
ok('SD.1 with Services up the channel page shows its history status and a notification row, not the offline text', !!s.status && !s.historyOffline && !!s.notifyState && s.notifyState !== 'offline', JSON.stringify(s));
await closeHistory(A);

// ---- Services stop; the relay stays ----
services('--stop');
let offline = false;
for (let i = 0; i < 60 && !offline; i++) { c = await connection(A); offline = c.text.includes(OFFLINE) && !c.sync; if (!offline) await sleep(1000); }
ok('SD.2 the Connection tab shows "Relay Services offline" in place of the history sync row', offline, c.text.split('\n').filter(l => /Relay Services|History|Up to date/.test(l)).join(' | '));
ok('SD.2a the Relay Services card says "Offline" (red), with Reconnect', await A.ev(`(()=>{ const c = document.querySelector('[data-testid=services-status]'); return c?.getAttribute('data-state') === 'offline' && !!c.querySelector('.conn-bad') && !!c.querySelector('[data-testid=services-reconnect]') })()`));
ok('SD.2c the Relay Services Connection details row shows it collapsed: a red diagram-3 icon and "Offline"', await A.ev(`(()=>{ const d = document.querySelector('details.pref-acc[data-group=ServicesConnection]'), i = d?.querySelector('summary .pref-icon i');
  return /bi-diagram-3/.test(i?.className) && /conn-ic-bad/.test(i?.className) && getComputedStyle(i.parentElement).backgroundColor === 'rgb(61, 26, 26)' && d.querySelector('summary .pref-summary')?.textContent.trim() === 'Offline' })()`),
  await A.ev(`document.querySelector('details.pref-acc[data-group=ServicesConnection] summary')?.innerText ?? ''`));
ok('SD.2b the relay connection itself is up: "Connected"', /Connected/.test(await A.ev(`document.querySelector('.conn-status-text')?.textContent ?? ''`)), await A.ev(`document.querySelector('.conn-status-text')?.textContent ?? ''`));
await openConversation(A, 'LongFast');
await A.ev(`document.querySelector('[data-testid=channel-settings-button]')?.click()`);
await A.waitFor(`!!document.querySelector('[data-testid=history-controls]')`, 10000); await sleep(1000);
s = await settingsPage(A);
ok('SD.3 the channel page says "Relay Services offline" for history and for notifications; the load switch, keeper and notification controls cannot act',
  s.historyOffline === OFFLINE && s.load === true && s.keeper === true && s.notifyState === 'offline' && s.notifyStatus === OFFLINE && s.notifySwitch !== false && s.notifyAction !== false, JSON.stringify(s));
await closeHistory(A);
ok('SD.3b the thread header\'s bell shows the same offline state', /bell-offline/.test((await bell(A)) ?? ''), await bell(A));

// ---- chat, DMs and the map keep working ----
const live = `sd live ${TAG}`, sent = `sd sent ${TAG}`, dm = `sd dm ${TAG}`;
radio('text', 'canon', 'SD37', live);
ok('SD.4 a radio\'s message still arrives live', await has(A, live));
await send(A, sent);
ok('SD.5 the app\'s own message still goes out (delivered to the mesh)', await A.waitFor(`[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(sent)})?.querySelector('.conv-status')?.classList.contains('bi-cloud-check-fill')`, 20000), await sentIcon(A, sent));
const key = radioKey('SD37');
radio('dm', 'canon', 'SD37', meNode.slice(1), (await identity(A)).pub, dm);
const heard = await openConversation(A, 'SD37'), heardAlt = heard.includes(dm) || (await openConversation(A, `Sd ${TAG}`)).includes(dm);
ok('SD.6 a direct message from a radio is decrypted and shown', heard.includes(dm) || heardAlt, key.node);
radio('position', 'canon', 'SD37', '40.0150', '-105.2700', '--precision', '16');
await A.tab('Map');
ok('SD.7 the map shows the radio that reported its position', await A.waitFor(`[...document.querySelectorAll('.map-node-chip')].some(e => e.textContent.includes('SD37'))`, 20000));

// ---- Services come back ----
services('--wait');
let back = false;
for (let i = 0; i < 90 && !back; i++) { c = await connection(A); back = !c.text.includes(OFFLINE) && c.sync; if (!back) await sleep(1000); }
ok('SD.8 Services back: the offline row goes by itself and the sync row returns', back, c.text.split('\n').filter(l => /Relay Services|History|Up to date/.test(l)).join(' | '));
ok('SD.9 the sync says "Up to date" again', await waitSynced(A, 60000), JSON.stringify(await syncState(A)));
await openConversation(A, 'LongFast');
await openHistory(A);
s = await settingsPage(A);
const h = await historyState(A);
ok('SD.10 the channel page shows its history status and the notification row again, the controls act', !s.historyOffline && /Stored|Not stored/.test(h.status) && s.notifyState !== 'offline' && s.keeper === false, JSON.stringify(s));
await closeHistory(A);
ok('SD.10b the bell is no longer offline', !/bell-offline/.test((await bell(A)) ?? ''), await bell(A));
radio('text', 'canon', 'SD37', `sd after ${TAG}`);
ok('SD.11 chat goes on as before', await has(A, `sd after ${TAG}`) && (await access(A)) === 'Admin');
// ---- Reconnect while connected: a fresh connection, then the history sync runs again ----
await A.tab('Connection');
await A.ev(`(() => { const c = document.querySelector('[data-testid=services-status]'); window.__svc = [c.getAttribute('data-state')];
  new MutationObserver(() => window.__svc.push(c.getAttribute('data-state'))).observe(c, { attributes: true, attributeFilter: ['data-state'] });
  c.querySelector('[data-testid=services-reconnect]').click(); return true; })()`);
const reconnected = await A.waitFor(`window.__svc.includes('connecting') && document.querySelector('[data-testid=services-status]')?.getAttribute('data-state') === 'connected'`, 20000);
ok('SD.12 Relay Services Reconnect: "Connecting", then "Connected" again, synced, still Admin', reconnected && await waitSynced(A, 60000) && (await access(A)) === 'Admin', JSON.stringify(await A.ev(`window.__svc`)));
await A.close();
done();
