// PC: per-channel position sharing. One channel carries our position, each channel remembers its precision, the editor
// keeps a draft until Save, and what the browser sends (seen by a second browser on the same channels) follows the chosen channel.
import crypto from 'node:crypto';
import { open, ok, done, closeAll, sleep, identity, A_URL, B_URL } from './lib.mjs';

const origin = new URL(A_URL).origin;
const KEY = crypto.randomBytes(16).toString('base64');
const HIKE = 'Hike13';
const chans = (hike, pos, bits = {}) => JSON.stringify([
  { Name: 'LongFast', Psk: 'AQ==', PositionPrecision: bits.lf ?? 13, SharesPosition: pos === 0 },
  { Name: HIKE, Psk: KEY, PositionPrecision: bits.hike ?? 17, SharesPosition: pos === 1 },
]);
const saved = p => p.ev(`JSON.parse(localStorage.getItem('mesh_channels') || '[]')`);
const settle = () => sleep(700);
const q = (p, sel, prop = 'textContent') => p.ev(`document.querySelector(${JSON.stringify(sel)})?.${prop} ?? ''`);
const click = (p, sel) => p.ev(`document.querySelector(${JSON.stringify(sel)})?.click()`);
const openThread = async (p, name) => {
  await p.tab('Conversations');
  await p.ev(`document.querySelector('.conv-thread .conv-back')?.click()`); await sleep(400);
  await p.ev(`[...document.querySelectorAll('.conv-card')].find(c=>c.querySelector('.conv-title')?.textContent.trim()===${JSON.stringify(name)})?.click()`);
  await sleep(1500);
};
const openEditor = async (p, name) => { await openThread(p, name); await click(p, '[data-testid=channel-settings-button]'); await sleep(800); };
const positionRow = async p => { await p.tab('Settings'); return q(p, '[data-testid=position-channel-summary]'); };
// The fake position sits on a known spot; firmware rounding of it is computed here, independently of the app.
const trunc = (deg, bits) => { const v = Math.round(deg * 1e7) | 0; const mask = (0xFFFFFFFF << (32 - bits)) | 0; return ((v & mask) + (1 << (31 - bits))) / 1e7; };
const LAT = 40.0050, LON = -105.2500;

await closeAll();
let A = await open(A_URL);
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(chans(true, 0))}); localStorage.removeItem('location_sharing'); true`);
await A.close(); A = await open(A_URL);
await A.ev(`[...document.querySelectorAll('[data-testid=location-prompt-dismiss]')].forEach(b => b.click()); true`); // "Not now" lasts this visit
let B = await open(B_URL);
await B.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(chans(true, null))}); true`);
await B.close(); B = await open(B_URL);

// One pill in the thread header: a gear and the location pin (green filled when this channel carries the position).
const pin = p => p.ev(`document.querySelector('[data-testid=channel-settings-button] [data-testid=channel-position-pin]')?.className ?? ''`);
const pillTitle = p => q(p, '[data-testid=channel-settings-button]', 'title');
await openThread(A, 'LongFast');
ok('PC.1 the header has one settings pill with a gear and a green filled pin on the position channel, and no other location button',
  !await A.ev(`!!document.querySelector('[data-testid=position-channel-button]')`) && /bi-geo-alt-fill/.test(await pin(A)) && /\bon\b/.test(await pin(A))
  && await A.ev(`document.querySelectorAll('[data-testid=channel-settings-button] .bi-gear').length`) === 1
  && await pillTitle(A) === 'Channel and location settings · your position goes out here'
  && await A.ev(`getComputedStyle(document.querySelector('[data-testid=channel-position-pin]')).color`) === await A.ev(`getComputedStyle(document.documentElement).getPropertyValue('--accent') && (()=>{const e=document.createElement('i');e.style.color='var(--accent)';document.body.appendChild(e);const c=getComputedStyle(e).color;e.remove();return c})()`), await pin(A));
await openThread(A, HIKE);
ok('PC.2 another channel shows the muted outline pin and plain wording', /bi-geo-alt(?!-fill)/.test(await pin(A)) && !/\bon\b/.test(await pin(A)) && await pillTitle(A) === 'Channel and location settings');
const fit = async w => {
  await A.send('Emulation.setDeviceMetricsOverride', { width: w, height: 892, deviceScaleFactor: 1, mobile: true }); await sleep(600);
  return A.ev(`(()=>{const h=document.querySelector('.conv-thread .conv-header'), b=document.querySelector('[data-testid=channel-settings-button]'), sh=document.querySelector('.conv-thread .conv-share'), t=document.querySelector('.conv-thread .conv-header-title');
    const r=b.getBoundingClientRect(), hr=h.getBoundingClientRect(), sr=sh.getBoundingClientRect(), tr=t.getBoundingClientRect();
    return { w: Math.round(r.width), sameHeight: Math.round(r.height)===Math.round(sr.height), inside: r.right<=hr.right+0.5 && r.left>=hr.left, noWrap: h.scrollWidth<=h.clientWidth+1, oneLine: r.height<=48, titleOk: tr.width>0 }})()`);
};
const f412 = await fit(412), f320 = await fit(320);
ok('PC.3 the pill is about 56 px wide, as tall as Share, and fits the header at 412 and 320 px with the title kept',
  [f412, f320].every(f => f.w >= 52 && f.w <= 60 && f.sameHeight && f.inside && f.noWrap && f.oneLine && f.titleOk), JSON.stringify([f412, f320]));
await A.send('Emulation.setDeviceMetricsOverride', { width: 412, height: 892, deviceScaleFactor: 1, mobile: true });
await click(A, '[data-testid=channel-settings-button]'); await sleep(800);
ok('PC.3b the pill opens the channel editor at the top, with Position right after name and key',
  await q(A, '[data-testid=channel-name]', 'value') === HIKE && await A.ev(`(()=>{const e=document.querySelector('[data-testid=channel-key]'), p=document.querySelector('[data-testid=position-precision-editor]'); return !!p && !!(e.compareDocumentPosition(p) & Node.DOCUMENT_POSITION_FOLLOWING)})()`));

// Editor: own key = precise allowed, slider 10..19; a draft until Save (title bar); one position channel.
const type = (sel, v) => A.ev(`(()=>{const e=document.querySelector(${JSON.stringify(sel)}); e.value=${JSON.stringify(v)}; e.dispatchEvent(new Event('input',{bubbles:true})); e.dispatchEvent(new Event('change',{bubbles:true}))})()`);
const editorOpen = () => A.ev(`!!document.querySelector('[data-testid=channel-name]')`);
ok('PC.4a while position is off here, the precise switch and slider are hidden (as in Meshtastic Android)',
  !await A.ev(`!!document.querySelector('[data-testid=position-precise]') || !!document.querySelector('[data-testid=position-slider]')`));
ok('PC.7 the title bar has Make primary, Save and Remove, in that order, and Save waits for a change',
  JSON.stringify(await A.ev(`[...document.querySelectorAll('.pref-page-head .pref-page-actions button')].map(b=>b.dataset.testid)`)) === JSON.stringify(['channel-make-primary', 'channel-save', 'channel-remove'])
  && await A.ev(`document.querySelector('[data-testid=channel-save]').disabled`),
  JSON.stringify(await A.ev(`[...document.querySelectorAll('.pref-page-head .pref-page-actions button')].map(b=>b.dataset.testid)`)));
await click(A, '[data-testid=position-enabled]'); await settle();
ok('PC.4 own key: precise is available and the slider runs 10 to 19',
  !await A.ev(`document.querySelector('[data-testid=position-precise]').disabled`) && await q(A, '[data-testid=position-slider]', 'max') === '19' && await q(A, '[data-testid=position-slider]', 'min') === '10');
ok('PC.5 the slider shows the remembered precision and its radius', await q(A, '[data-testid=position-slider]', 'value') === '17' && /±182 m/.test(await q(A, '[data-testid=position-radius]')), await q(A, '[data-testid=position-radius]'));
let s = await saved(A);
ok('PC.6 Position enabled is a draft: nothing is saved yet, Save is on, and the note says what saving does',
  s[1].SharesPosition === false && s[0].SharesPosition === true && !await A.ev(`document.querySelector('[data-testid=channel-save]').disabled`)
  && await q(A, '[data-testid=position-switch-note]') === `Saving moves your position here from "LongFast".`, await q(A, '[data-testid=position-switch-note]'));
await A.ev(`(()=>{const e=document.querySelector('[data-testid=position-slider]'); e.value='19'; e.dispatchEvent(new Event('input',{bubbles:true}))})()`); await settle();
ok('PC.8 the slider moves the radius label, still unsaved', (await saved(A))[1].PositionPrecision === 17 && /±46 m/.test(await q(A, '[data-testid=position-radius]')), await q(A, '[data-testid=position-radius]'));
// The default key caps the precision on screen at once (saving caps the stored value too).
await type('[data-testid=channel-key]', 'AQ=='); await settle();
ok('PC.9 typing the default key caps the precision at 15 bits: Precise disabled with the reason, slider max 15',
  await A.ev(`document.querySelector('[data-testid=position-precise]').disabled`)
  && await q(A, '[data-testid=position-slider]', 'max') === '15' && /Not available on a channel that is not securely encrypted/.test(await q(A, '[data-testid=position-precise-note]')));
await type('[data-testid=channel-key]', KEY); await settle();
// An invalid name is refused, also by Save.
await type('[data-testid=channel-name]', 'LongFast'); await settle();
ok('PC.10g the name field counts characters as you type, out of 11', await q(A, '[data-testid=channel-name-count]') === '8/11' && await q(A, '[data-testid=channel-name]', 'maxLength') === 11, await q(A, '[data-testid=channel-name-count]'));
await click(A, '[data-testid=channel-save]'); await settle();
ok('PC.10 a name another channel uses is refused (also by Save) and the saved name stays', /already uses this name/.test(await q(A, '[data-testid=channel-name-error]')) && (await saved(A))[1].Name === HIKE && await editorOpen());
await type('[data-testid=channel-name]', HIKE); await settle();
// Leaving with unsaved changes asks first.
await click(A, '.pref-back'); await settle();
ok('PC.10b Back with unsaved changes asks "Discard changes?"; Keep editing stays', /Discard changes\?/.test(await q(A, '[data-testid=discard-changes]')) && await editorOpen());
await click(A, '[data-testid=discard-keep-editing]'); await settle();
await click(A, '[data-testid=channel-save]'); await sleep(900);
s = await saved(A);
ok('PC.10c Save keeps it all and goes back: position moves off the other channel, each keeps its precision',
  s[1].SharesPosition === true && s[0].SharesPosition === false && s[0].PositionPrecision === 13 && s[1].PositionPrecision === 19 && s[1].Psk === KEY
  && !await editorOpen() && !await A.ev(`!!document.querySelector('[data-testid=discard-changes]')`), JSON.stringify(s));
await openEditor(A, HIKE);
await click(A, '[data-testid=position-enabled]'); await settle();
await A.tab('Nodes');
const asked = /Discard changes\?/.test(await q(A, '[data-testid=discard-changes]'));
await click(A, '[data-testid=discard-confirm]'); await sleep(900);
ok('PC.10d another tab with unsaved changes asks too; Discard goes there and saves nothing',
  asked && await A.ev(`!!document.querySelector('.node-card')`) && (await saved(A))[1].SharesPosition === true);
// Make primary is part of the draft too: it moves the channel to slot 0 only when saved.
await openEditor(A, HIKE);
await click(A, '[data-testid=channel-make-primary]'); await settle();
const before = (await saved(A)).map(c => c.Name);
ok('PC.10e Make primary is a draft: nothing moves until Save, which then makes it the first channel',
  JSON.stringify(before) === JSON.stringify(['LongFast', HIKE]) && !await A.ev(`document.querySelector('[data-testid=channel-save]').disabled`)
  && await A.ev(`document.querySelector('[data-testid=channel-make-primary]').getAttribute('aria-pressed')`) === 'true', JSON.stringify(before));
await click(A, '[data-testid=channel-save]'); await sleep(900);
ok('PC.10f after Save the channel is first', JSON.stringify((await saved(A)).map(c => c.Name)) === JSON.stringify([HIKE, 'LongFast']), JSON.stringify((await saved(A)).map(c => c.Name)));
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(chans(true, 0))}); true`);
await A.close(); A = await open(A_URL);

// Settings: the Channels list pin and the Position channel picker.
await A.tab('Settings');
await A.ev(`[...document.querySelectorAll('.pref-acc-head.pref-link')].find(b=>b.textContent.includes('Channels'))?.click()`); await sleep(600);
ok('PC.11 Settings → Channels marks the position channel with a pin', await A.ev(`document.querySelectorAll('[data-testid=channel-position-pin]').length`) === 1
  && await A.ev(`document.querySelector('[data-testid=channel-position-pin]').closest('.chan-card').textContent.includes('LongFast')`));
await A.ev(`document.querySelector('.pref-back')?.click()`); await sleep(400);
ok('PC.12 Settings → Position has a Channel row with the channel and its precision', await positionRow(A) === 'LongFast · approximate ±2.9 km', await positionRow(A));
await click(A, '[data-testid=position-channel-row]'); await sleep(600);
ok('PC.13 the picker lists every channel and None', await A.ev(`document.querySelectorAll('[data-testid=position-channel-picker] input[type=radio]').length`) === 3);
await click(A, '[data-testid=position-pick-1]'); await settle();
s = await saved(A);
ok('PC.14 picking a channel saves it, keeps every precision and says what happened',
  s[1].SharesPosition && !s[0].SharesPosition && s[1].PositionPrecision === 17 && s[0].PositionPrecision === 13
  && /Your position now goes out on "Hike13" instead of "LongFast"/.test(await q(A, '[data-testid=position-picker-notice]')) && /approximate \(±182 m\)/.test(await q(A, '[data-testid=position-picker-notice]')), await q(A, '[data-testid=position-picker-notice]'));
ok('PC.15 a channel that is not the primary one says the map shows primary-channel positions only', /primary-channel positions only/.test(await q(A, '[data-testid=position-picker-map-note]')));
await click(A, '[data-testid=position-pick-none]'); await settle();
ok('PC.16 None: no channel shares the position, and the row and banner wording say so',
  (await saved(A)).every(c => !c.SharesPosition) && (await positionRow(A)).startsWith('No channel shares your position'), await positionRow(A));
await click(A, '[data-testid=position-channel-row]'); await sleep(500);
ok('PC.16b "Change precision…" is offered only on the channel that shares the position (none now)', await A.ev(`document.querySelectorAll('.pos-precision-link').length`) === 0);
await click(A, '[data-testid=position-pick-1]'); await settle();
await click(A, '[data-testid=position-precision-1]'); await sleep(900);
ok('PC.17 "Change precision…" opens that channel\'s editor on the Position section', await q(A, '[data-testid=channel-name]', 'value') === HIKE
  && await A.ev(`document.activeElement?.getAttribute('data-testid') === 'position-enabled'`));
await A.ev(`document.querySelector('.pref-back')?.click()`); await sleep(400);

// What is sent: B (same channels) sees A's position on the chosen channel, rounded as firmware does.
await A.send('Browser.grantPermissions', { origin, permissions: ['geolocation'] });
await A.send('Emulation.setGeolocationOverride', { latitude: LAT, longitude: LON, accuracy: 10 });
const mine = parseInt((await identity(A)).node.slice(1), 16);
const seenBy = async (num, channel, ms = 20000) => {
  let last;
  const end = Date.now() + ms;
  while (Date.now() < end) {
    last = await B.ev(`(()=>{const db=JSON.parse(localStorage.getItem('node_db')||'null'); const n=(db?.Nodes??db?.nodes??[]).find(x=>(x.Num??x.num)===${num}); return (n?.Positions??n?.positions??[]).find(p=>(p.Channel??p.channel)===${JSON.stringify(channel)})??null})()`);
    if (last) return last;
    await sleep(1000);
  }
  return null;
};
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(chans(true, 0))}); true`);
await A.close(); A = await open(A_URL);
await A.send('Browser.grantPermissions', { origin, permissions: ['geolocation'] });
await A.send('Emulation.setGeolocationOverride', { latitude: LAT, longitude: LON, accuracy: 10 });
await A.tab('Settings');
await A.ev(`[...document.querySelectorAll('.pref-row')].find(r=>r.textContent.includes('Send now'))?.querySelector('button')?.click()`);
const first = await seenBy(mine, 'LongFast');
ok('PC.18 a position goes out on the position channel at its precision (13 bits, rounded and centred as firmware does)',
  !!first && (first.PrecisionBits ?? first.precisionBits) === 13 && Math.abs((first.Lat ?? first.lat) - trunc(LAT, 13)) < 1e-6 && Math.abs((first.Lon ?? first.lon) - trunc(LON, 13)) < 1e-6, JSON.stringify(first));
ok('PC.19 nothing went out on the other channel', !(await B.ev(`(()=>{const db=JSON.parse(localStorage.getItem('node_db')||'null'); const n=(db?.Nodes??[]).find(x=>x.Num===${mine}); return (n?.Positions??[]).some(p=>p.Channel===${JSON.stringify(HIKE)})})()`)));
// Switch to Hike (remembered 17 bits).
await click(A, '[data-testid=position-channel-row]'); await sleep(500);
await click(A, '[data-testid=position-pick-1]'); await settle(); await click(A, '[data-testid=position-picker-done]'); await sleep(500);
await A.ev(`[...document.querySelectorAll('.pref-row')].find(r=>r.textContent.includes('Send now'))?.querySelector('button')?.click()`);
const second = await seenBy(mine, HIKE);
ok('PC.20 after switching, the position goes out on the new channel at that channel\'s remembered precision (17 bits)',
  !!second && (second.PrecisionBits ?? second.precisionBits) === 17 && Math.abs((second.Lat ?? second.lat) - trunc(LAT, 17)) < 1e-6, JSON.stringify(second));
// No channel: nothing is sent.
await click(A, '[data-testid=position-channel-row]'); await sleep(500);
await click(A, '[data-testid=position-pick-none]'); await settle(); await click(A, '[data-testid=position-picker-done]'); await sleep(500);
await A.send('Emulation.setGeolocationOverride', { latitude: 40.1, longitude: -105.1, accuracy: 10 });
await A.ev(`[...document.querySelectorAll('.pref-row')].find(r=>r.textContent.includes('Send now'))?.querySelector('button')?.click()`);
await sleep(9000);
const after = await seenBy(mine, HIKE, 1000);
ok('PC.21 with no position channel nothing is sent (the other browser still has the earlier position)',
  Math.abs((after?.Lat ?? after?.lat) - (second.Lat ?? second.lat)) < 1e-9, JSON.stringify(after));

await A.send('Browser.resetPermissions');
await A.send('Emulation.clearGeolocationOverride');
done();
