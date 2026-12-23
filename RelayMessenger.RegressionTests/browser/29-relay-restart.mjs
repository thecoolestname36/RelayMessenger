// RR: the relay and Relay Services go away and come back as new processes while the app is open, as every deployment does. Services keeps
// the approvals on disk (run/state) and no message: stored history is in the store, which goes on running. The relay keeps nothing. The app
// must reconnect by itself, keep what it has, never hang on "Loading history", send what waited, and sync again with the new Services; a
// browser that had joined the channel before loads what was stored while it was closed, before and after the restart, and nothing from
// before it joined. LongFast's history is approved by the admin here; A has the admin's key, B an identity of its own.
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { open, sleep, ok, done, closeAll, access, radio, openConversation, waitSynced, syncState, askApproval, channelSpec, broadcastChannel, A_URL, B_URL, PROJECT, RUN } from './lib.mjs';

// The relay and Services together, as the scripts do it: stopped Services first, started after the relay.
const relay = how => execFileSync(path.join(PROJECT, 'scripts', 'start-relay.sh'), [how, '--with-services'], { stdio: ['ignore', 'ignore', 'inherit'] });
const TAG = Date.now().toString(36);
const ADMIN_KEY = fs.readFileSync(path.join(RUN, 'admin.key'), 'utf8').trim();
const me = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: ADMIN_KEY }));
const init = `try { if (localStorage.getItem('staged29') !== '${TAG}') { localStorage.setItem('staged29', '${TAG}'); localStorage.setItem('mesh_identity', ${me}); localStorage.setItem('mesh_participating', '1'); localStorage.removeItem('history_sync'); } } catch {}`;
const opts = { init };
// B: emptied once, then LongFast on Broadcast; the app makes its identity, which a reopened tab keeps.
const initB = `try { if (localStorage.getItem('staged29') !== '${TAG}') { localStorage.clear(); localStorage.setItem('staged29', '${TAG}'); localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify([broadcastChannel('LongFast', 'AQ==', 0)]))}); } } catch {}`;
const optsB = { seed: false, init: initB };
/** Waits until the tab knows that LongFast's history is kept and is up to date: Services have then seen its member certificate. */
async function joined(p) {
  await p.tab('Conversations');
  const known = await p.waitFor(`!![...document.querySelectorAll('.conv-card')].find(c => c.querySelector('.conv-title')?.textContent.trim() === 'LongFast')?.querySelector('[data-testid=conv-mark-history]')`, 20000);
  const synced = await waitSynced(p, 60000);
  await sleep(3000);
  return known && synced;
}
const title = p => p.ev(`document.querySelector('.conn-glyph')?.title ?? ''`);
const UP = `['Connected','Loading history'].includes(document.querySelector('.conn-glyph')?.title)`;
const times = async (p, t) => p.ev(`[...document.querySelectorAll('.conv-text')].filter(e => e.textContent === ${JSON.stringify(t)}).length`);
const has = (p, t, ms = 20000) => p.waitFor(`[...document.querySelectorAll('.conv-text')].some(e => e.textContent === ${JSON.stringify(t)})`, ms);
async function send(p, t) {
  await p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(t)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
  await p.waitFor(`document.querySelector('.conv-send')?.disabled === false`, 5000);
  await p.ev(`document.querySelector('.conv-send').click(); true`);
}
const statusOf = t => `[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(t)})?.querySelector('[data-testid=conv-status]')?.dataset.status`;

await closeAll();
const approved = askApproval('history', channelSpec('LongFast', 'AQ=='));
let A = await open(A_URL, opts);
const joinedA = await joined(A);
await openConversation(A, 'LongFast');
// Sent before B joins: B never gets it.
const early = `rr before B joined ${TAG}`;
radio('text', 'canon', 'RR29', early);
const gotEarly = await has(A, early);
await sleep(2000);
let B = await open(B_URL, optsB);
const joinedB = await joined(B);
await B.close();
const before = `rr before ${TAG}`, waiting = `rr written while down ${TAG}`, after = `rr after ${TAG}`, away = `rr while closed ${TAG}`;
radio('text', 'canon', 'RR29', before);
ok('RR.0 setup: LongFast\'s history is approved, both browsers have joined, A is connected and a text arrived',
  approved.code === 0 && joinedA && joinedB && gotEarly && await has(A, before) && await A.ev(UP), `${approved.out}; ${joinedA} ${joinedB} ${gotEarly}; ${await title(A)}`);

relay('--stop');
ok('RR.1 the relay and Services stop: the app says it is not connected, and the thread stays', await A.waitFor(`!(${UP})`, 30000) && (await times(A, before)) === 1, await title(A));
await send(A, waiting);
await sleep(1500);
ok('RR.2 a message written meanwhile waits', await A.ev(statusOf(waiting)) === 'Sending', await A.ev(statusOf(waiting)));

relay('--start'); // returns at once: the app must find the relay when it is there
const t0 = Date.now();
const up = await A.waitFor(UP, 75000); // its retries back off to 30 s
ok('RR.3 both are back as new processes: the app reconnects by itself', up, `after ${((Date.now() - t0) / 1000).toFixed(1)} s`);
ok('RR.4 the history sync finishes ("Up to date") against the restarted Services', await waitSynced(A, 60000), JSON.stringify(await syncState(A)));
ok('RR.5 the identity check passed again (Admin)', (await access(A)) === 'Admin', await access(A));
await openConversation(A, 'LongFast');
ok('RR.6 the waiting message went out', await A.waitFor(`${statusOf(waiting)} === 'Delivered'`, 20000), await A.ev(statusOf(waiting)));
radio('text', 'canon', 'RR29', after);
ok('RR.7 live messages arrive again', await has(A, after));
ok('RR.8 nothing was lost or doubled in the thread', (await times(A, before)) === 1 && (await times(A, waiting)) === 1 && (await times(A, after)) === 1, JSON.stringify([await times(A, before), await times(A, waiting), await times(A, after)]));

await sleep(3000); // saved
await A.close(); await sleep(1000);
radio('text', 'canon', 'RR29', away);
A = await open(A_URL, opts);
const synced = await waitSynced(A, 60000);
await openConversation(A, 'LongFast');
ok('RR.9 the channel is still approved after the restart: a text sent while the app was closed arrives on the next load, next to the saved ones',
  synced && await has(A, away) && (await times(A, before)) === 1 && (await times(A, after)) === 1, JSON.stringify(await syncState(A)));
await A.close();

// ---- B joined before the restart and was closed all through it ----
B = await open(B_URL, optsB);
const syncedB = await waitSynced(B, 60000);
await openConversation(B, 'LongFast');
ok('RR.10 a browser that had joined before and was closed loads what was stored while it was away, before and after the restart (the store outlives Services), and nothing from before it joined',
  syncedB && await has(B, before) && await has(B, waiting) && await has(B, after) && await has(B, away) && (await times(B, early)) === 0,
  JSON.stringify([syncedB, await times(B, early), await times(B, before), await times(B, waiting), await times(B, after), await times(B, away)]));
await B.close();
done();
