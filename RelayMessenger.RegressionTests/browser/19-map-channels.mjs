// MX: the map and channels. Every channel is shown by default and can be unchecked in the Layers panel; nodes heard on an
// unchecked channel leave the map; "Show all" brings them back; the choice survives a reload. Node pins have an age line, our
// own pin is the browser's current fix at full precision (only while location is on), and a node with a position shows a small
// map in its details (none without a position) and a "Show on map" button. A waypoint is sent to places ticked in a list:
// changed or deleted, it changes in all of them (a channel on Broadcast and a message with a second web app, B).
// Like 11-map there is no internet: the style requests are stubbed. Both channels are on Broadcast; the admin approves LongFast's
// history first. Fake radios put CH1 on LongFast, CH2 on a private channel (Hike19) and CH3 (no position) on LongFast. CH4
// (LongFast) talks while the browser is closed (MX.0).
import crypto from 'node:crypto';
import { writeFileSync } from 'node:fs';
import path from 'node:path';
import { open, ok, done, closeAll, sleep, radio, radioKey, stubMapHost, accentRgb, waitSynced, syncState, A_URL, B_URL, RUN, shareLocation, askApproval, channelSpec, broadcastChannel, identity, contactLink, openContactLink, say } from './lib.mjs';
import { listen, openDefaultKey } from './keyless-radio.mjs';

const HIKE = 'Hike19';
const KEY = crypto.randomBytes(16).toString('base64');
const FIX = { latitude: 40.00507, longitude: -105.25013 };
const chans = JSON.stringify([
  broadcastChannel('LongFast', 'AQ==', 0, { BroadcastPosition: false, PositionRequests: false }),
  // Hike only answers requests at first, so our pin is up before our position goes out (MX.3); MX.3b makes it the sharing channel.
  broadcastChannel(HIKE, KEY, 1, { BroadcastPosition: false, PositionRequests: true }),
]);
const init = `try { if (!sessionStorage.getItem('staged19')) { sessionStorage.setItem('staged19', '1'); localStorage.setItem('mesh_channels', ${JSON.stringify(chans)}); localStorage.removeItem('location_sharing'); localStorage.removeItem('position_sent'); localStorage.removeItem('map_moved'); localStorage.setItem('mesh_participating', '1'); } } catch {}`; // once per tab: a reload must keep what the test changed

const chipTexts = p => p.ev(`[...document.querySelectorAll('.map-node-chip')].map(e => e.textContent)`);
const hasChip = async (p, t) => (await chipTexts(p)).includes(t);
const popupText = p => p.ev(`document.querySelector('.maplibregl-popup-content')?.innerText ?? ''`);
const clickChip = (p, t) => p.ev(`[...document.querySelectorAll('.map-node-chip')].find(e => e.textContent === ${JSON.stringify(t)})?.click()`);
const panel = p => p.ev(`document.querySelector('.map-layers-panel') !== null`);
const toggleLayers = p => p.ev(`document.querySelector('.map-toolbar [aria-label="Layers"]').click()`).then(() => sleep(500));
const box = (p, i) => p.ev(`(()=>{const c=document.querySelector('[data-testid=map-channel-${i}]'); return c ? { checked: c.checked } : null})()`);
const clickBox = async (p, i) => { await p.ev(`document.querySelector('[data-testid=map-channel-${i}]').click()`); await sleep(1500); };
const toolbarCount = p => p.ev(`document.querySelector('.map-toolbar-status')?.textContent.trim() ?? ''`);
// The channels saved with ShowOnMap false (the flag lives on the channel in mesh_channels).
const unchecked = p => p.ev(`JSON.stringify(JSON.parse(localStorage.getItem('mesh_channels') || '[]').filter(c => c.ShowOnMap === false).map(c => c.Name))`);
const click = (p, x, y, button = 'left') => p.send('Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button, clickCount: 1 })
  .then(() => p.send('Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button, clickCount: 1 }));
const bare = (p, fx, fy) => p.ev(`(()=>{const m=document.querySelector('#map').getBoundingClientRect(); for (let i=0;i<40;i++){ const x=Math.round(m.left+m.width*${fx}+(i%8)*14), y=Math.round(m.top+m.height*${fy}+Math.floor(i/8)*14); const e=document.elementFromPoint(x,y); if(e&&e.classList.contains('maplibregl-canvas')) return {x,y}; } return null})()`);

await closeAll();
const c1 = radioKey('MC1'), c2 = radioKey('MC2'), c3 = radioKey('MC3');
// CH4 reports its place while no browser is connected. LongFast's history is approved, and the browser has joined it before
// (history is served from then on), so the server stores it and the app streams it at the next connect. A seed of its own, so a
// node saved by an earlier run cannot stand in.
const approved = askApproval('history', channelSpec('LongFast', 'AQ=='));
let A = await open(A_URL, { seed: false, init, geo: FIX });
await A.tab('Conversations');
const known = await A.waitFor(`!![...document.querySelectorAll('.conv-card')].find(c => c.querySelector('.conv-title')?.textContent.trim() === 'LongFast')?.querySelector('[data-testid=conv-mark-history]')`, 20000);
const joined = await waitSynced(A);
await sleep(3000);
await A.close();
await sleep(1000);
const c4seed = 'MC4' + crypto.randomBytes(3).toString('hex');
radio('nodeinfo', 'canon', c4seed, 'Chan Four', '--short', 'CH4');
radio('position', 'canon', c4seed, '40.0300', '-105.2900');
A = await open(A_URL, { seed: false, init, geo: FIX });
await stubMapHost(A);
// MX.0: the Map tab has not been opened in this tab; the pin must come from the connect stream alone.
const synced = await waitSynced(A);
const mapDrawn = await A.ev(`!!document.querySelector('.maplibregl-canvas, .map-node-chip')`); // MapLibre loads, and chips are made, only once the Map tab has been opened
// 50 m away from 11-map's radios: nodes on one spot share a pin. These talk live, after the page is connected (Hike19's history is not approved, so it only arrives live).
radio('nodeinfo', 'canon', 'MC1', 'Chan One', '--short', 'CH1');
radio('position', 'canon', 'MC1', '40.0155', '-105.2700');
radio('nodeinfo', 'canon', 'MC2', 'Chan Two', '--short', 'CH2', '--channel', `${HIKE}:${KEY}`);
radio('position', 'canon', 'MC2', '40.0205', '-105.2800', '--channel', `${HIKE}:${KEY}`);
radio('nodeinfo', 'canon', 'MC3', 'Chan Three', '--short', 'CH3');

await A.tab('Map');
await A.waitFor(`window.relayMessenger?.meshMap?.inspect?.()?.styleReady === true`, 60000);
await A.waitFor(`document.querySelectorAll('.map-node-chip').length >= 2`, 30000);
ok('MX.0 a position sent while the browser was closed is already a pin when the Map tab is opened for the first time (streamed at connect, no map fetch)',
  approved.code === 0 && known && joined && synced && !mapDrawn && await hasChip(A, 'CH4'), `${approved.out}; joined ${known} ${joined}, synced ${synced}, map drawn before ${mapDrawn}, chips ${JSON.stringify(await chipTexts(A))}`);
ok('MX.1 with every channel shown by default, nodes heard on LongFast and on the private channel are both on the map (CH3 has no position)',
  await hasChip(A, 'CH1') && await hasChip(A, 'CH2') && !(await hasChip(A, 'CH3')) && !(await hasChip(A, c3.node.slice(-4))), JSON.stringify(await chipTexts(A)));
ok('MX.1b each node is a pin (.map-node-pin) holding its chip and, for another node, an age line with a clock', await A.ev(`(()=>{
  const pins = [...document.querySelectorAll('.map-node-pin')].filter(p => !p.querySelector('.map-node-chip-me'));
  return pins.length >= 2 && pins.every(p => p.querySelector('.map-node-chip') && p.querySelector('.map-node-age .bi-clock') && !p.querySelector('.map-node-age').hidden && /^(now|\\d+[mhd])$/.test(p.querySelector('.map-node-age').textContent.trim())); })()`),
  await A.ev(`[...document.querySelectorAll('.map-node-age')].map(e => e.textContent.trim()).join(',')`));

// The map has no history notice of its own any more: sync problems show on the Connection tab (syncState goes back to the Map tab).
const sync = await syncState(A);
ok('MX.1c history loads fine: the Connection tab\'s sync row is not failed (no Retry)', sync.state !== 'failed' && !sync.retry, JSON.stringify(sync));

// Our own pin: the browser's current fix, only while location is on.
ok('MX.2 location is off: no pin of our own', !(await A.ev(`!!document.querySelector('.map-node-chip-me')`)));
await A.tab('Conversations');
await shareLocation(A);
await A.tab('Map');
const meUp = await A.waitFor(`!!document.querySelector('.map-node-chip-me')`, 20000);
await A.ev(`document.querySelector('.map-node-chip-me')?.click()`); await sleep(600);
const mine = await popupText(A);
// Our pin's age line: a broadcast icon and the time since we last broadcast our position (not the fix's age).
const myAge = `document.querySelector('.map-node-chip-me')?.closest('.map-node-pin')?.querySelector('.map-node-age')`;
ok('MX.3 location on: our pin shows the browser\'s fix at full precision (Hike answers requests rounded to 13 bits)',
  meUp && mine.includes('40.00507, -105.25013') && /\(you\)/.test(mine), mine.replace(/\n/g, ' | '));
ok('MX.3a nothing broadcast yet this visit: our age line is hidden and the popup says "Last broadcast: not yet"',
  await A.ev(`(()=>{ const a = ${myAge}; return !!a && a.hidden && !!a.querySelector('.bi-broadcast'); })()`) && /Last broadcast: not yet/.test(mine),
  `${await A.ev(`${myAge}?.outerHTML ?? 'none'`)} | ${mine.replace(/\n/g, ' | ')}`);
await A.ev(`document.querySelector('.maplibregl-popup .map-info-close')?.click()`);
// Make Hike the broadcast channel (Settings → Position → Broadcast position channel): it broadcasts at once.
await A.tab('Settings');
await A.ev(`[...document.querySelectorAll('.pref-acc-head.pref-link')].find(b=>b.textContent.includes('Position'))?.click()`); await sleep(600);
await A.ev(`document.querySelector('[data-testid=position-channel-row]')?.click()`); await sleep(600);
await A.ev(`document.querySelector('[data-testid=position-pick-1]')?.click()`); await sleep(600);
await A.ev(`document.querySelector('[data-testid=position-picker-done]')?.click()`); await sleep(400);
await A.ev(`[...document.querySelectorAll('.pref-acc-head.pref-link')].find(b=>b.textContent.includes('Position'))?.click()`); await sleep(400); // fold it again for MX.4
await A.tab('Map');
const shown = await A.waitFor(`(()=>{ const a = ${myAge}; return !!a && !a.hidden && a.textContent.trim() === 'now'; })()`, 20000);
await A.ev(`document.querySelector('.map-node-chip-me')?.click()`); await sleep(600);
const mine2 = await popupText(A);
ok('MX.3b after our first broadcast the line shows "now" with the broadcast icon ("Last position broadcast"), and the popup "Last broadcast: just now"',
  shown && await A.ev(`(()=>{ const a = ${myAge}; return !!a.querySelector('.bi-broadcast') && !a.querySelector('.bi-clock') && a.title === 'Last position broadcast'; })()`) && /Last broadcast: just now/.test(mine2),
  `${await A.ev(`${myAge}?.outerHTML ?? 'none'`)} | ${mine2.replace(/\n/g, ' | ')}`);
await A.ev(`document.querySelector('.maplibregl-popup .map-info-close')?.click()`);
await A.tab('Settings');
await A.ev(`[...document.querySelectorAll('.pref-acc-head.pref-link')].find(b=>b.textContent.includes('Position'))?.click()`); await sleep(600);
await A.ev(`[...document.querySelectorAll('.pref-row')].find(r=>r.textContent.includes('Share my location'))?.querySelector('input[role=switch]')?.click()`); await sleep(1000);
await A.tab('Map');
ok('MX.4 switching location off removes our pin', await A.waitFor(`!document.querySelector('.map-node-chip-me')`, 10000));
await A.tab('Conversations');
await shareLocation(A);
await A.tab('Map');
await A.waitFor(`!!document.querySelector('.map-node-chip-me')`, 20000);

// The Channels section of the Layers panel.
await toggleLayers(A);
ok('MX.5 the Layers panel has a Channels section with a checkbox per channel, all checked',
  JSON.stringify([await box(A, 0), await box(A, 1)]) === '[{"checked":true},{"checked":true}]', JSON.stringify([await box(A, 0), await box(A, 1)]));
ok('MX.5b the channel that shares our position is marked (only it), and each channel has its own stored/not-stored status',
  await A.ev(`!!document.querySelector('[data-testid=map-channel-broadcast-1]') && !document.querySelector('[data-testid=map-channel-broadcast-0]')`)
  && await A.ev(`['0','1'].every(i => !!document.querySelector('[data-testid=map-channel-status-' + i + ']')?.getAttribute('aria-label'))`), await A.ev(`document.querySelector('[data-testid=map-channels]')?.innerText.replace(/\\n/g, ' | ')`));
ok('MX.5e each channel is one line: the name, then icons only',
  await A.ev(`['0','1'].every(i => { const s = document.querySelector('[data-testid=map-channel-status-' + i + ']'); if (s.parentElement.textContent.trim() !== s.parentElement.querySelector('.map-channel-name').textContent.trim()) return false; const n = s.parentElement.querySelector('.map-channel-name').getBoundingClientRect(), r = s.getBoundingClientRect(); return r.left >= n.right && r.top < n.bottom && r.bottom > n.top; })`));
// The cloud follows the load switch: stored and loading = filled green (LongFast's history is approved; Hike19's is not), not stored = slashed grey.
const cloudOf = i => A.ev(`(()=>{const e=document.querySelector('[data-testid=map-channel-status-${i}]'); return e ? { icon: e.className, color: getComputedStyle(e).color, label: e.getAttribute('aria-label') } : null})()`);
await A.waitFor(`document.querySelector('[data-testid=map-channel-status-0]')?.classList.contains('bi-cloud-check-fill')`, 15000);
const [c0, c1c, accent] = [await cloudOf(0), await cloudOf(1), await accentRgb(A)];
ok('MX.5f the stored channel (LongFast, approved by the admin) has the filled cloud in the accent green, the unstored one (Hike19) the slashed cloud in grey',
  /bi-cloud-check-fill/.test(c0?.icon) && c0.color === accent && /stored, loading/.test(c0.label) && /bi-cloud-slash/.test(c1c?.icon) && c1c.color !== accent && /not stored/.test(c1c.label), JSON.stringify([c0, c1c, accent]));
ok('MX.5c "Show all" is disabled while every channel is checked', await A.ev(`document.querySelector('[data-testid=map-channels-all]').disabled === true`));
const before = await toolbarCount(A);

// Unchecking a channel removes its nodes (and only its nodes).
await clickBox(A, 1);
ok('MX.6 unchecking the private channel removes CH2 from the map and keeps CH1; the count follows',
  !(await hasChip(A, 'CH2')) && await hasChip(A, 'CH1') && await toolbarCount(A) !== before, `${JSON.stringify(await chipTexts(A))} ${before} -> ${await toolbarCount(A)}`);
ok('MX.6b the choice is saved on this device (ShowOnMap false on that channel in mesh_channels)', /Hike19/.test(await unchecked(A) ?? '') && !/LongFast/.test(await unchecked(A) ?? ''), String(await unchecked(A)));
ok('MX.6c "Show all" is available now', await A.ev(`document.querySelector('[data-testid=map-channels-all]').disabled === false`));
// The choice survives a reload.
await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(5000);
await A.tab('Map'); await A.waitFor(`window.relayMessenger?.meshMap?.inspect?.()?.styleReady === true`, 60000); await sleep(2500);
await toggleLayers(A);
ok('MX.7 after a reload the private channel is still unchecked and CH2 is still off the map', (await box(A, 1))?.checked === false && !(await hasChip(A, 'CH2')) && await hasChip(A, 'CH1'), JSON.stringify(await chipTexts(A)));
await A.ev(`document.querySelector('[data-testid=map-channels-all]').click()`); await sleep(2500);
ok('MX.8 "Show all" checks every channel again and CH2 is back (no node was lost while it was hidden)', (await box(A, 0))?.checked && (await box(A, 1))?.checked && await hasChip(A, 'CH2') && await A.ev(`document.querySelector('[data-testid=map-channels-all]').disabled === true`), JSON.stringify(await chipTexts(A)));
await clickChip(A, 'CH2'); await sleep(600);
const pop = await popupText(A);
ok('MX.9 a pin\'s popup names the channel of its position and its age', /Channel: Hike19/.test(pop) && /Position: /.test(pop) && /Last heard/.test(pop), pop.replace(/\n/g, ' | '));
await A.ev(`document.querySelector('.maplibregl-popup .map-info-close')?.click()`); await sleep(300);
await toggleLayers(A);

// The waypoint editor lists the places to tick: a new one has the channel that shares our position ticked; one that exists shows
// where it went, and that cannot be changed.
const places = () => A.ev(`[...document.querySelectorAll('[data-testid=waypoint-place]')].map(i => ({ place: i.dataset.place, checked: i.checked, disabled: i.disabled }))`);
const setName = name => A.ev(`(()=>{const i=document.querySelector('#wpe-name'); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(i,${JSON.stringify(name)}); i.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);
const editButton = `[...document.querySelectorAll('.maplibregl-popup button')].some(b => b.textContent.includes('Edit'))`;
const marker = title => `document.querySelector('.map-waypoint[title=${JSON.stringify(title)}]')`;
/** Opens the editor of the waypoint named `title`. The marker can be redrawn right after sending, so the popup is opened again until its Edit button is there. */
const editWaypoint = async title => {
  for (let i = 0; i < 5 && !(await A.ev(editButton)); i++) { await A.ev(`${marker(title)}?.click()`); await A.waitFor(editButton, 2000); }
  await A.clickText('.maplibregl-popup button', 'Edit');
  return A.waitFor(`!!document.querySelector('[data-testid=waypoint-to]')`, 10000);
};
const spot = await bare(A, 0.15, 0.3);
await click(A, spot.x, spot.y, 'right'); await sleep(1000);
await A.waitFor(`!!document.querySelector('[data-testid=waypoint-place][data-place="LongFast"]')`, 10000);
const listed = (await places()).filter(p => !p.place.startsWith('!'));
ok('MX.10 the new-waypoint editor lists every channel to tick, with the channel that shares our position ticked',
  JSON.stringify(listed.map(p => [p.place, p.checked, p.disabled])) === JSON.stringify([['LongFast', false, false], [HIKE, true, false]]), JSON.stringify(listed));
await setName('Camp Nineteen'); await sleep(300);
await A.clickText('.wpe-actions button', 'Send'); await sleep(1500);
// Pick it by name: 11-map's "Camp Site" (LongFast) is on the map too.
await A.waitFor(`!!${marker('Camp Nineteen')}`, 10000);
await editWaypoint('Camp Nineteen');
const edit = await places();
ok('MX.11 editing a waypoint shows the place it was sent to, ticked and fixed',
  JSON.stringify(edit.map(p => [p.place, p.checked, p.disabled])) === JSON.stringify([[HIKE, true, true]]), JSON.stringify(edit));
await A.clickText('.wpe-actions button', 'Cancel'); await sleep(500);

// Node details: the small map (the main map's channel choice does not matter) and "Show on map"; neither without a position.
await toggleLayers(A);
await clickBox(A, 0); // LongFast off on the main map: CH1 leaves it ...
const gone = !(await hasChip(A, 'CH1'));
await A.tab('Conversations'); await A.tab('Nodes');
await A.ev(`[...document.querySelectorAll('.node-card')].find(c => c.innerText.includes('${c1.node}'))?.click()`); await sleep(1500);
const mini = await A.waitFor(`!!document.querySelector('[data-testid=node-minimap]')`, 30000);
await A.waitFor(`!!document.querySelector('[data-testid=node-minimap-zoom-in]') || !!document.querySelector('[data-testid=node-minimap-error]')`, 30000);
ok('MX.12 a node with a position shows a small map in its details, with the node on it, zoom buttons and a distance badge, even when its channel is unchecked on the main map',
  gone && mini && await A.ev(`!document.querySelector('[data-testid=node-minimap-error]') && !!document.querySelector('[data-testid=node-minimap-zoom-in]') && !!document.querySelector('[data-testid=node-minimap-zoom-out]') && !!document.querySelector('[data-testid=node-minimap-distance]')`)
  && await A.waitFor(`[...document.querySelectorAll('[data-testid=node-minimap] .map-node-chip')].some(e => e.textContent === 'CH1')`, 10000),
  `${gone} ${mini} ${await A.ev(`document.querySelector('[data-testid=node-minimap]')?.innerText.replace(/\\n/g, ' | ')`)}`);
// Beside the list on a wide, low window the details are taller than the page: they scroll, and the small map keeps its height.
const wideSize = () => A.ev(`(()=>{ const t = s => document.querySelector(s)?.getBoundingClientRect(); const d = document.querySelector('.node-detail'), m = t('[data-testid=node-minimap]'); return { map: Math.round(m.height), scrolls: d.scrollHeight > d.clientHeight }; })()`);
await A.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 700, deviceScaleFactor: 1, mobile: false }); await sleep(1000);
const wide = await wideSize();
writeFileSync(`${RUN}/node-details-wide.png`, Buffer.from((await A.send('Page.captureScreenshot', { format: 'png' })).data, 'base64'));
await A.ev(`(()=>{ const s = document.createElement('style'); s.id = 'squash'; s.textContent = '.node-detail .node-detail-body > * { flex-shrink: 1 !important; }'; document.head.append(s); return true; })()`);
const squashed = await wideSize(); // proves the window is low enough to show the fault
await A.ev(`document.querySelector('#squash').remove(); true`);
await A.send('Emulation.setDeviceMetricsOverride', { width: 412, height: 892, deviceScaleFactor: 1, mobile: true }); await sleep(800);
ok('MX.12b on a wide, low window the small map keeps its height (the details scroll)',
  wide.map === 180 && wide.scrolls && squashed.map < 180, JSON.stringify({ wide, squashed }));
await A.ev(`document.querySelector('[data-testid=node-show-on-map]')?.click()`);
const there = await A.waitFor(`(()=>{ const i = window.relayMessenger.meshMap.inspect(); return i.popupOpen && Math.abs(i.center[0] + 105.27) < 0.002 && Math.abs(i.center[1] - 40.015) < 0.002; })()`, 10000);
await sleep(2000); // a redraw after the channel came back must not move the map away again
const shownAt = await A.ev(`(()=>{ const i = window.relayMessenger.meshMap.inspect(); return { tab: document.querySelector('.app-tab.active .app-tab-label')?.textContent.trim(), center: i.center, zoom: i.zoom }; })()`);
ok('MX.13 "Show on map" opens the Map tab centred on the node with its popup open, and shows its unchecked channel again',
  there && shownAt.tab === 'Map' && Math.abs(shownAt.center[0] + 105.27) < 0.002 && Math.abs(shownAt.center[1] - 40.015) < 0.002 && shownAt.zoom >= 13.9
  && await hasChip(A, 'CH1') && /Chan One/.test(await popupText(A)) && await unchecked(A) === '[]', `${JSON.stringify(shownAt)} unchecked ${await unchecked(A)}`);
await A.ev(`history.back()`); await sleep(1000);
ok('MX.13b Back returns to the node details', await A.ev(`document.querySelector('.app-tab.active .app-tab-label')?.textContent.trim() === 'Nodes' && document.querySelector('.node-detail')?.innerText.includes('${c1.node}')`));
await A.ev(`document.querySelector('.node-back')?.click()`); await sleep(500);
await A.ev(`[...document.querySelectorAll('.node-card')].find(c => c.innerText.includes('${c3.node}'))?.click()`); await sleep(1500);
ok('MX.14 a node with no position has no small map and no "Show on map" (just "No position known")', !(await A.ev(`!!document.querySelector('[data-testid=node-minimap], [data-testid=node-show-on-map]')`)) && /No position known/.test(await A.text()), await A.ev(`document.querySelector('.node-detail')?.innerText.slice(0, 60)`));

// ---- A waypoint sent to two places: LongFast (Broadcast, a radio hears it) and a message with B, a second web app (Direct). ----
// B has only its own first channel, on Direct, so what it gets of the waypoint comes through the message.
const B = await open(B_URL, { seed: false, context: true });
await stubMapHost(B);
const b = await identity(B);
const opened = await openContactLink(A, await contactLink(B));
await say(A, 'a pin follows');
await B.tab('Conversations');
const heardA = await B.waitFor(`[...document.querySelectorAll('.conv-card[data-kind=message]')].some(c => c.innerText.includes('a pin follows'))`, 20000);
await A.tab('Map');
await A.waitFor(`window.relayMessenger?.meshMap?.inspect?.()?.styleReady === true`, 60000);
await B.tab('Map');
await B.waitFor(`window.relayMessenger?.meshMap?.inspect?.()?.styleReady === true`, 60000);
await A.send('Page.bringToFront');

const radioEar = await listen();
// The waypoints the radio heard on LongFast, decrypted (PortNum 8).
const overAir = () => radioEar.heard().filter(h => h.topic.includes('/LongFast/')).map(openDefaultKey).filter(d => d?.portnum === 8).map(d => d.payload);
const count = (p, title) => p.ev(`document.querySelectorAll('.map-waypoint[title=${JSON.stringify(title)}]').length`);
let spot2 = null; // between the pins, wherever they are drawn now
for (const [x, y] of [[0.6, 0.2], [0.1, 0.25], [0.1, 0.6], [0.5, 0.75], [0.3, 0.4]]) spot2 ??= await bare(A, x, y);
if (!spot2) { const s = await A.send('Page.captureScreenshot', { format: 'png' }); writeFileSync(path.join(RUN, 'mx15.png'), Buffer.from(s.data, 'base64')); }
await click(A, spot2.x, spot2.y, 'right'); await sleep(1000);
await A.waitFor(`!!document.querySelector('[data-testid=waypoint-place][data-place="${b.node}"]')`, 10000);
for (const place of [HIKE, 'LongFast', b.node]) { await A.ev(`document.querySelector('[data-testid=waypoint-place][data-place="${place}"]')?.click(); true`); await sleep(300); }
const ticked = (await places()).filter(p => p.checked).map(p => p.place);
const lock = await A.ev(`(() => { const i = document.querySelector('[data-testid=waypoint-locked]'); return { checked: i.checked, disabled: i.disabled }; })()`);
ok('MX.15 a channel and a message can be ticked together; a waypoint that goes to two places is locked to its maker',
  opened && heardA && JSON.stringify(ticked) === JSON.stringify(['LongFast', b.node]) && lock.checked && lock.disabled, JSON.stringify({ opened, heardA, ticked, lock }));
await setName('Camp Two'); await sleep(300);
await A.clickText('.wpe-actions button', 'Send');
const reached = await B.waitFor(`!!${marker('Camp Two')}`, 20000);
await A.waitFor(`!!${marker('Camp Two')}`, 10000);
await sleep(2000);
ok('MX.16 it reaches both: the radio hears it on LongFast, B has it from the message, and each map shows one pin',
  reached && await count(A, 'Camp Two') === 1 && await count(B, 'Camp Two') === 1 && overAir().some(p => p.includes(Buffer.from('Camp Two'))), JSON.stringify({ reached, a: await count(A, 'Camp Two'), b: await count(B, 'Camp Two'), air: overAir().length }));
const detailsButton = `[...document.querySelectorAll('.maplibregl-popup button')].some(b => b.textContent.includes('Details'))`;
for (let i = 0; i < 5 && !(await A.ev(detailsButton)); i++) { await A.ev(`${marker('Camp Two')}?.click()`); await A.waitFor(detailsButton, 2000); }
await A.clickText('.maplibregl-popup button', 'Details');
const statuses = () => A.ev(`[...document.querySelectorAll('[data-testid=pin-place]')].map(e => [e.dataset.place, e.querySelector('[data-testid=pin-status]')?.textContent.trim()])`);
await A.waitFor(`[...document.querySelectorAll('[data-testid=pin-status]')].some(e => e.dataset.status === 'Confirmed')`, 15000);
const told = await statuses();
ok('MX.16b the pin\'s details: "Delivered to mesh" in the channel, and the message says that the other person\'s device has it',
  told.length === 2 && told.some(([p, s]) => p === 'LongFast' && s === 'Delivered to mesh') && told.some(([p, s]) => p !== 'LongFast' && s === 'Delivered to recipient'), JSON.stringify(told));
await A.ev(`[...document.querySelectorAll('dialog button, [role=dialog] button')].find(b => b.textContent.trim() === 'Close')?.click(); true`); await sleep(500);

await editWaypoint('Camp Two');
const both = await places();
await setName('Camp Moved'); await sleep(300);
await A.clickText('.wpe-actions button', 'Send');
const changed = await B.waitFor(`!!${marker('Camp Moved')} && !${marker('Camp Two')}`, 20000);
await sleep(2000);
ok('MX.17 a change shows both places, ticked and fixed, and reaches both',
  JSON.stringify(both.map(p => p.place).sort()) === JSON.stringify(['LongFast', b.node].sort()) && both.every(p => p.checked && p.disabled)
  && changed && await count(A, 'Camp Moved') === 1 && overAir().some(p => p.includes(Buffer.from('Camp Moved'))), JSON.stringify({ both, changed, air: overAir().length }));

await editWaypoint('Camp Moved');
await A.ev(`document.querySelector('.wpe-delete').click(); true`); await sleep(500);
await A.ev(`document.querySelector('.wpe-delete').click(); true`);
const goneB = await B.waitFor(`!${marker('Camp Moved')}`, 20000);
await sleep(2000);
// Meshtastic deletes a waypoint by sending it again with expire = 1 (field 4).
ok('MX.18 a delete takes it off both: B\'s map and ours, and the radio hears it expired',
  goneB && await count(A, 'Camp Moved') === 0 && overAir().some(p => p.includes(Buffer.from('Camp Moved')) && p.includes(Buffer.from([0x20, 0x01]))), JSON.stringify({ goneB, air: overAir().length }));
radioEar.close();
await B.close();

// Leave the browser as it was.
await A.ev(`localStorage.removeItem('mesh_channels'); localStorage.removeItem('location_sharing'); true`);
await A.send('Browser.resetPermissions');
await A.send('Emulation.clearGeolocationOverride');
done();
