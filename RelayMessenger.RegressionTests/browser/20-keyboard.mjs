// KB: the on-screen keyboard on a phone. Typing a message must not scroll the app bar and the thread header away: the
// keyboard takes the bottom tabs' place (and gives it back when closed, focused or not), and the content shrinks above it.
// Headless Chromium has no on-screen keyboard, so the keyboard is simulated by shrinking the viewport while the
// composer has focus (what Android Chrome does with interactive-widget=resizes-content); a real phone is the final check.
import { open, sleep, ok, done, closeAll, openConversation, A_URL } from './lib.mjs';

await closeAll(); // a tab left by an earlier script would hold the one-active-tab lock
const A = await open(A_URL);
await A.send('Emulation.setTouchEmulationEnabled', { enabled: true, maxTouchPoints: 1 });
// A phone screen; the keyboard is simulated by making it shorter.
const screen = height => A.send('Emulation.setDeviceMetricsOverride', { width: 412, height, deviceScaleFactor: 1, mobile: true });
await screen(892);
await sleep(500);

ok('KB.1 the viewport lets the keyboard resize the content (Android Chrome and Firefox)',
  /interactive-widget=resizes-content/.test(await A.ev(`document.querySelector('meta[name=viewport]')?.content ?? ''`)));

await openConversation(A, 'LongFast');
const navShown = () => A.ev(`(()=>{const n=document.querySelector('.app-bottom-nav'); return !!n && n.offsetHeight > 0})()`);
ok('KB.2 the bottom tabs show while not typing', await navShown());
ok('KB.3 the touch screen is seen as one (pointer: coarse)', await A.ev(`matchMedia('(pointer: coarse)').matches`));

await A.ev(`document.querySelector('.conv-composer textarea')?.focus()`);
await sleep(300);
ok('KB.4 focus alone (no keyboard yet) leaves the bottom tabs', await navShown());

const headTopBefore = await A.ev(`document.querySelector('.conv-thread .conv-header')?.getBoundingClientRect().top`);
// The keyboard takes the lower half of the screen.
await screen(480);
await sleep(800);
ok('KB.4b the keyboard takes the bottom tabs\' place', !(await navShown()));
const layout = await A.ev(`(()=>{
  const r = s => document.querySelector(s)?.getBoundingClientRect();
  const bar = r('.app-bar'), head = r('.conv-thread .conv-header'), composer = r('.conv-composer'), shell = r('.app-shell');
  return { scrollY: window.scrollY, barTop: bar?.top, headTop: head?.top ?? null, composerBottom: composer?.bottom, shellHeight: shell?.height, vh: innerHeight };
})()`);
ok('KB.5 with the keyboard open the app bar stays at the top and the page is not scrolled',
  layout.scrollY === 0 && layout.barTop === 0, JSON.stringify(layout));
ok('KB.6 the thread header does not move when the keyboard opens (banners above it stay too)',
  typeof headTopBefore === 'number' && Math.abs(layout.headTop - headTopBefore) < 1, `before ${headTopBefore}, ${JSON.stringify(layout)}`);
ok('KB.7 the composer sits right above the keyboard (the content shrank)',
  layout.composerBottom <= layout.vh + 1 && layout.composerBottom > layout.vh - 80, JSON.stringify(layout));

await screen(892);
await sleep(800);
ok('KB.8 closing the keyboard (Android\'s Back, the field still focused) brings the tabs back, and the field gives up the focus, so no later tap brings the keyboard back',
  await A.ev(`!document.activeElement?.matches('.conv-composer textarea')`) && await navShown(),
  await A.ev(`document.activeElement?.className || document.activeElement?.tagName`));

// A checkbox or button is not a text field: no keyboard, the tabs stay.
await A.tab('Settings');
await A.ev(`document.querySelector('.app-content button')?.focus()`);
await screen(480);
await sleep(500);
ok('KB.9 a shorter screen with a button focused is not a keyboard: the tabs stay', await navShown());
await screen(892);

// The chat docked on the map: it keeps its height and the keyboard covers the map.
const rect = sel => A.ev(`(()=>{const r=document.querySelector(${JSON.stringify(sel)})?.getBoundingClientRect(); return r ? {t:r.top,b:r.bottom,h:r.height} : null})()`);
const chatButton = () => A.ev(`document.querySelector('.map-toolbar [aria-label="Chat on the map"]').click()`);
await A.tab('Map');
await chatButton(); await sleep(1500);
// The list is newest first: LongFast by name, so that the thread is one with an open text field.
await A.ev(`[...document.querySelectorAll('.map-chat .conv-card')].find(c => c.querySelector('.conv-title')?.textContent.trim() === 'LongFast')?.click()`); await sleep(1500);
const chatBefore = await rect('.map-chat');
await A.ev(`document.querySelector('.map-chat .conv-composer textarea')?.focus()`);
await screen(542);
await sleep(800);
const chat = await rect('.map-chat'), composer = await rect('.map-chat .conv-composer');
ok('KB.11 map chat: it does not move or shrink, the keyboard covers the map',
  !(await navShown()) && Math.abs(chat.t - chatBefore.t) < 1 && Math.abs(chat.h - chatBefore.h) < 2 && composer.b <= 542,
  JSON.stringify({ chatBefore, chat, composer }));
await screen(400); // less than the 462 px the chat's lower edge is at
await sleep(800);
const small = await rect('.map-chat .conv-composer');
ok('KB.12 map chat: with less room than that it shrinks to end right above the keyboard', chatBefore.b > 410 && Math.abs(small.b - 400) < 2, JSON.stringify({ chatBefore, small }));
await screen(892);
await sleep(800);
ok('KB.13 map chat: closing the keyboard restores the tabs and the split', await navShown() && Math.abs((await rect('.map-chat')).h - chatBefore.h) < 2);
await A.ev(`document.activeElement?.blur()`);
await chatButton(); await sleep(800); // leave the chat undocked, as found

// A window that is shorter for another reason (split screen, rotation) is not mistaken for, or kept as, a keyboard.
const size = (width, height) => A.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: true }).then(() => sleep(800));
const focusComposer = () => A.ev(`document.querySelector('.conv-composer textarea')?.focus()`).then(() => sleep(300));
await A.tab('Conversations');
await openConversation(A, 'LongFast');
await size(412, 560); // split screen, nothing in use
await focusComposer();
const splitFocused = await navShown();
await size(412, 300);
const splitTyping = await navShown();
await size(412, 560);
ok('KB.14 in split screen the keyboard takes the tabs\' place and gives it back when closed',
  splitFocused && !splitTyping && await navShown(), JSON.stringify({ splitFocused, splitTyping }));
await A.ev(`document.activeElement?.blur()`);
await size(412, 892);
await focusComposer();
await size(412, 480);
await size(568, 200); // rotated with the keyboard up (a small phone: from 600 px wide sideways it has the side rail, no tabs)
const rotated = await navShown();
await size(568, 320);
ok('KB.15 rotating with the keyboard up keeps the tabs hidden; closing it brings them back', !rotated && await navShown(), JSON.stringify({ rotated }));
await A.ev(`document.activeElement?.blur()`);
await size(412, 892);
await focusComposer();
await size(412, 450); // the window itself got shorter while typing
await A.ev(`document.activeElement?.blur()`);
await sleep(1800);
ok('KB.16 a second after focus leaves, the tabs are back even though the window stayed short', await navShown());
await size(412, 892);

await A.send('Emulation.setTouchEmulationEnabled', { enabled: false });
await A.tab('Conversations');
await openConversation(A, 'LongFast');
await A.ev(`document.querySelector('.conv-composer textarea')?.focus()`);
await screen(480);
await sleep(500);
ok('KB.10 with a mouse (no touch screen) a shorter window leaves the tabs alone', await navShown());

await closeAll();
done();
