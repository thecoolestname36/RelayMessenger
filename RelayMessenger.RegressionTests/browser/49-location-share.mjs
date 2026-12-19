// LS: sharing your location in a DM (docs/location-share-plan.md). Ann and Ben are two web apps whose DM is Direct; a fake radio listening as a
// gateway does is counted over the Direct share. Then a Broadcast share to a fake radio that holds a key (`dmwait`: it prints the port, want_ack,
// latitude, longitude and precision of each PKI packet it reads, in order), a share the other way (`dm --position`), a mention, a share with no
// fix, and the date on a message from another day.
import { writeFileSync } from 'node:fs';
import { open, sleep, ok, done, closeAll, radio, radioKey, radioListen, openConversation, messageNode, approveRequest, deliveryState, backToThread, say,
  stubMapHost, thread, A_URL, B_URL, RUN } from './lib.mjs';
import { person, watch, openDm, TAG } from './direct.mjs';

const BLOCKED = 'Your browser blocks location for this site. Allow it in the browser\'s settings, then try again.';
const UNAVAILABLE = 'Your position is not available right now (no GPS or network location). Check that location services are on.';
const TIMEOUT = 'Timed out waiting for a location fix. Try again, or move somewhere with a clearer view of the sky.';
const FIX = { latitude: 40.01234, longitude: -105.27, accuracy: 10 };
const J = JSON.stringify;

/** The composer and share mode as the page shows them. */
const composer = p => p.ev(`(() => { const q = t => document.querySelector('[data-testid=' + t + ']'), m = q('conv-share-mode'), s = document.querySelector('.conv-send'), f = document.querySelector('.conv-composer textarea');
  return { placeholder: f?.placeholder ?? null, value: f?.value ?? null, sendDisabled: s?.disabled ?? null, mode: m ? m.dataset.open : null,
    title: q('conv-share-title')?.textContent.trim() ?? null, sub: q('conv-share-sub')?.textContent.trim() ?? null,
    precise: q('conv-share-precise')?.getAttribute('aria-checked') ?? null, label: q('conv-share-precise')?.closest('label')?.innerText.trim() ?? null,
    cancel: q('conv-share-cancel')?.textContent.trim() ?? null, sendText: q('conv-share-send')?.innerText.trim() ?? null, failed: !!s?.classList.contains('failed'),
    busy: q('conv-share-send')?.getAttribute('aria-busy') ?? null, error: q('conv-share-error')?.textContent.trim() ?? null }; })()`);
const type = (p, text) => p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${J(text)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
// A page in the background is not asked for its location: the tab acted on is brought to the front first.
const clickSend = async p => { await p.send('Page.bringToFront'); await p.ev(`document.querySelector('.conv-send').click(); true`); await sleep(700); };
const rightClickSend = async p => { await p.ev(`document.querySelector('.conv-send').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2 })); true`); await sleep(700); };
const click = async (p, testid, ms = 600) => { await p.send('Page.bringToFront'); await p.ev(`document.querySelector('[data-testid=${testid}]')?.click(); true`); await sleep(ms); };
const escape = async p => { await p.ev(`document.querySelector('.conv-composer textarea').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); true`); await sleep(600); };
/** The share messages in the open thread: their words and hint. */
const shares = p => p.ev(`[...document.querySelectorAll('[data-testid=conv-share]')].map(s => s.innerText.replace(/\\s+/g, ' ').trim())`);
const origin = url => new URL(url).origin;
const permission = (p, url, setting) => p.send('Browser.setPermission', { origin: origin(url), permission: { name: 'geolocation' }, setting });
const shot = async (p, name) => {
  for (const [width, height, mobile, size] of [[412, 892, true, 'phone'], [1280, 800, false, 'desktop']]) {
    await p.send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile });
    await sleep(900);
    writeFileSync(`${RUN}/ls-${name}-${size}.png`, Buffer.from((await p.send('Page.captureScreenshot', { format: 'png' })).data, 'base64'));
  }
  await p.send('Emulation.setDeviceMetricsOverride', { width: 412, height: 892, deviceScaleFactor: 1, mobile: true });
  await sleep(500);
};
const openMap = async p => { await p.tab('Map'); await p.waitFor(`window.relayMessenger?.meshMap?.inspect?.()?.styleReady === true`, 60000); await sleep(1000); };
const chips = p => p.ev(`[...document.querySelectorAll('.map-node-chip')].map(e => e.textContent)`);
/** Unchecks every channel in the map's Layers panel; returns the boxes' states afterwards. */
const uncheckChannels = async p => {
  if (!await p.ev(`!!document.querySelector('.map-layers-panel')`)) { await p.ev(`document.querySelector('.map-toolbar [aria-label="Layers"]').click(); true`); await sleep(600); }
  await p.ev(`[...document.querySelectorAll('[data-testid^=map-channel-]')].filter(c => c.checked).forEach(c => c.click()); true`);
  await sleep(1500);
  return p.ev(`[...document.querySelectorAll('[data-testid^=map-channel-]')].map(c => c.checked)`);
};
/** The app reads location permission when the page loads (07-location): a changed permission or fix needs the page loaded again, and the DM opened again. */
const reloadDm = async (p, peer) => { await p.send('Page.bringToFront'); await p.send('Page.reload'); await p.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(5000); await openDm(p, peer); };
const gotoThread = p => p.ev(`document.querySelector('.conv-thread .conv-back')?.offsetParent && document.querySelector('.conv-thread .conv-back').click(); true`);

await closeAll();
// Ann and Ben keep their storage in the shared profile of their origin (a granted permission belongs to it), which an earlier script left behind.
for (const url of [A_URL, B_URL]) { const t = await open(url, { app: false, seed: false }); await t.send('Storage.clearDataForOrigin', { origin: origin(url), storageTypes: 'all' }); await t.close(); }
await (await open(A_URL, { app: false, seed: false })).send('Browser.resetPermissions');
const A = await person(A_URL, `Ann ${TAG.slice(0, 4)}`, 'ANN', { context: false });
const B = await person(B_URL, `Ben ${TAG.slice(0, 4)}`, 'BEN', { context: false });
await stubMapHost(A); await stubMapHost(B);
for (const p of [A, B]) await openConversation(p, 'LongFast');
await say(A, `ls hello ${TAG} from Ann`); await sleep(2500);
await say(B, `ls hello ${TAG} from Ben`); await sleep(2500);

// A DM that is Direct: Ann writes first, Ben approves.
await messageNode(A, B.who.node);
await say(A, `ls first ${TAG}`);
await openDm(B, A);
await approveRequest(B);
await B.waitFor(`document.body.innerText.includes('ls first ${TAG}')`, 15000);
const setup = await thread(A);
ok('LS.0 setup: Ann and Ben have a Direct DM, both ends can write', setup.modeIcon?.mode === 'direct' && !(await thread(B)).request, J([setup.modeIcon, setup.status]));

// ---- the composer ----
await shot(A, 'empty-composer');
const dm0 = await composer(A);
await openConversation(A, 'LongFast');
const ch0 = await composer(A);
await openDm(A, B);
ok('LS.1 in a DM with the peer\'s key the field says "Type a message or send location" and Send is enabled while it is empty; in a channel it says "Type a message", Send is disabled and there is no share mode',
  dm0.placeholder === 'Type a message or send location' && dm0.sendDisabled === false && dm0.mode === 'false' && ch0.placeholder === 'Type a message' && ch0.sendDisabled === true && ch0.mode === null, J([dm0, ch0]));

await clickSend(A);
const open1 = await composer(A);
await shot(A, 'share-precise');
ok('LS.2 Send on an empty field opens share mode: "Share your location with Ben …", the Direct line, the switch on ("Precise location"), Cancel and Send location',
  open1.mode === 'true' && open1.title === `Share your location with ${B.who.long}` && open1.sub === 'One sealed message with your position; nothing reaches a radio' && open1.precise === 'true' && open1.label === 'Precise location' && open1.cancel === 'Cancel' && open1.sendText === 'Send location', J(open1));
await click(A, 'conv-share-precise');
const approx = await composer(A);
await shot(A, 'share-approx');
ok('LS.2b the switch turned off says "Approximate location"', approx.precise === 'false' && approx.label === 'Approximate location', J(approx));
await click(A, 'conv-share-cancel');
const closed = await composer(A);
await clickSend(A);
const reopened = await composer(A);
ok('LS.3 Cancel turns the composer back; opened again the switch is on again', closed.mode === 'false' && reopened.mode === 'true' && reopened.precise === 'true' && reopened.label === 'Precise location', J([closed, reopened]));
await click(A, 'conv-share-cancel');

await type(A, `ls half written ${TAG}`);
await rightClickSend(A);
const rc = await composer(A);
await escape(A);
const esc = await composer(A);
await rightClickSend(A);
await click(A, 'conv-share-cancel');
const cancelled = await composer(A);
const rcSent = await A.ev(`document.body.innerText.includes('ls half written ${TAG}') && !!document.querySelector('.conv-thread .conv-text') && [...document.querySelectorAll('.conv-text')].some(t => t.textContent === 'ls half written ${TAG}')`);
ok('LS.4 right-click on Send opens share mode with the typed text kept; Escape and Cancel close it and the text is still in the field, unsent',
  rc.mode === 'true' && rc.value === `ls half written ${TAG}` && esc.mode === 'false' && esc.value === `ls half written ${TAG}` && cancelled.mode === 'false' && cancelled.value === `ls half written ${TAG}` && !rcSent, J([rc.mode, rc.value, esc.mode, esc.value, cancelled.mode, cancelled.value, rcSent]));
await type(A, '');

// ---- no fix ----
await permission(A, A_URL, 'denied');
await A.send('Emulation.setGeolocationOverride', FIX);
await reloadDm(A, B);
await clickSend(A);
await click(A, 'conv-share-send', 2500);
const red = await composer(A);
await shot(A, 'share-red');
ok('LS.5 location blocked in the browser: Send location turns red and the reason shows; nothing was sent',
  red.mode === 'true' && red.failed && red.error === BLOCKED && red.sendText === 'Send location' && (await shares(A)).length === 0, J(red));
await click(A, 'conv-share-cancel');
const afterRed = await composer(A);
ok('LS.5b Cancel from the red state leads back to the composer', afterRed.mode === 'false' && !afterRed.failed && afterRed.error === null, J(afterRed));
await permission(A, A_URL, 'granted');
await A.send('Emulation.setGeolocationOverride', {}); // no position at all
await reloadDm(A, B);
await clickSend(A);
await click(A, 'conv-share-send', 500);
const gotReason = await A.waitFor(`!!document.querySelector('[data-testid=conv-share-error]')`, 80000);
const unavail = await composer(A);
ok('LS.5c location allowed but the device has no position (no GPS): the button turns red with the unavailable (or timeout) reason, and Send location can be pressed again',
  gotReason && unavail.failed && !unavail.sendDisabled && (unavail.error === UNAVAILABLE || unavail.error === TIMEOUT), J(unavail));

// ---- a Direct share ----
await A.send('Emulation.setGeolocationOverride', FIX);
await reloadDm(A, B);
await clickSend(A);
const w = await watch(radio, [A, B]);
await w.mark();
await click(A, 'conv-share-send', 2500);
const sent = await composer(A);
const aShare = await shares(A);
const bGot = await B.waitFor(`!!document.querySelector('[data-testid=conv-share]')`, 20000);
const bShare = await shares(B);
let seen = await w.since();
await w.mark();
radio('text', 'canon', `ls-control-${TAG}`, `ls control ${TAG}`);
const control = await w.since();
w.close();
ok('LS.6 with location allowed and a fix, Send location sends one share and turns the composer back; Ann\'s thread says "You shared your location"',
  sent.mode === 'false' && aShare.length === 1 && aShare[0] === 'You shared your location Tap to open your node', J([sent.mode, aShare]));
ok('LS.7 Direct: exactly one web/1/text reached Ben, nothing at all reached the radio (a channel text sent after it is seen to arrive), and Ben\'s thread shows the share message',
  bGot && seen.web[1].filter(t => t.startsWith('web/1/text/')).length === 1 && seen.radio.length === 0 && control.radio.length === 1 && bShare.length === 1 && bShare[0] === `${A.who.long} shared their location Tap to open ${A.who.long}'s node`,
  J([bShare, seen, control.radio.length]));
await shot(A, 'share-message-ann');
await shot(B, 'share-message-ben');

// Ben taps the message: Ann's node page, with where the position came from.
await click(B, 'conv-share', 1500);
const page = await B.ev(`(() => ({ title: document.querySelector('.node-detail-bar-title')?.textContent.trim() ?? null, text: document.body.innerText, showOnMap: !!document.querySelector('[data-testid=node-show-on-map]') }))()`);
await shot(B, 'node-page');
ok('LS.8 a tap on the share message opens the sender\'s node page: its Source row reads "Shared in your DM with Ann …" and Show on map is there',
  page.title === A.who.long && /Source\s*\n?\s*Shared in your DM with /.test(page.text) && page.text.includes(`Shared in your DM with ${A.who.long}`) && page.showOnMap, J([page.title, page.showOnMap, page.text.slice(page.text.indexOf('Coordinates'), page.text.indexOf('Coordinates') + 200)]));
await click(B, 'node-show-on-map', 1500);
await B.waitFor(`window.relayMessenger?.meshMap?.inspect?.()?.styleReady === true`, 60000);
const boxes = await uncheckChannels(B);
const hasPin = await B.waitFor(`[...document.querySelectorAll('.map-node-chip')].some(e => e.textContent === 'ANN')`, 15000);
await B.ev(`[...document.querySelectorAll('.map-node-chip')].find(e => e.textContent === 'ANN')?.click(); true`);
await sleep(800);
const popup = await B.ev(`document.querySelector('.maplibregl-popup-content')?.innerText ?? ''`);
await shot(B, 'map');
ok('LS.9 Show on map goes to the map, and with no channel checked Ann\'s marker is still there; its popup says "Shared in your DM with Ann …"',
  boxes.length > 0 && boxes.every(c => !c) && hasPin && popup.includes(`Shared in your DM with ${A.who.long}`), J([boxes, await chips(B), popup]));
await B.tab('Nodes');
const card = await B.ev(`(() => { const c = [...document.querySelectorAll('.node-card')].find(c => c.innerText.includes(${J(A.who.node)})); return c?.querySelector('[data-testid=node-position-channel]')?.innerText.trim() ?? null; })()`);
ok('LS.9b the node card in the list says "Shared in your DM with Ann …"', card?.includes(`Shared in your DM with ${A.who.long}`), J(card));

// ---- a Broadcast share to a radio ----
const R = `ls-radio-${TAG}`, rName = `Ridge ${TAG.slice(0, 4)}`, rKey = radioKey(R);
radio('nodeinfo', 'canon', R, rName, '--short', 'RDGE');
await sleep(1500);
await A.tab('Conversations');
await messageNode(A, rKey.node);
const sw = await deliveryState(A);
await backToThread(A);
const w2 = await watch(radio, []);
await w2.mark();
const radioLog = radioListen('canon', R, A.who.pub, 'silent', '--await', '30');
await radioLog.ready;
await clickSend(A);
const rOpen = await composer(A);
await click(A, 'conv-share-send', 4000); // precise
const first = await shares(A);
await clickSend(A);
await click(A, 'conv-share-precise');
const rApprox = await composer(A);
await click(A, 'conv-share-send', 4000); // approximate
const out = await radioLog.done;
const heard = (await w2.since()).radio;
w2.close();
const dmLines = out.filter(l => l.startsWith('dm from'));
const [p1, t1, p2, t2] = dmLines;
const expectedText = `@${A.who.node} shared their location`;
ok('LS.10 Broadcast: the radio reads a POSITION_APP then a TEXT_MESSAGE_APP, in that order, for each share; want_ack on the text only',
  sw.mode === 'broadcast' && rOpen.sub === 'Your position, and a message that opens your node' && dmLines.length === 4 && /want_ack false.* port POSITION_APP /.test(p1) && /want_ack true.* port TEXT_MESSAGE_APP /.test(t1) && /want_ack false.* port POSITION_APP /.test(p2) && /want_ack true.* port TEXT_MESSAGE_APP /.test(t2),
  J([sw.mode, rOpen.sub, out]));
ok('LS.11 precise: the position is the fix itself at 32 bits (lat 40.01234, lon -105.27000); not precise: 13 bits (no channel of ours broadcasts, so Meshtastic\'s default) and the point is a coarser one',
  / lat 40\.01234 lon -105\.27000 bits 32$/.test(p1 ?? '') && rApprox.precise === 'false' && / bits 13$/.test(p2 ?? '') && !/ lat 40\.01234 lon -105\.27000 /.test(p2 ?? '') && Math.abs(Number(p2?.match(/ lat (\S+)/)?.[1]) - 40.01234) < 0.1 && Math.abs(Number(p2?.match(/ lon (\S+)/)?.[1]) + 105.27) < 0.1, J([p1, p2]));
ok(`LS.12 the text is exactly "${expectedText}" (the app's own node), both times`, t1?.endsWith(` text ${expectedText}`) && t2?.endsWith(` text ${expectedText}`) && first.length === 1 && first[0] === 'You shared your location Tap to open your node', J([t1, t2, first]));
const appOnChannel = heard.filter(t => t.endsWith(`/${A.who.node}`));
ok('LS.13 over both shares the app published only the four PKI packets: nothing on a channel topic (LongFast)',
  appOnChannel.length === 4 && appOnChannel.every(t => /\/e\/PKI\//.test(t)) && !heard.some(t => /\/e\/LongFast\/.*/.test(t) && t.endsWith(`/${A.who.node}`)), J(heard));
await A.ev(`document.querySelector('.app-bar .app-loc').click(); true`);
await A.waitFor(`!!document.querySelector('[data-testid=location-switch]')`, 5000);
const locState = await A.ev(`(() => ({ on: document.querySelector('[data-testid=location-switch]').checked, pin: document.querySelector('.app-bar .app-loc').className, saved: JSON.parse(localStorage.getItem('location_sharing') ?? '{}') }))()`);
ok('LS.14 after the shares the app\'s location switch is still off (and the pin is not green); sharing was not started', !locState.on && !/\bok\b/.test(locState.pin) && locState.saved.Enabled !== true, J(locState));
await openDm(A, B);

// ---- a share from the radio's side ----
const R2 = `ls-radio2-${TAG}`, r2Name = `Brook ${TAG.slice(0, 4)}`, r2 = radioKey(R2);
radio('nodeinfo', 'canon', R2, r2Name, '--short', 'BRK2');
await sleep(1500);
radio('dm', 'canon', R2, A.who.node, A.who.pub, `@${r2.node} shared their location`, '--position', '40.02000', '-105.30000', '--precision', '32');
await sleep(2500);
await A.tab('Conversations');
await A.waitFor(`[...document.querySelectorAll('.conv-card')].some(c => c.innerText.includes(${J(r2Name)}))`, 20000);
await A.ev(`[...document.querySelectorAll('.conv-card')].find(c => c.innerText.includes(${J(r2Name)}))?.click(); true`);
await sleep(1500);
await approveRequest(A);
const fromRadio = await shares(A);
await shot(A, 'share-from-radio');
await openMap(A);
await uncheckChannels(A);
const radioPin = await A.waitFor(`[...document.querySelectorAll('.map-node-chip')].some(e => e.textContent === 'BRK2')`, 15000);
ok('LS.15 a share from a radio (PKI position, then the text): the thread says "<Radio> shared their location", and with no channel checked its marker is on the map',
  fromRadio.length === 1 && fromRadio[0] === `${r2Name} shared their location Tap to open ${r2Name}'s node` && radioPin, J([fromRadio, await chips(A)]));
await A.tab('Conversations');

// ---- a mention ----
await openConversation(A, 'LongFast');
radio('text', 'canon', R, `ls hi @${B.who.node} and !0badc0de ${TAG} @!0badc0de`);
await A.waitFor(`document.querySelectorAll('[data-testid=conv-mention]').length >= 2`, 15000);
const mentions = await A.ev(`[...document.querySelectorAll('[data-testid=conv-mention]')].map(m => ({ text: m.textContent, label: m.getAttribute('aria-label') }))`);
await A.ev(`[...document.querySelectorAll('[data-testid=conv-mention]')].find(m => m.textContent.includes(${J(B.who.long)}))?.click(); true`);
await sleep(1500);
const opened = await A.ev(`document.querySelector('.node-detail-bar-title')?.textContent.trim() ?? null`);
ok('LS.16 a radio\'s text with @!<node> shows "@" and the node\'s name (the raw @!id when the node is unknown), with an accessible label, and a tap opens that node',
  mentions.some(m => m.text === `@${B.who.long}` && m.label === `Node details: @${B.who.long}`) && mentions.some(m => m.text === '@!0badc0de') && opened === B.who.long, J([mentions, opened]));
await A.ev(`document.querySelector('.node-back')?.click(); true`);
await sleep(800);

// ---- a message from another day ----
await openDm(A, B);
const clock = shift => A.ev(`(() => { if (!window.__realNow) { window.__realNow = Date.now.bind(Date); Date.now = () => window.__realNow() + (window.__shift || 0); } window.__shift = ${shift}; return true; })()`);
const old = `ls yesterday ${TAG}`, now = `ls today ${TAG}`;
await clock(-26 * 3600 * 1000);
await say(A, old);
await clock(0);
await say(A, now);
const times = await A.ev(`(() => { const of = t => { const b = [...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === t); let n = b?.nextElementSibling;
  while (n && !n.classList.contains('conv-sent-time')) n = n.nextElementSibling; return n?.textContent.trim() ?? null; }; return { old: of(${J(old)}), now: of(${J(now)}) }; })()`);
const date = /\d{1,2}\/\d{1,2}\/\d{2,4}/;
ok('LS.17 our own messages: today\'s shows the time alone, one from another day shows its date and time',
  times.old !== null && date.test(times.old) && /\d:\d\d/.test(times.old) && times.now !== null && !date.test(times.now) && /\d:\d\d/.test(times.now), J(times));
// Ben's side: a message from Ann shows its sender line with the time; a day later the same line shows the date.
await openDm(B, A);
await B.waitFor(`document.body.innerText.includes(${J(now)})`, 15000);
const senderTime = () => B.ev(`[...document.querySelectorAll('.conv-sender-time')].map(t => t.textContent.trim())`);
const today = await senderTime();
await B.ev(`(() => { window.__realNow = Date.now.bind(Date); Date.now = () => window.__realNow() + 26 * 3600 * 1000; return true; })()`);
await openDm(B, A);
await openDm(B, A);
const tomorrow = await senderTime();
await B.ev(`(() => { Date.now = window.__realNow; return true; })()`);
ok('LS.18 another\'s message: the sender line shows the time alone on the day it came and the date and time a day later',
  today.length > 0 && today.every(t => !date.test(t)) && tomorrow.length > 0 && tomorrow.every(t => date.test(t)), J([today, tomorrow]));

done();
