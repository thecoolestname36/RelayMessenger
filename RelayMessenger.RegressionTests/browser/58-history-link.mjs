// HL: a channel link that gives history from when it was made (docs/history-link-plan.md). A shares a position in a channel whose history is
// stored, makes a link and closes the app. B opens it later: A is on the map, what was sent since is there, and nothing older. With a link
// that has no history, or with one somebody changed, B is served from joining on.
import crypto from 'node:crypto';
import { open, ok, done, closeAll, sleep, directChannel, channelsInit, shareLocation, openCard, say, identity, askApproval, channelSpec, waitSynced, channelLink, named, linkNotes, thread, A_URL, B_URL } from './lib.mjs';

const NAME = 'Link58', KEY = crypto.randomBytes(32).toString('base64');
const none = channelsInit([directChannel('Own58', crypto.randomBytes(32).toString('base64'))]);
const texts = async p => (await thread(p)).texts;
const at = (link, url) => link.replace(new URL(A_URL).origin, new URL(url).origin);
/** A fresh device opens a link and its thread. */
const join = async link => { const p = await open(at(link, B_URL), { context: true, seed: false, init: none }); await openCard(p, NAME); await waitSynced(p); return p; };
await closeAll();

const approved = askApproval('history', channelSpec(NAME, KEY));
const A = await named(A_URL, 'Brad Link', 'BRL', { context: true, seed: false, geo: { latitude: 40.005, longitude: -105.25 }, init: channelsInit([directChannel(NAME, KEY, { PositionPrecision: 32, BroadcastPosition: true, PositionRequests: true })]) });
const { targetInfo } = await A.send('Target.getTargetInfo'); // the permission belongs to the tab's own context
await A.send('Browser.grantPermissions', { origin: new URL(A_URL).origin, browserContextId: targetInfo.browserContextId, permissions: ['geolocation'] });
const { pub } = await identity(A);
const sent = () => A.ev(`JSON.parse(localStorage.getItem('position_sent') || '[]')[0]?.At ?? null`);
const sharing = await shareLocation(A) && await A.waitFor(`JSON.parse(localStorage.getItem('position_sent') || '[]').length === 1`, 10000);
await openCard(A, NAME); await say(A, 'hl58 before');
const firstSent = await sent();

// ---- Making one ----
const dialog = () => A.ev(`(() => { const q = t => document.querySelector('[data-testid=' + t + ']'); return { note: q('share-history')?.innerText.trim() ?? null, ready: q('share-history-ready')?.innerText.trim() ?? null, failed: q('share-history-failed')?.innerText.trim() ?? null, qr: !!q('share-qr'), url: q('share-link')?.querySelector('.share-link-url')?.textContent.trim() ?? null, danger: q('share-danger')?.innerText.trim() ?? null }; })()`);
await A.waitFor(`document.querySelector('.channel-history-cloud')?.classList.contains('bi-cloud-check-fill')`, 15000);
await A.ev(`document.querySelector('.conv-thread .conv-share').click()`);
await A.waitFor(`!!document.querySelector('[data-testid=share-dialog]')`, 5000);
const opened = await dialog();
ok('HL.1 where history is stored the share dialog says what a link will do and has none yet; the channel is told nothing',
  approved.code === 0 && sharing && /^History from now on\./.test(opened.note) && !opened.qr && !opened.url && /^A link to this channel contains its key\./.test(opened.danger) && (await linkNotes(A)).length === 0, JSON.stringify({ approved, sharing, opened }));
await A.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(400);
const link = await channelLink(A);
const notes = await linkNotes(A);
ok('HL.2 "Create link" gives a link with a key of its own, and the thread says where its history starts', /#channel=[^&]+&history=[\w-]{43}$/.test(link) && notes.length === 1 && /^You shared a link · .+\nIts history starts here$/.test(notes[0]), JSON.stringify(notes));
const moved = await A.waitFor(`(JSON.parse(localStorage.getItem('position_sent') || '[]')[0]?.At ?? null) !== ${JSON.stringify(firstSent)}`, 10000);
ok('HL.3 A\'s location is sent again right after it', moved, JSON.stringify([firstSent, await sent()]));
await say(A, 'hl58 after');
await A.close();

// ---- Joining with it ----
const B = await join(link);
const there = await B.waitFor(`document.querySelector('.conv-messages')?.textContent.includes('hl58 after')`, 20000);
const first = await B.ev(`(() => { const all = [...document.querySelectorAll('.conv-messages > *')].filter(e => e.innerText.trim()); return all.at(-1)?.innerText.trim() ?? null; })()`); // the last in the markup is the top
ok('HL.4 B opens it while A is away: what was sent since is there and nothing older, and the first thing in the thread is who shared the link', there && !(await texts(B)).includes('hl58 before') && /^Brad Link shared a link · /.test(first), JSON.stringify([await texts(B), first]));
ok('HL.5 the key is used up, and nothing of it counts as unread', await B.waitFor(`!localStorage.getItem('mesh_channels').includes(${JSON.stringify(link.split('history=')[1])})`, 10000) && !(await B.ev(`!!document.querySelector('.conv-card .conv-badge, .app-tab-badge')`)));
const placed = await B.waitFor(`(localStorage.getItem('node_db') || '').includes(${JSON.stringify(JSON.stringify(pub).slice(1, -1))})`, 15000);
await B.ev(`[...document.querySelectorAll('[data-testid=join-done]')].forEach(b => b.click()); true`); await sleep(500);
await B.tab('Map');
ok('HL.6 A is on B\'s map', placed && await B.waitFor(`document.querySelectorAll('.map-node-pin').length === 1`, 30000), JSON.stringify(placed));
await B.close();

// ---- Without history, or changed ----
const plain = link.split('&history=')[0], forged = `${plain}&history=${crypto.randomBytes(32).toString('base64url')}`;
const [C, D] = await Promise.all([join(plain), join(forged)]);
await sleep(3000);
ok('HL.7 with a link without history, and with a key nobody made, the channel is joined and nothing from before is served', (await texts(C)).length === 0 && (await linkNotes(C)).length === 0 && (await texts(D)).length === 0 && (await linkNotes(D)).length === 0
  && await D.waitFor(`!localStorage.getItem('mesh_channels').includes('${forged.split('history=')[1]}')`, 10000), JSON.stringify([await texts(C), await texts(D)]));
await openCard(D, NAME);
const own = await channelLink(D); await D.close();
const E = await join(own);
await sleep(2000);
ok('HL.8 whoever got no history cannot pass any on: their own link begins when they made it', (await linkNotes(E)).length === 1 && (await texts(E)).length === 0, JSON.stringify([await texts(E), await linkNotes(E)]));
await E.close();

// ---- The server does not answer ----
await C.send('Fetch.enable', { patterns: [{ urlPattern: '*/api/v1/history/links' }] });
C.on('Fetch.requestPaused', r => C.send('Fetch.failRequest', { requestId: r.requestId, errorReason: 'ConnectionFailed' }));
const before = (await linkNotes(C)).length;
await openCard(C, NAME);
await C.ev(`document.querySelector('.conv-thread .conv-share').click()`);
await C.waitFor(`!!document.querySelector('[data-testid=share-create]')`, 5000);
await C.ev(`document.querySelector('[data-testid=share-create]').click(); true`);
const failed = await C.waitFor(`!!document.querySelector('[data-testid=share-history-failed]')`, 15000), told = (await linkNotes(C)).length - before;
await C.ev(`document.querySelector('[data-testid=share-without-history]')?.click(); true`);
await C.waitFor(`!!document.querySelector('[data-testid=share-link]')`, 5000);
const without = await C.ev(`document.querySelector('[data-testid=share-link] .share-link-url')?.textContent.trim() ?? ''`);
ok('HL.9 while the server does not answer no link is made and the channel is told nothing; "Share without history" gives the plain link', failed && told === 0 && /#channel=[^&]+$/.test(without), JSON.stringify({ failed, told, plain: /#channel=[^&]+$/.test(without) }));
await C.close();
done();
