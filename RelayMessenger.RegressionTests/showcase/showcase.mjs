// Stages a made-up mesh (channels, people, positions, DMs; Alice is a second web app, so her DM with Bob is Direct) on the local regression stack and screenshots the app for
// the README showcase image. All names, keys and places are fictional; the position is a public park in Boulder, CO.
// Run with showcase/make-showcase.sh (the stack's default software WebGL lets MapLibre draw; the OpenFreeMap tiles come from the internet here).
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { open, closeAll, sleep, radio, identity, shareLocation, openHistory, closeHistory, keepHistory, pillCloud, pushInit, contactLink, openContactLink, A_URL, B_URL, RUN } from '../browser/lib.mjs';

const OUT = path.join(RUN, 'showcase');
fs.mkdirSync(OUT, { recursive: true });
const key = name => crypto.createHash('sha256').update('relaymessenger-showcase-' + name).digest('base64'); // 32-byte PSK
const channels = [
  { Name: 'LongFast', Psk: 'AQ==' },
  // Trailhead broadcasts our position, so sharing runs and our own pin is on the map.
  { Name: 'Trailhead', Psk: key('trailhead'), BroadcastPosition: true, PositionRequests: true },
  { Name: 'SAR Team', Psk: key('sar') },
  { Name: 'Family', Psk: key('family') },
];
const ch = name => `${name}:${channels.find(c => c.Name === name).Psk}`;
const people = {
  base: { name: 'Basecamp Relay', short: 'BASE', at: [40.0150, -105.2705] },
  ridge: { name: 'Ridge Runner', short: 'RDGE', at: [39.9875, -105.2930] },
  hawk: { name: 'Canyon Hawk', short: 'HAWK', at: [40.0225, -105.2890] },
  summit: { name: 'Summit Repeater', short: 'SUMT', at: [39.9705, -105.3010] },
};
const me = { lat: 39.9990, lon: -105.2830 }; // Chautauqua Park, Boulder
const alice = { name: 'Alice', short: 'ALIC', at: [40.0035, -105.2640] }; // a second web app (the other origin), not a radio

const openThread = async (p, title) => {
  await p.tab('Conversations');
  await p.ev(`[...document.querySelectorAll('.conv-card')].find(c=>c.querySelector('.conv-title')?.textContent.trim()===${JSON.stringify(title)})?.click()`);
  await sleep(3000);
};
const fake = (cmd, who, ...rest) => radio(cmd, 'canon', 'showcase-' + who, ...rest);
const text = (who, channel, t) => fake('text', who, t, '--channel', ch(channel));
// Taps Approve on a request (a first DM, also from a radio) and goes back to the list: the demo's DMs are all approved.
const approve = async (p, title) => {
  await openThread(p, title);
  if (!await p.ev(`(() => { const b = document.querySelector('[data-testid=request-approve]'); b?.click(); return !!b; })()`)) { console.error(`${title}: no request to approve (${await p.ev(`document.querySelector('.conv-thread')?.innerText.slice(0, 300)`)}).`); process.exit(1); }
  await sleep(1500);
  await p.ev(`document.querySelector('.conv-thread .conv-back')?.click(); true`);
};

await closeAll();
// Headless Chromium has no real Web Push: the stub lets a chat's notifications be turned on, so the header's bell is in the pictures.
const init = pushInit('showcase', { permission: 'granted' });
// Bob has the stack's admin key: only an approved user or admin can keep a chat and turn on its notifications.
const adminKey = fs.readFileSync(path.join(RUN, 'admin.key'), 'utf8').trim();
let p = await open(A_URL, { init });
// The demo identity and channels; no first-run location banner in the pictures.
await p.ev(`(()=>{const id=JSON.parse(localStorage.getItem('mesh_identity')); id.LongName='Bob'; id.ShortName='BOB'; id.PrivateKey=${JSON.stringify(adminKey)};
  localStorage.setItem('mesh_identity', JSON.stringify(id));
  localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(channels))});
  return true;})()`);
await p.close();
p = await open(A_URL, { init });
const origin = new URL(A_URL).origin;
const offset = ((7 - new Date().getUTCHours()) % 24 + 36) % 24 - 12; // the zone where it is about 7 AM now
await p.send('Emulation.setTimezoneOverride', { timezoneId: offset === 0 ? 'Etc/GMT' : `Etc/GMT${offset > 0 ? '-' : '+'}${Math.abs(offset)}` });
// The app reads the location permission when it starts, so it is granted before the reload.
await p.send('Browser.grantPermissions', { origin, permissions: ['geolocation'] });
await p.send('Emulation.setGeolocationOverride', { latitude: me.lat, longitude: me.lon, accuracy: 8 });
await p.send('Page.reload'); // the app reads its time zone when it starts
await p.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000);
await sleep(5000);
await p.ev(`[...document.querySelectorAll('[data-testid=location-bar-dismiss]')].forEach(b => b.click()); true`); // no first-run banner in the pictures
if (!await shareLocation(p)) { console.error('Sharing the location did not start.'); process.exit(1); }
await sleep(2000);
const self = await identity(p);
await p.tab('Conversations');

// Alice: the same channel (Trailhead, sharing her position), her own browser on the other origin.
const aliceChannels = JSON.stringify([channels[0], { ...channels[1] }]);
let al = await open(B_URL, { seed: false, geo: { latitude: alice.at[0], longitude: alice.at[1] }, init: `try { if (!localStorage.getItem('staged_showcase')) { localStorage.setItem('staged_showcase', '1'); localStorage.setItem('mesh_channels', ${JSON.stringify(aliceChannels)}); } } catch {}` });
await al.ev(`(()=>{const id=JSON.parse(localStorage.getItem('mesh_identity')); id.LongName=${JSON.stringify(alice.name)}; id.ShortName=${JSON.stringify(alice.short)}; localStorage.setItem('mesh_identity', JSON.stringify(id)); return true;})()`);
await al.send('Page.reload');
await al.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000);
await sleep(5000);
await al.ev(`[...document.querySelectorAll('[data-testid=location-bar-dismiss]')].forEach(b => b.click()); true`);
if (!await shareLocation(al)) { console.error('Sharing Alice\'s location did not start.'); process.exit(1); }
// A hidden tab is throttled and loads no history, so whoever acts is in front and Bob's tab is in front again after.
const front = q => q.send('Page.bringToFront');
const alSay = async (t, title) => {
  await front(al);
  if (title) await openThread(al, title);
  await al.ev(`(()=>{const a=document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,'value').set.call(a, ${JSON.stringify(t)}); a.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);
  await sleep(300);
  await al.ev(`document.querySelector('.conv-send')?.click()`);
  await al.waitFor(`[...document.querySelectorAll('.conv-messages')].some(m => m.textContent.includes(${JSON.stringify(t)}))`, 15000);
  await sleep(3000);
  await front(p);
};
await front(p);

for (const [who, x] of Object.entries(people)) {
  fake('nodeinfo', who, x.name, '--short', x.short);
  fake('position', who, String(x.at[0]), String(x.at[1]));
}
const dm = (who, t) => fake('dm', who, self.node, self.pub, t);
const say = async t => {
  await p.ev(`(()=>{const a=document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,'value').set.call(a, ${JSON.stringify(t)}); a.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);
  await sleep(300);
  await p.ev(`document.querySelector('.conv-send')?.click()`);
  // Wait until the bubble shows, so the next fake radio message really comes after it (the page is slow while the
  // map renders with software WebGL, and a reply's time is taken when the app handles the tap).
  await p.waitFor(`[...document.querySelectorAll('.conv-messages')].some(m => m.textContent.includes(${JSON.stringify(t)}))`, 15000);
  await sleep(6000);
};

text('hawk', 'Family', 'Dinner at 6 tonight?');
text('base', 'SAR Team', 'Radio check, all teams please ack.');
text('hawk', 'SAR Team', 'Team 2 ack, at the second switchback.');
text('summit', 'LongFast', 'Summit repeater on solar, battery at 98%.');
text('ridge', 'LongFast', 'Anyone near the Mesa Trail junction?');
dm('ridge', 'Sent you my GPX for the loop.');
text('base', 'Trailhead', 'Morning all, Basecamp Relay is up for the day.');
text('hawk', 'Trailhead', 'Forecast says clear until 2, then wind.');
await alSay('Meeting at the Chautauqua lot at 7:30. Bring layers!', 'Trailhead');
text('ridge', 'Trailhead', 'Trail is dry past the first bridge.');
await sleep(1500);
await openThread(p, 'Trailhead');
// Notifications on (which keeps the channel's history too): the header shows the green cloud and bell.
const notifies = async title => {
  const bell = await p.waitFor(`!!document.querySelector('.conv-thread [data-testid=conv-bell].bell-on')`, 15000);
  if (!bell || !(await pillCloud(p))?.stored) { console.error(`${title}: the header does not show stored history and notifications on.`); process.exit(1); }
};
await openHistory(p);
await p.ev(`document.querySelector('[data-testid=notify-action]')?.click()`);
await p.waitFor(`document.querySelector('[data-testid=notify-icon]')?.getAttribute('data-state') === 'on'`, 20000);
await closeHistory(p);
await notifies('Trailhead');
await say('On my way, 10 minutes out.');
await alSay('Saving you a spot by the ranger cottage.');
await sleep(1500);
// light: 'received' or 'sent' stops the Connection icon's light (ui.js, connLight) at its best moment, as if a packet just passed.
const shot = async (name, light) => {
  await p.send('Emulation.setDeviceMetricsOverride', { width: 412, height: 892, deviceScaleFactor: 2, mobile: true });
  await sleep(800);
  if (light) await p.ev(`(() => { const all = () => [...document.querySelectorAll('.conn-light')].flatMap(s => s.getAnimations({ subtree: true }));
    all().forEach(a => a.cancel()); relayMessenger.connLight('${light}'); all().forEach(a => { a.pause(); a.currentTime = 950; }); return true; })()`);
  const s = await p.send('Page.captureScreenshot', { format: 'png' });
  fs.writeFileSync(path.join(OUT, name + '.png'), Buffer.from(s.data, 'base64'));
  if (light) await p.ev(`document.querySelectorAll('.conn-light').forEach(s => s.getAnimations({ subtree: true }).forEach(a => a.cancel())); true`);
  console.log('shot', name);
};
await shot('2-channel', 'received');

await p.tab('Conversations');
// Alice opens Bob's contact link (Share my contact) and writes: the DM is Direct from her first message, and Bob needs no approval for it.
const link = await contactLink(p);
await front(al);
if (!link || !await openContactLink(al, link)) { console.error('Alice could not open Bob\'s contact link.'); process.exit(1); }
await alSay('Morning! Still in for the Royal Arch hike?');
await sleep(1500);
await p.tab('Conversations');
await openThread(p, 'Alice');
await keepHistory(p, 'Keep history'); // a direct message notifies once its history is kept
await notifies('Alice');
await say('Definitely. Leaving in 20.');
await alSay('Did you grab the spare battery pack?');
await sleep(3000);
await say('Yes, two of them. See you at the lot.');
await alSay('Perfect, thanks!');
await sleep(1500);
// Keeping the history opened a hole: the picture shows the thread once it is closed.
if (!await p.waitFor(`!document.querySelector('[data-testid=conv-loading-earlier]')`, 30000)) { console.error('The DM still loads earlier messages.'); process.exit(1); }
await shot('3-dm');

await p.tab('Conversations');
dm('hawk', 'Thanks for relaying earlier!');
await sleep(2000);
await approve(p, 'Ridge Runner'); await approve(p, 'Canyon Hawk');
await p.tab('Conversations');
await shot('1-conversations');

// Only the made-up mesh: a real browser left open on this origin joins the local relay and shares its real position,
// so any node that is not part of the demo is removed before the map is shot.
const demo = new Set([...Object.values(people).map(x => x.short), 'BOB', alice.short]);
await p.tab('Nodes');
for (let i = 0; i < 10; i++) {
  const stranger = await p.ev(`(()=>{const ok=${JSON.stringify([...demo])};
    const c=[...document.querySelectorAll('.node-card')].find(c=>!ok.includes(c.innerText.trim().split('\n')[0].trim()));
    if(!c) return false; c.click(); return true;})()`);
  if (!stranger) break;
  await sleep(800);
  await p.clickText('button', 'Remove node'); await sleep(500);
  await p.clickExact('.app-modal button', 'Remove'); await sleep(800);
  await p.tab('Nodes');
}
await p.tab('Map');
if (!await p.waitFor(`!!document.querySelector('.map-node-chip-me')`, 20000)) {
  console.error(`Our own pin is not on the map (location icon: ${await p.ev(`document.querySelector('.app-bar .app-loc')?.getAttribute('aria-label')`)}).`);
  process.exit(1);
}
await sleep(8000);
await shot('4-map', 'sent');
await p.tab('Nodes');
await sleep(1500);
await shot('5-nodes');
process.exit(0);
