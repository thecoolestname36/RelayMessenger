// UR: the app stays usable while a large history stream runs (docs/history-sync-plan.md §6 and §11 step "UI
// responsiveness under a large stream"). A is the relay admin; it has the history of several channels on Broadcast and of its messages
// with three radios approved, then its tab goes
// away (about:blank) while about 5,000 packets (texts, positions, NodeInfos, telemetry and DMs) are published on them,
// so a large hole builds up on the server. The tab then comes back with the CPU slowed 4x (about a phone), connects, and
// streams the hole. During that stream a recorder in the page keeps the long tasks, and a probe repeatedly switches tabs,
// opens a thread and scrolls it, timing each in the page: click -> the new view's element exists; scroll -> the next
// requestAnimationFrame.
//
// The fake radio tool (Program.cs) is one process per packet, far too slow for thousands, so this script is its own
// radio: a minimal MQTT 3.1.1 publisher with the same packet recipes as Program.cs (seeded keys, AES-CTR channel packets,
// PKI direct messages). Like the tool it refuses any relay that is not on this machine, and the radio login is read at run
// time from the relay's appsettings.Development.json (never printed). Needs only a running stack: A gets the run's admin key.
//
// The targets (docs/history-sync-plan.md §11 G6) are for the Release build: no long task over about 100 ms, a tab switch,
// a thread open and a scroll answered within about 200 ms. The stack runs the Debug build, two to three times slower and
// noisier, so the limits here are 300 ms: they catch a real regression (the node database save froze this build for
// 600-1,300 ms). To judge a change, measure a Release build: A_URL points the script at it. UR_RADIOS and UR_PACKETS
// (150 and 5,000) make the mesh larger.
import crypto from 'node:crypto';
import fs from 'node:fs';
import net from 'node:net';
import path from 'node:path';
import { approveRequest, open, sleep, ok, done, closeAll, identity, radioKey, openConversation, askHistory, broadcastChannel, pillCloud, syncState, waitSynced, throttleCpu, longTasks, drawAllNodes, LONGTASK_INIT, nodeOfKey, crc32, A_URL, RUN, REPO, drawAllMessages } from './lib.mjs';

const TAG = crypto.randomBytes(4).toString('hex');
const TOTAL = Number(process.env.UR_PACKETS ?? 5000);
const RADIOS = Number(process.env.UR_RADIOS ?? 150), PEERS = 3, THROTTLE = 4, LONGTASK_MAX = 300, RESPONSE_MAX = 300;

// ---- Staging in the browser: the admin identity, four private channels (new names each run), saved as the app stores them ----
const ADMIN_KEY = fs.readFileSync(path.join(RUN, 'admin.key'), 'utf8').trim();
const ADMIN_PUB = fs.readFileSync(path.join(RUN, 'admin.pub'), 'utf8').trim();
const adminIdentity = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: ADMIN_KEY }));
const CHANNELS = Array.from({ length: 4 }, (_, i) => ({ name: `Ur${TAG.slice(0, 4)}${'abcd'[i]}`, key: crypto.randomBytes(32) }));
const savedChannels = JSON.stringify(CHANNELS.map((c, i) => broadcastChannel(c.name, c.key.toString('base64'), i)));
const STAGE = `try { if (localStorage.getItem('staged26') !== '${TAG}') { localStorage.setItem('staged26', '${TAG}'); localStorage.setItem('mesh_identity', ${adminIdentity}); localStorage.setItem('mesh_channels', ${JSON.stringify(savedChannels)}); localStorage.setItem('mesh_participating', '1'); } } catch {}`;
// What the page records on its own clock (performance.now(), the same one the long task entries use): when the app first
// showed its tabs, and when the Connection icon's sync arrows (a history stream is running) appeared and went.
const RECORDER = `try { window.__ur = { ready: null, syncing: [] }; const sample = () => { const t = Math.round(performance.now()); const u = window.__ur; if (u.ready === null && document.querySelector('.app-tab')) u.ready = t; const on = !!document.querySelector('.conn-glyph .conn-sync'); const last = u.syncing[u.syncing.length - 1]; if (!last || last.on !== on) u.syncing.push({ t, on }); }; new MutationObserver(sample).observe(document, { subtree: true, childList: true }); } catch {}`;

// ---- The radio: Meshtastic packets and a bare MQTT publisher ----
const varint = n => { const b = []; n = Number(n); while (n > 127) { b.push((n % 128) | 128); n = Math.floor(n / 128); } b.push(n); return Buffer.from(b); };
const tag = (f, w) => varint(f * 8 + w);
const vint = (f, n) => Buffer.concat([tag(f, 0), varint(n)]);
const lenf = (f, b) => { b = typeof b === 'string' ? Buffer.from(b) : b; return Buffer.concat([tag(f, 2), varint(b.length), b]); };
const fix32 = (f, n) => { const b = Buffer.alloc(4); b.writeUInt32LE(n >>> 0); return Buffer.concat([tag(f, 5), b]); };
const sfix32 = (f, n) => { const b = Buffer.alloc(4); b.writeInt32LE(n); return Buffer.concat([tag(f, 5), b]); };
const hex = n => '!' + (n >>> 0).toString(16).padStart(8, '0');
const PORT = { text: 1, position: 3, nodeinfo: 4, telemetry: 67 };
const data = (port, payload) => Buffer.concat([vint(1, port), lenf(2, payload), vint(9, 1)]);

const PKCS8 = Buffer.from('302e020100300506032b656e04220420', 'hex'), SPKI = Buffer.from('302a300506032b656e032100', 'hex');
const xPrivate = raw => crypto.createPrivateKey({ key: Buffer.concat([PKCS8, raw]), format: 'der', type: 'pkcs8' });
const xPublic = raw => crypto.createPublicKey({ key: Buffer.concat([SPKI, raw]), format: 'der', type: 'spki' });
const radios = Array.from({ length: RADIOS }, (_, i) => {
  const priv = crypto.createHash('sha256').update('relaymessenger-regression-radio-ur' + i).digest(); // the tool's seeding, seed "ur<i>"
  const pub = crypto.createPublicKey(xPrivate(priv)).export({ format: 'der', type: 'spki' }).subarray(-32);
  return { i, priv, pub, node: crc32(pub), name: i < PEERS ? `UrPeer${i + 1}` : `UrNode${i}`, short: i < PEERS ? `UP${i + 1}` : `U${i}`.slice(0, 4) };
});
const me = { pub: Buffer.from(ADMIN_PUB, 'base64'), node: crc32(Buffer.from(ADMIN_PUB, 'base64')) };

const expandedKey = k => k; // the channels here use 32-byte keys, used as they are
const channelHash = c => { let h = 0; for (const b of Buffer.from(c.name)) h ^= b; for (const b of expandedKey(c.key)) h ^= b; return h; };
// AES-CTR, nonce = packet id (u64 LE) | from (u32 LE) | zero counter (big endian in the last four bytes), as Meshtastic.
const ctr = (key, plain, id, from) => {
  const iv = Buffer.alloc(16); iv.writeBigUInt64LE(BigInt(id)); iv.writeUInt32LE(from >>> 0, 8);
  const c = crypto.createCipheriv('aes-256-ctr', key, iv);
  return Buffer.concat([c.update(plain), c.final()]);
};
// PKI direct message: X25519, key = sha256(secret), AES-CCM with an 8-byte tag, nonce = id | extra | from | 0, extra nonce appended.
const pki = (senderPriv, recipientPub, plain, id, from) => {
  const key = crypto.createHash('sha256').update(crypto.diffieHellman({ privateKey: xPrivate(senderPriv), publicKey: xPublic(recipientPub) })).digest();
  const extra = crypto.randomBytes(4);
  const nonce = Buffer.alloc(13); nonce.writeUInt32LE(id >>> 0, 0); extra.copy(nonce, 4); nonce.writeUInt32LE(from >>> 0, 8);
  const c = crypto.createCipheriv('aes-256-ccm', key, nonce, { authTagLength: 8 });
  c.setAAD(Buffer.alloc(0), { plaintextLength: plain.length });
  const enc = Buffer.concat([c.update(plain), c.final()]);
  return Buffer.concat([enc, c.getAuthTag(), extra]);
};
let idCounter = crypto.randomInt(1, 1_000_000_000);
const nextId = () => ++idCounter;
const envelope = (packet, channelId, from) => Buffer.concat([lenf(1, packet), lenf(2, channelId), lenf(3, hex(from))]);
const channelPacket = (channel, radio, portPayload) => {
  const id = nextId();
  const packet = Buffer.concat([fix32(1, radio.node), fix32(2, 0xFFFFFFFF), vint(3, channelHash(channel)), lenf(5, ctr(channel.key, portPayload, id, radio.node)), fix32(6, id), fix32(7, Math.floor(Date.now() / 1000)), vint(9, 3), vint(15, 3)]);
  return { topic: `msh/US/2/e/${channel.name}/${hex(radio.node)}`, payload: envelope(packet, channel.name, radio.node) };
};
const directPacket = (radio, text) => {
  const id = nextId();
  const plain = data(PORT.text, Buffer.from(text));
  const packet = Buffer.concat([fix32(1, radio.node), fix32(2, me.node), fix32(6, id), vint(9, 3), vint(15, 3), lenf(5, pki(radio.priv, me.pub, plain, id, radio.node)), lenf(16, radio.pub), vint(17, 1)]);
  return { topic: `msh/US/2/e/PKI/${hex(radio.node)}`, payload: envelope(packet, 'PKI', radio.node) };
};
const nodeInfo = r => data(PORT.nodeinfo, Buffer.concat([lenf(1, hex(r.node)), lenf(2, r.name), lenf(3, r.short), vint(5, 43), lenf(8, r.pub)]));
const position = (r, rnd) => data(PORT.position, Buffer.concat([sfix32(1, Math.round((39.9 + 0.3 * rnd()) * 1e7)), sfix32(2, Math.round((-105.5 + 0.4 * rnd()) * 1e7)), fix32(4, Math.floor(Date.now() / 1000))]));
const telemetry = rnd => data(PORT.telemetry, Buffer.concat([fix32(1, Math.floor(Date.now() / 1000)), lenf(2, Buffer.concat([vint(1, 20 + Math.floor(80 * rnd())), vint(5, Math.floor(1e5 * rnd()))]))]));
const WORDS = 'mesh relay signal repeater hop node channel antenna battery range ridge valley tower north south east west status check copy ok weather trail summit camp radio'.split(' ');
const sentence = (n, rnd) => `ur ${n}: ` + Array.from({ length: 3 + Math.floor(rnd() * 12) }, () => WORDS[Math.floor(rnd() * WORDS.length)]).join(' ');
const seeded = seed => () => { seed = (seed * 1664525 + 1013904223) >>> 0; return seed / 2 ** 32; };

/** The relay's radio login: RADIO_USER / RADIO_PASS, else RelayAuth:Device in appsettings.Development.json (comments allowed). Never printed. */
function radioLogin() {
  if (process.env.RADIO_USER && process.env.RADIO_PASS) return [process.env.RADIO_USER, process.env.RADIO_PASS];
  let text = fs.readFileSync(path.join(REPO, 'src', 'RelayMessenger.Server.RelayBroker', 'appsettings.Development.json'), 'utf8');
  text = text.replace(/("(?:\\.|[^"\\])*")|\/\/[^\n]*|\/\*[\s\S]*?\*\//g, (_, s) => s ?? '').replace(/,(\s*[}\]])/g, '$1');
  const d = JSON.parse(text).RelayAuth.Device;
  return [d.Username, d.Password];
}
/** Publishes the packets (QoS 0) on a local relay's radio port in one connection. */
async function publish(packets) {
  const [host, port] = (process.env.RADIO_HOST ?? '127.0.0.1:1883').split(':');
  if (!(host === 'localhost' || /^127\./.test(host) || host === '::1')) throw new Error(`RADIO_HOST ${host} is not a loopback address: the fake radio only talks to a local test relay.`);
  const [user, pass] = radioLogin();
  const str = s => { const b = Buffer.from(s); const l = Buffer.alloc(2); l.writeUInt16BE(b.length); return Buffer.concat([l, b]); };
  const sock = net.connect(Number(port ?? 1883), host);
  await new Promise((res, rej) => { sock.once('connect', res); sock.once('error', rej); });
  const connack = new Promise((res, rej) => { sock.once('data', d => (d[0] === 0x20 && d[3] === 0 ? res() : rej(new Error('CONNACK refused')))); });
  const vh = Buffer.concat([str('MQTT'), Buffer.from([4, 0xC2, 0, 60])]);
  const pl = Buffer.concat([str('ur-radio-' + TAG), str(user), str(pass)]);
  sock.write(Buffer.concat([Buffer.from([0x10]), varint(vh.length + pl.length), vh, pl]));
  await connack;
  for (let i = 0; i < packets.length; i += 250) {
    const chunk = packets.slice(i, i + 250).map(p => { const body = Buffer.concat([str(p.topic), p.payload]); return Buffer.concat([Buffer.from([0x30]), varint(body.length), body]); });
    if (!sock.write(Buffer.concat(chunk))) await new Promise(r => sock.once('drain', r));
  }
  const closed = new Promise(r => sock.once('close', r));
  sock.end(Buffer.from([0xE0, 0x00]));
  await closed;
}

// ---- Measuring in the page ----
const PROBE = `window.__urMeasure = (kind, arg) => new Promise(res => {
  const syncing = () => !!document.querySelector('.conn-glyph .conn-sync');
  const t0 = performance.now(), start = Math.round(t0);
  const finish = ms => res({ ms: ms === null ? null : Math.round(ms), start, end: Math.round(performance.now()), syncing: syncing() });
  const until = test => { const tick = () => { if (test()) return finish(performance.now() - t0); if (performance.now() - t0 > 8000) return finish(null); requestAnimationFrame(tick); }; tick(); };
  const tabs = {
    Nodes: () => !!document.querySelector('.nodes-split'),
    Settings: () => [...document.querySelectorAll('.pref-section-title')].some(e => e.textContent.trim() === 'Node'),
    Connection: () => [...document.querySelectorAll('.pref-section-title')].some(e => e.textContent.trim() === 'Relay Broker'),
    Conversations: () => !!document.querySelector('.conv-cards, .conv-thread'),
  };
  if (kind === 'tab') { [...document.querySelectorAll('.app-tab')].find(b => b.textContent.includes(arg))?.click(); until(tabs[arg]); }
  else if (kind === 'thread') { [...document.querySelectorAll('.conv-card')].find(c => c.innerText.includes(arg))?.click(); until(() => !!document.querySelector('.conv-thread .conv-messages .conv-bubble')); }
  else if (kind === 'scroll') { const el = document.querySelector('.conv-messages'); if (!el) return finish(null); el.scrollTop = arg === 0 ? 0 : el.scrollTop - arg; requestAnimationFrame(() => finish(performance.now() - t0)); }
});`;
const measure = (p, kind, arg) => p.ev(`window.__urMeasure(${JSON.stringify(kind)}, ${JSON.stringify(arg)})`);
const percentile = (xs, q) => { const s = [...xs].sort((a, b) => a - b); return s.length ? s[Math.min(s.length - 1, Math.ceil(q * s.length) - 1)] : 0; };

// ---- Setup: the history of four channels and of the messages with three radios is approved ----
await closeAll();
const A = await open(A_URL, { seed: false, init: STAGE + LONGTASK_INIT + RECORDER });
const mine = await identity(A);
const tool = radioKey('ur0'); // the tool's key for the same seed: this script's radios are the tool's
ok('UR.0 setup: A is the admin identity; the script\'s radios use the tool\'s seeded keys', mine.node === nodeOfKey(ADMIN_PUB) && tool.pub === radios[0].pub.toString('base64') && tool.node === hex(radios[0].node), `${mine.node}`);

const rnd = seeded(26);
const peers = radios.slice(0, PEERS);
await publish([...peers.map(r => channelPacket(CHANNELS[0], r, nodeInfo(r))), ...peers.map(r => directPacket(r, `hello from ${r.name}`))]);
await sleep(3000);
let kept = 0;
for (const name of [...CHANNELS.map(c => c.name), ...peers.map(r => r.name)]) {
  await openConversation(A, name);
  await approveRequest(A); // a DM from a radio is a request until it is approved; a request has no settings to ask from
  if (!(await pillCloud(A))?.stored) await askHistory(A); // an admin's own request is approved at once; on a used stack it may be approved already
  // The server has taken the app in once the cloud says stored: what is stored from then on is its to load.
  if (await A.waitFor(`!!document.querySelector('.conv-thread .channel-history-cloud.stored')`, 20000)) kept++;
}
ok('UR.1 the history of the four channels and the three message threads is approved and kept on the server', kept === CHANNELS.length + PEERS, `${kept} kept`);
// A live probe through the same recipes the flood uses: a text on a channel arrives, so the flood's encoding is the app's.
await openConversation(A, CHANNELS[0].name);
await publish([channelPacket(CHANNELS[0], radios[PEERS], data(PORT.text, Buffer.from(`probe ${TAG}`)))]);
ok('UR.2 the script\'s own packets are understood: a live text arrives in the thread', await A.waitFor(`document.body.innerText.includes('probe ${TAG}')`, 15000));
await waitSynced(A, 30000);

// ---- The hole: the tab goes away, the radios talk ----
await A.send('Page.navigate', { url: 'about:blank' });
await sleep(2000);
const flood = [];
const mix = { text: 0, position: 0, nodeinfo: 0, telemetry: 0, dm: 0 };
for (let i = 0; i < TOTAL - 1; i++) {
  const r = rnd();
  const sender = radios[PEERS + Math.floor(rnd() * (RADIOS - PEERS))];
  const channel = CHANNELS[rnd() < 0.5 ? 0 : 1 + Math.floor(rnd() * 3)]; // half of everything on the first channel, so its thread is long
  if (r < 0.10) { mix.text++; flood.push(channelPacket(channel, sender, data(PORT.text, Buffer.from(sentence(i, rnd))))); }
  else if (r < 0.55) { mix.position++; flood.push(channelPacket(channel, sender, position(sender, rnd))); }
  else if (r < 0.78) { mix.nodeinfo++; flood.push(channelPacket(channel, sender, nodeInfo(sender))); }
  else if (r < 0.94) { mix.telemetry++; flood.push(channelPacket(channel, sender, telemetry(rnd))); }
  else { mix.dm++; flood.push(directPacket(peers[Math.floor(rnd() * PEERS)], sentence(i, rnd))); }
}
flood.push(channelPacket(CHANNELS[0], radios[PEERS], data(PORT.text, Buffer.from(`last ${TAG}`))));
const staged = Date.now();
await publish(flood);
console.log(`staged ${flood.length} packets in ${Date.now() - staged} ms: ${JSON.stringify(mix)}`);
await sleep(2000);

// ---- The way back: CPU 4x slower from before the app starts, then probe while the stream runs ----
await throttleCpu(A, THROTTLE);
const wall0 = Date.now();
await A.send('Page.navigate', { url: A_URL });
const ready = await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 180000);
await A.ev(PROBE);
const samples = [];
const record = (what, r) => { if (r) samples.push({ what, ...r }); return r; };
const syncingState = () => A.ev(`(()=>{ const u = window.__ur; const last = u?.syncing[u.syncing.length - 1]; return { ready: u?.ready ?? null, on: !!last?.on, edges: u?.syncing.length ?? 0, now: Math.round(performance.now()) }; })()`);
let cycle = 0, quietSince = null, sawSyncing = false;
const deadline = Date.now() + 240000;
while (Date.now() < deadline) {
  const s = await syncingState();
  if (s.on) { sawSyncing = true; quietSince = null; } else if (sawSyncing) { quietSince ??= Date.now(); if (Date.now() - quietSince > 3000) break; }
  cycle++;
  for (const t of ['Nodes', 'Settings', 'Connection', 'Conversations']) { record('tab ' + t, await measure(A, 'tab', t)); await sleep(500); }
  await A.ev(`document.querySelector('.conv-back')?.click()`); await A.waitFor(`!!document.querySelector('.conv-card')`, 10000); await sleep(300);
  record('open thread', await measure(A, 'thread', CHANNELS[0].name)); await sleep(500);
  for (let k = 0; k < 3; k++) { record('scroll', await measure(A, 'scroll', 600)); await sleep(400); }
  await measure(A, 'scroll', 0);
  record('tab Nodes', await measure(A, 'tab', 'Nodes')); await sleep(500);
  record('tab Conversations', await measure(A, 'tab', 'Conversations')); await sleep(500);
}
const ur = await A.ev(`window.__ur`);
const readyAt = ur.ready;
const first = ur.syncing.find(e => e.on), lastOnIndex = ur.syncing.map(e => e.on).lastIndexOf(true), lastOff = lastOnIndex >= 0 ? ur.syncing[lastOnIndex + 1] : undefined;
ok('UR.3 the app starts under 4x CPU throttling, connects and shows the history stream (the Connection icon\'s sync arrows)', ready && !!first && !!lastOff, `ready ${readyAt} ms, syncing ${JSON.stringify(ur.syncing)}`);
if (!first || !lastOff) { await throttleCpu(A, 1); done(); }

// ---- Results ----
const winStart = first.t - 400, winEnd = lastOff.t; // the sync arrows show once a stream has run 0.4 s
const all = await longTasks(A);
const inWin = all.tasks.filter(t => t.start + t.duration >= winStart && t.start <= winEnd);
const d = inWin.map(t => t.duration);
const stats = { count: d.length, max: Math.max(0, ...d), p95: percentile(d, 0.95), total: d.reduce((a, b) => a + b, 0) };
const worst = [...inWin].sort((a, b) => b.duration - a.duration).slice(0, 5).map(t => `${t.duration} ms at +${t.start - winStart} ms`).join(', ');
console.log(`long tasks in the stream window (${winStart}..${winEnd} ms, ${((winEnd - winStart) / 1000).toFixed(1)} s): count ${stats.count}, max ${stats.max} ms, p95 ${stats.p95} ms, busy ${stats.total} ms; worst: ${worst || 'none'}`);
console.log(`long tasks over the whole load (including start-up): count ${all.count}, max ${all.max} ms`);
ok(`UR.4 no long task over ${LONGTASK_MAX} ms while the stream runs`, stats.max <= LONGTASK_MAX, `count ${stats.count}, max ${stats.max} ms, p95 ${stats.p95} ms (${worst})`);

const during = samples.filter(s => s.start >= winStart && s.start <= winEnd);
const byKind = pred => during.filter(pred);
const summary = list => `n=${list.length}, max ${Math.max(0, ...list.map(s => s.ms ?? 99999))} ms, p95 ${percentile(list.map(s => s.ms ?? 99999), 0.95)} ms, median ${percentile(list.map(s => s.ms ?? 99999), 0.5)} ms`;
const tabs = byKind(s => s.what.startsWith('tab ')), threads = byKind(s => s.what === 'open thread'), scrolls = byKind(s => s.what === 'scroll');
console.log(`probes in the stream window: ${during.length} of ${samples.length} (${cycle} rounds)`);
for (const name of ['tab Nodes', 'tab Settings', 'tab Connection', 'tab Conversations', 'open thread', 'scroll']) console.log(`  ${name}: ${summary(byKind(s => s.what === name))}`);
ok('UR.5 the probes ran during the stream (at least 5 tab switches, 2 thread opens, 6 scrolls)', tabs.length >= 5 && threads.length >= 2 && scrolls.length >= 6, `${tabs.length} / ${threads.length} / ${scrolls.length}`);
ok(`UR.6 a tab switch shows its view within ${RESPONSE_MAX} ms while the stream runs`, tabs.length > 0 && tabs.every(s => s.ms !== null && s.ms <= RESPONSE_MAX), summary(tabs));
ok(`UR.7 opening a thread shows its messages within ${RESPONSE_MAX} ms while the stream runs`, threads.length > 0 && threads.every(s => s.ms !== null && s.ms <= RESPONSE_MAX), summary(threads));
ok(`UR.8 a scroll is painted within ${RESPONSE_MAX} ms (the next animation frame) while the stream runs`, scrolls.length > 0 && scrolls.every(s => s.ms !== null && s.ms <= RESPONSE_MAX), summary(scrolls));

// ---- The stream finished: Up to date, and what it brought is there ----
const toUpToDate = (winEnd - readyAt) / 1000;
await throttleCpu(A, 1);
const synced = await waitSynced(A, 30000);
const row = await syncState(A, { stay: true });
ok('UR.9 the Connection row says "Up to date" when the stream is over', synced && row.state === 'uptodate', `${row.text}; the app showed its tabs at ${(readyAt / 1000).toFixed(1)} s, the stream ran ${((winEnd - winStart) / 1000).toFixed(1)} s, "Up to date" at ${toUpToDate.toFixed(1)} s after the tabs (${((Date.now() - wall0) / 1000).toFixed(0)} s wall clock including the probes' own pauses)`);
await A.tab('Nodes');
const nodes = Number((await A.ev(`document.querySelector('.nodes-stats')?.innerText`) ?? '').match(/(\d+)\s*total/)?.[1] ?? 0);
ok('UR.10 the stream brought the nodes: the Nodes list holds the radios', nodes >= RADIOS * 0.9, `${nodes} total of ${RADIOS} radios + A`);
const drawn = await A.ev(`document.querySelectorAll('.node-card').length`);
await drawAllNodes(A);
const drawnAll = await A.ev(`document.querySelectorAll('.node-card').length`);
ok('UR.11 the list draws its first cards only, and all of them once scrolled to the end', drawn < nodes && drawnAll === nodes, `${drawn}, then ${drawnAll} of ${nodes}`);
await openConversation(A, CHANNELS[0].name);
const text = await A.text(); // the newest: drawing older ones pushes nothing out
await drawAllMessages(A, 100);
const bubbles = await A.ev(`document.querySelectorAll('.conv-bubble').length`);
ok('UR.12 the first channel\'s thread holds the streamed texts, the newest included', bubbles >= 100 && text.includes(`last ${TAG}`), `${bubbles} messages`);
await A.close();
done();
