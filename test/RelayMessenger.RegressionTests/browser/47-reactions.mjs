// RX: reactions (docs/reactions-plan.md), as Meshtastic sends them. Ann and Ben are two web apps on LongFast; a fake radio reacts and replies as
// Meshtastic-Android does (`text --reply <id> --emoji`). The channel is on Broadcast. Then a Direct DM between them, with a fake radio listening
// as a gateway does.
import { writeFileSync } from 'node:fs';
import { sleep, ok, done, closeAll, radio, openConversation, messageNode, approveRequest, say, A_URL, B_URL, RUN } from './lib.mjs';
import { person, watch, openDm, TAG, isPki } from './direct.mjs';

/** The bubble whose text is `t` (an expression for the page). */
const bubble = t => `[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(t)})`;
/** The chips under the bubble with text `t`: [{ emoji, count, mine }] (they come before it in the markup, the list being column-reverse). */
const chipsOf = (p, t) => p.ev(`(() => { const b = ${bubble(t)}; const r = b?.previousElementSibling;
  if (!r || r.dataset.testid !== 'conv-reactions') return [];
  return [...r.querySelectorAll('[data-testid=conv-chip]')].map(c => ({ emoji: c.querySelector('.conv-chip-emoji').textContent, count: Number(c.querySelector('.conv-chip-count')?.textContent ?? 1), mine: c.classList.contains('mine') })); })()`);
const waitChips = (p, t, expected, ms = 15000) => p.waitFor(`(() => { const b = ${bubble(t)}; const r = b?.previousElementSibling;
  if (!r || r.dataset.testid !== 'conv-reactions') return false;
  const got = [...r.querySelectorAll('[data-testid=conv-chip]')].map(c => c.querySelector('.conv-chip-emoji').textContent + (c.querySelector('.conv-chip-count')?.textContent ?? '1')).join(' ');
  return got === ${JSON.stringify(expected)}; })()`, ms);
const rightClick = (p, t) => p.ev(`(() => { const b = ${bubble(t)}; if (!b) return false; b.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2 })); return true; })()`);
/** The bubble's node and packet id, from its gesture id `m:<from>:<id>`. */
const idOf = (p, t) => p.ev(`${bubble(t)}?.dataset.g.split(':')[2] ?? null`);
const bubbleTexts = p => p.ev(`[...document.querySelectorAll('.conv-bubble .conv-text')].map(x => x.textContent)`);
const typeEmoji = (p, value) => p.ev(`(() => { const i = document.querySelector('[data-testid=react-input]'); if (!i) return false;
  Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(i, ${JSON.stringify(value)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);

await closeAll();
const A = await person(A_URL, `Ann ${TAG.slice(0, 4)}`, 'ANN');
const B = await person(B_URL, `Ben ${TAG.slice(0, 4)}`, 'BEN');
for (const p of [A, B]) await openConversation(p, 'LongFast');

// ---- on a channel ----
const t1 = `rx summit ${TAG}`;
await say(A, t1);
await B.waitFor(`!!${bubble(t1)}`, 15000);

await rightClick(B, t1);
await sleep(600);
const quick = await B.ev(`[...document.querySelectorAll('[data-testid=conv-quick] .conv-quick-btn')].map(b => b.textContent.trim() || b.getAttribute('aria-label'))`);
const selbar = await B.ev(`!!document.querySelector('[data-testid=msg-selbar]')`);
ok('RX.1 a right-click selects the message as before (Copy, Delete) and shows the six quick reactions and + above it',
  selbar && JSON.stringify(quick) === JSON.stringify(['👍', '❤️', '😂', '😮', '😢', '🙏', 'Any other emoji']), JSON.stringify([selbar, quick]));

await B.ev(`document.querySelector('[data-testid=conv-quick] [aria-label="React 👍"]').click(); true`);
await sleep(800);
const bMine = await chipsOf(B, t1);
const cleared = await B.ev(`!document.querySelector('[data-testid=msg-selbar]') && !document.querySelector('[data-testid=conv-quick]')`);
ok('RX.2 tapping 👍 puts Ben\'s chip under the message at once, outlined as his, and ends the selection', JSON.stringify(bMine) === JSON.stringify([{ emoji: '👍', count: 1, mine: true }]) && cleared, JSON.stringify([bMine, cleared]));

const arrived = await waitChips(A, t1, '👍1');
const aChips = await chipsOf(A, t1), aTexts = await bubbleTexts(A);
ok('RX.3 Ann sees Ben\'s 👍 under her message, not as a bubble of its own', arrived && !aChips[0].mine && !aTexts.includes('👍'), JSON.stringify([aChips, aTexts]));

await A.ev(`${bubble(t1)}.previousElementSibling.querySelector('[data-testid=conv-chip]').click(); true`);
const both = await waitChips(A, t1, '👍2', 5000) && await waitChips(B, t1, '👍2');
ok('RX.4 tapping someone else\'s chip gives the same emoji: 👍 2 on both sides, and now Ann\'s too', both && (await chipsOf(A, t1))[0].mine, JSON.stringify([await chipsOf(A, t1), await chipsOf(B, t1)]));

await A.ev(`${bubble(t1)}.previousElementSibling.querySelector('[data-testid=conv-chip]').click(); true`);
await sleep(600);
const who = await A.ev(`document.querySelector('[data-testid=who-sheet]')?.innerText ?? ''`);
await A.ev(`[...document.querySelectorAll('[data-testid=who-sheet] button')].find(b => b.textContent.trim() === 'Close')?.click(); true`);
ok('RX.5 tapping one\'s own chip shows who reacted, and that a reaction cannot be taken back',
  who.includes('You') && who.includes(B.who.long) && who.includes('no way to take a reaction back'), who);

// A radio reacts and replies as Meshtastic-Android does: the same text packet, with emoji and reply_id.
const id1 = await idOf(A, t1);
radio('text', 'canon', `rx-radio-${TAG}`, '❤️', '--reply', id1, '--emoji');
const reply = `rx on my way ${TAG}`;
radio('text', 'canon', `rx-radio-${TAG}`, reply, '--reply', id1);
const radioChip = await waitChips(A, t1, '👍2 ❤️1') && await waitChips(B, t1, '👍2 ❤️1');
ok('RX.6 a radio\'s reaction shows as a chip under the message in both apps', radioChip && !(await bubbleTexts(B)).includes('❤️'), JSON.stringify([await chipsOf(A, t1), await chipsOf(B, t1)]));
await B.waitFor(`!!${bubble(reply)}`, 15000);
const quote = await B.ev(`${bubble(reply)}?.querySelector('[data-testid=conv-quote]')?.innerText ?? null`);
ok('RX.7 a radio\'s reply shows the message it answers, quoted', quote !== null && quote.includes(t1) && quote.includes(A.who.long), String(quote));

await B.ev(`${bubble(t1)}.previousElementSibling.querySelector('[data-testid=conv-chip-add]').click(); true`);
await sleep(800);
const waiting = await B.ev(`!!document.querySelector('[data-testid=conv-emoji-slot]') && document.activeElement?.dataset.testid === 'react-input' && !document.querySelector('.app-modal')`);
const shot = async name => writeFileSync(`${RUN}/${name}.png`, Buffer.from((await B.send('Page.captureScreenshot', { format: 'png' })).data, 'base64'));
await shot('rx-waiting');
await typeEmoji(B, 'ok');
await sleep(400);
await shot('rx-only-emoji');
const refused = await B.ev(`document.querySelector('[data-testid=conv-emoji-hint]')?.innerText ?? ''`);
const empty = await B.ev(`document.querySelector('[data-testid=react-input]')?.value === ''`);
await typeEmoji(B, '😂');
await sleep(800);
const gone = await B.ev(`!document.querySelector('[data-testid=conv-emoji-slot]') && !document.querySelector('[data-testid=conv-quick]')`);
const laughed = await waitChips(A, t1, '👍2 ❤️1 😂1');
// Ann's channel card, with a reaction to her own message the newest thing in it, reads "<who> reacted".
ok('RX.8 + (here from the chips) turns into a slot the keyboard fills, with no dialog and no visible field: text is dropped at once ("Only an emoji can be a reaction"), the first emoji is sent',
  waiting && refused.includes('Only an emoji') && empty && gone && laughed, JSON.stringify([waiting, refused, empty, gone, await chipsOf(A, t1)]));
await A.ev(`document.querySelector('.conv-thread .conv-back')?.offsetParent && document.querySelector('.conv-thread .conv-back').click(); true`);
await A.tab('Conversations');
await sleep(800);
const card = await A.ev(`[...document.querySelectorAll('.conv-card')].find(c => c.innerText.includes('LongFast'))?.querySelector('.conv-preview')?.innerText ?? ''`);
ok('RX.9 Ann\'s card shows the newest reaction to her message ("… reacted 😂")', card.includes('reacted 😂'), card);

await B.send('Page.reload'); await B.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(3000);
await openConversation(B, 'LongFast');
const kept = await waitChips(B, t1, '👍2 ❤️1 😂1', 10000);
ok('RX.10 after a reload the chips are back (saved with the messages)', kept, JSON.stringify(await chipsOf(B, t1)));

// ---- a Direct DM: the reaction is sealed on web/1/dm/react, and nothing reaches a radio ----
await messageNode(A, B.who.node);
const dm = `rx dm ${TAG}`;
await say(A, dm);
await openDm(B, A);
await approveRequest(B);
await B.waitFor(`!!${bubble(dm)}`, 15000);
const w = await watch(radio, [A, B]);
await w.mark();
await rightClick(B, dm);
await sleep(600);
await B.ev(`document.querySelector('[data-testid=conv-quick] [aria-label="React 🙏"]').click(); true`);
const dmChip = await waitChips(A, dm, '🙏1');
const seen = await w.since();
w.close();
ok('RX.11 a reaction in a Direct DM reaches the other app on web/1/dm/react, and nothing of it reaches the radio',
  dmChip && seen.radio.filter(isPki).length === 0 && seen.web[0].some(t => t.startsWith('web/1/dm/react/')) && !seen.web.flat().some(t => t.startsWith('web/1/dm/text/')),
  JSON.stringify([dmChip, seen]));

// ---- a tap away ends it ----
const selState = p => p.ev(`({ bar: !!document.querySelector('[data-testid=msg-selbar]'), quick: !!document.querySelector('[data-testid=conv-quick]'), slot: !!document.querySelector('[data-testid=conv-emoji-slot]') })`);
await rightClick(B, dm);
await sleep(500);
await B.ev(`document.querySelector('[data-testid=conv-quick-more]').click(); true`);
await sleep(600);
const before = await selState(B);
await B.ev(`document.querySelector('.conv-messages').click(); true`); // empty space in the thread
await sleep(600);
const afterTap = await selState(B);
await rightClick(B, dm);
await sleep(500);
const again = await selState(B);
await B.ev(`document.querySelector('.conv-composer textarea').focus(); true`);
await sleep(600);
const afterField = await selState(B);
const none = x => !x.bar && !x.quick && !x.slot;
ok('RX.12 a tap on empty space in the thread, or going to the message field, ends the selection: the bar, the quick row and the waiting slot all go',
  before.bar && before.slot && none(afterTap) && again.bar && again.quick && none(afterField), JSON.stringify([before, afterTap, again, afterField]));

done();
