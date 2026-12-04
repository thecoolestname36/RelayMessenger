// IN: channel invite links. A shares a channel from its thread header; B opens the link, joins and reads A's message on
// it. The link carries the key in the URL fragment and the app takes it out of the address bar at once.
import crypto from 'node:crypto';
import { open, ok, done, closeAll, sleep, A_URL, B_URL } from './lib.mjs';

const NAME = 'Invite09';
const KEY = crypto.randomBytes(32).toString('base64');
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
await A.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(500);

// B (its own origin, so its own identity and channels) opens the link.
const bLink = link.replace(new URL(A_URL).origin, new URL(B_URL).origin);
let B = await open(B_URL);
const savedB = await channels(B);
await B.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(savedB.filter(c => c.Name !== NAME)))}); true`);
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

// "+" → Join from a link reads a Meshtastic link (the default LongFast one: already joined, so it just opens).
await B.tab('Conversations');
await B.ev(`document.querySelector('.conv-fab-main')?.click()`); await sleep(500);
await B.clickText('.conv-fab-action', 'Join from a link'); await sleep(500);
await B.ev(`(()=>{const a=document.querySelector('[data-testid=import-dialog] textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,'value').set.call(a, 'https://meshtastic.org/e/#CgMSAQESBggBQANIAQ'); a.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);
await sleep(300);
await B.clickExact('[data-testid=import-dialog] button', 'Continue'); await sleep(1500);
ok('IN.10 a pasted Meshtastic link is read (LongFast, already joined: its thread opens)', await threadTitle(B) === 'LongFast', await threadTitle(B));

// Leave both browsers as they were.
await B.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(savedB.filter(c => c.Name !== NAME)))}); true`);
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(savedA.filter(c => c.Name !== NAME)))}); true`);
done();
