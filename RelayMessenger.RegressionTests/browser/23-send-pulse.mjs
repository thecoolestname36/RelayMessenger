// SP: every mesh packet the browser sends ripples a green pulse out of the Connection icon (as the Meshtastic Android app
// does), in the bottom tabs, the tablet rail and the desktop sidebar. Relay requests (history) do not pulse (unit-tested).
// SP.7-11: every position we send (a broadcast, Send now, a reply to a request) breathes a soft green glow out of the
// location pin, in the app bar and the sidebar; other packets do not.
import { open, ok, done, closeAll, sleep, openConversation, A_URL, shareLocation } from './lib.mjs';

const metrics = (p, w, h, mobile) => p.send('Emulation.setDeviceMetricsOverride', { width: w, height: h, deviceScaleFactor: 1, mobile });
const send = async (p, text) => {
  await p.ev(`(()=>{const a=document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,'value').set.call(a, ${JSON.stringify(text)}); a.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);
  await p.ev(`document.querySelector('.conv-send')?.click()`);
};
// Marks the pulses now in the page (an earlier packet's), so only a new one counts.
const markOld = p => p.ev(`document.querySelectorAll('.conn-pulse').forEach(e => e.dataset.old = '1'); true`);
// The rings are the pulse's ::before and ::after: their animations, whichever way the browser names a pseudo-element's target.
const RINGS = `const rings = e => document.getAnimations().filter(a => a.animationName === 'conn-pulse' && (a.effect?.target === e || a.effect?.target?.element === e));`;
// A new pulse inside `nav`'s Connection icon, both rings animating.
const newPulse = nav => `(() => { ${RINGS} const e = document.querySelector(${JSON.stringify(nav + ' .conn-glyph .conn-pulse:not([data-old])')});
  return !!e && getComputedStyle(e).display !== 'none' && rings(e).length === 2; })()`;
// The pulse in `nav` has run out: its element is gone from the page (a spent one left in the DOM would play again each time
// the icon is shown after being display:none, as when the on-screen keyboard takes the bottom tabs' place) and nothing animates.
const finished = nav => `(() => { ${RINGS} return !document.querySelector(${JSON.stringify(nav + ' .conn-glyph .conn-pulse')})
  && document.getAnimations().every(a => a.animationName !== 'conn-pulse'); })()`;

await closeAll();
const A = await open(A_URL);
await openConversation(A, 'LongFast');

// Phone: the bottom tabs.
await markOld(A);
await send(A, 'pulse one');
ok('SP.1 sending a message: a green pulse ripples out of the Connection icon in the bottom tabs', await A.waitFor(newPulse('.app-tab'), 10000));
const color = await A.ev(`(() => { const e = document.querySelector('.app-tab .conn-pulse'); const d = document.createElement('div'); d.style.color = 'var(--accent)'; document.body.appendChild(d); const a = getComputedStyle(d).color; d.remove(); return [getComputedStyle(e, '::before').borderTopColor, a]; })()`);
ok('SP.1b the ring is the accent green, decorative only (aria-hidden)', color?.[0] === color?.[1]
  && await A.ev(`document.querySelector('.app-tab .conn-pulse')?.getAttribute('aria-hidden') === 'true'`), JSON.stringify(color));
ok('SP.2 the pulse runs once and is gone (removed from the page, no animation left)', await A.waitFor(finished('.app-tab'), 4000));
// SP.2b: the tab bar hidden and shown again (what the on-screen keyboard does) must not replay it as if a packet was sent.
await A.ev(`document.querySelector('.app-bottom-nav').style.display = 'none'; true`);
await sleep(300);
await A.ev(`document.querySelector('.app-bottom-nav').style.display = ''; true`);
await sleep(500);
ok('SP.2b hiding and showing the tab bar (keyboard open and close) does not pulse again', await A.ev(`${'document.getAnimations().every(a => a.animationName !== "conn-pulse") && !document.querySelector(".app-tab .conn-pulse")'}`));

await markOld(A);
await send(A, 'pulse two');
ok('SP.3 the next packet pulses again (a new ring, not the spent one)', await A.waitFor(newPulse('.app-tab'), 10000));
await A.waitFor(finished('.app-tab'), 4000);

// Tablet: the icon rail. Desktop: the full sidebar.
for (const [id, w, what] of [['SP.4', 1000, 'tablet rail'], ['SP.5', 1400, 'desktop sidebar']]) {
  await metrics(A, w, 800, false); await sleep(1500);
  await markOld(A);
  await send(A, `pulse ${what}`);
  ok(`${id} the ${what} pulses too`, await A.waitFor(newPulse('.app-side'), 10000)
    && await A.ev(`getComputedStyle(document.querySelector('.app-side')).display !== 'none'`));
  await A.waitFor(finished('.app-side'), 4000);
}

// Reduced motion: no ripple at all.
await metrics(A, 412, 892, true); await sleep(1500);
await A.send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-reduced-motion', value: 'reduce' }] });
await markOld(A);
await send(A, 'pulse calm');
await A.waitFor(`!!document.querySelector('.app-tab .conn-pulse:not([data-old])')`, 10000);
ok('SP.6 with reduced motion the pulse is not shown', await A.ev(`(() => { ${RINGS} const e = document.querySelector('.app-tab .conn-pulse:not([data-old])');
  return !!e && getComputedStyle(e).display === 'none' && rings(e).length === 0; })()`));
await A.send('Emulation.setEmulatedMedia', { features: [] });

// The location pin: a soft glow (a fading green box-shadow, no ring) on each position sent.
await closeAll();
const L = await open(A_URL, { geo: { latitude: 40.0150, longitude: -105.2705 }, init: `try { localStorage.removeItem('location_sharing'); } catch {}` });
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
await send(L, 'no glow for text');
await L.waitFor(newPulse('.app-tab'), 10000);
await sleep(800);
ok('SP.10 a text message pulses the Connection icon but not the location pin', !await L.ev(`!!document.querySelector('.loc-pulse:not([data-old])')`));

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
