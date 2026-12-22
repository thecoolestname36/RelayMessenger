// DK: a DM's packets leave the server once every web app that reads the DM has saved them (docs/dm-history-cursors-plan.md). Bob (A, the relay admin)
// keeps his DM with Alice (B, wearing the network gate of `direct.mjs`, so that she can be taken off the relay and Relay Services); a fake radio is the
// DM's other side in the last scenario. The server is observed through the admin's storage numbers: the tool's `webusage` reads
// GET /history/admin and prints the packets held in the DM's key-pair bucket and in its node-pair bucket (what a radio sent).
// A sender never hears its own packet back (the app subscribes with no-local), so a sender is never waited for on its own packets: each packet
// leaves once the DM's other reader has saved it, with no later traffic needed.
import path from 'node:path';
import { ok, done, closeAll, sleep, radio, radioAsync, radioKey, radioTry, openConversation, messageNode, approveRequest, keepHistory, openHistory, closeHistory, historyState, pillCloud, say, waitSynced, RUN, A_URL, B_URL } from './lib.mjs';
import { person, keyFile, openDm, dmTitles, goOffline, goOnline, TAG } from './direct.mjs';

const ADMIN = path.join(RUN, 'admin.key');
const parse = line => { const m = /^peak keys (\d+) nodes (\d+), last keys (\d+) nodes (\d+)$/.exec(line ?? ''); return m && { peak: { keys: +m[1], nodes: +m[2] }, last: { keys: +m[3], nodes: +m[4] } }; };
/** The tool's `webusage` for the DM of two keys: one reading, or (`seconds`) a watch that ends once `buckets` buckets have held a packet and all read 0 again. */
const watchUsage = async (x, y, seconds = 0, buckets = 1) => parse((await radioAsync('webusage', x, y, '--keyfile', ADMIN, '--seconds', String(seconds), '--buckets', String(buckets))).at(-1));
/** Waits until both buckets of the DM read 0; returns the last reading. */
async function clearedWithin(x, y, ms) {
  const end = Date.now() + ms;
  let u = null;
  while (Date.now() < end) {
    u = await watchUsage(x, y);
    if (u && u.last.keys === 0 && u.last.nodes === 0) break;
    await sleep(1000);
  }
  return u;
}
const read = (p, t) => p.waitFor(`document.body.innerText.includes(${JSON.stringify(t)})`, 90000);
const json = u => JSON.stringify(u);

await closeAll();
const A = await person(A_URL, 'Bob', 'BOB', { admin: true });
const B = await person(B_URL, `Alice ${TAG.slice(0, 4)}`, 'ALIC', { gate: true });
const [a, b] = [A.who, B.who];

// They hear each other on the channel, which makes their DM Direct (as in 42); Bob keeps the DM on the server.
await openConversation(A, 'LongFast'); await openConversation(B, 'LongFast');
await say(A, `dk hello ${TAG} from Bob`); await sleep(2500); await say(B, `dk hello ${TAG} from Alice`); await sleep(2500);
await messageNode(A, b.node);
await keepHistory(A, 'Keep history');

// ---- both apps online: the text is gone once both have it ----
const t1 = `dk one ${TAG}`;
const w1 = watchUsage(a.pub, b.pub, 120);
await say(A, t1);
await openDm(B, A);
const got1 = await read(B, t1);
await approveRequest(B);
const sentAt = Date.now();
const u1 = await w1, took = Date.now() - sentAt;
ok('DK.1 both apps online: Bob\'s text reaches Alice, the server held it (the key-pair bucket read 1 or more) and then no longer does, shortly after both have it',
  got1 && u1 && u1.peak.keys >= 1 && u1.last.keys === 0 && u1.last.nodes === 0, `${json(u1)}, cleared ${took} ms after Alice took the text in`);

// ---- Alice offline: the texts stay, while only Bob's cursor has moved ----
await goOffline(B);
const t2 = `dk two ${TAG}`, t3 = `dk three ${TAG}`;
await openDm(A, B);
await say(A, t2); await say(A, t3);
await sleep(Math.max(10000, 3 * took)); // three times what the clearing took above
const held = await watchUsage(a.pub, b.pub);
ok('DK.2 Alice is offline: Bob\'s two texts are still on the server three times as long after as DK.1 took to clear (they wait for her cursor)', held && held.last.keys >= 2, json(held));
await goOnline(B);
await openDm(B, A);
const gotLate = await read(B, t2) && await read(B, t3);
ok('DK.3 Alice comes back: she gets both texts from the server', gotLate);
const after = await clearedWithin(a.pub, b.pub, 120000);
ok('DK.4 and once she has them they are gone from the server', after && after.last.keys === 0 && after.last.nodes === 0, json(after));

// ---- a web app and a radio: the web app's cursor alone clears both buckets ----
const seed = `dk51${TAG}`;
const rk = radioKey(seed);
radio('nodeinfo', 'canon', seed, `Dk Radio ${TAG}`, '--short', 'DKRD');
await sleep(1500);
await messageNode(A, rk.node);
await keepHistory(A, 'Keep history'); // the DM with the radio is stored from here on
const w3 = watchUsage(a.pub, rk.pub, 120, 2);
await say(A, `dk to radio ${TAG}`);
radio('dm', 'canon', seed, a.node.slice(1), a.pub, `dk from radio ${TAG}`);
await approveRequest(A);
const gotRadio = await read(A, `dk from radio ${TAG}`);
const u3 = await w3;
ok('DK.5 Bob and a radio: Bob\'s text sits in the key-pair bucket and the radio\'s in the node-pair bucket, and Bob\'s cursor alone clears both (the radio is no reader)',
  gotRadio && u3 && u3.peak.keys >= 1 && u3.peak.nodes >= 1 && u3.last.keys === 0 && u3.last.nodes === 0, json(u3));

// ---- nothing of a cleared DM is left to download ----
const keyOfAlice = keyFile(B, `alice-dk51-${TAG}`);
const bob = radioTry('webstream', '--dm', b.pub, '--keyfile', ADMIN, '--starts', '1');
const alice = radioTry('webstream', '--dm', a.pub, '--keyfile', keyOfAlice, '--starts', '1');
ok('DK.6 Bob\'s key and Alice\'s key each page their DM from the server (let in, as members) and get no packet', bob.code === 0 && /^paged: 1 starts, 0 packets per start$/.test(bob.out) && alice.code === 0 && /^paged: 1 starts, 0 packets per start$/.test(alice.out), `${bob.out} | ${alice.out}`);
const A3 = await person(A_URL, 'Bob', 'BOB', { admin: true, context: true }); // a fresh browser with Bob's key
await waitSynced(A3, 60000);
await sleep(3000);
const text3 = await A3.text();
const titles3 = await dmTitles(A3);
ok('DK.7 a fresh browser with Bob\'s key gets nothing of the cleared DM: none of its texts, and no card for Alice', [t1, t2, t3].every(t => !text3.includes(t)) && !titles3.includes(b.long), JSON.stringify(titles3));
await A3.close();

// ---- the words of the DM's History section, and a channel's, as before ----
await openDm(A, B);
await openHistory(A);
await A.waitFor(`document.querySelector('[data-testid=history-status]')?.textContent.trim() === 'Held until delivered'`, 20000);
const hBob = await historyState(A);
await A.ev(`document.querySelector('[data-testid=history-keeper]')?.click()`);
await A.waitFor(`!!document.querySelector('[data-testid=history-keeper-confirm]')`, 5000);
const release = (await historyState(A)).confirm ?? '';
await A.ev(`document.querySelector('[data-testid=history-keeper-no]')?.click()`);
await closeHistory(A);
ok('DK.8 Bob, who keeps the DM: the status says "Held until delivered", the keeper note "The server holds messages for offline users", the info line says what the server does, and stopping asks "If the other person does not keep it either, messages still waiting on the server are deleted."',
  hBob.status === 'Held until delivered' && hBob.note === 'The server holds messages for offline users'
  && hBob.warning === 'The server holds a message only until every app in this conversation has saved it. Only the two of you can download it; it stays encrypted, but the server sees who sent it and when.'
  && release.includes('If the other person does not keep it either, messages still waiting on the server are deleted.'), JSON.stringify([hBob, release]));
await openDm(B, A);
await openHistory(B);
await B.waitFor(`document.querySelector('[data-testid=history-status]')?.textContent.trim() === 'Held until delivered · by the other person'`, 20000);
const hAlice = await historyState(B);
await closeHistory(B);
ok('DK.9 Alice, whom Bob\'s keep serves: "Held until delivered · by the other person" and, under the keeper, "Ask the server to hold messages for offline users"',
  hAlice.status === 'Held until delivered · by the other person' && hAlice.note === 'Ask the server to hold messages for offline users', JSON.stringify(hAlice));
await openConversation(A, 'LongFast');
if (!(await pillCloud(A))?.stored) await keepHistory(A, 'Keep history');
await openHistory(A);
const hChannel = await historyState(A);
await closeHistory(A);
ok('DK.10 a channel\'s History section keeps today\'s words: "Stored…", a channel\'s keeper note ("You keep this history on the server" or "Ask the server to store this history"), the public-key warning; none of the DM\'s',
  /^Stored/.test(hChannel.status) && ['You keep this history on the server', 'Ask the server to store this history'].includes(hChannel.note) && hChannel.warning === 'Anyone can read this channel\'s history: it uses the public default key.'
  && !/Held until delivered|offline users|every app in this conversation/.test(JSON.stringify(hChannel)), JSON.stringify(hChannel));

for (const p of [A, B]) await p.close();
done();
