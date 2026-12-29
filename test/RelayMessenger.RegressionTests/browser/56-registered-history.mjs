// RG: history, "Announce node" and our position on a relay that has Relay Services registered. A channel on Broadcast with history
// approved (docs/conversation-modes-plan.md §7): somebody who joins is served from then on, what was sent Direct and what went on the air,
// and nothing from before. "Announce node" and a live position go on msh/ only where the user sends on Broadcast and it is approved; else
// to the channel's web apps (§4.4, §4.7). A is the admin, B the one who joins, taken off the relay while the later texts are written.
import crypto from 'node:crypto';
import fs from 'node:fs';
import { named, identity, sleep, ok, done, closeAll, say, openCard, setSending, askApproval, channelSpec, channelsInit, broadcastChannel, directChannel,
  channelListen, shareLocation, waitSynced, radio, ADMIN_KEYFILE, REGISTERED, A_URL, B_URL } from './lib.mjs';
import { person, goOffline, goOnline } from './direct.mjs';
import { listen, openDefaultKey } from './keyless-radio.mjs';

const TAG = crypto.randomBytes(2).toString('hex');
const J = JSON.stringify;
const key = () => crypto.randomBytes(32).toString('base64');
const num = node => parseInt(node.slice(1), 16);
const has = (p, t, ms = 20000) => p.waitFor(`[...document.querySelectorAll('.conv-text')].some(e => e.textContent === ${J(t)})`, ms);
const count = (p, t) => p.ev(`[...document.querySelectorAll('.conv-text')].filter(e => e.textContent === ${J(t)}).length`);
const delivered = (p, t) => p.waitFor(`[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${J(t)})?.querySelector('[data-testid=conv-status]')?.dataset.status === 'Delivered'`, 20000);
const way = (p, t) => p.ev(`[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${J(t)})?.querySelector('[data-testid=msg-mode]')?.dataset.mode ?? null`);

// The kept channel; one the admin sends Direct in although it is approved; one on Broadcast that nobody approved, which carries our position.
const kept = `rgk-${TAG}`, keptPsk = key(), quiet = `rgd-${TAG}`, quietPsk = key(), open_ = `rgn-${TAG}`;
const results = [
  askApproval('broadcast', channelSpec('LongFast', 'AQ=='), { number: 0 }),
  askApproval('broadcast', channelSpec(kept, keptPsk), { number: 2 }),
  askApproval('history', channelSpec(kept, keptPsk)),
  askApproval('broadcast', channelSpec(quiet, quietPsk), { number: 7 }),
];

await closeAll();
ok('RG.0 setup: a registered stack, the channels approved in advance', REGISTERED && results.every(r => r.code === 0), J(results));
const channels = [broadcastChannel('LongFast', 'AQ==', 0), broadcastChannel(kept, keptPsk, 2), directChannel(quiet, quietPsk, { Number: 7 }),
  broadcastChannel(open_, 'AQ==', 6, { BroadcastPosition: true })];
// The shared profile: a browser context of its own cannot be given a location.
const identityOf = J(J({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: fs.readFileSync(ADMIN_KEYFILE, 'utf8').trim() }));
const init = `try { if (localStorage.getItem('staged56') !== '${TAG}') { localStorage.clear(); localStorage.setItem('staged56', '${TAG}'); localStorage.setItem('mesh_identity', ${identityOf}); } } catch {}`
  + channelsInit(channels);
const A = await named(A_URL, `Rg Admin ${TAG}`, 'RGA', { seed: false, init, geo: { latitude: 40.015, longitude: -105.27 } });
const aNode = (await identity(A)).node;
await waitSynced(A, 60000);
const seed = `RG${TAG}`, spec = `${kept}:${keptPsk}`;
radio('nodeinfo', 'canon', seed, `Rg Radio ${TAG}`, '--channel', spec);

/** A writes in the kept channel the way it sends there now; true once the relay has it. */
async function write(text) {
  await openCard(A, kept);
  await say(A, text);
  return delivered(A, text);
}
const before = { radio: `rg radio before ${TAG}`, air: `rg air before ${TAG}`, direct: `rg direct before ${TAG}` };
radio('text', 'canon', seed, before.radio, '--channel', spec);
await openCard(A, kept);
// The approval's news is in: what A writes first goes on the air.
await A.waitFor(`document.querySelector('.conv-thread [data-testid=channel-settings-button]')?.dataset.mode === 'broadcast'`, 30000);
const wrote0 = await has(A, before.radio) && await write(before.air);
await setSending(A, kept, 'direct');
const wrote1 = await write(before.direct);

const B = await person(B_URL, `Rg Bea ${TAG}`, 'RGB', { gate: true });
const paged = ['direct', 'broadcast'].map(side => radio('webstream', '--channel', spec, '--side', side, '--starts', '1'));
ok('RG.1 a member who comes now is served nothing from before, on either side', wrote0 && wrote1 && paged.every(p => p === 'paged: 1 starts, 0 packets per start'), J(paged));
// B joins: the channel with its number, sending Direct.
await B.ev(`localStorage.setItem('mesh_channels', ${J(J([broadcastChannel('LongFast', 'AQ==', 0), directChannel(kept, keptPsk, { Number: 2 })]))}); true`);
await B.send('Page.reload');
await B.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000);
await sleep(5000);
const joined = await waitSynced(B, 60000);
await goOffline(B);

const after = { direct: `rg direct after ${TAG}`, radio: `rg radio after ${TAG}`, air: `rg air after ${TAG}` };
const wrote2 = await write(after.direct);
radio('text', 'canon', seed, after.radio, '--channel', spec);
await openCard(A, kept);
const wrote3 = await has(A, after.radio);
await setSending(A, kept, 'broadcast');
const wrote4 = await write(after.air);
await sleep(2000);
await goOnline(B);
await openCard(B, kept);
const got = [await has(B, after.direct, 60000), await has(B, after.radio, 30000), await has(B, after.air, 30000)];
await waitSynced(B, 60000);
await openCard(B, kept);
ok('RG.2 B was away: what was sent meanwhile is served from the history, Direct, a radio\'s and a member\'s Broadcast, each once',
  joined && wrote2 && wrote3 && wrote4 && got.every(Boolean) && (await Promise.all(Object.values(after).map(t => count(B, t)))).every(n => n === 1), J(got));
const ways = await Promise.all([after.direct, after.radio, after.air].map(t => way(B, t)));
ok('RG.3 each marked the way it came', J(ways) === J(['direct', 'broadcast', 'broadcast']), J(ways));
const old = await Promise.all(Object.values(before).map(t => count(B, t)));
ok('RG.4 and nothing from before B joined', old.every(n => n === 0), J(old));
await B.close();

// ---- "Announce node" ----
const air = await listen();
const mine = () => air.heard().filter(h => h.from === num(aNode));
const webOpen = channelListen(open_, 'AQ==', 12), webQuiet = channelListen(quiet, quietPsk, 12);
await Promise.all([webOpen.ready, webQuiet.ready]);
await A.tab('Settings');
await A.ev(`document.querySelector('.app-bar-node')?.click(); true`);
await A.waitFor(`!!document.querySelector('[data-testid=user-announce]')`, 10000);
await A.ev(`document.querySelector('[data-testid=user-announce]').click(); true`);
await A.waitFor(`(() => { const l = [...document.querySelectorAll('[data-testid=user-announced] li')]; return l.length === 4 && l.every(x => x.dataset.state !== 'Waiting'); })()`, 30000);
const lines = await A.ev(`[...document.querySelectorAll('[data-testid=user-announced] li')].map(x => x.textContent.trim()).sort()`);
ok('RG.5 "Announce node" says where it went: on Broadcast where approved and chosen, else Direct',
  J(lines) === J([`LongFast: sent on Broadcast`, `${kept}: sent on Broadcast`, `${quiet}: sent Direct, to web apps`, `${open_}: sent Direct, to web apps`].sort()), J(lines));
const [heardOpen, heardQuiet] = await Promise.all([webOpen.done, webQuiet.done]);
const aired = [...new Set(mine().map(h => h.channelId))].sort();
ok('RG.6 a radio hears it on the two channels on Broadcast and nowhere else', J(aired) === J(['LongFast', kept].sort()), J(aired));
ok('RG.7 the web apps of the other two get it', [heardOpen, heardQuiet].every(l => l.some(x => x.startsWith('got nodeinfo ') && x.includes(`name Rg Admin ${TAG}`))), J([heardOpen, heardQuiet]));

// ---- our position ----
/** The positions (portnum 3) the radio got from A on the channel nobody approved yet. */
const positions = () => mine().filter(h => h.channelId === open_).map(openDefaultKey).filter(d => d?.portnum === 3).length;
const web = channelListen(open_, 'AQ==', 12);
await web.ready;
const sharing = await shareLocation(A);
const heard = await web.done;
ok('RG.8 a live position in a channel on Broadcast that nobody approved goes to its web apps, and a radio hears nothing',
  sharing && heard.some(l => l.startsWith('got pos ') && l.includes('lat 40.0')) && positions() === 0, J([heard, positions()]));
const approval = askApproval('broadcast', channelSpec(open_, 'AQ=='), { number: 4 });
for (let i = 0; i < 60 && positions() === 0; i++) await sleep(500);
ok('RG.9 approved, the position goes on the air by itself', approval.code === 0 && positions() === 1, J([approval, positions()]));

air.close();
await A.close();
done();
