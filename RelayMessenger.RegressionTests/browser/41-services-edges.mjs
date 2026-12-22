// SE: three edges of Relay Services (docs/relay-services-plan.md, "Verification").
//   - Revoking the only person who keeps a chat deletes its history and ends its notifications for everyone. (A web text alerts; a radio's text never does.)
//   - Services die in the middle of a history load: chat goes on, the app says so, and it recovers by itself. Meanwhile a radio that is
//     subscribed the whole time gets the live packets only, never a stored one.
//   - No Services address configured: chat works and there is no history, access or notification control at all.
// A is the admin, B a new identity. Same stubbed Web Push as 38 and 40.
import { execFileSync } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { open, sleep, ok, done, closeAll, identity, access, radio, radioKey, radioTry, openConversation, openAdmin, pushInit, pushesFor, resetOrigin, channelSpec, closeHistory, say, waitSynced, syncState, A_URL, B_URL, PROJECT, RUN } from './lib.mjs';
import { connect } from './keyless-radio.mjs';

const services = how => execFileSync(path.join(PROJECT, 'scripts', 'start-services.sh'), [how], { stdio: ['ignore', 'ignore', 'inherit'] });
const TAG = crypto.randomBytes(4).toString('hex'), KEYFILE = path.join(RUN, 'admin.key');
const channel = n => ({ name: `${n}${TAG.slice(0, 5)}`, key: crypto.randomBytes(32).toString('base64') });
const RV = channel('Rv'), LD = channel('Ld');
const on = c => ['--channel', `${c.name}:${c.key}`];
const AEP = `sa${TAG}`, BEP = `sb${TAG}`;
const config = c => ({ Name: c.name, Psk: c.key, PositionPrecision: 13, BroadcastPosition: false, PositionRequests: false, Notify: true });
const admin = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: fs.readFileSync(KEYFILE, 'utf8').trim() }));
const stage = (channels, identityJs) => `try { if (localStorage.getItem('staged41') !== '${TAG}') { localStorage.clear(); localStorage.setItem('staged41', '${TAG}'); ${identityJs}
  localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(channels.map(config)))}); localStorage.setItem('mesh_participating', '1'); } } catch {}`;
// Slow history pages, and a settings file without the Services address (window.name carries the choice over a reload).
const FETCH = `(() => { const real = window.fetch; window.__pages = 0; window.__pace = 0;
  window.fetch = async (input, init) => { const url = String(typeof input === 'string' || input instanceof URL ? input : input.url);
    if (url.includes('/history/page')) { if (window.__pace) await new Promise(r => setTimeout(r, window.__pace)); const r = await real(input, init); if (r.ok) window.__pages++; return r; }
    const r = await real(input, init);
    if (window.name !== 'no-services' || !/appsettings[^/]*\\.json/.test(url) || !r.ok) return r;
    const j = JSON.parse((await r.text()).replace(/^\\uFEFF/, '')); if (j.RelayServices) j.RelayServices.Url = '';
    return new Response(JSON.stringify(j), { status: 200, headers: { 'Content-Type': 'application/json' } }); }; })();`;
const initA = pushInit(AEP, { permission: 'granted' }) + stage([RV, LD], `localStorage.setItem('mesh_identity', ${admin});`) + FETCH;
const initB = pushInit(BEP, { permission: 'granted' }) + stage([RV], '');

const has = (p, t, ms = 20000) => p.waitFor(`[...document.querySelectorAll('.conv-text')].some(e => e.textContent === ${JSON.stringify(t)})`, ms);
const rowIs = (p, state, ms = 30000) => p.waitFor(`document.querySelector('[data-testid=notify-icon]')?.getAttribute('data-state') === ${JSON.stringify(state)}`, ms);
const rowState = p => p.ev(`document.querySelector('[data-testid=notify-icon]')?.getAttribute('data-state') ?? null`);
const openSettings = async p => { await p.ev(`document.querySelector('[data-testid=channel-settings-button]')?.click()`); await p.waitFor(`!!document.querySelector('[data-testid=notify-section]')`, 15000); await sleep(1000); };
async function pushes(name, n, ms = 20000) { const end = Date.now() + ms; let c = pushesFor(name); while (c < n && Date.now() < end) { await sleep(500); c = pushesFor(name); } return c; }
const allState = () => fs.readdirSync(path.join(RUN, 'state')).map(state).join('\n');
const state = file => { try { return fs.readFileSync(path.join(RUN, 'state', file), 'utf8'); } catch { return ''; } };
async function send(p, t) {
  await p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(t)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
  await p.waitFor(`document.querySelector('.conv-send')?.disabled === false`, 5000);
  await p.ev(`document.querySelector('.conv-send').click(); true`);
}

await closeAll();
const A = await open(A_URL, { seed: false, init: initA }), B = await open(B_URL, { seed: false, init: initB });
const b = await identity(B), admin41 = await identity(A);
await waitSynced(A, 60000); await waitSynced(B, 60000);

// ---- Revoke the only keeper ----
await openConversation(B, RV.name); await openSettings(B);
await rowIs(B, 'ask');
await B.ev(`document.querySelector('[data-testid=notify-action]').click()`);
await rowIs(B, 'pending', 20000);
await openAdmin(A);
const request = `[...document.querySelectorAll('.conn-request')].find(r => r.innerText.includes(${JSON.stringify(b.node)}))`;
await A.waitFor(`!!(${request})`, 20000);
await A.ev(`${request}?.querySelector('.btn-primary')?.click()`);
const enabled = await rowIs(B, 'on', 40000);
await openConversation(A, RV.name); await openSettings(A);
const member = await rowIs(A, 'on', 30000);
// Only a web app's text alerts (a signed one), and never its own sender: A writes and B is alerted, then B writes and A is.
await closeHistory(A); await say(A, `before revoke ${TAG}`);
const b1 = await pushes(BEP, 1), a0 = pushesFor(AEP);
await closeHistory(B); await say(B, `before revoke b ${TAG}`);
const a1 = await pushes(AEP, 1);
ok('SE.1 setup: B, approved, is the only one who keeps the chat; a web text notifies the other member, never its sender, A too (its switch was on before anyone enabled the chat, and it did not reload)', enabled && member && a0 === 0 && a1 === 1 && b1 === 1, JSON.stringify({ enabled, member, a0, a1, b1 }));
await openAdmin(A);
const revoke = `[...document.querySelectorAll('.conn-admin-row')].find(r => r.innerText.includes('!' + ${JSON.stringify(b.node.replace('!', ''))}))?.querySelector('.btn-outline-danger')`;
await A.waitFor(`!!(${revoke})`, 20000);
await A.ev(`(${revoke}).click(); true`); await sleep(800);
await A.ev(`[...document.querySelectorAll('[role=alertdialog] button, .app-modal button')].filter(x => x.textContent.trim() === 'Revoke').at(-1)?.click(); true`);
await openSettings(B); // B wrote a text in SE.1, so it is on the thread: its notification row is on the channel's page
await B.waitFor(`document.querySelector('[data-testid=notify-icon]')?.getAttribute('data-state') === 'ask'`, 30000);
const after = await rowState(B), accessB = await access(B);
ok('SE.2 revoked: B is Anonymous and its row offers "Ask the admin" again', after === 'ask' && accessB === 'Anonymous', JSON.stringify({ after, accessB }));
ok('SE.3 its keep is gone from what Services save, and no file of theirs holds the channel\'s key', !state('history.json').includes(RV.name) && !allState().includes(RV.key), '');
radio('text', 'canon', 'SE41', `after revoke ${TAG}`, ...on(RV));
await openConversation(B, RV.name); await say(B, `after revoke b ${TAG}`);
await sleep(6000);
const a2 = pushesFor(AEP), b2 = pushesFor(BEP);
ok('SE.4 the next texts, a radio\'s and a web app\'s, notify nobody (nothing keeps the chat any more)', a2 === a1 && b2 === b1, JSON.stringify({ a1, a2, b1, b2 }));
await openConversation(A, RV.name);
const liveRadio = await has(A, `after revoke ${TAG}`), liveWeb = await has(A, `after revoke b ${TAG}`);
const lastTexts = p => p.ev(`[...document.querySelectorAll('.conv-text')].slice(-3).map(e => e.textContent)`);
ok('SE.5 and still arrive live', liveRadio && liveWeb, JSON.stringify({ liveRadio, liveWeb, a: await lastTexts(A), b: await lastTexts(B), bTitle: await B.ev(`document.querySelector('.conv-header-title')?.innerText ?? null`) }));
const left = radioTry('webstream', '--channel', `${RV.name}:${RV.key}`, '--keyfile', KEYFILE).out;
ok('SE.6 the stored history was deleted', /\b0 packets/.test(left), left);

// ---- Services die in the middle of a load ----
const FILL = 2000;
const lease = radioTry('weblease', '--keyfile', KEYFILE, channelSpec(LD.name, LD.key));
radio('fill', 'canon', 'SE41', String(FILL), 'se', ...on(LD));
await sleep(2000);
const gateway = await connect(); await gateway.subscribe('msh/US/2/e/#'); await sleep(500);
await A.ev(`localStorage.removeItem('history_sync'); true`);
await A.close();
let A2 = await open(A_URL, { seed: false, init: initA + `; window.__pace = 1500;` });
const started = await A2.waitFor(`window.__pages >= 2`, 60000);
services('--stop');
const pages = await A2.ev(`window.__pages`);
const loadedAll = pages * 200 >= FILL;
await A2.tab('Connection');
const offline = await A2.waitFor(`document.body.innerText.includes('Relay Services offline')`, 60000);
ok('SE.7 Services killed in the middle of a load: the app says "Relay Services offline"', lease.code === 0 && started && !loadedAll && offline, JSON.stringify({ lease: lease.out, pages, offline }));
await openConversation(A2, LD.name);
radio('text', 'canon', 'SE41', `live meanwhile ${TAG}`, ...on(LD));
const liveOk = await has(A2, `live meanwhile ${TAG}`);
await send(A2, `sent meanwhile ${TAG}`);
const sentOk = await A2.waitFor(`[...document.querySelectorAll('.conv-bubble')].some(e => e.innerText.includes('sent meanwhile ${TAG}') && !e.querySelector('.conv-status.failed'))`, 15000);
ok('SE.8 chat goes on both ways', liveOk && sentOk, JSON.stringify({ liveOk, sentOk }));
await sleep(2000);
// Every stored packet came from the fake radio and its topic ends in that radio's node, so exactly one may be heard from it: the live text.
const topics = gateway.messages.map(m => m.topic).filter(t => t.includes(`/${LD.name}/`));
gateway.close();
const fromRadio = topics.filter(t => t.endsWith(radioKey('SE41').node)).length, fromApp = topics.filter(t => t.endsWith(admin41.node)).length;
ok('SE.9 RADIO SAFETY: a radio subscribed all along got one packet from the fake radio (the live text, none of its stored ones) and otherwise only what the app sent (its text, its NodeInfo)',
  fromRadio === 1 && fromApp >= 1 && fromApp <= 2 && topics.length === fromRadio + fromApp && pages >= 2, JSON.stringify({ fromRadio, fromApp, all: topics.length, pagesLoaded: pages }));
services('--wait');
await A2.tab('Connection');
const back = await A2.waitFor(`!document.body.innerText.includes('Relay Services offline')`, 120000);
ok('SE.10 Services back: the app recovers by itself, "Up to date"', back && await waitSynced(A2, 90000), JSON.stringify(await syncState(A2)));

// ---- The settings page while the name is being edited, and a tapped notification that starts the app ----
await openConversation(A2, LD.name); await openSettings(A2);
const type = v => A2.ev(`(()=>{const i=document.querySelector('[data-testid=channel-name]'); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(i, ${JSON.stringify(v)}); i.dispatchEvent(new Event('input',{bubbles:true})); return true})()`);
const notifyPart = () => A2.ev(`({ saveFirst: document.querySelector('[data-testid=notify-disabled]')?.textContent.trim() ?? null, anySwitch: !!document.querySelector('[data-testid=notify-switch], [data-testid=notify-action]') })`);
const before = await notifyPart();
await type(LD.name + 'x'); await sleep(800);
const editing = await notifyPart();
await type(LD.name); await sleep(800);
const restored = await notifyPart();
ok('SE.14 while a saved channel\'s name is being edited its notifications say "save first", with no switch that does nothing', !before.saveFirst && before.anySwitch && /^Save the channel/.test(editing.saveFirst ?? '') && !editing.anySwitch && !restored.saveFirst && restored.anySwitch, JSON.stringify({ before, editing, restored }));
await A2.close(); await sleep(1500);
A2 = await open(`${A_URL}#open=${encodeURIComponent('c:' + LD.name)}`, { seed: false, init: initA });
const opened = await A2.waitFor(`(document.querySelector('.conv-thread .conv-header-title')?.innerText ?? '').includes(${JSON.stringify(LD.name)})`, 20000);
ok('SE.15 a notification tapped while the app was closed starts it on that chat, and the link is gone from the address', opened && !(await A2.ev(`location.href`)).includes('open='), await A2.ev(`location.href`));

// ---- No Services address ----
await A2.ev(`window.name = 'no-services'; true`);
await A2.send('Page.reload'); await sleep(1500);
await A2.waitFor(`document.querySelector('.conn-glyph')?.title === 'Connected'`, 60000);
await A2.tab('Connection'); await sleep(1500);
const c = await A2.ev(`({ text: document.body.innerText, sync: !!document.querySelector('[data-testid=sync-row]'), groups: document.querySelectorAll('details[data-group=Access], details[data-group=History], details[data-group=Notifications]').length,
  admin: !!document.querySelector('[data-testid^=admin-]'), state: document.querySelector('[data-testid=services-status]')?.getAttribute('data-state'), reconnect: !!document.querySelector('[data-testid=services-reconnect]'), row: document.querySelector('details.pref-acc[data-group=ServicesConnection] summary .pref-icon i')?.className ?? '' })`);
ok('SE.11 no Services address: the Relay Services Connection details says "Not set up" (grey row icon, no Reconnect), and there is no access, history, notification, admin or sync part',
  /Connected/.test(c.text) && c.state === 'notsetup' && /Not set up/.test(c.text) && /conn-ic-off/.test(c.row) && !c.reconnect && c.groups === 0 && !c.sync && !c.admin && !/Server access/.test(c.text), JSON.stringify({ ...c, text: c.text.replace(/\n+/g, ' | ').slice(0, 300) }));
await openConversation(A2, LD.name);
const head = await A2.ev(`({ bell: !!document.querySelector('[data-testid=conv-bell]'), cloud: !!document.querySelector('.conv-thread .conv-pill .bi-cloud-slash, .conv-thread .conv-pill [class*=bi-cloud]'), title: document.querySelector('[data-testid=channel-settings-button]')?.title })`);
await A2.ev(`document.querySelector('[data-testid=channel-settings-button]').click()`); await A2.waitFor(`!!document.querySelector('[data-testid=channel-name]')`, 10000); await sleep(1000);
const page = await A2.ev(`({ history: !!document.querySelector('[data-testid=history-controls]'), notify: !!document.querySelector('[data-testid=notify-section]') })`);
ok('SE.12 the chat has no cloud or bell, and its settings no history or notifications', !head.bell && !head.cloud && !page.history && !page.notify, JSON.stringify({ head, page }));
await openConversation(A2, LD.name);
radio('text', 'canon', 'SE41', `no services ${TAG}`, ...on(LD));
ok('SE.13 chat works', await has(A2, `no services ${TAG}`));
await A2.ev(`window.name = ''; true`);
await resetOrigin(A2); await resetOrigin(B, { all: true });
await A2.close(); await B.close();
done();
