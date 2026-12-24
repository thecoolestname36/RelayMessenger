// SC: a message counts as sent only when the relay confirmed it. Both users broadcast in LongFast. The page's WebSocket to the relay is wrapped: "dead" = nothing
// goes in or out and nothing says so (the signal died); "deaf" = what the app sends arrives, the answers do not.
import { open, sleep, ok, done, closeAll, openConversation, A_URL, B_URL, RUN, channelsInit, LONGFAST } from './lib.mjs';
import { writeFileSync } from 'node:fs';

const NET = `(() => {
  const Real = window.WebSocket, sockets = [];
  window.__net = { refuse: false };
  window.__fail = how => sockets.forEach(s => { if (s.readyState <= 1) s.how = how; });
  window.WebSocket = class extends Real {
    constructor(url, protocols) {
      const relay = String(url).includes(':5000/msh');
      super(relay && window.__net.refuse ? 'ws://127.0.0.1:1/msh' : url, protocols);
      if (!String(url).includes(':5000/msh')) return;
      sockets.push(this);
      for (const type of ['message', 'close', 'error']) this.addEventListener(type, e => { if (this.how) e.stopImmediatePropagation(); });
    }
    send(data) { if (this.how !== 'dead') super.send(data); }
  };
})();`;
const TAG = Date.now().toString(36);
const UP = `['Connected','Loading history'].includes(document.querySelector('.conn-glyph')?.title)`;
const texts = t => `[...document.querySelectorAll('.conv-text')].filter(e => e.textContent === ${JSON.stringify(t)})`;
const status = t => `(${texts(t)}[0]?.closest('.conv-bubble').querySelector('[data-testid=conv-status]')?.dataset.status ?? '')`;
const label = t => `(${texts(t)}[0]?.closest('.conv-bubble').querySelector('.conv-status-btn')?.innerText.trim() ?? '')`;
const times = (p, t) => p.ev(`${texts(t)}.length`);
async function send(p, t) {
  await p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(t)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
  await p.waitFor(`document.querySelector('.conv-send')?.disabled === false`, 5000);
  await p.ev(`document.querySelector('.conv-send').click(); true`);
}

await closeAll();
const LF = channelsInit([LONGFAST], { always: true });
const B = await open(B_URL, { init: LF }), A = await open(A_URL, { init: LF + NET });
for (const p of [A, B]) { await p.waitFor(UP, 30000); await openConversation(p, 'LongFast'); }
const plain = `sc plain ${TAG}`, dead = `sc dead ${TAG}`, deaf = `sc deaf ${TAG}`;
const SENT = t => `${status(t)} === 'Delivered'`;

await send(A, plain);
ok('SC.1 on a good link a message is confirmed at once, says "Delivered to relay", and the other user has it', await A.waitFor(SENT(plain), 8000) && (await A.ev(label(plain))) === 'Delivered to relay' && await B.waitFor(`${texts(plain)}.length === 1`, 8000), await A.ev(status(plain)));

await sleep(3000);
await A.ev(`window.__fail('dead'); true`);
await send(A, dead);
await sleep(3000);
const waiting = await A.ev(status(dead));
ok('SC.2 the link died unnoticed: a message sent into it says "Sending...", not that it was delivered', waiting === 'Sending' && (await A.ev(label(dead))) === 'Sending...', waiting);
let t0 = Date.now();
const deadSent = await A.waitFor(SENT(dead), 15000), took = ((Date.now() - t0) / 1000).toFixed(1);
ok('SC.3 within seconds the app replaces the link by itself and sends it: the other user gets it, once', deadSent && await B.waitFor(`${texts(dead)}.length === 1`, 8000), `sent ${deadSent} after ${took} s; B has ${await times(B, dead)}`);

await sleep(3000);
await A.ev(`window.__fail('deaf'); true`);
await send(A, deaf);
const arrived = await B.waitFor(`${texts(deaf)}.length === 1`, 8000), unsure = await A.ev(status(deaf));
ok('SC.4 the relay got the message but its confirmation is lost: the message still waits', arrived && unsure === 'Sending', JSON.stringify({ arrived, unsure }));
t0 = Date.now();
const deafSent = await A.waitFor(SENT(deaf), 60000);
await sleep(2000);
ok('SC.5 sent again and confirmed; both users have every message once', deafSent && (await Promise.all([A, B].flatMap(p => [plain, dead, deaf].map(t => times(p, t))))).every(n => n === 1),
  `after ${((Date.now() - t0) / 1000).toFixed(1)} s`);

// The link dies and the relay cannot be reached either: three tries or 30 seconds, then only the user sends it again.
await sleep(3000);
const lost = `sc lost ${TAG}`;
await A.ev(`window.__net.refuse = true; window.__fail('dead'); true`);
await send(A, lost);
t0 = Date.now();
const failed = await A.waitFor(`${status(lost)} === 'Failed'`, 50000), failedAfter = (Date.now() - t0) / 1000;
ok('SC.6 a message that cannot get through says "Failed to deliver to relay" after about 30 s', failed && failedAfter > 20 && failedAfter < 40 && (await A.ev(label(lost))) === 'Failed to deliver to relay', `after ${failedAfter.toFixed(1)} s`);
await A.ev(`window.__net.refuse = false; window.dispatchEvent(new Event('online')); true`);
await A.waitFor(UP, 30000); await sleep(5000);
ok('SC.7 it does not go out by itself once the relay is back', (await times(B, lost)) === 0 && await A.ev(status(lost)) === 'Failed');
await A.send('Page.captureScreenshot', { format: 'png' }).then(r => writeFileSync(`${RUN}/send-status.png`, Buffer.from(r.data, 'base64')));
await A.ev(`${texts(lost)}[0].closest('.conv-bubble').querySelector('.conv-status-btn').click(); true`); await sleep(600);
const dialog = await A.ev(`document.querySelector('.app-modal')?.innerText ?? ''`);
await A.clickText('.app-modal button', 'Resend');
ok('SC.8 tapping the status opens the dialog, and Resend sends it', /Failed to deliver to relay/.test(dialog) && await A.waitFor(SENT(lost), 10000) && await B.waitFor(`${texts(lost)}.length === 1`, 8000), dialog.replace(/\n/g, ' | '));

// The relay got it but could never say so: failed here, though it arrived. Resending it must not show it twice.
await sleep(3000);
const unsure2 = `sc unsure ${TAG}`;
await A.ev(`window.__net.refuse = true; window.__fail('deaf'); true`);
await send(A, unsure2);
const there = await B.waitFor(`${texts(unsure2)}.length === 1`, 8000), gaveUp = await A.waitFor(`${status(unsure2)} === 'Failed'`, 50000);
await A.ev(`window.__net.refuse = false; window.dispatchEvent(new Event('online')); true`);
await A.waitFor(UP, 30000);
const byHistory = await A.waitFor(SENT(unsure2), 8000); // where the channel's history is stored our own copy comes back
if (!byHistory) { await A.ev(`${texts(unsure2)}[0].closest('.conv-bubble').querySelector('.conv-status-btn').click(); true`); await sleep(600); await A.clickText('.app-modal button', 'Resend'); }
ok('SC.9 one that arrived unconfirmed ends as delivered (its copy in the history, or Resend), shown once on both sides', there && gaveUp && await A.waitFor(SENT(unsure2), 10000) && (await times(A, unsure2)) === 1 && (await times(B, unsure2)) === 1,
  JSON.stringify({ there, gaveUp, byHistory }));
done();
