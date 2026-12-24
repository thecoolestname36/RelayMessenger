// MO: how a channel is sent in (docs/conversation-modes-plan.md §4.2), on a relay alone. Two new users keep the channel the app starts
// with: it is Direct, they talk in it and nothing of theirs is on msh/, where a fake radio listens as a gateway does. A radio writes there:
// shown as "Broadcast", with the line that radios do not get what is written. One of the two then chooses Broadcast: a text reaches the
// radio and the other web app once and nothing of it goes on web/, while the other, still on Direct, is read by both. Last, two channels
// with one key and two names are two channels.
import crypto from 'node:crypto';
import { named, identity, sleep, ok, done, closeAll, say, openCard, setSending, received, radio, directChannel, directConversation, channelListen, RX_INIT, A_URL, B_URL } from './lib.mjs';
import { listen, openDefaultKey } from './keyless-radio.mjs';

const TAG = crypto.randomBytes(2).toString('hex');
const J = JSON.stringify;
const num = node => parseInt(node.slice(1), 16);
const has = (p, t, ms = 20000) => p.waitFor(`[...document.querySelectorAll('.conv-text')].some(e => e.textContent === ${J(t)})`, ms);
const count = (p, t) => p.ev(`[...document.querySelectorAll('.conv-text')].filter(e => e.textContent === ${J(t)}).length`);
/** A message's own status line, or the line that says which way another's text came. */
const bubble = (p, t) => p.ev(`(() => { const b = [...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${J(t)});
  const s = b?.querySelector('[data-testid=conv-status]'), m = b?.querySelector('[data-testid=msg-mode]');
  return b ? { mode: (s ?? m)?.dataset.mode ?? null, words: (s ?? m)?.innerText.trim() ?? '' } : null; })()`);
const radiosLine = p => p.ev(`(() => { const r = document.querySelector('[data-testid=conv-radios]');
  return r ? { words: r.querySelector('.conv-notice-text').innerText.trim(), ask: r.querySelector('[data-testid=conv-radios-ask]')?.textContent.trim() ?? null } : null; })()`);
const card = (p, name) => p.ev(`(() => { const c = [...document.querySelectorAll('.conv-card')].find(c => c.querySelector('.conv-title')?.textContent.trim() === ${J(name)});
  return c ? { kind: c.dataset.kind, mode: c.querySelector('[data-testid=conv-card-mode]')?.textContent.trim(), number: c.querySelector('[data-testid=conv-tile-number] b')?.textContent ?? null } : null; })()`);
async function user(url, long, short) {
  const p = await named(url, long, short, { seed: false, context: true, init: RX_INIT });
  p.node = (await identity(p)).node;
  await p.tab('Conversations');
  return p;
}

await closeAll();
const A = await user(A_URL, `Mo A ${TAG}`, 'MOA');
const B = await user(B_URL, `Mo B ${TAG}`, 'MOB');
let c = await card(A, 'Default');
ok('MO.1 a new user starts with the channel "Default", on Direct and without a number', c?.kind === 'channel' && c.mode === 'Direct' && c.number === null, J(c));

const air = await listen();
/** What the listening radio got from a person's node. */
const from = p => air.heard().filter(h => h.from === num(p.node));
await openCard(A, 'Default');
await openCard(B, 'Default');
const t1 = `mo one ${TAG}`, t2 = `mo two ${TAG}`;
await say(A, t1);
const g1 = await has(B, t1);
await say(B, t2);
const g2 = await has(A, t2);
const s1 = await bubble(A, t1), r1 = await bubble(B, t1);
ok('MO.2 the two talk in it Direct: "Relayed" on the sender\'s side, "Direct" on the reader\'s', g1 && g2 && s1?.mode === 'direct' && s1.words === 'Relayed' && r1?.mode === 'direct' && r1.words === 'Direct', J([s1, r1]));
await sleep(1500);
ok('MO.3 and no radio hears them: nothing of either is on msh/', from(A).length === 0 && from(B).length === 0, J([...from(A), ...from(B)].map(h => h.topic)));

const radioText = `mo radio ${TAG}`, seed = `MO${TAG}`;
radio('nodeinfo', 'canon', seed, `Mo Radio ${TAG}`, '--channel', 'Default:AQ==');
const before = await radiosLine(A);
radio('text', 'canon', seed, radioText, '--channel', 'Default:AQ==');
const gr = await has(A, radioText);
const rb = await bubble(A, radioText), line = await radiosLine(A);
ok('MO.4 a radio writes in the Direct channel: it is shown, marked "Broadcast"', gr && rb?.mode === 'broadcast' && rb.words === 'Broadcast', J(rb));
ok('MO.5 then a line under the header says that radios do not get what is written, and offers Broadcast (a relay alone asks nobody)',
  before === null && line?.words === 'Radios do not get what you write.' && line.ask === 'Send on Broadcast', J([before, line]));
const places = await A.ev(`(() => { const y = s => document.querySelector(s)?.getBoundingClientRect(); const n = y('[data-testid=conv-radios]'); return n ? { under: n.top >= y('.conv-header').bottom - 1, over: n.bottom <= y('.conv-messages').top + 1 } : null; })()`);
await A.ev(`document.querySelector('[data-testid=conv-radios-dismiss]')?.click(); true`); await sleep(800);
const dismissed = await radiosLine(A);
await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(4000);
await openCard(A, 'Default');
const later = [await has(A, radioText), await radiosLine(A)];
ok('MO.5b it stands between the header and the messages; dismissed, it is gone, also after a reload', J(places) === J({ under: true, over: true }) && dismissed === null && later[0] && later[1] === null, J([places, dismissed, later]));

const chose = await setSending(B, 'Default', 'broadcast', { number: 2 });
await B.tab('Conversations');
await B.ev(`document.querySelector('.conv-thread .conv-back')?.offsetParent && document.querySelector('.conv-thread .conv-back').click(); true`);
await sleep(500);
c = await card(B, 'Default');
ok('MO.6 B chooses Broadcast and number 2: the channel has both at once', chose && c?.mode === 'Broadcast' && c.number === '2', J(c));
await openCard(B, 'Default');
const rxMark = (await received(A)).length, airMark = air.heard().length;
const t3 = `mo air ${TAG}`;
await say(B, t3);
const g3 = await has(A, t3);
await sleep(2000);
const sent = air.heard().slice(airMark).filter(h => h.from === num(B.node)).map(openDefaultKey).filter(d => d?.portnum === 1).map(d => d.payload.toString('utf8'));
ok('MO.7 B\'s text reaches the radio, once', J(sent) === J([t3]), J(sent));
const r3 = await bubble(A, t3), s3 = await bubble(B, t3);
ok('MO.8 and the other web app, once, marked "Broadcast"; B reads "Delivered to relay"', g3 && await count(A, t3) === 1 && r3?.mode === 'broadcast' && s3?.words === 'Delivered to relay', J([r3, s3]));
const onWeb = (await received(A)).slice(rxMark).filter(t => t.startsWith('web/1/ch/text/'));
ok('MO.9 nothing of it goes on web/', onWeb.length === 0, J(onWeb));

const t4 = `mo still direct ${TAG}`;
await say(A, t4);
const g4 = await has(B, t4);
const r4 = await bubble(B, t4);
ok('MO.10 A goes on sending Direct and B, on Broadcast, reads it: a member reads both ways', g4 && r4?.mode === 'direct', J(r4));
await sleep(1500);
ok('MO.11 nothing of A was ever on msh/', from(A).length === 0, J(from(A).map(h => h.topic)));
air.close();

// Two names on one key.
const one = `moa-${TAG}`, two = `mob-${TAG}`;
const twins = J(J([directChannel('Default', 'AQ=='), directChannel(one, 'AQ=='), directChannel(two, 'AQ==')]));
for (const p of [A, B]) {
  await p.ev(`localStorage.setItem('mesh_channels', ${twins}); true`);
  await p.send('Page.reload');
  await p.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000);
}
await sleep(5000);
ok('MO.12 one key and two names give two channel ids', directConversation(one, 'AQ==') !== directConversation(two, 'AQ=='), `${directConversation(one, 'AQ==')} ${directConversation(two, 'AQ==')}`);
const first = channelListen(one, 'AQ==', 10), second = channelListen(two, 'AQ==', 10);
await Promise.all([first.ready, second.ready]);
await openCard(A, one);
const t5 = `mo twin ${TAG}`;
await say(A, t5);
await openCard(B, one);
const inOne = await has(B, t5);
await openCard(B, two);
ok('MO.13 a text in the one reaches that channel\'s members only, not the other\'s', inOne && await count(B, t5) === 0);
const [l1, l2] = await Promise.all([first.done, second.done]);
ok('MO.14 as a member of each sees it: one message in the one, none in the other', l1.some(l => l.includes(`text ${t5}`)) && /^0 messages/.test(l2.at(-1)), J([l1.at(-1), l2.at(-1)]));

await A.close(); await B.close();
done();
