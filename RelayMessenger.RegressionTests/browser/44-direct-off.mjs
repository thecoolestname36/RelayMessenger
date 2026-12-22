// DO: Direct off belongs to the user. Turned off before the first message, it stays off when the other side writes Direct; and a DM with a
// node only ever seen as a radio has the switch off and locked, with the reason.
import { sleep, ok, done, closeAll, radio, openConversation, openCard, messageNode, approveRequest, deliveryState, toggleDirect, backToThread, say, thread } from './lib.mjs';
import { A_URL } from './lib.mjs';
import { person, openDm, TAG } from './direct.mjs';

await closeAll();
const A = await person(A_URL, 'Bob', 'BOB');
const D = await person(A_URL, 'Dana Fox', 'DANA', { context: true });
await openConversation(A, 'LongFast'); await openConversation(D, 'LongFast');
await say(A, `do hello ${TAG} from Bob`); await sleep(2500); await say(D, `do hello ${TAG} from Dana`); await sleep(2500);

await messageNode(A, D.who.node);
const direct = await deliveryState(A);
await toggleDirect(A);
const off = await deliveryState(A);
ok('DO.1 Bob turns Direct off before writing anything: the switch is off and the page says Broadcast', direct.checked === true && off.checked === false && off.mode === 'broadcast', JSON.stringify([direct, off]));
await backToThread(A);
ok('DO.2 the icon in the settings pill says Broadcast', (await thread(A)).modeIcon?.mode === 'broadcast');
await messageNode(D, A.who.node);
const dana = `do from Dana ${TAG}`, dana2 = `do again ${TAG}`;
await say(D, dana);
ok('DO.3 Dana writes Direct (she has heard Bob on the web app)', (await thread(D)).status.every(s => s.mode === 'direct') && (await thread(D)).modeIcon?.mode === 'direct');
const got = await openDm(A, D);
let t = await thread(A);
if (t.request) await approveRequest(A);
await sleep(1500); await say(D, dana2);
await A.waitFor(`document.body.innerText.includes(${JSON.stringify(dana2)})`, 20000);
t = await thread(A);
const stay = await deliveryState(A);
ok('DO.4 her Direct texts are shown to Bob, and his switch stays off',
  got && t.texts.some(x => x.includes(dana)) && t.texts.some(x => x.includes(dana2)) && stay.checked === false && stay.mode === 'broadcast', JSON.stringify([t.texts, stay]));
await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(5000);
await openDm(A, D);
const reloaded = await deliveryState(A);
ok('DO.5 after a reload the switch is still off', reloaded.checked === false && reloaded.mode === 'broadcast', JSON.stringify(reloaded));
await backToThread(A);

// A node only ever seen as a radio: nothing to choose.
const R = `do-ridge-${TAG}`;
radio('nodeinfo', 'canon', R, 'Ridge Runner', '--short', 'RDGE'); await sleep(1000);
radio('dm', 'canon', R, A.who.node.slice(1), A.who.pub, `do radio ${TAG}`);
const found = await openCard(A, 'Ridge Runner');
await approveRequest(A);
const locked = await deliveryState(A);
ok('DO.6 a DM with a node only seen as a radio: the switch is off and locked, and the page says it has not been seen on the web app',
  found && locked.checked === false && locked.disabled === true && locked.mode === 'broadcast' && /has not been seen on the web app/.test(locked.text), JSON.stringify(locked));
for (const p of [A, D]) await p.close();
done();
