// DA: the app acknowledges direct messages as a radio does, so the sender's radio stops transmitting and shows "Delivered to
// recipient"; never one that comes from history, which would put a late packet on the air.
import path from 'node:path';
import { open, sleep, ok, done, closeAll, identity, radio, radioAsync, radioTry, radioKey, openConversation, waitSynced, A_URL, RUN } from './lib.mjs';

const TAG = Date.now().toString(36), NAME = `Ack ${TAG}`;
await closeAll();
let A = await open(A_URL);
await waitSynced(A, 60000);
const me = await identity(A), sender = radioKey(NAME);
radio('nodeinfo', 'canon', NAME, NAME);
const known = await (async () => { await A.tab('Nodes'); return A.waitFor(`document.body.innerText.includes(${JSON.stringify(NAME)})`, 15000); })();
const dm = (text, ...more) => ['dm', 'canon', NAME, me.node.slice(1), me.pub, text, ...more];
const acks = out => out.filter(l => l.startsWith('ack ')), idOf = out => (out.find(l => l.startsWith('dm from')) ?? '').split(' id ')[1];

const live = await radioAsync(...dm(`da live ${TAG}`, '--await', '6'));
ok('DA.1 a radio\'s direct message is acknowledged: once, without error, naming the message, with only the hops it needs',
  known && acks(live).length === 1 && acks(live)[0] === `ack None of packet ${idOf(live)} hops 2`, live.join(' | '));
await openConversation(A, NAME);
ok('DA.2 and the app shows it', await A.waitFor(`document.body.innerText.includes('da live ${TAG}')`, 8000));

// The relay keeps the conversation; a message sent while the app is closed reaches it as history.
const [lo, hi] = [me.node.slice(1), sender.node.slice(1)].sort();
const lease = radioTry('weblease', '--keyfile', path.join(RUN, 'admin.key'), `dm:${lo}:${hi}`);
await sleep(1000);
await A.close(); await sleep(1500);
const late = radioAsync(...dm(`da history ${TAG}`, '--await', '30'));
await sleep(4000);
A = await open(A_URL);
await waitSynced(A, 60000);
await openConversation(A, NAME);
const shown = await A.waitFor(`document.body.innerText.includes('da history ${TAG}')`, 15000);
const out = await late;
ok('DA.3 a message that comes from history is shown, never acknowledged', lease.code === 0 && shown && out.at(-1) === '0 acks', JSON.stringify({ lease: lease.out, shown, out }));
done();
