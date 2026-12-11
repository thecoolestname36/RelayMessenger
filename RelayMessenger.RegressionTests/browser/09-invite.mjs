// IN: channel invite links. A shares a channel from its thread header; B opens the link, joins and reads A's message on
// it. The link carries the key in the URL fragment and the app takes it out of the address bar at once.
import crypto from 'node:crypto';
import { open, ok, done, closeAll, sleep, A_URL, B_URL } from './lib.mjs';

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
await B.waitFor(`!!document.querySelector('[data-testid=invite-dialog]')`, 15000);
const offer = await dialog(B, 'invite-dialog');
ok('IN.4 opening the link asks to join the channel and names its key', offer.includes(`Join "${NAME}"?`) && /AES-256 key/.test(offer), offer);
const address = await B.ev(`location.href`);
ok('IN.5 the invite is taken out of the address bar', !address.includes('channel=') && !address.includes('#'), address);
await B.clickExact('[data-testid=invite-dialog] button', 'Join'); await sleep(2000);
const joined = await channels(B);
ok('IN.6 Join adds the channel after the others (the primary is unchanged) and opens its thread',
  joined.at(-1)?.Name === NAME && joined.at(-1)?.Psk === KEY && joined[0]?.Name === (savedB[0]?.Name ?? 'LongFast') && await threadTitle(B) === NAME,
  JSON.stringify(joined.map(c => c.Name)) + ' / ' + await threadTitle(B));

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
ok('IN.8 the same link again opens the thread without asking', !(await B.ev(`!!document.querySelector('[data-testid=invite-dialog]')`)) && await threadTitle(B) === NAME, await threadTitle(B));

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
await B.waitFor(`!!document.querySelector('[data-testid=invite-dialog]')`, 15000);
const warn = await B.ev(`document.querySelector('[data-testid=invite-position]')?.innerText ?? ''`);
ok('IN.12 the join dialog warns, before joining, that the channel will share your position', /Join "InvPos09"\?/.test(await dialog(B, 'invite-dialog')) && /^This channel will share your position \(±\d+(\.\d+)? (m|km)\)$/.test(warn), warn);
await B.clickExact('[data-testid=invite-dialog] button', 'Join'); await sleep(2000);
let joinedPos = (await channels(B)).find(c => c.Name === POS);
ok('IN.12b joining turns position requests on at the link\'s precision and never broadcasting', joinedPos?.PositionRequests === true && joinedPos?.BroadcastPosition !== true && joinedPos?.PositionPrecision === 16, JSON.stringify(joinedPos));

// The same key but a different position setting is an update: it asks, with the warning (it used to open the thread silently).
await setA({ Name: POS, Psk: POSKEY, PositionPrecision: 16, BroadcastPosition: false, PositionRequests: false });
shared = await shareLink(A, POS);
ok('IN.13a with both switches off the link says it shares no position', /This link does not share a position/.test(shared.text), shared.text);
posLink = shared.url.replace(new URL(A_URL).origin, new URL(B_URL).origin);
await B.close();
B = await open(posLink);
const asks = await B.waitFor(`!!document.querySelector('[data-testid=invite-dialog]')`, 15000);
const upd = await dialog(B, 'invite-dialog');
ok('IN.13 a link for a channel B already has (same key) but another position setting asks: "Update", with the sharing warning',
  asks && /Update "InvPos09"\?/.test(upd) && /Position sharing will turn off on this channel/.test(upd) && await B.ev(`[...document.querySelectorAll('[data-testid=invite-dialog] button')].some(b=>b.textContent.trim()==='Update')`), upd.replace(/\n/g, ' | '));
await B.clickExact('[data-testid=invite-dialog] button', 'Update'); await sleep(2000);
joinedPos = (await channels(B)).find(c => c.Name === POS);
ok('IN.13b Update applies the link: position requests are off now', joinedPos?.PositionRequests === false && joinedPos?.BroadcastPosition !== true, JSON.stringify(joinedPos));

// Leave both browsers as they were.
await B.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(savedB.filter(c => c.Name !== NAME && c.Name !== POS)))}); true`);
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(savedA.filter(c => c.Name !== NAME && c.Name !== POS)))}); true`);
done();
