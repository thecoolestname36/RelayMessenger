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
const missing = [];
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
let refuse = null; // a pattern of files that "cannot be fetched"
const server = http.createServer((req, res) => {
  const name = decodeURIComponent(new URL(req.url, URL_).pathname), f = path.join(WWW, name === '/' ? 'index.html' : name);
  if (refuse?.test(name)) { req.socket.destroy(); return; }
  if (!f.startsWith(WWW) || !fs.existsSync(f) || !fs.statSync(f).isFile()) { missing.push(name); res.writeHead(404).end(); return; }
  res.writeHead(200, { 'Content-Type': types[path.extname(f)] ?? 'application/octet-stream', ...headersOf(name) });
  fs.createReadStream(f).pipe(res);
}).listen(PORT, '127.0.0.1');
await new Promise((r, e) => { server.on('listening', r); server.on('error', e); });

const LOCAL = `(() => { window.__csp = []; document.addEventListener('securitypolicyviolation', e => window.__csp.push(e.violatedDirective + ' ' + e.blockedURI + ' ' + (e.sourceFile ?? ''))); })(); (() => { const Real = window.WebSocket; window.WebSocket = class extends Real { constructor(url, p) { if (!['127.0.0.1', 'localhost'].includes(new URL(url).hostname)) throw new Error('not a local relay: ' + url); super(url, p); } }; })();`;
await closeAll();
const A = await open(A_URL); // the Debug app, another user
const R = await open('about:blank', { app: false, seed: false, init: LOCAL }); // its own first start: Direct everywhere
await stubMapHost(R);
// RB.17 first: a first visit on which a runtime file cannot be fetched says so and offers Reload, which starts it.
refuse = /^\/_framework\/.*[.]wasm$/;
const F = await open('about:blank', { app: false, seed: false, init: LOCAL }); await F.send('Page.navigate', { url: URL_ });
const said = await F.waitFor(`document.getElementById('boot-failed')?.hidden === false`, 30000), words = await F.ev(`document.getElementById('boot-failed')?.innerText ?? ''`);
refuse = null; await F.ev(`document.getElementById('boot-reload')?.click(); true`);
ok('RB.17 a start that fails says so, and Reload starts the app', said && /could not start/.test(words) && await F.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000), words);
await F.close();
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
const optional = ['/favicon.ico', '/appsettings.Local.json']; // the app asks for the local settings file; a release has none (release-client.sh removes it)
const lost = missing.filter(m => !optional.includes(m));
const js = await R.ev(`performance.getEntriesByType('resource').map(e => new URL(e.name).pathname).filter(n => n.includes('/js/'))`);
const inRelease = n => n.startsWith(`/r/${stamps[0]}/js/`);
ok('RB.9 every script of ours comes from the release folder, the ones .NET imports too', js.some(n => n.includes('threadTop')) && js.every(inRelease), js.filter(n => !inRelease(n)).join(', ') || `${js.length} scripts`);
ok('RB.10 nothing was missing on the server and the app shows no error', lost.length === 0 && await R.ev(`(() => { const e = document.getElementById('blazor-error-ui'); return !e || getComputedStyle(e).display === 'none'; })()`), lost.join(', '));
await setSending(A, 'LongFast', 'broadcast'); // as the scripts after this one expect it
await R.close(); await A.close();
server.close();
fs.rmSync(DIR, { recursive: true, force: true });
done();
