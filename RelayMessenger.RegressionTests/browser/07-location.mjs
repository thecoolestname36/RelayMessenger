// LO: location sharing is never switched on by itself; the first-run prompt and the header location icon.
import { open, ok, done, closeAll, sleep, A_URL } from './lib.mjs';

const origin = new URL(A_URL).origin;
const fresh = `localStorage.removeItem('location_sharing'); true`;
const icon = `document.querySelector('.app-bar .app-loc')`;
const iconClass = A => A.ev(`${icon}?.className ?? ''`);
const view = A => A.ev(`document.querySelector('.app-bar-title')?.textContent?.trim()`);
const prompt = A => A.ev(`document.querySelector('.app-banners')?.innerText ?? ''`);
const sharingSaved = A => A.ev(`JSON.parse(localStorage.getItem('location_sharing') ?? '{}').Enabled === true`);

await closeAll();
let A = await open(A_URL);
await A.ev(fresh);
await A.close(); A = await open(A_URL);
await A.send('Browser.resetPermissions');

ok('LO.1 first run: the prompt offers sharing', /Share your location\?/.test(await prompt(A)) && /Enable/.test(await prompt(A)));
ok('LO.2 first run: sharing is not on by itself', !(await sharingSaved(A)) && /idle/.test(await iconClass(A)), await iconClass(A));
// The banner says, separately, what enabling location does: broadcasting on a channel, only answering requests, or nothing yet.
const bannerId = id => A.ev(`!!document.querySelector('[data-testid=${id}]')`);
ok('LO.1b a channel that broadcasts: the banner says you will show on the mesh map for that channel', await bannerId('location-prompt-channel') && /show on the mesh map for everyone on "LongFast"/.test(await A.ev(`document.querySelector('[data-testid=location-prompt-channel]').textContent`)) && !(await bannerId('location-prompt-requests')) && !(await bannerId('location-prompt-nochannel')));
for (const [id, channels, expect] of [
  ['LO.1c', [{ Name: 'LongFast', Psk: 'AQ==', PositionPrecision: 13, BroadcastPosition: false, PositionRequests: true }], ['location-prompt-requests', /Nodes on "LongFast" can ask for your position and get it\. Nothing is broadcast/]],
  ['LO.1d', [{ Name: 'LongFast', Psk: 'AQ==', PositionPrecision: 13, BroadcastPosition: false, PositionRequests: false }], ['location-prompt-nochannel', /No channel shares your position yet/]],
]) {
  await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(channels))}); true`);
  await A.close(); A = await open(A_URL);
  const others = ['location-prompt-channel', 'location-prompt-requests', 'location-prompt-nochannel'].filter(t => t !== expect[0]);
  ok(`${id} ${id === 'LO.1c' ? 'requests enabled, nothing broadcast: the banner says nodes can ask, and nothing is broadcast' : 'both switches off everywhere: the banner says no channel shares your position'}`,
    await bannerId(expect[0]) && expect[1].test(await A.ev(`document.querySelector('[data-testid=${expect[0]}]').textContent`)) && !(await others.reduce(async (acc, t) => (await acc) || await bannerId(t), false)), await prompt(A));
}
await A.ev(`localStorage.removeItem('mesh_channels'); true`); // the next start seeds LongFast with its position on, as before
await A.close(); A = await open(A_URL);
await A.send('Browser.resetPermissions');
await A.clickExact('.app-banners button', 'Not now'); await sleep(500);
ok('LO.3a "Not now" hides the banner for this visit', !/Share your location\?/.test(await prompt(A)));
await A.close(); A = await open(A_URL);
ok('LO.3 the next load asks again (nothing about "Not now" is saved)', /Share your location\?/.test(await prompt(A)));
ok('LO.4 not shared yet: the icon says so, not that a tap shares', /not shared yet/i.test(await A.ev(`${icon}?.title`)), await A.ev(`${icon}?.title`));
await A.tab('Conversations');
await A.ev(`${icon}.click()`); await sleep(1200);
ok('LO.4b tapping it before the browser allowed location opens the Position settings and starts nothing', await view(A) === 'Settings' && /Share my location/.test(await A.all()) && !(await sharingSaved(A)) && /idle/.test(await iconClass(A)), `${await view(A)} ${await iconClass(A)}`);
ok('LO.4d Position settings list Share my location before the Channel row', await A.ev(`(() => { const share = [...document.querySelectorAll('.pref-row')].find(r => r.textContent.includes('Share my location')); const chan = document.querySelector('[data-testid=position-channel-row]'); return !!share && !!chan && !!(share.compareDocumentPosition(chan) & Node.DOCUMENT_POSITION_FOLLOWING); })()`));

await A.send('Browser.grantPermissions', { origin, permissions: ['geolocation'] });
await A.send('Emulation.setGeolocationOverride', { latitude: 39.9990, longitude: -105.2830, accuracy: 10 });
await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(4000); // the app reads the permission at load (a grant belongs to the tab, so not a new one)
ok('LO.4c once allowed, the icon says a tap shares the location', /Tap to share your location/.test(await A.ev(`${icon}?.title`)), await A.ev(`${icon}?.title`));
await A.tab('Conversations');
await A.ev(`${icon}.click()`);
const on = await A.waitFor(`/\\b(ok|wait)\\b/.test(${icon}.className)`, 15000);
ok('LO.5 tapping the icon while off turns sharing on, in place', on && await sharingSaved(A) && await view(A) === 'Conversations', `${await iconClass(A)} ${await view(A)}`);
await A.ev(`${icon}.click()`); await sleep(800);
ok('LO.6 tapping it while on opens the Position settings', await view(A) === 'Settings' && /Share my location/.test(await A.all()), await view(A));

// Off again, then blocked: the tap tries, the browser refuses, the icon shows Blocked; the next tap shows the help.
await A.ev(`[...document.querySelectorAll('.pref-row')].find(r=>r.textContent.includes('Share my location'))?.querySelector('input[role=switch]')?.click()`); await sleep(800);
await A.send('Browser.setPermission', { origin, permission: { name: 'geolocation' }, setting: 'denied' });
await A.tab('Conversations');
await A.ev(`${icon}.click()`);
const blocked = await A.waitFor(`/blocked/.test(${icon}.className)`, 15000);
ok('LO.7 a blocked browser: the tap asks, and the icon shows Blocked', blocked, await iconClass(A));
await A.ev(`${icon}.click()`); await sleep(1500);
ok('LO.8 tapping Blocked asks again, then shows how to allow it', await view(A) === 'Settings' && /Location is blocked for this site/.test(await A.all()), await view(A));
ok('LO.8b the blocked help sits at the bottom of the Sharing section, under Send now (not after Last sent)', await A.ev(`(() => { const help = document.querySelector('[data-testid=position-blocked]'); const sec = help?.closest('.pref-section'); const send = [...(sec?.querySelectorAll('.pref-row') ?? [])].find(r => r.textContent.includes('Send now')); return !!help && !!send && !!(send.compareDocumentPosition(help) & Node.DOCUMENT_POSITION_FOLLOWING) && !sec.textContent.includes('Last sent'); })()`));

await A.send('Browser.resetPermissions');
await A.send('Emulation.clearGeolocationOverride');
done();
