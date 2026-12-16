// RR: the relay and Relay Services go away and come back as new processes while the app is open, as every deployment does. Services keeps
// the keeps and leases on disk (run/state) but the stored packets in memory, so the kept channels come back and their history is gone; the
// relay keeps nothing. The app must reconnect by itself, keep what it has, never hang on "Loading history", send what waited, and sync
// again with the new Services; a browser that was not open before the restart loads what was stored after it.
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { open, sleep, ok, done, closeAll, access, radio, openConversation, waitSynced, syncState, A_URL, B_URL, PROJECT, RUN } from './lib.mjs';

// The relay and Services together, as the scripts do it: stopped Services first, started after the relay.
const relay = how => execFileSync(path.join(PROJECT, 'scripts', 'start-relay.sh'), [how, '--with-services'], { stdio: ['ignore', 'ignore', 'inherit'] });
const TAG = Date.now().toString(36);
const ADMIN_KEY = fs.readFileSync(path.join(RUN, 'admin.key'), 'utf8').trim();
const me = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: ADMIN_KEY }));
const init = `try { if (localStorage.getItem('staged29') !== '${TAG}') { localStorage.setItem('staged29', '${TAG}'); localStorage.setItem('mesh_identity', ${me}); localStorage.setItem('mesh_participating', '1'); localStorage.removeItem('history_sync'); } } catch {}`;
const opts = { init };
const title = p => p.ev(`document.querySelector('.conn-glyph')?.title ?? ''`);
const UP = `['Connected','Loading history'].includes(document.querySelector('.conn-glyph')?.title)`;
const times = async (p, t) => p.ev(`[...document.querySelectorAll('.conv-text')].filter(e => e.textContent === ${JSON.stringify(t)}).length`);
const has = (p, t, ms = 20000) => p.waitFor(`[...document.querySelectorAll('.conv-text')].some(e => e.textContent === ${JSON.stringify(t)})`, ms);
async function send(p, t) {
  await p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(t)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
  await p.waitFor(`document.querySelector('.conv-send')?.disabled === false`, 5000);
  await p.ev(`document.querySelector('.conv-send').click(); true`);
}
const statusIcon = (p, t) => p.ev(`[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(t)})?.querySelector('.conv-status')?.className ?? ''`);

await closeAll();
let A = await open(A_URL, opts);
await waitSynced(A, 60000);
await openConversation(A, 'LongFast');
const before = `rr before ${TAG}`, waiting = `rr written while down ${TAG}`, after = `rr after ${TAG}`, away = `rr while closed ${TAG}`;
radio('text', 'canon', 'RR29', before);
ok('RR.0 setup: the app is connected and a text arrived', await has(A, before) && await A.ev(UP), await title(A));

relay('--stop');
ok('RR.1 the relay and Services stop: the app says it is not connected, and the thread stays', await A.waitFor(`!(${UP})`, 30000) && (await times(A, before)) === 1, await title(A));
await send(A, waiting);
await sleep(1500);
ok('RR.2 a message written meanwhile waits', /queued/.test(await statusIcon(A, waiting)), await statusIcon(A, waiting));

relay('--start'); // returns at once: the app must find the relay when it is there
const t0 = Date.now();
const up = await A.waitFor(UP, 75000); // its retries back off to 30 s
ok('RR.3 both are back as new processes: the app reconnects by itself', up, `after ${((Date.now() - t0) / 1000).toFixed(1)} s`);
ok('RR.4 the history sync finishes ("Up to date") against the restarted Services', await waitSynced(A, 60000), JSON.stringify(await syncState(A)));
ok('RR.5 the identity check passed again (Admin)', (await access(A)) === 'Admin', await access(A));
await openConversation(A, 'LongFast');
ok('RR.6 the waiting message went out', await A.waitFor(`[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(waiting)})?.querySelector('.conv-status')?.classList.contains('bi-cloud-check-fill')`, 20000), await statusIcon(A, waiting));
radio('text', 'canon', 'RR29', after);
ok('RR.7 live messages arrive again', await has(A, after));
ok('RR.8 nothing was lost or doubled in the thread', (await times(A, before)) === 1 && (await times(A, waiting)) === 1 && (await times(A, after)) === 1, JSON.stringify([await times(A, before), await times(A, waiting), await times(A, after)]));

await sleep(3000); // saved
await A.close(); await sleep(1000);
radio('text', 'canon', 'RR29', away);
A = await open(A_URL, opts);
const synced = await waitSynced(A, 60000);
await openConversation(A, 'LongFast');
ok('RR.9 the restarted Services still keep the channel: a text sent while the app was closed arrives on the next load, next to the saved ones',
  synced && await has(A, away) && (await times(A, before)) === 1 && (await times(A, after)) === 1, JSON.stringify(await syncState(A)));
await A.close();

// ---- A browser that never saw the old traffic: what Services stored after the restart reaches it, what the old process held does not ----
// Services keep leases and keeps on disk (run/state) but the packets in memory (as the relay's old history was): the channel is still kept,
// so everything sent after the restart is stored; what was stored before it is gone (an accepted loss).
const B = await open(B_URL, opts);
const syncedB = await waitSynced(B, 60000);
await openConversation(B, 'LongFast');
ok('RR.10 a browser that was not open before the restart loads what was sent after it from the restarted Services (the keep survived on disk) and nothing from before (the packets were in memory)',
  syncedB && await has(B, waiting) && await has(B, after) && await has(B, away) && (await times(B, before)) === 0, JSON.stringify([syncedB, await times(B, before), await times(B, waiting), await times(B, after), await times(B, away)]));
await B.close();
done();
