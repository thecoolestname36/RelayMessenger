// LO: the header's location pin (colour = does it work, shape = the most any channel shares), the thin bar that points at it, and the
// Settings switch that starts location ("pull start"). Sharing is never switched on by itself. The channel is on Broadcast, where a
// channel can both share the position and answer requests for it.
import { open, ok, done, closeAll, sleep, broadcastChannel, RUN, A_URL } from './lib.mjs';
import { writeFileSync } from 'node:fs';

const origin = new URL(A_URL).origin;
const OWN = 'slKH6EEjI7j/MoID7GWIqA==';
const chan = (broadcast, requests, bits = 13) => broadcastChannel('Loc07', OWN, 0, { PositionPrecision: bits, BroadcastPosition: broadcast, PositionRequests: requests });
const NONE = chan(false, false), REQUESTS = chan(false, true), BROADCAST = chan(true, true), PRECISE = chan(true, true, 32);

await closeAll();
let A;
const shot = async name => writeFileSync(`${RUN}/${name}.png`, Buffer.from((await A.send('Page.captureScreenshot', { format: 'png' })).data, 'base64'));
/** A fresh start with this channel; a permission belongs to the tab, so it is set on the new one and the page loaded again. */
const start = async (channel, { sharing = null, permission = null, fix = true } = {}) => {
  if (A) await A.close();
  A = await open(A_URL);
  await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify([channel]))}); ${sharing ? `localStorage.setItem('location_sharing', ${JSON.stringify(JSON.stringify(sharing))})` : `localStorage.removeItem('location_sharing')`}; localStorage.removeItem('location_info_dismissed'); localStorage.removeItem('location_skipped'); true`);
  await A.send('Browser.resetPermissions');
  if (permission) await A.send('Browser.setPermission', { origin, permission: { name: 'geolocation' }, setting: permission });
  await A.send('Emulation.setGeolocationOverride', fix ? { latitude: 39.9990, longitude: -105.2830, accuracy: 10 } : {}); // {} = the position is unavailable
  await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(3000);
};
const look = () => A.ev(`(() => { const p = document.querySelector('.app-bar .app-loc'), i = p.querySelector('i'), b = document.querySelector('[data-testid=location-bar]'), q = t => document.querySelector('[data-testid=' + t + ']');
  const sw = q('location-switch');
  return { colour: (p.className.match(/\\b(ok|wait|off|idle)\\b/) || [])[1], icon: (i.className.match(/(pos-[a-z-]+|bi-geo-alt(-fill)?)/) || [])[1], title: p.title, arrow: p.classList.contains('pointed'),
    bar: b && { text: q('location-bar-open').textContent.trim().replace(/\\s+/g, ' '), green: b.classList.contains('info'), link: getComputedStyle(q('location-bar-open').querySelector('u')).textDecorationLine },
    sw: sw && { on: sw.checked, tint: (sw.parentElement.className.match(/pref-switch-(red|yellow)/) || [])[1] ?? '', note: q('location-switch-note').textContent.trim() } }; })()`);
const is = (s, colour, icon) => s.colour === colour && s.icon === icon;
const saved = () => A.ev(`JSON.parse(localStorage.getItem('location_sharing') ?? '{}')`);
const flip = () => A.ev(`document.querySelector('[data-testid=location-switch]').click(); true`);
const settled = colour => A.waitFor(`document.querySelector('.app-bar .app-loc').classList.contains('${colour}')`, 15000);
const J = JSON.stringify;

// ---- A new user ----
await start(NONE);
let s = await look();
ok('LO.1 a new user whose channels share no position: a grey crossed-out pin, and a green bar that only says location can be shared', is(s, 'idle', 'pos-off') && s.bar?.green && s.bar.text === 'You can share your location on the map. Settings' && s.bar.link === 'underline' && s.arrow, J(s));
await shot('location-bar-green');
await A.ev(`document.querySelector('[data-testid=location-bar-dismiss]').click(); true`); await sleep(400);
const gone = !(await look()).bar;
await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(3000);
const stays = !(await look()).bar;
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify([REQUESTS]))}); true`);
await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(3000); s = await look();
ok('LO.1b the green bar\'s X hides it for good; a channel that shares a position brings the red one', gone && stays && s.bar && !s.bar.green, J([gone, stays, s.bar]));
for (const [id, channel, icon, what] of [['LO.2a', REQUESTS, 'bi-geo-alt', 'answers requests: hollow'], ['LO.2b', BROADCAST, 'bi-geo-alt-fill', 'shares it: filled'], ['LO.2c', PRECISE, 'pos-precise', 'shares it precisely: with a crosshair']]) {
  await start(channel); s = await look();
  ok(`${id} a new user with a channel that ${what}; red, with a red bar, and nothing is switched on by itself`, is(s, 'off', icon) && s.bar && !s.bar.green && s.bar.text === "You're not sharing your location. Settings" && (await saved()).Enabled !== true, J(s));
}
await shot('location-bar-red');
const arrow = await A.ev(`(() => { const p = document.querySelector('.app-bar .app-loc').getBoundingClientRect(), b = document.querySelector('[data-testid=location-bar]').getBoundingClientRect(), h = document.querySelector('.app-bar').getBoundingClientRect(); return { barUnderHeader: Math.abs(b.top - h.bottom) < 1, thin: b.height <= 40, arrow: getComputedStyle(document.querySelector('.app-bar .app-loc'), '::before').borderBottomWidth, pinMiddle: (p.left + p.right) / 2 }; })()`);
ok('LO.2d the bar is thin, right under the header, with an arrow under the pin', arrow.barUnderHeader && arrow.thin && arrow.arrow === '8px', J(arrow));

// ---- The bar ----
await A.ev(`document.querySelector('[data-testid=location-bar-dismiss]').click(); true`); await sleep(400);
s = await look();
ok('LO.3 its X hides the bar and the arrow, and opens nothing', !s.bar && !s.arrow && !s.sw && s.colour === 'off', J(s));
await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(3000);
ok('LO.3b opened again, the bar is back', !!(await look()).bar);
await A.ev(`document.querySelector('[data-testid=location-bar-open]').click(); true`); await sleep(800);
s = await look();
ok('LO.4 tapping the bar elsewhere opens the location settings: the switch is red and off, and says to turn it on', s.sw && !s.sw.on && s.sw.tint === 'red' && /Turn this on: your browser and device will ask/.test(s.sw.note), J(s.sw));
await shot('location-switch-red');
ok('LO.4d Position settings list Share my location before the Channel row', await A.ev(`(() => { const share = [...document.querySelectorAll('.pref-row')].find(r => r.textContent.includes('Share my location')); const chan = document.querySelector('[data-testid=position-channel-row]'); return !!share && !!chan && !!(share.compareDocumentPosition(chan) & Node.DOCUMENT_POSITION_FOLLOWING); })()`));

// ---- The pull start ----
await start(PRECISE, { permission: 'granted' });
await A.tab('Conversations');
await A.ev(`document.querySelector('.app-bar .app-loc').click(); true`); await sleep(800);
s = await look();
ok('LO.5 tapping the pin opens the location settings and starts nothing, even when the browser allows location', s.sw && !s.sw.on && s.colour === 'off', J(s));
await flip();
const on = await settled('ok'); await sleep(500); s = await look();
ok('LO.6 the switch starts it: on, green, saved; the pin green with the crosshair, no bar', on && s.sw.on && s.sw.tint === '' && is(s, 'ok', 'pos-precise') && !s.bar && (await saved()).Enabled === true && /precise position is shared/.test(s.title), J(s));

// What the channels share changes: the shape follows, the colour stays.
for (const [id, channel, icon] of [['LO.7a', BROADCAST, 'bi-geo-alt-fill'], ['LO.7b', REQUESTS, 'bi-geo-alt'], ['LO.7c', NONE, 'bi-geo-alt']]) {
  await start(channel, { permission: 'granted', sharing: { Enabled: true, EverEnabled: true } }); await settled('ok'); s = await look();
  ok(`${id} location works, ${id === 'LO.7a' ? 'it shares an approximate position: green and filled' : id === 'LO.7b' ? 'requests only: green and hollow' : 'no channel shares it: green and hollow, not an error'}`, is(s, 'ok', icon) && !s.bar, J(s));
}

// ---- Switched off on purpose ----
for (const [id, channel, icon] of [['LO.8a', REQUESTS, 'pos-off'], ['LO.8b', BROADCAST, 'pos-fill-off'], ['LO.8c', PRECISE, 'pos-precise-off']]) {
  await start(channel, { permission: 'granted', sharing: { Enabled: true, EverEnabled: true } }); await settled('ok');
  await A.ev(`document.querySelector('.app-bar .app-loc').click(); true`); await sleep(700); await flip(); await settled('idle'); s = await look();
  ok(`${id} switched off in the settings: grey, the same shape crossed out, no bar`, is(s, 'idle', icon) && !s.bar && !s.sw.on && s.sw.tint === '', J(s));
}
await shot('location-off');

// ---- A pull start that fails ----
await start(BROADCAST, { permission: 'denied' });
await A.ev(`document.querySelector('.app-bar .app-loc').click(); true`); await sleep(800);
await flip(); await A.waitFor(`/blocks location/.test(document.querySelector('[data-testid=location-switch-note]').textContent) && !document.querySelector('[data-testid=location-switch]').checked`, 15000);
s = await look();
ok('LO.9 the browser refuses: the switch is off and red again and says why; so does the bar', !s.sw.on && s.sw.tint === 'red' && /Your browser blocks location for this site/.test(s.sw.note) && s.bar.text === 'Your browser blocks location for this site. Settings', J(s));
ok('LO.9b the steps for this device, and only those, stand right under the switch', await A.ev(`(() => { const help = document.querySelector('[data-testid=position-blocked]'), row = document.querySelector('[data-testid=location-switch]').closest('.pref-row'), next = document.querySelector('[data-testid=position-channel-row]'); return help?.previousElementSibling === row && help.nextElementSibling === next && /^Computer: click the icon at the left end of the address bar/.test(help.textContent.trim()) && !/Android|iPhone/.test(help.textContent); })()`), await A.ev(`document.querySelector('[data-testid=position-blocked]')?.textContent`));
await shot('location-switch-blocked');
// Another try that fails at once must not move the page: where things are is noted in every frame meanwhile.
await A.ev(`(() => { const at = s => Math.round(document.querySelector(s)?.getBoundingClientRect().top ?? -1); window.__at = new Set(); const t0 = performance.now(); const f = () => { window.__at.add([at('[data-testid=location-bar]'), at('.app-content'), at('[data-testid=location-switch]'), at('[data-testid=position-channel-row]'), at('[data-testid=position-blocked]')].join()); if (performance.now() - t0 < 3000) requestAnimationFrame(f); }; f(); return true; })()`);
await flip(); await sleep(3300);
const places = await A.ev(`[...window.__at]`); s = await look();
ok('LO.9c a try that fails at once does not move anything on the page (bar, switch, rows, help)', places.length === 1 && !/-1/.test(places[0]) && !s.sw.on && s.sw.tint === 'red', J(places));
await A.send('Browser.setPermission', { origin, permission: { name: 'geolocation' }, setting: 'granted' });
await flip(); const second = await settled('ok'); s = await look();
ok('LO.10 allowed now, the next pull starts it', second && s.sw.on && s.sw.tint === '', J(s));

await start(BROADCAST, { permission: 'granted', fix: false });
await A.ev(`document.querySelector('.app-bar .app-loc').click(); true`); await sleep(800);
await flip(); await A.waitFor(`/Check that location services are on/.test(document.querySelector('[data-testid=location-switch-note]').textContent)`, 40000); await sleep(500);
s = await look();
ok('LO.11 the device has no location (switched off there): off and red again, and it says to check location services', !s.sw.on && s.sw.tint === 'red' && s.colour === 'off', J(s));

// ---- Working, then gone ----
await start(BROADCAST, { permission: 'granted', sharing: { Enabled: true, EverEnabled: true } }); await settled('ok');
await A.ev(`document.querySelector('.app-bar .app-loc').click(); true`); await sleep(700);
await A.send('Emulation.setGeolocationOverride', {});
const lost = await settled('wait'); s = await look();
ok('LO.12 a location that worked and drops out: yellow, the switch stays on, no bar yet', lost && s.sw.on && s.sw.tint === 'yellow' && /dropped out/.test(s.sw.note) && is(s, 'wait', 'bi-geo-alt-fill') && !s.bar, J(s));
await shot('location-switch-yellow');
await A.send('Emulation.setGeolocationOverride', { latitude: 39.9990, longitude: -105.2830, accuracy: 10 });
ok('LO.12b and green again by itself once it is back', await A.waitFor(`document.querySelector('.app-bar .app-loc').classList.contains('ok')`, 30000), J(await look()));

await A.ev(`localStorage.removeItem('mesh_channels'); localStorage.removeItem('location_sharing'); true`);
await A.send('Browser.resetPermissions');
await A.send('Emulation.clearGeolocationOverride');
done();
