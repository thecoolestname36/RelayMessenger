// CL: crowded nodes on the map, as in the Meshtastic Android app. Nodes on one spot share a pin with a count that lists them; ten
// or more pins close together become one bubble, coloured by how many nodes it holds, which opens up when tapped.
import { open, ok, done, closeAll, sleep, radio, radios, radioKey, stubMapHost, RUN, A_URL } from './lib.mjs';
import { writeFileSync } from 'node:fs';

await closeAll();
// Far from the other map scripts' radios, so their pins do not join in.
const LAT = 44.5, LON = -110.5;
const A = await open(A_URL, { init: `try { localStorage.removeItem('map_moved'); } catch {}` });
await A.send('Emulation.setDeviceMetricsOverride', { width: 412, height: 892, deviceScaleFactor: 2, mobile: true });
const shot = async name => writeFileSync(`${RUN}/${name}.png`, Buffer.from((await A.send('Page.captureScreenshot', { format: 'png' })).data, 'base64'));
await stubMapHost(A);
// Fourteen pins about 100 m apart, then three nodes on one spot 5 km away.
const field = [...Array(14)].map((_, i) => ['position', 'canon', `CL-f${i}`, (LAT + (i % 4) * 0.001).toFixed(5), (LON + Math.floor(i / 4) * 0.0013).toFixed(5)]);
const spot = ['a', 'b', 'c'].map(s => ['position', 'canon', `CL-s${s}`, (LAT + 0.045).toFixed(5), LON.toFixed(5)]);
radio('nodeinfo', 'canon', 'CL-sa', 'Spot Alpha', '--short', 'SPA');
await radios([...field, ...spot]);
await sleep(2000);
await A.tab('Map');
await A.waitFor(`window.relayMessenger?.meshMap?.inspect?.()?.styleReady === true`, 60000); await sleep(2000);
const insp = () => A.ev(`window.relayMessenger.meshMap.inspect()`);
// Show a node on the map the way a user does, then zoom with the map's own buttons.
const zoomBy = async (dir, until) => { for (let i = 0; i < 20 && !until(await insp()); i++) { await A.ev(`document.querySelector('.maplibregl-ctrl-zoom-${dir}').click()`); await sleep(500); } };
const drag = async (fx, fy, tx, ty) => { const b = await A.ev(`(()=>{const r=document.querySelector('#map').getBoundingClientRect(); return {x:r.left,y:r.top,w:r.width,h:r.height}})()`);
  const at = (x, y) => ({ x: b.x + b.w * x, y: b.y + b.h * y, button: 'left', clickCount: 1 });
  await A.send('Input.dispatchMouseEvent', { type: 'mousePressed', ...at(fx, fy) });
  for (let i = 1; i <= 8; i++) { await A.send('Input.dispatchMouseEvent', { type: 'mouseMoved', ...at(fx + (tx - fx) * i / 8, fy + (ty - fy) * i / 8) }); await sleep(30); }
  await A.send('Input.dispatchMouseEvent', { type: 'mouseReleased', ...at(tx, ty) }); await sleep(800); };

// The first view fits every node the browser knows, so the fourteen are far apart on the ground but close on the screen.
let s = await insp();
const bubble = await A.ev(`[...document.querySelectorAll('.map-node-cluster')].map(e => ({ text: e.textContent, bg: getComputedStyle(e).backgroundColor, title: e.title }))`);
const pins = () => A.ev(`document.querySelectorAll('.map-node-pin').length`);
const nodesKnown = Number((await A.ev(`document.querySelector('.map-toolbar-status')?.textContent ?? ''`)).match(/\d+/)?.[0]);
ok('CL.1 pins close together are one bubble with the number of nodes in it, and have no pins of their own', bubble.length >= 1 && Math.max(...s.clusters) >= 14 && await pins() < nodesKnown, JSON.stringify({ bubble, nodesKnown, pins: await pins(), zoom: s.zoom }));
ok('CL.2 few nodes: the bubble is blue (more would turn it green, orange, red)', /^rgb\((\d+), (\d+), (\d+)\)$/.test(bubble[0].bg) && (([r, g, b]) => b > g && b > r)(bubble[0].bg.match(/\d+/g).map(Number)), bubble[0].bg);
await shot('map-crowded');

// Tapping opens it up, a few times if need be, until the fourteen are pins.
let taps = 0;
for (; taps < 8 && (s = await insp()).clusters.length; taps++) {
  const went = await A.ev(`(() => { const m = document.querySelector('#map').getBoundingClientRect(), c = [...document.querySelectorAll('.map-node-cluster')].sort((a, b) => Number(b.textContent) - Number(a.textContent)).find(e => { const r = e.getBoundingClientRect(); return r.right > m.left && r.left < m.right && r.bottom > m.top && r.top < m.bottom; }); c?.click(); return !!c; })()`);
  if (!went) break;
  await sleep(1500);
}
const f = [...Array(14)].map((_, i) => radioKey(`CL-f${i}`).node.slice(-4));
const inView = () => A.ev(`[...document.querySelectorAll('.map-node-chip')].filter(e => { const r = e.getBoundingClientRect(), m = document.querySelector('#map').getBoundingClientRect(); return r.left >= m.left && r.right <= m.right && r.top >= m.top && r.bottom <= m.bottom; }).map(e => e.textContent)`);
const seen = await inView();
ok('CL.3 tapping the bubble zooms in until its nodes are pins again', taps > 0 && f.every(x => seen.includes(x)), JSON.stringify({ taps, zoom: (await insp()).zoom, seen }));
await shot('map-opened');

// The shared spot: out a little, until it is in view.
await zoomBy('out', i => i.zoom < 12);
for (let i = 0; i < 4 && !(await A.ev(`(() => { const e = [...document.querySelectorAll('.map-node-count')].find(e => !e.hidden && e.textContent === '3'); if (!e) return false; const r = e.getBoundingClientRect(), m = document.querySelector('#map').getBoundingClientRect(); return r.top > m.top && r.bottom < m.bottom; })()`)); i++) await drag(0.5, 0.35, 0.5, 0.65);
const spotPin = `[...document.querySelectorAll('.map-node-pin')].find(p => { const c = p.querySelector('.map-node-count'); return !c.hidden && c.textContent === '3'; })`;
ok('CL.4 three nodes on one spot are one pin with a 3 on it', await A.ev(`!!(${spotPin}) && (${spotPin}).title === '3 nodes at this location'`), JSON.stringify(await insp()));
await A.ev(`(${spotPin}).click(); true`); await sleep(600);
const list = await A.ev(`document.querySelector('.map-stack')?.innerText ?? ''`);
const keys = ['a', 'b', 'c'].map(x => radioKey(`CL-s${x}`).node);
ok('CL.5 tapping it lists them', /Nodes at this location \(3\)/.test(list) && list.includes('Spot Alpha') && await A.ev(`document.querySelectorAll('.map-stack-row').length`) === 3, list.replace(/\n/g, ' | '));
await shot('map-stack');
await A.ev(`[...document.querySelectorAll('.map-stack-row')].find(r => r.textContent.includes('Spot Alpha')).click(); true`); await sleep(500);
const info = await A.ev(`document.querySelector('.maplibregl-popup-content')?.innerText ?? ''`);
ok('CL.6 tapping one in the list opens its details', info.includes('Spot Alpha') && info.includes(keys[0]) && /Node details/.test(info), info.replace(/\n/g, ' | '));
await A.ev(`localStorage.removeItem('map_moved'); true`);
done();
