// SP: the light that runs through the Connection icon, in the bottom tabs, the tablet rail and the desktop sidebar: up for a mesh
// packet the browser sent, down for one that came in live. History lights nothing (unit-tested). And the location pin's glow when
// a position is sent.
import { open, ok, done, closeAll, sleep, openConversation, radio, radios, A_URL, shareLocation } from './lib.mjs';

const metrics = (p, w, h, mobile) => p.send('Emulation.setDeviceMetricsOverride', { width: w, height: h, deviceScaleFactor: 1, mobile });
const send = async (p, text) => {
  await p.ev(`(()=>{const a=document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,'value').set.call(a, ${JSON.stringify(text)}); a.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);
  await p.ev(`document.querySelector('.conv-send')?.click()`);
};
// Notes every run of the light as it starts (its first arc is animated once per run): which way, and which navigation shows it.
const RECORDER = `try { window.__lights = []; const real = Element.prototype.animate; Element.prototype.animate = function (...a) {
  const s = this.closest('.conn-light'); if (s && this === s.querySelector('.conn-arc')) window.__lights.push({ up: s.classList.contains('conn-sent'), where: s.closest('.app-side') ? 'side' : 'tab', shown: s.getBoundingClientRect().width > 0, t: performance.now() });
  return real.apply(this, a); }; } catch {}`;
const clear = p => p.ev(`(window.__lights.length = 0, true)`);
const lights = (p, up, where) => p.ev(`window.__lights.filter(l => l.up === ${up} && l.where === '${where}' && l.shown)`);
const some = (up, where = 'tab') => `window.__lights.some(l => l.up === ${up} && l.where === '${where}' && l.shown)`;
const DARK = `[...document.querySelectorAll('.conn-light')].length === 4 && [...document.querySelectorAll('.conn-light')].every(e => getComputedStyle(e).opacity === '0' && e.getAnimations({ subtree: true }).length === 0)`;
// Stops a direction's light at one moment, to look at it: how bright each arc (top first), the dot, the spinner's middle and the glow are.
const frameAt = (p, which, ms) => p.ev(`(() => { const s = [...document.querySelectorAll('.conn-light.conn-${which}')].find(e => e.getBoundingClientRect().width > 0);
  for (const a of s.getAnimations({ subtree: true })) { a.pause(); a.currentTime = ${ms}; }
  const o = q => { const e = s.querySelector(q); return e && e.getClientRects().length ? +getComputedStyle(e).opacity : null; };
  return { svg: +getComputedStyle(s).opacity, arcs: [...s.querySelectorAll('.conn-arc')].map(e => e.getClientRects().length ? +(+getComputedStyle(e).opacity).toFixed(2) : null), rest: o('.conn-rest'), core: o('.conn-core'), mist: o('.conn-mist') }; })()`);
const play = (p, which) => p.ev(`(document.querySelectorAll('.conn-light').forEach(s => s.getAnimations({ subtree: true }).forEach(a => a.cancel())), relayMessenger.connLight('${which}'), true)`);
const brightest = f => f.arcs.indexOf(Math.max(...f.arcs));

await closeAll();
const A = await open(A_URL, { init: RECORDER });
await openConversation(A, 'LongFast');
await sleep(2000);

// Phone: the bottom tabs.
await clear(A);
await send(A, 'light one');
ok('SP.1 sending a message runs light up through the icon in the bottom tabs', await A.waitFor(some(true), 10000));
// The connected symbol is drawn with the light, in the same box (the icon font's one is hidden: browsers move it to whole pixels).
const place = bar => A.ev(`(() => { const r = e => e.getBoundingClientRect(), mid = b => [(b.left + b.right) / 2, (b.top + b.bottom) / 2], g = document.querySelector('${bar} .conn-glyph'), icon = g.querySelector('i');
  const [sx, sy] = mid(r(g.querySelector('.conn-symbol'))), [ix, iy] = mid(r(icon)), lights = [...g.querySelectorAll('.conn-light')].map(e => r(e)), y = r(g.querySelector('.conn-symbol'));
  return { off: Math.max(...lights.flatMap(l => [Math.abs(l.left - y.left), Math.abs(l.top - y.top), Math.abs(l.width - y.width)])), size: Math.abs(y.width - parseFloat(getComputedStyle(icon).fontSize)), inIcon: Math.max(Math.abs(ix - sx), Math.abs(iy - sy)), once: getComputedStyle(icon, '::before').visibility === 'hidden', aria: [...g.querySelectorAll('svg')].every(e => e.getAttribute('aria-hidden') === 'true') }; })()`);
const placed = l => l.off < .01 && l.size <= .1 && l.inIcon <= .5 && l.once && l.aria;
const look1 = await place('.app-tab'), row = await A.ev(`(() => { const r = e => e.getBoundingClientRect(), i = r(document.querySelector('.app-tab .conn-glyph i')), tab = r(document.querySelector('.app-tab .conn-glyph').closest('.app-tab')), other = r(document.querySelector('.app-tab i')); return { centred: Math.abs(i.left + i.right - tab.left - tab.right) / 2, level: Math.abs(i.top + i.bottom - other.top - other.bottom) / 2 }; })()`);
ok('SP.1b the light is drawn exactly over the symbol, which shows once; the icon stays centred and level with the others; decorative only', placed(look1) && row.centred <= 1 && row.level <= 1, JSON.stringify({ ...look1, ...row }));
await sleep(2500); await clear(A);
radio('text', 'canon', 'R1', 'light from a radio');
ok('SP.1c a live packet from the mesh runs light down, and none up', await A.waitFor(some(false), 10000) && (await lights(A, true, 'tab')).length === 0);
await sleep(2500); await clear(A);
for (let b = 0; b < 4; b++) { await radios(Array.from({ length: 10 }, (_, i) => ['text', 'canon', 'R1', `burst ${b}.${i}`])); await sleep(500); }
const got = await lights(A, false, 'tab'), gaps = got.slice(1).map((l, i) => Math.round(l.t - got[i].t));
ok('SP.1d in a burst of 40 packets the light is never cut short: one run ends before the next starts', got.length >= 2 && got.length < 10 && gaps.every(g => g >= 1400), `${got.length} runs, gaps ${gaps}`);
ok('SP.2 the light fades and nothing shows when idle', await A.waitFor(DARK, 5000));
// SP.2c-e: what the light does, stopped at a few moments.
const frames = async (which, times) => { await play(A, which); const f = []; for (const t of times) f.push(await frameAt(A, which, t)); await play(A, which); return f; };
const down = await frames('received', [160, 370, 530, 1400]);
ok('SP.2c received: the arcs light from the top down, then only the dot stays lit', brightest(down[0]) === 0 && brightest(down[1]) === 1 && brightest(down[2]) === 2 && down[3].rest === 1 && down[3].svg === 1 && down[3].arcs.every(o => o < .1) && down[3].core === null, JSON.stringify(down));
const up = await frames('sent', [160, 370, 530, 1000]);
ok('SP.2d sent: the arcs light from the dot up, then the glow lifts off the top', brightest(up[0]) === 3 && brightest(up[1]) === 2 && brightest(up[2]) === 1 && up[0].mist === 0 && up[3].mist > .8 && up[3].core === null, JSON.stringify(up));
await A.ev(`document.querySelector('.app-tab .conn-glyph').classList.add('syncing'); true`);
const syncDown = await frames('received', [1400]), syncUp = await frames('sent', [310, 1000]);
await A.ev(`document.querySelector('.app-tab .conn-glyph').classList.remove('syncing'); true`);
ok('SP.2e while history loads the light rests in, or rises out of, the middle of the sync arrows', syncDown[0].core === 1 && syncDown[0].rest === null && syncDown[0].arcs.every(o => o === null) && syncUp[0].core > .8 && syncUp[1].core === 0 && syncUp[1].mist > .8, JSON.stringify([syncDown, syncUp]));
await play(A, 'received'); await sleep(1600);
const steady = await A.ev(`(() => { relayMessenger.connLight('received'); const s = [...document.querySelectorAll('.app-tab .conn-received')][0]; return { svg: +getComputedStyle(s).opacity, dot: +getComputedStyle(s.querySelector('.conn-rest')).opacity }; })()`);
ok('SP.2f another packet while the dot is lit: it stays lit', steady.svg > .95 && steady.dot === 1, JSON.stringify(steady));
await A.waitFor(DARK, 5000);
await A.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-reduced-motion', value: 'reduce' }] });
await play(A, 'received');
const still = await A.ev(`(() => { const s = document.querySelector('.app-tab .conn-received'); return { moving: s.getAnimations({ subtree: true }).length, svg: +getComputedStyle(s).opacity, dot: +getComputedStyle(s.querySelector('.conn-rest')).opacity }; })()`);
ok('SP.2g with reduced motion nothing moves: the lit dot shows and fades', still.moving === 1 && still.svg === 1 && still.dot === 1, JSON.stringify(still));
await A.send('Emulation.setEmulatedMedia', { features: [] });
await A.waitFor(DARK, 5000);
// SP.2b: the tab bar hidden and shown again (what the on-screen keyboard does) must not light one as if a packet was sent.
await clear(A);
await A.ev(`document.querySelector('.app-bottom-nav').style.display = 'none'; true`);
await sleep(300);
await A.ev(`document.querySelector('.app-bottom-nav').style.display = ''; true`);
await sleep(500);
ok('SP.2b hiding and showing the tab bar (keyboard open and close) lights nothing', (await lights(A, true, 'tab')).length === 0 && await A.ev(DARK));

await clear(A);
await send(A, 'light two');
ok('SP.3 the next packet lights it again', await A.waitFor(some(true), 10000));

// Tablet: the icon rail. Desktop: the full sidebar.
for (const [id, w, what] of [['SP.4', 1000, 'tablet rail'], ['SP.5', 1400, 'desktop sidebar']]) {
  await metrics(A, w, 800, false); await sleep(2500); // the light before has ended: while one runs, the next is not shown
  await clear(A);
  await send(A, `light ${what}`);
  const lit = await A.waitFor(some(true, 'side'), 10000);
  const fit = await A.ev(`(() => { const t = document.querySelector('.app-side .conn-sent').getBoundingClientRect(), item = document.querySelector('.app-side .conn-sent').closest('.app-side-item'), box = item.getBoundingClientRect(), l = item.querySelector('.app-side-label'), lr = l.getBoundingClientRect(); return t.right <= box.right && (lr.width === 0 || t.right <= lr.left); })()`);
  const there = await place('.app-side');
  ok(`${id} the ${what} shows it too, exactly over the symbol, clear of the label`, lit && fit && placed(there), JSON.stringify(there));
}
await metrics(A, 412, 892, true); await sleep(1500);

// The location pin: a soft glow (a fading green box-shadow, no ring) on each position sent.
await closeAll();
const L = await open(A_URL, { geo: { latitude: 40.0150, longitude: -105.2705 }, init: `try { localStorage.removeItem('location_sharing'); } catch {}\n${RECORDER}` });
await L.waitFor(`!!document.querySelector('.app-bar .app-loc')`, 30000);
await sleep(1500);
const GLOW = `const glows = e => document.getAnimations().filter(a => a.animationName === 'loc-pulse' && a.effect?.target === e);`;
const newGlow = where => `(() => { ${GLOW} const e = document.querySelector(${JSON.stringify(where + ' .loc-pulse:not([data-old])')});
  return !!e && getComputedStyle(e).display !== 'none' && glows(e).length === 1; })()`;
const markOldGlow = p => p.ev(`document.querySelectorAll('.loc-pulse').forEach(e => e.dataset.old = '1'); true`);
await L.ev(`localStorage.removeItem('position_sent'); true`);
const sharing = shareLocation(L); // the first location is broadcast
ok('SP.7 a position broadcast: the location pin in the app bar glows', await L.waitFor(newGlow('.app-bar .app-loc'), 20000));
const look = await L.ev(`(() => { const e = document.querySelector('.app-bar .loc-pulse'); const kf = [...document.styleSheets].flatMap(s => { try { return [...s.cssRules]; } catch { return []; } })
  .find(r => r.type === CSSRule.KEYFRAMES_RULE && r.name === 'loc-pulse'); const cs = getComputedStyle(e);
  return { border: cs.borderTopStyle, aria: e.getAttribute('aria-hidden'), from: kf?.findRule('0%')?.style.boxShadow, to: kf?.findRule('100%')?.style.boxShadow }; })()`);
ok('SP.8 it is a faded green shadow spreading outward (no ring, starts faint, ends transparent), decorative only', look?.border === 'none' && look.aria === 'true'
  && /rgba\(75, 224, 75, 0\.35\)/.test(look.from) && /rgba\(75, 224, 75, 0\)/.test(look.to) && /12px/.test(look.to), JSON.stringify(look));
ok('SP.9 the glow runs once and is gone', await L.waitFor(`(() => { ${GLOW} const e = document.querySelector('.app-bar .loc-pulse'); return !!e && glows(e).length === 0 && getComputedStyle(e).opacity === '0'; })()`, 4000));

await markOldGlow(L);
await openConversation(L, 'LongFast');
await clear(L);
await send(L, 'no glow for text');
const textLight = await L.waitFor(some(true), 10000);
await sleep(800);
ok('SP.10 a text message runs the light up but the location pin does not glow', textLight && !await L.ev(`!!document.querySelector('.loc-pulse:not([data-old])')`));

// Send now with sharing off (as PC.18: headless Chromium leaves getCurrentPosition unanswered while a watch runs).
await closeAll();
const S = await open(A_URL, { geo: { latitude: 40.0150, longitude: -105.2705 }, init: `try { localStorage.removeItem('location_sharing'); } catch {}` });
await metrics(S, 1400, 800, false); await sleep(1500);
await S.tab('Settings');
await S.waitFor(`[...document.querySelectorAll('.pref-row')].some(r => r.textContent.includes('Send now'))`, 10000);
await S.ev(`[...document.querySelectorAll('.pref-row')].find(r => r.textContent.includes('Send now')).querySelector('button').click()`);
ok('SP.11 Send now: the sidebar location pin glows too', await S.waitFor(newGlow('.app-side .app-side-loc'), 15000));

await closeAll();
done();
