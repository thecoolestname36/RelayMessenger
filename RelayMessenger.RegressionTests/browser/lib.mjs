// Shared helpers for the regression scripts: drive headless Chromium over the DevTools protocol, run the fake radio,
// and record PASS/FAIL lines. Configuration (all optional): CDP_PORT (9333), A_URL (http://localhost:5001/, the admin
// browser), B_URL (http://127.0.0.1:5001/, a second user: another origin, so its own identity), REG_RUN (../run),
// RELAY_PORT (5000); RADIO_HOST and RELAY_WS (Program.cs) must then name the same relay.
import { execFile, execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
export const PROJECT = path.resolve(here, '..');
export const RUN = process.env.REG_RUN ?? path.join(PROJECT, 'run');
export const CDP = `http://127.0.0.1:${process.env.CDP_PORT ?? 9333}`;
export const A_URL = process.env.A_URL ?? 'http://localhost:5001/';
export const B_URL = process.env.B_URL ?? 'http://127.0.0.1:5001/';
// The client always asks for the relay on port 5000 (its development setting). A stack whose relay is on another port (run-all.sh
// runs several side by side) has its pages sent there at the socket itself, so the app and the scripts' own wrappers see 5000.
const RELAY_PORT = process.env.RELAY_PORT ?? '5000';
const TO_RELAY = `(() => { const Real = window.WebSocket; window.WebSocket = class extends Real { constructor(url, protocols) { super(String(url).replace(':5000/', ':${RELAY_PORT}/'), protocols); } }; })();`;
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

/**
 * Opens a new tab (phone-sized) and waits until the app has rendered its tabs. With { app: false } it also accepts the
 * "open in another tab" screen (only one tab per origin runs the app; see 06-tabs.mjs).
 *
 * A browser with no saved channels starts, as the app does, with "Default" on the default key and position off.
 * Most checks were written for LongFast sharing its position, so by default a tab with no saved channels is given that
 * one before the app starts (as an operator's DefaultChannel setting would). { seed: false } leaves the app's own start alone.
 * { init: '<js>' } runs a script before the app starts (after the seed), e.g. to stage localStorage the app reads at load.
 * { geo: { latitude, longitude } } allows location for the tab's origin and gives the tab that fix before the app starts
 * (the app reads the permission at load, and a DevTools position override belongs to the tab).
 */
export async function open(url, { app = true, seed = true, init = '', geo = null } = {}) {
  const t = await (await fetch(`${CDP}/json/new?about:blank`, { method: 'PUT' })).json();
  const ws = new WebSocket(t.webSocketDebuggerUrl);
  let id = 0; const pending = {}; const listeners = {};
  const send = (method, params = {}) => new Promise(r => { const i = ++id; pending[i] = r; ws.send(JSON.stringify({ id: i, method, params })); });
  ws.onmessage = e => { const m = JSON.parse(e.data); if (m.id && pending[m.id]) pending[m.id](m.result ?? m.error); else if (m.method) for (const f of listeners[m.method] ?? []) f(m.params); };
  await new Promise(r => ws.onopen = r);
  await send('Emulation.setDeviceMetricsOverride', { width: 412, height: 892, deviceScaleFactor: 1, mobile: true });
  if (seed || init || RELAY_PORT !== '5000') await send('Page.enable');
  if (RELAY_PORT !== '5000') await send('Page.addScriptToEvaluateOnNewDocument', { source: TO_RELAY }); // first: the scripts' wrappers go around it
  if (seed) await send('Page.addScriptToEvaluateOnNewDocument', { source: `try { if (!localStorage.getItem('mesh_channels')) localStorage.setItem('mesh_channels', JSON.stringify([{ Name: 'LongFast', Psk: 'AQ==', PositionPrecision: 13, BroadcastPosition: true, PositionRequests: true }])); } catch {}` });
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
    close: () => fetch(`${CDP}/json/close/${t.id}`),
    /** "app" (this tab runs the app), "elsewhere" (the one-active-tab screen) or "" (neither yet). */
    state: () => ev(`document.querySelector('.app-tab') ? 'app' : document.querySelector('[data-testid=tab-elsewhere]') ? 'elsewhere' : ''`),
  };
  if (!app) { await page.waitFor(`document.querySelector('.app-tab, [data-testid=tab-elsewhere]') !== null`, 60000); await sleep(1000); return page; }
  await page.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000);
  await sleep(5000); // connect, identity check and first NodeInfo
  return page;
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
/** "Admin", "Approved" or "Anonymous", from the Connection tab. */
export async function access(p) { await p.tab('Connection'); await sleep(500); return ((await p.text()).match(/Relay access\s*\n?\s*(\w+)/) || [])[1]; }
/** Draws the whole Nodes list (the open tab shows 50 cards at first, more as its end comes into view). */
export async function drawAllNodes(p) {
  for (let i = 0; i < 60 && await p.ev(`(()=>{const m=document.querySelector('[data-testid=nodes-more]'); m?.scrollIntoView({ block: 'end' }); return !!m})()`); i++) await sleep(150);
  await p.ev(`(document.querySelector('.node-card')?.scrollIntoView({ block: 'center' }), true)`);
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
 * What the History section of the open settings page shows: the status line, the load switch and the keeper button (looks
 * and state), the note under the keeper, the confirm step, the error and the privacy warning.
 */
export const historyState = p => p.ev(`(()=>{
  const q = s => document.querySelector('[data-testid=' + s + ']');
  const k = q('history-keeper'), l = q('history-load'), st = q('history-status');
  const rgb = e => e ? getComputedStyle(e).color : null;
  return {
    status: st?.textContent.trim() ?? null, statusIcon: st?.querySelector('i')?.className ?? '', statusStored: st?.classList.contains('stored') ?? false,
    disabledText: q('history-disabled')?.textContent.trim() ?? null,
    loadChecked: l?.checked ?? null, loadDisabled: l?.disabled ?? null, loadLabel: l?.getAttribute('aria-label') ?? null,
    loadMuted: l?.closest('.pref-switch')?.classList.contains('pref-switch-muted') ?? false, loadBg: l ? getComputedStyle(l).backgroundColor : null,
    keeperIcon: k?.querySelector('i')?.className ?? '', keeperClass: k?.className ?? '', keeperLabel: k?.getAttribute('aria-label') ?? '',
    keeperDisabled: k?.disabled ?? null, keeperColor: rgb(k), note: q('history-keeper-note')?.textContent.trim() ?? '',
    confirm: q('history-keeper-confirm')?.innerText.trim() ?? null, error: q('history-error')?.textContent.trim() ?? null,
    warning: q('history-warning')?.textContent.trim() ?? null,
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
 * Taps the keeper button on the open thread's settings page, confirms with the button whose text includes `confirm`
 * ("Ask the admin", "Keep history", "Stop keeping"), waits for the relay's answer and goes back to the thread. Channels and
 * direct messages alike. Returns whether the confirm button was found and tapped.
 */
export async function keepHistory(p, confirm) {
  await openHistory(p);
  await p.waitFor(`document.querySelector('[data-testid=history-keeper]')?.disabled === false`, 10000);
  await p.ev(`document.querySelector('[data-testid=history-keeper]')?.click()`);
  await p.waitFor(`!!document.querySelector('[data-testid=history-keeper-confirm]')`, 5000);
  const clicked = await p.clickText('[data-testid=history-keeper-confirm] button', confirm);
  await p.waitFor(`!document.querySelector('[data-testid=history-keeper-confirm]') && document.querySelector('[data-testid=history-keeper]')?.disabled !== undefined`, 10000);
  await sleep(2500);
  await closeHistory(p);
  return clicked;
}
/** Switches "Share my location" on in the settings the header's pin opens, waits for a location and returns whether one came. */
export async function shareLocation(p) {
  await p.ev(`document.querySelector('.app-bar .app-loc').click(); true`);
  await p.waitFor(`!!document.querySelector('[data-testid=location-switch]')`, 5000);
  await p.ev(`(() => { const s = document.querySelector('[data-testid=location-switch]'); if (!s.checked) s.click(); return true; })()`);
  return p.waitFor(`document.querySelector('.app-bar .app-loc').classList.contains('ok')`, 20000);
}
/** Opens the admin part of the Connection tab. */
export async function openAdmin(p) { await p.tab('Conversations'); await p.tab('Connection'); await p.ev(`document.querySelector('.conn-admin-head')?.click()`); await sleep(2000); }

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
