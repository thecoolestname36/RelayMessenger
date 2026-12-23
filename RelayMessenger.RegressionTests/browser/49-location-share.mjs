// LS: sharing your location in a DM (docs/location-share-plan.md). Ann and Ben are two web apps whose DM is Direct; a fake radio listening as a
// gateway does is counted over the Direct share. Then a Broadcast share to a fake radio that holds a key (`dmwait`: it prints the port, want_ack,
// latitude, longitude and precision of each PKI packet it reads, in order), a share the other way (`dm --position`), a mention, a share with no
// fix, and the date on a message from another day. Then what the review of the first location share found: a double press on Send, the touch morph, a stranger's
// share, a pin after its DM is deleted, and mentions (a name that arrives later, our own node, a token inside a web address).
import { writeFileSync } from 'node:fs';
import { open, sleep, ok, done, closeAll, radio, radioKey, radioListen, openConversation, openCard, messageNode, approveRequest, deliveryState, backToThread, say,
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
    icon: q('conv-share-icon')?.className ?? null, arrow: !!document.querySelector('.conv-send svg'), rows: document.querySelectorAll('.conv-share-body .conv-share-row').length, group: document.querySelector('.conv-share-details')?.getAttribute('aria-label') ?? null,
    precise: q('conv-share-precise')?.getAttribute('aria-checked') ?? null, label: q('conv-share-precise')?.closest('label')?.innerText.trim() ?? null,
    cancel: q('conv-share-cancel')?.textContent.trim() ?? null, sendText: q('conv-share-send')?.innerText.trim() ?? null, failed: !!s?.classList.contains('failed'),
    busy: q('conv-share-send')?.getAttribute('aria-busy') ?? null, error: q('conv-share-error')?.textContent.trim() ?? null }; })()`);
const type = (p, text) => p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${J(text)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
// A page in the background is not asked for its location: the tab acted on is brought to the front first.
const clickSend = async p => { await p.send('Page.bringToFront'); await p.ev(`document.querySelector('.conv-send').click(); true`); await sleep(700); };
const rightClickSend = async p => { await p.ev(`document.querySelector('.conv-send').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2 })); true`); await sleep(700); };
const click = async (p, testid, ms = 600) => { await p.send('Page.bringToFront'); await p.ev(`document.querySelector('[data-testid=${testid}]')?.click(); true`); await sleep(ms); };
const escape = async p => { await p.ev(`document.querySelector('.conv-composer textarea').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })); true`); await sleep(600); };
/** Where the composer's parts are (x, y, width, height), and whether Send's label is cut off. */
const layout = p => p.ev(`(() => { const r = s => { const e = document.querySelector(s); if (!e) return null; const b = e.getBoundingClientRect(); return [b.x, b.y, b.width, b.height].map(v => Math.round(v * 10) / 10); };
  const label = document.querySelector('.conv-send-label'), sheet = document.querySelector('.conv-morph'), cs = sheet ? getComputedStyle(sheet) : null;
  return { composer: r('.conv-composer'), sheet: r('.conv-morph'), details: r('.conv-share-details'), field: r('.conv-field'), cancel: r('[data-testid=conv-share-cancel]'), send: r('.conv-send'), arrow: r('.conv-send-arrow'),
    labelCut: label ? label.scrollWidth > label.clientWidth : null, corners: cs ? [cs.borderTopLeftRadius, cs.borderTopRightRadius, cs.borderBottomLeftRadius] : null, border: cs ? [cs.borderTopWidth, cs.borderTopColor] : null,
    sendText: document.querySelector('.conv-send')?.innerText.trim() ?? null }; })()`);
/** The share messages in the open thread: their words. */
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
const opened1 = await layout(A);
await shot(A, 'share-precise');
ok('LS.2 Send on an empty field opens share mode: one row, the switch on beside "Share your precise location in this conversation"; Cancel and Send location, whose icon is now the precise-position pin in place of the send arrow; nobody is named',
  open1.mode === 'true' && open1.group === 'Share your location' && open1.rows === 1 && open1.precise === 'true' && open1.label === 'Share your precise location in this conversation' && open1.icon === 'pos-precise' && !open1.arrow && dm0.arrow && dm0.icon === null
  && open1.cancel === 'Cancel' && open1.sendText === 'Send location' && !(await A.ev(`document.querySelector('.conv-share-details').innerText`)).includes(B.who.long), J(open1));
ok('LS.26b the open composer is a sheet across the full width: its border runs from edge to edge with rounded top corners and square bottom ones, and the switch row sits above the field inside it',
  opened1.sheet[0] === opened1.composer[0] && opened1.sheet[2] === opened1.composer[2] && parseFloat(opened1.corners[0]) >= 12 && opened1.corners[0] === opened1.corners[1] && parseFloat(opened1.corners[2]) === 0
  && opened1.border[0] === '1px' && !/rgba\(0, 0, 0, 0\)|transparent/.test(opened1.border[1]) && opened1.details[3] > 30 && opened1.details[1] + opened1.details[3] <= opened1.field[1] + .5, J([opened1.sheet, opened1.composer, opened1.corners, opened1.border, opened1.details]));
await click(A, 'conv-share-precise');
const approx = await composer(A);
await shot(A, 'share-approx');
ok('LS.2b the switch turned off says "Share your approximate location in this conversation" and the button\'s icon is the plain pin', approx.precise === 'false' && approx.label === 'Share your approximate location in this conversation' && approx.icon === 'bi bi-geo-alt-fill', J(approx));
await click(A, 'conv-share-cancel');
const closed = await composer(A);
const shut = await layout(A);
// The field does not move or change size; the two buttons are inside it, Cancel on the left; Send's arrow stays where it was and its label is whole.
const within = (inner, outer) => inner && outer && inner[0] >= outer[0] && inner[1] >= outer[1] && inner[0] + inner[2] <= outer[0] + outer[2] + .5 && inner[1] + inner[3] <= outer[1] + outer[3] + .5;
ok('LS.26 share mode keeps the field where and as it is when closed (same place, same size; the details are then shut); Cancel and Send location are inside it, Cancel left of Send location, the send arrow where it was, the label not cut off',
  J(shut.field) === J(opened1.field) && within(opened1.cancel, opened1.field) && within(opened1.send, opened1.field) && opened1.cancel[2] > 40 && opened1.cancel[0] + opened1.cancel[2] <= opened1.send[0]
  && J(shut.arrow) === J(opened1.arrow) && shut.details[3] === 0 && opened1.labelCut === false && opened1.send[2] > shut.send[2] + 60, J([shut, opened1]));

await clickSend(A);
const reopened = await composer(A);
ok('LS.3 Cancel turns the composer back; opened again the switch is on again', closed.mode === 'false' && reopened.mode === 'true' && reopened.precise === 'true' && reopened.label === 'Share your precise location in this conversation' && closed.arrow && closed.icon === null, J([closed, reopened]));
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
  sent.mode === 'false' && aShare.length === 1 && aShare[0] === 'You shared your location', J([sent.mode, aShare]));
ok('LS.7 Direct: exactly one web/1/dm/text reached Ben, nothing at all reached the radio (a channel text sent after it is seen to arrive), and Ben\'s thread shows the share message',
  bGot && seen.web[1].filter(t => t.startsWith('web/1/dm/text/')).length === 1 && seen.radio.length === 0 && control.radio.length === 1 && bShare.length === 1 && bShare[0] === `${A.who.long} shared their location`,
  J([bShare, seen, control.radio.length]));
await shot(A, 'share-message-ann');
await shot(B, 'share-message-ben');

// Ben taps the message: Ann's node page, with where the position came from.
await click(B, 'conv-share', 1500);
const atPosition = p => p.ev(`(() => { const h = document.querySelector('[data-testid=node-position]'), bar = document.querySelector('.node-detail-bar'), box = h?.closest('.app-content, .node-detail');
  const t = h?.getBoundingClientRect().top ?? null, under = bar ? bar.getBoundingClientRect().bottom : 0, map = document.querySelector('.node-minimap, [data-testid=node-minimap]')?.getBoundingClientRect() ?? null;
  return { headingTop: t === null ? null : Math.round(t), barBottom: Math.round(under), viewport: innerHeight, mapBottom: map ? Math.round(map.bottom) : null }; })()`);
const bAt = await atPosition(B);
const page = await B.ev(`(() => ({ title: document.querySelector('.node-detail-bar-title')?.textContent.trim() ?? null, text: document.body.innerText, showOnMap: !!document.querySelector('[data-testid=node-show-on-map]') }))()`);
await shot(B, 'node-page');
ok('LS.27 the node page opens scrolled to its Position section: the heading sits just under the page\'s bar, not below the fold',
  bAt.headingTop !== null && bAt.headingTop >= bAt.barBottom - 1 && bAt.headingTop <= bAt.barBottom + 40, J(bAt));
// Ann taps her own share: her own node, with the position she shared (her location switch is off, so the browser gives the page none).
await click(A, 'conv-share', 1500);
const aAt = await atPosition(A);
const own = await A.ev(`(() => ({ title: document.querySelector('.node-detail-bar-title')?.textContent.trim() ?? null, text: document.body.innerText, miniMap: !!document.querySelector('.node-detail .maplibregl-map, .node-detail [class*=minimap]') }))()`);
await shot(A, 'own-node-page');
ok('LS.28 a tap on our own share opens our own node at its Position section, which shows the shared coordinates and "You shared this in a message" in place of "No position known"',
  own.title === A.who.long && /Coordinates\s*\n?\s*40\.01234, -105\.27000/.test(own.text) && /Source\s*\n?\s*You shared this in a message/.test(own.text) && !own.text.includes('No position known')
  && aAt.headingTop !== null && aAt.headingTop >= aAt.barBottom - 1 && aAt.headingTop <= aAt.barBottom + 40, J([own.title, aAt, own.text.slice(own.text.indexOf('Position'), own.text.indexOf('Position') + 260)]));
// Show on map is there for our own node too: with location off our pin is the place we shared.
const ownButton = await A.ev(`!!document.querySelector('[data-testid=node-show-on-map]')`);
await click(A, 'node-show-on-map', 1500);
await A.waitFor(`window.relayMessenger?.meshMap?.inspect?.()?.styleReady === true`, 60000);
const ownPin = await A.waitFor(`!!document.querySelector('.map-node-chip-me')`, 15000);
await sleep(1200);
const ownPopup = await A.ev(`document.querySelector('.maplibregl-popup-content')?.innerText ?? ''`);
await shot(A, 'own-map');
ok('LS.29 our own node has Show on map as any node has: it goes to the map, where our pin stands at the shared place and its popup says "You shared this in a message" with the position\'s age',
  ownButton && ownPin && ownPopup.includes('(you)') && ownPopup.includes('40.01234, -105.27000') && ownPopup.includes('You shared this in a message') && /Position: /.test(ownPopup) && !ownPopup.includes('Last broadcast'), J([ownButton, ownPin, ownPopup]));
await A.tab('Conversations');
await sleep(800);
ok('LS.8 a tap on the share message opens the sender\'s node page: its Source row reads "Shared in your messages with Ann …" and Show on map is there',
  page.title === A.who.long && /Source\s*\n?\s*Shared in your messages with /.test(page.text) && page.text.includes(`Shared in your messages with ${A.who.long}`) && page.showOnMap, J([page.title, page.showOnMap, page.text.slice(page.text.indexOf('Coordinates'), page.text.indexOf('Coordinates') + 200)]));
await click(B, 'node-show-on-map', 1500);
await B.waitFor(`window.relayMessenger?.meshMap?.inspect?.()?.styleReady === true`, 60000);
const boxes = await uncheckChannels(B);
const hasPin = await B.waitFor(`[...document.querySelectorAll('.map-node-chip')].some(e => e.textContent === 'ANN')`, 15000);
await B.ev(`[...document.querySelectorAll('.map-node-chip')].find(e => e.textContent === 'ANN')?.click(); true`);
await sleep(800);
const popup = await B.ev(`document.querySelector('.maplibregl-popup-content')?.innerText ?? ''`);
await shot(B, 'map');
ok('LS.9 Show on map goes to the map, and with no channel checked Ann\'s marker is still there; its popup says "Shared in your messages with Ann …"',
  boxes.length > 0 && boxes.every(c => !c) && hasPin && popup.includes(`Shared in your messages with ${A.who.long}`), J([boxes, await chips(B), popup]));
await B.tab('Nodes');
const card = await B.ev(`(() => { const c = [...document.querySelectorAll('.node-card')].find(c => c.innerText.includes(${J(A.who.node)})); return c?.querySelector('[data-testid=node-position-channel]')?.innerText.trim() ?? null; })()`);
ok('LS.9b the node card in the list says "Shared in your messages with Ann …"', card?.includes(`Shared in your messages with ${A.who.long}`), J(card));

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
  sw.mode === 'broadcast' && rOpen.label === 'Share your precise location in this conversation' && dmLines.length === 4 && /want_ack false.* port POSITION_APP /.test(p1) && /want_ack true.* port TEXT_MESSAGE_APP /.test(t1) && /want_ack false.* port POSITION_APP /.test(p2) && /want_ack true.* port TEXT_MESSAGE_APP /.test(t2),
  J([sw.mode, rOpen.label, out]));
ok('LS.11 precise: the position is the fix itself at 32 bits (lat 40.01234, lon -105.27000); not precise: 13 bits (no channel of ours broadcasts, so Meshtastic\'s default) and the point is a coarser one',
  / lat 40\.01234 lon -105\.27000 bits 32$/.test(p1 ?? '') && rApprox.precise === 'false' && / bits 13$/.test(p2 ?? '') && !/ lat 40\.01234 lon -105\.27000 /.test(p2 ?? '') && Math.abs(Number(p2?.match(/ lat (\S+)/)?.[1]) - 40.01234) < 0.1 && Math.abs(Number(p2?.match(/ lon (\S+)/)?.[1]) + 105.27) < 0.1, J([p1, p2]));
ok(`LS.12 the text is exactly "${expectedText}" (the app's own node), both times`, t1?.endsWith(` text ${expectedText}`) && t2?.endsWith(` text ${expectedText}`) && first.length === 1 && first[0] === 'You shared your location', J([t1, t2, first]));
const appOnChannel = heard.filter(t => t.endsWith(`/${A.who.node}`));
ok('LS.13 over both shares the app published only the four PKI packets: nothing on a channel topic (LongFast)',
  appOnChannel.length === 4 && appOnChannel.every(t => /\/e\/PKI\//.test(t)) && !heard.some(t => /\/e\/LongFast\/.*/.test(t) && t.endsWith(`/${A.who.node}`)), J(heard));
await A.ev(`document.querySelector('.app-bar .app-loc').click(); true`);
await A.waitFor(`!!document.querySelector('[data-testid=location-switch]')`, 5000);
const locState = await A.ev(`(() => ({ on: document.querySelector('[data-testid=location-switch]').checked, pin: document.querySelector('.app-bar .app-loc').className, saved: JSON.parse(localStorage.getItem('location_sharing') ?? '{}') }))()`);
ok('LS.14 after the shares the app\'s location switch is still off (and the pin is not green); sharing was not started', !locState.on && !/\bok\b/.test(locState.pin) && locState.saved.Enabled !== true, J(locState));
await openDm(A, B);

// ---- a double press on Send (Send turns into Send location under the same finger) ----
await openDm(B, A);
await A.send('Page.bringToFront');
const sharesBefore = [(await shares(A)).length, (await shares(B)).length];
// Both presses land on the button, 150 ms apart: the element is the same one in both states.
await A.ev(`(async () => { const b = document.querySelector('.conv-send'); b.click(); await new Promise(r => setTimeout(r, 150)); document.querySelector('.conv-send').click(); return true; })()`);
await sleep(3000);
const afterDouble = await composer(A);
const sharesAfterDouble = [(await shares(A)).length, (await shares(B)).length];
ok('LS.21 a double press on Send with an empty field opens share mode and shares nothing: no fix is asked for, no share message on either side',
  afterDouble.mode === 'true' && afterDouble.busy === 'false' && !afterDouble.failed && afterDouble.sendText === 'Send location' && J(sharesAfterDouble) === J(sharesBefore), J([afterDouble, sharesBefore, sharesAfterDouble]));
await click(A, 'conv-share-send', 500); // a deliberate press, well after it opened
const sentAfter = await A.waitFor(`document.querySelectorAll('[data-testid=conv-share]').length === ${sharesBefore[0] + 1}`, 15000);
const benGotIt = await B.waitFor(`document.querySelectorAll('[data-testid=conv-share]').length === ${sharesBefore[1] + 1}`, 15000);
ok('LS.21b a press of Send location after that sends the share', sentAfter && benGotIt && (await composer(A)).mode === 'false', J([await shares(A), await shares(B)]));

// ---- a tap by touch: the button grows into Send location, it does not jump ----
await A.send('Emulation.setTouchEmulationEnabled', { enabled: true, maxTouchPoints: 1 });
const sendAt = await A.ev(`(() => { const r = document.querySelector('.conv-send').getBoundingClientRect(); return { x: r.x + r.width / 2, y: r.y + r.height / 2 }; })()`);
await A.ev(`(() => { window.__s = []; const b = document.querySelector('.conv-send'), t0 = performance.now();
  const tick = () => { window.__s.push([Math.round(b.getBoundingClientRect().width), b.classList.contains('conv-send-share') ? 1 : 0, b.style.transition, getComputedStyle(b).transitionProperty]);
    if (performance.now() - t0 < 1500) requestAnimationFrame(tick); };
  requestAnimationFrame(tick); return true; })()`);
await sleep(120);
await A.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x: sendAt.x, y: sendAt.y }] });
await sleep(60);
await A.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
await sleep(1800);
await A.send('Emulation.setTouchEmulationEnabled', { enabled: false });
const frames = (await A.ev(`window.__s`)).filter(f => f[1] === 1), widths = frames.map(f => f[0]), settled = widths.at(-1) ?? 0;
// The bug: the gesture code's inline transition replaced the button's own, so its first frame in share mode was the full row (352 px of a
// 412 px phone), shrinking from there. Growing, it passes its final width by a few px while Cancel is still widening; that is the morph.
ok('LS.22 a touch tap on Send: the button keeps its own transition (no inline one from the gesture code) and widens frame by frame into Send location, it does not jump to the full row',
  frames.length > 5 && frames[0][2] === '' && settled > 100 && widths[0] < settled - 20 && Math.max(...widths) < settled + 60,
  J({ opened: frames.length, inline: frames[0]?.[2], computed: frames[0]?.[3], widths: widths.slice(0, 24), settled }));
await click(A, 'conv-share-cancel', 900);

// ---- the keyboard stays as it was: a phone's keyboard is open while the text field has the focus ----
// Real taps (touch events, so the browser's own mousedown and focus handling run), on Send, the switch and Cancel.
await A.send('Emulation.setTouchEmulationEnabled', { enabled: true, maxTouchPoints: 1 });
const tapOn = async (sel, ms = 900) => {
  const at = await A.ev(`(() => { const r = document.querySelector(${J(sel)}).getBoundingClientRect(); return { x: r.x + r.width / 2, y: r.y + r.height / 2 }; })()`);
  await A.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [at] }); await sleep(50);
  await A.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] }); await sleep(ms);
};
const focused = () => A.ev(`(() => { const e = document.activeElement; return !e || e === document.body ? 'none' : e.matches('.conv-composer textarea') ? 'field' : e.className || e.tagName; })()`);
const keyboardRound = async () => {
  const seen = [];
  await tapOn('.conv-send'); seen.push([(await composer(A)).mode, await focused()]);
  await tapOn('[data-testid=conv-share-precise]', 500); seen.push([(await composer(A)).precise, await focused()]);
  await tapOn('[data-testid=conv-share-cancel]'); seen.push([(await composer(A)).mode, await focused()]);
  return seen;
};
await A.ev(`document.activeElement?.blur(); true`); await sleep(300);
const closedRound = await keyboardRound();
await A.ev(`document.querySelector('.conv-composer textarea').focus(); true`); await sleep(300);
const openRound = await keyboardRound();
ok('LS.30 with the keyboard closed (nothing focused), a tap on Send opens share mode, and taps on the switch and Cancel, leave the keyboard closed: nothing takes the focus',
  J(closedRound) === J([['true', 'none'], ['false', 'none'], ['false', 'none']]), J(closedRound));
ok('LS.31 with the keyboard open (the text field focused), the same taps keep it open: the text field keeps the focus throughout',
  J(openRound) === J([['true', 'field'], ['false', 'field'], ['false', 'field']]), J(openRound));
await tapOn('.conv-send');
const openAgain = (await composer(A)).mode;
await type(A, 'k'); await sleep(600);
const typedIn = await composer(A), typedFocus = await focused();
ok('LS.32 typing while share mode is open (keyboard open) goes back to the text: share mode closes, the letter is in the field, which keeps the focus',
  openAgain === 'true' && typedIn.mode === 'false' && typedIn.value === 'k' && typedFocus === 'field', J({ openAgain, typedIn, typedFocus }));
await type(A, '');
// Android's Back closes the keyboard and leaves the field focused (the keyboard simulated as in 20-keyboard: a shorter screen).
const phoneHeight = h => A.send('Emulation.setDeviceMetricsOverride', { width: 412, height: h, deviceScaleFactor: 1, mobile: true });
await phoneHeight(892); await sleep(500);
await A.ev(`document.querySelector('.conv-composer textarea').focus(); true`); await sleep(300);
await phoneHeight(480); await sleep(800);
const kbdUp = await A.ev(`document.documentElement.classList.contains('kbd-open')`);
await phoneHeight(892); await sleep(800);
const afterBack = await focused();
await tapOn('.conv-send'); const backOpen = [(await composer(A)).mode, await focused()];
await tapOn('[data-testid=conv-share-cancel]'); const backCancel = [(await composer(A)).mode, await focused()];
ok('LS.33 keyboard closed by Android\'s Back while the field was focused: the field lets go of the focus, and taps on Send and Cancel open and close share mode without bringing the keyboard back',
  kbdUp && afterBack === 'none' && J(backOpen) === J(['true', 'none']) && J(backCancel) === J(['false', 'none']), J({ kbdUp, afterBack, backOpen, backCancel }));
await A.ev(`document.activeElement?.blur(); true`);
await A.send('Emulation.setTouchEmulationEnabled', { enabled: false });
await sleep(500);

// ---- a share from the radio's side ----
const R2 = `ls-radio2-${TAG}`, r2Name = `Brook ${TAG.slice(0, 4)}`, r2 = radioKey(R2);
radio('nodeinfo', 'canon', R2, r2Name, '--short', 'BRK2');
await sleep(1500);
const radioShare = () => radio('dm', 'canon', R2, A.who.node, A.who.pub, `@${r2.node} shared their location`, '--position', '40.02000', '-105.30000', '--precision', '32');
const unchecked = async () => { await openMap(A); await uncheckChannels(A); await sleep(1500); return chips(A); };
// Ann never wrote to this radio: its share is a request, and a request puts nothing on the map.
radioShare();
await sleep(2500);
await A.tab('Conversations');
await A.waitFor(`[...document.querySelectorAll('.conv-card')].some(c => c.innerText.includes(${J(r2Name)}))`, 20000);
const whileWaiting = await unchecked();
await openCard(A, r2Name);
const strangerShares = await shares(A);
const wasRequest = await approveRequest(A);
const afterApproval = await unchecked();
ok('LS.19 a share from a radio Ann never wrote to is a request that shows the share message but puts no marker on the map, while it waits and after she approves it',
  wasRequest && strangerShares.length === 1 && !whileWaiting.includes('BRK2') && !afterApproval.includes('BRK2'), J([wasRequest, strangerShares, whileWaiting, afterApproval]));
// Approved: the radio's next share is on the map.
await openCard(A, r2Name);
radioShare();
await A.waitFor(`document.querySelectorAll('[data-testid=conv-share]').length === 2`, 20000);
const fromRadio = await shares(A);
await shot(A, 'share-from-radio');
await openMap(A);
await uncheckChannels(A);
const radioPin = await A.waitFor(`[...document.querySelectorAll('.map-node-chip')].some(e => e.textContent === 'BRK2')`, 15000);
ok('LS.15 a share from a radio in an approved DM (PKI position, then the text): the thread says "<Radio> shared their location", and with no channel checked its marker is on the map',
  fromRadio.length === 2 && fromRadio.every(f => f === `${r2Name} shared their location`) && radioPin, J([fromRadio, await chips(A)]));

// ---- the DM is deleted: its pin goes with it ----
await A.tab('Conversations');
await A.ev(`document.querySelector('.conv-thread .conv-back')?.offsetParent && document.querySelector('.conv-thread .conv-back').click(); true`);
await sleep(800);
await A.ev(`(() => { const c = [...document.querySelectorAll('.conv-card')].find(c => c.innerText.includes(${J(r2Name)})); c?.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2 })); return !!c; })()`);
await sleep(500);
await A.ev(`document.querySelector('[data-testid=conv-delete]')?.click(); true`);
await sleep(500);
await A.ev(`document.querySelector('[data-testid=delete-confirm]')?.click(); true`);
await sleep(1500);
const cardGone = !(await A.ev(`[...document.querySelectorAll('.conv-card')].some(c => c.innerText.includes(${J(r2Name)}))`));
const afterDelete = await unchecked();
await A.send('Page.reload');
await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000);
await sleep(5000);
const afterReload = await unchecked();
ok('LS.20 deleting the DM takes the marker of the location shared in it off the map (no channel checked), and a reload does not bring it back',
  cardGone && !afterDelete.includes('BRK2') && !afterReload.includes('BRK2'), J([cardGone, afterDelete, afterReload]));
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

// ---- mentions: a name that arrives later, our own node, a token inside a web address ----
await openConversation(A, 'LongFast');
const R3 = `ls-radio3-${TAG}`, r3Name = `Xavier ${TAG.slice(0, 4)}`, r3 = radioKey(R3); // has a key and a node id, but nobody has heard of it yet
const mentionIn = marker => A.ev(`(() => { const b = [...document.querySelectorAll('.conv-bubble')].find(b => b.innerText.includes(${J(marker)}));
  return b ? { mentions: [...b.querySelectorAll('[data-testid=conv-mention]')].map(m => m.textContent), links: [...b.querySelectorAll('a.msg-link')].map(a => [a.textContent, a.getAttribute('href')]) } : null; })()`);
radio('text', 'canon', R, `ls later ${TAG} @${r3.node} are you there`);
await A.waitFor(`document.body.innerText.includes('ls later ${TAG}')`, 15000);
const unnamed = await mentionIn(`ls later ${TAG}`);
radio('nodeinfo', 'canon', R3, r3Name, '--short', 'XAVR');
const namedInPlace = await A.waitFor(`[...document.querySelectorAll('[data-testid=conv-mention]')].some(m => m.textContent === ${J('@' + r3Name)})`, 15000);
const named = await mentionIn(`ls later ${TAG}`);
ok('LS.23 a mention of a node nobody has heard of shows its @!id; when its name arrives the bubble on screen shows "@" and the name, without the thread being opened again',
  unnamed?.mentions.length === 1 && unnamed.mentions[0] === `@${r3.node}` && namedInPlace && named?.mentions[0] === `@${r3Name}`, J([unnamed, named]));

radio('text', 'canon', R, `ls self ${TAG} @${A.who.node} hello`);
await A.waitFor(`document.body.innerText.includes('ls self ${TAG}')`, 15000);
const selfMention = await mentionIn(`ls self ${TAG}`);
ok('LS.24 a mention of our own node shows "@" and our own name', selfMention?.mentions.length === 1 && selfMention.mentions[0] === `@${A.who.long}`, J(selfMention));

const address = `https://example.org/@${B.who.node}/profile`;
radio('text', 'canon', R, `ls url ${TAG} ${address} and @${B.who.node}`);
await A.waitFor(`document.body.innerText.includes('ls url ${TAG}')`, 15000);
const inAddress = await mentionIn(`ls url ${TAG}`);
ok('LS.25 a web address that contains @!<node> is one link that leads to the whole address; the mention beside it is still a mention',
  inAddress?.links.length === 1 && inAddress.links[0][0] === address && inAddress.links[0][1] === address && inAddress.mentions.length === 1 && inAddress.mentions[0] === `@${B.who.long}`, J(inAddress));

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
