// HS: history approval and the load switch (docs/conversation-modes-plan.md §6, §7, docs/history-sync-plan.md). On a conversation's
// settings page (a channel's editor, a message's page) the History row asks an admin to have it stored; "Load history" is this device's
// own switch. History is synced, not fetched: the app streams the holes of every loaded conversation on each connect, so a switch decides
// whether a conversation is in the sync set, and turning it back on sets a starting point (fromMs = now) that older history never crosses.
// A member of a channel gets what was stored from the moment the server first saw it in the approved channel, so a newcomer gets nothing
// from before; taking an approval back deletes what is stored; either of two people ends the history of their messages.
// A is the admin (localhost, the run's admin key: an earlier script may have given A another identity), B a second user (127.0.0.1).
// Fake radios talk on private channels (new names every run) that are on Broadcast. Needs only a running stack.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { radioKey, approveRequest, open, sleep, ok, done, closeAll, identity, access, radio, openConversation, openAdmin, openHistory, closeHistory, historyState, pillCloud, askHistory, answerAsAdmin, approvalStatus, answerRequest, pendingRequests, messageNode, say, channelSpec, dmConversation, broadcastChannel, accentRgb, stubMapHost, waitSynced, loadingEarlier, A_URL, B_URL, RUN } from './lib.mjs';

const rnd = () => crypto.randomBytes(32).toString('base64');
const KEY = rnd(), RKEY = rnd(), JKEY = rnd();
const TAG = crypto.randomBytes(4).toString('hex');
// Names are new on every run (a rerun on the same stack finds nothing approved), at most 11 characters.
const NAME = `Hs${TAG.slice(0, 4)}`, ASK = `Rq${TAG.slice(0, 4)}`, JOIN = `Jn${TAG.slice(0, 4)}`;
const chans = JSON.stringify([broadcastChannel('LongFast', 'AQ==', 0), broadcastChannel(NAME, KEY, 1), broadcastChannel(ASK, RKEY, 2), broadcastChannel(JOIN, JKEY, 3)]);
// B has no JOIN channel: it joins it by a link. Staged once per run: a reopened tab keeps what the checks changed.
const chansB = JSON.stringify([broadcastChannel(NAME, KEY, 1), broadcastChannel(ASK, RKEY, 2)]);
const stage = (c, extra = '') => `try { if (localStorage.getItem('staged22') !== '${TAG}') { localStorage.setItem('staged22', '${TAG}'); ${extra} localStorage.setItem('mesh_channels', ${JSON.stringify(c)}); localStorage.setItem('mesh_participating', '1'); localStorage.removeItem('history_dm_choice'); localStorage.removeItem('history_sync'); } } catch {}`;
const KEYFILE = path.join(RUN, 'admin.key');
const ADMIN_KEY = fs.readFileSync(KEYFILE, 'utf8').trim();
const adminIdentity = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: ADMIN_KEY }));
const initA = stage(chans, `localStorage.setItem('mesh_identity', ${adminIdentity});`), initB = stage(chansB);
const opts = init => ({ seed: false, init });
const onChannel = (key = KEY, name = NAME) => ['--channel', `${name}:${key}`];

const saved = (p, name) => p.ev(`JSON.parse(localStorage.getItem('mesh_channels') || '[]').find(c => c.Name === ${JSON.stringify(name)}) ?? null`);
const threadText = p => p.ev(`document.querySelector('.conv-messages')?.textContent ?? ''`);
const click = (p, id) => p.ev(`(()=>{const e=document.querySelector('[data-testid=${id}]'); e?.click(); return !!e})()`);
const textOf = (p, id) => p.ev(`document.querySelector('[data-testid=${id}]')?.innerText.replace(/\\s+/g, ' ').trim() ?? null`);
const loadClick = p => click(p, 'history-load').then(() => sleep(800));
const muted = p => p.ev(`!!document.querySelector('[data-testid=history-load]')?.closest('.pref-switch')?.classList.contains('pref-switch-muted')`);
const stored = (p, ms = 20000) => p.waitFor(`!!document.querySelector('.conv-thread .channel-history-cloud.stored')`, ms);
const approval = (p, state, ms = 20000) => p.waitFor(`document.querySelector('[data-testid=history-approval]')?.dataset.state === '${state}'`, ms);
const loadShown = (p, ms = 20000) => p.waitFor(`!!document.querySelector('[data-testid=history-load]')`, ms);
const loadGone = (p, ms = 20000) => p.waitFor(`!document.querySelector('[data-testid=history-load]')`, ms);
/** A conversation card on the list: its preview line and unread badge (null when there is no such card). Goes back to the list first. */
async function card(p, t) {
  await p.ev(`document.querySelector('.conv-thread .conv-back')?.click()`);
  await p.tab('Conversations');
  return p.ev(`(()=>{const c=[...document.querySelectorAll('.conv-card')].find(c=>c.querySelector('.conv-title')?.textContent.trim() === ${JSON.stringify(t)}); return c ? { preview: c.querySelector('.conv-preview')?.textContent.trim() ?? '', badge: c.querySelector('.conv-badge')?.textContent.trim() ?? '', unread: c.classList.contains('unread') } : null})()`);
}
const chips = p => p.ev(`[...document.querySelectorAll('.map-node-chip')].map(e => e.textContent)`);
/** Opens the message thread whose card holds `name` (a channel card may name the same person in its preview). */
async function openMessage(p, name) {
  await p.ev(`document.querySelector('.conv-thread .conv-back')?.click()`);
  await p.tab('Conversations');
  await p.waitFor(`[...document.querySelectorAll('.conv-card[data-kind=message]')].some(c => c.innerText.includes(${JSON.stringify(name)}))`, 20000);
  await p.ev(`[...document.querySelectorAll('.conv-card[data-kind=message]')].find(c => c.innerText.includes(${JSON.stringify(name)}))?.click()`);
  await p.waitFor(`!!document.querySelector('.conv-thread .conv-composer')`, 10000);
  await sleep(1000);
}
/** The names of the conversations the admin's History storage list holds packets of (Connection → History). */
async function storedRows(p) {
  await openAdmin(p);
  await p.waitFor(`/packets stored/.test(document.querySelector('[data-testid=admin-history]')?.textContent ?? '')`, 15000);
  return p.ev(`[...document.querySelectorAll('[data-testid=admin-history] .conn-admin-row .pref-title')].map(e => e.textContent.trim())`);
}
/** Takes the history approval of the open settings page back ("Take back", then the question's button), or cancels the question. */
async function takeBack(p, confirm) {
  await p.waitFor(`!!document.querySelector('[data-testid=settings-take-back][data-what=history]')`, 10000);
  await p.ev(`document.querySelector('[data-testid=settings-take-back][data-what=history]')?.click()`);
  await p.waitFor(`!!document.querySelector('[data-testid=take-back-dialog]')`, 5000);
  const question = await textOf(p, 'take-back-dialog');
  await p.ev(confirm ? `document.querySelector('[data-testid=take-back-dialog] [data-testid=delete-confirm]')?.click()`
    : `[...document.querySelectorAll('[data-testid=take-back-dialog] button')].find(b => b.textContent.trim() === 'Cancel')?.click()`);
  await sleep(1500);
  return question;
}
/** Asks on the open settings page (the row's button and its confirm step), as whoever is signed in; returns the confirm step's words. */
async function askHere(p) {
  await click(p, 'history-ask');
  await p.waitFor(`!!document.querySelector('[data-testid=history-ask-yes]')`, 5000);
  const words = await textOf(p, 'history-ask-confirm');
  await click(p, 'history-ask-yes');
  return words;
}

await closeAll();
let A = await open(A_URL, opts(initA));
await stubMapHost(A);
let B = await open(B_URL, opts(initB));
const me = await identity(A), b = await identity(B);
ok('HS.0 setup: A is Admin, B is Anonymous; both have the private channel', (await access(A)) === 'Admin' && (await access(B)) === 'Anonymous' && !!(await saved(B, NAME)) && !!(await saved(A, NAME)), `${me.node} ${b.node}`);

// ---- Nothing stored, then approved by the admin ----
await openConversation(A, NAME);
const pill0 = await pillCloud(A);
await openHistory(A);
let h = await historyState(A);
await click(A, 'history-ask');
await A.waitFor(`!!document.querySelector('[data-testid=history-ask-confirm]')`, 5000);
const own = await textOf(A, 'history-ask-confirm');
await click(A, 'history-ask-no');
ok('HS.1 nothing stored: the status says so, there is no load switch, the admin\'s button reads Approve, the cloud is slashed, and the confirm step warns who can read (own key)',
  h.status === 'Not stored on the server.' && h.approval === 'none' && h.ask === 'Approve' && h.loadChecked === null && h.warning === null && /bi-cloud-slash/.test(pill0?.icon)
    && own.includes('Only this conversation\'s members can download its history from the server.') && !/default key/.test(own), JSON.stringify([h, pill0, own]));
await closeHistory(A);
ok('HS.1b A approves it (settings page → History → Approve → confirm): an admin\'s own request is approved at once', (await askHistory(A)) === 'approved');
await openHistory(A);
await loadShown(A);
h = await historyState(A);
ok('HS.2 approved: "Kept on the server for its members.", the load switch is there, on and enabled, no button asks', h.status === 'Kept on the server for its members.' && h.approval === 'approved' && h.ask === null && h.loadChecked === true && h.loadDisabled === false && !(await muted(A)), JSON.stringify(h));
await closeHistory(A);
const pill1 = await pillCloud(A);
ok('HS.2b the thread header\'s cloud is filled and green', /bi-cloud-check-fill/.test(pill1?.icon) && pill1.stored, JSON.stringify(pill1));

// ---- A member gets what is stored from when the server saw it in the approved channel ----
await openConversation(B, NAME);
const bJoined = await stored(B);
await B.close(); // B stays away while the radios talk, so what it shows later comes from the server (it has no saved copy)
radio('nodeinfo', 'canon', 'H1', 'Hist One', '--short', 'HS1', ...onChannel());
radio('text', 'canon', 'H1', 'hs22 first message', ...onChannel()); await sleep(2500);
B = await open(B_URL, opts(initB));
const synced = await waitSynced(B);
const first = await card(B, NAME);
ok('HS.3a B was in the approved channel and away when the text was sent: the stored history streams in by itself, and that time away is unread (the card shows the text and a badge of 1)', bJoined && synced && /hs22 first message/.test(first?.preview) && first.badge === '1', JSON.stringify(first));
await openConversation(B, NAME);
ok('HS.3 the thread holds it already (opening fetches nothing)', (await threadText(B)).includes('hs22 first message') && !(await loadingEarlier(B)), (await threadText(B)).slice(0, 80));
const pill2 = await pillCloud(B);
await openHistory(B);
h = await historyState(B);
await openAdmin(A);
const askedForName = (await pendingRequests(A)).filter(r => r.what === 'history' && r.text.includes(NAME));
ok('HS.3b B has asked nobody: the cloud is filled green, the status says kept, the switch is on, and B is offered no button to ask or to take back',
  /bi-cloud-check-fill/.test(pill2.icon) && pill2.stored && h.approval === 'approved' && h.status === 'Kept on the server for its members.' && h.loadChecked === true && h.ask === null && !h.canEnd
    && !(await B.ev(`!!document.querySelector('[data-testid=settings-take-back]')`)) && askedForName.length === 0, JSON.stringify([pill2, h, askedForName]));
await closeHistory(B);

// ---- Asking: a user asks, the admin denies, the user asks again, the admin approves; the open page follows ----
await openConversation(B, ASK);
await openHistory(B);
await B.ev(`window.__hs22 = 1`);
const confirm = await askHere(B);
ok('HS.4a asking first confirms, with who can read what is stored, and the button says it asks the admin', confirm.includes('Only this conversation\'s members can download its history from the server.') && confirm.includes('Ask the admin'), confirm);
await approval(B, 'pending');
await B.waitFor(`!!document.querySelector('[data-testid=history-cancel]')`, 5000); // the hub may tell of the request before the answer says that it is B's own
h = await historyState(B);
ok('HS.4b then it waits: "Waiting for the admin\'s approval.", nothing more to tap but "Cancel request"', h.approval === 'pending' && h.status === 'Waiting for the admin\'s approval.' && h.ask === null && h.canCancel && h.loadChecked === null, JSON.stringify(h));
await openAdmin(A);
let req = (await pendingRequests(A)).find(r => r.what === 'history' && r.text.includes(ASK));
ok('HS.4 the request reaches the admin: B\'s node, the channel and what is asked for', !!req && req.text.includes(b.node) && /History for/.test(req.text), JSON.stringify(req));
ok('HS.5a the admin denies', await answerRequest(A, 'history', ASK, 'deny'));
await approval(B, 'denied');
h = await historyState(B);
ok('HS.5 B\'s open settings page shows the denial at once, with no reload: "Not approved by the admin." and "Ask again"', h.approval === 'denied' && h.status === 'Not approved by the admin.' && h.ask === 'Ask again' && await B.ev(`window.__hs22 === 1`), JSON.stringify(h));
await askHere(B);
await approval(B, 'pending');
await openAdmin(A);
ok('HS.6a the admin approves the second request', await answerRequest(A, 'history', ASK));
await approval(B, 'approved');
const live = await loadShown(B);
h = await historyState(B);
ok('HS.6 the open page turns to kept with the load switch on, no reload, and the server says it is approved', live && h.approval === 'approved' && h.loadChecked === true && await B.ev(`window.__hs22 === 1`) && approvalStatus('history', channelSpec(ASK, RKEY)).out.startsWith('approved'), JSON.stringify(h));
await closeHistory(B);

// ---- Taking back: a question first, then what is stored is deleted and every member's page follows ----
await openConversation(B, NAME);
await openHistory(B);
await B.ev(`window.__hs22 = 1`);
const before = await storedRows(A);
await openConversation(A, NAME);
await openHistory(A);
const question = await takeBack(A, false);
h = await historyState(A);
ok('HS.7 "Take back" asks first, saying the stored history is deleted at once for all members; Cancel keeps it approved', /The server deletes the stored history at once, for all its members\. This can't be undone/.test(question) && h.approval === 'approved' && h.loadChecked === true, JSON.stringify([question, h]));
await takeBack(A, true);
await approval(A, 'denied');
h = await historyState(A);
ok('HS.8 taken back: "Not approved by the admin.", the load switch is gone, and the admin can approve again', h.status === 'Not approved by the admin.' && h.loadChecked === null && await A.ev(`!!document.querySelector('[data-testid=settings-approve][data-what=history]')`), JSON.stringify(h));
await closeHistory(A);
const after = await storedRows(A);
ok('HS.8b what was stored of the channel is deleted: the admin\'s storage list held it before and holds it no more', before.includes(NAME) && !after.includes(NAME), JSON.stringify({ before, after }));
const greyed = await loadGone(B);
h = await historyState(B);
ok('HS.9 B\'s open settings page follows with no reload: no load switch, "Not approved by the admin."', greyed && h.status === 'Not approved by the admin.' && await B.ev(`window.__hs22 === 1`), JSON.stringify(h));
ok('HS.9b and B\'s own choice is kept (nothing wrote "off")', (await saved(B, NAME)).LoadHistory !== false, JSON.stringify(await saved(B, NAME)));
await openConversation(A, NAME);
await openHistory(A);
await A.waitFor(`!!document.querySelector('[data-testid=settings-approve][data-what=history]')`, 10000);
await A.ev(`document.querySelector('[data-testid=settings-approve][data-what=history]')?.click()`);
const back = await loadShown(B);
ok('HS.9c A approves again: B\'s switch comes back on and enabled, live', back && await B.waitFor(`document.querySelector('[data-testid=history-load]')?.disabled === false && document.querySelector('[data-testid=history-load]').checked`, 20000));
await closeHistory(B);
ok('HS.9d B back in the thread: the pill cloud is filled', await B.waitFor(`document.querySelector('.channel-history-cloud')?.classList.contains('bi-cloud-check-fill')`, 15000));
await takeBack(A, true);
ok('HS.9e A takes it back again: the open thread\'s pill cloud turns slashed and grey without a reload', await B.waitFor(`document.querySelector('.channel-history-cloud')?.classList.contains('bi-cloud-slash')`, 20000) && await B.ev(`window.__hs22 === 1`));
await closeHistory(A);
answerAsAdmin('history', channelSpec(NAME, KEY));
await stored(B);

// ---- Loading off: nothing loads, live messages arrive; on again: nothing older, later ones load ----
await openHistory(B);
await loadClick(B);
h = await historyState(B);
const hollow = await pillCloud(B);
ok('HS.10 loading turned off: the switch is off in the muted green, still enabled; the pill cloud is the hollow green one',
  h.loadChecked === false && h.loadDisabled === false && await muted(B) && /Load history: off/.test(h.loadLabel) && (await saved(B, NAME)).LoadHistory === false, JSON.stringify([h, hollow]));
await closeHistory(B);
ok('HS.10b back in the thread the pill cloud is hollow and green', (await pillCloud(B)).icon.includes('bi-cloud-check ') && (await pillCloud(B)).stored, JSON.stringify(await pillCloud(B)));
await B.close();
radio('nodeinfo', 'canon', 'H2', 'Hist Two', '--short', 'HS2', ...onChannel());
radio('position', 'canon', 'H2', '40.0300', '-105.2900', ...onChannel());
radio('text', 'canon', 'H2', 'hs22 while off', ...onChannel()); await sleep(2500);
B = await open(B_URL, opts(initB));
await stubMapHost(B);
const syncedOff = await waitSynced(B);
const offCard = await card(B, NAME);
await openConversation(B, NAME); await sleep(2000);
ok('HS.11 loading off: the conversation is not in the sync set, so nothing streams for it (up to date, no loading row, no unread; the message sent while B was away is not there)',
  syncedOff && !(await loadingEarlier(B)) && offCard?.badge === '' && !(await threadText(B)).includes('hs22 while off'), JSON.stringify([offCard, (await threadText(B)).slice(0, 120)]));
radio('text', 'canon', 'H2', 'hs22 live while off', ...onChannel());
ok('HS.11b a live message still arrives in the open thread', await B.waitFor(`document.querySelector('.conv-messages')?.textContent.includes('hs22 live while off')`, 15000));
await B.tab('Map');
await B.waitFor(`window.relayMessenger?.meshMap?.inspect?.()?.styleReady === true`, 60000); await sleep(8000);
ok('HS.11c loading off: the map loads nothing for the channel (the position sent while B was away is not on it)', !(await chips(B)).includes('HS2'), JSON.stringify(await chips(B)));
const accent = await accentRgb(B);
await B.ev(`document.querySelector('.map-toolbar [aria-label="Layers"]').click()`); await sleep(600);
const mapCloud = await B.ev(`(()=>{const i=[...document.querySelectorAll('[data-testid=map-channels] .map-channel-name')].findIndex(e => e.textContent.trim() === ${JSON.stringify(NAME)}); const e=document.querySelector('[data-testid=map-channel-status-' + i + ']'); return e ? { icon: e.className, color: getComputedStyle(e).color, label: e.getAttribute('aria-label') } : null})()`);
ok('HS.11d the Layers panel shows the hollow green cloud for it ("stored, not loading")', /bi-cloud-check /.test(mapCloud?.icon) && mapCloud.color === accent && /not loading/.test(mapCloud.label), JSON.stringify(mapCloud));
await B.ev(`document.querySelector('.map-toolbar [aria-label="Layers"]').click()`);
await B.tab('Conversations');
await openConversation(B, NAME);
await openHistory(B);
await loadClick(B);
h = await historyState(B);
const fromMs = (await saved(B, NAME)).HistoryFromMs;
ok('HS.12 turned on again: the switch is on and bright, and that moment is saved as the new starting point (HistoryFromMs)', h.loadChecked === true && !(await muted(B)) && Number.isFinite(fromMs) && fromMs > 0, JSON.stringify([h, fromMs]));
await closeHistory(B);
const syncedOn = await waitSynced(B);
ok('HS.12b nothing older comes back: the starting point is "now", so the conversation joins with no hole to stream (up to date, no loading row); the thread still lacks what was sent while loading was off (what arrived live stays)',
  syncedOn && !(await loadingEarlier(B)) && !(await threadText(B)).includes('hs22 while off') && (await threadText(B)).includes('hs22 live while off'));
await B.send('Page.reload'); await B.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(5000);
const syncedReload = await waitSynced(B);
await openConversation(B, NAME); await sleep(1500);
ok('HS.12c nor after a reload (the connect hole reaches back past the starting point, but the server is asked for nothing older than it)', syncedReload && !(await threadText(B)).includes('hs22 while off'));
await B.tab('Map'); await B.waitFor(`window.relayMessenger?.meshMap?.inspect?.()?.styleReady === true`, 60000); await sleep(6000);
ok('HS.12d the map does not bring back the older position either', !(await chips(B)).includes('HS2'), JSON.stringify(await chips(B)));
// A text sent while B is away just before loading is turned on is inside the next connect hole (it reaches 60 s back past what B last heard),
// so only the starting point keeps it out.
await B.tab('Conversations');
await openConversation(B, NAME); await openHistory(B); await loadClick(B); await closeHistory(B); // off
await B.close();
radio('text', 'canon', 'H2', 'hs22 away before on', ...onChannel()); await sleep(2500);
B = await open(B_URL, opts(initB));
await stubMapHost(B);
await openConversation(B, NAME); await openHistory(B); await loadClick(B); await closeHistory(B); // on again: a newer starting point
await B.send('Page.reload'); await B.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(5000);
const syncedAgain = await waitSynced(B);
await openConversation(B, NAME); await sleep(1500);
ok('HS.12e a text from just before loading was turned on again does not come back either (it is inside the connect hole, but before the starting point)', syncedAgain && !(await threadText(B)).includes('hs22 away before on'), (await threadText(B)).slice(0, 160));
await B.close();
radio('nodeinfo', 'canon', 'H3', 'Hist Three', '--short', 'HS3', ...onChannel());
radio('position', 'canon', 'H3', '40.0400', '-105.3000', ...onChannel());
radio('text', 'canon', 'H3', 'hs22 after on', ...onChannel()); await sleep(2500);
B = await open(B_URL, opts(initB));
await stubMapHost(B);
const syncedLater = await waitSynced(B);
const laterCard = await card(B, NAME);
ok('HS.13a only the time away counts as unread: of everything B holds for the channel, just the text sent while it was away is unread', syncedLater && laterCard?.badge === '1' && /hs22 after on/.test(laterCard.preview), JSON.stringify(laterCard));
await openConversation(B, NAME);
ok('HS.13 later messages load: what was stored after the starting point streams in, what came before it still does not', (await threadText(B)).includes('hs22 after on') && !(await threadText(B)).includes('hs22 while off') && !(await threadText(B)).includes('hs22 away before on'), (await threadText(B)).slice(0, 160));
await B.tab('Map'); await B.waitFor(`window.relayMessenger?.meshMap?.inspect?.()?.styleReady === true`, 60000);
ok('HS.13b the map loads the later position and still not the older one', await B.waitFor(`[...document.querySelectorAll('.map-node-chip')].some(e => e.textContent === 'HS3')`, 30000) && !(await chips(B)).includes('HS2'), JSON.stringify(await chips(B)));
await B.tab('Conversations');

// ---- Asking turns loading on (a new starting point); a taking back leaves the switch as the user set it ----
await openConversation(B, NAME);
await openHistory(B);
await loadClick(B); // off
const beforeMs = (await saved(B, NAME)).HistoryFromMs;
answerAsAdmin('history', channelSpec(NAME, KEY), 'withdraw');
await approval(B, 'denied');
await sleep(1500);
await askHere(B);
await approval(B, 'pending');
answerAsAdmin('history', channelSpec(NAME, KEY));
await loadShown(B);
h = await historyState(B);
const afterMs = (await saved(B, NAME)).HistoryFromMs;
ok('HS.14 with loading off, asking again turns loading on with a new starting point (and the switch shows once approved)', h.loadChecked === true && !(await muted(B)) && afterMs > beforeMs, JSON.stringify([beforeMs, afterMs, h.loadChecked]));
await loadClick(B); // off
answerAsAdmin('history', channelSpec(NAME, KEY), 'withdraw');
await loadGone(B);
answerAsAdmin('history', channelSpec(NAME, KEY));
await loadShown(B);
ok('HS.14b taken back and approved again, the switch is still as B left it (off, muted)', (await historyState(B)).loadChecked === false && await muted(B));
await loadClick(B);
await closeHistory(B);

// ---- A newcomer: joining by a link asks nothing, and nothing from before joining is served ----
await openConversation(A, JOIN);
ok('HS.15a A approves history for another channel', (await askHistory(A)) === 'approved' && await stored(A));
radio('nodeinfo', 'canon', 'H1', 'Hist One', '--short', 'HS1', ...onChannel(JKEY, JOIN));
radio('text', 'canon', 'H1', 'hs22 join old', ...onChannel(JKEY, JOIN)); await sleep(2500);
await A.ev(`document.querySelector('.conv-thread .conv-share').click()`);
await A.waitFor(`!!document.querySelector('[data-testid=share-link] .share-link-url')`, 5000);
const link = await A.ev(`document.querySelector('[data-testid=share-link] .share-link-url').textContent.trim()`);
await A.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(500);
const linkFor = to => link.replace(new URL(A_URL).origin, new URL(to).origin);
const joinByLink = async () => {
  B = await open(linkFor(B_URL), opts(initB));
  const there = await B.waitFor(`document.querySelector('.conv-thread .conv-header-title')?.textContent.includes(${JSON.stringify(JOIN)})`, 20000);
  return there && await stored(B) && await waitSynced(B);
};
await B.close();
const joined = await joinByLink();
await sleep(2000);
await openAdmin(A);
const askedOnJoin = (await pendingRequests(A)).filter(r => r.text.includes(JOIN));
ok('HS.15 B joins by the link (no question, the channel\'s number with it): kept, nothing asked of the admin, and nothing from before B joined',
  joined && (await saved(B, JOIN))?.Number === 3 && !(await B.ev(`!!document.querySelector('[data-testid=invite-dialog]')`)) && askedOnJoin.length === 0 && !(await threadText(B)).includes('hs22 join old'),
  JSON.stringify({ joined, saved: await saved(B, JOIN), askedOnJoin, t: (await threadText(B)).slice(0, 120) }));
await B.close();
radio('text', 'canon', 'H1', 'hs22 join new', ...onChannel(JKEY, JOIN)); await sleep(2500);
B = await open(B_URL, opts(initB));
await waitSynced(B);
const newer = await card(B, JOIN);
await openConversation(B, JOIN);
ok('HS.15b what is stored after B joined reaches B after its time away (badge 1), still nothing from before', newer?.badge === '1' && (await threadText(B)).includes('hs22 join new') && !(await threadText(B)).includes('hs22 join old'), JSON.stringify([newer, (await threadText(B)).slice(0, 120)]));
// Removed from the device and added again: a member who was away gets everything since it first joined, already read.
await B.ev(`document.querySelector('[data-testid=channel-settings-button]').click()`); await sleep(800);
await click(B, 'channel-remove');
await B.waitFor(`!!document.querySelector('[data-testid=channel-remove-confirm]')`, 5000);
await click(B, 'channel-remove-confirm'); await sleep(1500);
const removed = !(await saved(B, JOIN));
await B.close();
radio('text', 'canon', 'H1', 'hs22 join away', ...onChannel(JKEY, JOIN)); await sleep(2500);
const rejoined = await joinByLink();
await B.waitFor(`document.querySelector('.conv-messages')?.textContent.includes('hs22 join away')`, 20000);
const texts = await threadText(B);
const again = await card(B, JOIN);
ok('HS.15c added again by the link: everything since B first joined streams in by itself, already read (the card shows the newest, no badge), still nothing from before', removed && rejoined && /hs22 join away/.test(again?.preview) && again.badge === '' && !again.unread && texts.includes('hs22 join new') && !texts.includes('hs22 join old'), JSON.stringify({ removed, again, texts: texts.slice(0, 160) }));
radio('text', 'canon', 'H1', 'hs22 join live', ...onChannel(JKEY, JOIN));
let afterJoin = null;
for (let i = 0; i < 30 && afterJoin?.badge !== '1'; i++) { await sleep(500); afterJoin = await card(B, JOIN); }
ok('HS.15d what comes after that is unread: a live text makes the badge 1', afterJoin?.badge === '1' && /hs22 join live/.test(afterJoin.preview), JSON.stringify(afterJoin));

// ---- A message with a radio: the settings page ----
radio('nodeinfo', 'canon', 'HD', 'Hs Direct', '--short', 'HSD'); await sleep(1500);
radio('dm', 'canon', 'HD', me.node.slice(1), me.pub, 'hs22 dm hello'); await sleep(2500);
await openMessage(A, 'Hs Direct');
await approveRequest(A); // a first DM, a radio's too, is a request until the user approves it
const dm = await A.ev(`(()=>{const b=document.querySelector('.conv-thread [data-testid=direct-settings-button]'); return { pill: !!b, cloud: !!b?.querySelector('.channel-history-cloud'), gear: !!b?.querySelector('.bi-gear'), mode: !!b?.querySelector('.mode-icon'), pin: !!b?.querySelector('.bi-geo-alt, .bi-geo-alt-fill'), lock: !!document.querySelector('.conv-thread .bi-lock-fill'), label: b?.getAttribute('aria-label') }})()`);
ok('HS.20 the message thread header has one settings pill with cloud, the mode\'s icon and gear (no location pin), no encryption lock', dm.pill && dm.cloud && dm.mode && dm.gear && !dm.pin && !dm.lock && /History: not stored/.test(dm.label), JSON.stringify(dm));
await openHistory(A);
const page = await A.ev(`({ title: document.querySelector('.pref-page-title')?.textContent.trim(), actions: !!document.querySelector('.pref-page-actions'), controls: !!document.querySelector('[data-testid=history-controls]'), footer: document.querySelector('[data-testid=approval-footer]')?.textContent.trim() })`);
h = await historyState(A);
ok('HS.21 its settings page has the other person\'s name as title, Back, no Save or other actions, and the same History row (nothing stored, no switch, Approve)',
  page.title === 'Hs Direct' && !page.actions && page.controls && page.footer === 'Only the two of you can read the stored messages.' && h.status === 'Not stored on the server.' && h.loadChecked === null && h.ask === 'Approve' && !h.canEnd, JSON.stringify([page, h]));
await closeHistory(A);
ok('HS.22 Back returns to the message thread (same title, in Conversations)', await A.ev(`document.querySelector('.conv-thread .conv-header-title')?.textContent.includes('Hs Direct') && document.querySelector('.app-bar-title')?.textContent.trim() === 'Conversations'`));
ok('HS.22b approving its history works from its page', (await askHistory(A)) === 'approved');
await openHistory(A);
await loadShown(A);
h = await historyState(A);
ok('HS.22c approved: "Kept on the server until both of you have it." (a message\'s words), the switch on, "End" offered', h.approval === 'approved' && h.status === 'Kept on the server until both of you have it.' && h.loadChecked === true && h.canEnd, JSON.stringify(h));
await loadClick(A);
ok('HS.22d turning loading off is saved on this device (history_dm_choice) and shows muted green', await muted(A) && /"Load":false|"load":false/.test(await A.ev(`localStorage.getItem('history_dm_choice') ?? ''`)), await A.ev(`localStorage.getItem('history_dm_choice') ?? ''`));
await loadClick(A);
await closeHistory(A);
// From the chat docked on the map: the page opens over the Map tab and Back returns to it with the thread.
await A.tab('Map');
const dock = () => A.ev(`document.querySelector('.map-toolbar [aria-label="Chat on the map"]').click()`).then(() => sleep(1500));
if (!(await A.ev(`!!document.querySelector('.map-chat')`))) await dock();
await A.ev(`[...document.querySelectorAll('.map-chat .conv-card')].find(c => c.innerText.includes('Hs Direct'))?.click()`); await sleep(2500);
await A.ev(`document.querySelector('.map-chat [data-testid=direct-settings-button]').click()`); await sleep(1500);
ok('HS.23 from the chat docked on the map the message\'s settings page opens', await A.ev(`document.querySelector('.pref-page-title')?.textContent.trim() === 'Hs Direct' && !!document.querySelector('[data-testid=history-controls]')`));
await A.ev(`document.querySelector('.pref-page-head .pref-back').click()`); await sleep(1500);
ok('HS.23b Back returns to the Map tab with the thread open in the docked chat', await A.ev(`document.querySelector('.app-bar-title')?.textContent.trim() === 'Map' && !!document.querySelector('.map-chat .conv-thread') && document.querySelector('.map-chat .conv-header-title')?.textContent.includes('Hs Direct')`));
await A.ev(`document.querySelector('.map-chat [data-testid=direct-settings-button]').click()`); await sleep(1500);
await A.ev(`history.back()`); await sleep(1500);
ok('HS.23c the browser\'s Back button does the same (the page is a history step)', await A.ev(`document.querySelector('.app-bar-title')?.textContent.trim() === 'Map' && document.querySelector('.map-chat .conv-header-title')?.textContent.includes('Hs Direct')`));
await dock(); // undock
await A.tab('Conversations');

// ---- A message whose other key is not known: no id, so no history and no notifications yet, said calmly ----
// A radio's text on LongFast makes the node known without its NodeInfo, so the app has no public key for it (the key inside an id never teaches it one).
radio('text', 'canon', 'HK22', `hs22 unkeyed ${TAG}`); await sleep(1500);
const unkeyed = radioKey('HK22');
// The node's details offer no "Message" without its key, but a tapped notification opens its thread all the same (the open link), as here.
const nodeNumber = parseInt(unkeyed.node.replace('!', ''), 16);
await A.send('Page.navigate', { url: 'about:blank' });
await A.send('Page.navigate', { url: `${A_URL}#open=${encodeURIComponent('d:' + nodeNumber)}` });
const dmOpened = await A.waitFor(`!!document.querySelector('.conv-thread [data-testid=direct-settings-button]')`, 60000);
await A.ev(`document.querySelector('[data-testid=direct-settings-button]')?.click()`); await sleep(2000);
const calm = await A.ev(`({ waiting: (document.body.innerText.match(/Waiting for this node's NODEINFO \\(public key\\)\\./g) ?? []).length, error: !!document.querySelector('[data-testid=history-error], [data-testid=notify-error]'), ask: !!document.querySelector('[data-testid=history-ask], [data-testid=notify-action]'), page: document.querySelector('.pref-page-title')?.textContent.trim() ?? null })`);
ok('HS.24 a message with a node whose public key the app does not know: its page says "Waiting for this node\'s NODEINFO (public key)." calmly (no error), and nothing can be asked for yet', dmOpened && calm.waiting >= 1 && !calm.error && !calm.ask, JSON.stringify({ ...calm, dmOpened }));
await A.ev(`document.querySelector('.pref-page-head .pref-back')?.click(); true`); await sleep(800);

// ---- Either of two people ends the history of their messages ----
// They hear each other on a channel (a web app's NodeInfo goes out before its first Broadcast), so their messages are Direct.
await openConversation(A, NAME); await say(A, `hs22 hi from A ${TAG}`); await sleep(2000);
await openConversation(B, NAME); await say(B, `hs22 hi from B ${TAG}`); await sleep(2000);
await messageNode(A, b.node);
await say(A, `hs22 to B ${TAG}`);
await openMessage(B, 'Admin');
await approveRequest(B);
const pair = dmConversation(me.pub, b.pub);
ok('HS.25a A, one of the two, asks for their history; an admin\'s own request is approved at once', (await askHistory(A)) === 'approved' && await stored(A) && await stored(B));
await openHistory(A);
await A.ev(`window.__hs22 = 1`);
await openHistory(B);
h = await historyState(B);
ok('HS.25b B, no admin, sees it kept and can end it', h.approval === 'approved' && h.status === 'Kept on the server until both of you have it.' && h.canEnd && h.ask === null, JSON.stringify(h));
await click(B, 'history-end');
await B.waitFor(`!!document.querySelector('[data-testid=history-end-confirm]')`, 5000);
const prompt = await textOf(B, 'history-end-confirm');
await click(B, 'history-end-yes');
await approval(B, 'none');
h = await historyState(B);
const ended = await approval(A, 'none');
const other = await historyState(A);
ok('HS.25c ending asks first, then both see it ended: B\'s page and A\'s open page say "Not stored on the server.", with no reload, and either can ask again',
  /The server deletes what it still holds of this conversation, for both of you\. Messages on your devices stay\. Either of you can ask again\./.test(prompt)
    && h.status === 'Not stored on the server.' && h.ask === 'Ask the admin' && ended && other.status === 'Not stored on the server.' && !other.canEnd && await A.ev(`window.__hs22 === 1`), JSON.stringify([prompt, h, other]));
// Asked again, by B this time; a text B writes while A is away waits on the server; ending deletes it.
await askHere(B);
await approval(B, 'pending');
answerAsAdmin('history', pair);
await approval(B, 'approved');
await closeHistory(B);
await stored(B);
await A.close();
await say(B, `hs22 held ${TAG}`); await sleep(2500);
const usage = () => radio('webusage', me.pub, b.pub, '--keyfile', KEYFILE);
const held = usage();
await openHistory(B);
await click(B, 'history-end');
await B.waitFor(`!!document.querySelector('[data-testid=history-end-yes]')`, 5000);
await click(B, 'history-end-yes');
await approval(B, 'none');
await sleep(1500);
const gone = usage();
A = await open(A_URL, opts(initA));
await waitSynced(A);
await openMessage(A, b.node.slice(-4));
await sleep(3000);
ok('HS.25d ending deletes what the server still held: a text that waited for A is gone from the server and never reaches A', /last keys [1-9]\d* nodes/.test(held) && /last keys 0 nodes 0$/.test(gone) && !(await threadText(A)).includes(`hs22 held ${TAG}`), JSON.stringify({ held, gone }));

// Leave the browsers as they were.
for (const p of [A, B]) await p.ev(`localStorage.removeItem('mesh_channels'); localStorage.removeItem('staged22'); localStorage.removeItem('history_dm_choice'); localStorage.removeItem('map_chat_docked'); true`);
done();
