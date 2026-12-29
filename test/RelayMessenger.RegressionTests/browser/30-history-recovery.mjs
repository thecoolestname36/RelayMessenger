// HR: history sync when things do not go in order: a channel added while offline, history turned off in the middle of a large
// stream, a DM whose sender's key comes only after a reload, and a page that reconnected in the background. The admin approves the
// channels' history (tool), and the tool makes a history link of the two that the app adds later before the radios talk, so what
// was stored is the app's to load once it opens the link. The page's WebSocket and fetch are wrapped (window.__net) to go offline
// (the relay's socket and Relay Services both), to slow history pages down and to count the packets they carry (history is paged
// over HTTPS).
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { channelSpec, broadcastChannel, askApproval, answerAsAdmin, open, sleep, ok, done, closeAll, identity, radio, radioTry, radioKey, openConversation, waitSynced, syncState, A_URL, RUN } from './lib.mjs';

const TAG = crypto.randomBytes(3).toString('hex').slice(0, 5);
const KEYFILE = path.join(RUN, 'admin.key');
const channel = name => ({ name: `${name}${TAG}`, key: crypto.randomBytes(32).toString('base64') });
const OLD = channel('Ol'), BIG = channel('Bi'), BACK = channel('Bk');
const on = c => ['--channel', `${c.name}:${c.key}`];
const spec = c => channelSpec(c.name, c.key); // the tool proves membership of a channel from its PSK
/** The channel's link as this app makes them (a Meshtastic ChannelSet: psk, name, no position), with its number and the stamp that gives its history. */
const field = (tag, bytes) => Buffer.concat([Buffer.from([tag, bytes.length]), bytes]);
const linkOf = (c, number) => {
  const settings = Buffer.concat([field(0x12, Buffer.from(c.key, 'base64')), field(0x1a, Buffer.from(c.name)), field(0x3a, Buffer.from([0x08, 0]))]);
  return `${A_URL}#channel=${field(0x0a, settings).toString('base64url')}&number=${number}&history=${stampOf(c)}`;
};

const me = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: fs.readFileSync(KEYFILE, 'utf8').trim() }));
const chans = JSON.stringify([broadcastChannel('LongFast', 'AQ==', 0), broadcastChannel(BACK.name, BACK.key, 1)]);
const init = `try { if (localStorage.getItem('staged30') !== '${TAG}') { localStorage.setItem('staged30', '${TAG}'); localStorage.setItem('mesh_identity', ${me}); localStorage.setItem('mesh_channels', ${JSON.stringify(chans)}); localStorage.setItem('mesh_participating', '1'); localStorage.removeItem('history_sync'); localStorage.removeItem('mesh_held_dms'); } } catch {}
(() => {
  const Real = window.WebSocket, realFetch = window.fetch;
  const net = window.__net = { refuse: false, pace: 0, sockets: [], seen: [], pages: 0, synced: 0, visible: true };
  Object.defineProperty(document, 'visibilityState', { get: () => net.visible ? 'visible' : 'hidden' });
  Object.defineProperty(document, 'hidden', { get: () => !net.visible });
  net.show = v => { net.visible = v; document.dispatchEvent(new Event('visibilitychange')); };
  net.offline = () => { net.refuse = true; net.sockets.forEach(s => { if (s.readyState <= 1) s.close(); }); };
  // Every mesh packet: its topic, and whether it is streamed history (a page of Relay Services) or live (the relay's socket).
  const note = (topic, streamed, id) => net.seen.push([topic.split('msh/US/2/e/')[1] ?? topic, streamed, id]);
  // Offline = both the relay's socket and Relay Services refuse. A slow link (pace = ms per answer) delays every history page, so a
  // stream lasts long enough to be interrupted; the packets of each page are counted as they arrive.
  window.fetch = async (input, init) => {
    const url = String(typeof input === 'string' || input instanceof URL ? input : input.url);
    const services = url.includes(':5100/');
    if (services && net.refuse) throw new TypeError('Failed to fetch');
    const page = services && url.includes('/history/page');
    if (page && net.pace) await new Promise(r => setTimeout(r, net.pace));
    const response = await realFetch(input, init);
    if (services && url.includes('/history/sync') && response.ok) net.synced = Date.now();
    if (page && response.ok) { net.pages++; try { for (const p of (await response.clone().json()).packets ?? []) note(p.topic, true, JSON.stringify(p)); } catch { } }
    return response;
  };
  window.WebSocket = class extends Real {
    constructor(url, protocols) {
      const relay = String(url).includes(':5000/msh'), services = String(url).includes(':5100/');
      super((relay || services) && net.refuse ? 'ws://127.0.0.1:1/msh' : url, protocols);
      if (!relay && !services) return;
      net.sockets.push(this);
      if (relay) this.addEventListener('message', e => { for (const part of new TextDecoder('latin1').decode(e.data).split('msh/US/2/e/').slice(1)) net.seen.push([part.slice(0, 40), false]); });
    }
  };
})();`;
const opts = { seed: false, init };
const UP = `['Connected','Loading history'].includes(document.querySelector('.conn-glyph')?.title)`;
const net = (p, js) => p.ev(`(window.__net.${js}, true)`);
/** How many packets on a channel this page got (history pages only, or live ones too). */
const seen = (p, c, streamed = true) => p.ev(`window.__net.seen.filter(([t, r]) => t.startsWith(${JSON.stringify(c.name + '/')}) && (r || ${!streamed})).length`);
/** Which packets on a channel this page got from history pages, each once however often it was loaded. */
const loaded = (p, c) => p.ev(`[...new Set(window.__net.seen.filter(([t, r]) => r && t.startsWith(${JSON.stringify(c.name + '/')})).map(x => x[2]))]`);
const setValue = (p, sel, v) => p.ev(`(()=>{const i=document.querySelector(${JSON.stringify(sel)}); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(i, ${JSON.stringify(v)}); i.dispatchEvent(new Event('input',{bubbles:true})); return true})()`);
// Joined by its link, so the channel has a number and its Broadcast side (what radios write) is loaded.
async function addChannel(p, c, number) {
  await p.tab('Conversations');
  await p.ev(`document.querySelector('.conv-thread .conv-back')?.click(); true`); await sleep(300);
  await p.ev(`document.querySelector('[data-testid=conv-join-link]').click(); true`);
  await p.waitFor(`!!document.querySelector('[data-testid=import-dialog] textarea')`, 5000);
  await p.ev(`(()=>{const i=document.querySelector('[data-testid=import-dialog] textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,'value').set.call(i, ${JSON.stringify(linkOf(c, number))}); i.dispatchEvent(new Event('input',{bubbles:true})); return true})()`);
  await sleep(300);
  await p.clickExact('[data-testid=import-dialog] button', 'Continue');
  await p.waitFor(`document.querySelector('.conv-thread .conv-header-title')?.textContent.includes(${JSON.stringify(c.name)})`, 10000); await sleep(1000);
}
const thread = p => p.ev(`[...document.querySelectorAll('.conv-messages .conv-text')].map(e => e.textContent)`);
const unread = (p, t) => p.ev(`[...document.querySelectorAll('.conv-card')].find(c => c.innerText.includes(${JSON.stringify(t)}))?.querySelector('.conv-badge')?.textContent.trim() ?? ''`);
const showList = async p => { await p.tab('Conversations'); await p.ev(`document.querySelector('.conv-thread .conv-back')?.click(); true`); await sleep(500); };

await closeAll();
// Approved in advance by the admin: stored from here on, and the links begin here.
const approved = [OLD, BIG, BACK].map(c => askApproval('history', spec(c)));
const links = [OLD, BIG].map(c => radioTry('weblink', `${c.name}:${c.key}`)); // by somebody else in the channel
const stampOf = c => links[c === OLD ? 0 : 1].out.replace(/^stamp /, '');
for (const n of [1, 2, 3]) radio('text', 'canon', 'HR30', `older ${n}`, ...on(OLD));
const FILL = 5000;
radio('fill', 'canon', 'HR30', String(FILL), 'big', ...on(BIG));
let A = await open(A_URL, opts);
const admin = await identity(A);
const ready = await waitSynced(A, 60000);
radio('nodeinfo', 'canon', 'HR30', 'Hr Thirty', ...on(BACK)); // known, so the app does not ask it on the air who it is
ok('HR.0 setup: the three channels are approved for history, two have a link that gives it, and the app is up to date', approved.every(a => a.out.startsWith('approved')) && links.every(l => /^stamp [\w-]{32}$/.test(l.out)) && ready, JSON.stringify([approved, links]));

// ---- A channel added while offline ----
await net(A, 'offline()');
await A.waitFor(`!(${UP})`, 15000);
await addChannel(A, OLD, 2);
const added = await A.ev(`JSON.parse(localStorage.getItem('mesh_channels')).some(c => c.Name === '${OLD.name}')`);
await net(A, 'refuse = false'); await net(A, 'show(true)');
await A.waitFor(UP, 45000);
let synced = await waitSynced(A, 60000);
await showList(A);
const badge = await unread(A, OLD.name);
await openConversation(A, OLD.name);
let t = await thread(A);
ok('HR.1 a channel added while offline by a link with history gets it once connected, already read', added && synced && [1, 2, 3].every(n => t.includes(`older ${n}`)) && badge === '', JSON.stringify({ added, synced, t, badge }));

// ---- An admin turns the history off in the middle of a stream that is the only one ----
await net(A, 'pace = 1000'); // each history page takes a second (the thread's open waits up to 10 s for its stream)
await addChannel(A, BIG, 3);
const running = await A.waitFor(`window.__net.seen.filter(([t, r]) => r && t.startsWith('${BIG.name}/')).length >= 200`, 30000);
const loading = (await seen(A, BIG)) < FILL;
const off = answerAsAdmin('history', spec(BIG), 'withdraw');
await sleep(4000); // the stop, and the page already asked for
await net(A, 'pace = 0'); await sleep(2000); // and everything already on its way
const atStop = await seen(A, BIG);
await sleep(5000);
const later = await seen(A, BIG);
ok('HR.2 an admin turns the history off while only that channel loads: the rest of it is gone from the server, so no more of it comes', running && loading && off.code === 0 && later === atStop && atStop < FILL, JSON.stringify({ running, loading, off, atStop, later, of: FILL }));
ok('HR.2b the sync is up to date then', await waitSynced(A, 30000), JSON.stringify(await syncState(A)));

// ---- A DM held for its sender's key, across a reload ----
const stranger = radioKey(`HR-${TAG}`);
radio('dm', 'canon', `HR-${TAG}`, admin.node.slice(1), admin.pub, `held dm ${TAG}`); // nobody asks for this DM's history: it is not stored
const held = await A.waitFor(`JSON.parse(localStorage.getItem('mesh_held_dms') || '[]').length === 1`, 10000);
const shownEarly = await A.ev(`document.body.innerText.includes('held dm ${TAG}')`);
await A.send('Page.reload'); await sleep(1000);
await A.waitFor(UP, 60000); await waitSynced(A, 60000);
radio('nodeinfo', 'canon', `HR-${TAG}`, 'Late Larry');
await showList(A);
const dm = await A.waitFor(`[...document.querySelectorAll('.conv-card')].some(c => c.innerText.includes('Late Larry') && c.innerText.includes('held dm ${TAG}'))`, 15000);
ok('HR.3 a DM that waits for its sender\'s key survives a reload and shows when the key arrives', held && !shownEarly && dm, JSON.stringify({ held, shownEarly, dm, from: stranger.node }));

// ---- A page that reconnected in the background ----
await waitSynced(A, 30000);
await net(A, 'offline()'); await A.waitFor(`!(${UP})`, 15000);
// What it has already, it may load again: each loading begins a minute early, which may reach back to this channel's NodeInfo of the setup.
const had = await loaded(A, BACK);
radio('text', 'canon', 'HR30', 'while away', ...on(BACK));
await net(A, 'show(false)');
await net(A, 'synced = 0'); await net(A, 'refuse = false'); await A.ev(`window.dispatchEvent(new Event('online')); true`);
const up = await A.waitFor(UP, 45000);
// The loading reaches 60 s into the live time, counted from the last history sync: Services may answer after the relay does, and
// the hub coming back syncs once more.
const quietFor66s = await A.waitFor(`window.__net.synced > 0 && Date.now() - window.__net.synced > 66000`, 180000);
for (const n of [1, 2, 3]) radio('text', 'canon', 'HR30', `live hidden ${n}`, ...on(BACK));
await sleep(1500);
const live = await seen(A, BACK, false);
const none = (await loaded(A, BACK)).filter(x => !had.includes(x)).length;
await net(A, 'show(true)');
await sleep(1500);
synced = await waitSynced(A, 60000);
const streamed = (await loaded(A, BACK)).filter(x => !had.includes(x)).length - none;
await openConversation(A, BACK.name);
t = await thread(A);
ok('HR.4 shown again, a page that reconnected while hidden loads only what it missed, not what arrived live meanwhile',
  up && quietFor66s && synced && live >= 3 && none === 0 && streamed === 1 && ['while away', 'live hidden 1', 'live hidden 2', 'live hidden 3'].every(x => t.filter(y => y === x).length === 1), JSON.stringify({ up, quietFor66s, synced, live, none, streamed, t }));
await A.close();
done();
