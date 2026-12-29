// DO: how a message is sent belongs to the user (docs/conversation-modes-plan.md §4.3). Bob chooses Broadcast for Dana, who has the web app,
// before the first message: it stays so when Dana writes Direct, and her texts are shown, marked with the way they came. What Bob writes then
// goes over the mesh (a fake radio listening as a gateway sees it) and Dana's app shows it, also after a reload of Bob's. Back on Direct
// nothing of it is on the air. A message with a node only ever seen as a radio is on Broadcast, with Direct locked and the reason.
import { sleep, ok, done, closeAll, radio, openConversation, openCard, messageNode, approveRequest, deliveryState, chooseDelivery, backToThread, say, thread } from './lib.mjs';
import { A_URL } from './lib.mjs';
import { person, watch, openDm, isPki, TAG } from './direct.mjs';

/** The way another's text in the open thread came ('direct' | 'broadcast'), or null. */
const modeOfText = (p, t) => p.ev(`[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(t)})?.querySelector('[data-testid=msg-mode]')?.dataset.mode ?? null`);
const has = (p, t) => p.waitFor(`[...document.querySelectorAll('.conv-text')].some(x => x.textContent === ${JSON.stringify(t)})`, 20000);

await closeAll();
const A = await person(A_URL, 'Bob', 'BOB');
const D = await person(A_URL, 'Dana Fox', 'DANA', { context: true });
await openConversation(A, 'LongFast'); await openConversation(D, 'LongFast');
await say(A, `do hello ${TAG} from Bob`); await sleep(2500); await say(D, `do hello ${TAG} from Dana`); await sleep(2500);
const w = await watch(radio, []);

await messageNode(A, D.who.node);
const direct = await deliveryState(A);
await chooseDelivery(A, 'broadcast');
const off = await deliveryState(A);
ok('DO.1 Bob chooses Broadcast before writing anything: the DM starts Direct, and the settings page then says it goes over the mesh',
  direct.mode === 'direct' && off.mode === 'broadcast' && off.text === `To ${D.who.long} over the mesh`, JSON.stringify([direct, off]));
await backToThread(A);
ok('DO.2 the icon in the settings pill says Broadcast', (await thread(A)).modeIcon?.mode === 'broadcast');
await messageNode(D, A.who.node);
const dana = `do from Dana ${TAG}`, dana2 = `do again ${TAG}`;
await say(D, dana);
ok('DO.3 Dana writes Direct (she has heard Bob on the web app)', (await thread(D)).status.every(s => s.mode === 'direct') && (await thread(D)).modeIcon?.mode === 'direct');
const got = await openDm(A, D);
if ((await thread(A)).request) await approveRequest(A);
await sleep(1500); await say(D, dana2);
await has(A, dana2);
const t = await thread(A);
const stay = await deliveryState(A);
await backToThread(A);
ok('DO.4 her Direct texts are shown to Bob, marked Direct, and he stays on Broadcast',
  got && t.texts.some(x => x.includes(dana)) && (await modeOfText(A, dana2)) === 'direct' && stay.mode === 'broadcast', JSON.stringify([t.texts, stay]));
await openDm(D, A);
await w.mark();
const air = `do on air ${TAG}`;
await say(A, air);
const there = await has(D, air);
const seen = await w.since();
ok('DO.4b what Bob writes then goes over the mesh: the fake radio hears the packet, Dana\'s app shows it marked Broadcast, and her mode stays Direct',
  there && (await modeOfText(D, air)) === 'broadcast' && seen.radio.filter(isPki).length === 1 && (await deliveryState(D)).mode === 'direct', JSON.stringify([there, seen.radio]));
await backToThread(D);
await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(5000);
await openDm(A, D);
const reloaded = await deliveryState(A);
ok('DO.5 after a reload Bob is still on Broadcast', reloaded.mode === 'broadcast', JSON.stringify(reloaded));
await chooseDelivery(A, 'direct');
const back = await deliveryState(A);
await backToThread(A);
await openDm(D, A);
await w.mark();
const again = `do direct again ${TAG}`;
await say(A, again);
const came = await has(D, again);
const quiet = await w.since();
ok('DO.5b Bob chooses Direct again: the text reaches Dana marked Direct and the fake radio hears nothing',
  back.mode === 'direct' && came && (await modeOfText(D, again)) === 'direct' && quiet.radio.length === 0, JSON.stringify([back.mode, came, quiet.radio]));
w.close();

// A node only ever seen as a radio: nothing to choose.
const R = `do-ridge-${TAG}`;
radio('nodeinfo', 'canon', R, 'Ridge Runner', '--short', 'RDGE'); await sleep(1000);
radio('dm', 'canon', R, A.who.node.slice(1), A.who.pub, `do radio ${TAG}`);
const found = await openCard(A, 'Ridge Runner');
await approveRequest(A);
const locked = await deliveryState(A);
ok('DO.6 a DM with a node only seen as a radio is on Broadcast with Direct locked, and the page says it was seen on a radio only',
  found && locked.mode === 'broadcast' && locked.directDisabled === true && locked.text === 'Only seen on a radio. Direct needs the web app.', JSON.stringify(locked));
for (const p of [A, D]) await p.close();
done();
