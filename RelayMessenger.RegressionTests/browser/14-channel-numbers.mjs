// CN: channel numbers, Meshtastic's eight places. A new channel has none and sends Direct; choosing Broadcast asks for one and offers
// the first free; two channels may share one. Settings → Channels lists them by number, then by name, the lowest is primary, those
// without a number stand apart, and every channel keeps its key and position choice. On a relay alone: nobody approves anything.
import crypto from 'node:crypto';
import { open, ok, done, closeAll, sleep, openCard, setSending, broadcastChannel, directChannel, A_URL } from './lib.mjs';

const KEY = crypto.randomBytes(16).toString('base64');
const chans = [
  broadcastChannel('Zulu14', 'AQ==', 0),
  broadcastChannel('Hike14', KEY, 1, { PositionPrecision: 17, BroadcastPosition: true, PositionRequests: true }),
  directChannel('Ridge14', KEY, { PositionPrecision: 12, PositionRequests: true }),
  directChannel('Camp14', KEY),
];
const saved = p => p.ev(`JSON.parse(localStorage.getItem('mesh_channels') || '[]')`);
const channel = async name => (await saved(A)).find(c => c.Name === name);
const press = async (id, ms = 800) => { await A.ev(`document.querySelector('[data-testid=${id}]')?.click(); true`); await sleep(ms); };
const openList = async () => {
  await A.tab('Settings');
  await A.ev(`[...document.querySelectorAll('.pref-acc-head.pref-link')].find(b=>b.textContent.includes('Channels'))?.click()`); await sleep(700);
};
/** The list's sections in order, each with its cards' names and numbers. */
const list = () => A.ev(`[...document.querySelectorAll('.chan-cards')].map(s => [...s.querySelectorAll('.chan-card')].map(c => (c.querySelector('.chan-slot')?.textContent.trim() ?? '-') + ' ' + c.querySelector('.chan-name').textContent.trim()).join(', ')).join(' / ')`);
const primary = () => A.ev(`[...document.querySelectorAll('.chan-card')].filter(c => /Primary/.test(c.querySelector('.chan-card-sub').textContent)).map(c => c.querySelector('.chan-name').textContent.trim()).join()`);
/** A channel's card in the Conversations list: its tile and the way the user sends there. */
const card = async name => {
  await A.tab('Conversations');
  return A.ev(`(() => { const c = [...document.querySelectorAll('.conv-card[data-kind=channel]')].find(c => c.querySelector('.conv-title')?.textContent.trim() === ${JSON.stringify(name)});
    return { number: c?.querySelector('[data-testid=conv-tile-number] b')?.textContent.trim() ?? null, group: !!c?.querySelector('.conv-tile .bi-people'), mode: c?.querySelector('[data-testid=conv-card-mode]')?.textContent.trim() ?? null }; })()`);
};
/** Opens the channel's settings from its thread. */
const settings = async name => { await openCard(A, name); await press('channel-settings-button'); };
/** The open Broadcast dialog: the offered number and what it says about the first free one (null: no dialog). */
const dialog = () => A.ev(`(() => { const d = document.querySelector('[data-testid=channel-send-ask]'); return d && { offered: d.querySelector('[data-testid^=channel-number-][aria-pressed=true]')?.textContent.trim() ?? null, choices: d.querySelectorAll('[data-testid^=channel-number-]').length, text: d.innerText }; })()`);
const numberShown = () => A.ev(`document.querySelector('[data-testid=channel-number-value]')?.textContent.trim() ?? null`);

await closeAll();
let A = await open(A_URL);
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(chans))}); localStorage.setItem('location_sharing', JSON.stringify({Enabled:false,EverEnabled:true,OptedOut:true})); true`);
await A.close(); A = await open(A_URL);

// A new channel, from the list's "Add": a name and a key, no number.
await openList();
ok('CN.1 the list has no "Add channel" row: Add is in the title bar', !(await A.ev(`[...document.querySelectorAll('.pref-body .pref-item .pref-title')].some(t => t.textContent.trim() === 'Add channel')`)));
await press('channel-add');
ok('CN.2 Add opens the page of a new channel, with Add (not Save) in its title bar, a name and a key filled in, and no number to choose',
  /New channel/.test(await A.ev(`document.querySelector('.pref-page-title')?.textContent ?? ''`))
  && /Add/.test(await A.ev(`document.querySelector('[data-testid=channel-save]')?.textContent ?? ''`)) && !await A.ev(`!!document.querySelector('[data-testid=channel-remove], [data-testid=channel-send-broadcast], [data-testid^=channel-number-]')`)
  && (await A.ev(`document.querySelector('[data-testid=channel-key]')?.value ?? ''`)).length === 44);
await A.ev(`(() => { const i = document.querySelector('[data-testid=channel-name]'); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(i, 'Dunes14'); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`); await sleep(300);
await press('channel-save', 1500);
ok('CN.3 Add opens its thread with the share dialog open', await A.ev(`!!document.querySelector('[data-testid=share-dialog]') && document.querySelector('.conv-thread .conv-title')?.textContent.trim() === 'Dunes14'`));
await A.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(500);
let dunes = await channel('Dunes14'), tile = await card('Dunes14');
ok('CN.4 it has no number and is Direct: its card shows the group icon instead', dunes?.Number === null && dunes.Mode === 1 && tile.number === null && tile.group && tile.mode === 'Direct', JSON.stringify([dunes, tile]));

await openList();
ok('CN.5 the list: those with a number first, by number, then "Direct only" by name; the lowest number is primary, whatever its name',
  await list() === '0 Zulu14, 1 Hike14 / - Camp14, - Dunes14, - Ridge14' && await primary() === 'Zulu14'
  && await A.ev(`/Without a number: Direct only/.test(document.querySelector('[data-testid=channels-direct-only]')?.textContent ?? '')`), `${await list()} | primary ${await primary()}`);
const look = await A.ev(`[...document.querySelector('.chan-cards').querySelectorAll('.chan-card')].map((r, i, all) => { const c = getComputedStyle(r); return { b: c.borderTopWidth, rad: parseFloat(c.borderTopLeftRadius), gap: i ? Math.round(r.getBoundingClientRect().top - all[i-1].getBoundingClientRect().bottom) : 0 }; })`);
ok('CN.6 the channels are outlined, rounded cards with a gap between them (the Conversations look)', look.length === 2 && look.every(l => l.b === '1px' && l.rad >= 10) && look.slice(1).every(l => l.gap >= 6), JSON.stringify(look));
const chev = await A.ev(`[...document.querySelectorAll('.chan-card')].map(c=>{const i=c.querySelector('.pref-chevron'); if(!i) return null; const b=c.getBoundingClientRect(), r=i.getBoundingClientRect(); return {right: Math.round(b.right-r.right), off: Math.round((r.top+r.bottom)/2-(b.top+b.bottom)/2)}})`);
ok('CN.6b each card has its chevron where the Settings rows have theirs: on the right, centred vertically', chev.length === 5 && chev.every(c => c && c.right >= 14 && c.right <= 20 && Math.abs(c.off) <= 2), JSON.stringify(chev));

// Choosing Broadcast asks for a number.
await settings('Ridge14');
ok('CN.7 a channel without a number says "None"', await numberShown() === 'None');
await press('channel-send-broadcast');
let d = await dialog();
ok('CN.8 choosing Broadcast asks which of the eight numbers, offers the first free one (2) and says so', d?.choices === 8 && d.offered === '2' && /2 is the first free one on this device/.test(d.text), JSON.stringify(d));
await press('channel-send-cancel');
ok('CN.9 Cancel changes nothing: no number, still Direct', (await channel('Ridge14')).Number === null && (await channel('Ridge14')).Mode === 1 && !await dialog());
await press('channel-send-broadcast');
await press('channel-send-confirm', 1500);
let ridge = await channel('Ridge14');
ok('CN.10 confirmed, the channel has that number at once and sends on Broadcast', ridge.Number === 2 && ridge.Mode === 0 && await numberShown() === '2', JSON.stringify(ridge));
tile = await card('Ridge14');
ok('CN.11 its card shows the number and the mode', tile.number === '2' && tile.mode === 'Broadcast', JSON.stringify(tile));

// Two channels may have the same one.
await setSending(A, 'Camp14', 'broadcast', { number: 1 });
const camp = await channel('Camp14'), hike = await channel('Hike14');
ok('CN.12 a number another channel has can be chosen: both keep it', camp.Number === 1 && camp.Mode === 0 && hike.Number === 1, JSON.stringify([camp, hike]));
await openList();
ok('CN.13 by number, then by name where two share it', await list() === '0 Zulu14, 1 Camp14, 1 Hike14, 2 Ridge14 / - Dunes14' && await primary() === 'Zulu14', await list());

// Back to Direct keeps the number: it is the channel's.
await setSending(A, 'Ridge14', 'direct');
ridge = await channel('Ridge14');
tile = await card('Ridge14');
ok('CN.14 choosing Direct again is at once and keeps the number', ridge.Number === 2 && ridge.Mode === 1 && tile.number === '2' && tile.mode === 'Direct', JSON.stringify(ridge));
await setSending(A, 'Ridge14', 'broadcast');
ok('CN.14b and Broadcast again asks for no number', (await channel('Ridge14')).Number === 2 && (await channel('Ridge14')).Mode === 0);

const all = await saved(A);
ok('CN.15 every channel keeps its key, precision and both position switches', (() => { const h = all.find(c => c.Name === 'Hike14'), r = all.find(c => c.Name === 'Ridge14');
  return h.Psk === KEY && h.PositionPrecision === 17 && h.BroadcastPosition && h.PositionRequests && r.Psk === KEY && r.PositionPrecision === 12 && !r.BroadcastPosition && r.PositionRequests; })(), JSON.stringify(all));
await openList();
const pinOf = name => A.ev(`(()=>{const c=[...document.querySelectorAll('.chan-card')].find(c=>c.querySelector('.chan-name')?.textContent.trim()===${JSON.stringify(name)}); return { filled: !!c?.querySelector('[data-testid=channel-position-pin]'), outline: !!c?.querySelector('[data-testid=channel-requests-pin]') }})()`);
ok('CN.16 the pins: filled on Hike14, outline on Ridge14 (on Broadcast, so it answers requests), none on Camp14',
  JSON.stringify(await pinOf('Hike14')) === '{"filled":true,"outline":false}' && JSON.stringify(await pinOf('Ridge14')) === '{"filled":false,"outline":true}' && JSON.stringify(await pinOf('Camp14')) === '{"filled":false,"outline":false}',
  JSON.stringify([await pinOf('Hike14'), await pinOf('Ridge14'), await pinOf('Camp14')]));

const before = await list();
await A.close(); A = await open(A_URL);
await openList();
ok('CN.17 numbers and ways of sending are kept after a reload', await list() === before && (await channel('Camp14')).Number === 1 && (await channel('Ridge14')).Mode === 0, await list());
// The next scripts' tabs are given their channels again.
await A.ev(`['mesh_channels', 'location_sharing'].forEach(k => localStorage.removeItem(k)); true`);
done();
