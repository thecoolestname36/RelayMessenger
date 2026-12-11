// CO: reordering channels (Settings → Channels), as in the Meshtastic app: drag a channel by its grip, or use the keyboard on
// the grip; the new order is a draft until Save (title bar), and leaving with an unsaved order asks first. The first channel
// is the primary one; every channel keeps its key and position choice. Channels are cards, as in the Conversations list.
import crypto from 'node:crypto';
import { open, ok, done, closeAll, sleep, A_URL } from './lib.mjs';

const KEY = crypto.randomBytes(16).toString('base64');
const chans = JSON.stringify([
  { Name: 'LongFast', Psk: 'AQ==', PositionPrecision: 13, BroadcastPosition: false, PositionRequests: false },
  { Name: 'Hike13', Psk: KEY, PositionPrecision: 17, BroadcastPosition: true, PositionRequests: true },
  { Name: 'Ridge', Psk: KEY, PositionPrecision: 12, BroadcastPosition: false, PositionRequests: true },
]);
const saved = p => p.ev(`JSON.parse(localStorage.getItem('mesh_channels') || '[]').map(c => c.Name)`);
const shown = p => p.ev(`[...document.querySelectorAll('.chan-row .chan-name')].map(t => t.textContent.trim())`);
const saveOn = () => A.ev(`!!document.querySelector('[data-testid=channel-order-save]') && !document.querySelector('[data-testid=channel-order-save]').disabled`);
const order = ['Ridge', 'LongFast', 'Hike13'];
const openList = async () => {
  await A.tab('Settings');
  await A.ev(`[...document.querySelectorAll('.pref-acc-head.pref-link')].find(b=>b.textContent.includes('Channels'))?.click()`); await sleep(700);
};

await closeAll();
let A = await open(A_URL);
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(chans)}); localStorage.setItem('location_sharing', JSON.stringify({Enabled:false,EverEnabled:true,OptedOut:true})); true`);
await A.close(); A = await open(A_URL);
await openList();

const rect = (i, sel) => A.ev(`(()=>{const r=document.querySelectorAll('.chan-row')[${i}].querySelector(${JSON.stringify(sel)}).getBoundingClientRect(); return {x:r.x+r.width/2,y:r.y+r.height/2}})()`);
const mouse = (type, p) => A.send('Input.dispatchMouseEvent', { type, x: p.x, y: p.y, button: 'left', buttons: type === 'mouseReleased' ? 0 : 1, clickCount: 1 });

ok('CO.1 each channel card has a grip on the left', await A.ev(`document.querySelectorAll('.chan-row .chan-grip').length`) === 3
  && await A.ev(`(()=>{const r=document.querySelector('.chan-row'), g=r.querySelector('.chan-grip'); return g.getBoundingClientRect().left - r.getBoundingClientRect().left < 8})()`));
const look = await A.ev(`[...document.querySelectorAll('.chan-row')].map((r, i, all) => { const c = getComputedStyle(r); return { b: c.borderTopWidth, rad: parseFloat(c.borderTopLeftRadius), gap: i ? Math.round(r.getBoundingClientRect().top - all[i-1].getBoundingClientRect().bottom) : 0, slot: !!r.querySelector('.chan-slot'), lock: !!r.querySelector('.chan-key') }; })`);
ok('CO.2 the channels are outlined, rounded cards with a gap between them, each with its slot box and lock (the Conversations look)',
  look.length === 3 && look.every(l => l.b === '1px' && l.rad >= 10 && l.slot && l.lock) && look.slice(1).every(l => l.gap >= 6), JSON.stringify(look));
const chev = await A.ev(`[...document.querySelectorAll('.chan-card')].map(c=>{const i=c.querySelector('.pref-chevron'); if(!i) return null; const b=c.getBoundingClientRect(), r=i.getBoundingClientRect(); return {right: Math.round(b.right-r.right), off: Math.round((r.top+r.bottom)/2-(b.top+b.bottom)/2)}})`);
ok('CO.2c each card has its chevron where the Settings rows have theirs: on the right, centred vertically', chev.every(c => c && c.right >= 14 && c.right <= 20 && Math.abs(c.off) <= 2), JSON.stringify(chev));
ok('CO.2b the title bar has Add and Save on the right, and Save waits for a new order',
  JSON.stringify(await A.ev(`[...document.querySelectorAll('.pref-page-head .pref-page-actions button')].map(b=>b.dataset.testid)`)) === JSON.stringify(['channel-add', 'channel-order-save']) && !await saveOn());

// Drag the last channel's grip above the first.
const from = await rect(2, '.chan-grip'), top = await rect(0, '.chan-grip');
await mouse('mousePressed', from);
await sleep(100);
await mouse('mouseMoved', { x: from.x, y: (from.y + top.y) / 2 });
await mouse('mouseMoved', { x: top.x, y: top.y - 20 });
await sleep(300);
const during = await A.ev(`document.querySelectorAll('.chan-row.reordering').length`);
await mouse('mouseReleased', { x: top.x, y: top.y - 20 });
await sleep(900);
ok('CO.3 dragging by the grip lifts the card while it moves', during === 1, String(during));
ok('CO.4 dropping it first shows it as the primary, but nothing is saved before Save',
  JSON.stringify(await shown(A)) === JSON.stringify(order) && /Primary/.test(await A.ev(`document.querySelectorAll('.chan-row')[0].textContent`))
  && JSON.stringify(await saved(A)) === JSON.stringify(['LongFast', 'Hike13', 'Ridge']) && await saveOn(), JSON.stringify(await shown(A)));
ok('CO.6 a drag does not open the channel editor', await A.ev(`!!document.querySelector('.chan-cards') && !document.querySelector('[data-testid=channel-name]')`));
await A.ev(`document.querySelector('[data-testid=channel-order-save]').click()`); await sleep(800);
ok('CO.4b Save keeps the order (the first one is now the primary)', JSON.stringify(await saved(A)) === JSON.stringify(order) && JSON.stringify(await shown(A)) === JSON.stringify(order) && !await saveOn(), JSON.stringify(await saved(A)));
const all = await A.ev(`JSON.parse(localStorage.getItem('mesh_channels'))`);
const hike = all.find(c => c.Name === 'Hike13'), ridge = all.find(c => c.Name === 'Ridge');
ok('CO.5 every channel keeps its key, precision and both position switches (Hike13 broadcasts, Ridge only answers requests)',
  hike.BroadcastPosition === true && hike.PositionRequests === true && ridge.BroadcastPosition === false && ridge.PositionRequests === true && ridge.PositionPrecision === 12 && ridge.Psk === KEY, JSON.stringify(all));
const pinOf = name => A.ev(`(()=>{const c=[...document.querySelectorAll('.chan-card')].find(c=>c.querySelector('.chan-name')?.textContent.trim()===${JSON.stringify(name)}); return { filled: !!c?.querySelector('[data-testid=channel-position-pin]'), outline: !!c?.querySelector('[data-testid=channel-requests-pin]') }})()`);
ok('CO.5b the pins follow the channels to their new places: filled on Hike13, outline on Ridge, none on LongFast',
  JSON.stringify(await pinOf('Hike13')) === '{"filled":true,"outline":false}' && JSON.stringify(await pinOf('Ridge')) === '{"filled":false,"outline":true}' && JSON.stringify(await pinOf('LongFast')) === '{"filled":false,"outline":false}',
  JSON.stringify([await pinOf('Hike13'), await pinOf('Ridge'), await pinOf('LongFast')]));

// Keyboard: ArrowDown on the focused grip moves the card one place and the grip keeps focus.
await A.ev(`document.querySelectorAll('.chan-row')[0].querySelector('.chan-grip').focus()`);
await A.send('Input.dispatchKeyEvent', { type: 'rawKeyDown', key: 'ArrowDown', code: 'ArrowDown', windowsVirtualKeyCode: 40 });
await A.send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'ArrowDown', code: 'ArrowDown', windowsVirtualKeyCode: 40 });
await sleep(900);
ok('CO.7 Arrow Down on the grip moves the channel one place', JSON.stringify(await shown(A)) === JSON.stringify(['LongFast', 'Ridge', 'Hike13']), JSON.stringify(await shown(A)));
ok('CO.8 the grip keeps focus on the moved card', await A.ev(`document.activeElement?.closest('.chan-row')?.querySelector('.chan-name')?.textContent.trim()`) === 'Ridge');

// Leaving with an unsaved order asks first; Discard drops it.
await A.ev(`document.querySelector('.pref-back').click()`); await sleep(600);
const asked = /Discard changes\?/.test(await A.ev(`document.querySelector('[data-testid=discard-changes]')?.textContent ?? ''`));
await A.ev(`document.querySelector('[data-testid=discard-keep-editing]')?.click()`); await sleep(400);
const stayed = await A.ev(`!!document.querySelector('.chan-cards')`);
ok('CO.12 Back with an unsaved order asks "Discard changes?"; Keep editing stays', asked && stayed);
await A.ev(`document.querySelector('[data-testid=channel-order-save]').click()`); await sleep(800);
ok('CO.7b Save keeps the keyboard move', JSON.stringify(await saved(A)) === JSON.stringify(['LongFast', 'Ridge', 'Hike13']), JSON.stringify(await saved(A)));

// The order survives a reload.
await A.close(); A = await open(A_URL);
ok('CO.9 the order is kept after a reload', JSON.stringify(await saved(A)) === JSON.stringify(['LongFast', 'Ridge', 'Hike13']));

// An unsaved order is dropped by Discard.
await openList();
await A.ev(`document.querySelectorAll('.chan-row')[0].querySelector('.chan-grip').focus()`);
await A.send('Input.dispatchKeyEvent', { type: 'rawKeyDown', key: 'ArrowDown', code: 'ArrowDown', windowsVirtualKeyCode: 40 });
await A.send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'ArrowDown', code: 'ArrowDown', windowsVirtualKeyCode: 40 });
await sleep(700);
await A.tab('Map');
await A.ev(`document.querySelector('[data-testid=discard-confirm]')?.click()`); await sleep(900);
ok('CO.13 another tab with an unsaved order asks too; Discard goes there and keeps the saved order',
  await A.ev(`!document.querySelector('.chan-cards')`) && JSON.stringify(await saved(A)) === JSON.stringify(['LongFast', 'Ridge', 'Hike13']));

// Adding a channel: Add in the title bar (no row at the bottom of the list).
await openList();
ok('CO.10 the list has no "Add channel" row', !(await A.ev(`[...document.querySelectorAll('.pref-body .pref-item .pref-title')].some(t => t.textContent.trim() === 'Add channel')`)));
await A.ev(`document.querySelector('[data-testid=channel-add]').click()`); await sleep(700);
ok('CO.11 Add opens the editor for a new channel, with Add (not Save) in its title bar',
  /New channel/.test(await A.ev(`document.querySelector('.pref-page-title')?.textContent ?? ''`))
  && /Add/.test(await A.ev(`document.querySelector('[data-testid=channel-save]')?.textContent ?? ''`)) && !await A.ev(`!!document.querySelector('[data-testid=channel-remove]')`));
done();
