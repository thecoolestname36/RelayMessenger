// DC: a DM says whether the other device has it (docs/dm-confirmation-plan.md, docs/conversation-modes-plan.md §4.3). Bob (the relay admin) and Alice are two web apps whose DM is Direct;
// Sam is a third (a browser context of its own) who writes to Bob without an introduction. A fake radio listening as a gateway does is counted over
// the whole web-app half, and a channel text sent after it is seen to arrive (a count that cannot move proves nothing). Then a fake radio that holds a
// key and answers as firmware does (`dmwait`: acknowledges, stays silent, or says it has no key).
import { open, sleep, ok, done, closeAll, radio, radioKey, radioListen, openConversation, messageNode, approveRequest, denyRequest, deliveryState, chooseDelivery, backToThread, askHistory, say, thread, waitSynced, A_URL, B_URL } from './lib.mjs';
import { person, watch, openDm, TAG } from './direct.mjs';

const DELIVERED = 'Delivered to recipient', RELAYED = 'Relayed, not confirmed by recipient', NOT_RECEIVED = 'Not received';
const PERSON_CHECK = 'bi-person-check-fill', CLOUD_CHECK = 'bi-cloud-check-fill', EXCLAMATION = 'bi-exclamation-circle-fill';
/** The own bubble with this text: its status words and the classes of its icon (null when there is no such bubble). */
const bubbleOf = t => `(() => { const b = [...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(t)});
  const s = b?.querySelector('[data-testid=conv-status]'); return b ? { words: s?.innerText.trim() ?? null, icon: s?.querySelector('i')?.className ?? '' } : null; })()`;
const statusOf = (p, t) => p.ev(bubbleOf(t));
const waitStatus = (p, t, words, ms = 20000) => p.waitFor(`${bubbleOf(t)}?.words === ${JSON.stringify(words)}`, ms);
const bubbles = (p, t) => p.ev(`[...document.querySelectorAll('.conv-text')].filter(x => x.textContent === ${JSON.stringify(t)}).length`);
const draft = p => p.ev(`document.querySelector('.conv-composer textarea')?.value ?? null`);
const type = (p, text) => p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(text)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
const openStatus = async (p, t) => { await p.ev(`[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(t)}).querySelector('[data-testid=conv-status]').click(); true`); await sleep(700); return p.ev(`document.querySelector('.app-modal')?.innerText ?? ''`); };
/** Opens the card whose title is `title` (the channel's card holds the others' texts, so a name inside a card is not enough). */
async function openTitled(p, title) {
  await p.ev(`document.querySelector('.conv-thread .conv-back')?.offsetParent && document.querySelector('.conv-thread .conv-back').click()`);
  await p.tab('Conversations');
  const found = await p.waitFor(`[...document.querySelectorAll('.conv-card .conv-title')].some(t => t.textContent.trim() === ${JSON.stringify(title)})`, 20000);
  await p.ev(`[...document.querySelectorAll('.conv-card')].find(c => c.querySelector('.conv-title')?.textContent.trim() === ${JSON.stringify(title)})?.click(); true`);
  await p.waitFor(`!!document.querySelector('.conv-thread .conv-header, .conv-thread .conv-composer')`, 10000);
  await sleep(1000);
  return found;
}
const icon = (s, name) => !!s && s.icon.split(' ').includes(name);

await closeAll();
// Bob and Alice keep their storage in the shared profile of their origin (below), and the app keeps who is approved in IndexedDB, which a script run
// before this one on the same origin (or this one, run again) left behind: both origins start empty.
for (const url of [A_URL, B_URL]) { const t = await open(url, { app: false, seed: false }); await t.send('Storage.clearDataForOrigin', { origin: new URL(url).origin, storageTypes: 'all' }); await t.close(); }
// Bob and Alice keep their storage in the shared profile of their origin, so a tab opened again later is the same person.
const A = await person(A_URL, 'Bob', 'BOB', { admin: true, context: false });
const B = await person(B_URL, `Alice ${TAG.slice(0, 4)}`, 'ALIC', { context: false });
const C = await person(A_URL, 'Sam Field', 'SAMF', { context: true });
const [a, b, c] = [A.who, B.who, C.who];
let tabA = A, tabB = B; // the tabs now open for Bob and Alice

// They hear each other on the channel (a live packet from a proven web app), which makes their DMs Direct.
for (const p of [A, B, C]) await openConversation(p, 'LongFast');
await say(A, `dc hello ${TAG} from Bob`); await sleep(2500); await say(B, `dc hello ${TAG} from Alice`); await sleep(2500); await say(C, `dc hello ${TAG} from Sam`); await sleep(2500);
const w = await watch(radio, []);

// ---- a request: not confirmed while it waits, and after Deny still not ----
await messageNode(A, b.node);
const first = `dc first ${TAG}`;
await w.mark();
await say(A, first);
const asked = await openTitled(B, a.long);
const rq = await thread(B);
await sleep(3000);
const waiting = await statusOf(A, first);
ok('DC.1 a first text to someone new is a request on her side, and Bob\'s line stays "Relayed, not confirmed by recipient" while it waits',
  asked && rq.request && rq.texts.some(x => x.includes(first)) && waiting?.words === RELAYED && icon(waiting, CLOUD_CHECK), JSON.stringify([rq.request, waiting]));
await approveRequest(B);
ok('DC.2 Alice approves: Bob\'s line says "Delivered to recipient", with the person icon', await waitStatus(A, first, DELIVERED, 15000) && icon(await statusOf(A, first), PERSON_CHECK), JSON.stringify(await statusOf(A, first)));

await messageNode(C, a.node);
const stranger = `dc stranger ${TAG}`;
await say(C, stranger);
await openTitled(A, c.long);
const askedThread = await thread(A), asked2 = askedThread.request;
await sleep(3000);
const beforeDeny = await statusOf(C, stranger);
await denyRequest(A);
await sleep(4000);
const afterDeny = await statusOf(C, stranger);
ok('DC.3 Sam\'s text to Bob is a request: not confirmed while it waits, and after Bob denies it the line still says "Relayed, not confirmed by recipient"',
  asked2 && beforeDeny?.words === RELAYED && afterDeny?.words === RELAYED && icon(afterDeny, CLOUD_CHECK), JSON.stringify([askedThread, beforeDeny, afterDeny]));

// ---- two web apps, live ----
await openDm(A, B); await openDm(B, A);
const stored = await askHistory(A); // Bob is the admin: History stores the conversation from here on, with its confirmations
const live = `dc live ${TAG}`;
await say(A, live);
const liveOk = await waitStatus(A, live, DELIVERED, 15000), liveStatus = await statusOf(A, live);
await tabA.send('Page.reload'); await tabA.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(5000);
await openDm(A, B);
const reloaded = await statusOf(A, live);
ok('DC.4 a Direct text between two open apps ends as "Delivered to recipient" with the person icon, and still so after a reload',
  liveOk && icon(liveStatus, PERSON_CHECK) && reloaded?.words === DELIVERED && icon(reloaded, PERSON_CHECK), JSON.stringify([liveStatus, reloaded]));

// ---- the other app closed ----
await tabB.close(); await sleep(2000);
const away = `dc away ${TAG}`;
await say(A, away);
await sleep(6000);
const unconfirmed = await statusOf(A, away);
ok('DC.5 the other app is closed: Bob\'s line stays "Relayed, not confirmed by recipient"', unconfirmed?.words === RELAYED && icon(unconfirmed, CLOUD_CHECK), JSON.stringify(unconfirmed));
tabB = await person(B_URL, b.long, b.short, { context: false });
await waitSynced(tabB, 60000);
await openDm(tabB, A);
const got = await tabB.waitFor(`document.body.innerText.includes(${JSON.stringify(away)})`, 20000);
ok('DC.6 Alice opens her app, the history is approved: she gets the text and Bob\'s line turns "Delivered to recipient"', stored === 'approved' && got && await waitStatus(A, away, DELIVERED, 20000), JSON.stringify(await statusOf(A, away)));

// ---- the sender closed when the confirmation came ----
await tabB.close(); await sleep(2000);
const both = `dc both away ${TAG}`;
await say(A, both);
await sleep(5000); // History has the text before Bob goes
await tabA.close(); await sleep(2000);
tabB = await person(B_URL, b.long, b.short, { context: false });
await waitSynced(tabB, 60000);
await openDm(tabB, A);
const got2 = await tabB.waitFor(`document.body.innerText.includes(${JSON.stringify(both)})`, 20000);
await sleep(5000); // her confirmation is stored for Bob
tabA = await person(A_URL, a.long, a.short, { admin: true, context: false });
await waitSynced(tabA, 60000);
await openDm(tabA, B);
const late = await waitStatus(tabA, both, DELIVERED, 20000);
ok('DC.7 Bob was away when Alice\'s confirmation came: after he opens his app it comes with history and his line says "Delivered to recipient"', got2 && late, JSON.stringify(await statusOf(tabA, both)));

// ---- the mode's icon in the settings pill ----
await openDm(tabA, B);
const mode0 = await thread(tabA);
await type(tabA, `dc half written ${TAG}`);
await tabA.ev(`document.querySelector('[data-testid=direct-settings-button]').click(); true`);
const settings = await tabA.waitFor(`!!document.querySelector('[data-testid=direct-mode]')`, 10000);
await chooseDelivery(tabA, 'broadcast');
await backToThread(tabA);
const mode1 = await thread(tabA);
const kept = await draft(tabA);
await tabA.ev(`document.querySelector('[data-testid=direct-settings-button]').click(); true`);
await tabA.waitFor(`!!document.querySelector('[data-testid=direct-mode]')`, 10000);
await chooseDelivery(tabA, 'direct');
await backToThread(tabA);
const mode2 = await thread(tabA);
ok('DC.8 the settings pill shows the DM\'s mode (two arrows for Direct) and its label names it; the text field has no icon and says "Type a message or send location"',
  mode0.modeIcon?.mode === 'direct' && mode0.modeIcon.icon.includes('bi-arrow-left-right') && /· Direct/.test(mode0.pill ?? '') && !mode0.fieldIcon && mode0.placeholder === 'Type a message or send location', JSON.stringify([mode0.modeIcon, mode0.pill, mode0.fieldIcon, mode0.placeholder]));
ok('DC.9 a tap on the pill opens the DM\'s settings, where the choice is; on Broadcast the pill shows radio waves and says Broadcast, and the half-written text is still in the field',
  settings && mode1.modeIcon?.mode === 'broadcast' && mode1.modeIcon.icon.includes('bi-broadcast') && /· Broadcast/.test(mode1.pill ?? '') && kept === `dc half written ${TAG}`, JSON.stringify([settings, mode1.modeIcon, mode1.pill, kept]));
ok('DC.10 on Direct again the icon is Direct, and the text is still there', mode2.modeIcon?.mode === 'direct' && await draft(tabA) === `dc half written ${TAG}`, JSON.stringify([mode2.modeIcon, await draft(tabA)]));
await type(tabA, '');
await openConversation(tabA, 'LongFast');
const channel = await thread(tabA);
const channelPill = await tabA.ev(`(() => { const b = document.querySelector('.conv-thread [data-testid=channel-settings-button]'); return b ? { mode: b.dataset.mode, icon: b.querySelector('.mode-icon')?.className ?? '' } : null; })()`);
ok('DC.11 a channel\'s pill shows how the channel sends, not a DM\'s mode, and a thread that holds a request has no pill and no text field at all',
  channel.modeIcon === null && channel.placeholder !== null && channelPill?.mode === 'broadcast' && channelPill.icon.includes('bi-broadcast') && rq.modeIcon === null && rq.placeholder === null, JSON.stringify([channel.modeIcon, channelPill, rq.modeIcon, rq.placeholder]));

// ---- nothing of a Direct confirmation reaches a radio ----
const quiet = await w.since();
await w.mark();
radio('text', 'canon', `dc-control-${TAG}`, `dc control ${TAG}`);
const seen = await w.since();
ok('DC.12 over everything above (requests, confirmations live and from history, the icon) the fake radio received nothing at all; as a control, a channel text sent after it is seen to arrive',
  quiet.radio.length === 0 && seen.radio.length === 1, `before ${JSON.stringify(quiet.radio)}, control ${seen.radio.length}`);
w.close();

// ---- a radio that answers ----
const R = `dc-radio-${TAG}`, name = `Ridge ${TAG.slice(0, 4)}`, key = radioKey(R);
radio('nodeinfo', 'canon', R, name);
await sleep(1500);
await messageNode(tabA, key.node);
const sw = await deliveryState(tabA);
await backToThread(tabA);

const ack = `dc radio ack ${TAG}`;
let radioLog = radioListen('canon', R, a.pub, 'ack', '--await', '14');
await radioLog.ready;
await say(tabA, ack);
const radioDelivered = await waitStatus(tabA, ack, DELIVERED, 12000);
let out = await radioLog.done;
ok('DC.13 a radio that acknowledges: the DM asked for it (want_ack), Bob\'s line says "Delivered to recipient", and the radio\'s own acknowledgment was answered once, at hop limit 0',
  sw.mode === 'broadcast' && radioDelivered && out.some(l => /^dm from .* want_ack true /.test(l)) && out.filter(l => l.startsWith('ack ')).length === 1 && /^ack None of packet \d+ hops 0$/.test(out.find(l => l.startsWith('ack ')) ?? '') && out.at(-1) === '1 dms, 1 acks, 0 nodeinfos',
  JSON.stringify([sw.mode, radioDelivered, out]));

const quietText = `dc radio silent ${TAG}`;
radioLog = radioListen('canon', R, a.pub, 'silent', '--await', '12');
await radioLog.ready;
await say(tabA, quietText);
await sleep(9000);
const silent = await statusOf(tabA, quietText);
out = await radioLog.done;
ok('DC.14 a radio that says nothing: the radio got the DM with want_ack, and Bob\'s line stays "Relayed, not confirmed by recipient"',
  out.some(l => /^dm from .* want_ack true /.test(l)) && silent?.words === RELAYED && icon(silent, 'bi-broadcast') && out.at(-1) === '1 dms, 0 acks, 0 nodeinfos', JSON.stringify([silent, out]));

const lost = `dc radio nokey ${TAG}`;
radioLog = radioListen('canon', R, a.pub, 'nokey,ack', '--await', '30');
await radioLog.ready;
await say(tabA, lost);
const refused = await waitStatus(tabA, lost, NOT_RECEIVED, 15000);
const refusedIcon = icon(await statusOf(tabA, lost), EXCLAMATION);
const dialog = await openStatus(tabA, lost);
ok('DC.15 a radio that has no key for Bob: the line says "Not received" with the exclamation mark, and the dialog names the reason',
  refused && refusedIcon && dialog.includes(`${name} does not have your key yet.`), JSON.stringify([refused, refusedIcon, dialog]));
await tabA.clickText('.app-modal button', 'Resend');
const resent = await waitStatus(tabA, lost, DELIVERED, 15000);
ok('DC.16 Resend, now that the radio has Bob\'s key: the same bubble says "Delivered to recipient"', resent && (await bubbles(tabA, lost)) === 1, `${resent} ${await bubbles(tabA, lost)}`);
out = await radioLog.done;
const dmLines = out.filter(l => l.startsWith('dm from'));
ok('DC.17 the radio got the DM twice with want_ack (a new id for the resend), one NodeInfo from Bob, and one acknowledgment, of its own acknowledgment and not of its error, at hop limit 0',
  dmLines.length === 2 && dmLines.every(l => /want_ack true/.test(l)) && new Set(dmLines.map(l => l.match(/ id (\d+)/)[1])).size === 2 &&
  out.filter(l => l.startsWith('nodeinfo ')).length === 1 && out.filter(l => l.startsWith('ack ')).length === 1 && out.filter(l => l.startsWith('ack ')).every(l => /hops 0$/.test(l)), JSON.stringify(out));

for (const p of [tabA, tabB, C]) await p.close();
done();
