// MP: the Map tab (MapLibre GL): node pins, popups, the docked chat, waypoints (sent to places ticked in a list), KML,
// overlays and the light and dark maps. Needs WebGL 2 (the stack starts Chromium with SwiftShader) and no internet: every
// request to the tile host is answered locally with a minimal style (lib.mjs stubMapHost) and any other outside request is
// refused, which the script checks at the end. Fake radios put positioned nodes on the primary channel; the map's own
// state is read through window.relayMessenger.meshMap.inspect() (a WebGL canvas cannot be read).
import fs from 'node:fs';
import path from 'node:path';
import { open, ok, done, closeAll, sleep, radio, radioKey, A_URL, RUN, stubMapHost, watchResources, shareLocation } from './lib.mjs';

const origin = new URL(A_URL).origin;
const LIGHT = '#e8e0d0', DARK = '#101820';
const insp = A => A.ev(`window.relayMessenger?.meshMap?.inspect?.() ?? null`);
const rect = (A, sel) => A.ev(`(()=>{const e=document.querySelector(${JSON.stringify(sel)}); if(!e) return null; const r=e.getBoundingClientRect(); return {l:r.left,t:r.top,w:r.width,h:r.height}})()`);
const view = A => A.ev(`document.querySelector('.app-bar-title')?.textContent?.trim()`);
// The pin wrapper (.map-node-pin) carries the title; the chip inside it the text and colour.
const chips = A => A.ev(`[...document.querySelectorAll('.map-node-chip')].map(e=>({text:e.textContent, bg:e.style.background.replace(/\\s/g,''), me:e.classList.contains('map-node-chip-me'), title:e.closest('.map-node-pin')?.title ?? e.title}))`);
const rgb = node => { const n = parseInt(node.slice(1), 16); return `rgb(${(n >> 16) & 255},${(n >> 8) & 255},${n & 255})`; };
const popupText = A => A.ev(`document.querySelector('.maplibregl-popup-content')?.innerText ?? ''`);
const mapLibFiles = async () => (await resources()).filter(n => n.includes('maplibre'));
const click = (A, x, y, button = 'left') => A.send('Input.dispatchMouseEvent', { type: 'mousePressed', x, y, button, clickCount: 1 })
  .then(() => A.send('Input.dispatchMouseEvent', { type: 'mouseReleased', x, y, button, clickCount: 1 }));
const clickChip = (A, text) => A.ev(`[...document.querySelectorAll('.map-node-chip')].find(e=>e.textContent===${JSON.stringify(text)})?.click()`);
const toggle = async (A, label) => { await A.ev(`[...document.querySelectorAll('.map-overlay-option')].find(l=>l.textContent.includes(${JSON.stringify(label)}))?.querySelector('input').click()`); await sleep(1200); };
const hasLayer = async (A, re) => ((await insp(A))?.layers ?? []).some(l => re.test(l));

await closeAll();
const m1 = radioKey('M1'), m2 = radioKey('M2'), m3 = radioKey('M3');
const A = await open(A_URL);
// "Me" is the browser's current fix, so location must be allowed before the app starts (it reads the permission at load).
await A.send('Browser.grantPermissions', { origin, permissions: ['geolocation'] });
await A.send('Emulation.setGeolocationOverride', { latitude: 40.0050, longitude: -105.2500, accuracy: 10 });
await A.ev(`localStorage.removeItem('location_sharing'); true`);
const resources = await watchResources(A);
// The radios talk after the page is connected (the live path; 19-map-channels also sends one while the browser is closed).
// M1 and M2 announce themselves (a key, so Message works); M3 only reports a position (no key, no names).
radio('nodeinfo', 'canon', 'M1', 'Mapper One', '--short', 'MP1');
radio('nodeinfo', 'canon', 'M2', 'Mapper Two', '--short', 'MP2');
radio('position', 'canon', 'M1', '40.0150', '-105.2700', '--precision', '16');
radio('position', 'canon', 'M2', '40.0200', '-105.2800');
radio('position', 'canon', 'M3', '40.0100', '-105.2600');
radio('neighbors', 'canon', 'M1', `${m2.node}:6.5`);

const stub = await stubMapHost(A, { light: LIGHT, dark: DARK });
await A.ev(`localStorage.removeItem('map_chat_docked'); localStorage.removeItem('map_overlays'); true`);
await A.tab('Settings'); await A.tab('Nodes'); await A.tab('Conversations');
ok('MP.1 the map library is not downloaded before the Map tab is first opened', (await mapLibFiles()).length === 0 && !(await A.ev(`!!document.querySelector('link[href*="maplibre"]')`)), `${(await mapLibFiles()).length} requests`);

// My own place: the browser's fix, shown as the "me" chip once sharing is on.
await shareLocation(A);

await A.tab('Map');
const up = await A.waitFor(`document.querySelector('#map .maplibregl-canvas') !== null`, 60000);
ok('MP.2 the map starts: a MapLibre canvas, no error overlay', up && !(await A.ev(`!!document.querySelector('.map-overlay-message')`)), (await A.ev(`document.querySelector('.map-overlay-message')?.innerText ?? ''`)));
await A.waitFor(`window.relayMessenger?.meshMap?.inspect?.()?.styleReady === true`, 30000);
const files = await mapLibFiles();
ok('MP.3 MapLibre comes from lib/maplibre-gl-6.21.0/ on this origin, after the tab was opened', files.length >= 2 && files.every(f => f.startsWith(`${origin}/lib/maplibre-gl-6.21.0/`)) && files.some(f => /maplibre-gl(\.\w+)?\.mjs$/.test(f)) && files.some(f => f.endsWith('maplibre-gl.css')), files.join(' '));
let s = await insp(A);
ok('MP.4 the light style loads (the stub from the tile host)', s?.styleReady && s.background === LIGHT && s.layers.includes('background'), JSON.stringify(s?.background));

// Nodes: short names and colours.
await A.waitFor(`document.querySelectorAll('.map-node-chip').length >= 4`, 30000);
const cs = await chips(A);
const by = t => cs.find(c => c.text === t);
ok('MP.5 positioned nodes are chips with their short names', !!by('MP1') && !!by('MP2'), JSON.stringify(cs.map(c => c.text)));
ok('MP.6 a chip is coloured by its node number', by('MP1')?.bg === rgb(m1.node) && by('MP2')?.bg === rgb(m2.node), `${by('MP1')?.bg} ${rgb(m1.node)}`);
ok('MP.7 a node with no NodeInfo shows the last four digits of its number', cs.some(c => c.text === m3.node.slice(-4) || c.text === m3.node.slice(-4).toUpperCase()), JSON.stringify(cs.map(c => c.text)));
const me = cs.find(c => c.me);
ok('MP.8 my own position is the "me" chip', !!me && /\(you\)/.test(me.title), me?.title);
const status = await A.ev(`document.querySelector('.map-toolbar-status')?.textContent.trim()`);
ok('MP.9 the toolbar counts the nodes on the map', /^\d+ nodes? on map$/.test(status), status);

// The chip sits on its position: the map is fitted around the nodes, so every chip is inside the map box.
const box = await rect(A, '#map');
const outside = await A.ev(`[...document.querySelectorAll('.map-node-chip')].filter(e=>{const r=e.getBoundingClientRect(), m=document.querySelector('#map').getBoundingClientRect(); return !(r.left>=m.left && r.right<=m.right && r.top>=m.top && r.bottom<=m.bottom)}).map(e=>e.textContent+JSON.stringify(e.getBoundingClientRect()))`);
ok('MP.10 the map is fitted: every chip is inside the map', outside.length === 0 && box.w > 0 && box.h > 0, JSON.stringify({ box, outside }));

// Popup of a chip: details, Message (enabled with a key, disabled without).
await clickChip(A, 'MP1'); await sleep(600);
let pt = await popupText(A);
const msgDisabled = t => A.ev(`(()=>{const p=document.querySelector('.maplibregl-popup-content'); const b=[...p.querySelectorAll('button')].find(b=>b.textContent.includes('Message')); return b ? b.disabled : null})()`);
ok('MP.11 a chip opens a popup with the name, the number and the position', /Mapper One/.test(pt) && pt.includes(m1.node) && /40\.01500, -105\.27000/.test(pt) && /Node details/.test(pt), pt.replace(/\n/g, ' | '));
ok('MP.12 Message is enabled for a node whose public key is known', await msgDisabled(A) === false);
await A.ev(`document.querySelector('.maplibregl-popup .map-info-close').click()`); await sleep(300);
ok('MP.13 the popup\'s close button closes it', !(await A.ev(`!!document.querySelector('.maplibregl-popup')`)));
await clickChip(A, m3.node.slice(-4)) || await clickChip(A, m3.node.slice(-4).toUpperCase()); await sleep(600);
ok('MP.14 Message is disabled for a node without a known key', await msgDisabled(A) === true);

// Node details: the Nodes tab, on that node.
await clickChip(A, 'MP2'); await sleep(500);
ok('MP.15 "Node details" opens the node on the Nodes tab', await A.clickText('.maplibregl-popup button', 'Node details') && await A.waitFor(`document.querySelector('.app-bar-title')?.textContent?.trim()==='Nodes'`, 8000) && /Mapper Two/.test(await A.text()), await view(A));
await A.tab('Map'); await sleep(800);

// Message with the chat docked: the DM opens inside the Map tab.
await A.ev(`document.querySelector('.map-toolbar [aria-label="Chat on the map"]').click()`); await sleep(1500);
await clickChip(A, 'MP1'); await sleep(500);
await A.clickText('.maplibregl-popup button', 'Message'); await sleep(2000);
ok('MP.16 "Message" opens the DM in the chat docked on the map', await view(A) === 'Map' && /Mapper One|MP1/.test(await A.ev(`document.querySelector('.map-chat .conv-thread .conv-header-title')?.textContent ?? ''`)), await A.ev(`document.querySelector('.map-chat .conv-thread .conv-header-title')?.textContent ?? ''`));
// The map resizes with the chat: a phone stacks it (the map is shorter), a wide screen puts it beside (the map is narrower).
const dockedSize = await insp(A);
await A.ev(`document.querySelector('.map-toolbar [aria-label="Chat on the map"]').click()`); await sleep(1500);
const freeSize = await insp(A);
ok('MP.17 the map resizes when the chat is docked (phone: shorter)', dockedSize.height < freeSize.height - 100 && dockedSize.width === freeSize.width && Math.abs((await rect(A, '#map')).h - freeSize.height) < 1, `${dockedSize.height} -> ${freeSize.height}`);
await A.send('Emulation.setDeviceMetricsOverride', { width: 1280, height: 800, deviceScaleFactor: 1, mobile: false }); await sleep(1000);
const wideFree = await insp(A);
await A.ev(`document.querySelector('.map-toolbar [aria-label="Chat on the map"]').click()`); await sleep(1500);
const wideDocked = await insp(A);
ok('MP.18 the map resizes when the chat is docked (wide: narrower)', wideDocked.width < wideFree.width - 300 && Math.abs(wideDocked.height - wideFree.height) < 3, `${wideFree.width} -> ${wideDocked.width}`);
await A.ev(`document.querySelector('.map-toolbar [aria-label="Chat on the map"]').click()`); await sleep(800);
await A.send('Emulation.setDeviceMetricsOverride', { width: 412, height: 892, deviceScaleFactor: 1, mobile: true }); await sleep(1000);

// Waypoints: right-click (mouse) or long press (touch) on the map opens the editor; sending shows the waypoint.
const mb = await rect(A, '#map');
// A place on the bare map: not under a chip, a waypoint or a control.
const bare = (fx, fy) => A.ev(`(()=>{const m=document.querySelector('#map').getBoundingClientRect(); for (let i=0;i<40;i++){ const x=Math.round(m.left+m.width*${fx}+(i%8)*14), y=Math.round(m.top+m.height*${fy}+Math.floor(i/8)*14); const e=document.elementFromPoint(x,y); if(e&&e.classList.contains('maplibregl-canvas')) return {x,y}; } return null})()`);
const spot = await bare(0.15, 0.3);
await click(A, spot.x, spot.y, 'right'); await sleep(1000);
const editor = () => A.ev(`document.querySelector('.wpe')?.innerText ?? ''`);
let ed = await editor();
// "Send to" is a list to tick; a new waypoint has the channel that shares our position ticked (LongFast, seeded by open()).
await A.waitFor(`!!document.querySelector('[data-testid=waypoint-place][data-place="LongFast"]')`, 10000);
const ticked = await A.ev(`[...document.querySelectorAll('[data-testid=waypoint-place]')].filter(i => i.checked).map(i => i.dataset.place)`);
ok('MP.19 a right-click on the map opens the new-waypoint editor at that place, with LongFast ticked under "Send to"', /New waypoint/.test(ed) && /\d+\.\d{5}, -?\d+\.\d{5}/.test(ed) && /Send to/.test(ed) && JSON.stringify(ticked) === '["LongFast"]', `${ed.replace(/\n/g, ' | ')} ${JSON.stringify(ticked)}`);
await A.ev(`(()=>{const i=document.querySelector('#wpe-name'); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(i,'Camp Site'); i.dispatchEvent(new Event('input',{bubbles:true}));})()`); await sleep(300);
await A.clickText('.wpe-actions button', 'Send'); await sleep(1500);
const wpUp = await A.waitFor(`document.querySelector('.map-waypoint') !== null`, 10000);
ok('MP.20 the sent waypoint shows on the map', wpUp && !(await editor()), await A.ev(`document.querySelector('.map-waypoint')?.title ?? ''`));
await A.ev(`document.querySelector('.map-waypoint').click()`); await sleep(600);
pt = await popupText(A);
ok('MP.21 the waypoint popup shows its name, who made it and where it was sent, and offers Edit', /Camp Site/.test(pt) && /By you/.test(pt) && /In: LongFast/.test(pt) && /Edit/.test(pt), pt.replace(/\n/g, ' | '));
await A.clickText('.maplibregl-popup button', 'Edit'); await sleep(800);
ok('MP.22 Edit opens the editor for that waypoint', /Edit waypoint/.test(await editor()) && await A.ev(`document.querySelector('#wpe-name')?.value`) === 'Camp Site');
await A.clickText('.wpe-actions button', 'Cancel'); await sleep(500);
// A long press with a finger (touch) does the same.
await A.send('Emulation.setTouchEmulationEnabled', { enabled: true, maxTouchPoints: 1 });
const spot2 = await bare(0.2, 0.7);
await A.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x: spot2.x, y: spot2.y }] });
await sleep(900);
await A.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
await sleep(800);
ok('MP.23 a long press (touch) on the map opens the new-waypoint editor', /New waypoint/.test(await editor()), (await editor()).replace(/\n/g, ' | '));
await A.clickText('.wpe-actions button', 'Cancel'); await sleep(500);

// KML: import a small layer through the Layers panel (a packaged layer ships with the app too).
await A.ev(`document.querySelector('.map-toolbar [aria-label="Layers"]').click()`); await sleep(600);
const kmlFile = path.join(RUN, 'map-test.kml');
fs.writeFileSync(kmlFile, `<?xml version="1.0" encoding="UTF-8"?><kml xmlns="http://www.opengis.net/kml/2.2"><Document><name>Test layer</name>
<Placemark><name>Test park</name><Polygon><outerBoundaryIs><LinearRing><coordinates>-105.30,40.00,0 -105.29,40.00,0 -105.29,40.01,0 -105.30,40.01,0 -105.30,40.00,0</coordinates></LinearRing></outerBoundaryIs></Polygon></Placemark>
<Placemark><name>Test point</name><Point><coordinates>-105.295,40.015,0</coordinates></Point></Placemark></Document></kml>`);
const kmlBefore = (await insp(A)).layers.filter(l => /^rm-1-kml-/.test(l)).length;
const { root } = await A.send('DOM.getDocument', {});
const { nodeId } = await A.send('DOM.querySelector', { nodeId: root.nodeId, selector: '.map-layer-import input[type=file]' });
await A.send('DOM.setFileInputFiles', { nodeId, files: [kmlFile] });
const kmlUp = await A.waitFor(`window.relayMessenger.meshMap.inspect().layers.filter(l=>/^rm-1-kml-/.test(l)).length > ${kmlBefore}`, 60000); // on a fresh profile the packaged layer is being parsed too (see MP.26)
s = await insp(A);
ok('MP.24 an imported KML layer is drawn: a GeoJSON source and fill, line and circle layers', kmlUp && s.sources.some(x => /^rm-kml-/.test(x)) && ['fill', 'line', 'circle'].every(k => s.layers.some(l => l.startsWith('rm-1-kml-') && l.endsWith('-' + k))), (kmlUp ? '' : 'timed out; ') + s.layers.filter(l => l.startsWith('rm-')).join(' '));
ok('MP.25 the layer is listed in the Layers panel', /Test layer/.test(await A.ev(`document.querySelector('.map-layers-panel')?.innerText ?? ''`)));
// A packaged layer starts off and is not downloaded (Map:DefaultLayers names none in Development); turned on, it is drawn.
const packagedRow = `[...document.querySelectorAll('.map-layer-row')].find(r => /included/.test(r.innerText))`;
const packaged = await A.ev(`!!${packagedRow}`);
const offAtFirst = packaged && await A.ev(`!${packagedRow}.querySelector('input[type=checkbox]').checked && /not loaded/.test(${packagedRow}.innerText)`);
if (packaged) await A.ev(`${packagedRow}.querySelector('input[type=checkbox]').click(); true`);
const drawn = packaged && await A.waitFor(`window.relayMessenger.meshMap.inspect().layers.filter(l=>/^rm-[01]-(img|kml)-/.test(l)).length > ${kmlBefore + 3}`, 60000);
ok('MP.26 a packaged layer is listed, off and not downloaded until it is turned on, then drawn', !packaged || (offAtFirst && drawn), JSON.stringify({ packaged, offAtFirst, drawn }));

// Overlays: switching them on adds their layers; off removes them.
ok('MP.27 overlays at first: the precision circles are on by default; neighbour links and the heatmap are off', await hasLayer(A, /^rm-2-prec-fill$/) && !(await hasLayer(A, /^rm-3-heat/)) && !(await hasLayer(A, /^rm-4-links/)));
ok('MP.28 precision circles (on by default) are a fill and a line layer', await hasLayer(A, /^rm-2-prec-fill$/) && await hasLayer(A, /^rm-2-prec-line$/) && (await insp(A)).sources.includes('rm-prec'));
await toggle(A, 'Neighbour links');
ok('MP.29 neighbour links add a line layer', await hasLayer(A, /^rm-4-links$/) && (await insp(A)).sources.includes('rm-links'));
await toggle(A, 'Heatmap');
ok('MP.30 the heatmap adds a heatmap layer', await hasLayer(A, /^rm-3-heat$/));
const order = (await insp(A)).layers.filter(l => /^rm-\d/.test(l)).map(l => Number(l[3]));
ok('MP.31 the overlay layers keep their order (images, KML, circles, heat, links)', order.every((r, i) => i === 0 || order[i - 1] <= r), order.join(''));
await toggle(A, 'Position precision');
ok('MP.32 switching an overlay off removes its layers', !(await hasLayer(A, /^rm-2-prec/)) && await hasLayer(A, /^rm-3-heat$/));
await toggle(A, 'Position precision');

// Light and dark: the style is swapped and everything of ours is drawn again.
const before = (await insp(A)).layers.filter(l => l.startsWith('rm-')).sort().join(',');
await A.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'dark' }] });
const dark = await A.waitFor(`(()=>{const s=window.relayMessenger.meshMap.inspect(); return s.styleReady && s.background===${JSON.stringify(DARK)} && s.layers.some(l=>l.startsWith('rm-'))})()`, 20000);
const darkLayers = (await insp(A)).layers.filter(l => l.startsWith('rm-')).sort().join(',');
ok('MP.33 the dark scheme loads the dark style and redraws KML and overlays', dark && darkLayers === before, `${before.length} / ${darkLayers.length}`);
ok('MP.34 the chips are still on the map after the style switch', (await chips(A)).length >= 4);
const darkCtl = await A.ev(`getComputedStyle(document.querySelector('.maplibregl-ctrl-group')).backgroundColor`);
await A.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'light' }] });
const light = await A.waitFor(`window.relayMessenger.meshMap.inspect().styleReady && window.relayMessenger.meshMap.inspect().background===${JSON.stringify(LIGHT)}`, 20000);
ok('MP.35 back to light: the light style returns, with our layers', light && (await insp(A)).layers.filter(l => l.startsWith('rm-')).sort().join(',') === before);
const lum = c => c.match(/\d+/g).slice(0, 3).reduce((a, b) => a + Number(b), 0) / 3;
ok('MP.36 the map controls are dark in both colour schemes (the app is dark)', lum(darkCtl) < 80 && lum(await A.ev(`getComputedStyle(document.querySelector('.maplibregl-ctrl-group')).backgroundColor`)) < 80, darkCtl);

// The toolbar button overrides the system scheme and is remembered; choosing what the system uses clears it again.
const themeBtn = `document.querySelector('[data-testid=map-theme]')`;
await A.ev(`${themeBtn}.click()`);
const forcedDark = await A.waitFor(`(()=>{const s=window.relayMessenger.meshMap.inspect(); return s.styleReady && s.background===${JSON.stringify(DARK)} && s.layers.some(l=>l.startsWith('rm-'))})()`, 20000);
const saved = await A.ev(`localStorage.getItem('map_theme')`);
ok('MP.40 the toolbar button forces the dark map on a light system, redraws our layers and remembers it', forcedDark && saved === 'dark' && /Light/.test(await A.ev(`${themeBtn}.textContent`)), String(saved));
await A.ev(`${themeBtn}.click()`);
const backLight = await A.waitFor(`window.relayMessenger.meshMap.inspect().styleReady && window.relayMessenger.meshMap.inspect().background===${JSON.stringify(LIGHT)}`, 20000);
ok('MP.41 tapping again returns to the system look and clears the saved choice', backLight && await A.ev(`localStorage.getItem('map_theme')`) === null);

// The map stays at the same place across tabs, and the library was fetched once.
await A.tab('Nodes'); await A.tab('Map');
ok('MP.37 leaving and returning keeps the map and its chips', (await chips(A)).length >= 4 && (await rect(A, '#map')).h > 100);
const requests = (await mapLibFiles()).filter(n => /\/maplibre-gl(\.\w+)?\.mjs$/.test(n)).length;
ok('MP.38 the library was requested once', requests === 1, String(requests));

// Nothing left the machine: only the tile host was asked for, and only the style (the stub has no sources).
const hosts = [...new Set(stub.external.map(u => new URL(u).host))];
ok('MP.39 no request left the machine (outside requests were stubbed or refused)', hosts.every(h => h === 'tiles.openfreemap.org') && stub.external.every(u => /^https:\/\/tiles\.openfreemap\.org\/styles\/(liberty|dark)$/.test(u)), stub.external.join(' '));

await A.send('Emulation.setEmulatedMedia', { features: [] });
await A.send('Emulation.setTouchEmulationEnabled', { enabled: false });
await A.send('Browser.resetPermissions');
await A.send('Emulation.clearGeolocationOverride');
await A.ev(`localStorage.removeItem('map_overlays'); localStorage.removeItem('location_sharing'); true`);
done();
