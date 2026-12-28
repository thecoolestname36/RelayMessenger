// FS: a start draws the conversation list as it was saved, and it is the real one: a tap opens a conversation. Nodes, messages and the libraries of the
// connection come after it. A page shows its outline on its first opening (Shared/PageSkeleton), and only then. What decides about messages (a request's
// answer, replacing a channel) waits for them. Reading the messages is held up here, so the order does not depend on how fast this computer is.
import crypto from 'node:crypto';
import { open, sleep, ok, done, closeAll, radio, identity, openCard, say, directChannel, A_URL } from './lib.mjs';

const J = JSON.stringify, run = Date.now().toString(36);
const HOLD = `try {
  window.__held = 0; window.__seen = []; window.__first = null;
  const go = new Promise(r => window.__go = r);
  // The later libraries come late, so that whoever does not wait for them fails here; and the sockets the app opens.
  const fetch0 = window.fetch;
  window.__later = [];
  window.fetch = async function (u) { if (/_framework.*(SignalR|Private.Xml)/.test(String(u?.url ?? u))) { window.__later.push(performance.now()); await new Promise(r => setTimeout(r, 2500)); } return fetch0.apply(this, arguments); };
  window.__sockets = [];
  window.WebSocket = new Proxy(window.WebSocket, { construct(t, a) { const w = new t(...a); w.addEventListener('open', () => window.__sockets.push(String(a[0]).replace(/[?].*/, ''))); return w; } });
  document.addEventListener('DOMContentLoaded', () => {
    const rows = window.relayMessenger.rows, read = rows.messages;
    rows.messages = async (...a) => { if (sessionStorage.getItem('hold59')) { window.__held++; await go; } return read(...a); };
    new MutationObserver(() => {
      if (!window.__first && document.querySelector('#app .conv-card')) window.__first = performance.now();
      for (const e of document.querySelectorAll('#app [data-testid=page-skeleton]')) if (window.__seen.at(-1) !== e.dataset.view) window.__seen.push(e.dataset.view);
    }).observe(document.getElementById('app'), { childList: true, subtree: true });
  });
} catch {}`;
await closeAll();
const A = await open(A_URL, { init: HOLD });
const cards = () => A.ev(`[...document.querySelectorAll('.conv-card')].map(c => ['.conv-title', '.conv-preview', '.conv-badge', '.conv-tile'].map(q => c.querySelector(q)?.textContent.trim() ?? '').join(' | '))`);
const reload = async hold => { await A.ev(`sessionStorage.setItem('hold59', '${hold ? 1 : ''}'); sessionStorage.removeItem('rm_view'); true`); await A.send('Page.reload'); await sleep(300); await A.waitFor(`document.querySelectorAll('#app .conv-card').length > 0`, 60000); };
const saved = () => A.ev(`localStorage.getItem('conv_list') ?? ''`);
const thread = () => A.ev(`({ outline: !!document.querySelector('[data-testid=thread-skeleton]'), texts: [...document.querySelectorAll('.conv-thread .conv-text')].map(e => e.textContent), send: document.querySelector('.conv-send')?.disabled ?? null, title: document.querySelector('.conv-thread .conv-title')?.textContent.trim() ?? null })`);

radio('text', 'canon', `FS-${run}`, `fs one ${run}`);
await A.waitFor(`[...document.querySelectorAll('.conv-card')].some(c => c.innerText.includes('fs one ${run}'))`, 15000);
await sleep(3500); // the list is saved two seconds after a change
const before = await cards();
await reload(true);
await A.waitFor('window.__held > 0', 15000);
const early = await cards();
ok('FS.1 the list is drawn while the messages are still being read, and it is the one from before', before.length > 0 && J(early) === J(before) && before.some(c => c.includes(`fs one ${run}`)), J([before, early]));

await A.ev(`(() => { [...document.querySelectorAll('.conv-card')].find(c => c.innerText.includes('fs one ${run}')).dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2 })); return true; })()`); await sleep(400);
const selecting = await A.ev(`!!document.querySelector('[data-testid=conv-selbar]')`);
await A.ev(`[...document.querySelectorAll('.conv-card')].find(c => c.innerText.includes('fs one ${run}')).click(); true`);
await A.waitFor(`!!document.querySelector('.conv-thread .conv-composer')`, 10000);
await A.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, 'typed early'); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`); await sleep(400);
const opened = await thread();
await A.ev('window.__go(); true');
const came = await A.waitFor(`[...document.querySelectorAll('.conv-thread .conv-text')].some(e => e.textContent === 'fs one ${run}')`, 15000);
await sleep(1000);
const after = await thread(), typed = await A.ev(`document.querySelector('.conv-composer textarea').value`), unread = await A.ev(`[...document.querySelectorAll('.conv-card')].find(c => c.innerText.includes('fs one ${run}'))?.querySelector('.conv-badge')?.textContent ?? null`);
ok('FS.2 a tap opens the conversation at once, in outline; what was typed waits, and cannot be sent yet, and nothing can be selected to delete', !selecting && opened.outline && opened.texts.length === 0 && opened.send === true && !!opened.title, J(opened));
ok('FS.3 the messages come in its place, the conversation counts as read, and Send works', came && !after.outline && after.send === false && typed === 'typed early' && unread === null, J([after.outline, after.send, typed, unread]));
await A.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ''); i.dispatchEvent(new Event('input', { bubbles: true })); document.querySelector('.conv-back')?.click(); return true; })()`);

// ---- The libraries that are not needed for the first screen ----
await reload(false);
const connected = await A.waitFor(`/^Connection: (Connected|Loading history)$/.test(document.querySelector('.app-bottom-nav .app-tab:last-child')?.getAttribute('aria-label') ?? '')`, 20000);
const libs = await A.ev(`window.__later.map(t => Math.round(t - window.__first))`);
const hub = await A.waitFor(`window.__sockets.some(s => s.endsWith('/hub'))`, 20000);
ok('FS.4 SignalR and the XML reader are fetched after the first screen; the relay does not wait for them, and the hub of Relay Services comes up once they are there', connected && hub && libs.length >= 5 && libs.every(ms => ms > 0), J([await A.ev('window.__sockets'), `${libs.length} files, the first ${Math.min(...libs)} ms after the list`]));

// ---- A page's first opening ----
/** Taps a tab with the screen held at the outline, and compares the outline's box with the page's. */
const first = async (tab, outline, real) => {
  const box = q => A.ev(`(() => { const r = document.querySelector(${J(q)})?.getBoundingClientRect(); return r ? [r.x, r.y, r.width, r.height].map(Math.round) : null; })()`);
  await A.ev(`(() => { window.__raf = window.requestAnimationFrame; window.__to = window.setTimeout; window.requestAnimationFrame = f => window.__raf.call(window, () => window.__to.call(window, f, 700)); window.setTimeout = (f, ms, ...a) => window.__to.call(window, f, ms === 150 ? 900 : ms, ...a); return true; })()`);
  await A.ev(`[...document.querySelectorAll('.app-bottom-nav .app-tab')].find(b => (b.textContent + b.getAttribute('aria-label')).includes(${J(tab)})).click(); true`); await sleep(350);
  const was = { shown: await A.ev(`!!document.querySelector('#app [data-testid=page-skeleton]')`), box: await box(outline) };
  await A.ev('(window.requestAnimationFrame = window.__raf, window.setTimeout = window.__to, true)');
  const there = await A.waitFor(`!!document.querySelector(${J(real)}) && !document.querySelector('#app [data-testid=page-skeleton]')`, 15000); await sleep(300);
  return { ...was, there, real: await box(real) };
};
const near = (a, b, n) => a && b && a.slice(0, n).every((v, i) => Math.abs(v - b[i]) <= 6);
for (const [id, tab, outline, real] of [['FS.5', 'Nodes', '.skel-node', '.node-card'], ['FS.6', 'Map', '.skel-map', '.map-toolbar'], ['FS.7', 'Settings', '.skel-pref', '.pref-view details.pref-acc, .pref-view .pref-acc'], ['FS.8', 'Connection', '.skel-pref', '.app-page .pref-acc']]) {
  const r = await first(tab, outline, real);
  ok(`${id} ${tab}: the first tap shows the page's outline, where the page then is`, r.shown && r.there && near(r.box, r.real, tab === 'Nodes' ? 3 : 4), J(r)); // a node with a position has a taller card
}
const seen = await A.ev('window.__seen');
for (const t of ['Nodes', 'Map', 'Settings', 'Connection', 'Conversations']) await A.tab(t);
ok('FS.9 later openings show no outline', seen.length === 4 && J(await A.ev('window.__seen')) === J(seen), J(await A.ev('window.__seen')));

// ---- What is deleted ----
const had = (await saved()).includes(`fs one ${run}`);
await A.ev(`(() => { const c = [...document.querySelectorAll('.conv-card')].find(c => c.innerText.includes('fs one ${run}')); c.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2 })); return true; })()`); await sleep(500);
await A.ev(`document.querySelector('[data-testid=conv-delete]')?.click(); true`); await sleep(500);
await A.clickExact('.app-modal button', 'Delete'); await sleep(400);
const left = await saved();
await reload(true);
await A.waitFor('window.__held > 0', 15000);
const listed = await cards();
await A.ev('window.__go(); true');
ok('FS.10 what is deleted leaves the saved list at once: the next start never shows it', had && !left.includes(`fs one ${run}`) && !listed.some(c => c.includes(`fs one ${run}`)), J([had, listed]));

// ---- What decides about messages waits for them: done before, it would be undone by what comes from the device ----
const me = await identity(A), asks = `fs asks ${run}`, has = t => `[...document.querySelectorAll('.conv-card')].find(c => c.innerText.includes(${J(t)}))`;
radio('nodeinfo', 'canon', `FA-${run}`, `Asker ${run}`);
radio('dm', 'canon', `FA-${run}`, me.node.slice(1), me.pub, asks);
await A.tab('Conversations');
const waits = await A.waitFor(`!!${has(asks)}`, 15000);
await sleep(3500);
await reload(true);
await A.waitFor('window.__held > 0', 15000);
await A.ev(`${has(asks)}.click(); true`);
await A.waitFor(`!!document.querySelector('[data-testid=request-skeleton], [data-testid=request-deny]')`, 10000);
const boxOf = q => A.ev(`(() => { const r = document.querySelector(${J(q)})?.getBoundingClientRect(); return r ? [r.x, r.y, r.width, r.height].map(Math.round) : null; })()`);
const bar = await A.ev(`({ outline: !!document.querySelector('[data-testid=request-skeleton]'), buttons: document.querySelectorAll('[data-testid=request-deny], [data-testid=request-approve]').length })`), barAt = await boxOf('[data-testid=request-skeleton]');
await A.ev('window.__go(); true');
const buttons = await A.waitFor(`!!document.querySelector('[data-testid=request-deny]') && !document.querySelector('[data-testid=request-skeleton]')`, 15000), realAt = await boxOf('.conv-request');
await A.ev(`document.querySelector('[data-testid=request-deny]')?.click(); true`); await sleep(3500);
const denied = !(await cards()).some(c => c.includes(asks));
await reload(false); await sleep(3000);
ok('FS.11 a request opened while the messages are still being read shows the outline of its buttons, where they then are; they come with the messages, and what is denied then stays away at the next start',
  waits && bar.outline && bar.buttons === 0 && buttons && near(barAt, realAt, 4) && denied && !(await cards()).some(c => c.includes(asks)), J([waits, bar, barAt, realAt, buttons, denied, await cards()]));

const RIDGE = `Ridge${run.slice(-4)}`, OLD = crypto.randomBytes(32), NEW = crypto.randomBytes(32), bytes = (tag, b) => Buffer.concat([Buffer.from([tag, b.length]), b]);
const psk = `JSON.parse(localStorage.getItem('mesh_channels')).find(c => c.Name === ${J(RIDGE)})?.Psk`;
await A.ev(`(() => { const c = JSON.parse(localStorage.getItem('mesh_channels')); c.push(${J(directChannel(RIDGE, OLD.toString('base64')))}); localStorage.setItem('mesh_channels', JSON.stringify(c)); return true; })()`);
await reload(false); await openCard(A, RIDGE); await say(A, 'of the old one'); await sleep(3500);
await A.ev(`sessionStorage.setItem('hold59', '1'); sessionStorage.removeItem('rm_view'); true`);
await A.send('Page.navigate', { url: 'about:blank' });
await A.send('Page.navigate', { url: `${A_URL}#channel=${bytes(0x0a, Buffer.concat([bytes(0x12, NEW), bytes(0x1a, Buffer.from(RIDGE))])).toString('base64url')}` });
await A.waitFor(`window.__held > 0 && !!document.querySelector('[data-testid=invite-replace]')`, 60000);
await A.ev(`document.querySelector('[data-testid=invite-replace]').click(); true`); await sleep(1000);
const held = await A.ev(`({ word: document.querySelector('[data-testid=invite-replace]')?.innerText.trim() ?? null, off: document.querySelector('[data-testid=invite-replace]')?.disabled ?? null, old: ${psk} === ${J(OLD.toString('base64'))} })`);
await A.ev('window.__go(); true');
const replaced = await A.waitFor(`${psk} === ${J(NEW.toString('base64'))} && !document.querySelector('[data-testid=invite-replace]')`, 15000);
await sleep(3500);
const now = await thread();
await reload(false); await sleep(2000); await openCard(A, RIDGE);
const next = await thread();
ok('FS.12 Replace, tapped on a link that started the app, says "Replacing…" until the messages are read; the old channel\'s messages are gone then, also at the next start',
  held.word === 'Replacing…' && held.off === true && held.old && replaced && now.title === RIDGE && now.texts.length === 0 && next.title === RIDGE && next.texts.length === 0, J([held, replaced, now, next]));
await A.ev(`sessionStorage.removeItem('hold59'); localStorage.setItem('mesh_channels', JSON.stringify(JSON.parse(localStorage.getItem('mesh_channels')).filter(c => c.Name !== ${J(RIDGE)}))); true`);
await A.close();
done();
