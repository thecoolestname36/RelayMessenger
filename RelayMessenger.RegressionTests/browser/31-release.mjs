// RB: the Release build, as it is deployed (the other scripts run a Debug one): published from the tracked files, served as plain
// static files, then the basics of the app: channel texts Direct and on Broadcast, direct messages with a radio and another web app, a signed
// text that alerts, the map and a reload. Never the operator's settings: those files are git-ignored, so they are not in the copy, and
// the page refuses any WebSocket that is not to this machine.
import { execFileSync } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { RELAY_PORT, SERVICES_PORT, open, sleep, ok, done, closeAll, identity, radio, radioTry, radioAsync, pushesFor, askApproval, setSending, channelSpec, radioKey, radioListen, openConversation, openCard, messageNode, approveRequest, say, thread, stubMapHost, waitSynced, A_URL, PROJECT, RUN } from './lib.mjs';
import { person } from './direct.mjs';
import { listen } from './keyless-radio.mjs';

const REPO = path.resolve(PROJECT, '..'), DIR = path.join(RUN, 'release'), SRC = path.join(DIR, 'src'), WWW = path.join(DIR, 'out', 'wwwroot');
const PORT = 5080, URL_ = `http://localhost:${PORT}/`; // an origin the Development relay allows
fs.rmSync(DIR, { recursive: true, force: true }); fs.mkdirSync(SRC, { recursive: true });
const files = execFileSync('git', ['-C', REPO, 'ls-files', '-z', '-co', '--exclude-standard'], { encoding: 'utf8', maxBuffer: 1 << 26 }).split('\0')
  .filter(f => f && !/UnitTests\/|RegressionTests\/|RelayMessenger\.Server\/|^docs\//.test(f) && fs.existsSync(path.join(REPO, f)) && fs.statSync(path.join(REPO, f)).isFile());
for (const f of files) { fs.mkdirSync(path.dirname(path.join(SRC, f)), { recursive: true }); fs.copyFileSync(path.join(REPO, f), path.join(SRC, f)); }
const client = path.join(SRC, 'RelayMessenger.Client'), www = path.join(client, 'wwwroot');
if (fs.readdirSync(www).some(f => /^appsettings\.(Production|Local)/.test(f))) throw new Error('operator settings in the copy');
fs.rmSync(path.join(www, 'appsettings.Development.json'), { force: true });
const settings = JSON.parse(fs.readFileSync(path.join(www, 'appsettings.json'), 'utf8'));
settings.MqttSettings = { ...settings.MqttSettings, BrokerUrl: 'ws://127.0.0.1:5000/msh' };
settings.RelayServices = { ...settings.RelayServices, Url: 'http://localhost:5100' };
fs.writeFileSync(path.join(www, 'appsettings.json'), JSON.stringify(settings));
let t0 = Date.now(), built = '';
try { execFileSync('dotnet', ['publish', path.join(client, 'RelayMessenger.Client.csproj'), '-c', 'Release', '-o', path.join(DIR, 'out'), '--nologo', '-v', 'q'], { encoding: 'utf8', stdio: 'pipe' }); }
catch (e) { built = String(e.stdout).slice(-600); }
const index = fs.existsSync(path.join(WWW, 'index.html')) ? fs.readFileSync(path.join(WWW, 'index.html'), 'utf8') : '';
// The release: in the relay-release meta and in the folder our own css/js are linked from (r/<release>/, build/CacheBusting.targets).
const stamps = [...new Set([...index.matchAll(/relay-release" content="(\d{14})"|"r\/(\d{14})\//g)].map(m => m[1] ?? m[2]))];
ok('RB.1 it publishes: one release stamp, no placeholder left, the import map filled', !built && stamps.length === 1 && !/(href|src)="[^"]*[?]v=/.test(index) && !/\{build-version\}|#\[/.test(index) && !index.includes('<script type="importmap"></script>'), built || `${stamps.join()} in ${Math.round((Date.now() - t0) / 1000)} s`);
if (built || !index) done();
const headers = fs.existsSync(path.join(WWW, '_headers')) ? fs.readFileSync(path.join(WWW, '_headers'), 'utf8') : '';
ok('RB.14 versioned files are cached for good: _headers has /_framework/* and /r/*, a 404.html answers unknown paths, and the vendored styles come from folders named by version', /^\/_framework\/\*$/m.test(headers) && /^\/r\/\*$/m.test(headers) && fs.existsSync(path.join(WWW, '404.html')) && /href="lib\/bootstrap-\d[^"]*\/bootstrap\.min\.css"/.test(index) && /href="lib\/bootstrap-icons-\d[^"]*\/bootstrap-icons\.min\.css"/.test(index) && !index.includes('href="css/bootstrap'));

const types = { '.html': 'text/html', '.js': 'text/javascript', '.mjs': 'text/javascript', '.css': 'text/css', '.json': 'application/json', '.wasm': 'application/wasm', '.png': 'image/png', '.svg': 'image/svg+xml', '.webmanifest': 'application/manifest+json', '.woff2': 'font/woff2' };
// _headers as Cloudflare Pages applies it: every rule that matches a path adds its headers. The Content-Security-Policy allows
// encrypted addresses only, and this stack's relay and Services have none, so they are added to it here; nothing else changes.
const rules = []; for (const line of headers.split('\n')) {
  if (/^\//.test(line)) rules.push({ path: new RegExp('^' + line.trim().replace(/[.]/g, '[.]').replace(/\*/g, '.*') + '$'), set: {} });
  else if (/^\s+\S/.test(line)) { const [, name, value] = line.match(/^\s+([^:]+):\s*(.*)$/); rules.at(-1).set[name] = value.replace('connect-src ', `connect-src ws://127.0.0.1:${RELAY_PORT} http://localhost:${SERVICES_PORT} ws://localhost:${SERVICES_PORT} `); }
}
const headersOf = name => Object.assign({}, ...rules.filter(r => r.path.test(name)).map(r => r.set));
const csp = headersOf('/')['Content-Security-Policy'] ?? '';
const inline = [...index.matchAll(/<script(?![^>]* src=)[^>]*>(.*?)<\/script>/gs)].map(m => `'sha256-${crypto.createHash('sha256').update(m[1]).digest('base64')}'`);
ok('RB.16 _headers: only our own scripts run (each inline one by its hash, nothing "unsafe" but compiling the runtime), nobody frames the app', inline.length > 0 && inline.every(h => csp.includes(h)) && !/script-src[^;]*'unsafe-(inline|eval)'/.test(csp) && /frame-ancestors 'none'/.test(csp) && /object-src 'none'/.test(csp), csp);
/**
 * The published files on a port (0: any free one). `answer(name, req)` may say otherwise for a file: 'refuse' (cannot be fetched), 'missing'
 * (404 with an HTML page and no-store, as Cloudflare Pages answers) or 'uncached' (the file, not to be kept). Counts: `asked` (every path, in
 * order), `missing` (the paths that were not there).
 */
async function serve(port, answer = () => null) {
  const site = { answer, asked: [], missing: [] };
  const server = http.createServer((req, res) => {
    const name = decodeURIComponent(new URL(req.url, URL_).pathname), f = path.join(WWW, name === '/' ? 'index.html' : name), how = site.answer(name, req);
    site.asked.push(name);
    if (how === 'refuse') { req.socket.destroy(); return; }
    if (how === 'missing' || !f.startsWith(WWW) || !fs.existsSync(f) || !fs.statSync(f).isFile()) { site.missing.push(name); res.writeHead(404, { ...headersOf(name), 'Content-Type': 'text/html; charset=utf-8', 'Cache-Control': 'no-store' }).end('<!DOCTYPE html><p>Not found.</p>'); return; }
    res.writeHead(200, { 'Content-Type': types[path.extname(f)] ?? 'application/octet-stream', ...headersOf(name), ...(how === 'uncached' ? { 'Cache-Control': 'no-store' } : {}) });
    fs.createReadStream(f).pipe(res);
  }).listen(port, '127.0.0.1');
  await new Promise((r, e) => { server.on('listening', r); server.on('error', e); });
  return Object.assign(site, { url: `http://localhost:${server.address().port}/`, pages: () => site.asked.filter(n => n === '/').length, times: re => site.asked.filter(n => re.test(n)).length, close: () => server.close() });
}
const site = await serve(PORT), missing = site.missing;

const LOCAL = `(() => { window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI + ' ' + (e.sourceFile ?? ''))); })(); (() => { const Real = window.WebSocket; window.WebSocket = class extends Real { constructor(url, p) { if (!['127.0.0.1', 'localhost'].includes(new URL(url).hostname)) throw new Error('not a local relay: ' + url); super(url, p); } }; })();`;
await closeAll();
const A = await open(A_URL); // the Debug app, another user
const R = await open('about:blank', { app: false, seed: false, init: LOCAL }); // its own first start: Direct everywhere
await stubMapHost(R);
// The starts that go wrong, side by side, each on a site and in a browser context of its own: the page tries again for about a minute.
const FAILED = `document.getElementById('boot-failed')?.hidden === false`, DRAWN = `document.querySelectorAll('.app-tab').length > 0`;
// Notes the error page across reloads (rb_failed).
const NOTE = `setInterval(() => { if (${FAILED}) try { sessionStorage.setItem('rb_failed', '1'); } catch {} }, 50);`;
/** Opens a site in a new context: the first visit. */
async function visit(s, init = '') { const p = await open('about:blank', { app: false, seed: false, context: true, init: LOCAL + NOTE + init }); await p.send('Page.navigate', { url: s.url }); return p; }
const tapReload = p => p.ev(`document.getElementById('boot-reload')?.click(); true`);
const words = p => p.ev(`document.getElementById('boot-failed')?.innerText ?? ''`);
const RUNTIME = /^\/_framework\/System[.]Private[.]CoreLib[.].*[.]wasm$/, MODULE = /^\/_framework\/dotnet[.]runtime[.].*[.]js$/, SCRIPT = /^\/r\/.*\/js\/ui[.]js$/, STYLE = /^\/r\/.*\/css\/app[.]css$/;
const TRIES = 7; // PAUSES in index.html
const starts = [
  // RB.17: a runtime file cannot be fetched. It says so, when it has tried often enough, and Reload starts the app.
  async () => {
    const s = await serve(0, n => /^\/_framework\/.*[.]wasm$/.test(n) ? 'refuse' : null), p = await visit(s);
    const said = await p.waitFor(FAILED, 120000), text = await words(p);
    s.answer = () => null; await tapReload(p);
    ok('RB.17 a start that fails says so, and Reload starts the app', said && /could not start/.test(text) && await p.waitFor(DRAWN, 60000), text);
    await p.close(); s.close();
  },
  // RB.21: just after a deployment. Some new files answer 404 for 5 s from the first request for one, then they are all there.
  ...[['a runtime file', RUNTIME], ['a module of the runtime', MODULE], ['one of our scripts', SCRIPT], ['the stylesheet', STYLE], ['every new file', /^\/(r|_framework)\//]].map(([what, re]) => async () => {
    let since = null; const late = new Set();
    const s = await serve(0, n => { if (!re.test(n)) return null; since ??= Date.now(); if (Date.now() - since < 5000) { late.add(n); return 'missing'; } late.delete(n); return null; });
    const p = await visit(s), drawn = await p.waitFor(DRAWN, 60000), tookMs = Date.now() - since; await sleep(1500);
    const failed = await p.ev(`sessionStorage.getItem('rb_failed')`), left = await p.ev(`sessionStorage.getItem('rm_boot_retry')`), bar = await p.ev(`getComputedStyle(document.getElementById('blazor-error-ui')).display`);
    // `late` is empty when every file that was missing has been fetched since: an app that starts without one is half broken.
    ok(`RB.21 ${what} missing for 5 s: the loading screen stays, and the app starts by itself and whole`, drawn && failed === null && late.size === 0 && s.missing.length > 0 && s.pages() >= 2 && s.pages() <= 3 && left === null && bar === 'none',
      `drawn ${drawn} after ${(tookMs / 1000).toFixed(1)} s, error page ${failed !== null}, never fetched ${[...late].length}, pages ${s.pages()}, tries kept ${left}, error bar ${bar}`);
    await p.close(); s.close();
  }),
  // RB.22: missing for good. A limited number of tries on one page, then the error page, and quiet.
  async () => {
    const s = await serve(0, n => SCRIPT.test(n) ? 'missing' : null), p = await visit(s);
    await sleep(8000);
    const waits = await p.ev(`!${FAILED} && !(${DRAWN}) && !!document.getElementById('boot')`);
    const said = await p.waitFor(FAILED, 120000), text = await words(p), asked = s.asked.length; await sleep(6000);
    ok('RB.22 a file missing for good: the loading screen, a limited number of tries, then the error page and no more requests', waits && said && /could not start/.test(text) && s.times(SCRIPT) === 1 + TRIES && s.pages() === 1 && s.asked.length === asked, `asked ${s.times(SCRIPT)} times, pages ${s.pages()}, requests after the error page ${s.asked.length - asked}`);
    s.answer = () => null; await tapReload(p);
    ok('RB.22b Reload on that page starts the app', await p.waitFor(DRAWN, 60000));
    await p.close(); s.close();
  },
  // RB.23: the check finds the file and the page that follows does not, again and again: the worst case for a loop.
  async () => {
    const s = await serve(0, (n, req) => !SCRIPT.test(n) ? null : req.headers['sec-fetch-dest'] === 'script' ? 'missing' : 'uncached'), p = await visit(s);
    const said = await p.waitFor(FAILED, 150000), pages = s.pages(); await sleep(6000);
    ok('RB.23 a file that is there when asked for and gone when the page loads: the reloads end', said && pages === 1 + TRIES && s.pages() === pages, `pages ${pages}, then ${s.pages()}`);
    await p.close(); s.close();
  },
  // RB.24: nothing to count the reloads with, so there is none.
  async () => {
    const s = await serve(0, n => SCRIPT.test(n) ? 'missing' : null), p = await visit(s, `Object.defineProperty(window, 'sessionStorage', { get() { throw new DOMException('blocked', 'SecurityError'); } });`);
    const said = await p.waitFor(FAILED, 20000); await sleep(4000);
    ok('RB.24 session storage blocked: the error page at once and no reload', said && s.pages() === 1 && s.times(SCRIPT) === 1, `pages ${s.pages()}, asked ${s.times(SCRIPT)} times`);
    await p.close(); s.close();
  },
  // RB.27: a start that has failed keeps saying why: the check for a start that hangs must not put its own guess over that a minute
  // later. From the error page on this page's clock runs 40 times as fast, so that minute passes within two of the check's 5 s turns,
  // and the page never counts as hidden, which would hold the check up.
  async () => {
    const s = await serve(0, n => SCRIPT.test(n) ? 'missing' : null);
    const p = await visit(s, `Object.defineProperty(window, 'sessionStorage', { get() { throw new DOMException('blocked', 'SecurityError'); } }); Object.defineProperty(document, 'hidden', { get: () => false });`);
    const said = await p.waitFor(FAILED, 20000), first = await words(p);
    await p.ev(`(() => { const real = Date.now.bind(Date), t0 = real(); Date.now = () => t0 + (real() - t0) * 40; return true; })()`);
    await sleep(12000);
    const then = await words(p);
    ok('RB.27 a start that failed keeps its reason, also after the minute a hanging start is given', said && /could not be downloaded/.test(first) && then === first, `first "${first.replace(/\s+/g, ' ')}", then "${then.replace(/\s+/g, ' ')}"`);
    await p.close(); s.close();
  },
  // RB.25: the network goes while it waits. A reload would lose the page to the browser's own.
  async () => {
    const s = await serve(0, n => SCRIPT.test(n) ? 'missing' : null), p = await visit(s);
    await p.waitFor(`document.getElementById('boot')?.classList.contains('retrying')`, 20000);
    const network = offline => p.send('Network.emulateNetworkConditions', { offline, latency: 0, downloadThroughput: -1, uploadThroughput: -1 });
    await p.send('Network.enable'); await network(true);
    const said = await p.waitFor(FAILED, 20000), text = await words(p), pages = s.pages();
    s.answer = () => null; await network(false); await tapReload(p);
    ok('RB.25 offline: the error page, no reload; back online, Reload starts the app', said && /could not start/.test(text) && pages === 1 && await p.waitFor(DRAWN, 60000), `pages ${pages}`);
    await p.close(); s.close();
  },
  // RB.26: a normal start, and a running app that cannot load a script.
  async () => {
    const s = await serve(0), p = await visit(s, `(() => { window.__retry = []; const set = Storage.prototype.setItem; Storage.prototype.setItem = function (k, v) { if (k === 'rm_boot_retry') window.__retry.push(v); return set.call(this, k, v); }; })();`);
    const drawn = await p.waitFor(DRAWN, 60000); await sleep(3000);
    const own = s.asked.filter(n => /^\/(r|_framework|lib)\//.test(n)), twice = own.filter((n, i) => own.indexOf(n) !== i), tried = await p.ev(`window.__retry.length`);
    ok('RB.26 a normal start: one page load, no file asked for twice, no try', drawn && s.pages() === 1 && twice.length === 0 && tried === 0, `pages ${s.pages()}, ${s.asked.length} requests, twice ${twice.join() || 'none'}, tries ${tried}`);
    await p.ev(`(() => { const e = document.createElement('script'); e.src = 'r/none/js/gone.js'; document.head.append(e); return true; })()`); await sleep(5000);
    ok('RB.26b a running app that cannot load a script does not reload or ask again', s.pages() === 1 && s.times(/gone[.]js$/) === 1 && await p.ev(DRAWN) && await p.ev(`window.__retry.length`) === 0, `pages ${s.pages()}, asked ${s.times(/gone[.]js$/)} times`);
    await p.close(); s.close();
  },
];
await Promise.all(starts.map(start => start()));
t0 = Date.now();
await R.send('Page.navigate', { url: URL_ });
const tabs = await R.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000);
const up = await R.waitFor(`['Connected','Loading history'].includes(document.querySelector('.conn-glyph')?.title)`, 30000);
ok('RB.2 a first visit starts and connects', tabs && up, `${((Date.now() - t0) / 1000).toFixed(1)} s`);
ok('RB.3 the history sync finishes', await waitSynced(R, 60000));
const TAG = Date.now().toString(36);
const who = await identity(R);
const heads = await R.ev(`[...document.querySelectorAll('.conv-card')].map(c => c.innerText)`);
// The channel a first visit starts with depends on its settings: LongFast is added when it is not there. A new channel is Direct.
const field = (sel, v) => R.ev(`(()=>{const i=document.querySelector(${JSON.stringify(sel)}); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(i, ${JSON.stringify(v)}); i.dispatchEvent(new Event('input',{bubbles:true})); return true})()`);
const addChannel = async (name, psk) => {
  await R.tab('Conversations');
  await R.ev(`document.querySelector('[data-testid=conv-add-channel]').click()`); await R.waitFor(`!!document.querySelector('[data-testid=channel-name]')`, 5000);
  await field('[data-testid=channel-name]', name); await field('[data-testid=channel-key]', psk); await sleep(300);
  await R.ev(`document.querySelector('[data-testid=channel-save]').click()`);
  await R.waitFor(`!!document.querySelector('[data-testid=share-dialog]')`, 10000);
  await R.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(500);
};
await R.tab('Conversations');
if (!(await R.ev(`[...document.querySelectorAll('.conv-card .conv-title')].some(t => t.textContent.trim() === 'LongFast')`))) await addChannel('LongFast', 'AQ==');
await openConversation(R, 'LongFast');
const has = (p, t, ms = 30000) => p.waitFor(`[...document.querySelectorAll('.conv-text')].some(e => e.textContent === ${JSON.stringify(t)})`, ms);
radio('nodeinfo', 'canon', 'RB31', 'Release Radio'); radio('text', 'canon', 'RB31', `to the release ${TAG}`);
ok('RB.4 LongFast, on Direct, shows a radio\'s text', await has(R, `to the release ${TAG}`), String(heads));

// A Direct text in a channel, both ways: sealed and opened by the trimmed build, and nothing of it on the air.
const mine = `from the release ${TAG}`, back = `to the release, Direct ${TAG}`;
const air = await listen();
await say(R, mine);
await openConversation(A, 'LongFast');
const there = await has(A, mine);
const sentAs = await R.ev(`[...document.querySelectorAll('[data-testid=conv-status]')].at(0)?.dataset.mode ?? null`);
ok('RB.5 a message it sends arrives in another browser', there);
await setSending(A, 'LongFast', 'direct'); await openConversation(A, 'LongFast');
await say(A, back);
const got = await has(R, back);
const onAir = air.heard().filter(h => h.gateway === who.node);
air.close();
const marked = await R.ev(`[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(back)})?.querySelector('[data-testid=msg-mode]')?.dataset.mode ?? null`);
ok('RB.20 a Direct text in a channel works between two people in the Release build: each reads the other\'s, marked Direct, and nothing of it is on the air',
  sentAs === 'direct' && there && got && marked === 'direct' && onAir.length === 0, JSON.stringify([sentAs, there, got, marked, onAir.map(h => h.topic)]));

// A channel text on Broadcast from the Release build is signed (HKDF and Ed25519 survive the trimming of BouncyCastle) and so alerts: a
// subscription the tool registers for the admin identity on a private channel the Release build adds (its notifications approved) gets one push.
const PRIV = `Rb${TAG}`, PSK = crypto.randomBytes(32).toString('base64'), EP = `rb${TAG}`, ADMIN = path.join(RUN, 'admin.key');
await addChannel(PRIV, PSK);
const allowed = askApproval('notifications', channelSpec(PRIV, PSK));
const subscribed = radioTry('pushsub', '--keyfile', ADMIN, '--endpoint', EP, '--channel', `${PRIV}:${PSK}`);
const chosen = await setSending(R, PRIV, 'broadcast', { number: 1 });
await openConversation(R, PRIV);
const alertsBefore = pushesFor(EP);
await say(R, `signed from the release ${TAG}`);
const alertEnd = Date.now() + 20000; let alerts = alertsBefore;
while (alerts < alertsBefore + 1 && Date.now() < alertEnd) { await sleep(500); alerts = pushesFor(EP); }
const signedAs = await R.ev(`[...document.querySelectorAll('[data-testid=conv-status]')].at(0)?.dataset.mode ?? null`);
ok('RB.15 a channel text sent on Broadcast from the Release build is signed and alerts a subscriber of the approved channel', allowed.code === 0 && subscribed.code === 0 && chosen && signedAs === 'broadcast' && alerts === alertsBefore + 1, JSON.stringify([allowed.out, subscribed.out, signedAs, alertsBefore, alerts]));
await openConversation(R, 'LongFast');
await R.ev(`[...document.querySelectorAll('.conv-sender')].find(e => e.innerText.includes('Release Radio'))?.click(); true`);
const detail = await R.waitFor(`document.querySelector('.node-detail')?.innerText.includes('Release Radio')`, 8000);
await R.ev(`document.querySelector('.node-back')?.click(); true`);
ok('RB.6 the name chip opens the sender, Back returns', detail && await R.waitFor(`!!document.querySelector('.conv-thread .conv-composer')`, 5000));
// Direct messages: a Release build is trimmed (BouncyCastle too, RelayMessenger.Client.csproj), so the crypto is checked here and not only in Debug.
const ridge = radioKey('RB31');
const delivered = t => R.waitFor(`[...document.querySelectorAll('.conv-bubble')].some(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(t)} && b.querySelector('[data-testid=conv-status]')?.innerText.trim() === 'Delivered to recipient')`, 20000);
await messageNode(R, ridge.node);
const fromRadio = `radio dm ${TAG}`, toRadio = `dm to the radio ${TAG}`;
const acked = await radioAsync('dm', 'canon', 'RB31', who.node.slice(1), who.pub, fromRadio, '--await', '6');
ok('RB.11 a radio\'s encrypted DM is read and acknowledged', await has(R, fromRadio) && acked.some(l => l.startsWith('ack None')), acked.join(' | '));
const listening = radioListen('canon', 'RB31', who.pub, 'ack', '--await', '14');
await listening.ready;
await say(R, toRadio);
const radioHas = await delivered(toRadio), heard = await listening.done;
ok('RB.12 its own DM is read by the radio and confirmed', radioHas && heard.some(l => l.startsWith('dm from') && l.includes(toRadio)), heard.join(' | '));
// Someone who joins now, so that this app hears their NodeInfo; a text from a proven web app makes the DM Direct.
const peer = await person(A_URL, 'Release Peer', 'PEER');
await openConversation(peer, 'LongFast'); await say(peer, `hello from a peer ${TAG}`);
await R.tab('Nodes');
const known = await R.waitFor(`[...document.querySelectorAll('.node-card')].some(c => c.innerText.includes(${JSON.stringify(peer.who.node)}))`, 20000);
const direct = `direct ${TAG}`;
await messageNode(R, peer.who.node);
await say(R, direct);
const mode = (await thread(R)).modeIcon?.mode, card = await openCard(peer, direct);
await approveRequest(peer);
ok('RB.13 a Direct message to another web app is read there and confirmed', known && mode === 'direct' && card && await has(peer, direct) && await delivered(direct), JSON.stringify([known, mode, card]));
await peer.close();
await R.ev(`document.querySelector('.conv-back')?.click(); true`); await openConversation(R, PRIV);
await R.ev(`(() => { const b = document.querySelector('.conv-thread .conv-share'); b?.focus(); b?.click(); return true; })()`); // a tap focuses the button, click() does not
ok('RB.19 Share draws its QR code; Escape closes the dialog and the focus is back on the button', await R.waitFor(`!!document.querySelector('dialog[open] [data-testid=share-qr] svg')`, 8000) && await (async () => {
  await R.send('Input.dispatchKeyEvent', { type: 'keyDown', key: 'Escape', code: 'Escape', windowsVirtualKeyCode: 27 }); await R.send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'Escape', code: 'Escape', windowsVirtualKeyCode: 27 });
  return R.waitFor(`!document.querySelector('dialog') && document.activeElement?.classList.contains('conv-share')`, 5000);
})(), await R.ev(`document.activeElement?.className + ' ' + !!document.querySelector('dialog')`));
await R.tab('Map');
ok('RB.7 the map starts', await R.waitFor(`!!document.querySelector('.maplibregl-canvas')`, 30000) && !(await R.ev(`/Could not load|can't show the map/.test(document.body.innerText)`)));

await sleep(3000); // saved
await R.send('Page.reload'); await sleep(1000);
await R.waitFor(`document.querySelectorAll('.conv-card').length > 0 || document.querySelectorAll('.app-tab').length > 0`, 60000);
await openConversation(R, 'LongFast');
const again = await identity(R);
await openConversation(R, 'LongFast');
ok('RB.8 a reload keeps the identity and the messages', again.node === who.node && await has(R, mine) && await has(R, `to the release ${TAG}`), `${who.node} ${again.node}`);
const blocked = await R.ev(`window.__csp ?? []`);
ok('RB.18 the security policy blocks nothing the app needs (map, history, messages, QR code)', Array.isArray(blocked) && blocked.length === 0, JSON.stringify(blocked).slice(0, 400));
const optional = ['/favicon.ico'];
const lost = missing.filter(m => !optional.includes(m));
const js = await R.ev(`performance.getEntriesByType('resource').map(e => new URL(e.name).pathname).filter(n => n.includes('/js/'))`);
const inRelease = n => n.startsWith(`/r/${stamps[0]}/js/`);
ok('RB.9 every script of ours comes from the release folder, the ones .NET imports too', js.some(n => n.includes('threadTop')) && js.every(inRelease), js.filter(n => !inRelease(n)).join(', ') || `${js.length} scripts`);
ok('RB.10 nothing was missing on the server and the app shows no error', lost.length === 0 && await R.ev(`(() => { const e = document.getElementById('blazor-error-ui'); return !e || getComputedStyle(e).display === 'none'; })()`), lost.join(', '));
await setSending(A, 'LongFast', 'broadcast'); // as the scripts after this one expect it
await R.close(); await A.close();
site.close();
fs.rmSync(DIR, { recursive: true, force: true });
done();
