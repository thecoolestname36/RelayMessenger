// MS: who wrote a message. Received messages carry the sender's name chip and long name (as in the Meshtastic Android app), and
// tapping that line opens the node's details (tapping the message does not); Back (the browser's and the arrow) returns to the channel.
import { open, sleep, ok, done, closeAll, radio, radioKey, openConversation, A_URL, RUN } from './lib.mjs';
import { writeFileSync } from 'node:fs';

await closeAll();
const A = await open(A_URL);
const size = (w, h, mobile) => A.send('Emulation.setDeviceMetricsOverride', { width: w, height: h, deviceScaleFactor: 2, mobile });
const shot = async name => writeFileSync(`${RUN}/${name}.png`, Buffer.from((await A.send('Page.captureScreenshot', { format: 'png' })).data, 'base64'));
await size(412, 892, true);

const run = Date.now().toString(36);
// New radios each run: the nameless one never sends NodeInfo, and the named one's first text must start a sender group (with a fixed radio, a
// run after another would continue the group of the last run's message from it).
const KNOWN = `MS-known-${run}`;
const known = radioKey(KNOWN), unknown = radioKey(`MS-unknown-${run}`);
const say = (seed, text) => radio('text', 'canon', seed, text);
await openConversation(A, 'LongFast');
radio('nodeinfo', 'canon', KNOWN, 'Ridge Repeater', '--short', 'RDGE'); await sleep(1500);
say(KNOWN, `first ${run}`); await sleep(400);
say(KNOWN, `second ${run}`); await sleep(400);
say(`MS-unknown-${run}`, `nameless ${run}`); await sleep(400);
say(KNOWN, `third ${run}`);
await A.waitFor(`document.body.innerText.includes('third ${run}')`, 15000); await sleep(500);

// The drawn list, top to bottom: senders and this run's bubbles.
const list = () => A.ev(`[...document.querySelectorAll('.conv-messages > .conv-sender, .conv-messages > .conv-bubble')].reverse()
  .map(e => e.matches('.conv-sender') ? '@' + e.querySelector('.conv-sender-chip').textContent.trim() + '/' + e.querySelector('.conv-sender-name').textContent.trim() : e.querySelector('.conv-text').textContent)`);
const l = await list(), from = l.indexOf(`first ${run}`) - 1;
const short = unknown.node.slice(-4);
const want = ['@RDGE/Ridge Repeater', `first ${run}`, `second ${run}`, `@${short}/${unknown.node}`, `nameless ${run}`, '@RDGE/Ridge Repeater', `third ${run}`];
ok('MS.1 the sender\'s chip and long name stand above their messages, once for messages in a row; a sender without NodeInfo shows its id',
  JSON.stringify(l.slice(from, from + 7)) === JSON.stringify(want), JSON.stringify(l.slice(from)));
const colours = await A.ev(`(() => { const c = [...document.querySelectorAll('.conv-sender')].find(e => e.innerText.includes('Ridge')).querySelector('.conv-sender-chip'); return getComputedStyle(c).backgroundColor; })()`);
const n = parseInt(known.node.slice(1), 16);
ok('MS.2 the chip has the node\'s own colour (as in the Nodes list and on the map)', colours.replace(/ /g, '') === `rgb(${(n >> 16) & 255},${(n >> 8) & 255},${n & 255})`, `${colours} for ${known.node}`);
await shot('message-sender-thread');

// The time stands above a group (Android's layout), never in a bubble: beside the sender's name, and on its own above my messages.
const mine = ['mine one', 'mine two'].map(t => `${t} ${run}`);
for (const t of mine) {
  await A.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(t)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`); await sleep(300);
  await A.ev(`document.querySelector('.conv-send').click(); true`);
  await A.waitFor(`[...document.querySelectorAll('.conv-text')].some(e => e.textContent === ${JSON.stringify(t)})`, 8000); await sleep(1200);
}
const times = await A.ev(`(() => {
  const clock = /^\\d{1,2}:\\d{2}(\\s?[AP]M)?$/, of = t => [...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text').textContent === t);
  const one = of(${JSON.stringify(mine[0])}), two = of(${JSON.stringify(mine[1])}), head = one.nextElementSibling, h = head.getBoundingClientRect(), b = one.getBoundingClientRect();
  return { senders: [...document.querySelectorAll('.conv-sender')].every(e => clock.test(e.querySelector('.conv-sender-time')?.textContent.trim() ?? '')),
    inBubble: document.querySelectorAll('.conv-bubble .conv-time').length, mine: head.matches('.conv-sent-time') && clock.test(head.textContent.trim()),
    above: h.bottom <= b.top + 1 && h.left > innerWidth / 2, once: two.nextElementSibling === one };
})()`);
// On a failure, the order the app keeps (its saved copy: time, relay time) tells a wrong sort from a message that came in between.
const kept = async () => A.ev(`new Promise(res => { const q = indexedDB.open('relay-messenger-messages'); q.onsuccess = () => { const g = q.result.transaction('messages').objectStore('messages').getAll();
  g.onsuccess = () => res(g.result.filter(m => m.text.endsWith(${JSON.stringify(run)})).sort((a, b) => a.ts - b.ts || (a.relayMs ?? 0) - (b.relayMs ?? 0)).map(m => [m.text, m.ts, m.relayMs ?? null])); }; })`);
const ms11 = times.senders && times.inBubble === 0 && times.mine && times.above && times.once;
ok('MS.11 the time stands above the messages, once for messages in a row: beside the sender\'s name, on the right above mine; none in a bubble',
  ms11, JSON.stringify(ms11 ? times : { times, kept: await kept(), now: Date.now() }));
await shot('message-sender-times');

// The message field (Android's): one pill with Send inside it, one to three lines high, the count only near the limit of 200 bytes.
const field = async text => { await A.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); i.focus(); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(text)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`); await sleep(400);
  return A.ev(`(() => { const f = document.querySelector('.conv-field'), s = f.querySelector('.conv-send'), r = f.getBoundingClientRect(), b = s.getBoundingClientRect(); return { h: Math.round(r.height), text: Math.round(f.querySelector('textarea').getBoundingClientRect().height), inside: b.right <= r.right && b.top >= r.top && b.bottom <= r.bottom, off: s.disabled, over: f.classList.contains('over'), count: document.querySelector('.conv-counter')?.textContent.trim() ?? null }; })()`); };
const empty = await field(''), one = await field('hello'), three = await field('a\nb\nc');
await shot('composer-three-lines');
const ten = await field('x\n'.repeat(10)), near = await field('y'.repeat(180)), over = await field('y'.repeat(201));
await shot('composer-over');
await field('hello'); await shot('composer-typing'); await field('');
ok('MS.12 the message field: Send inside it and off while empty, it grows from one line to three and no further', empty.inside && empty.off && !one.off && one.h === empty.h && one.text === 24 && three.text === 72 && ten.text === 72 && three.inside, JSON.stringify({ empty, one, three, ten }));
ok('MS.13 the count shows from 180 of 200 bytes; over the limit the field is red and Send is off', empty.count === null && one.count === null && near.count === '180/200' && !near.over && !near.off && over.count === '201/200' && over.over && over.off, JSON.stringify({ near, over }));

const tapBubble = text => A.ev(`(() => { const b = [...document.querySelectorAll('.conv-bubble')].find(b => b.textContent.includes(${JSON.stringify(text)})); b?.click(); return !!b; })()`);
// The sender line above a message: the first one after its bubble in the markup (column-reverse).
const tapSender = text => A.ev(`(() => { let e = [...document.querySelectorAll('.conv-bubble')].find(b => b.textContent.includes(${JSON.stringify(text)})); while (e && !e.matches('.conv-sender')) e = e.nextElementSibling; e?.querySelector('.conv-sender-chip').click(); return !!e; })()`);
const detail = () => A.waitFor(`!!document.querySelector('.node-detail')`, 8000).then(() => A.ev(`document.querySelector('.node-detail')?.innerText ?? ''`));
const inThread = () => A.waitFor(`document.querySelector('.conv-thread .conv-title')?.textContent.includes('LongFast') && document.body.innerText.includes('third ${run}')`, 8000);

await tapBubble(`second ${run}`); await sleep(1000);
const stayed = await A.ev(`!document.querySelector('.node-detail') && !!document.querySelector('.conv-thread .conv-composer')`);
await tapSender(`second ${run}`);
let d = await detail();
ok('MS.3 tapping a message opens nothing; tapping the name chip above it opens the sender\'s details', stayed && d.includes('Ridge Repeater') && d.includes(known.node), d.slice(0, 120).replace(/\n/g, ' | '));
await A.ev(`history.back(); true`);
ok('MS.4 the browser\'s Back returns to the channel', await inThread());

await A.ev(`[...document.querySelectorAll('.conv-sender')].find(e => e.innerText.includes('Ridge')).click(); true`);
d = await detail();
const label = await A.ev(`document.querySelector('.node-back')?.getAttribute('aria-label')`);
await A.ev(`document.querySelector('.node-back').click(); true`);
ok('MS.5 the whole sender line opens them, and the arrow in the details returns to the channel', d.includes(known.node) && label === 'Back to conversation' && await inThread(), label);
await sleep(800);
await A.ev(`history.back(); true`); await sleep(800);
ok('MS.6 Back after that leaves the channel: the arrow left no extra step behind', await A.ev(`!document.querySelector('.conv-thread .conv-composer') && !document.querySelector('.node-detail')`));

await openConversation(A, 'LongFast');
await tapSender(`nameless ${run}`);
d = await detail();
ok('MS.7 a sender without NodeInfo opens too: its id and "Request user info", nothing to remove', d.includes(unknown.node) && /Request user info/.test(d) && !/Remove node/.test(d), d.slice(0, 160).replace(/\n/g, ' | '));
await shot('message-sender-unknown');
await A.ev(`document.querySelector('.node-back').click(); true`); await inThread();
await A.tab('Nodes'); await sleep(800);
ok('MS.8 the Nodes tab shows its list afterwards, without that sender', await A.ev(`!document.querySelector('.node-detail') && !document.querySelector('.nodes-list').innerText.includes('${unknown.node}')`));

// While messages are selected, a tap on a message or on a sender line selects.
await openConversation(A, 'LongFast');
await A.ev(`(() => { const b = [...document.querySelectorAll('.conv-bubble')].find(b => b.textContent.includes('first ${run}')); b.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true })); return true; })()`); await sleep(500);
await tapBubble(`second ${run}`); await sleep(500);
await tapSender(`nameless ${run}`); await sleep(500);
const sel = await A.ev(`({ n: document.querySelectorAll('.conv-bubble.selected').length, open: !!document.querySelector('.node-detail') })`);
ok('MS.9 while messages are selected, a tap on a message or a name chip selects', sel.n === 3 && !sel.open, JSON.stringify(sel));

// Wide screen: the details sit beside the node list, where the bar with the arrow is hidden unless it leads back to a thread.
await A.send('Page.reload'); await sleep(1000); await A.waitFor(`document.querySelectorAll('.conv-card').length > 0`, 60000); await sleep(3000);
await size(1280, 800, false); await sleep(800);
await openConversation(A, 'LongFast');
await tapSender(`third ${run}`); await detail();
const arrow = () => A.ev(`!!document.querySelector('.node-back')?.offsetParent`);
const fromThread = await arrow();
await shot('message-sender-wide');
await A.ev(`document.querySelector('.node-back').click(); true`);
const back = await inThread();
await A.tab('Nodes'); await sleep(500);
await A.ev(`document.querySelector('.node-card').click(); true`); await sleep(800);
ok('MS.10 on a wide screen the arrow shows only when it leads back to the conversation', fromThread && back && !(await arrow()), JSON.stringify({ fromThread, back }));
await A.send('Emulation.clearDeviceMetricsOverride');

// Web addresses in a message are links; an invite link is joined in this tab (a new one would take the node).
await size(412, 892, true);
await A.send('Page.reload'); await sleep(1000); await A.waitFor(`document.querySelectorAll('.conv-card').length > 0`, 60000); await sleep(3000);
await openConversation(A, 'LongFast');
// A ChannelSet with one channel: settings (1) { psk (2), name (3) }.
const field2 = (n, bytes) => Buffer.concat([Buffer.from([n << 3 | 2, bytes.length]), bytes]);
const invite = 'https://relay.example/#channel=' + field2(1, Buffer.concat([field2(2, Buffer.alloc(32, 7)), field2(3, Buffer.from('MsLink'))])).toString('base64url');
const linked = `links ${run} https://example.com/a, http://example.org. ${invite}`;
say(KNOWN, linked);
await A.waitFor(`document.body.innerText.includes('links ${run}')`, 15000); await sleep(500);
const bubble = `[...document.querySelectorAll('.conv-bubble')].find(b => b.textContent.includes('links ${run}'))`;
const found = await A.ev(`({ text: ${bubble}.querySelector('.conv-text').textContent, links: [...${bubble}.querySelectorAll('a')].map(a => [a.getAttribute('href'), a.target, a.rel]) })`);
const out = ['_blank', 'noopener noreferrer'];
ok('MS.14 web addresses are links, the text as sent; they open in a new tab, the invite link does not',
  found.text === linked && JSON.stringify(found.links) === JSON.stringify([['https://example.com/a', ...out], ['http://example.org', ...out], [invite, '', '']]), JSON.stringify(found));
await shot('message-links');

const targets = async () => (await A.send('Target.getTargets')).targetInfos.filter(t => t.type === 'page').length;
const pages = await targets();
await A.ev(`(() => { const b = [...document.querySelectorAll('.conv-bubble')].find(b => b.textContent.includes('third ${run}')); b.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true })); return true; })()`); await sleep(500);
await A.ev(`${bubble}.querySelector('a').click(); true`); await sleep(1000);
const picked = await A.ev(`document.querySelectorAll('.conv-bubble.selected').length`);
ok('MS.15 while messages are selected, a tap on a link selects and opens nothing', picked === 2 && await targets() === pages, JSON.stringify({ picked, pages, now: await targets() }));
await A.ev(`document.querySelector('.conv-selbar-thread [aria-label=Cancel]').click(); true`); await sleep(500);

const saved = await A.ev(`localStorage.getItem('mesh_channels')`);
await A.ev(`${bubble}.querySelectorAll('a')[2].click(); true`);
const joined = await A.waitFor(`document.querySelector('.conv-thread .conv-header-title .conv-title')?.textContent.trim() === 'MsLink'`, 8000);
await sleep(1000);
const asks = await A.ev(`!!document.querySelector('[data-testid=invite-dialog]')`);
const added = JSON.parse(await A.ev(`localStorage.getItem('mesh_channels')`)).find(c => c.Name === 'MsLink');
ok('MS.16 the invite link adds its channel without asking and opens its thread in this tab; a link without a number gives a channel on Direct, without one',
  joined && !asks && added?.Mode === 1 && added.Number == null && await targets() === pages, JSON.stringify({ joined, asks, added: added && { Mode: added.Mode, Number: added.Number ?? null } }));
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(saved)}); true`); // the channels as they were
await A.send('Emulation.clearDeviceMetricsOverride');
done();
