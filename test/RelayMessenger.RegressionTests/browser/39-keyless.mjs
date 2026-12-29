// KL: a channel with no encryption (docs/conversation-modes-plan.md §6, §7). On the air it works with radios as a radio does
// (browser/keyless-radio.mjs plays the radio; the tool's own radio has no keyless channel):
//   - encryption on at the gateway (the default): the packet's `encrypted` field holds the plain Data bytes, the channel hash is xor(name);
//   - encryption off at the gateway: the packet is `decoded`, its channel field is the gateway's slot index, the envelope's channel_id names it;
//   - the app's own send is the `encrypted` form with plain bytes, which every radio takes (a radio with encryption on ignores `decoded`).
// Its history and notifications are approved like any channel's, with a warning that anyone who knows the name can read it. A second user
// who only knows the name joins it, is alerted once they turn notifications on, and loads what was stored from their joining on: nothing
// from before, and never a `decoded` upload.
// A is localhost (the admin), B is 127.0.0.1 (a new anonymous identity). Both have a stubbed Web Push.
import crypto from 'node:crypto';
import fs from 'node:fs';
import { open, sleep, ok, done, closeAll, identity, access, openConversation, openHistory, closeHistory, historyState, pillCloud, askHistory, setSending, broadcastChannel, pushInit, pushesFor, resetOrigin, waitSynced, ADMIN_KEYFILE, A_URL, B_URL } from './lib.mjs';
import { sendKeyless, listen, nameHash } from './keyless-radio.mjs';

const TAG = crypto.randomBytes(4).toString('hex');
const KL = `Kl${TAG.slice(0, 5)}`;
const WARNING = 'Anyone who knows the name can read this channel\'s history: it has no encryption.';
const KEPT = 'Kept on the server for its members.';
const quiet = { BroadcastPosition: false, PositionRequests: false };
const channels = [broadcastChannel('LongFast', 'AQ==', 0, quiet), broadcastChannel(KL, 'AA==', 1, quiet)];
const adminIdentity = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: fs.readFileSync(ADMIN_KEYFILE, 'utf8').trim() }));
const AEP = `k${TAG}`, BEP = `l${TAG}`;
const initA = pushInit(AEP, { permission: 'granted' }) + `try { if (localStorage.getItem('staged39') !== '${TAG}') { localStorage.setItem('staged39', '${TAG}'); localStorage.setItem('mesh_identity', ${adminIdentity}); localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(channels))}); localStorage.setItem('mesh_participating', '1'); localStorage.removeItem('history_sync'); localStorage.removeItem('notify_asked'); localStorage.removeItem('__sub'); } } catch {}`;
const initB = pushInit(BEP, { permission: 'granted' });

const thread = p => p.ev(`[...document.querySelectorAll('.conv-messages .conv-text')].map(e => e.textContent)`);
const hasText = (p, t, ms = 15000) => p.waitFor(`[...document.querySelectorAll('.conv-text')].some(e => e.textContent === ${JSON.stringify(t)})`, ms);
const bell = p => p.ev(`(document.querySelector('.conv-thread [data-testid=conv-bell]')?.className.match(/conv-bell bell-(\\w+)/) ?? [])[1] ?? null`);
const notifyState = p => p.ev(`document.querySelector('[data-testid=notify-icon]')?.getAttribute('data-state') ?? null`);
const set = (p, sel, v) => p.ev(`(() => { const i = document.querySelector(${JSON.stringify(sel)}); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(i, ${JSON.stringify(v)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
async function send(p, t) {
  await p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(t)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
  await p.waitFor(`document.querySelector('.conv-send')?.disabled === false`, 5000);
  await p.ev(`document.querySelector('.conv-send').click(); true`);
}
const FROM = 0x4b4c0001;

await closeAll();
// B's origin starts empty: an earlier script's channels and messages would be taken for history.
const clean = await open(B_URL, { app: false, seed: false }); await clean.send('Storage.clearDataForOrigin', { origin: new URL(B_URL).origin, storageTypes: 'all' }); await clean.close();
const A = await open(A_URL, { seed: false, init: initA });
const me = await identity(A);
ok('KL.0 setup: A is Admin and holds the channel with no key (PSK AA==) on Broadcast', (await access(A)) === 'Admin' && await waitSynced(A, 60000), me.node);
await openConversation(A, KL);

// ---- Live chat with radios, under both MQTT settings of the gateway ----
const enc = `kl encrypted ${TAG}`, dec = `kl decoded ${TAG}`;
await sendKeyless({ channel: KL, from: FROM, text: enc, form: 'encrypted' });
ok('KL.4 encryption on at the gateway: the `encrypted` form (plain bytes, channel hash) is read, as a radio reads it', await hasText(A, enc), (await thread(A)).join(' | '));
await sendKeyless({ channel: KL, from: FROM + 1, text: dec, form: 'decoded' });
ok('KL.5 encryption off at the gateway: the `decoded` form (slot index, channel_id = the name) is read in the same channel', await hasText(A, dec), (await thread(A)).join(' | '));
// Plaintext never lands in an encrypted channel: the same decoded form, named after a channel that has a key.
const wrong = `kl wrong ${TAG}`;
await sendKeyless({ channel: 'LongFast', from: FROM + 2, text: wrong, form: 'decoded' });
await sleep(2500);
const inKl = (await thread(A)).includes(wrong);
await openConversation(A, 'LongFast');
ok('KL.6 a `decoded` text named after an encrypted channel (LongFast) is shown in no thread: not LongFast, not the keyless one', !inKl && !(await thread(A)).includes(wrong), String(inKl));
await openConversation(A, KL);

// The app's own send reaches a radio: the `encrypted` form with the plain bytes, on the topic of the channel name.
const radio = await listen();
const mine = `kl from the app ${TAG}`;
await send(A, mine);
const arrived = await hasText(A, mine);
await sleep(2500);
const heard = radio.heard().filter(m => m.text === mine);
radio.close();
ok('KL.7 the app\'s own message reaches a radio as the `encrypted` form holding the plain Data (text), channel hash = xor(name), on msh/US/2/e/<name>/<node>',
  arrived && heard.length === 1 && heard[0].form === 'encrypted' && heard[0].channel === nameHash(KL) && heard[0].channelId === KL && heard[0].portnum === 1 && heard[0].topic.startsWith(`msh/US/2/e/${KL}/!`), JSON.stringify(heard));

// ---- History and notifications: approved like any channel's, with the warning ----
await A.ev(`document.querySelector('[data-testid=channel-settings-button]').click()`);
await A.waitFor(`!!document.querySelector('[data-testid=history-controls]') && !!document.querySelector('[data-testid=notify-section]')`, 15000); await sleep(1200);
const h = await historyState(A);
const about = await A.ev(`document.body.innerText`);
ok('KL.1 the settings page says that anyone can read the channel (the key row) and, before anybody asks, that anyone who knows the name can read its history; history is not stored and can be approved',
  /No encryption: anyone can read this channel/.test(about) && h.warning === WARNING && h.status === 'Not stored on the server.' && h.ask === 'Approve', JSON.stringify(h));
const action = await A.ev(`document.querySelector('[data-testid=notify-action]')?.textContent.trim() ?? null`);
await A.ev(`document.querySelector('[data-testid=notify-action]')?.click(); true`);
ok('KL.2 notifications are approved from the same page: the row turns on', action === 'Approve' && await A.waitFor(`document.querySelector('[data-testid=notify-icon]')?.getAttribute('data-state') === 'on'`, 20000), JSON.stringify([action, await notifyState(A)]));
await closeHistory(A);
const approved = await askHistory(A);
const stored = await A.waitFor(`document.querySelector('.conv-thread [data-testid=channel-settings-button] .channel-history-cloud')?.classList.contains('stored') === true`, 20000);
ok('KL.3 history is approved as well: the header\'s cloud is the stored one and the bell is on', approved === 'approved' && stored && (await bell(A)) === 'on', JSON.stringify([approved, await pillCloud(A), await bell(A)]));

// ---- A second user who only knows the name ----
const before = `kl before B ${TAG}`;
await send(A, before); await hasText(A, before);
await sleep(2500);
let B = await open(B_URL, { seed: false, init: initB });
await B.tab('Conversations');
await B.ev(`document.querySelector('[data-testid=conv-add-channel]').click()`);
await B.waitFor(`!!document.querySelector('[data-testid=channel-name]')`, 5000);
await set(B, '[data-testid=channel-name]', KL);
await B.ev(`document.querySelector('[data-testid=channel-key-none]').click(); true`);
await sleep(300);
const openWarning = await B.ev(`document.querySelector('[data-testid=channel-key-open]')?.textContent.trim() ?? null`);
await B.ev(`document.querySelector('[data-testid=channel-save]').click(); true`);
await B.waitFor(`!!document.querySelector('[data-testid=share-dialog]')`, 10000);
await B.clickExact('[data-testid=share-dialog] button', 'Close');
await sleep(500);
ok('KL.8 making the channel with a name and "No key" warns that anybody who knows the name can join and read it, and opens its thread',
  openWarning === 'Anybody who knows the name can join with a web app and read this channel.' && await B.waitFor(`!!document.querySelector('.conv-thread .conv-composer')`, 10000), String(openWarning));
await openHistory(B);
const theirs = await B.waitFor(`document.querySelector('[data-testid=history-status]')?.textContent.trim() === ${JSON.stringify(KEPT)}`, 30000);
ok('KL.9 B, who asked nobody, sees the history approved and notifications to turn on', theirs && await notifyState(B) === 'muted', JSON.stringify([(await historyState(B)).status, await notifyState(B)]));
await B.ev(`document.querySelector('[data-testid=notify-switch]')?.click(); true`);
const on = await B.waitFor(`document.querySelector('[data-testid=notify-icon]')?.getAttribute('data-state') === 'on'`, 20000);
await B.waitFor(`window.__push.subscribes >= 1`, 20000);
await sleep(2500);
await closeHistory(B);
const pushedBefore = pushesFor(BEP);
const afterJoin = `kl after B ${TAG}`;
await openConversation(A, KL);
await send(A, afterJoin);
const end = Date.now() + 20000; let pushed = pushesFor(BEP);
while (pushed < pushedBefore + 1 && Date.now() < end) { await sleep(500); pushed = pushesFor(BEP); }
const got = await hasText(B, afterJoin);
await sendKeyless({ channel: KL, from: FROM + 3, text: `kl radio after ${TAG}`, form: 'encrypted' });
await sleep(5000);
ok('KL.10 B turned notifications on: A\'s text alerts them once and a radio\'s text alerts nobody', on && got && pushed === pushedBefore + 1 && pushesFor(BEP) === pushedBefore + 1, `B ${pushedBefore}→${pushed}→${pushesFor(BEP)}`);
const early = (await thread(B)).includes(before);
ok('KL.11 B\'s thread holds nothing from before B joined', !early && (await thread(B)).includes(afterJoin), (await thread(B)).join(' | '));

// B has now heard the channel on the air, so its app names both sides of it from the next load on; then B goes away.
await B.send('Page.reload');
await B.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(4000);
await waitSynced(B, 60000);
await B.close();
await sleep(1500);
const onAir = `kl away broadcast ${TAG}`, fromRadio = `kl away radio ${TAG}`, decodedText = `kl away decoded ${TAG}`, direct = `kl away direct ${TAG}`;
await openConversation(A, KL);
await send(A, onAir); await hasText(A, onAir);
await sendKeyless({ channel: KL, from: FROM + 4, text: fromRadio, form: 'encrypted' });
await sendKeyless({ channel: KL, from: FROM + 5, text: decodedText, form: 'decoded' });
await sleep(1500);
const switched = await setSending(A, KL, 'direct');
await openConversation(A, KL);
await send(A, direct); await hasText(A, direct);
await sleep(3000);
B = await open(B_URL, { seed: false, init: initB });
await waitSynced(B, 60000);
await openConversation(B, KL);
const all = await hasText(B, onAir, 30000) && await hasText(B, fromRadio) && await hasText(B, direct);
const texts = await thread(B);
ok('KL.12 back again, B loads what was sent on Broadcast and Direct and what a radio wrote while away; the `decoded` upload is not stored and nothing from before B joined comes',
  switched && all && !texts.includes(decodedText) && !texts.includes(before), JSON.stringify([switched, texts]));

await resetOrigin(A); await resetOrigin(B, { all: true });
await A.close(); await B.close();
done();
