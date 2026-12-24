// PC: per-channel position settings. "Share my position" is on at most one channel: our position goes out there by itself, the way
// the user sends in it. "Enable Position Requests" (any number of channels, only where the user sends on Broadcast; always on while
// the channel shares) lets nodes ask for it. Each channel remembers its precision, the editor keeps position and map as a draft until
// Save (name and key cannot be changed), and what the browser sends (seen by a second browser on the same channels) follows the
// channel that shares.
import crypto from 'node:crypto';
import { open, ok, done, closeAll, sleep, identity, shareLocation, setSending, broadcastChannel, A_URL, B_URL } from './lib.mjs';
import { listen } from './keyless-radio.mjs';

const origin = new URL(A_URL).origin;
const KEY = crypto.randomBytes(16).toString('base64');
const HIKE = 'Hike13';
// Both on Broadcast (numbers 0 and 1). pos = the channel that shares it (0, 1 or null); asks = channels that only answer requests (a sharing channel always answers).
const chans = (pos, bits = {}, asks = []) => JSON.stringify([
  broadcastChannel('LongFast', 'AQ==', 0, { PositionPrecision: bits.lf ?? 13, BroadcastPosition: pos === 0, PositionRequests: pos === 0 || asks.includes(0) }),
  broadcastChannel(HIKE, KEY, 1, { PositionPrecision: bits.hike ?? 17, BroadcastPosition: pos === 1, PositionRequests: pos === 1 || asks.includes(1) }),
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
// Settings -> Position: one line per channel that shares it or answers requests, as "Name · role · precision".
const positionRow = async p => { await p.tab('Settings'); return (await p.ev(`[...document.querySelectorAll('[data-testid=position-channel-line]')].map(l => l.textContent.trim().replace(/\\s+/g, ' ')).join(' // ')`)) || q(p, '[data-testid=position-channel-summary]'); };
// The fake position sits on a known spot; firmware rounding of it is computed here, independently of the app.
const trunc = (deg, bits) => { const v = Math.round(deg * 1e7) | 0; const mask = (0xFFFFFFFF << (32 - bits)) | 0; return ((v & mask) + (1 << (31 - bits))) / 1e7; };
const LAT = 40.0050, LON = -105.2500;

await closeAll();
let A = await open(A_URL);
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(chans(0))}); localStorage.removeItem('location_sharing'); true`);
await A.close(); A = await open(A_URL);
await A.ev(`[...document.querySelectorAll('[data-testid=location-bar-dismiss]')].forEach(b => b.click()); true`); // its X lasts this visit
let B = await open(B_URL);
await B.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(chans(null))}); true`);
await B.close(); B = await open(B_URL);

// One pill in the thread header: a gear and the location pin (green filled = shares it (with a crosshair: precise), green outline = answers requests only, grey crossed out = off).
const pin = p => p.ev(`document.querySelector('[data-testid=channel-settings-button] [data-testid=channel-position-pin]')?.className ?? ''`);
const requestsPin = p => p.ev(`document.querySelector('[data-testid=channel-settings-button] [data-testid=channel-requests-pin]')?.className ?? ''`);
const offPin = p => p.ev(`document.querySelector('[data-testid=channel-settings-button] [data-testid=channel-off-pin]')?.className ?? ''`);
const pillTitle = p => q(p, '[data-testid=channel-settings-button]', 'title');
// The pill's label: the position wording, how the user sends, then the history cloud's and the bell's (whatever Relay Services say about that channel).
const REST = ' · (Direct|Broadcast) · History: (stored|not stored) · Notifications: .+';
const titled = (title, position) => new RegExp('^' + position.replace(/[.*+?^${}()|[\]\\]/g, '\\$&') + REST + '$').test(title ?? '');
await openThread(A, 'LongFast');
ok('PC.1 the header has one settings pill with a gear and a green filled pin on the position channel, and no other location button',
  !await A.ev(`!!document.querySelector('[data-testid=position-channel-button]')`) && /bi-geo-alt-fill/.test(await pin(A)) && /\bon\b/.test(await pin(A))
  && await A.ev(`document.querySelectorAll('[data-testid=channel-settings-button] .bi-gear').length`) === 1
  && titled(await pillTitle(A), 'Channel and location settings · shares your position here')
  && await A.ev(`getComputedStyle(document.querySelector('[data-testid=channel-position-pin]')).color`) === await A.ev(`getComputedStyle(document.documentElement).getPropertyValue('--accent') && (()=>{const e=document.createElement('i');e.style.color='var(--accent)';document.body.appendChild(e);const c=getComputedStyle(e).color;e.remove();return c})()`), await pin(A));
await openThread(A, HIKE);
ok('PC.2 a channel with both switches off shows the grey crossed-out pin and says it does not share', await pin(A) === '' && await requestsPin(A) === '' && /pos-off/.test(await offPin(A)) && !/\bon\b/.test(await offPin(A)) && titled(await pillTitle(A), 'Channel and location settings · does not share your position here'), `${await pin(A)} ${await requestsPin(A)} | ${await pillTitle(A)}`);
const fit = async w => {
  await A.send('Emulation.setDeviceMetricsOverride', { width: w, height: 892, deviceScaleFactor: 1, mobile: true }); await sleep(600);
  return A.ev(`(()=>{const h=document.querySelector('.conv-thread .conv-header'), b=document.querySelector('[data-testid=channel-settings-button]'), sh=document.querySelector('.conv-thread .conv-share'), t=document.querySelector('.conv-thread .conv-header-title');
    const r=b.getBoundingClientRect(), hr=h.getBoundingClientRect(), sr=sh.getBoundingClientRect(), tr=t.getBoundingClientRect();
    return { w: Math.round(r.width), sameHeight: Math.round(r.height)===Math.round(sr.height), inside: r.right<=hr.right+0.5 && r.left>=hr.left, noWrap: h.scrollWidth<=h.clientWidth+1, oneLine: r.height<=48, titleOk: tr.width>0, title: Math.round(tr.width) }})()`);
};
await openThread(A, 'LongFast'); // the pill with its pin (a channel with no pin has the gear only)
const f412 = await fit(412), f320 = await fit(320);
ok('PC.3 the pill (cloud, mode, pin, bell, gear) is about 139 px wide, as tall as Share, and fits the header at 412 and 320 px with the title kept',
  [f412, f320].every(f => f.w >= 134 && f.w <= 144 && f.sameHeight && f.inside && f.noWrap && f.oneLine && f.titleOk), JSON.stringify([f412, f320]));
await A.send('Emulation.setDeviceMetricsOverride', { width: 412, height: 892, deviceScaleFactor: 1, mobile: true });
// The default key caps the precision: LongFast shares here, so its precision controls show.
await openEditor(A, 'LongFast');
ok('PC.9 a channel on the default key caps the precision at 15 bits: Precise disabled with the reason, slider max 15',
  await A.ev(`document.querySelector('[data-testid=position-precise]').disabled`)
  && await q(A, '[data-testid=position-slider]', 'max') === '15' && /Not available on a channel that is not securely encrypted/.test(await q(A, '[data-testid=position-precise-note]')));
await click(A, '.pref-back'); await settle();

await openThread(A, HIKE);
await click(A, '[data-testid=channel-settings-button]'); await sleep(800);
ok('PC.3b the pill opens the channel\'s settings at the top, with position after the name, the number and the key',
  await q(A, '[data-testid=channel-name]', 'value') === HIKE && await A.ev(`(()=>{const after=(a,b)=>!!(a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING), s=x=>document.querySelector('[data-testid='+x+']'); const n=s('channel-number-value'), k=s('channel-key'), p=s('position-precision-editor'); return !!p && after(s('channel-name'),n) && after(n,k) && after(k,p)})()`));
ok('PC.9b name and key cannot be changed, and the key is no password field: it is hidden and masked until Show',
  await A.ev(`(()=>{const n=document.querySelector('[data-testid=channel-name]'), i=document.querySelector('[data-testid=channel-key]'); return n.readOnly && i.readOnly && !document.querySelector('input[type=password]') && i.type==='text' && i.offsetParent===null && getComputedStyle(i).webkitTextSecurity==='disc'})()`));
await A.send('Browser.grantPermissions', { origin, permissions: ['clipboardReadWrite', 'clipboardSanitizedWrite'] });
await A.send('Page.bringToFront'); // the clipboard needs the focused tab, and B was opened last
await click(A, '.copy-btn[aria-label="Copy key"]'); await settle();
ok('PC.9d Copy key works while the key is hidden, and does not show it',
  await A.ev(`(async()=>await navigator.clipboard.readText().catch(()=>'')===${JSON.stringify(KEY)} && document.querySelector('[data-testid=channel-key]').offsetParent===null)()`));
await click(A, '[data-testid=channel-key-show]'); await settle();
ok('PC.9c Show reveals it', await A.ev(`(()=>{const i=document.querySelector('[data-testid=channel-key]'); return i.offsetParent!==null && i.value===${JSON.stringify(KEY)} && getComputedStyle(i).webkitTextSecurity!=='disc'})()`));

// Own key = precise allowed, slider 10..19; a draft until Save (title bar); one position channel.
const editorOpen = () => A.ev(`!!document.querySelector('[data-testid=channel-name]')`);
ok('PC.4a while position is off here, the precise switch and slider are hidden (as in Meshtastic Android)',
  !await A.ev(`!!document.querySelector('[data-testid=position-precise]') || !!document.querySelector('[data-testid=position-slider]')`));
ok('PC.7 the title bar has Share, Save and Remove, in that order, and Save waits for a change',
  JSON.stringify(await A.ev(`[...document.querySelectorAll('.pref-page-head .pref-page-actions button')].map(b=>b.dataset.testid)`)) === JSON.stringify(['channel-share', 'channel-save', 'channel-remove'])
  && await A.ev(`document.querySelector('[data-testid=channel-save]').disabled`),
  JSON.stringify(await A.ev(`[...document.querySelectorAll('.pref-page-head .pref-page-actions button')].map(b=>b.dataset.testid)`)));
const reqSwitch = () => A.ev(`(()=>{const i=document.querySelector('[data-testid=position-requests]'); return { checked: i?.checked ?? null, disabled: i?.disabled ?? null }})()`);
ok('PC.4b both switches off: "Enable Position Requests" is off and can be changed', JSON.stringify(await reqSwitch()) === '{"checked":false,"disabled":false}', JSON.stringify(await reqSwitch()));
await click(A, '[data-testid=position-requests]'); await settle();
ok('PC.4d requests alone (not shared): the precision controls show, no note about moving, and nothing is saved before Save',
  await A.ev(`!!document.querySelector('[data-testid=position-precise]') && document.querySelector('[data-testid=position-enabled]').checked === false && !document.querySelector('[data-testid=position-switch-note]')`)
  && (await saved(A))[1].PositionRequests === false);
await click(A, '[data-testid=position-requests]'); await settle();
ok('PC.4e requests switched off again: the precision controls are hidden', !await A.ev(`!!document.querySelector('[data-testid=position-precise]')`));
await click(A, '[data-testid=position-enabled]'); await settle();
ok('PC.4c "Share my position" turns requests on and locks them on (a sharing channel always answers)', JSON.stringify(await reqSwitch()) === '{"checked":true,"disabled":true}' && /On while this channel shares your position/.test(await q(A, '[data-testid=position-requests-note]')), JSON.stringify(await reqSwitch()));
ok('PC.4 own key: precise is available and the slider runs 10 to 19',
  !await A.ev(`document.querySelector('[data-testid=position-precise]').disabled`) && await q(A, '[data-testid=position-slider]', 'max') === '19' && await q(A, '[data-testid=position-slider]', 'min') === '10');
ok('PC.5 the slider shows the remembered precision and its radius', await q(A, '[data-testid=position-slider]', 'value') === '17' && /±182 m/.test(await q(A, '[data-testid=position-radius]')), await q(A, '[data-testid=position-radius]'));
let s = await saved(A);
ok('PC.6 sharing is a draft: nothing is saved yet, Save is on, and the note says what saving does (the old channel keeps answering requests)',
  s[1].BroadcastPosition === false && s[0].BroadcastPosition === true && !await A.ev(`document.querySelector('[data-testid=channel-save]').disabled`)
  && await q(A, '[data-testid=position-switch-note]') === `Saving moves it here from "LongFast". "LongFast" keeps answering requests.`, await q(A, '[data-testid=position-switch-note]'));
await A.ev(`(()=>{const e=document.querySelector('[data-testid=position-slider]'); e.value='19'; e.dispatchEvent(new Event('input',{bubbles:true}))})()`); await settle();
ok('PC.8 the slider moves the radius label, still unsaved', (await saved(A))[1].PositionPrecision === 17 && /±46 m/.test(await q(A, '[data-testid=position-radius]')), await q(A, '[data-testid=position-radius]'));
// Leaving with unsaved changes asks first.
await click(A, '.pref-back'); await settle();
ok('PC.10b Back with unsaved changes asks "Discard changes?"; Keep editing stays', /Discard changes\?/.test(await q(A, '[data-testid=discard-changes]')) && await editorOpen());
await click(A, '[data-testid=discard-keep-editing]'); await settle();
await click(A, '[data-testid=channel-save]'); await sleep(900);
s = await saved(A);
ok('PC.10c Save keeps it all and goes back: sharing moves off the other channel (which keeps answering requests), each keeps its precision',
  s[1].BroadcastPosition === true && s[1].PositionRequests === true && s[0].BroadcastPosition === false && s[0].PositionRequests === true && s[0].PositionPrecision === 13 && s[1].PositionPrecision === 19 && s[1].Psk === KEY
  && !await editorOpen() && !await A.ev(`!!document.querySelector('[data-testid=discard-changes]')`), JSON.stringify(s));
ok('PC.10h saving a channel that now shares it while location is off asks to turn it on', await A.waitFor(`/"Hike13" is set to share your/.test(document.querySelector('[data-testid=location-ask]')?.innerText ?? '')`, 5000), await q(A, '[data-testid=location-ask]'));
await click(A, '[data-testid=location-ask-skip]'); await settle();
await openThread(A, 'LongFast');
ok('PC.10c2 the channel sharing was moved away from is left with the green outline pin (answers requests only)',
  await pin(A) === '' && /bi-geo-alt(?!-fill)/.test(await requestsPin(A)) && /\bon\b/.test(await requestsPin(A)) && titled(await pillTitle(A), 'Channel and location settings · answers position requests here'), `${await pin(A)} | ${await requestsPin(A)} | ${await pillTitle(A)}`);
await openThread(A, HIKE);
ok('PC.10c3 the channel that shares it now has the filled pin', /bi-geo-alt-fill/.test(await pin(A)) && /\bon\b/.test(await pin(A)));
await A.ev(`localStorage.setItem('mesh_channels', JSON.stringify(JSON.parse(localStorage.getItem('mesh_channels')).map(c => c.Name === ${JSON.stringify(HIKE)} ? { ...c, PositionPrecision: 32 } : c))); true`);
await A.close(); A = await open(A_URL); await openThread(A, HIKE);
ok('PC.10c4 sharing the precise position: the filled pin with a crosshair, drawn at the size of the others, and the pill says precise',
  /pos-precise/.test(await pin(A)) && /\bon\b/.test(await pin(A)) && titled(await pillTitle(A), 'Channel and location settings · shares your precise position here')
  && await A.ev(`(()=>{const r=document.querySelector('[data-testid=channel-settings-button] .pos-precise').getBoundingClientRect(), g=document.querySelector('[data-testid=channel-settings-button] .bi-gear').getBoundingClientRect(); return Math.abs(r.width-g.width)<1 && Math.abs(r.top-g.top)<2})()`), `${await pin(A)} | ${await pillTitle(A)}`);
await openEditor(A, HIKE);
await click(A, '[data-testid=position-enabled]'); await settle();
await A.tab('Nodes');
const asked = /Discard changes\?/.test(await q(A, '[data-testid=discard-changes]'));
await click(A, '[data-testid=discard-confirm]'); await sleep(900);
ok('PC.10d another tab with unsaved changes asks too; Discard goes there and saves nothing',
  asked && await A.ev(`!!document.querySelector('.node-card')`) && (await saved(A))[1].BroadcastPosition === true);

// The name is checked where it is given: on the new channel's page.
await A.tab('Conversations');
await A.ev(`document.querySelector('.conv-thread .conv-back')?.click(); true`); await sleep(400);
await click(A, '[data-testid=conv-add-channel]'); await sleep(800);
const type = (sel, v) => A.ev(`(()=>{const e=document.querySelector(${JSON.stringify(sel)}); e.value=${JSON.stringify(v)}; e.dispatchEvent(new Event('input',{bubbles:true})); e.dispatchEvent(new Event('change',{bubbles:true}))})()`);
await type('[data-testid=channel-name]', 'LongFast'); await settle();
ok('PC.10g the name field counts characters as you type, out of 11', await q(A, '[data-testid=channel-name-count]') === '8/11' && await q(A, '[data-testid=channel-name]', 'maxLength') === 11, await q(A, '[data-testid=channel-name-count]'));
await click(A, '[data-testid=channel-save]'); await settle();
ok('PC.10 a name another channel uses is refused (also by Add) and nothing is added', /already uses this name/.test(await q(A, '[data-testid=channel-name-error]')) && (await saved(A)).length === 2 && await editorOpen());
await click(A, '.pref-back'); await settle();
await click(A, '[data-testid=discard-confirm]'); await sleep(900);
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(chans(0))}); true`);
await A.close(); A = await open(A_URL);

// Settings: the Channels list pin and the Position channel picker.
await A.tab('Settings');
await A.ev(`[...document.querySelectorAll('.pref-acc-head.pref-link')].find(b=>b.textContent.includes('Channels'))?.click()`); await sleep(600);
ok('PC.11 Settings → Channels marks the channel that shares it with a filled pin (and no other pin: the other channel has requests off)', await A.ev(`document.querySelectorAll('[data-testid=channel-position-pin]').length`) === 1
  && await A.ev(`document.querySelectorAll('[data-testid=channel-requests-pin]').length`) === 0
  && await A.ev(`document.querySelector('[data-testid=channel-position-pin]').closest('.chan-card').textContent.includes('LongFast')`));
await A.ev(`document.querySelector('.pref-back')?.click()`); await sleep(400);
ok('PC.12 Settings → Position has the row "Where your position goes" with the channel, what it does and its precision',
  await positionRow(A) === 'LongFast · shared · approximate ±2.9 km' && /^Where your position goes/.test(await A.ev(`document.querySelector('[data-testid=position-channel-row] .pref-title')?.textContent.trim() ?? ''`)), await positionRow(A));
await click(A, '[data-testid=position-channel-row]'); await sleep(600);
ok('PC.13 the picker (titled "Where your position goes") lists every channel and None', await A.ev(`document.querySelectorAll('[data-testid=position-channel-picker] input[type=radio]').length`) === 3
  && /Where your position goes/.test(await q(A, '[data-testid=position-channel-picker] h3')));
await click(A, '[data-testid=position-pick-1]'); await settle();
s = await saved(A);
ok('PC.14 picking a channel saves it, keeps every precision, says what happened, and the old channel keeps answering requests',
  s[1].BroadcastPosition && !s[0].BroadcastPosition && s[0].PositionRequests && s[1].PositionPrecision === 17 && s[0].PositionPrecision === 13
  && /Your position now goes to "Hike13" instead of "LongFast"\. "LongFast" keeps answering requests/.test(await q(A, '[data-testid=position-picker-notice]')) && /approximate \(±182 m\)/.test(await q(A, '[data-testid=position-picker-notice]')), await q(A, '[data-testid=position-picker-notice]'));
ok('PC.14b the picker has no map note any more (positions of every channel are on the map)', !(await A.ev(`!!document.querySelector('[data-testid=position-picker-map-note]')`)) && !/primary-channel positions only/.test(await A.all()));
await click(A, '[data-testid=position-pick-none]'); await settle();
ok('PC.16 None: nothing goes out by itself, the channels with requests on keep answering, and the notice says so',
  (await saved(A)).every(c => !c.BroadcastPosition) && (await saved(A)).every(c => c.PositionRequests) && /Your position goes out on no channel by itself now\. Channels with requests on keep answering them/.test(await q(A, '[data-testid=position-picker-notice]')), await q(A, '[data-testid=position-picker-notice]'));
ok('PC.16b "Change precision…" is offered only on the channel that shares it (none now)', await A.ev(`document.querySelectorAll('.pos-precision-link').length`) === 0);
// Only when both switches are off everywhere does the app say no channel shares the position (B2).
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(chans(null))}); true`);
await A.close(); A = await open(A_URL);
ok('PC.16c both switches off on every channel: "No channel shares your position"', (await positionRow(A)).startsWith('No channel shares your position'), await positionRow(A));
await click(A, '[data-testid=position-channel-row]'); await sleep(500);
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
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(chans(0))}); true`);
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

// Where the user sends Direct, the position goes to the channel's web apps and nothing of it to a radio, and there are no requests to answer.
await click(A, '[data-testid=position-channel-row]'); await sleep(500);
await click(A, '[data-testid=position-pick-1]'); await settle(); await click(A, '[data-testid=position-picker-done]'); await sleep(500);
await setSending(A, HIKE, 'direct');
const radio = await listen();
const DLAT = 40.2, DLON = -105.15;
await A.send('Emulation.setGeolocationOverride', { latitude: DLAT, longitude: DLON, accuracy: 10 });
await A.tab('Settings');
await A.ev(`[...document.querySelectorAll('.pref-row')].find(r=>r.textContent.includes('Send now'))?.querySelector('button')?.click()`);
let direct = null;
for (let i = 0; i < 20 && !(direct && Math.abs((direct.Lat ?? direct.lat) - trunc(DLAT, 17)) < 1e-6); i++) { await sleep(1000); direct = await seenBy(mine, HIKE, 1000); }
await sleep(2000);
const onAir = radio.heard().filter(h => h.from === mine);
radio.close();
ok('PC.21b on a channel the user sends Direct in, the position reaches its web apps and no radio hears anything',
  !!direct && Math.abs((direct.Lat ?? direct.lat) - trunc(DLAT, 17)) < 1e-6 && onAir.length === 0, `${JSON.stringify(direct)} radio ${onAir.map(h => h.topic)}`);
await openEditor(A, HIKE);
ok('PC.21c there "Enable Position Requests" does not show, and sharing says it goes to the channel\'s members',
  !await A.ev(`!!document.querySelector('[data-testid=position-requests]')`) && /With this channel's members, by itself/.test(await q(A, '[data-testid=position-precision-editor]')),
  await q(A, '[data-testid=position-precision-editor]'));
await click(A, '.pref-back'); await settle();

// A channel that only answers requests: the outline pin, and location "answering requests only" (nothing goes out by itself).
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(chans(null, {}, [0]))}); localStorage.removeItem('location_sharing'); true`);
await A.close(); A = await open(A_URL);
await A.send('Browser.grantPermissions', { origin, permissions: ['geolocation'] });
await A.send('Emulation.setGeolocationOverride', { latitude: LAT, longitude: LON, accuracy: 10 });
await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(4000);
await A.tab('Conversations');
await shareLocation(A);
await openThread(A, 'LongFast');
ok('PC.22 a requests-only channel on Broadcast: the thread header has the outline pin (not the filled one) and says it answers requests',
  await pin(A) === '' && /bi-geo-alt(?!-fill)/.test(await requestsPin(A)) && titled(await pillTitle(A), 'Channel and location settings · answers position requests here'), `${await pin(A)} | ${await requestsPin(A)} | ${await pillTitle(A)}`);
await A.tab('Settings');
await A.ev(`[...document.querySelectorAll('.pref-acc-head.pref-link')].find(b=>b.textContent.includes('Channels'))?.click()`); await sleep(600);
ok('PC.23 Settings → Channels shows the outline pin on the requests-only channel and no filled pin anywhere',
  await A.ev(`document.querySelectorAll('[data-testid=channel-requests-pin]').length`) === 1 && await A.ev(`document.querySelectorAll('[data-testid=channel-position-pin]').length`) === 0
  && await A.ev(`document.querySelector('[data-testid=channel-requests-pin]').closest('.chan-card').textContent.includes('LongFast')`));
await A.ev(`document.querySelector('.pref-back')?.click()`); await sleep(400);
const answering = await A.waitFor(`document.querySelector('[data-testid=position-answering-only]')?.textContent.trim() === 'Answering requests only'`, 10000);
ok('PC.24 location on, requests enabled and no channel sharing it: Settings → Position says "Answering requests only" and lists the channel as answering', answering
  && await positionRow(A) === 'LongFast · answering requests · approximate ±2.9 km', await positionRow(A));
// Send now has no channel to go to: it says so instead of sending.
await A.ev(`[...document.querySelectorAll('.pref-row')].find(r=>r.textContent.includes('Send now'))?.querySelector('button')?.click()`); await sleep(1500);
ok('PC.25 "Send now" with requests on but no channel sharing it sends nothing and says so', /Your position goes out on no channel by itself/.test(await A.all()));

await A.send('Browser.resetPermissions');
await A.send('Emulation.clearGeolocationOverride');
done();
