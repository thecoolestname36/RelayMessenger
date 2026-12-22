// DD: a DM between two web apps is Direct (docs/direct-delivery-plan.md). Bob (A, the relay admin) and Alice (B) hear each other on the web
// app and their DM is Direct by itself; a fake radio listening as a gateway does, and a third web client (Sam, a browser context of its own),
// are counted over the window, and a radio's DM sent as a control in the end is seen to arrive at both (a count that cannot move proves nothing).
// Then Alice goes away, Bob writes, and Bob's other device (a fresh browser with his key) syncs the text Alice has not saved yet (the server
// holds a DM's text only until both apps have it) with the mode on his own message; Alice comes back and gets it; a radio that holds Alice's
// key sends Bob a DM that is not shown; after Bob turns Direct off it is shown, his texts reach the radio and not Alice's app, they say "Not
// received", the switch stays off, and the text arrives once after the switch is on again and Resend.
import { open, sleep, ok, done, closeAll, radio, radioTry, openConversation, openCard, messageNode, approveRequest, deliveryState, toggleDirect, backToThread, keepHistory, say, thread, waitSynced, received } from './lib.mjs';
import { person, keyFile, watch, isPki, isWeb, dmTitles, openDm, goOffline, goOnline, TAG } from './direct.mjs';
import { A_URL, B_URL } from './lib.mjs';

await closeAll();
const A = await person(A_URL, 'Bob', 'BOB', { admin: true });
// Alice's name is new on every run: Bob is the admin, and what History kept of an earlier run's Alice would be found by name.
const B = await person(B_URL, `Alice ${TAG.slice(0, 4)}`, 'ALIC', { gate: true });
const C = await person(A_URL, 'Sam Field', 'SAMF', { context: true });
const [a, b] = [A.who, B.who];
const w = await watch(radio, [C]);
const countText = (p, t) => p.ev(`[...document.querySelectorAll('.conv-text')].filter(x => x.innerText.includes(${JSON.stringify(t)})).length`);

// They hear each other on the channel (a live packet from a proven web app), the first thing that shows a person on the web app.
await openConversation(A, 'LongFast'); await openConversation(B, 'LongFast');
await say(A, `dd hello ${TAG} from Bob`); await sleep(2500); await say(B, `dd hello ${TAG} from Alice`); await sleep(2500);

await messageNode(A, b.node);
const t0 = await thread(A);
const sw0 = await deliveryState(A);
ok('DD.1 Bob has heard Alice on the web app: the new DM is Direct (the icon and the name in the header, switch on, its note says radios are left out)',
  t0.modeIcon?.mode === 'direct' && t0.modeIcon.icon.includes('bi-arrow-left-right') && t0.placeholder === 'Type a message or send location' && /Direct/.test(t0.pill ?? '') && sw0.checked === true && sw0.mode === 'direct' && /Radios are left out/.test(sw0.text), JSON.stringify([t0.modeIcon, t0.placeholder, t0.pill, sw0]));
await backToThread(A);
await keepHistory(A, 'Keep history'); // Bob is the admin: History keeps this conversation, for the device of the end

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
const titled = await A2.ev(`[...document.querySelectorAll('.conv-card')].some(c => c.querySelector('.conv-title')?.textContent.trim() === ${JSON.stringify(b.long)})`);
await openDm(A2, B);
await A2.waitFor(`document.body.innerText.includes(${JSON.stringify(held)})`, 20000);
const t2 = await thread(A2);
ok('DD.7 a fresh device with Bob\'s key syncs the text Alice has not saved yet (held for her), and his own message there is a Direct one', t2.texts.some(x => x.includes(held)) && t2.status.length >= 1 && t2.status.every(s => s.mode === 'direct'), JSON.stringify(t2));
ok('DD.7b and the conversation is titled with the other person\'s name, not Bob\'s own', titled);
await A2.close();
await goOnline(B);
await openDm(B, A);
ok('DD.7c Alice comes back online and gets the text from History', await B.waitFor(`document.body.innerText.includes(${JSON.stringify(held)})`, 60000));

// ---- Alice's key on a radio ----
await openDm(A, B);
const keyB = keyFile(B, `alice-${TAG}`);
radio('dm', 'canon', 'x', a.node.slice(1), a.pub, `dd radio one ${TAG}`, '--keyfile', keyB);
await sleep(6000);
const ignored = !(await A.text()).includes(`dd radio one ${TAG}`);
ok('DD.8 while the DM is Direct, a radio\'s DM from the same person is not shown (and the DM stays Direct)', ignored && (await deliveryState(A)).mode === 'direct');
await backToThread(A);

// ---- Direct off ----
const on = await deliveryState(A);
await toggleDirect(A);
const off = await deliveryState(A);
ok('DD.9 the settings page names the mode the next message gets: the radio note only while the switch is on',
  on.mode === 'direct' && /Radios are left out/.test(on.text) && off.mode === 'broadcast' && off.checked === false && !/Radios/.test(off.text) && /Broadcast/.test(off.text), JSON.stringify([on, off]));
await backToThread(A);
radio('dm', 'canon', 'x', a.node.slice(1), a.pub, `dd radio two ${TAG}`, '--keyfile', keyB);
ok('DD.10 with Direct off, the radio\'s DM is shown', await A.waitFor(`document.body.innerText.includes('dd radio two ${TAG}')`, 20000));
await openDm(B, A);
await w.mark();
const lost = `dd lost ${TAG}`;
await say(A, lost);
const sent = await thread(A);
const notReceived = await A.waitFor(`[...document.querySelectorAll('[data-testid=conv-status]')].some(b => /Not received/.test(b.innerText))`, 30000);
const reached = await w.since();
ok('DD.11 his text goes out as Broadcast (as every DM did before Direct): the radio and the third web client get the packet; it is not shown in Alice\'s app, and his bubble says "Not received"',
  reached.radio.filter(isPki).length === 1 && reached.web[0].filter(isPki).length === 1 && (await countText(B, lost)) === 0 && notReceived && sent.status.some(s => s.mode === 'broadcast'), JSON.stringify([reached.radio.filter(isPki).length, reached.web[0].filter(isPki).length, notReceived, sent.status]));
ok('DD.12 the switch is still off', (await deliveryState(A)).checked === false);
await toggleDirect(A); await backToThread(A);
await A.ev(`[...document.querySelectorAll('[data-testid=conv-status]')].find(b => /Not received/.test(b.innerText))?.click(); true`); await sleep(700);
const dialog = await A.ev(`document.querySelector('.app-modal')?.innerText ?? ''`);
await A.clickExact('.app-modal button', 'Resend'); await sleep(4000);
const after = await thread(A);
ok('DD.13 with the switch on again, Resend sends it Direct in the same bubble: Alice shows it once, and the bubble is a Direct one',
  /dropped this message/.test(dialog) && (await countText(B, lost)) === 1 && (await countText(A, lost)) === 1 && after.status.every(s => s.mode === 'direct'), JSON.stringify([dialog, after.status]));
w.close();
for (const p of [A, B, C]) await p.close();
done();
