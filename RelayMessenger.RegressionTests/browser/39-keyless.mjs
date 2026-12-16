// KL: a channel with no encryption (docs/relay-services-plan.md section 0). It gets no history and no notifications: both controls are
// shown disabled with the reason, Services refuse to keep it, and nothing for it is stored or pushed. Live chat is what is left, and it must
// work with radios as a radio does (browser/keyless-radio.mjs plays the radio; the tool's own radio has no keyless channel):
//   - encryption on at the gateway (the default): the packet's `encrypted` field holds the plain Data bytes, the channel hash is xor(name);
//   - encryption off at the gateway: the packet is `decoded`, its channel field is the gateway's slot index, the envelope's channel_id names it;
//   - the app's own send is the `encrypted` form with plain bytes, which every radio takes (a radio with encryption on ignores `decoded`).
// The old client sent `decoded` (a default radio ignores it) and dropped the `encrypted` form of a keyless channel, so KL.4 and KL.7 failed;
// the old relay had no Services, so no disabled History or Notifications rows or reason at all.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { open, sleep, ok, done, closeAll, identity, access, radioTry, openConversation, historyState, closeHistory, pillCloud, pushInit, resetOrigin, channelConversation, waitSynced, A_URL, RUN } from './lib.mjs';
import { sendKeyless, listen, nameHash } from './keyless-radio.mjs';

const TAG = crypto.randomBytes(4).toString('hex');
const KL = `Kl${TAG.slice(0, 5)}`;
const REASON = 'This channel has no encryption, so the server does not keep its history or send its notifications.';
const quiet = { PositionPrecision: 13, BroadcastPosition: false, PositionRequests: false };
const KEYFILE = path.join(RUN, 'admin.key');
const adminIdentity = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: fs.readFileSync(KEYFILE, 'utf8').trim() }));
const channels = JSON.stringify([{ Name: 'LongFast', Psk: 'AQ==', ...quiet }, { Name: KL, Psk: 'AA==', ...quiet }]);
const init = pushInit(`k${TAG}`, { permission: 'granted' }) + `try { if (localStorage.getItem('staged39') !== '${TAG}') { localStorage.setItem('staged39', '${TAG}'); localStorage.setItem('mesh_identity', ${adminIdentity}); localStorage.setItem('mesh_channels', ${JSON.stringify(channels)}); localStorage.setItem('mesh_participating', '1'); localStorage.removeItem('history_sync'); } } catch {}`;

const thread = p => p.ev(`[...document.querySelectorAll('.conv-messages .conv-text')].map(e => e.textContent)`);
const hasText = (p, t, ms = 15000) => p.waitFor(`[...document.querySelectorAll('.conv-text')].some(e => e.textContent === ${JSON.stringify(t)})`, ms);
const bell = p => p.ev(`(document.querySelector('.conv-thread [data-testid=conv-bell]')?.className.match(/conv-bell bell-(\\w+)/) ?? [])[1] ?? null`);
async function send(p, t) {
  await p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(t)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
  await p.waitFor(`document.querySelector('.conv-send')?.disabled === false`, 5000);
  await p.ev(`document.querySelector('.conv-send').click(); true`);
}
const FROM = 0x4b4c0001;

await closeAll();
const A = await open(A_URL, { seed: false, init });
const me = await identity(A);
ok('KL.0 setup: A is Admin and holds the channel with no key (PSK AA==)', (await access(A)) === 'Admin' && await waitSynced(A, 60000), me.node);
await openConversation(A, KL);

// ---- History and Notifications, disabled with the reason ----
await A.ev(`document.querySelector('[data-testid=channel-settings-button]').click()`);
await A.waitFor(`!!document.querySelector('[data-testid=history-controls]')`, 15000); await sleep(1200);
const h = await historyState(A);
const n = await A.ev(`(() => { const q = s => document.querySelector('[data-testid=' + s + ']'); return { state: q('notify-icon')?.getAttribute('data-state') ?? null, sw: q('notify-switch')?.disabled ?? null, on: q('notify-switch')?.checked ?? null, reason: q('notify-reason')?.textContent.trim() ?? null, action: !!q('notify-action') }; })()`);
ok('KL.1 History is disabled on a channel with no encryption: its reason is the keyless one, the load switch and the keeper cannot act, no status line', h.disabledText === REASON && h.loadDisabled === true && h.keeperDisabled === true && h.status === null, JSON.stringify(h));
ok('KL.2 Notifications are disabled too: the same reason, the switch is off and cannot be turned on, there is no Enable or Ask button', n.state === 'keyless' && n.sw === true && n.on === false && n.reason === REASON && !n.action, JSON.stringify(n));
await closeHistory(A);
const cloud = await pillCloud(A);
ok('KL.3 the thread header\'s bell is the crossed-out keyless one and its cloud is the slashed not-stored one', (await bell(A)) === 'keyless' && /bi-cloud-slash/.test(cloud?.icon) && !cloud.stored, JSON.stringify([await bell(A), cloud]));
const lease = radioTry('weblease', '--keyfile', KEYFILE, channelConversation(KL, ''));
const control = radioTry('weblease', '--keyfile', KEYFILE, channelConversation(`Kc${TAG.slice(0, 5)}`, crypto.randomBytes(32).toString('base64')));
ok('KL.3b Relay Services refuse to keep it, even asked directly (409 keyless), while the same call for a channel with a key is accepted', lease.code === 3 && control.code === 0, `${lease.out} / ${control.out}`);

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

await resetOrigin(A);
await A.close();
done();
