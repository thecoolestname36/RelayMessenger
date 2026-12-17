// SK: the skeleton in index.html that shows while the app downloads and starts: there from the first frame, never a blank frame between it and
// the app, faded out quickly and gone afterwards, and laid out as the app's own first screen at every width (it is drawn by hand, so a change to the shell can leave it behind).
import { open, sleep, ok, done, closeAll, A_URL } from './lib.mjs';

// Every frame: what is on the page. Keeps the last boxes of the skeleton and the first ones of the app.
const WATCH = `(() => {
  const s = window.__sk = { skeleton: 0, blank: 0, covered: 0, fade: 0, progress: [], boot: null, app: null };
  const box = q => { const e = document.querySelector(q), r = e?.getBoundingClientRect(); return r && r.width ? [r.x, r.y, r.width, r.height].map(Math.round) : null; };
  const boxes = (root, list) => Object.fromEntries(Object.entries({ bar: '.app-bar', side: '.app-side', nav: '.app-bottom-nav', content: '.app-content', ...list }).map(([k, q]) => [k, box(root + ' ' + q)]));
  const frame = () => {
    if (document.readyState === 'loading') return requestAnimationFrame(frame);
    const boot = document.getElementById('boot'), app = document.getElementById('app')?.firstElementChild;
    const fading = boot?.classList.contains('done');
    if (boot && app && !fading) s.covered++;
    if (!app && (!boot || fading)) s.blank++;
    if (fading) { s.fadeFrom ??= performance.now(); s.fade = performance.now() - s.fadeFrom; }
    if (boot && !fading) {
      s.skeleton++;
      s.progress.push(Math.round(new DOMMatrix(getComputedStyle(boot.querySelector('.boot-progress span')).transform).m41 / innerWidth * 100 + 100));
      s.boot = boxes('#boot', { toolbar: '.boot-toolbar', card: '.boot-card' });
    }
    if (app && !boot) { s.app = boxes('#app', { toolbar: '.conv-toolbar', card: '.conv-card' }); if (s.app.card) { s.done = true; return; } }
    requestAnimationFrame(frame);
  };
  requestAnimationFrame(frame);
})();`;

await closeAll();
const p = await open(A_URL, { init: WATCH });
/** Reloads at this size, with this saved sidebar, and returns what the frames showed. */
async function load(width, height, sidebar) {
  await p.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: width < 600 });
  await p.ev(sidebar ? `localStorage.setItem('nav_sidebar', '${sidebar}'); true` : `localStorage.removeItem('nav_sidebar'); true`);
  await p.send('Page.reload'); await sleep(500);
  await p.waitFor(`!!window.__sk?.done`, 60000);
  return p.ev(`window.__sk`);
}

const phone = await load(412, 892, null);
ok('SK.1 the skeleton shows from the first frame until the app does, with no blank frame between them, then it fades out at once and is gone',
  phone.skeleton > 0 && phone.blank === 0 && phone.covered === 0 && phone.fade < 1000 && await p.ev(`!document.getElementById('boot')`), `${phone.skeleton} frames, ${phone.blank} blank, ${phone.covered} with the app still covered, fade ${Math.round(phone.fade)} ms`);
const last = phone.progress.at(-1);
ok('SK.2 the progress bar only grows, and stops short of full while the app still starts', phone.progress.every((v, i, a) => !i || v >= a[i - 1]) && last > phone.progress[0] && last < 100, `${phone.progress[0]}% to ${last}%`);

const off = (a, b) => Object.keys(a).filter(k => (a[k] === null) !== (b[k] === null) || a[k]?.some((v, i) => Math.abs(v - b[k][i]) > 4)).map(k => `${k} ${a[k]} / ${b[k]}`);
for (const [id, name, width, height, sidebar] of [['SK.3', 'a phone', 412, 892, null], ['SK.4', 'a small tablet', 700, 900, 'expanded'], ['SK.5', 'a tablet', 900, 1100, null],
  ['SK.6', 'a tablet with the sidebar opened', 900, 1100, 'expanded'], ['SK.7', 'a desktop', 1280, 800, null], ['SK.8', 'a desktop with the sidebar closed', 1280, 800, 'collapsed']]) {
  const s = await load(width, height, sidebar), wrong = off(s.boot, s.app);
  ok(`${id} on ${name} the skeleton's bars, list and first card are where the app draws them`, wrong.length === 0 && s.blank === 0, wrong.join('; '));
}
await p.ev(`localStorage.removeItem('nav_sidebar'); true`);
await p.close();
done();
