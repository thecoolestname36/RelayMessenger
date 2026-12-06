// Shared helpers for the regression scripts: drive headless Chromium over the DevTools protocol, run the fake radio,
// and record PASS/FAIL lines. Configuration (all optional): CDP_PORT (9333), A_URL (http://localhost:5001/, the admin
// browser), B_URL (http://127.0.0.1:5001/, a second user: another origin, so its own identity), REG_RUN (../run).
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
export const PROJECT = path.resolve(here, '..');
export const RUN = process.env.REG_RUN ?? path.join(PROJECT, 'run');
export const CDP = `http://127.0.0.1:${process.env.CDP_PORT ?? 9333}`;
export const A_URL = process.env.A_URL ?? 'http://localhost:5001/';
export const B_URL = process.env.B_URL ?? 'http://127.0.0.1:5001/';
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
 */
export async function open(url, { app = true, seed = true } = {}) {
  const t = await (await fetch(`${CDP}/json/new?about:blank`, { method: 'PUT' })).json();
  const ws = new WebSocket(t.webSocketDebuggerUrl);
  let id = 0; const pending = {}; const listeners = {};
  const send = (method, params = {}) => new Promise(r => { const i = ++id; pending[i] = r; ws.send(JSON.stringify({ id: i, method, params })); });
  ws.onmessage = e => { const m = JSON.parse(e.data); if (m.id && pending[m.id]) pending[m.id](m.result ?? m.error); else if (m.method) for (const f of listeners[m.method] ?? []) f(m.params); };
  await new Promise(r => ws.onopen = r);
  await send('Emulation.setDeviceMetricsOverride', { width: 412, height: 892, deviceScaleFactor: 1, mobile: true });
  if (seed) await send('Page.enable');
  if (seed) await send('Page.addScriptToEvaluateOnNewDocument', { source: `try { if (!localStorage.getItem('mesh_channels')) localStorage.setItem('mesh_channels', JSON.stringify([{ Name: 'LongFast', Psk: 'AQ==', PositionPrecision: 13, SharesPosition: true }])); } catch {}` });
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

/** Runs the fake radio (Program.cs); returns its output line. */
export function radio(...args) {
  return execFileSync('dotnet', ['run', '--no-build', '--project', PROJECT, '--', ...args], { encoding: 'utf8' }).trim().split('\n').pop();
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
/** "Admin", "Approved" or "Anonymous", from the Connection tab. */
export async function access(p) { await p.tab('Connection'); await sleep(500); return ((await p.text()).match(/Relay access\s*\n?\s*(\w+)/) || [])[1]; }
/** The Nodes list, one line per card. */
export async function nodeCards(p) { await p.tab('Conversations'); await p.tab('Nodes'); return (await p.ev(`[...document.querySelectorAll('.node-card')].map(c=>c.innerText.replace(/\\n/g,' | ')).join('\\n')`)) || ''; }
/** Opens a conversation card whose text includes t; returns the page text after its history loaded. */
export async function openConversation(p, t) {
  await p.tab('Conversations');
  await p.ev(`[...document.querySelectorAll('.conv-card')].find(c=>c.innerText.includes(${JSON.stringify(t)}))?.click()`);
  await sleep(4000);
  return p.text();
}
/** Turns on "Keep history" in the open thread and confirms with the given button. */
export async function keepHistory(p, confirm) {
  await p.ev(`(()=>{const i=document.querySelector('.conv-keep input'); i.checked=true; i.dispatchEvent(new Event('change',{bubbles:true}));})()`);
  await sleep(800);
  const clicked = await p.clickText('.conv-keep-actions button', confirm);
  await sleep(2500);
  return clicked;
}
/** Opens the admin part of the Connection tab. */
export async function openAdmin(p) { await p.tab('Conversations'); await p.tab('Connection'); await p.ev(`document.querySelector('.conn-admin-head')?.click()`); await sleep(2000); }
