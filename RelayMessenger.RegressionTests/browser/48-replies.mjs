// RP: replies (docs/reactions-plan.md), as Meshtastic sends them: a text with the reply_id of the message it answers. Ann and Ben are two
// web apps on LongFast (on Broadcast); Ben swipes Ann's message to the right with a finger (as in the Meshtastic Android app) and answers it. Then the
// selection bar's Reply (mouse and keyboard), and a Direct DM, where the id goes inside the seal and nothing reaches a radio.
import { writeFileSync } from 'node:fs';
import { sleep, ok, done, closeAll, radio, openConversation, messageNode, approveRequest, say, A_URL, B_URL, RUN } from './lib.mjs';
import { person, watch, openDm, TAG, isPki } from './direct.mjs';

const bubble = t => `[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(t)})`;
const quoteOf = (p, t) => p.ev(`${bubble(t)}?.querySelector('[data-testid=conv-quote]')?.innerText ?? null`);
const replying = p => p.ev(`document.querySelector('[data-testid=conv-replying]')?.innerText ?? null`);
const rightClick = (p, t) => p.ev(`(() => { const b = ${bubble(t)}; if (!b) return false; b.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2 })); return true; })()`);
const typeAndSend = async (p, text) => {
  await p.ev(`(() => { const f = document.querySelector('.conv-composer textarea'); f.focus();
    Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(f, ${JSON.stringify(text)}); f.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
  await sleep(300);
  await p.ev(`document.querySelector('.conv-send').click(); true`);
  await sleep(800);
};
/** A finger drag across the bubble with text `t`, `dx` pixels to the right (negative: to the left), in steps as a finger moves. */
const drag = async (p, t, dx) => {
  const r = await p.ev(`(() => { const b = ${bubble(t)}; b.scrollIntoView({ block: 'center' }); const r = b.getBoundingClientRect(); return { x: r.left + 20, y: r.top + r.height / 2 }; })()`);
  await p.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x: r.x, y: r.y }] });
  for (let i = 1; i <= 8; i++) { await p.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: [{ x: r.x + dx * i / 8, y: r.y }] }); await sleep(30); }
  await p.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
  await sleep(700);
};

await closeAll();
const A = await person(A_URL, `Ann ${TAG.slice(0, 4)}`, 'ANN');
const B = await person(B_URL, `Ben ${TAG.slice(0, 4)}`, 'BEN');
for (const p of [A, B]) await openConversation(p, 'LongFast');

const t1 = `rp summit ${TAG}`;
await say(A, t1);
await B.waitFor(`!!${bubble(t1)}`, 15000);
await B.send('Emulation.setTouchEmulationEnabled', { enabled: true, maxTouchPoints: 1 });

await drag(B, t1, 30);
const short = await replying(B);
await drag(B, t1, -120);
const left = await replying(B);
ok('RP.1 a short drag, or one to the left, does not start a reply', short === null && left === null, JSON.stringify([short, left]));

await drag(B, t1, 110);
const bar = await replying(B);
const focused = await B.ev(`document.activeElement === document.querySelector('.conv-composer textarea')`);
writeFileSync(`${RUN}/rp-replying.png`, Buffer.from((await B.send('Page.captureScreenshot', { format: 'png' })).data, 'base64'));
ok('RP.2 swiping a message to the right shows "Replying to <name>" and its text above the field, and the field takes the focus',
  bar !== null && bar.includes(`Replying to ${A.who.long}`) && bar.includes(t1) && focused, JSON.stringify([bar, focused]));

const r1 = `rp on my way ${TAG}`;
await typeAndSend(B, r1);
const barGone = await replying(B) === null;
const ownQuote = await quoteOf(B, r1);
await A.waitFor(`!!${bubble(r1)}`, 15000);
const theirQuote = await quoteOf(A, r1);
ok('RP.3 the reply goes out with the message it answers: both apps show it quoted above the reply, and the bar goes',
  barGone && ownQuote?.includes(t1) && theirQuote?.includes(t1) && theirQuote.includes('You'), JSON.stringify([barGone, ownQuote, theirQuote]));
await B.send('Emulation.setTouchEmulationEnabled', { enabled: false });

// Mouse and keyboard: right-click selects, Reply in the selection bar.
await rightClick(A, r1);
await sleep(500);
await A.ev(`document.querySelector('[data-testid=msg-reply]').click(); true`);
await sleep(600);
const aBar = await replying(A);
const selGone = await A.ev(`!document.querySelector('[data-testid=msg-selbar]')`);
await A.ev(`document.querySelector('[data-testid=conv-reply-cancel]').click(); true`);
await sleep(400);
const cancelled = await replying(A) === null;
await rightClick(A, r1);
await sleep(400);
await A.ev(`document.querySelector('[data-testid=msg-reply]').click(); true`);
await sleep(400);
await A.ev(`document.querySelector('.conv-composer textarea').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); true`);
await sleep(400);
const escaped = await replying(A) === null;
ok('RP.4 Reply in the selection bar does the same (and ends the selection); ✕ or Escape cancels it',
  aBar?.includes(`Replying to ${B.who.long}`) && selGone && cancelled && escaped, JSON.stringify([aBar, selGone, cancelled, escaped]));

// A radio sees an ordinary text: the fake radio answers Ben's reply the same way, and Ann's app quotes Ben's reply above it.
const id = await B.ev(`${bubble(r1)}?.dataset.g.split(':')[2] ?? null`);
const r2 = `rp radio answer ${TAG}`;
radio('text', 'canon', `rp-radio-${TAG}`, r2, '--reply', id);
await A.waitFor(`!!${bubble(r2)}`, 15000);
const radioQuote = await quoteOf(A, r2);
ok('RP.5 the reply\'s own id is one a radio can answer: a radio\'s reply to it is quoted with it', radioQuote?.includes(r1), String(radioQuote));

// ---- a Direct DM: the id goes inside the seal, on web/1/dm/text, and nothing reaches a radio ----
await messageNode(A, B.who.node);
const dm = `rp dm ${TAG}`;
await say(A, dm);
await openDm(B, A);
await approveRequest(B);
await B.waitFor(`!!${bubble(dm)}`, 15000);
const w = await watch(radio, [A, B]);
await w.mark();
await rightClick(B, dm);
await sleep(500);
await B.ev(`document.querySelector('[data-testid=msg-reply]').click(); true`);
await sleep(500);
const dmReply = `rp dm answer ${TAG}`;
await typeAndSend(B, dmReply);
await A.waitFor(`!!${bubble(dmReply)}`, 15000);
const dmQuote = await quoteOf(A, dmReply);
const seen = await w.since();
w.close();
ok('RP.6 a reply in a Direct DM reaches the other app on web/1/dm/text, quoted, and nothing of it reaches the radio',
  dmQuote?.includes(dm) && seen.radio.filter(isPki).length === 0 && seen.web[0].some(t => t.startsWith('web/1/dm/text/')), JSON.stringify([dmQuote, seen]));

done();
