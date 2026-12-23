// DA: the app acknowledges a radio's direct messages as a radio does, so the sender's radio stops transmitting and shows "Delivered to
// recipient"; never one that comes from history, which would put a late packet on the air. The relay here is a relay alone, where nothing
// needs an approval but history. Then the UI half of a held DM: a DM whose sender's NodeInfo the app has not heard shows one line, "Waiting for their node info", the app asks that sender for it
// once (a live NodeInfo request a radio on the channel sees), and when the NodeInfo arrives the line goes and the text shows.
import { dmConversation, open, sleep, ok, done, closeAll, identity, radio, radioAsync, radioKey, openConversation, waitSynced, askApproval, channelsInit, LONGFAST, A_URL } from './lib.mjs';
import { listen, openDefaultKey } from './keyless-radio.mjs';

const TAG = Date.now().toString(36), NAME = `Ack ${TAG}`;
// LongFast on Broadcast whatever an earlier script saved: the app asks a radio for its NodeInfo only where it sends on Broadcast.
const OPTIONS = { init: channelsInit([LONGFAST], { always: true }) };
await closeAll();
let A = await open(A_URL, OPTIONS);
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

// The admin approves the conversation's history (A is one of the two); a message sent while the app is closed reaches it from there.
const approved = askApproval('history', dmConversation(me.pub, sender.pub));
await sleep(1000);
await A.close(); await sleep(1500);
const late = radioAsync(...dm(`da history ${TAG}`, '--await', '30'));
await sleep(4000);
A = await open(A_URL, OPTIONS);
await waitSynced(A, 60000);
await openConversation(A, NAME);
const shown = await A.waitFor(`document.body.innerText.includes('da history ${TAG}')`, 15000);
const out = await late;
ok('DA.3 a message that comes from history is shown, never acknowledged', approved.out === 'approved' && shown && out.at(-1) === '0 acks', JSON.stringify({ approved: approved.out, shown, out }));
// ---- A DM from a radio whose NodeInfo the app has not heard: held, with one line, and the sender is asked once ----
await A.close(); await sleep(1000);
A = await open(A_URL, OPTIONS);
await waitSynced(A, 60000);
const HELD = `Held ${TAG}`, heldKey = radioKey(HELD), sniffer = await listen();
const asksOf = () => sniffer.heard().filter(h => h.to === parseInt(heldKey.node.slice(1), 16) && h.channelId === 'LongFast')
  .map(h => openDefaultKey(h)).filter(d => d && d.portnum === 4 && d.wantResponse).length; // NODEINFO_APP with want_response, addressed to the sender
const first = `da held ${TAG}`, second = `da held again ${TAG}`;
// The thread of a sender the app has no key for is reached as a notification tap reaches it (the service worker's 'rm-open' message, `d:<node number>`):
// the Nodes tab and the list have no card for a node the app has never heard of.
radio('position', 'canon', HELD, '40.0150', '-105.2700'); // heard on LongFast (so the app knows where to ask), but no NodeInfo and so no key
await sleep(1500);
await A.tab('Conversations');
await A.ev(`navigator.serviceWorker.dispatchEvent(new MessageEvent('message', { data: { type: 'rm-open', conversation: 'd:' + parseInt(${JSON.stringify(heldKey.node)}.slice(1), 16) } })); true`);
const opened = await A.waitFor(`!!document.querySelector('.conv-thread .conv-composer')`, 10000);
radio('dm', 'canon', HELD, me.node.slice(1), me.pub, first);
const line = await A.waitFor(`!!document.querySelector('[data-testid=waiting-for-node-info]')`, 15000) ? await A.ev(`document.querySelector('[data-testid=waiting-for-node-info]').textContent.trim()`) : null;
const heldText = await A.text();
ok('DA.4 a DM from a radio the app has not heard a NodeInfo from, in its thread, shows one line, "Waiting for their node info", and not the text', opened && line === 'Waiting for their node info' && !heldText.includes(first), `${opened} / ${line} / ${heldText.includes(first)}`);
await sleep(5000);
radio('dm', 'canon', HELD, me.node.slice(1), me.pub, second);
await sleep(5000);
ok('DA.5 the app asked that sender for its NodeInfo, once, however many DMs it sent (a radio on the channel saw exactly one request)', asksOf() === 1, `requests ${asksOf()}`);
sniffer.close();
radio('nodeinfo', 'canon', HELD, `Held Heidi ${TAG}`);
const shownLater = await A.waitFor(`document.body.innerText.includes(${JSON.stringify(first)}) && document.body.innerText.includes(${JSON.stringify(second)})`, 20000);
ok('DA.6 when its NodeInfo arrives the line goes and both texts show', shownLater && (await A.ev(`!document.querySelector('[data-testid=waiting-for-node-info]')`)), String(shownLater));
await A.close();
done();
