// RS: Connection → "Set up a radio" (a collapsible group) is one card in the Meshtastic app's MQTT order. The stack runs Development, which
// sets MqttSettings:DeviceServer (localhost:1883), so the "Through a phone / Own Wi-Fi or Ethernet" choice shows.
import fs from 'node:fs';
import path from 'node:path';
import { open, ok, done, closeAll, sleep, openGroup, A_URL, REPO } from './lib.mjs';

const card = A => A.ev(`document.querySelector('[data-testid=radio-setup]')?.innerText ?? ''`);
const row = (A, title) => A.ev(`(()=>{const r=[...document.querySelectorAll('[data-testid=radio-setup] .pref-row')].find(x=>x.querySelector('.pref-title')?.textContent.trim()===${JSON.stringify(title)}); return r?.querySelector('.pref-value, .pref-summary')?.textContent.trim() ?? null})()`);
const titles = A => A.ev(`[...document.querySelectorAll('[data-testid=radio-setup] .pref-row .pref-title')].map(t=>t.textContent.trim()).join('|')`);

await closeAll();
const A = await open(A_URL);
await A.tab('Connection');
await openGroup(A, 'RadioSetup'); await sleep(300);

ok('RS.1 one card, no separate "Both" card', (await card(A)).includes('Settings → Module → MQTT') && await A.ev(`document.querySelectorAll('[data-testid=radio-setup]').length === 1`)
  && !(await A.ev(`[...document.querySelectorAll('.pref-subtitle')].some(s=>s.textContent.trim()==='Both')`)));
const order = await titles(A);
ok('RS.2 the rows follow the Meshtastic MQTT screen, then the per-channel step',
  order === 'MQTT|Address|Username and password|Encryption|TLS|Root topic|Proxy to client|Uplink and downlink', order);

ok('RS.3 "Through a phone" is chosen first: the web address, proxy on',
  await A.ev(`document.querySelector('.radio-seg-btn.active')?.textContent.includes('Through a phone')`)
  && (await row(A, 'Address')) === 'ws://127.0.0.1:5000/msh' && /^On/.test(await row(A, 'Proxy to client')), await row(A, 'Address'));
await A.clickText('.radio-seg-btn', 'Own Wi-Fi or Ethernet'); await sleep(500);
ok('RS.4 "Own Wi-Fi or Ethernet": the direct address, plain TCP, proxy off',
  (await row(A, 'Address')) === 'localhost:1883' && /plain TCP/.test(await row(A, 'TLS')) && /^Off/.test(await row(A, 'Proxy to client')), await row(A, 'Address'));
ok('RS.5 the other rows stay the same', (await titles(A)) === order && (await row(A, 'Root topic')) === 'msh/US');

// The radio login is a secret of the relay and the radios: the page never shows it (checked, never printed).
const dev = JSON.parse(fs.readFileSync(path.join(REPO, 'src', 'RelayMessenger.Server.RelayBroker', 'appsettings.Development.json'), 'utf8'));
const secret = dev?.RelayAuth?.Device?.Password ?? '';
ok('RS.6 the radio password is not on the page', secret.length > 0 && !(await A.all()).includes(secret));
// The choice says what it chooses: a question labels it (also for screen readers).
ok('RS.7 the choice is labelled "How does your radio reach the internet?"', await A.ev(`(()=>{const g=document.querySelector('.radio-seg'); const q=document.getElementById(g?.getAttribute('aria-labelledby')??''); return q?.textContent.trim()==='How does your radio reach the internet?' && q.offsetParent!==null})()`));

// A narrow phone: both choices fit in the card with their whole label (the longer one wraps), nothing runs past the edge.
for (const width of [320, 360]) {
  await A.send('Emulation.setDeviceMetricsOverride', { width, height: 800, deviceScaleFactor: 1, mobile: true }); await sleep(600);
  const fit = await A.ev(`(()=>{const card=document.querySelector('[data-testid=radio-setup]').getBoundingClientRect(); const seg=document.querySelector('.radio-seg');
    const s=seg.getBoundingClientRect(); const btns=[...seg.querySelectorAll('.radio-seg-btn')];
    return { inCard: s.left>=card.left-0.5 && s.right<=card.right+0.5, noScroll: seg.scrollWidth<=seg.clientWidth+1,
      whole: btns.every(b=>b.scrollWidth<=b.clientWidth+1 && b.getBoundingClientRect().right<=s.right+0.5),
      labels: btns.map(b=>b.textContent.trim().replace(/\s+/g,' ')).join('|') };})()`);
  ok(`RS.8 at ${width} px the choice fits, labels whole`, fit.inCard && fit.noScroll && fit.whole && fit.labels === 'Through a phone|Own Wi-Fi or Ethernet', JSON.stringify(fit));
}
await A.send('Emulation.setDeviceMetricsOverride', { width: 412, height: 892, deviceScaleFactor: 1, mobile: true }); await sleep(400);

done();
