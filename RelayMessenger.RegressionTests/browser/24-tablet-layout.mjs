// TL: screens from 600 px wide, in portrait or landscape (small tablets, unfolded foldables, phones turned sideways), get the
// sidebar layout, as 768 px and up do, with a slim 56 px rail (48 px tap targets, a little tighter on a short screen); phones
// below 600 px keep the top bar and the bottom tabs. On the narrowest sidebar screen the conversation list and a channel's settings
// page fit the width.
import { open, ok, done, closeAll, sleep, openConversation, A_URL } from './lib.mjs';

const size = (p, width, height) => p.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: true }).then(() => sleep(800));
const shown = (p, sel) => p.ev(`(()=>{const e=document.querySelector(${JSON.stringify(sel)}); return !!e && getComputedStyle(e).display !== 'none' && e.getBoundingClientRect().width > 0})()`);
const rect = (p, sel) => p.ev(`(()=>{const e=document.querySelector(${JSON.stringify(sel)}); if(!e) return null; const r=e.getBoundingClientRect(); return {x:Math.round(r.x), y:Math.round(r.y), w:Math.round(r.width), h:Math.round(r.height), r:Math.round(r.right), b:Math.round(r.bottom)}})()`);
// The layout: phone (top bar + bottom tabs, no sidebar) or side (sidebar, no top bar or tabs).
const layout = async p => {
  const bar = await shown(p, '.app-bar'), tabs = await shown(p, '.app-bottom-nav'), side = await shown(p, '.app-side');
  return bar && tabs && !side ? 'phone' : !bar && !tabs && side ? 'side' : `mixed (bar ${bar}, tabs ${tabs}, side ${side})`;
};
const sideItem = (p, label) => p.ev(`[...document.querySelectorAll('.app-side-item')].find(b => (b.getAttribute('data-tip') ?? b.textContent).includes(${JSON.stringify(label)}))?.click()`).then(() => sleep(1200));

await closeAll();
const A = await open(A_URL);
await A.ev(`localStorage.removeItem('nav_sidebar'); localStorage.removeItem('map_chat_docked'); true`);

await size(A, 640, 960);
ok('TL.1 640x960 portrait (small tablet): the sidebar, no top bar or bottom tabs', await layout(A) === 'side', await layout(A));
const rail = await rect(A, '.app-side');
const items = await A.ev(`[...document.querySelectorAll('.app-side .app-side-item')].filter(b => b.offsetParent).map(b => { const r = b.getBoundingClientRect(); return [Math.round(r.width), Math.round(r.height)]; })`);
ok('TL.2 a slim 56 px rail whose buttons are 48 px tap targets (also location and profile in its foot)',
  rail?.w === 56 && items.length >= 7 && items.every(([w, h]) => w >= 48 && h >= 48), `${rail?.w} ${JSON.stringify(items)}`);
ok('TL.2b no sidebar button on the slim rail (the full sidebar would not fit)', !(await shown(A, '.app-side-toggle')));

// The one list and a channel's settings page beside the rail. What sticks out to the right of the content is listed.
const sticking = sel => A.ev(`(() => { const edge = document.querySelector('.app-content').getBoundingClientRect().right + 0.5;
  const all = [...document.querySelectorAll(${JSON.stringify(sel)})];
  return { found: all.length, out: all.filter(e => e.getBoundingClientRect().width > 0 && e.getBoundingClientRect().right > edge).map(e => e.dataset.testid ?? e.className) }; })()`);
await sideItem(A, 'Conversations');
const list = await sticking('.conv-toolbar, .conv-toolbar > *, .conv-card, .conv-card .conv-card-mode');
ok('TL.9 640x960: the list\'s count, Join link and Add, and its cards with their mode, are inside the width', list.found >= 6 && list.out.length === 0, JSON.stringify(list));
await openConversation(A, 'LongFast');
await A.ev(`document.querySelector('[data-testid=channel-settings-button]')?.click(); true`);
await A.waitFor(`!!document.querySelector('[data-testid=channel-send-broadcast]')`, 10000);
await sleep(800);
const page = await sticking('.pref-page-head button, [data-testid=channel-send-direct], [data-testid=channel-send-broadcast], [data-testid=approval-section], [data-testid=position-precision-editor]');
ok('TL.9b 640x960: a channel\'s settings page (its title bar, How you send, what the admin approves, Position and map) is inside the width',
  page.found >= 7 && page.out.length === 0, JSON.stringify(page));
await A.ev(`document.querySelector('.pref-page-head .pref-back')?.click(); true`); await sleep(800);
await A.ev(`document.querySelector('.conv-thread .conv-back')?.click(); true`);

// A choice saved on a bigger screen (the full sidebar) does not widen the slim rail.
await A.ev(`localStorage.setItem('nav_sidebar', 'expanded'); location.reload(); true`);
await A.waitFor(`document.querySelectorAll('.app-side-item').length > 0`, 60000); await sleep(3000);
ok('TL.3 a saved "expanded" sidebar still shows as the 56 px rail', (await rect(A, '.app-side'))?.w === 56 && await A.ev(`document.querySelector('.app-shell').classList.contains('side-expanded')`), JSON.stringify(await rect(A, '.app-side')));
await A.ev(`localStorage.removeItem('nav_sidebar'); location.reload(); true`);
await A.waitFor(`document.querySelectorAll('.app-side-item').length > 0`, 60000); await sleep(3000);

// The Map tab with the chat docked: left of the map, 45% of the content, the map keeps the rest.
await sideItem(A, 'Map');
await A.waitFor(`!!document.querySelector('.map-toolbar [aria-label="Chat on the map"]')`, 30000);
await A.ev(`document.querySelector('.map-toolbar [aria-label="Chat on the map"]').click()`); await sleep(1500);
const host = await rect(A, '.app-map-host'), chat = await rect(A, '.map-chat'), pane = await rect(A, '.map-pane');
ok('TL.4 the docked chat sits left of the map, about 45% of the width, both full height',
  !!chat && !!pane && chat.r <= pane.x + 1 && chat.y === pane.y && chat.h === pane.h && Math.abs(chat.w - host.w * 0.45) <= 2 && pane.w >= 250,
  JSON.stringify({ host, chat, pane }));
const tools = await A.ev(`(()=>{const t=document.querySelector('.map-toolbar').getBoundingClientRect(); return [...document.querySelectorAll('.map-toolbar .map-tool')].map(b=>{const r=b.getBoundingClientRect(); return {w:Math.round(r.width), inside: r.right <= t.right + 0.5}})})()`);
ok('TL.4b beside the chat the map toolbar fits its narrow map: round 40 px icon buttons, all inside it',
  tools.length >= 4 && tools.every(t => t.inside && t.w === 40), JSON.stringify(tools));
await A.ev(`document.querySelector('.map-toolbar [aria-label="Chat on the map"]')?.click()`); await sleep(800); // undock again
await A.ev(`localStorage.removeItem('map_chat_docked'); true`);

// Phones stay phones below 600 px wide.
await size(A, 599, 900);
ok('TL.5 599x900 portrait (a big phone): top bar and bottom tabs, no sidebar', await layout(A) === 'phone', await layout(A));
await size(A, 667, 375);
ok('TL.6 667x375 landscape (a small phone turned sideways): the slim rail, no top bar or bottom tabs', await layout(A) === 'side' && (await rect(A, '.app-side'))?.w === 56, await layout(A) + JSON.stringify(await rect(A, '.app-side')));
await size(A, 751, 351);
const rail751 = await rect(A, '.app-side');
ok('TL.6a 751x351 landscape (a Samsung A36 turned sideways): the slim rail, the full height, every button reachable (it scrolls if it does not fit)',
  await layout(A) === 'side' && rail751?.w === 56 && rail751?.h === 351 && await A.ev(`(()=>{const s=document.querySelector('.app-side'); return s.scrollHeight <= s.clientHeight || getComputedStyle(s).overflowY === 'auto'})()`), JSON.stringify(rail751)); 
await size(A, 568, 320);
ok('TL.6c 568x320 landscape (a small phone, below 600 px): still the phone layout', await layout(A) === 'phone', await layout(A));
await size(A, 852, 393);
ok('TL.6b 852x393 landscape (a big phone turned sideways): the sidebar, as any screen from 600 px', await layout(A) === 'side', await layout(A));
await size(A, 768, 1024);
ok('TL.7 768x1024 portrait: the usual 72 px rail', await layout(A) === 'side' && (await rect(A, '.app-side'))?.w === 72, JSON.stringify(await rect(A, '.app-side')));

// A Samsung tablet browsing with "desktop site" on calls itself Linux; its touch screen says it is an Android device.
const linux = 'Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36';
const device = async touch => {
  await A.send('Emulation.setTouchEmulationEnabled', touch ? { enabled: true, maxTouchPoints: 5 } : { enabled: false });
  return A.ev(`window.relayMessenger.ui.device()`);
};
await A.send('Emulation.setUserAgentOverride', { userAgent: linux });
const touched = await device(true), untouched = await device(false);
ok('TL.8 a desktop-site browser on a touch screen counts as Android (notifications work there); without touch it is a desktop', touched === 'android' && untouched === 'desktop', JSON.stringify([touched, untouched]));

await size(A, 412, 892);
await closeAll();
done();
