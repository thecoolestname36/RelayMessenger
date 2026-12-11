// HS: history sync (docs/history-sync-plan.md). The app streams what it missed, newest first, on every connect: a NodeInfo sent
// while the tab was closed reaches the Nodes tab without opening anything; a first DM from a stranger arrives through the stream;
// DMs newer than their sender's NodeInfo (so they stream first and wait for the key) are all shown, more than the 64 the
// router holds for a key while no stream runs; a live message is not held up by a large hole; and the relay's per-connection
// guard leaves honest switching alone and cuts off a session that keeps re-streaming the whole set (MQTT 5 reason 0x97).
// A is the admin (staged with the run's admin key, as 22 does). A is closed while the radios talk, so what it shows afterwards
// came from the stream. The raw web sessions are the tool's `weblease` (a DM is only stored once somebody leases it) and
// `webstream` (the guard). IDs are HS.S*: 22-history-switch already uses HS.0-HS.23.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { open, sleep, ok, done, closeAll, identity, access, radio, radioTry, radioKey, nodeCards, openConversation, keepHistory, pillCloud, waitSynced, syncState, throttleCpu, A_URL, RUN } from './lib.mjs';

const rnd = () => crypto.randomBytes(32).toString('base64');
const TAG = crypto.randomBytes(4).toString('hex');
// Names are new on every run (a rerun on the same stack finds no leftover keeps), at most 11 characters.
const NAME = `Sy${TAG.slice(0, 4)}`, KEY = rnd(); // the small channel: NodeInfos
const BIG = `Bg${TAG.slice(0, 4)}`, BKEY = rnd();  // the large one: thousands of texts
const quiet = { PositionPrecision: 13, BroadcastPosition: false, PositionRequests: false };
const chans = JSON.stringify([{ Name: 'LongFast', Psk: 'AQ==', ...quiet }, { Name: NAME, Psk: KEY, ...quiet }, { Name: BIG, Psk: BKEY, ...quiet }]);
const KEYFILE = path.join(RUN, 'admin.key');
const ADMIN_KEY = fs.readFileSync(KEYFILE, 'utf8').trim();
const adminIdentity = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: ADMIN_KEY }));
// Staged once per run (a reopened tab keeps what the checks changed). The sync state is cleared: a first run for the new channels.
const initA = `try { if (localStorage.getItem('staged25') !== '${TAG}') { localStorage.setItem('staged25', '${TAG}'); localStorage.setItem('mesh_identity', ${adminIdentity}); localStorage.setItem('mesh_channels', ${JSON.stringify(chans)}); localStorage.setItem('mesh_participating', '1'); localStorage.removeItem('history_sync'); localStorage.removeItem('history_dm_choice'); } } catch {}`;
const opts = { seed: false, init: initA };
const on = (key, name) => ['--channel', `${name}:${key}`];

const hexNode = node => parseInt(node.replace('!', ''), 16);
const dmId = (a, b) => { const [lo, hi] = [hexNode(a), hexNode(b)].sort((x, y) => x - y); return `dm:${lo.toString(16).padStart(8, '0')}:${hi.toString(16).padStart(8, '0')}`; };
const relayLog = () => { try { return fs.readFileSync(path.join(RUN, 'relay.log'), 'utf8'); } catch { return ''; } };
const convCards = async p => { await p.tab('Conversations'); return p.ev(`[...document.querySelectorAll('.conv-card')].map(c => c.innerText.replace(/\\n/g, ' | '))`); };
const setValue = (p, sel, v) => p.ev(`(()=>{const i=document.querySelector(${JSON.stringify(sel)}); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(i, ${JSON.stringify(v)}); i.dispatchEvent(new Event('input',{bubbles:true})); return true})()`);
const ringShows = p => p.ev(`!!document.querySelector('.conn-glyph .conn-sync')`);
/** Closes the tab, runs `during` while the app is away, reopens it and waits until the sync says it is up to date. */
async function whileAway(during) {
  await A.close(); await sleep(1500);
  const out = await during();
  A = await open(A_URL, opts);
  const synced = await waitSynced(A, 120000, 3000);
  return { out, synced };
}

await closeAll();
let A = await open(A_URL, opts);
const me = await identity(A);
await A.tab('Conversations');
await openConversation(A, NAME); await keepHistory(A, 'Keep history');
await openConversation(A, BIG); await keepHistory(A, 'Keep history');
const cloud = await pillCloud(A); // the large channel's thread is open
ok('HS.S0 setup: A is Admin and keeps both channels (the small one for NodeInfos, the large one for texts)', (await access(A)) === 'Admin' && cloud?.stored === true, `${me.node} cloud ${JSON.stringify(cloud)}`);

// ---- HS.S1: a NodeInfo sent while the tab was closed reaches the Nodes tab, with no thread or map opened ----
let r = await whileAway(() => radio('nodeinfo', 'canon', 'hs25away', 'Away One', '--short', 'AWY1', ...on(KEY, NAME)));
let cards = await nodeCards(A); // the Nodes tab only
ok('HS.S1 a NodeInfo sent while the tab was closed is on the Nodes tab after reopening, without opening a thread or the map', r.synced && /Away One/.test(cards), cards.split('\n').filter(l => /Away|Admin/.test(l)).join(' // '));

// ---- HS.S2: a first DM from a stranger arrives through the stream ----
const stranger = radioKey('hs25stranger');
r = await whileAway(() => {
  radio('nodeinfo', 'canon', 'hs25stranger', 'Stranger Sue', '--short', 'STRN', ...on(KEY, NAME));
  const lease = radioTry('weblease', '--keyfile', KEYFILE, dmId(me.node, stranger.node));
  radio('dm', 'canon', 'hs25stranger', me.node, me.pub, 'first hello from the stranger');
  return lease;
});
let list = await convCards(A);
ok('HS.S2 a first DM from a stranger (whose NodeInfo the browser never saw live) arrives through the stream and shows in Conversations',
  r.synced && r.out.code === 0 && list.some(c => /Stranger Sue/.test(c) && /first hello from the stranger/.test(c)), `${r.out.out} || ${list.filter(c => /Stranger|hs25/.test(c)).join(' // ')}`);

// ---- HS.S3: more DMs than the router holds for a key (64), each newer than its sender's NodeInfo ----
const CROWD = 66;
r = await whileAway(() => {
  const senders = radio('crowd', 'nodeinfo', 'hs25c', String(CROWD), ...on(KEY, NAME)).split(': ')[1].split(' ');
  const lease = radioTry('weblease', '--keyfile', KEYFILE, ...senders.map(s => dmId(me.node, s)));
  radio('crowd', 'dm', 'hs25c', String(CROWD), me.node, me.pub);
  return { senders: senders.length, lease };
});
list = await convCards(A);
const shown = list.filter(c => /hs25c dm \d+/.test(c)).length;
ok(`HS.S3 ${CROWD} DMs from new senders, each streamed before its sender's older NodeInfo, are all shown (none dropped by the 64 hold cap)`,
  r.synced && r.out.lease.code === 0 && shown === CROWD, `shown ${shown}/${CROWD}; ${r.out.lease.out}`);

// ---- HS.S4: a live message arrives promptly while a large hole streams ----
const FILL = Number(process.env.HS_FILL ?? 8000), RATE = Number(process.env.HS_THROTTLE ?? 6);
await A.close(); await sleep(1500);
const filled = radio('fill', 'canon', 'hs25fill', String(FILL), 'bulk text', ...on(BKEY, BIG));
A = await open(A_URL, opts);
await waitSynced(A, 120000, 3000);
await throttleCpu(A, RATE); // the tab stays slow across the reload; the stream of the whole large hole takes a while
await A.send('Page.reload');
await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 120000);
await A.tab('Conversations');
const streaming = await A.waitFor(`!!document.querySelector('.conn-glyph .conn-sync')`, 120000);
const live = `live ${TAG}`;
const sentAt = Date.now();
radio('text', 'canon', 'hs25live', live, ...on(BKEY, BIG));
const arrived = await A.waitFor(`[...document.querySelectorAll('.conv-card')].find(c => c.innerText.includes(${JSON.stringify(BIG)}))?.innerText.includes(${JSON.stringify(live)})`, 60000);
const latency = Date.now() - sentAt, stillStreaming = await ringShows(A);
ok('HS.S4 a live message arrives within a few seconds while a large hole is still streaming', streaming && arrived && stillStreaming && latency < 8000,
  `${filled}; streaming ${streaming}, arrived ${arrived} after ${latency} ms (includes starting the radio tool, about 1 s), stream still running ${stillStreaming}`);
const finished = await waitSynced(A, 300000, 3000);
await throttleCpu(A, 1);
ok('HS.S4b the large hole then completes (the sync says up to date)', finished, JSON.stringify(await syncState(A)));

// ---- HS.S5: many stream switches in the app over a small store never trip the guard ----
const before = relayLog().split('History guard').length - 1;
const addChannel = async (name, key) => {
  await A.ev(`document.querySelector('[data-testid=channel-add]').click()`); await sleep(500);
  await setValue(A, '[data-testid=channel-name]', name); await setValue(A, '[data-testid=channel-key]', key); await sleep(300);
  await A.ev(`document.querySelector('[data-testid=channel-save]').click()`); await sleep(1200);
};
await A.tab('Settings');
await A.ev(`[...document.querySelectorAll('.pref-acc-head.pref-link')].find(b=>b.textContent.includes('Channels'))?.click()`); await sleep(700);
const JOINS = 8;
for (let i = 1; i <= JOINS; i++) await addChannel(`J${i}${TAG.slice(0, 4)}`, rnd());
await A.tab('Conversations');
for (let i = 1; i <= 3; i++) { await openConversation(A, NAME); await A.ev(`const m=document.querySelector('.conv-messages'); if (m) m.scrollTop = m.scrollHeight`); await A.tab('Conversations'); }
const backUp = await waitSynced(A, 60000, 2000);
const savedChans = await A.ev(`JSON.parse(localStorage.getItem('mesh_channels') || '[]').length`);
ok(`HS.S5 ${JOINS} joins (each a new stream) and thread opens keep the app connected and synced; the relay logged no guard`,
  backUp && savedChans === 3 + JOINS && (await access(A)) === 'Admin' && relayLog().split('History guard').length - 1 === before, `channels ${savedChans}, guard lines ${relayLog().split('History guard').length - 1 - before}`);

// ---- HS.S6 / HS.S7: the guard on a raw web session ----
const small = radioTry('webstream', ...on(KEY, NAME), '--starts', '14');
ok('HS.S6 a web session re-streaming a small channel (under the per-request allowance) 14 times is never disconnected', small.code === 3 && /^no disconnect: 14 starts/.test(small.out), small.out);
const big = radioTry('webstream', ...on(BKEY, BIG), '--starts', '10');
const m = big.out.match(/^quota: disconnected 0x97 at start (\d+) after (\d+) packets; resumed: (\d+) packets, done$/);
ok('HS.S7 a session that keeps re-streaming the whole large set is disconnected with MQTT 5 reason 0x97, and the relay logs a warning naming it', big.code === 0 && !!m && /History guard: web-\w+ was sent/.test(relayLog()), big.out);
ok('HS.S7b it reconnects and resumes: a fresh connection streams the set once (the count starts over)', !!m && Number(m[3]) >= FILL, big.out);
ok('HS.S7c the app itself was not cut off by the other session\'s guard', (await access(A)) === 'Admin');

done();
