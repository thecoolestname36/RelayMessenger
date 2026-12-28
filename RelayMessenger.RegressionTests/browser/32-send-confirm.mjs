// SC: a message counts as sent only when the relay confirmed it, and it goes out once: without an answer it is "Unconfirmed", and only the user sends it again.
// Both users broadcast in a channel whose history nobody approved, and for SC.9 in LongFast, whose history is stored. The page's WebSocket to the relay is wrapped: "dead" = nothing goes in or out and nothing says so (the signal died);
// "deaf" = what the app sends arrives, the answers do not.
import crypto from 'node:crypto';
import { writeFileSync } from 'node:fs';
import { open, sleep, ok, done, closeAll, openConversation, askApproval, channelSpec, A_URL, B_URL, RUN, channelsInit, broadcastChannel, LONGFAST } from './lib.mjs';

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
const NAME = `Sc${TAG.slice(-6)}`;
const both = channelsInit([LONGFAST, broadcastChannel(NAME, crypto.randomBytes(32).toString('base64'), 1)], { always: true });
const B = await open(B_URL, { init: both }), A = await open(A_URL, { init: both + NET });
for (const p of [A, B]) { await p.waitFor(UP, 30000); await openConversation(p, NAME); }
const plain = `sc plain ${TAG}`, dead = `sc dead ${TAG}`, deaf = `sc deaf ${TAG}`;
const SENT = t => `${status(t)} === 'Delivered'`;

await send(A, plain);
ok('SC.1 on a good link a message is confirmed at once, says "Delivered to relay", and the other user has it', await A.waitFor(SENT(plain), 8000) && (await A.ev(label(plain))) === 'Delivered to relay' && await B.waitFor(`${texts(plain)}.length === 1`, 8000), await A.ev(status(plain)));

/** Selects a message with a right-click, as a long press does; the buttons of the bar over the thread. */
const select = async (p, t) => {
  await p.ev(`(() => { ${texts(t)}[0]?.closest('.conv-bubble').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2 })); return true; })()`);
  await p.waitFor(`!!document.querySelector('[data-testid=msg-selbar]')`, 3000);
  return p.ev(`[...document.querySelectorAll('[data-testid=msg-selbar] button')].map(b => b.getAttribute('aria-label'))`);
};
const click = (p, id) => p.ev(`(() => { const b = document.querySelector('[data-testid=${id}]'); b?.click(); return !!b; })()`);
const openStatus = async (p, t) => { await p.ev(`${texts(t)}[0].closest('.conv-bubble').querySelector('.conv-status-btn').click(); true`); await sleep(600); return p.ev(`document.querySelector('.app-modal')?.innerText ?? ''`); };
const UNSURE = t => `${status(t)} === 'Unconfirmed'`;
const shot = (p, name) => p.send('Page.captureScreenshot', { format: 'png' }).then(r => writeFileSync(`${RUN}/${name}.png`, Buffer.from(r.data, 'base64')));

await sleep(3000);
await A.ev(`window.__fail('dead'); true`);
await send(A, dead);
await sleep(3000);
const waiting = await A.ev(status(dead));
ok('SC.2 the link died unnoticed: a message sent into it says "Sending...", not that it was delivered', waiting === 'Sending' && (await A.ev(label(dead))) === 'Sending...', waiting);
let t0 = Date.now();
const unsure = await A.waitFor(UNSURE(dead), 15000), took = ((Date.now() - t0) / 1000).toFixed(1), relinked = await A.waitFor(UP, 20000);
await sleep(5000);
ok('SC.3 within seconds it says "Unconfirmed" and the app replaces the link; the message does not go out by itself on the new one', unsure && (await A.ev(label(dead))) === 'Unconfirmed' && relinked && await A.ev(UNSURE(dead)) && (await times(B, dead)) === 0, `after ${took} s; B has ${await times(B, dead)}`);
await shot(A, 'send-status');
const bar = await select(A, dead);
await shot(A, 'send-resend');
ok('SC.4 selected, it has a Resend, which sends it: the other user gets it, once', bar.includes('Resend') && await click(A, 'msg-resend') && await A.waitFor(SENT(dead), 10000) && await B.waitFor(`${texts(dead)}.length === 1`, 8000), JSON.stringify(bar));
const plainBar = await select(A, plain);
await A.ev(`document.querySelector('[data-testid=msg-selbar] [aria-label=Cancel]').click(); true`); await sleep(400);
ok('SC.4b one that was delivered has none', plainBar.length > 0 && !plainBar.includes('Resend'), JSON.stringify(plainBar));

// The relay got it but could never say so. Resending it must not show it twice.
await sleep(3000);
await A.ev(`window.__fail('deaf'); true`);
await send(A, deaf);
const arrived = await B.waitFor(`${texts(deaf)}.length === 1`, 8000), unsure2 = await A.waitFor(UNSURE(deaf), 15000);
ok('SC.5 the relay got the message but its confirmation is lost: the other user has it, and ours says "Unconfirmed"', arrived && unsure2, JSON.stringify({ arrived, unsure2 }));
await A.waitFor(UP, 20000);
const dialog = await openStatus(A, deaf);
await A.clickText('.app-modal button', 'Resend');
const again = await A.waitFor(SENT(deaf), 10000);
await sleep(2000);
ok('SC.6 tapping the status says that it may have arrived or not, and Resend sends it once more; both users have every message once', /The relay did not answer, so it may have this message or not\./.test(dialog) && again && (await Promise.all([A, B].flatMap(p => [plain, dead, deaf].map(t => times(p, t))))).every(n => n === 1), dialog.replace(/\n/g, ' | '));

// The link dies and the relay cannot be reached either.
await sleep(3000);
const lost = `sc lost ${TAG}`, later = `sc later ${TAG}`;
await A.ev(`window.__net.refuse = true; window.__fail('dead'); true`);
await send(A, lost);
const gaveUp = await A.waitFor(UNSURE(lost), 15000), down = await A.waitFor(`!(${UP})`, 15000);
await send(A, later); // now the app knows that it is offline
await sleep(8000);
const kept = await A.ev(status(later));
await A.ev(`window.__net.refuse = false; window.dispatchEvent(new Event('online')); true`);
await A.waitFor(UP, 30000);
ok('SC.7 what is written while the app is offline waits, and goes out by itself once the relay is back, once', down && kept === 'Sending' && await A.waitFor(SENT(later), 15000) && await B.waitFor(`${texts(later)}.length === 1`, 8000), JSON.stringify({ down, kept }));
await sleep(5000);
ok('SC.8 what went out into the dead link before does not: it stays "Unconfirmed"', gaveUp && await A.ev(UNSURE(lost)) && (await times(B, lost)) === 0 && (await times(B, later)) === 1, JSON.stringify([await A.ev(status(lost)), await times(B, lost), await times(B, later)]));

// Where the channel's history is stored, our own copy comes back with it.
const stored = askApproval('history', channelSpec('LongFast', 'AQ=='));
for (const p of [A, B]) { await openConversation(p, 'LongFast'); await p.waitFor(`!!document.querySelector('.conv-thread .channel-history-cloud.stored')`, 20000); }
const kept2 = `sc kept ${TAG}`;
await A.ev(`window.__fail('deaf'); true`);
await send(A, kept2);
const onB = await B.waitFor(`${texts(kept2)}.length === 1`, 8000), settled = await A.waitFor(SENT(kept2), 30000);
ok('SC.9 where the history is stored, a message that arrived without a confirmation says "Delivered to relay" by itself once our own copy comes back, and is there once', stored.code === 0 && onB && settled && (await times(A, kept2)) === 1 && (await times(B, kept2)) === 1, JSON.stringify([stored.out, onB, settled]));
done();
