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
const known = radioKey('MS-known'), unknown = radioKey(`MS-unknown-${run}`); // a new radio each run: never any NodeInfo
const say = (seed, text) => radio('text', 'canon', seed, text);
await openConversation(A, 'LongFast');
radio('nodeinfo', 'canon', 'MS-known', 'Ridge Repeater', '--short', 'RDGE'); await sleep(1500);
say('MS-known', `first ${run}`); await sleep(400);
say('MS-known', `second ${run}`); await sleep(400);
say(`MS-unknown-${run}`, `nameless ${run}`); await sleep(400);
say('MS-known', `third ${run}`);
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
done();
