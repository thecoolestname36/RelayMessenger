// DD: a DM between two web apps is Direct (docs/conversation-modes-plan.md §4.3). Bob (A, the relay admin) and Alice (B) hear each other on the
// web app and their DM is Direct by itself; a fake radio listening as a gateway does, and a third web client (Sam, a browser context of its own),
// are counted over the window, and a radio's DM sent as a control in the end is seen to arrive at both (a count that cannot move proves nothing).
// Then Alice goes away, Bob writes, and Bob's other device (a fresh browser with his key) syncs the text Alice has not saved yet (the admin
// approved the DM's history: the server holds a text only until both apps have it) with the mode on his own message; Alice comes back and gets it.
// Each side's mode is for what that side sends: a radio that holds Alice's key sends Bob a DM that is shown as Broadcast; Bob chooses
// Broadcast and his text reaches the radio and Alice's app; Alice answers Direct; Bob chooses Direct again and nothing is on the air.
import { sleep, ok, done, closeAll, radio, openConversation, openCard, messageNode, approveRequest, deliveryState, chooseDelivery, backToThread, askHistory, say, thread, waitSynced } from './lib.mjs';
import { person, keyFile, watch, isPki, isWeb, dmTitles, openDm, goOffline, goOnline, TAG } from './direct.mjs';
import { A_URL, B_URL } from './lib.mjs';

await closeAll();
const A = await person(A_URL, 'Bob', 'BOB', { admin: true });
// Alice's name is new on every run: Bob is the admin, and what History kept of an earlier run's Alice would be found by name.
const B = await person(B_URL, `Alice ${TAG.slice(0, 4)}`, 'ALIC', { gate: true });
const C = await person(A_URL, 'Sam Field', 'SAMF', { context: true });
const [a, b] = [A.who, B.who];
const w = await watch(radio, [C]);
const modeOfText = (p, t) => p.ev(`[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(t)})?.querySelector('[data-testid=msg-mode]')?.dataset.mode ?? null`);
const statusOfText = (t) => `[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(t)})?.querySelector('[data-testid=conv-status]')`;
const countText = (p, t) => p.ev(`[...document.querySelectorAll('.conv-text')].filter(x => x.innerText.includes(${JSON.stringify(t)})).length`);

// They hear each other on the channel (a live packet from a proven web app), the first thing that shows a person on the web app.
await openConversation(A, 'LongFast'); await openConversation(B, 'LongFast');
await say(A, `dd hello ${TAG} from Bob`); await sleep(2500); await say(B, `dd hello ${TAG} from Alice`); await sleep(2500);

await messageNode(A, b.node);
const t0 = await thread(A);
const sw0 = await deliveryState(A);
ok('DD.1 Bob has heard Alice on the web app: the new DM is Direct (the icon and the name in the header, the settings page sends to her web app)',
  t0.modeIcon?.mode === 'direct' && t0.modeIcon.icon.includes('bi-arrow-left-right') && t0.placeholder === 'Type a message or send location' && /Direct/.test(t0.pill ?? '') && sw0.mode === 'direct' && sw0.directDisabled === false && sw0.text === `To ${b.long}'s web app`, JSON.stringify([t0.modeIcon, t0.placeholder, t0.pill, sw0]));
await backToThread(A);
const stored = await askHistory(A); // Bob is the admin: History stores this conversation from here on, for the device of the end

// ---- the window: Direct texts both ways ----
await w.mark();
const first = `dd first ${TAG}`, reply = `dd reply ${TAG}`, again = `dd again ${TAG}`;
await say(A, first);
const requested = await openCard(B, 'Bob');
const t1 = await thread(B);
ok('DD.2 Alice gets it as a request (a first message from someone new), and it shows the text', requested && t1.request && t1.texts.some(x => x.includes(first)), JSON.stringify(t1));
ok('DD.3 she approves it: it is a DM, and Direct on her side too without anyone switching anything', await approveRequest(B) && !(await thread(B)).request && (await deliveryState(B)).mode === 'direct');
await backToThread(B);
await say(B, reply); await sleep(2500);
await say(A, again); await sleep(2500);
const ta = await thread(A), tb = await thread(B);
ok('DD.4 both directions arrive, and each own message is a Direct one (the status line\'s mode)',
  ta.texts.some(x => x.includes(reply)) && tb.texts.some(x => x.includes(first)) && tb.texts.some(x => x.includes(again)) &&
  ta.status.length >= 2 && ta.status.every(s => s.mode === 'direct') && tb.status.length >= 1 && tb.status.every(s => s.mode === 'direct'),
  JSON.stringify([ta.status, tb.status]));
ok('DD.4b a DM keeps the other person\'s name as its title after Bob has sent a text (his own name goes with his texts, not into the title)', (await dmTitles(A)).includes(b.long), JSON.stringify(await dmTitles(A)));
await openDm(A, B);
const quiet = await w.since();
ok('DD.5 the fake radio and the third web client received no direct message, no Direct topic and nothing on web/',
  quiet.radio.filter(isPki).length === 0 && quiet.web[0].filter(t => isPki(t) || isWeb(t)).length === 0, `radio ${quiet.radio.filter(isPki).length}, third ${quiet.web[0].filter(t => isPki(t) || isWeb(t)).length}`);

// The control: a radio's DM does reach both of them as a packet (they cannot read it), so the counts above could have moved.
await w.mark();
radio('dm', 'canon', `dd-control-${TAG}`, a.node.slice(1), a.pub, `dd control ${TAG}`);
const seen = await w.since();
ok('DD.6 control: a DM sent by a radio is seen to arrive at the fake radio and at the third web client', seen.radio.filter(isPki).length === 1 && seen.web[0].filter(isPki).length === 1, `radio ${seen.radio.filter(isPki).length}, third ${seen.web[0].filter(isPki).length}`);

// ---- Bob's other device ----
// What Bob and Alice both have is gone from the server by now. Alice goes away and Bob writes: that text is held for her, and a fresh
// device with Bob's key is given it from History like any reader, with the mode on his own message.
await goOffline(B);
const held = `dd held ${TAG}`;
await openDm(A, B);
await say(A, held);
const A2 = await person(A_URL, 'Bob', 'BOB', { admin: true, context: true });
await waitSynced(A2, 60000);
const titles = await dmTitles(A2);
await openDm(A2, B);
await A2.waitFor(`document.body.innerText.includes(${JSON.stringify(held)})`, 20000);
const t2 = await thread(A2);
ok('DD.7 a fresh device with Bob\'s key syncs the text Alice has not saved yet (held for her), and his own message there is a Direct one', stored === 'approved' && t2.texts.some(x => x.includes(held)) && t2.status.length >= 1 && t2.status.every(s => s.mode === 'direct'), JSON.stringify([stored, t2]));
ok('DD.7b the conversation has Alice\'s node as its title there, not Bob\'s own name: a new device has nothing of the channels from before, so it has not heard of her yet', titles.includes(b.node) && !titles.includes(a.long), JSON.stringify(titles));
await goOnline(B);
await openDm(B, A);
ok('DD.7c Alice comes back online and gets the text from History', await B.waitFor(`document.body.innerText.includes(${JSON.stringify(held)})`, 60000));
await say(B, `dd back ${TAG}`); await sleep(2500);
const later = await dmTitles(A2);
ok('DD.7d she writes: the fresh device has her name', later.includes(b.long) && !later.includes(b.node), JSON.stringify(later));
await A2.close();

// ---- Alice's key on a radio ----
await openDm(A, B);
const keyB = keyFile(B, `alice-${TAG}`);
const radioOne = `dd radio one ${TAG}`;
radio('dm', 'canon', 'x', a.node.slice(1), a.pub, radioOne, '--keyfile', keyB);
const shown = await A.waitFor(`document.body.innerText.includes(${JSON.stringify(radioOne)})`, 20000);
const onAir = await modeOfText(A, radioOne);
ok('DD.8 while the DM is Direct on Bob\'s side, a radio\'s DM from the same person is shown, marked Broadcast', shown && onAir === 'broadcast', JSON.stringify([shown, onAir]));

// ---- Bob chooses Broadcast ----
const on = await deliveryState(A);
await chooseDelivery(A, 'broadcast');
const off = await deliveryState(A);
ok('DD.9 a radio writing changed nothing: Bob was still on Direct; the settings page names the mode the next message gets',
  on.mode === 'direct' && on.text === `To ${b.long}'s web app` && off.mode === 'broadcast' && off.text === `To ${b.long} over the mesh`, JSON.stringify([on, off]));
await backToThread(A);
await openDm(B, A);
await w.mark();
const air = `dd on air ${TAG}`;
await say(A, air);
const there = await B.waitFor(`document.body.innerText.includes(${JSON.stringify(air)})`, 20000);
const delivered = await A.waitFor(`${statusOfText(air)}?.innerText.trim() === 'Delivered to recipient'`, 30000);
const sent = await A.ev(`${statusOfText(air)}?.dataset.mode ?? null`);
const reached = await w.since();
ok('DD.10 on Broadcast his text reaches the radio and the third web client as a packet, Alice\'s app shows it marked Broadcast, and his line says "Delivered to recipient"',
  reached.radio.filter(isPki).length === 1 && reached.web[0].filter(isPki).length === 1 && there && (await countText(B, air)) === 1 && (await modeOfText(B, air)) === 'broadcast' && delivered && sent === 'broadcast',
  JSON.stringify([reached.radio.filter(isPki).length, reached.web[0].filter(isPki).length, there, delivered, sent]));
const hers = await deliveryState(B);
await backToThread(B);
const answer = `dd answer ${TAG}`;
await say(B, answer);
const came = await A.waitFor(`document.body.innerText.includes(${JSON.stringify(answer)})`, 20000);
const answeredAs = await modeOfText(A, answer), still = await deliveryState(A);
ok('DD.11 each side has its own mode: Alice is still on Direct and answers so, and Bob is still on Broadcast',
  hers.mode === 'direct' && came && answeredAs === 'direct' && still.mode === 'broadcast', JSON.stringify([hers, came, answeredAs, still.mode]));
await chooseDelivery(A, 'direct');
const back = await deliveryState(A);
await backToThread(A);
await w.mark();
const again2 = `dd direct again ${TAG}`;
await say(A, again2);
const received2 = await B.waitFor(`document.body.innerText.includes(${JSON.stringify(again2)})`, 20000);
const quiet2 = await w.since();
ok('DD.12 Bob chooses Direct again: his next text reaches Alice once, marked Direct, and nothing of it reaches the radio or the third web client',
  back.mode === 'direct' && received2 && (await countText(B, again2)) === 1 && (await modeOfText(B, again2)) === 'direct' && quiet2.radio.length === 0 && quiet2.web[0].filter(t => isPki(t) || isWeb(t)).length === 0,
  JSON.stringify([back.mode, received2, quiet2]));
w.close();
for (const p of [A, B, C]) await p.close();
done();
