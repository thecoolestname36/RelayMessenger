// MC: the Map tab can dock the conversations: above the map on a phone, left of it on a wide screen. Not offered on iOS.
// The Google map itself needs a Maps key, which this stack has not: only the layout and the chat are checked here (the
// node popup's Message button is a manual check, see REGRESSION.md).
import { open, ok, done, closeAll, sleep, A_URL } from './lib.mjs';

const rect = (A, sel) => A.ev(`(()=>{const e=document.querySelector(${JSON.stringify(sel)}); if(!e) return null; const r=e.getBoundingClientRect(); return {l:r.left,t:r.top,r:r.right,b:r.bottom,w:r.width,h:r.height}})()`);
const chatButton = A => A.ev(`!!document.querySelector('.map-toolbar [aria-label="Chat on the map"]')`);
const metrics = (A, w, h, mobile) => A.send('Emulation.setDeviceMetricsOverride', { width: w, height: h, deviceScaleFactor: 1, mobile });
const view = A => A.ev(`document.querySelector('.app-bar-title')?.textContent?.trim()`);
const thread = A => A.ev(`document.querySelector('.map-chat .conv-thread .conv-header-title')?.textContent?.trim() ?? ''`);

await closeAll();
let A = await open(A_URL);
await A.ev(`localStorage.removeItem('map_chat_docked'); true`);
await A.close(); A = await open(A_URL);

await A.tab('Map');
ok('MC.1 the Map toolbar offers Chat; the chat is not docked at first', await chatButton(A) && !(await rect(A, '.map-chat')));

// Phone: stacked, the chat on top, the map below.
await A.ev(`document.querySelector('.map-toolbar [aria-label="Chat on the map"]').click()`); await sleep(1500);
const host = await rect(A, '.app-map-host'), chat = await rect(A, '.map-chat'), pane = await rect(A, '.map-pane');
ok('MC.2 phone: the chat sits above the map and takes half the height', chat && pane && chat.b <= pane.t + 1 && Math.abs(chat.h - host.h / 2) < 4 && Math.abs(chat.w - host.w) < 2,
  JSON.stringify({ host, chat, pane }));
ok('MC.3 the docked chat lists the conversations, one pane at a time', await A.ev(`!!document.querySelector('.map-chat .conv-split.docked .conv-list')`) && !(await A.ev(`!!document.querySelector('.map-chat .conv-thread')`)));
ok('MC.4 the Map tab shows the joined mark', await A.ev(`!!document.querySelector('.app-tab-joined')`) && /docked/.test(await A.ev(`[...document.querySelectorAll('.app-tab')].find(b=>b.textContent.includes('Map'))?.getAttribute('aria-label') ?? ''`)));

// A thread opens in the chat, on the Map tab; Back returns to the list.
await A.ev(`document.querySelector('.map-chat .conv-card')?.click()`); await sleep(1500);
const opened = await thread(A);
ok('MC.5 a conversation opens inside the chat, the map stays', opened.length > 0 && await view(A) === 'Map' && !!(await rect(A, '.map-pane .map-view')), opened);
ok('MC.6 the Conversations tab shows the same thread', await (async () => { await A.tab('Conversations'); const t = await A.ev(`document.querySelector('.conv-thread .conv-header-title')?.textContent?.trim() ?? ''`); await A.tab('Map'); return t === opened; })());
await A.ev(`document.querySelector('.map-chat .conv-back').click()`); await sleep(800);
ok('MC.7 Back in the docked chat returns to the list', !(await thread(A)) && await view(A) === 'Map');
await A.ev(`document.querySelector('.map-chat .conv-card')?.click()`); await sleep(1000);
await A.tab('Map'); // the active tab again
ok('MC.8 tapping the active Map tab closes the open thread', !(await thread(A)) && !!(await rect(A, '.map-chat .conv-list')));

// Wide screen: side by side, the chat on the left.
await metrics(A, 1280, 800, false); await sleep(1000);
const wchat = await rect(A, '.map-chat'), wpane = await rect(A, '.map-pane');
ok('MC.9 wide: the chat sits left of the map, one pane at a time', wchat && wpane && wchat.r <= wpane.l + 1 && wchat.w >= 340 && wchat.w <= 441 && Math.abs(wchat.h - wpane.h) < 2 && !(await A.ev(`!!document.querySelector('.map-chat .conv-empty') && getComputedStyle(document.querySelector('.map-chat .conv-empty')).display !== 'none'`)),
  JSON.stringify({ wchat, wpane }));
ok('MC.10 wide: the sidebar shows the joined mark', await A.ev(`!!document.querySelector('.app-side-joined')`));
await metrics(A, 412, 892, true);

// Saved: a reload opens the Map with the chat still docked.
await A.close(); A = await open(A_URL);
await A.tab('Map');
ok('MC.11 the choice is remembered across a reload', !!(await rect(A, '.map-chat')));
await A.ev(`document.querySelector('.map-toolbar [aria-label="Chat on the map"]').click()`); await sleep(1000);
ok('MC.12 the button takes the chat off again', !(await rect(A, '.map-chat')) && !(await A.ev(`!!document.querySelector('.app-tab-joined')`)) && await A.ev(`localStorage.getItem('map_chat_docked')`) === '0');

// iOS: no button, and a saved "docked" is ignored.
await A.ev(`localStorage.setItem('map_chat_docked', '1'); true`);
await A.send('Emulation.setUserAgentOverride', { userAgent: 'Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Mobile/15E148 Safari/604.1' });
await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(4000);
await A.tab('Map');
ok('MC.13 iOS: no Chat button, and the chat is not docked', !(await chatButton(A)) && !(await rect(A, '.map-chat')) && !(await A.ev(`!!document.querySelector('.app-tab-joined')`)));

// "Loading history" (shown whenever a thread opens) hangs over the page: it must not push the page down and back.
// Conversations and Nodes fill a wide window: no empty bands either side of the list and the thread.
await metrics(A, 1700, 900, false); await sleep(800);
await A.tab('Conversations');
const wide = { page: await rect(A, '.app-page'), content: await rect(A, '.app-content') };
ok('MC.15 a wide window: the Conversations page fills the width', wide.page && Math.abs(wide.page.w - wide.content.w) < 2 && Math.abs(wide.page.l - wide.content.l) < 2, JSON.stringify(wide));
await metrics(A, 412, 892, true);
await A.send('Emulation.setUserAgentOverride', { userAgent: '' });
await A.ev(`localStorage.removeItem('map_chat_docked'); true`);
await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(3000);
const topBefore = (await rect(A, '.app-content')).t;
const topWith = await A.ev(`(()=>{const b=document.querySelector('.app-banners'); const d=document.createElement('div'); d.className='app-sync'; d.textContent='Loading history'; b.appendChild(d);
  const t=document.querySelector('.app-content').getBoundingClientRect().top; const pos=getComputedStyle(d).position; d.remove(); return {t,pos}})()`);
ok('MC.14 the "Loading history" banner overlays the page instead of moving it', topWith.t === topBefore && topWith.pos === 'absolute', JSON.stringify({ topBefore, topWith }));

done();
