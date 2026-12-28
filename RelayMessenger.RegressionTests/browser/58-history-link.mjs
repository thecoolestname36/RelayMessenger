// HL: a channel link that gives history from when it was made (docs/history-link-plan.md). A shares a position in a channel whose history is
// stored, makes a link and closes the app. B opens it later: A is on the map, what was sent since is there, and nothing older. With a link
// that has no history, or with one somebody changed, a newcomer is served from joining on. What the server takes is also tried by hand (the tool's
// webstream with --stamp). A link gives its history as well to somebody who is in the channel already, or while Relay Services are away.
import crypto from 'node:crypto';
import { open, ok, done, closeAll, sleep, directChannel, channelsInit, shareLocation, openCard, say, identity, askApproval, channelSpec, channelListen, waitSynced, channelLink, ownStamp, readStamp, movedStamp, named, linkNotes, thread, radioTry, A_URL, B_URL } from './lib.mjs';

const J = JSON.stringify, NAME = 'Link58', KEY = crypto.randomBytes(32).toString('base64'), OTHER = 'Other58', OKEY = crypto.randomBytes(32).toString('base64');
const none = () => channelsInit([directChannel('Own58', crypto.randomBytes(32).toString('base64'))]);
const texts = async p => (await thread(p)).texts;
const at = (link, url) => link.replace(new URL(A_URL).origin, new URL(url).origin);
const stampIn = link => link.split('&history=')[1] ?? '';
/** A fresh device opens a link and its thread. */
const join = async link => { const p = await open(at(link, B_URL), { context: true, seed: false, init: none() }); await openCard(p, NAME); await waitSynced(p); await openCard(p, NAME); return p; };
/** A person whose app shares its location in a channel, exactly, and has sent it once. */
async function sharer(name, short, channel, key) {
  const p = await named(A_URL, name, short, { context: true, seed: false, geo: { latitude: 40.005, longitude: -105.25 }, init: channelsInit([directChannel(channel, key, { PositionPrecision: 32, BroadcastPosition: true, PositionRequests: true })]) });
  const { targetInfo } = await p.send('Target.getTargetInfo'); // the permission belongs to the tab's own context
  const permission = setting => p.send('Browser.setPermission', { origin: new URL(A_URL).origin, browserContextId: targetInfo.browserContextId, permission: { name: 'geolocation' }, setting });
  await permission('granted');
  const sharing = await shareLocation(p) && await p.waitFor(`JSON.parse(localStorage.getItem('position_sent') || '[]').length === 1`, 10000);
  return { p, permission, sharing };
}
/** Lets a tab's calls to Relay Services (to one part of them) fail while `down()` says so. */
async function failing(p, down, part = '') {
  p.on('Fetch.requestPaused', r => { const fail = r.request.method !== 'OPTIONS' && down(); p.send(fail ? 'Fetch.failRequest' : 'Fetch.continueRequest', { requestId: r.requestId, ...(fail ? { errorReason: 'ConnectionFailed' } : {}) }); });
  await p.send('Fetch.enable', { patterns: [{ urlPattern: `*/api/v1/${part}*` }] });
}
const cloud = p => p.waitFor(`document.querySelector('.channel-history-cloud')?.classList.contains('bi-cloud-check-fill')`, 15000);
await closeAll();

const approved = [askApproval('history', channelSpec(NAME, KEY)), askApproval('history', channelSpec(OTHER, OKEY))];
// Paul shares his location too, and then his browser stops allowing it. HL.14 looks at him, once his last location is old.
const paul = await sharer('Paul Link', 'PAL', OTHER, OKEY);
await openCard(paul.p, OTHER); const paulReady = await cloud(paul.p);
await paul.permission('denied'); await paul.p.send('Emulation.clearGeolocationOverride');
const blockedAt = Date.now();

const { p: A, sharing } = await sharer('Brad Link', 'BRL', NAME, KEY);
const { pub } = await identity(A);
const sent = () => A.ev(`JSON.parse(localStorage.getItem('position_sent') || '[]')[0]?.At ?? null`);
await openCard(A, NAME); await say(A, 'hl58 before');
const firstSent = await sent();

// ---- Making one ----
const dialogOf = p => p.ev(`(() => { const q = t => document.querySelector('[data-testid=' + t + ']'), t = n => q(n)?.innerText.trim() ?? null; return { note: t('share-history'), ready: t('share-history-ready'), failed: t('share-history-failed'), asking: t('share-history-asking'), none: t('share-no-history'), create: !!q('share-create'), qr: !!q('share-qr'), url: q('share-link')?.querySelector('.share-link-url')?.textContent.trim() ?? null, danger: t('share-danger') }; })()`);
await cloud(A);
await A.ev(`document.querySelector('.conv-thread .conv-share').click()`);
await A.waitFor(`!!document.querySelector('[data-testid=share-dialog]')`, 5000);
const opened = await dialogOf(A);
ok('HL.1 where history is stored the share dialog says what a link will do and has none yet; the channel is told nothing',
  approved.every(a => a.code === 0) && sharing && /^History from now on\./.test(opened.note) && !opened.qr && !opened.url && /^A link to this channel contains its key\./.test(opened.danger) && (await linkNotes(A)).length === 0, J({ approved, sharing, opened }));
await A.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(400);
const link = await channelLink(A), stamp = stampIn(link);
const notes = await linkNotes(A);
ok('HL.2 "Create link" gives a link with the server\'s stamp, and the thread says where its history starts', /#channel=[^&]+&history=[\w-]{32}$/.test(link) && readStamp(stamp).link && notes.length === 1 && /^You shared a link · .+\nIts history starts here$/.test(notes[0]), J(notes));
const moved = await A.waitFor(`(JSON.parse(localStorage.getItem('position_sent') || '[]')[0]?.At ?? null) !== ${J(firstSent)}`, 10000);
ok('HL.3 A\'s location is sent again right after it', moved, J([firstSent, await sent()]));
await say(A, 'hl58 after');
await A.close();

// ---- Joining with it ----
const B = await join(link);
const there = await B.waitFor(`document.querySelector('.conv-messages')?.textContent.includes('hl58 after')`, 20000);
const first = await B.ev(`(() => { const all = [...document.querySelectorAll('.conv-messages > *')].filter(e => e.innerText.trim()); return all.at(-1)?.innerText.trim() ?? null; })()`); // the last in the markup is the top
ok('HL.4 B opens it while A is away: what was sent since is there and nothing older, and the first thing in the thread is who shared the link', there && !(await texts(B)).includes('hl58 before') && /^Brad Link shared a link · /.test(first), J([await texts(B), first]));
const own = await ownStamp(B, NAME, KEY);
ok('HL.5 B has a stamp of its own now, for the same time, and nothing of it counts as unread', !!own && !readStamp(own).link && readStamp(own).after === readStamp(stamp).after && !(await B.ev(`!!document.querySelector('.conv-card .conv-badge, .app-tab-badge')`)), J([own && readStamp(own), readStamp(stamp)]));
const placed = await B.waitFor(`(localStorage.getItem('node_db') || '').includes(${J(J(pub).slice(1, -1))})`, 15000);
await B.ev(`[...document.querySelectorAll('[data-testid=join-done]')].forEach(b => b.click()); true`); await sleep(500);
await B.tab('Map');
ok('HL.6 A is on B\'s map', placed && await B.waitFor(`document.querySelectorAll('.map-node-pin').length === 1`, 30000), J(placed));

// ---- Without history, or changed ----
const plain = link.split('&history=')[0], forged = `${plain}&history=${movedStamp(stamp)}`; // the same stamp, with a time long before
const [C, D] = await Promise.all([join(plain), join(forged)]);
await sleep(3000);
ok('HL.7 with a link without history, and with one whose time somebody moved back, the channel is joined and nothing from before is served', (await texts(C)).length === 0 && (await linkNotes(C)).length === 0 && (await texts(D)).length === 0 && (await linkNotes(D)).length === 0
  && await D.waitFor(`!localStorage.getItem('mesh_channels').includes('${stampIn(forged)}')`, 10000), J([await texts(C), await texts(D)]));
const theirs = await channelLink(D); await D.close();
const E = await join(theirs);
await sleep(2000);
ok('HL.8 whoever got no history cannot pass any on: their own link begins when they made it', (await linkNotes(E)).length === 1 && (await texts(E)).length === 0, J([await texts(E), await linkNotes(E)]));
await E.close();
/** How many stored packets somebody new gets who has the channel's key and shows this stamp. */
const served = (stamp, name = NAME, key = KEY) => Number(/(\d+) packets per start/.exec(radioTry('webstream', '--channel', `${name}:${key}`, '--side', 'direct', '--starts', '1', ...(stamp ? ['--stamp', stamp] : [])).out)?.[1] ?? -1);
const taken = { link: served(stamp), nothing: served(null), movedBack: served(movedStamp(stamp)), membersOfSomebodyElse: served(own), madeUp: served(crypto.randomBytes(24).toString('base64url')), otherChannel: served(stamp, OTHER, OKEY) };
ok('HL.9 the server takes the link\'s stamp from anybody with the channel\'s key, and no other: not one moved back, not another member\'s own, not one nobody made, not one for another channel',
  taken.link > 0 && Object.entries(taken).every(([what, n]) => what === 'link' || n === 0), J(taken));

// ---- The server does not answer ----
let away = true;
await failing(C, () => away, 'history/');
const before = (await linkNotes(C)).length;
await openCard(C, NAME);
await C.ev(`document.querySelector('.conv-thread .conv-share').click()`);
await C.waitFor(`!!document.querySelector('[data-testid=share-create]')`, 5000);
await C.ev(`document.querySelector('[data-testid=share-create]').click(); true`);
const failed = await C.waitFor(`!!document.querySelector('[data-testid=share-history-failed]')`, 15000), told = (await linkNotes(C)).length - before;
await C.ev(`document.querySelector('[data-testid=share-without-history]')?.click(); true`);
await C.waitFor(`!!document.querySelector('[data-testid=share-link]')`, 5000);
const without = await C.ev(`document.querySelector('[data-testid=share-link] .share-link-url')?.textContent.trim() ?? ''`);
ok('HL.10 while the server does not answer no link is made and the channel is told nothing; "Share without history" gives the plain link', failed && told === 0 && /#channel=[^&]+$/.test(without), J({ failed, told, plain: /#channel=[^&]+$/.test(without) }));
await C.clickExact('[data-testid=share-dialog] button', 'Close'); away = false;

// ---- A link to a channel that is here already ----
await say(C, 'hl58 later');
const mine = await texts(C);
await C.ev(`document.querySelector('.conv-back')?.click(); true`); await C.tab('Conversations');
await C.ev(`document.querySelector('[data-testid=conv-join-link]').click(); true`); await sleep(500);
await C.ev(`(() => { const a = document.querySelector('[data-testid=import-dialog] textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(a, ${J(at(link, B_URL))}); a.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`); await sleep(300);
await C.clickExact('[data-testid=import-dialog] button', 'Continue');
await C.waitFor(`document.querySelector('.conv-messages')?.textContent.includes('hl58 after')`, 20000);
const both = await texts(C);
await C.send('Page.reload'); await C.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(3000); await openCard(C, NAME); await sleep(1500);
const still = await texts(C), sorted = l => J([...l].sort());
ok('HL.11 a link with history opened by somebody who is in the channel already gives what was sent since it was made, beside what they have, also after a reload',
  J(mine) === J(['hl58 later']) && sorted(both) === sorted(['hl58 after', 'hl58 later']) && sorted(still) === sorted(both), J([mine, both, still]));
await C.close();

// ---- Two links while Relay Services are away ----
await openCard(B, NAME);
const second = await channelLink(B); await say(B, 'hl58 after the second'); await B.close();
const F = await open('about:blank', { context: true, seed: false });
await F.send('Page.enable'); await F.send('Page.addScriptToEvaluateOnNewDocument', { source: none() });
away = true; await failing(F, () => away);
for (const l of [link, second]) { await F.send('Page.navigate', { url: 'about:blank' }); await F.send('Page.navigate', { url: at(l, B_URL) }); await F.waitFor(`!!document.querySelector('.conv-thread .conv-composer')`, 60000); await sleep(2500); }
const waiting = (await F.ev(`JSON.parse(localStorage.getItem('mesh_channels')).find(c => c.Name === ${J(NAME)})?.LinkStamps ?? ''`)).split(' ');
away = false; await F.ev(`window.dispatchEvent(new Event('online')); true`);
const all = await F.waitFor(`['hl58 after', 'hl58 later', 'hl58 after the second'].every(t => [...document.querySelectorAll('.conv-text')].some(e => e.textContent === t))`, 90000);
ok('HL.12 two links opened while Relay Services are away: both wait, and the earlier one counts once they are back', waiting.length === 2 && waiting.includes(stamp) && waiting.includes(stampIn(second)) && all && !(await texts(F)).includes('hl58 before'), J([waiting.length, await texts(F)]));

// ---- Share before the server has said whether it stores the channel ----
await F.send('Page.addScriptToEvaluateOnNewDocument', { source: `try { localStorage.removeItem('approvals'); } catch {}` }); // nor does this device know it from before
away = true; await F.ev(`sessionStorage.removeItem('rm_view'); true`);
await F.send('Page.reload'); await F.waitFor(`document.querySelectorAll('#app .conv-card').length > 0`, 60000);
await F.ev(`[...document.querySelectorAll('.conv-card')].find(c => c.innerText.includes(${J(NAME)})).click(); true`);
const share = async () => { await F.ev(`document.querySelector('.conv-thread .conv-share').click(); true`); await F.waitFor(`!!document.querySelector('[data-testid=share-dialog]')`, 5000); return dialogOf(F); };
await F.waitFor(`!!document.querySelector('.conv-thread .conv-share')`, 10000);
const early = await share();
await F.waitFor(`!document.querySelector('[data-testid=share-history-asking]')`, 10000);
const unknown = await dialogOf(F);
await F.clickExact('[data-testid=share-dialog] button', 'Close'); away = false; await F.ev(`window.dispatchEvent(new Event('online')); true`);
const back = await F.waitFor(`document.querySelector('.channel-history-cloud')?.classList.contains('bi-cloud-check-fill')`, 90000), later = await share();
ok('HL.13 Share, tapped before the server has said whether it stores the channel: no link until then; without an answer a plain one that says it gives no history; once it is known, one with history can be made',
  early.asking !== null && !early.url && !early.qr && /#channel=[^&]+$/.test(unknown.url) && unknown.none !== null && back && later.create && !later.url, J([early, unknown, later]));
await F.close();

// ---- A location that is not current ----
await sleep(Math.max(0, blockedAt + 65000 - Date.now()));
const heard = channelListen(OTHER, OKEY, 14); await heard.ready;
await openCard(paul.p, OTHER);
const made = await channelLink(paul.p), lines = await heard.done;
ok('HL.14 Paul\'s browser has stopped allowing his location: his link gives history, and his last location is not sent as if it were a new one',
  paul.sharing && paulReady && /&history=/.test(made) && lines.some(l => l.startsWith('got share ')) && !lines.some(l => l.startsWith('got pos ')), J(lines));
await paul.p.close();
done();
