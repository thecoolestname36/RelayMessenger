// HS: the history load switch and the keeper button (docs/history-switch-plan.md, docs/history-sync-plan.md). Two controls
// per conversation, on its settings page (a channel's editor, a direct message's page): "Load history" (this device only)
// and the keeper bookmark (asks the relay to store it). History is synced, not fetched: the app streams the holes of every
// loaded conversation on each connect, so a switch decides whether a conversation is in the sync set, and turning it back
// on sets a starting point (fromMs = now) that older history never crosses. A conversation that joins (first run, a new
// channel) gets its stored history already read. A is the admin (localhost), B a second user (127.0.0.1), anonymous at first. Fake radios talk
// on a private channel (a new name each run) that the admin keeps. Needs only a running stack: A is staged with the run's
// admin key (run/admin.key), because an earlier script may have given A another identity (12 reinstalls it).
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { radioKey, approveRequest, open, sleep, ok, done, closeAll, identity, access, radio, openConversation, openAdmin, openHistory, closeHistory, historyState, pillCloud, keepHistory, accentRgb, stubMapHost, waitSynced, loadingEarlier, A_URL, B_URL, RUN } from './lib.mjs';

const rnd = () => crypto.randomBytes(32).toString('base64');
const KEY = rnd(), JKEY = rnd(), JKEY2 = rnd(), RKEY = rnd(), DKEY = rnd();
const TAG = crypto.randomBytes(4).toString('hex');
// Names are new on every run (a rerun on the same stack finds no leftover keeps), at most 11 characters.
const NAME = `Hs${TAG.slice(0, 4)}`, JOIN = `Jn${TAG.slice(0, 4)}`, REM = `Rm${TAG.slice(0, 4)}`, ADD = `Ad${TAG.slice(0, 4)}`, RENAMED = `${NAME}b`;
const quiet = { PositionPrecision: 13, BroadcastPosition: false, PositionRequests: false };
const chans = JSON.stringify([{ Name: 'LongFast', Psk: 'AQ==', ...quiet }, { Name: NAME, Psk: KEY, ...quiet }, { Name: JOIN, Psk: JKEY, ...quiet }, { Name: REM, Psk: RKEY, ...quiet }, { Name: ADD, Psk: DKEY, ...quiet }]);
// B has no Join22 (it joins it by an invite), no Rem22 and no Add22 (it adds that one in Settings). Staged once per run: a reopened tab keeps what the checks changed.
const chansB = JSON.stringify([{ Name: 'LongFast', Psk: 'AQ==', ...quiet }, { Name: NAME, Psk: KEY, ...quiet }]);
const stage = (c, extra = '') => `try { if (localStorage.getItem('staged22') !== '${TAG}') { localStorage.setItem('staged22', '${TAG}'); ${extra} localStorage.setItem('mesh_channels', ${JSON.stringify(c)}); localStorage.setItem('mesh_participating', '1'); localStorage.removeItem('history_dm_choice'); } } catch {}`;
// A is the relay admin: its identity is the run's admin key (the names are kept for readable node lists).
const ADMIN_KEY = fs.readFileSync(path.join(RUN, 'admin.key'), 'utf8').trim();
const adminIdentity = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: ADMIN_KEY }));
const initA = stage(chans, `localStorage.setItem('mesh_identity', ${adminIdentity});`), initB = stage(chansB);
const opts = init => ({ seed: false, init });
const onChannel = (key = KEY, name = NAME) => ['--channel', `${name}:${key}`];

const leases = () => JSON.parse(fs.readFileSync(path.join(RUN, 'state', 'history.json'), 'utf8')).leases ?? [];
const hasLease = (ownerKey, channel) => leases().some(l => l.ownerKey === ownerKey && l.channel === channel);
const saved = (p, name) => p.ev(`JSON.parse(localStorage.getItem('mesh_channels') || '[]').find(c => c.Name === ${JSON.stringify(name)}) ?? null`);
const threadText = p => p.ev(`document.querySelector('.conv-messages')?.textContent ?? ''`);
const setValue = (p, sel, v) => p.ev(`(()=>{const i=document.querySelector(${JSON.stringify(sel)}); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(i, ${JSON.stringify(v)}); i.dispatchEvent(new Event('input',{bubbles:true})); return true})()`);
/** A conversation card on the list: its preview line and unread badge (null when there is no such card). Goes back to the list first. */
async function card(p, t) {
  await p.ev(`document.querySelector('.conv-thread .conv-back')?.click()`);
  await p.tab('Conversations');
  return p.ev(`(()=>{const c=[...document.querySelectorAll('.conv-card')].find(c=>c.innerText.includes(${JSON.stringify(t)})); return c ? { preview: c.querySelector('.conv-preview')?.textContent.trim() ?? '', badge: c.querySelector('.conv-badge')?.textContent.trim() ?? '', unread: c.classList.contains('unread') } : null})()`);
}
const chips = p => p.ev(`[...document.querySelectorAll('.map-node-chip')].map(e => e.textContent)`);
const keeperIs = (p, look) => p.waitFor(`document.querySelector('[data-testid=history-keeper]')?.classList.contains('hc-keeper-${look}')`, 30000);
const loadClick = p => p.ev(`document.querySelector('[data-testid=history-load]').click()`).then(() => sleep(800));
/** Taps the keeper button; returns the confirm step's text ('' when none). */
async function tapKeeper(p) {
  await p.waitFor(`document.querySelector('[data-testid=history-keeper]')?.disabled === false`, 15000);
  await p.ev(`document.querySelector('[data-testid=history-keeper]').click()`);
  await p.waitFor(`!!document.querySelector('[data-testid=history-keeper-confirm]')`, 3000);
  return (await p.ev(`document.querySelector('[data-testid=history-keeper-confirm]')?.innerText ?? ''`)).replace(/\s+/g, ' ');
}
const answer = async (p, yes) => { await p.ev(`document.querySelector('[data-testid=history-keeper-${yes ? 'yes' : 'no'}]').click()`); await sleep(2500); };
/** Opens the thread, then its settings page, taps the keeper (a keep: confirm text 'Keep history'; a release: 'Stop keeping'), and goes back. */
async function release(p, name) {
  await openConversation(p, name);
  await openHistory(p);
  await tapKeeper(p); await answer(p, true);
  const gone = await keeperIs(p, 'notkeeper');
  await closeHistory(p);
  return gone;
}
const keep = async (p, name) => { await openConversation(p, name); return keepHistory(p, 'Keep history'); };

await closeAll();
let A = await open(A_URL, opts(initA));
await stubMapHost(A);
let B = await open(B_URL, opts(initB));
const me = await identity(A), b = await identity(B);
ok('HS.0 setup: A is Admin, B is Anonymous; both have the private channel', (await access(A)) === 'Admin' && (await access(B)) === 'Anonymous' && !!(await saved(B, NAME)) && !!(await saved(A, NAME)), `${me.node} ${b.node}`);
await B.close(); // B stays away while the radios talk, so what it shows later comes from the relay (it has no saved copy)

// ---- The looks: nothing stored, then kept by the admin ----
await openConversation(A, NAME);
await openHistory(A);
let h = await historyState(A);
const greyBg = h.loadBg;
ok('HS.1 nothing stored: the load switch is grey, off and disabled (never muted green), the keeper is the yellow outline bookmark, the privacy warning is the own-key one',
  /Not stored on the server/.test(h.status) && h.loadChecked === false && h.loadDisabled === true && !h.loadMuted && h.keeperIcon.includes('bi-bookmark') && !h.keeperIcon.includes('fill')
    && h.keeperClass.includes('hc-keeper-notkeeper') && h.keeperColor === 'rgb(255, 193, 7)' && h.keeperDisabled === false && /Only this conversation's members can download its history from the server/.test(h.warning) && !/default key/.test(h.warning), JSON.stringify(h));
await closeHistory(A);
ok('HS.1b A keeps it (settings page → bookmark → Keep history)', await keepHistory(A, 'Keep history'));
await openHistory(A);
h = await historyState(A);
const accent = await accentRgb(A);
ok('HS.2 kept by the admin: the keeper is the filled bookmark in the accent green, the load switch is on (bright, enabled), the status and cloud say stored',
  h.keeperIcon.includes('bi-bookmark-fill') && h.keeperColor === accent && h.loadChecked === true && h.loadDisabled === false && !h.loadMuted && h.loadBg !== greyBg && /^Stored$/.test(h.status) && h.statusIcon.includes('bi-cloud-check-fill') && h.statusStored, JSON.stringify(h));
await closeHistory(A);
radio('nodeinfo', 'canon', 'H1', 'Hist One', '--short', 'HS1', ...onChannel());
radio('text', 'canon', 'H1', 'hs22 first message', ...onChannel()); await sleep(2500);

// ---- Anyone loads stored history; only keeping needs approval ----
B = await open(B_URL, opts(initB));
const asked = leases().length;
const synced = await waitSynced(B);
const first = await card(B, NAME);
ok('HS.3a B was away when the text was sent: the stored history streams in by itself, and that time away is unread (the card shows the text and a badge of 1)', synced && /hs22 first message/.test(first?.preview) && first.badge === '1', JSON.stringify(first));
await openConversation(B, NAME);
ok('HS.3 a not-approved user opens the stored channel: its history is already there (opening fetches nothing), and nobody was asked', (await threadText(B)).includes('hs22 first message') && !(await loadingEarlier(B)), (await threadText(B)).slice(0, 80));
const pill = await pillCloud(B);
await openHistory(B);
h = await historyState(B);
ok('HS.3b their pill cloud is filled green, the switch is on and enabled, the status says another user stores it, the keeper is yellow and enabled; nothing was asked of the admin',
  /bi-cloud-check-fill/.test(pill.icon) && pill.stored && h.loadChecked === true && h.loadDisabled === false && /Stored · by another user/.test(h.status) && h.keeperClass.includes('hc-keeper-notkeeper') && h.keeperDisabled === false
    && !/waiting/i.test(h.keeperLabel) && leases().length === asked, JSON.stringify([pill, h]));
await B.ev(`window.__hs22 = 1`);
const confirm = await tapKeeper(B);
ok('HS.4a tapping the yellow bookmark first confirms, saying it asks the admin, with the privacy warning', /sends a request to the admin/.test(confirm) && /Only this conversation's members can download its history from the server/.test(confirm), confirm);
await answer(B, true);
h = await historyState(B);
ok('HS.4b then the button is dimmed: waiting for approval', h.keeperClass.includes('hc-keeper-waiting') && h.keeperDisabled === true && /Waiting for approval/.test(h.note));
await openAdmin(A);
const req = (await A.ev(`document.querySelector('.conn-request')?.innerText`)) || '';
ok('HS.4 the request reaches the admin: B\'s node and the channel', req.includes(b.node) && req.includes(NAME), req);

// ---- A denial shows on the settings page that is open, without a reload ----
ok('HS.5a the admin denies', await A.clickText('.conn-request button', 'Deny'));
const denied = await B.waitFor(`/Not approved by the admin\\. Tap to ask again/.test(document.querySelector('[data-testid=history-keeper-note]')?.textContent ?? '')`, 20000);
h = await historyState(B);
ok('HS.5 B\'s open settings page shows the denial at once (the page watches the conversation): yellow and enabled again, "Tap to ask again", no reload',
  denied && h.keeperClass.includes('hc-keeper-notkeeper') && h.keeperDisabled === false && /Not approved by the admin/.test(h.status) && await B.ev(`window.__hs22 === 1`), JSON.stringify(h));

// ---- Asked again and approved: the bookmark turns green ----
await tapKeeper(B); await answer(B, true);
await openAdmin(A);
ok('HS.6a the admin approves the second request', await A.clickText('.conn-request button', 'Approve user')); await sleep(3000);
ok('HS.6 approval creates the keep and B\'s button turns green on the page that is open (B reconnects as Approved)', await keeperIs(B, 'keeper') && hasLease(b.pub, NAME), JSON.stringify(leases().filter(l => l.ownerKey === b.pub)));

// ---- Releasing: the confirm, and the load switch is left alone ----
const rel = await tapKeeper(B);
ok('HS.7 tapping the green bookmark confirms first: "If no one else keeps it, the history is deleted."', rel.includes('If no one else keeps it, the history is deleted.'), rel);
await answer(B, false);
h = await historyState(B);
ok('HS.7b Cancel keeps it: still the green bookmark, still a lease on the relay', h.keeperClass.includes('hc-keeper-keeper') && h.confirm === null && hasLease(b.pub, NAME));
await tapKeeper(B); await answer(B, true);
ok('HS.8 Stop keeping: the bookmark is yellow again, the lease is gone, and the load switch stayed on (A still keeps it)',
  await keeperIs(B, 'notkeeper') && !hasLease(b.pub, NAME) && (await historyState(B)).loadChecked === true && (await historyState(B)).loadDisabled === false);

// ---- The last keeper leaves: another user's open page and open thread turn grey without a reload ----
const aReleased = await release(A, NAME);
const greyed = await B.waitFor(`document.querySelector('[data-testid=history-load]')?.disabled === true`, 20000);
h = await historyState(B);
ok('HS.9 A (the last keeper) stops keeping: B\'s open settings page turns the load switch grey and the status "Not stored", no reload', aReleased && greyed && h.loadChecked === false && /Not stored on the server/.test(h.status) && h.statusIcon.includes('bi-cloud-slash') && await B.ev(`window.__hs22 === 1`), JSON.stringify(h));
ok('HS.9b the greyed switch kept B\'s saved choice (nothing wrote "off")', (await saved(B, NAME)).LoadHistory !== false, JSON.stringify(await saved(B, NAME)));
ok('HS.9c A keeps it again: B\'s switch comes back on and enabled, live', await keep(A, NAME) && await B.waitFor(`document.querySelector('[data-testid=history-load]')?.disabled === false && document.querySelector('[data-testid=history-load]').checked`, 20000));
await closeHistory(B);
ok('HS.9d B back in the thread: the pill cloud is filled', await B.waitFor(`document.querySelector('.channel-history-cloud')?.classList.contains('bi-cloud-check-fill')`, 15000));
await release(A, NAME);
ok('HS.9e A stops again: the open thread\'s pill cloud turns slashed and grey without a reload', await B.waitFor(`document.querySelector('.channel-history-cloud')?.classList.contains('bi-cloud-slash')`, 20000) && await B.ev(`window.__hs22 === 1`));
await keep(A, NAME);
await B.waitFor(`document.querySelector('.channel-history-cloud')?.classList.contains('bi-cloud-check-fill')`, 15000);

// ---- Loading off: nothing loads, live messages arrive; on again: nothing older, later ones load ----
await openHistory(B);
await loadClick(B);
h = await historyState(B);
const stored = await pillCloud(B);
ok('HS.10 loading turned off: the switch is off in the muted green (not grey, not bright), still enabled; the pill cloud is the hollow green one',
  h.loadChecked === false && h.loadDisabled === false && h.loadMuted && h.loadBg !== greyBg && /Load history: off/.test(h.loadLabel) && h.statusIcon.includes('bi-cloud-check') && !h.statusIcon.includes('fill') && (await saved(B, NAME)).LoadHistory === false, JSON.stringify([h, stored]));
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
ok('HS.12 turned on again: the switch is on and bright, and that moment is saved as the new starting point (HistoryFromMs)', h.loadChecked === true && !h.loadMuted && h.statusIcon.includes('bi-cloud-check-fill') && Number.isFinite(fromMs) && fromMs > 0, JSON.stringify([h, fromMs]));
await closeHistory(B);
const syncedOn = await waitSynced(B);
ok('HS.12b nothing older comes back: the starting point is "now", so the conversation joins with no hole to stream (up to date, no loading row); the thread still lacks what was sent while loading was off (what arrived live stays)',
  syncedOn && !(await loadingEarlier(B)) && !(await threadText(B)).includes('hs22 while off') && (await threadText(B)).includes('hs22 live while off'));
await B.send('Page.reload'); await B.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(5000);
const syncedReload = await waitSynced(B);
await openConversation(B, NAME); await sleep(1500);
ok('HS.12c nor after a reload (the connect hole reaches back past the starting point, but the relay streams nothing older than it)', syncedReload && !(await threadText(B)).includes('hs22 while off'));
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

// ---- Tapping the yellow bookmark also turns loading on (a new starting point), and releasing leaves loading alone ----
await openConversation(B, NAME);
await openHistory(B);
await loadClick(B);
const before = (await saved(B, NAME)).HistoryFromMs;
await sleep(1500);
await tapKeeper(B); await answer(B, true);
await keeperIs(B, 'keeper');
h = await historyState(B);
const after = (await saved(B, NAME)).HistoryFromMs;
ok('HS.14 with loading off, tapping the yellow bookmark and confirming makes B a keeper and turns loading on, with a new starting point', h.keeperClass.includes('hc-keeper-keeper') && h.loadChecked === true && !h.loadMuted && after > before, JSON.stringify([before, after, h.loadChecked]));
await loadClick(B);
await tapKeeper(B); await answer(B, true);
ok('HS.14b releasing leaves the load switch as it was (off, muted)', await keeperIs(B, 'notkeeper') && (await historyState(B)).loadChecked === false && (await historyState(B)).loadMuted);
await loadClick(B);
await closeHistory(B);

// ---- Joining a stored channel adds no keep ----
ok('HS.15a A keeps Join22', await keep(A, JOIN));
await A.ev(`document.querySelector('.conv-thread .conv-share').click()`); await sleep(800);
const link = await A.ev(`document.querySelector('[data-testid=share-link] .share-link-url')?.textContent.trim() ?? ''`);
await A.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(500);
const linkFor = (l, to) => l.replace(new URL(A_URL).origin, new URL(to).origin);
await B.close();
B = await open(linkFor(link, B_URL), opts(initB));
await B.waitFor(`!!document.querySelector('[data-testid=invite-join]')`, 15000);
await B.ev(`document.querySelector('[data-testid=invite-join]').click(); true`); await sleep(3000);
await openHistory(B);
h = await historyState(B);
await sleep(5000);
ok('HS.15 B (approved, so it could keep) joined the stored channel from an invite: no keep was added; its keeper is still yellow, "Tap to keep", and the relay has no lease of B for it',
  /Stored · by another user/.test(h.status) && h.keeperClass.includes('hc-keeper-notkeeper') && /Tap to keep this history/.test(h.keeperLabel) && !hasLease(b.pub, JOIN) && h.loadChecked === true, JSON.stringify([h, leases().filter(l => l.channel === JOIN)]));
await closeHistory(B);

// ---- A channel that joins arrives already read ----
// B adds a channel the relay stores (Settings → Channels → Add) without opening it: its stored history streams in, but only what comes after the join is unread.
ok('HS.15b A keeps Add22', await keep(A, ADD) && hasLease(me.pub, ADD));
radio('text', 'canon', 'H1', 'hs22 add old', ...onChannel(DKEY, ADD)); await sleep(2500);
await B.tab('Settings');
await B.ev(`[...document.querySelectorAll('.pref-acc-head.pref-link')].find(b=>b.textContent.includes('Channels'))?.click()`); await sleep(700);
await B.ev(`document.querySelector('[data-testid=channel-add]').click()`); await sleep(700);
await setValue(B, '[data-testid=channel-name]', ADD); await setValue(B, '[data-testid=channel-key]', DKEY); await sleep(500);
await B.ev(`document.querySelector('[data-testid=channel-save]').click()`); await sleep(2500);
const addedSynced = await waitSynced(B);
const added = await card(B, ADD);
ok('HS.15c B joined it in Settings: the stored history arrives on its own, already read (the card shows the stored text, no unread badge)', !!(await saved(B, ADD)) && addedSynced && /hs22 add old/.test(added?.preview) && added.badge === '' && !added.unread, JSON.stringify(added));
radio('text', 'canon', 'H1', 'hs22 add new', ...onChannel(DKEY, ADD));
let afterJoin = null;
for (let i = 0; i < 30 && afterJoin?.badge !== '1'; i++) { await sleep(500); afterJoin = await card(B, ADD); }
ok('HS.15d what comes after the join is unread: a live text makes the badge 1, not 2', afterJoin?.badge === '1' && /hs22 add new/.test(afterJoin.preview), JSON.stringify(afterJoin));
await openConversation(B, ADD);
ok('HS.15e opening it shows both texts (the stored one and the new one)', /hs22 add old/.test(await threadText(B)) && /hs22 add new/.test(await threadText(B)), (await threadText(B)).slice(0, 160));
await release(A, ADD);
await openConversation(B, JOIN);

// ---- A key change releases the keep (editor), and replacing a key from an invite warns and releases ----
ok('HS.16a B keeps Join22', await keepHistory(B, 'Keep history') && hasLease(b.pub, JOIN));
await openConversation(A, JOIN);
await A.ev(`document.querySelector('[data-testid=channel-settings-button]').click()`); await sleep(1500);
await setValue(A, '[data-testid=channel-key]', JKEY2); await sleep(500);
const note = await A.ev(`document.querySelector('[data-testid=channel-release-note]')?.innerText ?? ''`);
ok('HS.16 typing a new key in the editor warns first that your keep is released and the history may be deleted, and disables the History section until saved',
  /Your keep on the server is released/.test(note) && /Save the channel to change history settings/.test(await A.ev(`document.querySelector('[data-testid=history-disabled]')?.textContent ?? ''`)), note);
ok('HS.16b A\'s lease for Join22 exists before the save', hasLease(me.pub, JOIN));
await A.ev(`document.querySelector('[data-testid=channel-save]').click()`); await sleep(5000);
ok('HS.16c saving the new key released A\'s keep on the old conversation (the lease is gone); B\'s stays', !hasLease(me.pub, JOIN) && hasLease(b.pub, JOIN), JSON.stringify(leases().filter(l => l.channel === JOIN).map(l => l.ownerKey.slice(0, 6))));
await openConversation(A, JOIN);
await A.ev(`document.querySelector('.conv-thread .conv-share').click()`); await sleep(800);
const link2 = await A.ev(`document.querySelector('[data-testid=share-link] .share-link-url')?.textContent.trim() ?? ''`);
await A.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(500);
await B.close();
B = await open(linkFor(link2, B_URL), opts(initB));
await B.waitFor(`!!document.querySelector('[data-testid=invite-join]')`, 15000);
await B.waitFor(`!!document.querySelector('[data-testid=invite-release]')`, 15000); // shown once the relay has said what B may do
const dlg = await B.ev(`(document.querySelector('[data-testid=invite-existing]')?.innerText ?? '') + ' | ' + document.querySelector('[data-testid=invite-join]')?.innerText`);
ok('HS.17 an invite with another key for Join22 asks "Replace the key" and warns that the keep is released and the history may be deleted',
  dlg.includes(`"${JOIN}" with a different key`) && /Replace key/.test(dlg) && /Your keep on the server is released/.test(await B.ev(`document.querySelector('[data-testid=invite-release]')?.innerText ?? ''`)), dlg.replace(/\n/g, ' | '));
await B.ev(`document.querySelector('[data-testid=invite-join]').click(); true`); await sleep(5000);
ok('HS.17b replacing the key released B\'s keep on the old conversation (its lease is gone)', !hasLease(b.pub, JOIN), JSON.stringify(leases().filter(l => l.channel === JOIN)));

// ---- Remove releases too ----
ok('HS.18a A keeps Rem22', await keep(A, REM) && hasLease(me.pub, REM));
await A.ev(`document.querySelector('[data-testid=channel-settings-button]').click()`); await sleep(1500);
await A.ev(`document.querySelector('[data-testid=channel-remove]').click()`); await sleep(500);
const remNote = await A.ev(`document.querySelector('[data-testid=channel-remove-release]')?.innerText ?? ''`);
await A.ev(`document.querySelector('[data-testid=channel-remove-confirm]').click()`); await sleep(5000);
ok('HS.18 removing a channel warns in its confirm, and releases the keep (the lease is gone)', /Your keep on the server is released/.test(remNote) && !hasLease(me.pub, REM), remNote);

// ---- A rename: warns, releases, and the new name has no starting point (the load switch keeps its position) ----
await openConversation(A, NAME);
await openHistory(A);
await loadClick(A); await loadClick(A); // off, then on: a starting point
await sleep(500);
await loadClick(A); // and off again: the position that must survive the rename
const was = await saved(A, NAME);
ok('HS.19a before the rename: loading is off and a starting point is saved', was.LoadHistory === false && Number.isFinite(was.HistoryFromMs), JSON.stringify(was));
await setValue(A, '[data-testid=channel-name]', RENAMED); await sleep(500);
ok('HS.19 typing a new name shows the release warning and the History section is disabled until saved',
  /Your keep on the server is released/.test(await A.ev(`document.querySelector('[data-testid=channel-release-note]')?.innerText ?? ''`)) && /Save the channel to change history settings/.test(await A.ev(`document.querySelector('[data-testid=history-disabled]')?.textContent ?? ''`)));
await A.ev(`document.querySelector('[data-testid=channel-save]').click()`); await sleep(5000);
const renamed = await saved(A, RENAMED);
ok('HS.19b saving the rename released the keep on the old name (no lease for Hist22 is left)', !leases().some(l => l.channel === NAME), JSON.stringify(leases().filter(l => l.channel === NAME)));
ok('HS.19c the renamed channel has no starting point and keeps the load switch where it was (off)', renamed?.LoadHistory === false && !renamed.HistoryFromMs, JSON.stringify(renamed));
await openConversation(A, RENAMED);
await openHistory(A);
h = await historyState(A);
ok('HS.19d its settings page: not stored, the switch grey and disabled', /Not stored on the server/.test(h.status) && h.loadDisabled === true && h.loadChecked === false, JSON.stringify(h));
await closeHistory(A);

// ---- Direct messages: the settings page ----
radio('nodeinfo', 'canon', 'HD', 'Hs Direct', '--short', 'HSD'); await sleep(1500);
radio('dm', 'canon', 'HD', me.node.slice(1), me.pub, 'hs22 dm hello'); await sleep(2500);
await openConversation(A, 'Hs Direct');
await approveRequest(A); // a first DM, a radio's too, is a request until the user approves it (docs/direct-delivery-plan.md)
const dm = await A.ev(`(()=>{const b=document.querySelector('.conv-thread [data-testid=direct-settings-button]'); return { pill: !!b, cloud: !!b?.querySelector('.channel-history-cloud'), gear: !!b?.querySelector('.bi-gear'), mode: !!b?.querySelector('.mode-icon'), pin: !!b?.querySelector('.bi-geo-alt, .bi-geo-alt-fill'), lock: !!document.querySelector('.conv-thread .bi-lock-fill'), oldButton: !!document.querySelector('[data-testid=history-button]'), label: b?.getAttribute('aria-label') }})()`);
ok('HS.20 the DM thread header has one settings pill with cloud, the mode\'s icon and gear (no location pin), no encryption lock (the mode is on the settings page), and no cloud button', dm.pill && dm.cloud && dm.mode && dm.gear && !dm.pin && !dm.lock && !dm.oldButton && /History: not stored/.test(dm.label), JSON.stringify(dm));
await openHistory(A);
const page = await A.ev(`({ title: document.querySelector('.pref-page-title')?.textContent.trim(), actions: !!document.querySelector('.pref-page-actions'), controls: !!document.querySelector('[data-testid=history-controls]'), footer: document.querySelector('.pref-page-head')?.parentElement.textContent.includes('Only you and Hs Direct can keep this conversation') })`);
h = await historyState(A);
ok('HS.21 the DM settings page has the other person\'s name as title, Back, no Save or other actions, and the same History section (grey switch, yellow keeper)',
  page.title === 'Hs Direct' && !page.actions && page.controls && page.footer && /Not stored on the server/.test(h.status) && h.loadDisabled === true && h.keeperClass.includes('hc-keeper-notkeeper') && h.keeperDisabled === false, JSON.stringify([page, h]));
await closeHistory(A);
ok('HS.22 Back returns to the DM thread (same title, in Conversations)', await A.ev(`document.querySelector('.conv-thread .conv-header-title')?.textContent.includes('Hs Direct') && document.querySelector('.app-bar-title')?.textContent.trim() === 'Conversations'`));
ok('HS.22b keeping the DM works from its page', await keepHistory(A, 'Keep history'));
await openHistory(A);
h = await historyState(A);
ok('HS.22c the keeper is green, the switch on, the status "Held until delivered" (a DM\'s words)', h.keeperClass.includes('hc-keeper-keeper') && h.loadChecked === true && /^Held until delivered$/.test(h.status), JSON.stringify(h));
await loadClick(A);
ok('HS.22d turning loading off for the DM is saved on this device (history_dm_choice) and shows muted green', (await historyState(A)).loadMuted && /"Load":false|"load":false/.test(await A.ev(`localStorage.getItem('history_dm_choice') ?? ''`)), await A.ev(`localStorage.getItem('history_dm_choice') ?? ''`));
await loadClick(A);
await closeHistory(A);
// From the chat docked on the map: the page opens over the Map tab and Back returns to it with the thread.
await A.tab('Map');
const dock = () => A.ev(`document.querySelector('.map-toolbar [aria-label="Chat on the map"]').click()`).then(() => sleep(1500));
if (!(await A.ev(`!!document.querySelector('.map-chat')`))) await dock();
await A.ev(`[...document.querySelectorAll('.map-chat .conv-card')].find(c => c.innerText.includes('Hs Direct'))?.click()`); await sleep(2500);
await A.ev(`document.querySelector('.map-chat [data-testid=direct-settings-button]').click()`); await sleep(1500);
ok('HS.23 from the chat docked on the map the DM settings page opens', await A.ev(`document.querySelector('.pref-page-title')?.textContent.trim() === 'Hs Direct' && !!document.querySelector('[data-testid=history-controls]')`));
await A.ev(`document.querySelector('.pref-page-head .pref-back').click()`); await sleep(1500);
ok('HS.23b Back returns to the Map tab with the thread open in the docked chat', await A.ev(`document.querySelector('.app-bar-title')?.textContent.trim() === 'Map' && !!document.querySelector('.map-chat .conv-thread') && document.querySelector('.map-chat .conv-header-title')?.textContent.includes('Hs Direct')`));
await A.ev(`document.querySelector('.map-chat [data-testid=direct-settings-button]').click()`); await sleep(1500);
await A.ev(`history.back()`); await sleep(1500);
ok('HS.23c the browser\'s Back button does the same (the page is a history step)', await A.ev(`document.querySelector('.app-bar-title')?.textContent.trim() === 'Map' && document.querySelector('.map-chat .conv-header-title')?.textContent.includes('Hs Direct')`));
await dock(); // undock

// ---- A DM whose other key is not known: no id, so no history and no notifications yet, said calmly ----
// A radio's text on LongFast makes the node known without its NodeInfo, so the app has no public key for it (the key inside an id never teaches it one).
radio('text', 'canon', 'HK22', `hs22 unkeyed ${TAG}`); await sleep(1500);
const unkeyed = radioKey('HK22');
// The node's details offer no "Message" without its key, but a tapped notification opens its DM all the same (the open link), as here.
const nodeNumber = parseInt(unkeyed.node.replace('!', ''), 16);
await A.send('Page.navigate', { url: 'about:blank' });
await A.send('Page.navigate', { url: `${A_URL}#open=${encodeURIComponent('d:' + nodeNumber)}` });
const dmOpened = await A.waitFor(`!!document.querySelector('.conv-thread [data-testid=direct-settings-button]')`, 60000);
await A.ev(`document.querySelector('[data-testid=direct-settings-button]')?.click()`); await sleep(2000);
const calm = await A.ev(`({ text: document.body.innerText, error: !!document.querySelector('[data-testid=history-error], [data-testid=notify-error]'), keeper: document.querySelector('[data-testid=history-keeper]')?.disabled ?? null, page: document.querySelector('.pref-page-title')?.textContent.trim() ?? null, sections: [...document.querySelectorAll('.pref-section-title, h2, h3')].map(h => h.textContent.trim()).slice(0, 8) })`);
const waiting = (calm.text.match(/Waiting for this node's NODEINFO \(public key\)\./g) ?? []).length;
ok('HS.24 a DM with a node whose public key the app does not know: its page says "Waiting for this node\'s NODEINFO (public key)." calmly (no error), and nothing can be kept or notified yet', waiting >= 1 && !calm.error && calm.keeper !== false, JSON.stringify({ waiting, error: calm.error, keeper: calm.keeper, dmOpened, page: calm.page, sections: calm.sections }));
await A.ev(`document.querySelector('.pref-page-head .pref-back')?.click(); true`); await sleep(800);

// Leave the stack as it was: B is anonymous again (revoking also clears its leases), so the script can run twice.
await openAdmin(A);
await A.ev(`[...document.querySelectorAll('.conn-admin-row')].find(r => r.textContent.includes(${JSON.stringify(b.node)}))?.querySelector('button')?.click()`); await sleep(600);
await A.clickExact('.app-modal button', 'Revoke'); await sleep(3000);
// Leave the browsers as they were.
for (const p of [A, B]) await p.ev(`localStorage.removeItem('mesh_channels'); localStorage.removeItem('staged22'); localStorage.removeItem('history_dm_choice'); localStorage.removeItem('map_chat_docked'); true`);
done();
