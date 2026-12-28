// IN: channel links. A shares channels from their thread headers: a link and a QR code for a web app (the key, and the number if
// the channel has one) and a link for a radio. B opens them: joining asks nothing, also where the number is taken, and B reads what
// A sends Direct and on Broadcast. Only a name that is there with another key asks. What a link proposes, sharing a
// position and notifications (notify=1), is a switch in one popup. The key stays in the URL fragment and leaves the address bar at once.
import crypto from 'node:crypto';
import { writeFileSync } from 'node:fs';
import { open, ok, done, closeAll, sleep, openCard, say, setSending, broadcastChannel, directChannel, pushInit, A_URL, B_URL, RUN } from './lib.mjs';

const NAME = 'Invite09', BARE = 'Bare09', POS = 'InvPos09', NOTE = 'Note09';
const key = (bytes = 32) => crypto.randomBytes(bytes).toString('base64');
const KEY = key(), BAREKEY = key(16), POSKEY = key(), NOTEKEY = key(), OWNKEY = key();
const bytes = (tag, b) => Buffer.concat([Buffer.from([tag, b.length]), b]);
/** A ChannelSet in base64url: one ChannelSettings (psk, name) for each [name, pskBase64]. */
const payload = (...list) => Buffer.concat(list.map(([name, psk]) => bytes(0x0a, Buffer.concat([bytes(0x12, Buffer.from(psk, 'base64')), bytes(0x1a, Buffer.from(name))])))).toString('base64url');
const LF = broadcastChannel('LongFast', 'AQ==', 0); // no position on it: joining and saving then decide what the pin shows
const aChannels = [LF, broadcastChannel(NAME, KEY, 1), directChannel(BARE, BAREKEY), directChannel(POS, POSKEY, { PositionPrecision: 16, BroadcastPosition: true }), directChannel(NOTE, NOTEKEY, { Notify: true })];
const bChannels = [LF, broadcastChannel('Own09', OWNKEY, 1)]; // number 1 is taken here by another channel
const bOrigin = new URL(B_URL).origin;
const toB = url => url.replace(new URL(A_URL).origin, bOrigin);
const push = pushInit('in09');

const channels = p => p.ev(`JSON.parse(localStorage.getItem('mesh_channels') || '[]')`);
const find = async (p, name) => (await channels(p)).find(c => c.Name === name);
const TITLE = `document.querySelector('.conv-thread .conv-header-title .conv-title')?.textContent.trim()`;
const threadTitle = p => p.ev(`${TITLE} ?? ''`);
const opened = (p, name) => p.waitFor(`${TITLE} === ${JSON.stringify(name)}`, 30000);
const text = (p, id) => p.ev(`document.querySelector('[data-testid=${id}]')?.innerText ?? ''`);
const asks = p => p.ev(`!!document.querySelector('[data-testid=invite-dialog], [data-testid=invite-error]')`);
const press = async (p, id) => { await p.ev(`document.querySelector('[data-testid=${id}]')?.click(); true`); await sleep(800); };
const shot = async (p, name) => writeFileSync(`${RUN}/${name}.png`, Buffer.from((await p.send('Page.captureScreenshot', { format: 'png' })).data, 'base64'));
/** The share dialog of a channel, from its thread's header. */
const share = async (p, name) => {
  await openCard(p, name);
  await p.ev(`document.querySelector('.conv-thread .conv-share').click(); true`);
  await p.waitFor(`!!document.querySelector('[data-testid=share-dialog] .share-link-url')`, 5000);
  const d = await p.ev(`(() => { const q = s => document.querySelector('[data-testid=' + s + ']');
    return { url: q('share-link')?.querySelector('.share-link-url')?.textContent.trim() ?? '', tag: q('share-link')?.tagName, position: q('share-position')?.innerText ?? '',
      radio: q('share-radio-link')?.textContent.trim() ?? '', radioCopy: !!document.querySelector('[data-testid=share-dialog] .share-radio .copy-btn'), qr: !!document.querySelector('[data-testid=share-qr] svg'),
      qrLabel: q('share-qr')?.innerHTML.includes('QR code to join') ?? false, danger: !!q('share-danger'), text: q('share-dialog')?.innerText ?? '', editable: !!document.querySelector('[data-testid=share-dialog] input, [data-testid=share-dialog] textarea') }; })()`);
  await p.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(500);
  return d;
};
/** "Join link" above the list, with a pasted link. */
const paste = async (p, link) => {
  await p.ev(`document.querySelector('.conv-thread .conv-back')?.click(); true`);
  await p.tab('Conversations');
  await p.ev(`document.querySelector('[data-testid=conv-join-link]')?.click(); true`); await sleep(500);
  await p.ev(`(()=>{const a=document.querySelector('[data-testid=import-dialog] textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,'value').set.call(a, ${JSON.stringify(link)}); a.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);
  await sleep(300);
  await p.clickExact('[data-testid=import-dialog] button', 'Continue'); await sleep(1500);
};

await closeAll();
let A = await open(A_URL);
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(aChannels))}); true`);
await A.close(); A = await open(A_URL);

const named = await share(A, NAME), bare = await share(A, BARE);
ok('IN.1 the share dialog shows a link with the channel in the fragment, not the query, and a danger note for the key',
  named.url.startsWith(new URL(A_URL).origin + '/#channel=') && !named.url.includes('?') && /contain the channel's key/.test(named.text) && named.danger, named.url);
ok('IN.2 the link is not editable and tapping it copies it', !named.editable && named.tag === 'BUTTON');
ok('IN.2b the link and its QR code carry the channel\'s number; a channel without one has none in its link', named.qr && named.qrLabel && named.url.endsWith('&number=1') && bare.qr && !/number=/.test(bare.url), `${named.url} | ${bare.url}`);
const radioSet = Buffer.from(named.radio.split('#')[1] ?? '', 'base64url');
ok('IN.2c beside it a Meshtastic link for a radio, to copy: the channel with its name and key, added to what the radio has',
  named.radio.startsWith('https://meshtastic.org/e/?add=true#') && named.radioCopy && radioSet.includes(Buffer.from(NAME)) && radioSet.includes(Buffer.from(KEY, 'base64')), named.radio);
ok('IN.2d a channel with no position shared says its link shares none', /This link does not share a position/.test(bare.position), bare.position);

// B (its own origin, so its own identity and channels) opens the link.
let B = await open(B_URL, { init: push });
await B.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(bChannels))}); ['location_sharing', 'location_skipped', 'notify_asked'].forEach(k => localStorage.removeItem(k)); true`);
await B.close();
B = await open(toB(named.url), { init: push });
const joinedOpen = await opened(B, NAME);
ok('IN.4 opening the link joins and opens the thread, asking nothing', joinedOpen && !(await asks(B)), await threadTitle(B));
const nameOnly = await B.ev(`({ name: !!document.querySelector('[data-testid=join-name]'), switches: document.querySelectorAll('[data-testid=join-options] [role=switch]').length })`);
ok('IN.4b who has no name of their own yet is asked for one, also when the link proposes nothing else', nameOnly.name && nameOnly.switches === 0, JSON.stringify(nameOnly));
await press(B, 'join-done');
let joined = await channels(B);
const got = joined.at(-1), own = joined.find(c => c.Name === 'Own09');
ok('IN.6 the channel has the link\'s name, key and number and starts Direct, after the others; the channel that had that number keeps it',
  got?.Name === NAME && got.Psk === KEY && got.Number === 1 && got.Mode === 1 && own?.Number === 1 && joined[0].Name === 'LongFast', JSON.stringify(joined));
const address = await B.ev(`location.href`);
ok('IN.5 the invite is taken out of the address bar', !address.includes('channel=') && !address.includes('number=') && !address.includes('#'), address);
await B.ev(`history.back(); true`); await sleep(800);
ok('IN.6b Back from the thread shows the conversation list, not out of the app', await B.ev(`!document.querySelector('.conv-thread .conv-composer') && document.querySelectorAll('.conv-card').length > 0`));
await openCard(B, NAME);

// B reads both ways A can send.
const modeOf = t => B.ev(`[...document.querySelectorAll('.conv-bubble')].find(x => x.innerText.includes(${JSON.stringify(t)}))?.querySelector('[data-testid=msg-mode]')?.dataset.mode ?? null`);
const arrives = t => B.waitFor(`document.querySelector('.conv-messages')?.textContent.includes(${JSON.stringify(t)})`, 30000);
const t1 = `on the air ${Date.now()}`, t2 = `for web apps ${Date.now()}`;
await openCard(A, NAME);
await say(A, t1);
ok('IN.7 B reads what A sends on Broadcast, marked so', await arrives(t1) && (await modeOf(t1)) === 'broadcast', String(await modeOf(t1)));
await setSending(A, NAME, 'direct');
await say(A, t2);
ok('IN.7b and what A sends Direct', await arrives(t2) && (await modeOf(t2)) === 'direct', String(await modeOf(t2)));

// The same link again: already there by name and key, so the thread just opens.
let before = JSON.stringify(await channels(B));
await B.close();
B = await open(toB(named.url), { init: push });
ok('IN.8 the same link again opens the thread and changes nothing', await opened(B, NAME) && !(await asks(B)) && JSON.stringify(await channels(B)) === before, await threadTitle(B));

// The same name with another key: names are unique on a device, so this one asks.
const otherKey = key();
const otherLink = `${bOrigin}/#channel=${payload([NAME, otherKey])}&number=3`;
await paste(B, otherLink);
const dialog = await text(B, 'invite-dialog');
ok('IN.17 a name that is here with another key asks whether to replace it, and says what that removes',
  new RegExp(`Replace "${NAME}"\\?`).test(dialog) && dialog.includes(`${NAME} is on this device with another key.`) && /removes that channel, with its messages on this device/.test(dialog), dialog.replace(/\n/g, ' | '));
await press(B, 'invite-cancel');
await openCard(B, NAME);
ok('IN.17b Cancel changes nothing: the channels as they were, the messages there', !(await asks(B)) && JSON.stringify(await channels(B)) === before && await arrives(t1), JSON.stringify(await channels(B)));
await paste(B, otherLink);
await press(B, 'invite-replace');
await opened(B, NAME);
const replaced = (await channels(B)).filter(c => c.Name === NAME);
const messages = await B.ev(`document.querySelector('.conv-messages')?.textContent ?? ''`);
ok('IN.17c Replace takes the link\'s channel in its place, without the old one\'s messages',
  replaced.length === 1 && replaced[0].Psk === otherKey && replaced[0].Number === 3 && !messages.includes(t1) && !messages.includes(t2), JSON.stringify(replaced));

// A damaged link says so.
await B.close();
B = await open(bOrigin + '/#channel=%25%25', { init: push });
ok('IN.9 a damaged link shows "Can\'t read this invite"', await B.waitFor(`!!document.querySelector('[data-testid=invite-error]')`, 15000));
await B.clickExact('[data-testid=invite-error] button', 'Close'); await sleep(500);

// "Join link": a channel without a number, a radio's links, and links with several channels.
await paste(B, toB(bare.url));
let c = await find(B, BARE);
ok('IN.18 a link without a number gives a channel without one, asking nothing', c?.Psk === BAREKEY && c.Number === null && await threadTitle(B) === BARE && !(await asks(B)), JSON.stringify(c));
await paste(B, `https://meshtastic.org/e/?add=true#${payload(['Add09', key(16)])}`);
c = await find(B, 'Add09');
ok('IN.10 a Meshtastic link that adds to a radio is read, and gives no number', !!c && c.Number === null && await threadTitle(B) === 'Add09', JSON.stringify(c));
await paste(B, 'https://meshtastic.org/e/#CgMSAQESBggBQANIAQ');
ok('IN.10b a pasted Meshtastic link for a channel already here (LongFast) just opens it', await threadTitle(B) === 'LongFast' && !(await asks(B)) && (await channels(B)).filter(x => x.Name === 'LongFast').length === 1, await threadTitle(B));
await paste(B, `https://meshtastic.org/e/#${payload(['Two09a', key(16)], ['Two09b', key(16)])}`);
const twoA = await find(B, 'Two09a'), twoB = await find(B, 'Two09b');
ok('IN.14 a radio\'s whole set of two channels is joined without a question, numbered in its order from 0', twoA?.Number === 0 && twoB?.Number === 1 && !(await asks(B)), JSON.stringify([twoA, twoB]));
before = JSON.stringify(await channels(B));
await paste(B, `https://meshtastic.org/e/#${payload(['Three09', key(16)], ['Own09', key(16)])}`);
const set = await text(B, 'invite-dialog');
ok('IN.14b a set with a name that is here with another key asks in a dialog that lists both', /Join 2 channels\?/.test(set) && /Three09/.test(set) && /Own09 is on this device with another key\./.test(set), set.replace(/\n/g, ' | '));
await press(B, 'invite-cancel');
ok('IN.14c Cancel joins neither', JSON.stringify(await channels(B)) === before);

// A link tapped while the app is already open changes only the fragment: no page loads, and the app still takes it.
await B.ev(`window.__same = true`);
await B.send('Page.navigate', { url: `${bOrigin}/#channel=${payload(['Open09', key(16)])}&push=abcdefghijklmnop` });
const reached = await opened(B, 'Open09');
ok('IN.16 a link that reaches the open app is joined without a reload, and it and its key leave the address',
  reached && await B.ev(`!!window.__same && !location.href.includes('#') && !location.href.includes('push')`), await B.ev(`location.href`));

// notify=1: the sharer has notifications on, so the app asks after joining.
const switchOn = id => B.ev(`document.querySelector('[data-testid=${id}]')?.checked ?? null`);
const note = await share(A, NOTE);
await paste(B, toB(note.url));
const popped = await B.waitFor(`!!document.querySelector('[data-testid=join-notify]')`, 15000);
const popup = await text(B, 'join-options');
ok('IN.19 a link with notify=1 joins, then offers a switch for notifications that is off and says that an admin has to approve them',
  note.url.endsWith('&notify=1') && popped && popup.includes(`You joined ${NOTE}`) && /An admin has to approve them first/.test(popup) && !popup.includes('Share my location') && !(await switchOn('join-notify')) && (await find(B, NOTE))?.Psk === NOTEKEY, `${note.url} | ${popup.replace(/\n/g, ' | ')}`);
await press(B, 'join-done');
ok('IN.19b Done closes it and leaves notifications off', await B.ev(`!document.querySelector('[data-testid=join-options]')`) && (await find(B, NOTE))?.Notify === false);

// A link that asks for a position: joining shares none, and the app offers a switch.
const pos = await share(A, POS);
ok('IN.11 the share dialog says what the link carries: position sharing and its radius', /^Includes position sharing: ±\d+(\.\d+)? (m|km)$/.test(pos.position), pos.position);
await paste(B, toB(pos.url));
await B.waitFor(`!!document.querySelector('[data-testid=join-location]')`, 15000);
let said = await text(B, 'join-location-note');
await shot(B, 'join-options');
ok('IN.12 the channel is joined, and a popup offers a switch for the location, off, with how finely it is shared', /^Members see your position to ±\d+(\.\d+)? (m|km) on the map\.$/.test(said) && await switchOn('join-location') === false && await threadTitle(B) === POS, said);
await press(B, 'join-done');
c = await find(B, POS);
ok('IN.12b Done: nothing is shared or answered there, only the link\'s precision is kept', c?.BroadcastPosition === false && c.PositionRequests === false && c.PositionPrecision === 16 && await B.ev(`!document.querySelector('[data-testid=join-options]')`), JSON.stringify(c));

// The switch asks the browser each time it is turned on: refused, it is off again and nothing is saved; allowed, the position is shared.
// Sharing it from the channel's settings with location off asks to turn location on.
const state = () => B.ev(`(() => { const d = document.querySelector('[data-testid=location-ask]'), p = document.querySelector('.app-bar .app-loc'); return { text: d?.innerText.replace(/\\n+/g, ' | ') ?? '', colour: (p.className.match(/\\b(ok|wait|off|idle)\\b/) || [])[1], icon: (p.querySelector('i').className.match(/(pos-[a-z-]+|bi-geo-alt(-fill)?)/) || [])[1], green: !!document.querySelector('.loc-bar.info'), bar: document.querySelector('[data-testid=location-bar-open]')?.textContent.replace(/\\s+/g, ' ').trim() ?? '', thread: document.querySelector('.conv-thread .conv-title')?.textContent.trim() ?? '' }; })()`);
const shareOn = async () => {
  await B.waitFor(`!!document.querySelector('[data-testid=position-enabled]')`, 10000);
  await B.ev(`(() => { const s = document.querySelector('[data-testid=position-enabled]'); if (!s.checked) s.click(); return true; })()`); await sleep(500);
  await press(B, 'channel-save'); await sleep(700);
};
const shareIn = async name => { await openCard(B, name); await press(B, 'channel-settings-button'); await shareOn(); };
/** B as before the position was turned on, with the browser answering `setting` when asked for the location. */
const again = async setting => {
  await B.ev(`localStorage.setItem('mesh_channels', JSON.stringify(JSON.parse(localStorage.getItem('mesh_channels')).map(c => ({ ...c, BroadcastPosition: false, PositionRequests: false })))); ['location_sharing', 'location_skipped'].forEach(k => localStorage.removeItem(k)); true`);
  await B.send('Browser.setPermission', { origin: bOrigin, permission: { name: 'geolocation' }, setting });
  await B.send('Emulation.setGeolocationOverride', { latitude: 40.005, longitude: -105.25, accuracy: 10 });
  await B.send('Page.reload'); await B.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(3000);
  await shareIn(POS);
};
await B.ev(`localStorage.setItem('mesh_channels', JSON.stringify(JSON.parse(localStorage.getItem('mesh_channels')).filter(c => c.Name !== '${POS}'))); ['location_sharing', 'location_skipped'].forEach(k => localStorage.removeItem(k)); true`);
await B.send('Page.reload'); await B.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(3000);
const geo = setting => B.send('Browser.setPermission', { origin: bOrigin, permission: { name: 'geolocation' }, setting });
await geo('denied');
await B.send('Emulation.setGeolocationOverride', { latitude: 40.005, longitude: -105.25, accuracy: 10 });
await B.ev(`(() => { window.__geo = 0; const g = navigator.geolocation, w = g.watchPosition.bind(g); g.watchPosition = (...x) => { window.__geo++; return w(...x); }; return true; })()`);
await paste(B, toB(pos.url));
await B.waitFor(`!!document.querySelector('[data-testid=join-location]')`, 15000);
const tries = [];
for (let i = 0; i < 2; i++) { await press(B, 'join-location'); await sleep(700); tries.push([await switchOn('join-location'), await B.ev(`window.__geo`), await text(B, 'join-location-note'), (await find(B, POS)).BroadcastPosition]); }
ok('IN.12c the switch asks the browser each time it is turned on; refused, it is off again with the reason, and nothing is shared', tries.every(([on, asked, why, shares], i) => on === false && asked === i + 1 && /denied/.test(why) && shares === false) && !!(await text(B, 'join-location-help')), JSON.stringify(tries));
await shot(B, 'join-refused');
await geo('granted');
const giveName = async name => { await B.ev(`(() => { const i = document.querySelector('[data-testid=join-name]'); if (!i) return false; Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(i, ${JSON.stringify(name)}); i.dispatchEvent(new Event('change', { bubbles: true })); return true; })()`); await sleep(700); return B.ev(`(({ LongName, ShortName }) => LongName + '/' + ShortName)(JSON.parse(localStorage.getItem('mesh_identity')))`); };
const was = await B.ev(`localStorage.getItem('mesh_identity')`), given09 = await giveName('Ryan Hill');
ok('IN.12f who still has the name the app made up is asked for one in the same popup; it is saved with a short name made from it', /"LongName":"Relay [0-9a-f]{4}"/.test(was) && given09 === 'Ryan Hill/RH' && /short name is RH/.test(await text(B, 'join-name-note')), given09);
await press(B, 'join-location');
const given = await B.waitFor(`/^On: members see your position/.test(document.querySelector('[data-testid=join-location-note]')?.innerText ?? '')`, 15000);
ok('IN.12d allowed at the next try: on, and the channel shares the position', given && await switchOn('join-location') && (await find(B, POS)).BroadcastPosition === true, await text(B, 'join-location-note'));
await shot(B, 'join-on');
await press(B, 'join-location');
ok('IN.12e off again: nothing is shared, and the location is off as before', await switchOn('join-location') === false && (await find(B, POS)).BroadcastPosition === false && !(await B.ev(`document.querySelector('.app-bar .app-loc').classList.contains('ok')`)));
const tap = async id => {
  const [x, y] = await B.ev(`(() => { const e = document.querySelector('[data-testid=${id}]'); e.scrollIntoView({ block: 'center' }); const r = e.getBoundingClientRect(); return [r.x + r.width / 2, r.y + r.height / 2]; })()`);
  for (const type of ['mousePressed', 'mouseReleased']) await B.send('Input.dispatchMouseEvent', { type, x, y, button: 'left', clickCount: 1 });
  await sleep(800);
};
/** Types a name as a person does, and taps Done straight away: leaving the field is what saves it. */
const nameAndDone = async name => { await tap('join-name'); await B.ev(`document.querySelector('[data-testid=join-name]').select(); true`); await B.send('Input.insertText', { text: name }); await tap('join-done'); };
await nameAndDone('Александр Константинович'); // 24 letters, and 47 bytes on the mesh
const tooLong = { popup: !!(await text(B, 'join-options')), note: await text(B, 'join-name-note'), name: await B.ev(`JSON.parse(localStorage.getItem('mesh_identity')).LongName`) };
await shot(B, 'join-name-too-long');
await nameAndDone('Ryan H');
const shorter = { popup: !!(await text(B, 'join-options')), name: await B.ev(`JSON.parse(localStorage.getItem('mesh_identity')).LongName`) };
ok('IN.12g a name that is too long for the mesh: Done leaves the popup open with the reason, and the name is as it was; with a shorter one Done saves it and closes', tooLong.popup && /39/.test(tooLong.note) && tooLong.name === 'Ryan Hill' && !shorter.popup && shorter.name === 'Ryan H', JSON.stringify([tooLong, shorter]));
await B.send('Browser.resetPermissions');
await B.ev(`localStorage.setItem('mesh_identity', ${JSON.stringify(was)}); ['location_sharing', 'location_skipped'].forEach(k => localStorage.removeItem(k)); true`);
await B.send('Page.reload'); await B.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(3000);
await openCard(B, POS); await press(B, 'channel-settings-button');
await shareOn();
let q = await state();
ok('IN.15 the channel\'s settings, the switch and Save with location off: a question over the thread offers Skip and Enable; nothing turned red meanwhile (grey pin, green bar)',
  q.colour === 'idle' && q.icon === 'pos-off' && q.green && q.thread === POS && /"InvPos09" is set to share your approximate position/.test(q.text) && /Skip/.test(q.text) && /Enable/.test(q.text), JSON.stringify(q));
await shot(B, 'location-ask');
await press(B, 'location-ask-skip'); q = await state();
ok('IN.15b Skip: the channel, with the pin and bar as they were', q.text === '' && q.thread === POS && q.colour === 'idle' && q.icon === 'pos-off' && q.green && /You can share your location/.test(q.bar), JSON.stringify(q));

// Enable makes one attempt and shows the channel either way.
await again('denied');
await press(B, 'location-ask-enable'); await B.waitFor(`!document.querySelector('[data-testid=location-ask]')`, 20000); q = await state();
ok('IN.15c Enable, refused: the channel shows, the pin is red and the bar says why; no second question', q.text === '' && q.thread === POS && q.colour === 'off' && /blocks location/.test(q.bar), JSON.stringify(q));
await again('granted');
await press(B, 'location-ask-enable'); await B.waitFor(`document.querySelector('.app-bar .app-loc').classList.contains('ok')`, 20000); await sleep(500); q = await state();
ok('IN.15d Enable, allowed: the channel shows, the pin is green, no bar', q.text === '' && q.thread === POS && q.colour === 'ok' && q.bar === '', JSON.stringify(q));
await shareIn('LongFast'); q = await state();
ok('IN.15e saving a channel that now shares it while location works asks nothing', q.text === '' && (await find(B, 'LongFast'))?.BroadcastPosition === true, JSON.stringify(q));
await B.ev(`document.querySelector('.app-bar .app-loc').click(); true`); await sleep(700); await B.ev(`document.querySelector('[data-testid=location-switch]').click(); true`); await sleep(800);
await shareIn(POS); q = await state();
ok('IN.15f with location switched off, saving a channel that now shares it asks, over its thread', q.thread === POS && /"InvPos09" is set to share/.test(q.text), JSON.stringify(q));
await press(B, 'location-ask-skip');
await B.send('Browser.resetPermissions'); await B.send('Emulation.clearGeolocationOverride');

// The next scripts' tabs are given their channels again.
await B.ev(`['mesh_channels', 'location_sharing', 'location_skipped', 'notify_asked', '__perm', '__sub'].forEach(k => localStorage.removeItem(k)); true`);
await A.ev(`localStorage.removeItem('mesh_channels'); true`);
done();
