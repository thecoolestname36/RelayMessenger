// SB: the sidebar's collapse button (tablet and desktop): it lives inside the logo header with a sidebar icon (not on the
// sidebar's edge), the full sidebar still shows the whole name next to it, the icon rail puts it under the logo, and the
// choice is remembered.
import { open, ok, done, closeAll, sleep, A_URL } from './lib.mjs';

const metrics = (p, w, h) => p.send('Emulation.setDeviceMetricsOverride', { width: w, height: h, deviceScaleFactor: 1, mobile: false });
// Where things are: the sidebar, its header, the logo, the name and the button (as rectangles), and whether the name is cut off.
const layout = p => p.ev(`(() => {
  const r = s => { const e = document.querySelector(s); if (!e) return null; const b = e.getBoundingClientRect(); return { x: b.x, y: b.y, r: b.right, b: b.bottom, w: b.width, h: b.height, vis: b.width > 0 && getComputedStyle(e).display !== 'none' }; };
  const n = document.querySelector('.app-side-name');
  return { side: r('.app-side'), head: r('.app-side-head'), logo: r('.app-side-logo'), brand: r('.app-side-brand'), toggle: r('.app-side-toggle'),
           icon: document.querySelector('.app-side-toggle i')?.className, cut: !!n && n.scrollWidth > n.clientWidth };
})()`);
const inside = (a, b) => a.x >= b.x - 0.5 && a.r <= b.r + 0.5 && a.y >= b.y - 0.5 && a.b <= b.b + 0.5;

await closeAll();
let A = await open(A_URL);
await metrics(A, 1400, 800); await sleep(1000);
await A.ev(`localStorage.removeItem('nav_sidebar'); true`);
await A.close(); A = await open(A_URL);
await metrics(A, 1400, 800); await sleep(1000);

let l = await layout(A);
ok('SB.1 full sidebar: the button is inside the logo header, to the right of the name, with the sidebar icon',
  l.toggle?.vis && inside(l.toggle, l.head) && l.toggle.x >= l.brand.r - 0.5 && l.toggle.r <= l.side.r && /bi-layout-sidebar-inset/.test(l.icon) && !/chevron/.test(l.icon), JSON.stringify(l.toggle));
ok('SB.1b the whole name still fits next to it', l.side.w > 200 && !l.cut, `width ${l.side.w}, cut ${l.cut}`);

await A.ev(`document.querySelector('.app-side-toggle').click()`); await sleep(800);
l = await layout(A);
ok('SB.2 collapsed to the icon rail: the name is hidden and the button sits under the logo, inside the header and the rail',
  l.side.w < 100 && !l.brand.vis && inside(l.toggle, l.head) && inside(l.toggle, l.side) && l.toggle.y >= l.logo.b - 0.5, `rail ${l.side.w}, toggle ${JSON.stringify(l.toggle)}`);

await A.close(); A = await open(A_URL);
await metrics(A, 1400, 800); await sleep(1000);
l = await layout(A);
ok('SB.3 the rail is kept after a reload', l.side.w < 100 && await A.ev(`localStorage.getItem('nav_sidebar')`) === 'collapsed', `rail ${l.side.w}`);

await A.ev(`document.querySelector('.app-side-toggle').click()`); await sleep(800);
l = await layout(A);
ok('SB.4 the same button opens the full sidebar again', l.side.w > 200 && l.brand.vis && !l.cut && inside(l.toggle, l.head), `width ${l.side.w}`);
await A.ev(`localStorage.removeItem('nav_sidebar'); true`);
done();
