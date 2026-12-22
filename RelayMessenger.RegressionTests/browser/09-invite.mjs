// IN: channel invite links. A shares a channel from its thread header; B opens the link, joins and reads A's message on
// it. The link carries the key in the URL fragment and the app takes it out of the address bar at once.
import crypto from 'node:crypto';
import { writeFileSync } from 'node:fs';
import { open, ok, done, closeAll, sleep, openConversation, A_URL, B_URL, RUN } from './lib.mjs';

const NAME = 'Invite09';
const KEY = crypto.randomBytes(32).toString('base64');
const POS = 'InvPos09'; // a channel whose link carries a position setting (the second half of the script)
const POSKEY = crypto.randomBytes(32).toString('base64');
// Nothing saved yet means the default channel list.
const channels = async p => { const c = await p.ev(`JSON.parse(localStorage.getItem('mesh_channels') || '[]')`); return c.length ? c : [{ Name: 'LongFast', Psk: 'AQ==' }]; };
const threadTitle = p => p.ev(`document.querySelector('.conv-thread .conv-header-title .conv-title')?.textContent?.trim() ?? ''`);
const dialog = (p, id) => p.ev(`document.querySelector('[data-testid=${id}]')?.innerText ?? ''`);

await closeAll();
let A = await open(A_URL);
// A has the channel (with its own key) next to whatever it had.
const savedA = await channels(A);
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify([...savedA.filter(c => c.Name !== NAME), { Name: NAME, Psk: KEY }]))}); true`);
await A.close(); A = await open(A_URL);
await A.tab('Conversations');
await A.ev(`[...document.querySelectorAll('.conv-card')].find(c=>c.querySelector('.conv-title')?.textContent.trim()===${JSON.stringify(NAME)})?.click()`);
await sleep(1500);
ok('IN.1 a channel thread has a Share button next to the gear', await A.ev(`!!document.querySelector('.conv-thread .conv-share')`));
await A.ev(`document.querySelector('.conv-thread .conv-share').click()`); await sleep(800);
const link = await A.ev(`document.querySelector('[data-testid=share-link] .share-link-url')?.textContent.trim() ?? ''`);
ok('IN.2 the share dialog shows a link with the channel in the fragment, not the query, and a danger note for the key',
  link.startsWith(new URL(A_URL).origin + '/#channel=') && !link.includes('?') && /contain the channel's key/.test(await dialog(A, 'share-dialog'))
    && await A.ev(`!!document.querySelector('[data-testid=share-danger]')`), link);
ok('IN.3 the link is not editable and tapping it copies it', await A.ev(`!document.querySelector('[data-testid=share-dialog] input, [data-testid=share-dialog] textarea')`)
  && await A.ev(`document.querySelector('[data-testid=share-link]')?.tagName === 'BUTTON'`));
ok('IN.2b a channel with no position setting says its link shares no position', /This link does not share a position/.test(await A.ev(`document.querySelector('[data-testid=share-position]')?.innerText ?? ''`)), await A.ev(`document.querySelector('[data-testid=share-position]')?.innerText ?? ''`));
await A.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(500);

// B (its own origin, so its own identity and channels) opens the link.
const bLink = link.replace(new URL(A_URL).origin, new URL(B_URL).origin);
let B = await open(B_URL);
const savedB = await channels(B);
// B shares no position on its channels: a link without a position setting (IN.10's Meshtastic link) then changes nothing, so a
// channel it already has just opens. (A link that does change it asks: IN.13.)
const quiet = c => ({ ...c, BroadcastPosition: false, PositionRequests: false });
await B.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(savedB.filter(c => c.Name !== NAME).map(quiet)))}); true`);
await B.close();
B = await open(bLink);
await B.waitFor(`!!document.querySelector('[data-testid=invite-join]')`, 15000);
const page = p => p.ev(`(() => { const q = t => document.querySelector('[data-testid=' + t + ']'), top = e => e?.getBoundingClientRect().top ?? null; return { title: document.querySelector('.pref-page-title')?.textContent.trim(), name: q('channel-name')?.value, key: q('channel-key')?.value, join: q('invite-join')?.textContent.trim(), cancel: q('page-cancel')?.textContent.trim(), cancelColour: q('page-cancel') && getComputedStyle(q('page-cancel')).color, arrow: !!document.querySelector('.pref-page-head .pref-back'), warning: q('invite-position-text')?.textContent.trim() ?? '', existing: q('invite-existing')?.innerText ?? '', order: [top(q('page-cancel')), top(q('invite-position')), top(q('channel-name'))], dialog: !!q('invite-dialog'), text: document.querySelector('.pref-body')?.innerText ?? '' }; })()`);
const join = async p => { await p.ev(`document.querySelector('[data-testid=invite-join]').click(); true`); await sleep(2000); };
const offer = await page(B);
ok('IN.4 opening the link opens the channel page with the link\'s name and key filled in, Cancel (orange) instead of the arrow, and Join; no popup',
  offer.title === 'Join channel' && offer.name === NAME && offer.key === KEY && /AES-256 key/.test(offer.text) && offer.join === 'Join' && offer.cancel === 'Cancel' && offer.cancelColour === 'rgb(255, 169, 64)' && !offer.arrow && !offer.dialog && offer.warning === '', JSON.stringify({ ...offer, key: '', text: '' }));
// Cancel joins nothing and goes back; opening the link again offers it again.
await B.ev(`document.querySelector('[data-testid=page-cancel]').click(); true`); await sleep(800);
ok('IN.4b Cancel leaves without asking and without joining', await B.ev(`!document.querySelector('[data-testid=invite-join], [data-testid=discard-changes]') && document.querySelectorAll('.conv-card').length > 0`) && !(await channels(B)).some(c => c.Name === NAME));
await B.close(); B = await open(bLink); await B.waitFor(`!!document.querySelector('[data-testid=invite-join]')`, 15000);
const address = await B.ev(`location.href`);
ok('IN.5 the invite is taken out of the address bar', !address.includes('channel=') && !address.includes('#'), address);
await join(B);
const joined = await channels(B);
ok('IN.6 Join adds the channel after the others (the primary is unchanged) and opens its thread',
  joined.at(-1)?.Name === NAME && joined.at(-1)?.Psk === KEY && joined[0]?.Name === (savedB[0]?.Name ?? 'LongFast') && await threadTitle(B) === NAME,
  JSON.stringify(joined.map(c => c.Name)) + ' / ' + await threadTitle(B));

await B.ev(`history.back(); true`); await sleep(800);
ok('IN.6b Back from the thread shows the conversation list: not the answered invite, and not out of the app', await B.ev(`!document.querySelector('[data-testid=invite-join]') && !document.querySelector('.conv-thread .conv-composer') && document.querySelectorAll('.conv-card').length > 0`));
await openConversation(B, NAME);

// The key works: A's message on the channel reaches B.
const text = `invite check ${Date.now()}`;
await A.ev(`(()=>{const a=document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,'value').set.call(a, ${JSON.stringify(text)}); a.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);
await sleep(300);
await A.ev(`document.querySelector('.conv-send')?.click()`);
ok('IN.7 B reads A\'s message on the joined channel', await B.waitFor(`document.querySelector('.conv-messages')?.textContent.includes(${JSON.stringify(text)})`, 20000));

// Opening the same link again: already joined, so no question, the thread just opens.
await B.close();
B = await open(bLink);
await sleep(1500);
ok('IN.8 the same link again opens the thread without asking', !(await B.ev(`!!document.querySelector('[data-testid=invite-join], [data-testid=invite-dialog]')`)) && await threadTitle(B) === NAME, await threadTitle(B));

// A damaged link says so.
await B.close();
B = await open(new URL(B_URL).origin + '/#channel=%25%25');
ok('IN.9 a damaged link shows "Can\'t read this invite"', await B.waitFor(`!!document.querySelector('[data-testid=invite-error]')`, 15000));
await B.clickExact('[data-testid=invite-error] button', 'Close'); await sleep(500);

// "Join link" (top of the list) reads a Meshtastic link (the default LongFast one: already joined, so it just opens).
await B.tab('Conversations');
await B.ev(`document.querySelector('[data-testid=conv-join-link]')?.click()`); await sleep(500);
await B.ev(`(()=>{const a=document.querySelector('[data-testid=import-dialog] textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,'value').set.call(a, 'https://meshtastic.org/e/#CgMSAQESBggBQANIAQ'); a.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);
await sleep(300);
await B.clickExact('[data-testid=import-dialog] button', 'Continue'); await sleep(1500);
ok('IN.10 a pasted Meshtastic link is read (LongFast, already joined: its thread opens)', await threadTitle(B) === 'LongFast', await threadTitle(B));

// A link that carries a position setting: A has a channel that answers position requests (16 bits).
const shareLink = async (p, name) => {
  await p.tab('Conversations');
  await p.ev(`document.querySelector('.conv-thread .conv-back')?.click()`); await sleep(400);
  await p.ev(`[...document.querySelectorAll('.conv-card')].find(c=>c.querySelector('.conv-title')?.textContent.trim()===${JSON.stringify(name)})?.click()`);
  await sleep(1500);
  await p.ev(`document.querySelector('.conv-thread .conv-share').click()`); await sleep(800);
  const text = await p.ev(`document.querySelector('[data-testid=share-position]')?.innerText ?? ''`);
  const url = await p.ev(`document.querySelector('[data-testid=share-link] .share-link-url')?.textContent.trim() ?? ''`);
  await p.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(500);
  return { text, url };
};
const setA = async cfg => {
  await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify([...savedA.filter(c => c.Name !== NAME), cfg]))}); true`);
  await A.close(); A = await open(A_URL);
};
await setA({ Name: POS, Psk: POSKEY, PositionPrecision: 16, BroadcastPosition: false, PositionRequests: true });
let shared = await shareLink(A, POS);
ok('IN.11 the share dialog says what the link carries: position sharing and its radius', /^Includes position sharing: ±\d+(\.\d+)? (m|km)$/.test(shared.text), shared.text);
let posLink = shared.url.replace(new URL(A_URL).origin, new URL(B_URL).origin);
await B.close();
B = await open(posLink);
await B.waitFor(`!!document.querySelector('[data-testid=invite-join]')`, 15000);
let pg = await page(B);
writeFileSync(`${RUN}/invite-page.png`, Buffer.from((await B.send('Page.captureScreenshot', { format: 'png' })).data, 'base64'));
ok('IN.12 the page warns that the channel will share your position, right below the Cancel and Join row and above the fields', pg.join === 'Join' && /^This channel will share your position \(±\d+(\.\d+)? (m|km)\)$/.test(pg.warning) && pg.order[0] < pg.order[1] && pg.order[1] < pg.order[2], JSON.stringify([pg.warning, pg.order]));
await B.ev(`document.querySelector('[data-testid=position-precise]').click(); true`); await sleep(400);
ok('IN.12a the warning follows what is set on the page: precise', (await page(B)).warning === 'This channel will share your position (precise)', (await page(B)).warning);
await B.ev(`document.querySelector('[data-testid=position-requests]').click(); true`); await sleep(400);
ok('IN.12c and is gone with sharing switched off', (await page(B)).warning === '', (await page(B)).warning);
await B.ev(`document.querySelector('.app-tab').click(); true`); await sleep(500);
ok('IN.12d leaving the page after changing something asks first', await B.ev(`/You have not joined this channel yet/.test(document.querySelector('[data-testid=discard-changes]')?.innerText ?? '')`));
await B.ev(`document.querySelector('[data-testid=discard-confirm]').click(); true`); await sleep(500);
await B.close(); B = await open(posLink); await B.waitFor(`!!document.querySelector('[data-testid=invite-join]')`, 15000);
await join(B);
// The channel shares the position, but B's location is off: it is joined, and asked about over its thread.
const ask = () => B.ev(`(() => { const d = document.querySelector('[data-testid=location-ask]'), p = document.querySelector('.app-bar .app-loc'); return { text: d?.innerText.replace(/\\n+/g, ' | ') ?? '', colour: (p.className.match(/\\b(ok|wait|off|idle)\\b/) || [])[1], icon: (p.querySelector('i').className.match(/(pos-[a-z-]+|bi-geo-alt(-fill)?)/) || [])[1], green: !!document.querySelector('.loc-bar.info'), bar: document.querySelector('[data-testid=location-bar-open]')?.textContent.replace(/\\s+/g, ' ').trim() ?? '', thread: document.querySelector('.conv-thread .conv-title')?.textContent.trim() ?? '', settings: !!document.querySelector('[data-testid=location-switch]') }; })()`);
const press = async id => { await B.ev(`document.querySelector('[data-testid=${id}]').click(); true`); await sleep(800); };
let q = await ask();
ok('IN.15 joining a channel that shares a position with location off: it is joined, and a question over its thread offers Skip and Enable; nothing turned red meanwhile (grey pin, green bar)', q.colour === 'idle' && q.icon === 'pos-off' && q.green && q.thread === POS && /"InvPos09" is set to answer requests for your approximate position/.test(q.text) && /Skip/.test(q.text) && /Enable/.test(q.text), JSON.stringify(q));
writeFileSync(`${RUN}/location-ask.png`, Buffer.from((await B.send('Page.captureScreenshot', { format: 'png' })).data, 'base64'));
await press('location-ask-skip'); q = await ask();
ok('IN.15b Skip: the channel, with the pin and bar as they were', q.text === '' && q.thread === POS && q.colour === 'idle' && q.icon === 'pos-off' && q.green && /You can share your location/.test(q.bar), JSON.stringify(q));
let joinedPos = (await channels(B)).find(c => c.Name === POS);
ok('IN.12b joining without changes turns position requests on at the link\'s precision and never broadcasting', joinedPos?.PositionRequests === true && joinedPos?.BroadcastPosition !== true && joinedPos?.PositionPrecision === 16, JSON.stringify(joinedPos));

// Enable makes one attempt and shows the channel either way. The channel is taken off and joined again for each.
const again = async setting => {
  await B.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(savedB.filter(c => c.Name !== POS).map(quiet)))}); localStorage.removeItem('location_sharing'); localStorage.removeItem('location_skipped'); true`);
  await B.close(); B = await open(B_URL);
  await B.send('Browser.setPermission', { origin: new URL(B_URL).origin, permission: { name: 'geolocation' }, setting });
  await B.send('Emulation.setGeolocationOverride', { latitude: 40.005, longitude: -105.25, accuracy: 10 });
  await B.send('Page.navigate', { url: 'about:blank' }); await sleep(500); await B.send('Page.navigate', { url: posLink });
  await B.waitFor(`!!document.querySelector('[data-testid=invite-join]')`, 60000); await sleep(1500);
  await join(B);
};
await again('denied');
await press('location-ask-enable'); await B.waitFor(`!document.querySelector('[data-testid=location-ask]')`, 20000); q = await ask();
ok('IN.15c Enable, refused: the channel shows, the pin is red and the bar says why; no second question', q.text === '' && q.thread === POS && q.colour === 'off' && /blocks location/.test(q.bar), JSON.stringify(q));
await again('granted');
await press('location-ask-enable'); await B.waitFor(`document.querySelector('.app-bar .app-loc').classList.contains('ok')`, 20000); await sleep(500); q = await ask();
ok('IN.15d Enable, allowed: the channel shows, the pin is green, no bar', q.text === '' && q.thread === POS && q.colour === 'ok' && q.bar === '', JSON.stringify(q));
// Adding one by hand asks too; with location working nothing is asked.
const addChannel = async name => { await B.tab('Conversations'); await B.ev(`document.querySelector('.conv-thread .conv-back')?.click(); true`); await sleep(400); await B.ev(`document.querySelector('[data-testid=conv-add-channel]').click(); true`); await sleep(700);
  await B.ev(`(() => { const i = document.querySelector('[data-testid=channel-name]'); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(i, ${JSON.stringify(name)}); i.dispatchEvent(new Event('input', { bubbles: true })); document.querySelector('[data-testid=position-requests]').click(); return true; })()`); await sleep(400);
  await B.ev(`document.querySelector('[data-testid=channel-save]').click(); true`); await sleep(1500); };
await addChannel('Add09a'); q = await ask();
ok('IN.15e adding a channel that shares a position while location works asks nothing', q.text === '' && (await channels(B)).some(c => c.Name === 'Add09a'), JSON.stringify(q));
await B.ev(`document.querySelector('.app-bar .app-loc').click(); true`); await sleep(700); await B.ev(`document.querySelector('[data-testid=location-switch]').click(); true`); await sleep(800);
await addChannel('Add09b'); q = await ask();
ok('IN.15f with location switched off, adding one asks, over its thread', q.thread === 'Add09b' && /"Add09b" is set to answer requests/.test(q.text), JSON.stringify(q));
await press('location-ask-skip');
await B.send('Browser.resetPermissions'); await B.send('Emulation.clearGeolocationOverride');

// The same key but a different position setting is an update: it asks, with the warning (it used to open the thread silently).
await setA({ Name: POS, Psk: POSKEY, PositionPrecision: 16, BroadcastPosition: false, PositionRequests: false });
shared = await shareLink(A, POS);
ok('IN.13a with both switches off the link says it shares no position', /This link does not share a position/.test(shared.text), shared.text);
posLink = shared.url.replace(new URL(A_URL).origin, new URL(B_URL).origin);
await B.close();
B = await open(posLink);
await B.waitFor(`!!document.querySelector('[data-testid=invite-join]')`, 15000);
pg = await page(B);
ok('IN.13 a link for a channel B already has (same key) but another position setting opens the page as an update, with the sharing warning',
  pg.join === 'Update' && pg.title === POS && /already have "InvPos09" with this key/.test(pg.existing) && pg.warning === 'Position sharing will turn off on this channel', JSON.stringify([pg.title, pg.join, pg.existing, pg.warning]));
await B.ev(`(() => { const i = document.querySelector('[data-testid=channel-name]'); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(i, 'Both09'); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`); await sleep(400);
pg = await page(B);
ok('IN.13c another name makes it a channel of its own', pg.join === 'Join' && pg.existing === '', JSON.stringify([pg.join, pg.existing]));
await B.ev(`(() => { const i = document.querySelector('[data-testid=channel-name]'); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(i, ${JSON.stringify(POS)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`); await sleep(400);
await join(B);
joinedPos = (await channels(B)).find(c => c.Name === POS);
ok('IN.13b Update applies the link: position requests are off now', joinedPos?.PositionRequests === false && joinedPos?.BroadcastPosition !== true, JSON.stringify(joinedPos));

// A link with several channels (a Meshtastic ChannelSet) cannot fill one page: it still asks in a dialog.
const bytes = (tag, b) => Buffer.concat([Buffer.from([tag, b.length]), b]);
const set = Buffer.concat(['Two09a', 'Two09b'].map(n => bytes(0x0a, Buffer.concat([bytes(0x12, crypto.randomBytes(16)), bytes(0x1a, Buffer.from(n))]))));
await B.close(); B = await open(`${new URL(B_URL).origin}/#channel=${set.toString('base64url')}`);
await B.waitFor(`!!document.querySelector('[data-testid=invite-dialog]')`, 15000);
ok('IN.14 a link with two channels asks in a dialog that lists both', /Join 2 channels\?/.test(await dialog(B, 'invite-dialog')) && /Two09a/.test(await dialog(B, 'invite-dialog')) && /Two09b/.test(await dialog(B, 'invite-dialog')), (await dialog(B, 'invite-dialog')).replace(/\n/g, ' | '));
await B.clickExact('[data-testid=invite-dialog] button', 'Cancel'); await sleep(400);

// A link tapped while the app is already open changes only the fragment: no page loads, and the app still offers it.
await B.ev(`window.__same = true`);
const openLink = `${new URL(B_URL).origin}/#channel=${bytes(0x0a, Buffer.concat([bytes(0x12, crypto.randomBytes(16)), bytes(0x1a, Buffer.from('Open09'))])).toString('base64url')}&push=abcdefghijklmnop`;
await B.send('Page.navigate', { url: openLink });
await B.waitFor(`!!document.querySelector('[data-testid=invite-join]')`, 15000);
pg = await page(B);
ok('IN.16 a link that reaches the open app is offered without a reload, and it and its key leave the address',
  pg.title === 'Join channel' && await B.ev(`!!window.__same && !location.href.includes('#') && !location.href.includes('push')`), JSON.stringify([pg.title, await B.ev(`location.href`)]));
await B.ev(`document.querySelector('.pref-cancel')?.click()`); await sleep(800);
ok('IN.16b Cancel returns to the app', await B.ev(`!document.querySelector('[data-testid=invite-join]') && !!document.querySelector('.app-tab') && !!window.__same`));

// Leave both browsers as they were.
await B.ev(`['location_sharing', 'location_skipped'].forEach(k => localStorage.removeItem(k)); true`);
await B.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(savedB.filter(c => ![NAME, POS, 'Add09a', 'Add09b'].includes(c.Name))))}); true`);
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(savedA.filter(c => c.Name !== NAME && c.Name !== POS)))}); true`);
done();
