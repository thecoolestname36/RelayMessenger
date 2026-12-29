// HS: history sync (docs/history-sync-plan.md). The app streams what it missed, newest first, on every connect: a NodeInfo sent
// while the tab was closed reaches the Nodes tab without opening anything; a first DM from a stranger arrives through the stream;
// DMs newer than their sender's NodeInfo (so they stream first and wait for the key) are all shown, more than the 64 the
// router holds for a key while no stream runs; a live message is not held up by a large hole; and Services' REST paging never
// cuts off an honest or a greedy client (request-rate limits are the firewall's job), while it serves members only, each from
// when it joined. A is the admin (staged with the run's admin key); it approves the history of two channels on Broadcast
// (the radios talk in them) and, as one of the two, of its messages with the radios. A is closed while the radios talk, so what
// it shows afterwards came from the stream. The raw web sessions are the tool's `webask` (a message is only stored once one of
// its two people asks) and `webstream` (the raw paging). IDs are HS.S*: 22-history-approval uses HS.0-HS.25.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { dmConversation, broadcastChannel, open, sleep, ok, done, closeAll, identity, access, radio, radios, radioTry, radioKey, askApproval, askHistory, nodeCards, openConversation, pillCloud, waitSynced, syncState, throttleCpu, A_URL, RUN } from './lib.mjs';

const rnd = () => crypto.randomBytes(32).toString('base64');
const TAG = crypto.randomBytes(4).toString('hex');
// Names are new on every run (a rerun on the same stack finds nothing approved), at most 11 characters.
const NAME = `Sy${TAG.slice(0, 4)}`, KEY = rnd(); // the small channel: NodeInfos
const BIG = `Bg${TAG.slice(0, 4)}`, BKEY = rnd();  // the large one: thousands of texts
const chans = JSON.stringify([broadcastChannel('LongFast', 'AQ==', 0), broadcastChannel(NAME, KEY, 1), broadcastChannel(BIG, BKEY, 2)]);
const KEYFILE = path.join(RUN, 'admin.key');
const ADMIN_KEY = fs.readFileSync(KEYFILE, 'utf8').trim();
const adminIdentity = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: ADMIN_KEY }));
// Staged once per run (a reopened tab keeps what the checks changed). The sync state is cleared: a first run for the new channels.
const initA = `try { if (localStorage.getItem('staged25') !== '${TAG}') { localStorage.setItem('staged25', '${TAG}'); localStorage.setItem('mesh_identity', ${adminIdentity}); localStorage.setItem('mesh_channels', ${JSON.stringify(chans)}); localStorage.setItem('mesh_participating', '1'); localStorage.removeItem('history_sync'); } } catch {}`;
const opts = { seed: false, init: initA };
const on = (key, name) => ['--channel', `${name}:${key}`];

const convCards = async p => { await p.tab('Conversations'); return p.ev(`[...document.querySelectorAll('.conv-card')].map(c => c.innerText.replace(/\\n/g, ' | '))`); };
const setValue = (p, sel, v) => p.ev(`(()=>{const i=document.querySelector(${JSON.stringify(sel)}); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(i, ${JSON.stringify(v)}); i.dispatchEvent(new Event('input',{bubbles:true})); return true})()`);
const ringShows = p => p.ev(`!!document.querySelector('.conn-glyph .conn-sync')`);
/** Approves the open channel's history (the admin, on its settings page) and waits until the server has taken the app in. */
const approve = async (p, name) => {
  await openConversation(p, name);
  const state = await askHistory(p);
  return state === 'approved' && await p.waitFor(`!!document.querySelector('.conv-thread .channel-history-cloud.stored')`, 20000);
};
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
const small0 = await approve(A, NAME), big0 = await approve(A, BIG);
const cloud = await pillCloud(A); // the large channel's thread is open
// The tool pages both as the admin later (HS.S6, HS.S7): a device of its own, served from its first call on.
const tool = [[KEY, NAME], [BKEY, BIG]].map(([key, name]) => radioTry('webstream', ...on(key, name), '--side', 'broadcast', '--keyfile', KEYFILE, '--starts', '1'));
ok('HS.S0 setup: A is Admin and has the history of both channels approved (the small one for NodeInfos, the large one for texts)', (await access(A)) === 'Admin' && small0 && big0 && cloud?.stored === true && tool.every(t => t.code === 0), `${me.node} cloud ${JSON.stringify(cloud)} ${JSON.stringify(tool)}`);

// ---- HS.S1: a NodeInfo sent while the tab was closed reaches the Nodes tab, with no thread or map opened ----
let r = await whileAway(() => radio('nodeinfo', 'canon', 'hs25away', 'Away One', '--short', 'AWY1', ...on(KEY, NAME)));
let cards = await nodeCards(A); // the Nodes tab only
ok('HS.S1 a NodeInfo sent while the tab was closed is on the Nodes tab after reopening, without opening a thread or the map', r.synced && /Away One/.test(cards), cards.split('\n').filter(l => /Away|Admin/.test(l)).join(' // '));

// ---- HS.S2: a first DM from a stranger arrives through the stream ----
const stranger = radioKey('hs25stranger');
r = await whileAway(() => {
  radio('nodeinfo', 'canon', 'hs25stranger', 'Stranger Sue', '--short', 'STRN', ...on(KEY, NAME));
  const asked = askApproval('history', dmConversation(me.pub, stranger.pub));
  radio('dm', 'canon', 'hs25stranger', me.node, me.pub, 'first hello from the stranger');
  return asked;
});
let list = await convCards(A);
ok('HS.S2 a first DM from a stranger (whose NodeInfo the browser never saw live) arrives through the stream and shows in Conversations',
  r.synced && r.out.code === 0 && list.some(c => /Stranger Sue/.test(c) && /first hello from the stranger/.test(c)), `${r.out.out} || ${list.filter(c => /Stranger|hs25/.test(c)).join(' // ')}`);

// ---- HS.S3: more DMs than the router holds for a key (64), each newer than its sender's NodeInfo ----
const CROWD = 66, REQUESTS = 50;
r = await whileAway(async () => {
  const senders = radio('crowd', 'nodeinfo', 'hs25c', String(CROWD), ...on(KEY, NAME)).split(': ')[1].split(' ').map(s => s.split(':')[1]); // each sender's public key
  await radios(senders.map(key => ['webask', 'history', dmConversation(me.pub, key), '--keyfile', KEYFILE])); // throws on a refusal
  radio('crowd', 'dm', 'hs25c', String(CROWD), me.node, me.pub);
  return { senders: senders.length };
});
list = await convCards(A);
const shown = list.filter(c => /hs25c dm \d+/.test(c)).length;
// Every one of them is a first DM, so a request, and at most 50 requests wait (the newest 50, docs/direct-delivery-plan.md).
const newest = list.filter(c => /hs25c dm \d+/.test(c)).every(c => Number(c.match(/hs25c dm (\d+)/)[1]) > CROWD - REQUESTS);
ok(`HS.S3 ${CROWD} DMs from new senders, each streamed before its sender's older NodeInfo, wait as requests: exactly the newest ${REQUESTS}`,
  r.synced && r.out.senders === CROWD && shown === REQUESTS && newest, `shown ${shown}/${CROWD}; ${r.out.senders} senders`);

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

// ---- HS.S5: many stream switches in the app over a small store keep it connected and synced ----
const addChannel = async (name, key) => {
  await A.ev(`document.querySelector('.conv-thread .conv-back')?.click(); true`); await A.tab('Conversations');
  await A.ev(`document.querySelector('[data-testid=conv-add-channel]').click(); true`);
  await A.waitFor(`!!document.querySelector('[data-testid=channel-name]')`, 5000);
  await setValue(A, '[data-testid=channel-name]', name); await setValue(A, '[data-testid=channel-key]', key); await sleep(300);
  await A.ev(`document.querySelector('[data-testid=channel-save]').click(); true`);
  // The new channel's thread opens with its share dialog over it.
  await A.waitFor(`!!document.querySelector('[data-testid=share-dialog]')`, 5000);
  await A.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(500);
};
const JOINS = 8;
for (let i = 1; i <= JOINS; i++) await addChannel(`J${i}${TAG.slice(0, 4)}`, rnd());
await A.ev(`document.querySelector('.conv-thread .conv-back')?.click(); true`);
await A.tab('Conversations');
for (let i = 1; i <= 3; i++) { await openConversation(A, NAME); await A.ev(`const m=document.querySelector('.conv-messages'); if (m) m.scrollTop = m.scrollHeight`); await A.tab('Conversations'); }
const backUp = await waitSynced(A, 60000, 2000);
const savedChans = await A.ev(`JSON.parse(localStorage.getItem('mesh_channels') || '[]').length`);
ok(`HS.S5 ${JOINS} joins (each a new sync set) and thread opens keep the app connected and synced`,
  backUp && savedChans === 3 + JOINS && (await access(A)) === 'Admin' && (await syncState(A)).state === 'uptodate', `channels ${savedChans}, ${JSON.stringify(await syncState(A))}`);

// ---- HS.S6 / HS.S7: raw REST paging (the tool's webstream: POST /history/page, newest first, in pages) ----
// Paging is repeatable and complete however often it is asked. The radios' texts are on a channel's Broadcast side; the tool
// pages them with the admin's key and the stamp it got at the setup.
const side = ['--side', 'broadcast'];
const small = radioTry('webstream', ...on(KEY, NAME), ...side, '--keyfile', KEYFILE, '--starts', '14');
ok('HS.S6 a member paging a small channel 14 times is never refused, and every pass returns the same packets', small.code === 0 && /^paged: 14 starts, [1-9]\d* packets per start$/.test(small.out), small.out);
const big = radioTry('webstream', ...on(BKEY, BIG), ...side, '--keyfile', KEYFILE, '--starts', '10');
const m = big.out.match(/^paged: 10 starts, (\d+) packets per start$/);
ok('HS.S7 a client that pages the whole large set 10 times over is never cut off: each pass returns all of it', big.code === 0 && !!m && Number(m[1]) >= FILL, big.out);
ok('HS.S7b the app itself was not cut off by the other session', (await access(A)) === 'Admin');

// ---- HS.S8 to HS.S10: who may page what (members only; the server holds no key and checks a certificate or a key in the id) ----
// An identity that knows the channel's key is a member (the tool derives its certificate from the PSK, as the app does), and has no stamp yet: from now on.
const newcomer = radioTry('webstream', ...on(KEY, NAME), ...side, '--starts', '1');
ok('HS.S8a an identity that knows the channel\'s key shows its member certificate and is let in, and gets nothing from before it joined', newcomer.code === 0 && /^paged: 1 starts, 0 packets per start$/.test(newcomer.out), newcomer.out);
// Someone who only knows the channel's id (name, hash and public key: all of them are public) has no certificate.
const idOnly = radioTry('webstream', ...on(KEY, NAME), ...side, '--starts', '1', '--noproof');
ok('HS.S8 an identity that only knows a channel\'s id downloads nothing: refused, no packet', idOnly.code === 4 && /refused at start 1 after 0 packets/.test(idOnly.out), idOnly.out);
// The messages between the admin and the stranger (a radio) were approved in HS.S2.
const strangerDm = dmConversation(me.pub, stranger.pub);
const third = radioTry('webstream', '--conv', strangerDm, '--starts', '1');
ok('HS.S9 a third identity downloads nothing of the messages between two others: refused, no packet', third.code === 4 && /refused at start 1 after 0 packets/.test(third.out), third.out);
const mineDm = radioTry('webstream', '--conv', strangerDm, '--starts', '1', '--keyfile', KEYFILE);
// The admin's app has this DM from the stream and saved it, so its cursor has cleared the server's copy: the count is not asserted.
ok('HS.S10 the admin, one of the two keys of the id, is let in (not refused), as a third identity is not (HS.S9)', mineDm.code === 0 && /^paged: 1 starts, \d+ packets per start$/.test(mineDm.out), mineDm.out);

done();
