// Shared helpers for the regression scripts: drive headless Chromium over the DevTools protocol, run the fake radio,
// and record PASS/FAIL lines. Configuration (all optional): CDP_PORT (9333), A_URL (http://localhost:5001/, the admin
// browser), B_URL (http://127.0.0.1:5001/, a second user: another origin, so its own identity), REG_RUN (../run),
// RELAY_PORT (5000), SERVICES_PORT (5100); RADIO_HOST and RELAY_WS (Program.cs) must then name the same relay.
import { execFile, execFileSync, spawn } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
export const PROJECT = path.resolve(here, '..');
export const REPO = path.resolve(PROJECT, '..', '..');
export const RUN = process.env.REG_RUN ?? path.join(PROJECT, 'run');
export const CDP = `http://127.0.0.1:${process.env.CDP_PORT ?? 9333}`;
export const A_URL = process.env.A_URL ?? 'http://localhost:5001/';
export const B_URL = process.env.B_URL ?? 'http://127.0.0.1:5001/';
// The client always asks for the relay on port 5000 and for Relay Services on port 5100 (its development settings). A stack whose
// relay or Services are on other ports (run-all.sh runs several side by side) has its pages sent there at the socket and the HTTP
// request itself (WebSocket, fetch, XMLHttpRequest), so the app and the scripts' own wrappers see 5000 and 5100.
export const RELAY_PORT = process.env.RELAY_PORT ?? '5000';
export const SERVICES_PORT = process.env.SERVICES_PORT ?? '5100';
/** Whether this stack's relay has Relay Services registered (start-stack.sh --registered): a web app's Broadcast then needs an admin's approval. */
export const REGISTERED = fs.existsSync(path.join(RUN, 'asks-for-approval'));
const TO_STACK = `(() => {
  const re = u => String(u).replace(':5000/', ':${RELAY_PORT}/').replace(':5100/', ':${SERVICES_PORT}/');
  const Real = window.WebSocket; window.WebSocket = class extends Real { constructor(url, protocols) { super(re(url), protocols); } };
  const f = window.fetch; window.fetch = (input, init) => f(typeof input === 'string' || input instanceof URL ? re(input) : new Request(re(input.url), input), init);
  const o = XMLHttpRequest.prototype.open; XMLHttpRequest.prototype.open = function (m, url, ...rest) { return o.call(this, m, re(url), ...rest); };
})();`;
export const sleep = ms => new Promise(r => setTimeout(r, ms));

let failures = 0;
/** Records one check. Every line also goes to run/results.log, which run-all.sh summarises. */
export function ok(id, pass, detail = '') {
  const line = `${pass ? 'PASS' : 'FAIL'}  ${id}${detail ? '  — ' + String(detail).replace(/\s*\n\s*/g, ' | ') : ''}`;
  console.log(line);
  fs.mkdirSync(RUN, { recursive: true });
  fs.appendFileSync(path.join(RUN, 'results.log'), line + '\n');
  if (!pass) failures++;
}
/** Ends a script: exit code 1 when any check failed. */
export function done() { process.exit(failures ? 1 : 0); }

/** A channel as the app saves it (`mesh_channels`), sending Direct, without a number: `more` adds or changes fields (PositionPrecision, BroadcastPosition, Notify, ...). */
export const directChannel = (Name, Psk, more = {}) => ({ Name, Psk, PositionPrecision: 13, Mode: 1, ...more });
/** The same on Broadcast with a number: what is sent there goes on msh/, on a registered stack once it is approved. */
export const broadcastChannel = (Name, Psk, Number, more = {}) => ({ Name, Psk, PositionPrecision: 13, Mode: 0, Number, ...more });
/** The channel most scripts start with: LongFast on the default key, number 0, on Broadcast, sharing the position. */
export const LONGFAST = broadcastChannel('LongFast', 'AQ==', 0, { BroadcastPosition: true, PositionRequests: true });
/** The init script that gives a browser without saved channels these ones before the app starts. `always`: also over saved ones. */
export const channelsInit = (channels, { always = false } = {}) =>
  `try { if (${always} || !localStorage.getItem('mesh_channels')) localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(channels))}); } catch {}`;

/**
 * Opens a new tab (phone-sized) and waits until the app has rendered its tabs. With { app: false } it also accepts the
 * "open in another tab" screen (only one tab per origin runs the app; see 06-tabs.mjs).
 *
 * A browser with no saved channels starts, as the app does, with "Default" on the default key, on Direct and position off.
 * Most checks are about a channel with radios in it, so by default a tab with no saved channels is given LONGFAST (on Broadcast)
 * before the app starts. { seed: false } leaves the app's own start alone; channelsInit([...]) as `init` stages others.
 * { init: '<js>' } runs a script before the app starts (after the seed), e.g. to stage localStorage the app reads at load.
 * { geo: { latitude, longitude } } allows location for the tab's origin and gives the tab that fix before the app starts
 * (the app reads the permission at load, and a DevTools position override belongs to the tab).
 * { context: true } opens the tab in a browser context of its own (own storage, own identity) on the same origin: a third web client that
 * the relay's allowed origins (localhost:5001 and 127.0.0.1:5001) still accept. Closing the tab disposes the context.
 */
export async function open(url, { app = true, seed = true, init = '', geo = null, context = false } = {}) {
  const made = context ? await newContext() : null;
  const t = made ? made.target : await (await fetch(`${CDP}/json/new?about:blank`, { method: 'PUT' })).json();
  const ws = new WebSocket(t.webSocketDebuggerUrl);
  let id = 0; const pending = {}; const listeners = {};
  const send = (method, params = {}) => new Promise(r => { const i = ++id; pending[i] = r; ws.send(JSON.stringify({ id: i, method, params })); });
  ws.onmessage = e => { const m = JSON.parse(e.data); if (m.id && pending[m.id]) pending[m.id](m.result ?? m.error); else if (m.method) for (const f of listeners[m.method] ?? []) f(m.params); };
  await new Promise(r => ws.onopen = r);
  await send('Emulation.setDeviceMetricsOverride', { width: 412, height: 892, deviceScaleFactor: 1, mobile: true });
  const moved = RELAY_PORT !== '5000' || SERVICES_PORT !== '5100';
  if (seed || init || moved) await send('Page.enable');
  if (moved) await send('Page.addScriptToEvaluateOnNewDocument', { source: TO_STACK }); // first: the scripts' wrappers go around it
  if (seed) await send('Page.addScriptToEvaluateOnNewDocument', { source: channelsInit([LONGFAST]) });
  if (init) await send('Page.addScriptToEvaluateOnNewDocument', { source: init });
  if (geo) {
    await send('Browser.grantPermissions', { origin: new URL(url).origin, permissions: ['geolocation'] });
    await send('Emulation.setGeolocationOverride', { latitude: geo.latitude, longitude: geo.longitude, accuracy: 10 });
  }
  await send('Page.navigate', { url });
  await send('Page.bringToFront'); // a tab made from about:blank is not focused otherwise (the clipboard and focus checks need it)
  const ev = async x => (await send('Runtime.evaluate', { expression: x, returnByValue: true, awaitPromise: true }))?.result?.value;
  const page = {
    ev,
    /** A raw DevTools call on this tab (e.g. Browser.setPermission, Emulation.setGeolocationOverride). */
    send,
    /** Subscribes to a DevTools event (e.g. 'Fetch.requestPaused'). */
    on: (method, f) => { (listeners[method] ??= []).push(f); },
    /** Visible text. Collapsed sections are not in it: use all() for those. */
    text: () => ev('document.body.innerText'),
    all: () => ev('document.body.textContent'),
    tab: async name => { await ev(`[...document.querySelectorAll('.app-tab')].find(b=>b.textContent.includes(${JSON.stringify(name)}))?.click()`); await sleep(1200); },
    clickText: (sel, t) => ev(`(()=>{const b=[...document.querySelectorAll(${JSON.stringify(sel)})].find(x=>x.textContent.trim().includes(${JSON.stringify(t)})); if(b){b.click(); return true} return false})()`),
    clickExact: (sel, t) => ev(`(()=>{const b=[...document.querySelectorAll(${JSON.stringify(sel)})].find(x=>x.textContent.trim()===${JSON.stringify(t)}); if(b){b.click(); return true} return false})()`),
    waitFor: async (expr, ms = 30000) => { const end = Date.now() + ms; while (Date.now() < end) { if (await ev(expr)) return true; await sleep(250); } return false; },
    close: () => made ? made.dispose() : fetch(`${CDP}/json/close/${t.id}`),
    /** "app" (this tab runs the app), "elsewhere" (the one-active-tab screen) or "" (neither yet). */
    state: () => ev(`document.querySelector('.app-tab') ? 'app' : document.querySelector('[data-testid=tab-elsewhere]') ? 'elsewhere' : ''`),
  };
  if (url === 'about:blank') return page; // the script goes elsewhere from here
  if (!app) { await page.waitFor(`document.querySelector('.app-tab, [data-testid=tab-elsewhere]') !== null`, 60000); await sleep(1000); return page; }
  await page.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000);
  await sleep(5000); // connect, identity check and first NodeInfo
  return page;
}

/** A browser context (own cookies and storage) with one blank tab: { target (as /json/new gives it), dispose() }. */
async function newContext() {
  const { webSocketDebuggerUrl } = await (await fetch(`${CDP}/json/version`)).json();
  const ws = new WebSocket(webSocketDebuggerUrl);
  await new Promise(r => ws.onopen = r);
  let id = 0; const pending = {};
  ws.onmessage = e => { const m = JSON.parse(e.data); if (m.id && pending[m.id]) pending[m.id](m.result ?? m.error); };
  const send = (method, params = {}) => new Promise(r => { const i = ++id; pending[i] = r; ws.send(JSON.stringify({ id: i, method, params })); });
  const { browserContextId } = await send('Target.createBrowserContext');
  const { targetId } = await send('Target.createTarget', { url: 'about:blank', browserContextId });
  return {
    target: { id: targetId, webSocketDebuggerUrl: `${CDP.replace('http', 'ws')}/devtools/page/${targetId}` },
    dispose: async () => { await send('Target.closeTarget', { targetId }); await send('Target.disposeBrowserContext', { browserContextId }); ws.close(); },
  };
}

/** The minimal MapLibre style the map tests serve for the map's style URLs: version 8, one background layer. */
export const stubStyle = background => JSON.stringify({ version: 8, name: 'stub', sources: {}, layers: [{ id: 'background', type: 'background', paint: { 'background-color': background } }] });

/**
 * Keeps a tab off the internet. Every request that is not to this machine is intercepted (DevTools Fetch domain): the
 * style URLs on tiles.openfreemap.org get a minimal style (the light and dark ones differ in their background colour),
 * anything else on that host a 404, any other outside host is refused. Returns { external } with every outside URL
 * asked for, so a script can show that nothing left the machine.
 */
export async function stubMapHost(p, { light = '#e8e0d0', dark = '#101820' } = {}) {
  const external = [];
  const local = u => /^(https?|wss?):\/\/(localhost|127\.0\.0\.1|\[::1\])(:|\/|$)/.test(u) || /^(data|blob|about|chrome|devtools):/.test(u);
  const styles = { '/styles/liberty': light, '/styles/dark': dark };
  p.on('Fetch.requestPaused', async ({ requestId, request }) => {
    if (local(request.url)) return p.send('Fetch.continueRequest', { requestId });
    external.push(request.url);
    const url = new URL(request.url);
    const cors = [{ name: 'Access-Control-Allow-Origin', value: '*' }];
    if (url.hostname === 'tiles.openfreemap.org') {
      const bg = styles[url.pathname];
      if (bg) return p.send('Fetch.fulfillRequest', { requestId, responseCode: 200, responseHeaders: [...cors, { name: 'Content-Type', value: 'application/json' }], body: Buffer.from(stubStyle(bg)).toString('base64') });
      return p.send('Fetch.fulfillRequest', { requestId, responseCode: 404, responseHeaders: cors, body: '' });
    }
    return p.send('Fetch.failRequest', { requestId, errorReason: 'BlockedByClient' });
  });
  await p.send('Fetch.enable', { patterns: [{ urlPattern: '*' }] });
  return { external };
}

/**
 * Makes the tab record the URL of every resource it loads from now on (window.__res), then reloads it. The page's own
 * resource timing buffer holds only 250 entries, fewer than the app's files; an observer is not limited that way.
 */
export async function watchResources(p) {
  await p.send('Page.enable');
  await p.send('Page.addScriptToEvaluateOnNewDocument', { source: `window.__res = []; new PerformanceObserver(l => l.getEntries().forEach(e => window.__res.push(e.name))).observe({ type: 'resource' });` });
  await p.send('Page.reload');
  await p.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000);
  await sleep(5000);
  return () => p.ev(`window.__res`);
}

/** Closes every tab, so no session from an earlier script stays connected with an old identity. */
export async function closeAll() {
  for (const t of (await (await fetch(`${CDP}/json`)).json()).filter(t => t.type === 'page')) await fetch(`${CDP}/json/close/${t.id}`);
  await sleep(500);
}

export function crc32(buf) {
  let c = 0xFFFFFFFF;
  for (const b of buf) { c ^= b; for (let k = 0; k < 8; k++) c = (c & 1) ? (c >>> 1) ^ 0xEDB88320 : c >>> 1; }
  return (~c) >>> 0;
}
/** The node a public key (base64) belongs to, as firmware 2.8 and our client derive it. */
export const nodeOfKey = b64 => '!' + crc32(Buffer.from(b64, 'base64')).toString(16).padStart(8, '0');

const xorOf = b => [...b].reduce((a, x) => a ^ x, 0);
/** The expanded PSK of a base64 text: a one-byte shorthand ('AQ==' is the default key), 16 or 32 bytes, or none ('AA==' or empty: no encryption, an empty buffer). */
function expandPsk(pskBase64) {
  let key = Buffer.from(pskBase64, 'base64');
  if (key.length === 1 && key[0] !== 0) { const k = Buffer.from('d4f1bb3a20290759f0bcffabcf4e6901', 'hex'); k[15] = (k[15] + key[0] - 1) & 255; key = k; }
  if (key.length === 1) key = Buffer.alloc(0);
  if (key.length !== 16 && key.length !== 32 && key.length !== 0) throw new Error('a channel needs a 16 or 32 byte key (or an empty one: no encryption)');
  return key;
}
/** The public half (32 bytes) of the Ed25519 key with this seed. */
function ed25519Public(seed) {
  const priv = crypto.createPrivateKey({ key: Buffer.concat([Buffer.from('302e020100300506032b657004220420', 'hex'), seed]), format: 'der', type: 'pkcs8' });
  return crypto.createPublicKey(priv).export({ format: 'der', type: 'spki' }).subarray(-32);
}
const hkdf = (input, info) => Buffer.from(crypto.hkdfSync('sha256', input, Buffer.alloc(0), info, 32));
/** The public signing key (hex) of a channel's Broadcast side: Ed25519 from HKDF-SHA256(expanded PSK, no salt, "relaymessenger/channel-sign/v1"); 64 zeros for a keyless channel. */
export function channelKeyId(pskBase64) {
  const psk = expandPsk(pskBase64);
  if (psk.length === 0) return '0'.repeat(64);
  return ed25519Public(hkdf(psk, 'relaymessenger/channel-sign/v1')).toString('hex');
}
/**
 * The id of a channel's Broadcast side (`ch:{hash}:{public signing key}:{name}`): hash = xor(name) ^ xor(expanded key). A key of
 * 16 or 32 bytes, a one-byte shorthand ('AQ==' is the default key) or none ('AA==' or empty: keyless, the key part is 64 zeros).
 */
export function channelConversation(name, pskBase64) {
  return `ch:${xorOf(Buffer.from(name, 'utf8')) ^ xorOf(expandPsk(pskBase64))}:${channelKeyId(pskBase64)}:${name}`;
}
/**
 * The id of a channel's Direct side (`dc:{channel id}`): the public half of the signing key made from the channel's name and key
 * (docs/conversation-modes-plan.md §5.2), for a channel with no key too.
 */
export function directConversation(name, pskBase64) {
  const secret = hkdf(expandPsk(pskBase64), 'relaymessenger/channel-secret/v1' + name);
  return `dc:${ed25519Public(hkdf(secret, 'relaymessenger/direct-channel-sign/v1')).toString('hex')}`;
}
/** The tool's name for a channel it must prove membership of (`webask`, `webanswer`, `webstatus`): it makes the certificates of both sides from the PSK. */
export const channelSpec = (name, pskBase64) => `channel:${name}:${pskBase64}`;
/** The id of the direct messages between two web identities, by their public keys (base64): `dm:{keyLo}:{keyHi}`, 64 lower-case hex each, the lower first. */
export function dmConversation(keyA, keyB) {
  const [lo, hi] = [Buffer.from(keyA, 'base64').toString('hex'), Buffer.from(keyB, 'base64').toString('hex')].sort((x, y) => (x < y ? -1 : x > y ? 1 : 0));
  return `dm:${lo}:${hi}`;
}

// The built program itself: `dotnet run` takes 0.7 s longer for every packet.
const RADIO = path.join(PROJECT, 'bin', 'Debug', 'net10.0', 'RelayMessenger.RegressionTests.dll');
/** Runs the fake radio (Program.cs); returns its output line. */
export function radio(...args) {
  return execFileSync('dotnet', [RADIO, ...args], { encoding: 'utf8' }).trim().split('\n').pop();
}
/** Runs many fake radio commands (arrays of arguments), several at a time, one process each. */
export async function radios(jobs, parallel = 8) {
  let next = 0;
  const run = args => new Promise((resolve, reject) => execFile('dotnet', [RADIO, ...args], { encoding: 'utf8' }, e => e ? reject(e) : resolve()));
  await Promise.all(Array.from({ length: parallel }, async () => { while (next < jobs.length) await run(jobs[next++]); }));
}
/** Like radio(), but a non-zero exit (the fake radio exits 3 when --await heard no reply) is returned, not thrown: { code, out }. */
export function radioTry(...args) {
  try { return { code: 0, out: radio(...args) }; }
  catch (e) { return { code: e.status ?? 1, out: String(e.stdout ?? '').trim().split('\n').pop() }; }
}
/** Like radio(), without waiting: resolves to all output lines (also when it exits 3), so the page can be driven meanwhile. */
export const radioAsync = (...args) => new Promise(resolve => execFile('dotnet', [RADIO, ...args], { encoding: 'utf8' }, (e, out) => resolve(String(out).trim().split('\n'))));
/**
 * Starts the tool's answering radio (`dmwait <from> <seed> <peerPubKey> <ack|nokey|silent>[,...] --await <s>`, Program.cs) and returns { ready, done }:
 * `ready` resolves once it is subscribed (a DM sent before would not be heard), `done` to every line it printed when its time is up (the last one is
 * "N dms, N acks, N nodeinfos").
 */
export const radioListen = (...args) => listening('dmwait', ...args);
/**
 * Starts a web session that holds a Direct channel (`weblisten --channel`) for `seconds`, as radioListen() does a radio: `done` resolves to
 * its lines, a "got <kind> from <key> id N ..." for each message and at the end "N messages, N packets". `keyfile`: the session's identity.
 */
export const channelListen = (name, pskBase64, seconds, keyfile = null) =>
  listening('weblisten', '--channel', `${name}:${pskBase64}`, '--seconds', String(seconds), ...(keyfile ? ['--keyfile', keyfile] : []));
/** A tool command that prints "listening" once it is subscribed: { ready, done (every line, when it ends) }. */
function listening(...args) {
  const child = spawn('dotnet', [RADIO, ...args], { stdio: ['ignore', 'pipe', 'inherit'] });
  let out = '', listening;
  const ready = new Promise(r => { listening = r; });
  child.stdout.setEncoding('utf8');
  child.stdout.on('data', d => { out += d; if (out.includes('listening')) listening(); });
  const done = new Promise(r => child.on('close', () => { listening(); r(out.trim().split('\n')); }));
  return { ready, done };
}
export const radioKey = seed => { const [pub, node] = radio('key', seed).split(' '); return { pub, node }; };

/** The tab's own identity: Node ID and public key as Settings shows them, and the saved form. */
export async function identity(p) {
  await p.tab('Settings');
  const t = await p.all(); // the accordions start collapsed: read their text too
  return {
    node: (t.match(/Node ID\s*(![0-9a-f]{8})/) || [])[1],
    pub: await p.ev(`document.querySelector('code.pref-key')?.textContent.trim()`),
    stored: JSON.parse(await p.ev(`localStorage.getItem('mesh_identity')`) || 'null'),
  };
}
/** "Admin" or "Anonymous", from the Connection tab's Approvals group (read collapsed too); undefined when Relay Services say nothing. */
export async function access(p) {
  await p.tab('Connection'); await sleep(500);
  const t = await p.ev(`document.querySelector('[data-testid=approvals]')?.textContent ?? ''`);
  return /You are an admin/.test(t) ? 'Admin' : /What needs approval/.test(t) ? 'Anonymous' : undefined;
}
/** Draws the whole Nodes list (the open tab shows 12 cards at first, more as its end comes into view). */
export async function drawAllNodes(p) {
  for (let i = 0; i < 60 && await p.ev(`(()=>{const m=document.querySelector('[data-testid=nodes-more]'); m?.scrollIntoView({ block: 'end' }); return !!m})()`); i++) await sleep(150);
  await p.ev(`(document.querySelector('.node-card')?.scrollIntoView({ block: 'center' }), true)`);
}
/**
 * Scrolls the open thread to its top until this many messages are drawn. It draws 40 at first (HistoryNotice.ThreadPage), and as many more of what is in
 * memory each time its top is reached.
 */
export async function drawAllMessages(p, want) {
  const count = `document.querySelectorAll('.conv-messages .conv-bubble').length`;
  for (let had = -1, now = await p.ev(count); now < want && now !== had;) {
    had = now;
    await p.ev(`(() => { const b = document.querySelector('.conv-messages'); b.scrollTop = -b.scrollHeight; return true; })()`);
    await p.waitFor(`${count} > ${had}`, 4000);
    now = await p.ev(count);
  }
}
/** The Nodes list, one line per card. */
export async function nodeCards(p) {
  await p.tab('Conversations'); await p.tab('Nodes');
  await drawAllNodes(p);
  return (await p.ev(`[...document.querySelectorAll('.node-card')].map(c=>c.innerText.replace(/\\n/g,' | ')).join('\\n')`)) || '';
}
/**
 * Opens a conversation card whose text includes t; returns the page text. Opening fetches nothing (the history stream
 * fills a thread from above), so this waits until the thread is there and its "Loading earlier messages…" row has gone
 * (at most 10 s: a large hole keeps streaming), then returns the text.
 */
export async function openConversation(p, t) {
  await p.tab('Conversations');
  await p.ev(`[...document.querySelectorAll('.conv-card')].find(c=>c.innerText.includes(${JSON.stringify(t)}))?.click()`);
  await p.waitFor(`!!document.querySelector('.conv-thread .conv-composer')`, 10000);
  await p.waitFor(`!document.querySelector('[data-testid=conv-loading-earlier]')`, 10000);
  await sleep(1500);
  return p.text();
}
/**
 * Opens the open thread's settings page (the header's pill: a channel's editor or a direct message's page) and waits until
 * its History section shows a status (HistorySync's, which the relay pushes for every conversation in the sync set), so
 * not "Unknown (offline)". The wait gives up after 15 s if the relay never answers.
 */
export async function openHistory(p) {
  await p.ev(`document.querySelector('[data-testid=channel-settings-button], [data-testid=direct-settings-button]')?.click()`);
  await p.waitFor(`(()=>{const t=document.querySelector('[data-testid=history-status]')?.textContent.trim(); return !!t && !/Unknown/.test(t)})()`, 15000);
  await sleep(500);
}
/** Back from the settings page to the thread it was opened from (the thread opens again). */
export async function closeHistory(p) {
  await p.ev(`document.querySelector('.pref-page-head .pref-back')?.click()`);
  await p.waitFor(`!!document.querySelector('.conv-thread .conv-composer')`, 10000);
  await sleep(500);
}
/**
 * What the History row of the open settings page shows: its words, the approval ('approved', 'pending', 'denied', 'none', ...) and the label of the
 * button that asks (null: none), whether anything on it is a switch (there is none: history is the conversation's), whether a request can be cancelled and a message's history
 * ended, the confirm step's words, the error and the privacy warning.
 */
export const historyState = p => p.ev(`(()=>{
  const q = s => document.querySelector('[data-testid=' + s + ']');
  return {
    status: q('history-status')?.textContent.trim() ?? null, offline: !!q('history-offline'),
    approval: q('history-approval')?.dataset.state ?? null, ask: q('history-ask')?.textContent.trim() ?? null,
    hasSwitch: !!q('history-controls')?.querySelector('input'),
    canCancel: !!q('history-cancel'), canEnd: !!q('history-end'),
    confirm: (q('history-ask-confirm') ?? q('history-end-confirm'))?.innerText.trim() ?? null,
    error: q('history-error')?.textContent.trim() ?? null, warning: q('history-warning')?.textContent.trim() ?? null,
  };
})()`);
/** The thread header pill's cloud (a channel's or a direct message's): its icon, whether it is the green "stored" one, and the pill's label (null when no thread pill is shown). */
export const pillCloud = p => p.ev(`(()=>{
  const b = document.querySelector('.conv-thread [data-testid=channel-settings-button], .conv-thread [data-testid=direct-settings-button]');
  const c = b?.querySelector('.channel-history-cloud');
  return b ? { icon: c?.className ?? '', stored: c?.classList.contains('stored') ?? false, label: b.getAttribute('aria-label') } : null;
})()`);
/** The computed colour of the app's accent (green) as rgb(), to compare with what an icon shows. */
export const accentRgb = p => p.ev(`(()=>{const d=document.createElement('div'); d.style.color='var(--accent)'; document.body.appendChild(d); const c=getComputedStyle(d).color; d.remove(); return c})()`);
/**
 * Asks for history on the open thread's settings page (the row's button, then its confirm step), waits for the answer and goes back to
 * the thread. An admin's own request is approved at once. Returns the approval's state after it ('approved' or 'pending'), or null when
 * there was no button to tap (approved already, or offline).
 */
export async function askHistory(p) {
  await openHistory(p);
  if (!await p.waitFor(`document.querySelector('[data-testid=history-ask]')?.disabled === false`, 10000)) { await closeHistory(p); return null; }
  await p.ev(`document.querySelector('[data-testid=history-ask]').click(); true`);
  await p.waitFor(`!!document.querySelector('[data-testid=history-ask-yes]')`, 5000);
  await p.ev(`document.querySelector('[data-testid=history-ask-yes]')?.click(); true`);
  await p.waitFor(`/approved|pending/.test(document.querySelector('[data-testid=history-approval]')?.dataset.state ?? '')`, 10000);
  await sleep(1500);
  const { approval } = await historyState(p);
  await closeHistory(p);
  return approval;
}
/** Ends the history of the open message thread on its settings page ("End", then its confirm step) and goes back. Returns whether it could be tapped. */
export async function endHistory(p) {
  await openHistory(p);
  const there = await p.waitFor(`!!document.querySelector('[data-testid=history-end]')`, 10000);
  if (there) {
    await p.ev(`document.querySelector('[data-testid=history-end]').click(); true`);
    await p.waitFor(`!!document.querySelector('[data-testid=history-end-yes]')`, 5000);
    await p.ev(`document.querySelector('[data-testid=history-end-yes]')?.click(); true`);
    await sleep(2500);
  }
  await closeHistory(p);
  return there;
}
/** Switches "Share my location" on in the settings the header's pin opens, waits for a location and returns whether one came. */
export async function shareLocation(p) {
  await p.ev(`document.querySelector('.app-bar .app-loc').click(); true`);
  await p.waitFor(`!!document.querySelector('[data-testid=location-switch]')`, 5000);
  await p.ev(`(() => { const s = document.querySelector('[data-testid=location-switch]'); if (!s.checked) s.click(); return true; })()`);
  return p.waitFor(`document.querySelector('.app-bar .app-loc').classList.contains('ok')`, 20000);
}
/** Expands a collapsible group (PrefAccordion) on the page shown, by its SettingsGroup name ('RadioSetup', 'Admin', ...); one already open stays open. */
export async function openGroup(p, group) {
  return p.ev(`(()=>{ const d = document.querySelector('details.pref-acc[data-group=${group}]'); if (!d) return false; if (!d.open) d.querySelector('summary').click(); return true })()`);
}
/** Opens the Relay Services groups of the Connection tab (Approvals, History, Notifications), each with its admin part (coming back to the tab reloads the admin data). */
export async function openAdmin(p) { await p.tab('Conversations'); await p.tab('Connection'); for (const g of ['Approvals', 'History', 'Notifications']) await openGroup(p, g); await sleep(2000); }
/** The requests an admin's open Approvals group lists (after openAdmin): [{ what ('broadcast' | 'notifications' | 'history'), text }]. */
export const pendingRequests = p => p.ev(`[...document.querySelectorAll('[data-testid=approval-request]')].map(r => ({ what: r.dataset.what, text: r.innerText.replace(/\\s*\\n\\s*/g, ' | ') }))`);
/** Taps Approve (or, with `answer` 'deny', Deny) on the request for `what` whose text includes `text`, as the admin reads the list. Returns whether it was there. */
export async function answerRequest(p, what, text, answer = 'approve') {
  const found = await p.ev(`(()=>{ const r = [...document.querySelectorAll('[data-testid=approval-request]')].find(x => x.dataset.what === ${JSON.stringify(what)} && x.innerText.includes(${JSON.stringify(text)}));
    r?.querySelector('[data-testid=approval-${answer}]')?.click(); return !!r })()`);
  await sleep(2000);
  return found;
}

// ---- History sync (docs/history-sync-plan.md §6): the Connection tab's row and sync arrows, the thread's loading row ----

/** The current top-level tab's label ("Conversations", "Nodes", "Map", "Settings", "Connection"), or null (no tab bar shown). */
const currentTab = p => p.ev(`document.querySelector('.app-tab.active .app-tab-label')?.textContent.trim() ?? null`);

/**
 * The history sync as the UI shows it. The row lives on the Connection tab (that view is only mounted while the tab is
 * open), so this opens the tab to read it and, unless { stay: true }, goes back to the tab it came from (an open thread
 * stays open). The sync arrows on the Connection icon show once a stream has run about 0.4 s. Returns
 * { state: 'uptodate' | 'loading' | 'failed' | null (no row: not connected), text: the row's summary line ("Up to date",
 *   "Loading history…", "Couldn't load history. <reason>"), retry: whether the Retry button shows, syncing: whether the sync arrows show }.
 */
export async function syncState(p, { stay = false } = {}) {
  const before = await currentTab(p);
  const had = await p.ev(`!!document.querySelector('[data-testid=sync-row]')`);
  if (!had) await p.tab('Connection');
  await p.waitFor(`!!document.querySelector('[data-testid=sync-row]')`, 1500);
  const s = await p.ev(`(()=>{
    const r = document.querySelector('[data-testid=sync-row]');
    return {
      state: r?.getAttribute('data-state') ?? null,
      text: r?.querySelector('.pref-summary')?.textContent.trim() ?? '',
      retry: !!r?.querySelector('[data-testid=sync-retry]'),
      syncing: !!document.querySelector('.conn-glyph .conn-sync'),
    };
  })()`);
  if (!had && !stay && before && before !== 'Connection') await p.tab(before);
  return s;
}

/**
 * Waits until the history sync is up to date: the Connection row says "Up to date" and keeps saying it for settleMs (right
 * after a connect it can read "up to date" for a moment before the stream starts). Opens the Connection tab for the wait
 * and goes back to the tab it came from. Returns whether that happened within timeoutMs.
 */
export async function waitSynced(p, timeoutMs = 60000, settleMs = 1500) {
  const before = await currentTab(p);
  if (!(await p.ev(`!!document.querySelector('[data-testid=sync-row]')`))) await p.tab('Connection');
  const end = Date.now() + timeoutMs;
  let since = null, synced = false;
  while (Date.now() < end) {
    const state = await p.ev(`document.querySelector('[data-testid=sync-row]')?.getAttribute('data-state') ?? null`);
    if (state === 'uptodate') { since ??= Date.now(); if (Date.now() - since >= settleMs) { synced = true; break; } }
    else since = null;
    await sleep(200);
  }
  if (before && before !== 'Connection') await p.tab(before);
  return synced;
}

/** Whether the open thread shows its "Loading earlier messages…" row (the conversation still has a hole). */
export const loadingEarlier = p => p.ev(`!!document.querySelector('[data-testid=conv-loading-earlier]')`);

// ---- Responsiveness: long tasks and CPU throttling ----

/**
 * The script that records main-thread long tasks (over 50 ms) into window.__longtasks. Pass it to open() so it runs before
 * the app starts and sees the start-up too: open(url, { init: LONGTASK_INIT }). Join it with another init script by concatenating.
 */
export const LONGTASK_INIT = `try { window.__longtasks = []; new PerformanceObserver(l => l.getEntries().forEach(e => window.__longtasks.push({ start: Math.round(e.startTime), duration: Math.round(e.duration) }))).observe({ type: 'longtask', buffered: true }); } catch {}`;

/**
 * The long tasks recorded since the page loaded (or since the last { reset: true }), after open(..., { init: LONGTASK_INIT }).
 * Returns { count, max, total, tasks: [{ start, duration }] } in ms (start = ms since navigation), or null when the
 * recorder is not installed in this page. { reset: true } clears the record after reading it (e.g. to drop start-up).
 */
export async function longTasks(p, { reset = false } = {}) {
  const tasks = await p.ev(`(()=>{ const t = window.__longtasks; if (!t) return null; const c = t.slice(); ${reset ? 't.length = 0;' : ''} return c; })()`);
  if (!tasks) return null;
  return { count: tasks.length, max: Math.max(0, ...tasks.map(t => t.duration)), total: tasks.reduce((a, t) => a + t.duration, 0), tasks };
}

/** Slows the tab's CPU by `rate` (4 = four times slower, 1 = off) over DevTools (Emulation.setCPUThrottlingRate). */
export const throttleCpu = (p, rate) => p.send('Emulation.setCPUThrottlingRate', { rate });

// ---- Notifications (Web Push) and Relay Services ----

/**
 * The init script that gives a tab a stubbed Web Push: headless Chromium cannot hold a real subscription. `Notification.permission`
 * starts as `permission` ('default', 'granted' or 'denied'; kept in localStorage `__perm`, so a reload keeps the answer), and
 * `Notification.requestPermission()` answers 'granted' at once. The service worker's `pushManager` makes a made-up subscription
 * whose endpoint is the fake push service (`http://127.0.0.1:$FAKEPUSH_PORT/push/<name>`), with a made-up P-256 key and 16-byte auth,
 * so Relay Services' pushes to it are recorded (the tool's `pushlog`) instead of reaching a real browser vendor. `window.__push`
 * counts the browser's own calls (permission requests, subscribes).
 */
export function pushInit(name, { permission = 'default' } = {}) {
  const ecdh = crypto.createECDH('prime256v1'); ecdh.generateKeys();
  const p256dh = [...ecdh.getPublicKey()], auth = [...crypto.randomBytes(16)];
  const endpoint = `http://127.0.0.1:${process.env.FAKEPUSH_PORT ?? '5199'}/push/${name}`;
  return `(() => {
    const perm = () => localStorage.getItem('__perm') ?? ${JSON.stringify(permission)};
    window.__push = { requests: 0, subscribes: 0, endpoint: ${JSON.stringify(endpoint)} };
    Object.defineProperty(Notification, 'permission', { get: perm, configurable: true });
    Notification.requestPermission = cb => { window.__push.requests++; if (perm() === 'default') localStorage.setItem('__perm', 'granted'); cb?.(perm()); return Promise.resolve(perm()); };
    const bytes = a => Uint8Array.from(a).buffer;
    const make = () => ({
      endpoint: window.__push.endpoint, options: { applicationServerKey: bytes(JSON.parse(localStorage.getItem('__sub') || '[]')) },
      getKey: n => bytes(n === 'p256dh' ? ${JSON.stringify(p256dh)} : ${JSON.stringify(auth)}), unsubscribe: async () => { localStorage.removeItem('__sub'); return true; },
    });
    PushManager.prototype.getSubscription = async () => localStorage.getItem('__sub') ? make() : null;
    PushManager.prototype.subscribe = async o => { window.__push.subscribes++; localStorage.setItem('__sub', JSON.stringify([...new Uint8Array(o.applicationServerKey)])); return make(); };
  })();`;
}
/** How many pushes the fake push service recorded for the endpoint `name` (the tool's `pushlog --path`; the call is made here, not through the radio helper, because the tool prints "N pushes"). */
export function pushesFor(name) {
  // The run folder's log, named: the tool's own default ("run" under the current directory without REG_RUN) misses it
  // when a script is started from the repository root, and every count would read 0.
  const out = radio('pushlog', '--out', path.join(RUN, 'fakepush.jsonl'), '--path', `/push/${name}`);
  return Number((out.match(/(\d+) pushes?/) || [])[1] ?? NaN);
}

/**
 * Leaves a tab's origin as the next script expects to find it. A script that staged channels, an identity or the push stub must not
 * hand them on: later scripts in the same group open the same two origins. `{ all: true }` empties the origin (a throw-away identity such
 * as a new anonymous user that may have been approved); otherwise only what the notification scripts staged is removed.
 */
export const resetOrigin = (p, { all = false } = {}) => p.ev(all
  ? `localStorage.clear(); true`
  : `['mesh_channels', 'history_sync', 'notify_asked', '__perm', '__sub'].forEach(k => localStorage.removeItem(k)); true`);

// ---- Approvals and how a member sends in a channel (docs/approvals-contract.md, docs/conversation-modes-plan.md §4.2) ----

/** The run's admin key file. */
export const ADMIN_KEYFILE = path.join(RUN, 'admin.key');
// A conversation for the three below: channelSpec(name, psk), dmConversation(keyA, keyB) or any conversation id.
/**
 * Asks for one service ('broadcast', 'notifications' or 'history') as the identity in `keyfile`. The default is the admin, whose own request
 * is approved at once: that is how a channel is approved in advance. `number`: the channel's number, for a channel's Broadcast.
 * Returns { code, out }: out is "pending", "approved number 0", ... or "refused: ..." (code 3).
 */
export const askApproval = (what, conversation, { keyfile = ADMIN_KEYFILE, number = null } = {}) =>
  radioTry('webask', what, conversation, '--keyfile', keyfile, ...(number === null ? [] : ['--number', String(number)]));
/** As the admin, answers what somebody asked: 'approve' (the default), 'deny' or 'withdraw' (takes an approval back). Returns { code, out }. */
export const answerAsAdmin = (what, conversation, answer = 'approve') => radioTry('webanswer', answer, what, conversation, '--keyfile', ADMIN_KEYFILE);
/** How far one service is approved, as the identity in `keyfile` is told: { code, out } ("none", "pending mine", "approved number 0", ...). */
export const approvalStatus = (what, conversation, { keyfile = ADMIN_KEYFILE } = {}) => radioTry('webstatus', what, conversation, '--keyfile', keyfile);

/**
 * Chooses how this tab's user sends in a channel, on its settings page: `mode` 'broadcast' or 'direct', `number` the channel number to pick
 * where the page offers a choice (null keeps the offered one), and Confirm where the page asks. Back to the thread after. Returns whether the
 * choice was there. On a registered stack a Broadcast waits for the admin's approval (answerAsAdmin).
 */
export async function setSending(p, channel, mode, { number = null } = {}) {
  if (!await openCard(p, channel)) return false;
  await p.ev(`document.querySelector('[data-testid=channel-settings-button]')?.click(); true`);
  const choice = `document.querySelector('[data-testid=channel-send-${mode}]')`;
  if (!await p.waitFor(`!!${choice}`, 10000)) return false;
  await p.ev(`${choice}.click(); true`);
  await sleep(600);
  if (number !== null) { await p.ev(`document.querySelector('[data-testid=channel-number-${number}]')?.click(); true`); await sleep(300); }
  await p.ev(`document.querySelector('[data-testid=channel-send-confirm]')?.click(); true`);
  await sleep(1500);
  await closeHistory(p); // Back: the same head on every settings page
  return true;
}

// ---- Direct messages (docs/direct-delivery-plan.md): what a client received, the thread's composer, requests and contact links ----

/**
 * The init script that makes a tab record the topic of every MQTT PUBLISH its relay connection receives (window.__rx), so a script can
 * say what reached a client that is not part of a conversation. Pass it to open() (concatenated with other init scripts if needed).
 */
export const RX_INIT = `(() => {
  window.__rx = [];
  const note = b => { for (let i = 0; i < b.length;) {
    let len = 0, mul = 1, j = i + 1, d;
    do { d = b[j++]; len += (d & 127) * mul; mul *= 128; } while (d & 128 && j < b.length);
    if ((b[i] >> 4) === 3) { const n = (b[j] << 8) | b[j + 1]; window.__rx.push(new TextDecoder().decode(b.subarray(j + 2, j + 2 + n))); }
    i = j + len; } };
  const Real = window.WebSocket;
  window.WebSocket = class extends Real { constructor(u, p) { super(u, p); this.addEventListener('message', e => { if (e.data instanceof ArrayBuffer) note(new Uint8Array(e.data)); }); } };
})();`;
/** The topics of every PUBLISH the tab received since it opened (needs RX_INIT). */
export const received = p => p.ev(`window.__rx ?? []`);

/** Gives a tab's identity names (the app made it on its first start) and reopens the tab, as a person who set up their name (the tab reloads: the identity stays). `opts` as open(). */
export async function named(url, longName, shortName, opts = {}) {
  const p = await open(url, opts);
  await p.ev(`(()=>{const i=JSON.parse(localStorage.getItem('mesh_identity')); i.LongName=${JSON.stringify(longName)}; i.ShortName=${JSON.stringify(shortName)}; localStorage.setItem('mesh_identity', JSON.stringify(i)); return true})()`);
  await p.send('Page.reload'); // the names are read when the app starts
  await p.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000);
  await sleep(5000);
  await p.ev(`[...document.querySelectorAll('[data-testid=location-bar-dismiss]')].forEach(b => b.click()); true`);
  return p;
}

/** Closes what a link proposed after joining (Done), and answers "Notify about X?" (the app asks once per conversation) with Skip, so it does not stand over what the script taps next. */
export async function skipNotifyAsk(p) {
  if (await p.ev(`(() => { const b = document.querySelector('[data-testid=join-done]'); b?.click(); return !!b; })()`)) await sleep(500);
  if (await p.ev(`/^Notify about/.test(document.querySelector('.app-modal h3, .app-modal')?.innerText ?? '')`)) { await p.clickExact('.app-modal button', 'Skip'); await sleep(500); }
}

/** The open channel's link for a web app, as its share dialog gives it: with history where the server stores it, which tells the channel (58). Closes the dialog. */
export async function channelLink(p) {
  await p.ev(`document.querySelector('.conv-thread .conv-share').click(); true`);
  await p.waitFor(`!!document.querySelector('[data-testid=share-create], [data-testid=share-link] .share-link-url')`, 10000); // it may ask the server first
  await p.ev(`document.querySelector('[data-testid=share-create]')?.click(); true`);
  await p.waitFor(`!!document.querySelector('[data-testid=share-link] .share-link-url')`, 15000);
  const link = await p.ev(`document.querySelector('[data-testid=share-link] .share-link-url')?.textContent.trim() ?? ''`);
  await p.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(500);
  return link;
}

/** This device's own stamp for a channel, as the server gave it last (docs/history-link-plan.md): from when it is served the channel's history. Null without one. */
export const ownStamp = (p, name, pskBase64) => p.ev(`JSON.parse(localStorage.getItem('history_sync') || 'null')?.Stamps?.[${JSON.stringify(directConversation(name, pskBase64))}] ?? null`);
/** What a stamp says: whether it is a link's, and the time after which it gives everything. */
export function readStamp(text) { const b = Buffer.from(text, 'base64url'); return { link: b[0] === 2, after: Number(b.readBigUInt64BE(0) & 0xffffffffffffffn) }; }
/** The same stamp with an earlier time in it, as somebody would write who wants more than they were given: the server's signature no longer fits. */
export function movedStamp(text, after = 1) { const b = Buffer.from(text, 'base64url'), kind = b[0]; b.writeBigUInt64BE(BigInt(after), 0); b[0] = kind; return b.toString('base64url'); }
/** Makes a device forget which history it has loaded, so that the next start loads all it may read. Its stamps stay: they say from when that is. */
export const forgetLoaded = p => p.ev(`(() => { const s = JSON.parse(localStorage.getItem('history_sync') || 'null'); if (!s) return false;
  localStorage.setItem('history_sync', JSON.stringify({ ...s, EpochMs: null, LastHeardMs: null, Holes: [], Joined: [] })); return true; })()`);

/** The lines "... shared a link" in the open thread, oldest first. */
export const linkNotes = p => p.ev(`[...document.querySelectorAll('[data-testid=conv-link-note]')].reverse().map(e => e.innerText.trim())`);

/** Types into the open thread's composer and sends. */
export async function say(p, text) {
  await skipNotifyAsk(p);
  await p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(text)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
  await p.waitFor(`document.querySelector('.conv-send')?.disabled === false`, 5000);
  await p.ev(`document.querySelector('.conv-send').click(); true`);
  await sleep(1500);
}

/**
 * The open thread: the composer's placeholder, the mode's icon in a DM's settings pill (`modeIcon`: the mode and the icon's
 * classes; null in a channel and when a request waits), whether the text field holds an icon besides Send (`fieldIcon`), the own messages' status (the line's mode, the icon's classes and the words), the texts, the
 * header pill's label and the request's buttons.
 */
export const thread = p => p.ev(`(() => {
  const pill = document.querySelector('[data-testid=direct-settings-button]'), mode = pill?.querySelector('.mode-icon');
  return {
    placeholder: document.querySelector('.conv-composer textarea')?.placeholder ?? null,
    modeIcon: mode ? { mode: pill.dataset.mode, icon: mode.className } : null,
    fieldIcon: !!document.querySelector('.conv-composer .mode-icon'),
    status: [...document.querySelectorAll('[data-testid=conv-status]')].map(b => ({ mode: b.dataset.mode, icon: b.querySelector('i')?.className ?? '', words: b.innerText.trim() })),
    texts: [...document.querySelectorAll('.conv-text')].map(x => x.innerText),
    pill: pill?.getAttribute('aria-label') ?? null,
    request: !!document.querySelector('[data-testid=request-approve]'),
  };
})()`);

/** Opens the conversation card whose text includes t, from the list (goes back from an open thread first). Returns whether there was one. */
export async function openCard(p, t) {
  await skipNotifyAsk(p);
  await p.ev(`document.querySelector('.conv-thread .conv-back')?.offsetParent && document.querySelector('.conv-thread .conv-back').click()`);
  await p.tab('Conversations');
  if (!await p.waitFor(`[...document.querySelectorAll('.conv-card')].some(c => c.innerText.includes(${JSON.stringify(t)}))`, 20000)) return false;
  await p.ev(`[...document.querySelectorAll('.conv-card')].find(c => c.innerText.includes(${JSON.stringify(t)}))?.click()`);
  await p.waitFor(`!!document.querySelector('.conv-thread .conv-header, .conv-thread .conv-composer')`, 10000);
  await sleep(1000);
  return true;
}

/** Opens the DM thread with a node from its card in the Nodes list ("Message"). */
export async function messageNode(p, node) {
  await skipNotifyAsk(p);
  await nodeCards(p);
  await p.ev(`[...document.querySelectorAll('.node-card')].find(c => c.innerText.includes(${JSON.stringify(node)}))?.click()`);
  await sleep(1000);
  const opened = await p.clickText('button', 'Message');
  await p.waitFor(`!!document.querySelector('.conv-thread .conv-composer')`, 10000);
  await sleep(1000);
  return opened;
}

/** Approves the open thread's request ("Approve"). Returns whether the button was there. */
export async function approveRequest(p) {
  const was = await p.ev(`!!document.querySelector('[data-testid=request-approve]')`);
  await p.ev(`document.querySelector('[data-testid=request-approve]')?.click(); true`);
  await sleep(1500);
  return was;
}
/** Denies the open thread's request ("Deny"). Returns whether the button was there. */
export async function denyRequest(p) {
  const was = await p.ev(`!!document.querySelector('[data-testid=request-deny]')`);
  await p.ev(`document.querySelector('[data-testid=request-deny]')?.click(); true`);
  await sleep(1500);
  return was;
}

/**
 * Opens the open message thread's settings page and reads "How you send": { mode ('direct' | 'broadcast'), directDisabled, text, unproven,
 * approval (the Broadcast row's state on a registered stack, null when it does not show) }.
 */
export async function deliveryState(p) {
  await skipNotifyAsk(p);
  await p.ev(`document.querySelector('[data-testid=direct-settings-button]')?.click(); true`);
  await p.waitFor(`!!document.querySelector('[data-testid=direct-mode]')`, 10000);
  await sleep(600);
  return p.ev(`(() => { const q = s => document.querySelector('[data-testid=' + s + ']'), m = q('direct-mode');
    return { mode: m?.dataset.mode ?? null, directDisabled: q('direct-send-direct')?.disabled ?? null, text: m?.innerText.trim() ?? '', unproven: !!q('direct-unproven'), approval: q('direct-approval')?.dataset.state ?? null }; })()`);
}
/** Chooses 'direct' or 'broadcast' on the open settings page of a message (deliveryState() opens it). On a registered stack Broadcast asks the admin first. */
export async function chooseDelivery(p, mode) { await p.ev(`document.querySelector('[data-testid=direct-send-${mode}]')?.click(); true`); await sleep(1200); }
/** Back from a DM settings page to its thread. */
export const backToThread = p => closeHistory(p);

/** Settings, User, "Share my contact": the link the dialog shows ({ fresh: true } taps "New link" first). The dialog is closed again. */
export async function contactLink(p, { fresh = false } = {}) {
  await p.tab('Settings');
  await p.ev(`document.querySelector('.app-bar-node')?.click(); true`); await sleep(1000);
  await p.ev(`document.querySelector('[data-testid=user-share-contact]')?.click(); true`);
  await p.waitFor(`!!document.querySelector('[data-testid=contact-share-dialog]')`, 5000); await sleep(600);
  if (fresh) { await p.ev(`document.querySelector('[data-testid=contact-new-link]')?.click(); true`); await sleep(800); }
  const link = await p.ev(`document.querySelector('[data-testid=contact-share-link]')?.innerText.match(/https?:\\S+/)?.[0] ?? null`);
  await p.clickExact('.app-modal button', 'Close'); await sleep(400);
  return link;
}
/** Opens a contact link in a tab (its fragment is all that matters; the host is the tab's own origin) and waits for the DM thread. */
export async function openContactLink(p, link) {
  const hash = new URL(link).hash;
  await p.ev(`location.href = location.origin + '/' + ${JSON.stringify(hash)}; true`);
  return p.waitFor(`!!document.querySelector('.conv-thread .conv-composer textarea')`, 15000);
}
