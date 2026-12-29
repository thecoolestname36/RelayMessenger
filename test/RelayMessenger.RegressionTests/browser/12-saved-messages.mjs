// SM: chat is kept on the device (IndexedDB) and can be deleted, as in the Meshtastic app. B (its own origin and
// identity) has a channel whose history nobody approved, so everything it shows after a reload comes from its own storage.
// A (the admin, who approves LongFast's history) checks the merge with the server's history and that deleted history stays gone, and, on
// a channel it approves too, that a busy conversation holds more than the archive's 500 texts in memory (and counts them unread)
// while the device saves 500, and that scrolling to the top after a reload streams the older ones back, first in priority
// (docs/history-sync-plan.md §6, "Router" and "Archive and scrolling further back"). A device is served what was stored since it was first
// in the channel, so A shows up there before the radios talk. Both channels are on Broadcast.
// Needs a running stack whose A is the admin (01-03 first); it ends by reinstalling A.
import crypto from 'node:crypto';
import { open, ok, done, closeAll, sleep, identity, access, radio, openConversation, askApproval, channelSpec, broadcastChannel, LONGFAST, waitSynced, radios, A_URL, B_URL, drawAllMessages } from './lib.mjs';

const NAME = 'Saved12';
const KEY = crypto.randomBytes(16).toString('base64');
const flags = ['--channel', `${NAME}:${KEY}`];
const chanText = t => radio('text', 'canon', 'R1', t, ...flags);

const cards = p => p.ev(`[...document.querySelectorAll('.conv-card')].map(c => (c.querySelector('.conv-title')?.textContent.trim() ?? '') + ' | ' + (c.querySelector('.conv-preview')?.textContent.trim() ?? '') + ' | badge:' + (c.querySelector('.conv-badge')?.textContent.trim() ?? '')).join('\\n')`);
const bubbles = p => p.ev(`[...document.querySelectorAll('.conv-messages .conv-bubble')].map(b => b.querySelector('.conv-text')?.textContent ?? '').reverse()`);
const cardBy = (match) => `[...document.querySelectorAll('.conv-card')].find(c => ${match})`;
const byTitle = t => cardBy(`c.querySelector('.conv-title')?.textContent.trim() === ${JSON.stringify(t)}`);
const byPreview = t => cardBy(`c.querySelector('.conv-preview')?.textContent.includes(${JSON.stringify(t)})`);
const rightClick = (p, el) => p.ev(`(()=>{ const e = ${el}; if (!e) return false; e.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2 })); return true; })()`);
const dialog = p => p.ev(`document.querySelector('[data-testid=delete-dialog]')?.innerText ?? ''`);
const confirmDelete = async p => { await p.ev(`document.querySelector('[data-testid=delete-confirm]')?.click()`); await sleep(1200); };
const back = async p => { await p.ev(`document.querySelector('.conv-back')?.click()`); await sleep(600); };
const listTab = async p => { await p.tab('Conversations'); await back(p); };
const send = async (p, text) => {
  await p.ev(`(()=>{const a=document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,'value').set.call(a, ${JSON.stringify(text)}); a.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);
  await sleep(250);
  await p.ev(`document.querySelector('.conv-send')?.click()`);
};
/** A reload, as a user does it: wait for the batched write, then a new tab. */
const reload = async (p, url) => { await sleep(1200); await p.close(); return open(url); };
const idb = (p, expr) => p.ev(`relayMessenger.messageStore.getPage(null, 100000).then(rows => ${expr})`);

await closeAll();
let B = await open(B_URL);
const saved = await B.ev(`JSON.parse(localStorage.getItem('mesh_channels') || '[]')`);
const list = saved.length ? saved : [LONGFAST];
await B.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify([...list.filter(c => c.Name !== NAME), broadcastChannel(NAME, KEY, 1)]))}); true`);
B = await reload(B, B_URL);
const me = await identity(B);

radio('nodeinfo', 'canon', 'R1', 'Radio1'); await sleep(1200);
chanText('saved one'); await sleep(800);
radio('dm', 'canon', 'R1', me.node.slice(1), me.pub, 'dm saved'); await sleep(1500);
await openConversation(B, NAME);
await send(B, 'saved mine'); await sleep(1500);
ok('SM.0 setup: the channel shows the radio text and mine', (await bubbles(B)).join('|').includes('saved one') && (await bubbles(B)).join('|').includes('saved mine'), (await bubbles(B)).join('|'));

// ---- SM.1-SM.3: a reload keeps threads, previews, unread counts ----
B = await reload(B, B_URL);
await listTab(B);
let c = await cards(B);
ok('SM.1 after a reload the channel card shows the last message at once', c.split('\n').some(l => l.startsWith(`${NAME} | You: saved mine`)), c);
ok('SM.2 the DM thread is back with its message and its unread count', c.split('\n').some(l => /dm saved/.test(l) && /badge:1/.test(l)), c);
ok('SM.3 the thread I had read is still read', c.split('\n').some(l => l.startsWith(`${NAME} |`) && /badge:$/.test(l)), c);
await openConversation(B, NAME);
const afterReload = await bubbles(B);
ok('SM.4 the thread holds both messages once, oldest first (nothing from the server: nobody approved this channel\'s history)', afterReload.join('|') === 'saved one|saved mine', afterReload.join('|'));

// ---- SM.5-SM.7: our own messages still queued when the page closed come back "Unconfirmed", and only the user sends them again ----
// The queue sends one message a second, so most of these are still waiting when the page closes.
for (const t of ['queued a', 'queued b', 'queued c', 'queued d', 'queued e', 'queued f', 'queued g', 'queued h']) { await send(B, t); await sleep(120); }
await sleep(300);
B = await reload(B, B_URL);
await openConversation(B, NAME);
const UNSURE = `[...document.querySelectorAll('[data-testid=conv-status][data-status=Unconfirmed]')]`;
const unsure = await B.ev(`${UNSURE}.length`), words = await B.ev(`${UNSURE}[0]?.innerText.trim() ?? ''`);
await sleep(4000);
ok('SM.5 a message that was still waiting when the page closed says "Unconfirmed" after the reload, and does not go out by itself', unsure >= 1 && words === 'Unconfirmed' && await B.ev(`${UNSURE}.length`) === unsure, `${unsure} unconfirmed; ${(await bubbles(B)).join('|')}`);
await B.ev(`${UNSURE}[0]?.click(); true`); await sleep(500);
const statusText = await B.ev(`document.querySelector('.app-modal')?.innerText ?? ''`);
ok('SM.6 its status dialog says that the relay may have it or not, and offers Resend', /The relay did not answer, so it may have this message or not\./.test(statusText) && await B.clickExact('.app-modal button', 'Resend'), statusText);
await sleep(3000);
const unsureAfter = await B.ev(`${UNSURE}.length`);
ok('SM.7 Resend sends that one, and none of the others', unsureAfter === unsure - 1, `${unsure} -> ${unsureAfter}`);

// ---- SM.8-SM.10: deleting messages ----
await openConversation(B, NAME);
ok('SM.8 right-click a message selects it: a bar with "1 selected" and Delete', await rightClick(B, `[...document.querySelectorAll('.conv-bubble')].find(b => b.textContent.includes('saved one'))`)
  && await B.waitFor(`document.querySelector('[data-testid=msg-selbar]')?.innerText.includes('1 selected')`, 3000));
await B.ev(`document.querySelector('[data-testid=msg-delete]')?.click()`); await sleep(500);
ok('SM.9 Delete asks "Delete message?"', /Delete message\?/.test(await dialog(B)), await dialog(B));
await confirmDelete(B);
let b = await bubbles(B);
ok('SM.10 the message is gone, the others stay, and the selection bar closed', !b.includes('saved one') && b.includes('saved mine') && !(await B.ev(`!!document.querySelector('[data-testid=msg-selbar]')`)), b.join('|'));
B = await reload(B, B_URL);
await openConversation(B, NAME);
b = await bubbles(B);
ok('SM.11 it stays deleted after a reload', !b.includes('saved one') && b.includes('saved mine'), b.join('|'));

// ---- SM.12-SM.16: deleting conversations ----
await listTab(B);
ok('SM.12 right-click a card selects it, a second card joins by tap, Cancel leaves selection mode',
  await rightClick(B, byPreview('dm saved'))
  && await B.waitFor(`document.querySelector('[data-testid=conv-selbar]')?.innerText.includes('1 selected')`, 3000)
  && await B.ev(`(${byTitle(NAME)}).click(); true`) && await B.waitFor(`document.querySelector('[data-testid=conv-selbar]')?.innerText.includes('2 selected')`, 3000)
  && await B.ev(`document.querySelector('[data-testid=conv-selbar] button[aria-label=Cancel]').click(); true`)
  && await B.waitFor(`!document.querySelector('[data-testid=conv-selbar]')`, 3000));
await rightClick(B, byPreview('dm saved')); await sleep(400);
await B.ev(`document.querySelector('[data-testid=conv-delete]')?.click()`); await sleep(500);
ok('SM.13 Delete asks "Delete conversation?"', /Delete conversation\?/.test(await dialog(B)), await dialog(B));
await confirmDelete(B);
c = await cards(B);
ok('SM.14 the DM thread disappears from the list', !/dm saved/.test(c) && !c.split('\n').some(l => l.startsWith('Radio1 |')), c);
await rightClick(B, byTitle(NAME)); await sleep(300);
await B.ev(`document.querySelector('[data-testid=conv-delete]')?.click()`); await sleep(400);
await confirmDelete(B);
c = await cards(B);
ok('SM.15 a channel is emptied but stays in the list', c.split('\n').some(l => l.startsWith(`${NAME} |  | `)), c);
B = await reload(B, B_URL);
await listTab(B);
c = await cards(B);
ok('SM.16 after a reload the DM thread is still gone and the channel still empty', !/dm saved/.test(c) && c.split('\n').some(l => l.startsWith(`${NAME} |  | `)), c);

// ---- SM.17-SM.18: delete all (Connection → Debug) ----
chanText('saved two'); await sleep(800);
radio('dm', 'canon', 'R1', me.node.slice(1), me.pub, 'dm again'); await sleep(1500);
await listTab(B);
c = await cards(B);
ok('SM.17 setup: new messages arrive after the deletion (live traffic is not dropped)', /saved two/.test(c) && /dm again/.test(c), c);
await B.tab('Settings'); await sleep(300);
await B.ev(`document.querySelector('[data-testid=delete-all-messages]')?.click()`); await sleep(500);
ok('SM.18 Settings → Device has "Delete all saved messages" and asks first', /Delete all saved messages\?/.test(await B.ev(`document.querySelector('.app-modal')?.innerText ?? ''`)));
await B.clickExact('.app-modal button', 'Delete all'); await sleep(1500);
await listTab(B);
c = await cards(B);
ok('SM.19 every thread is empty and the DM thread is gone', !/saved two|dm again/.test(c) && c.split('\n').every(l => /\|  \| badge:$/.test(l) || l === '') && !c.split('\n').some(l => l.startsWith('Radio1 |')), c);
const left = await idb(B, 'rows.length');
ok('SM.20 nothing is left in the browser storage', left === 0, String(left));
B = await reload(B, B_URL);
await listTab(B);
ok('SM.21 still empty after a reload', !/saved two|dm again/.test(await cards(B)), await cards(B));

// ---- SM.22-SM.23: the limit, newest 5,000 per conversation (MessageArchive.MaxPerConversation) ----
await B.ev(`relayMessenger.messageStore.write(Array.from({ length: 5020 }, (_, i) => ({ from: 4660, id: 100 + i, to: 4294967295, fromName: 'Old', text: 'cap ' + i, channel: ${JSON.stringify(NAME)}, isMessage: false, out: false, ts: Date.now() - 7200000 + i * 1000, pending: false })), []).then(() => true)`);
B = await reload(B, B_URL);
await openConversation(B, NAME);
b = await bubbles(B);
ok('SM.22 a thread of thousands opens with its newest 40 drawn', b.length === 40 && b.includes('cap 5019') && b.includes('cap 4980') && !b.includes('cap 4979'), `${b.length}`);
await sleep(1500);
const stored = await idb(B, `(r => [r.length, Math.min(...r)])(rows.filter(r => r.channel === ${JSON.stringify(NAME)}).map(r => r.id - 100))`);
ok('SM.23 5,020 saved messages of one conversation are cut to the newest 5,000', stored[0] === 5000 && stored[1] === 20, stored.join(', from cap '));

// ---- SM.24-SM.28: LongFast's history is approved: it merges with the saved copy, and deleted history stays away ----
/** Approves the channel's history (the admin's own request) and waits until the server has taken the open app in: what is stored from then on is its to load. */
const approve = async (p, name, psk) => {
  await openConversation(p, name);
  const asked = askApproval('history', channelSpec(name, psk));
  return asked.code === 0 && await p.waitFor(`!!document.querySelector('.conv-thread .channel-history-cloud.stored')`, 20000);
};
let A = await open(A_URL);
const approved = await approve(A, 'LongFast', 'AQ==');
await sleep(1500); await A.close(); // A is away: what the radio says now reaches it from the server
radio('text', 'canon', 'R1', 'relay one'); await sleep(800);
radio('text', 'canon', 'R1', 'relay two'); await sleep(800);
A = await open(A_URL);
await waitSynced(A, 60000);
await openConversation(A, 'LongFast');
const before = await bubbles(A);
ok('SM.24 setup: LongFast has history, the texts said while A was away among it', approved && before.includes('relay one') && before.includes('relay two'), before.slice(-4).join('|'));
A = await reload(A, A_URL);
await listTab(A);
const preview = (await cards(A)).split('\n').find(l => l.startsWith('LongFast |')) ?? '';
ok('SM.25 after a reload the LongFast card shows its last message before the server answered', / \| .+ \| /.test(preview) && !/\|  \|/.test(preview), preview);
await openConversation(A, 'LongFast');
const merged = await bubbles(A);
ok('SM.26 the server\'s history for the same thread adds no duplicates', merged.length === before.length && merged.join('|') === before.join('|'), `${before.length} -> ${merged.length}`);
await listTab(A);
await rightClick(A, byTitle('LongFast')); await sleep(300);
await A.ev(`document.querySelector('[data-testid=conv-delete]')?.click()`); await sleep(400);
await confirmDelete(A);
await openConversation(A, 'LongFast');
ok('SM.27 deleted LongFast history is not brought back when the thread opens (opening fetches nothing; the stream is not asked for it)', (await bubbles(A)).length === 0, (await bubbles(A)).join('|'));
radio('text', 'canon', 'R1', 'after delete'); await sleep(1500);
A = await reload(A, A_URL);
await openConversation(A, 'LongFast');
b = await bubbles(A);
ok('SM.28 after a reload only what arrived after the deletion is there', b.join('|') === 'after delete', b.join('|'));

// ---- SM.29-SM.38: a busy conversation with history (A): a burst while away, then scrolling back past what the device kept streams the rest ----
// Reaching the real limit (5,000) would take thousands of texts and bubbles, so trimBusy() leaves the saved copy as the archive
// does when it trims: the oldest rows by relay time gone and the conversation noted in mesh_messages_meta. The trim itself is
// SM.23 and the unit tests.
// Texts "busy 001".."busy 600" arrive while A is closed (the connect hole streams them), then "late 001".."late 300" in a second
// absence. Sent eight at a time (one process each; a one-by-one loop would take over six minutes), so texts of one wave may
// swap places and share a second: the checks allow a few dozen texts of slack at the cut between kept and older ones.
const BUSY = `Bz${crypto.randomBytes(3).toString('hex')}`, BKEY = crypto.randomBytes(32).toString('base64');
const bflags = ['--channel', `${BUSY}:${BKEY}`];
const bulk = texts => radios(texts.map(t => ['text', 'canon', 'R1', t, ...bflags]));
const series = (word, n) => Array.from({ length: n }, (_, i) => `${word} ${String(i + 1).padStart(3, '0')}`);
const index = t => Number(t.split(' ')[1]);
// The tab for this section: a recorder of the pages of history it asks for, and (while localStorage hold12 is "1") a page that starts hidden, as a phone
// in the background is, until the script says otherwise (window.__vis), so a stream does not start by itself.
const INIT12 = `try {
  if (localStorage.getItem('hold12') === '1') {
    window.__vis = 'hidden';
    Object.defineProperty(document, 'visibilityState', { get: () => window.__vis, configurable: true });
    Object.defineProperty(document, 'hidden', { get: () => window.__vis === 'hidden', configurable: true });
  }
  window.__pages = [];
  const fetch0 = window.fetch;
  window.fetch = async function (u, o) {
    const answer = fetch0.apply(this, arguments);
    if (!String(u?.url ?? u).endsWith('/history/page')) return answer;
    const page = { before: JSON.parse(typeof o.body === 'string' ? o.body : new TextDecoder().decode(o.body)).before ?? null, from: performance.now() };
    window.__pages.push(page);
    try { const r = await answer; page.packets = (await r.clone().json()).packets.length; return r; } catch (e) { page.packets = 0; throw e; } finally { page.to = performance.now(); }
  };
} catch {}`;
const openA = () => open(A_URL, { init: INIT12 });
const reopenA = async p => { await sleep(1500); await p.close(); return openA(); };
async function trimBusy(keep) { // texts only (the reactions addReactions leaves stay); the app must be closed: a plain page of the same origin edits its storage
  const p = await open(`${A_URL}favicon.png`, { app: false });
  const left = await p.ev(`(async () => {
    const db = await new Promise((r, j) => { const q = indexedDB.open('relay-messenger-messages', 1); q.onsuccess = () => r(q.result); q.onerror = () => j(q.error); });
    const t = db.transaction('messages', 'readwrite'), s = t.objectStore('messages');
    const rows = (await new Promise(r => { const q = s.getAll(); q.onsuccess = () => r(q.result); })).filter(r => r.channel === ${JSON.stringify(BUSY)} && !r.reaction).sort((a, b) => a.relayMs - b.relayMs);
    for (const r of rows.slice(0, rows.length - ${keep})) s.delete([r.from, r.id]);
    await new Promise((r, j) => { t.oncomplete = r; t.onerror = () => j(t.error); }); db.close();
    const meta = JSON.parse(localStorage.getItem('mesh_messages_meta') || '{}');
    meta.Trimmed = [...new Set([...(meta.Trimmed ?? []), 'c:' + ${JSON.stringify(BUSY)}])];
    localStorage.setItem('mesh_messages_meta', JSON.stringify(meta));
    return Math.min(rows.length, ${keep}); })()`);
  await p.close();
  return left;
}
// Someone reacts to each of the newest `n` saved texts, saved as the archive saves a reaction: the thread then holds more than it
// draws (a reaction is drawn under its message, not as a bubble). The app must be closed, as for trimBusy.
async function addReactions(n) {
  const p = await open(`${A_URL}favicon.png`, { app: false });
  const added = await p.ev(`(async () => {
    const db = await new Promise((r, j) => { const q = indexedDB.open('relay-messenger-messages', 1); q.onsuccess = () => r(q.result); q.onerror = () => j(q.error); });
    const t = db.transaction('messages', 'readwrite'), s = t.objectStore('messages');
    const texts = (await new Promise(r => { const q = s.getAll(); q.onsuccess = () => r(q.result); })).filter(r => r.channel === ${JSON.stringify(BUSY)} && !r.reaction).sort((a, b) => b.relayMs - a.relayMs).slice(0, ${n});
    texts.forEach((m, i) => s.put({ from: 0x0bad1d12, id: 0x51000000 + i, to: 4294967295, fromName: 'Reactor', text: '👍', channel: m.channel, isMessage: false, out: false,
      ts: m.ts + 1, pending: false, relayMs: m.relayMs + 1, replyId: m.id, reaction: true }));
    await new Promise((r, j) => { t.oncomplete = r; t.onerror = () => j(t.error); }); db.close();
    return texts.length; })()`);
  await p.close();
  return added;
}
const storedCount = (p, name) => idb(p, `rows.filter(r => r.channel === ${JSON.stringify(name)}).length`);
const card = async (p, name) => (await cards(p)).split('\n').find(l => l.startsWith(`${name} |`)) ?? '';

await sleep(1500); await A.close(); // one tab per origin runs the app
let A2 = await openA();
await A2.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify([...JSON.parse(await A2.ev(`localStorage.getItem('mesh_channels') || '[]'`)), broadcastChannel(BUSY, BKEY, 2)]))}); true`);
A2 = await reopenA(A2);
const busyApproved = await approve(A2, BUSY, BKEY);
ok('SM.29 setup: A is Admin and has a new private channel\'s history approved', (await access(A2)) === 'Admin' && busyApproved);

await sleep(1500); await A2.close(); // A is away: the server stores what the radio says meanwhile
const sendStart = Date.now();
// No pause where trimBusy(500) cuts: the oldest kept texts then share their second with dropped ones, which must come back above
// them (the thread orders one second by relay time). Filed by arrival they land between the bubbles on the screen, which pushes
// the ones above them up, because the browser holds the lowest bubble in place (SM.35).
await bulk(series('busy', 600));
const sendSeconds = Math.round((Date.now() - sendStart) / 1000);
// Every connect streams again from a minute before the last time it heard the relay (HoleOverlapMs, 60 s): let that minute pass
// without texts, or the last minute of them would come back after the reload and the device would not hold exactly what it saved.
await sleep(62000);
A2 = await openA();
const syncedBusy = await waitSynced(A2, 180000);
await listTab(A2);
let line = await card(A2, BUSY);
ok('SM.30 back after 600 texts: the channel card shows the newest and its unread count includes all 600', syncedBusy && /^\S+ \| [^|]*busy \d{3} \| badge:600$/.test(line), `${line} (sent in ${sendSeconds} s)`);
await openConversation(A2, BUSY);
const drawn = (await bubbles(A2)).length; // reaching the top draws more of the rest, which is already in memory
await drawAllMessages(A2, 600);
b = await bubbles(A2);
ok('SM.31 the thread opens with its newest 40 drawn and, scrolled to the top again and again, holds all 600, each once', drawn === 40 && b.length === 600 && new Set(b).size === 600, `${b.length}, ${new Set(b).size} distinct`);
await sleep(2500);
const storedBusy = await storedCount(A2, BUSY);
ok('SM.32 the device saves all 600 (far below its limit)', storedBusy === 600, String(storedBusy));

await sleep(1500); await A2.close();
await trimBusy(500);
const reacted = await addReactions(40); // 540 held, 500 bubbles: the top of the thread must still ask for what lies below (SM.34)
A2 = await openA();
await waitSynced(A2, 120000);
await listTab(A2);
line = await card(A2, BUSY);
await openConversation(A2, BUSY);
await drawAllMessages(A2, 500);
b = await bubbles(A2);
const keptIdx = b.map(index), oldestKept = Math.min(...keptIdx);
ok('SM.33 with the oldest trimmed, a reload holds 500: the newest, none of the first 60, and nothing streams the rest back by itself',
  b.length === 500 && Math.max(...keptIdx) >= 575 && oldestKept >= 60 && oldestKept <= 140 && / \| badge:$/.test(line), `${b.length} texts, oldest busy ${oldestKept}; ${line}`);
const chips = await A2.ev(`document.querySelectorAll('.conv-messages [data-testid=conv-chip]').length`);
ok('SM.33b setup: the thread also holds 40 reactions, drawn as chips under the newest texts, so it holds more than its 500 bubbles', reacted === 40 && chips === 40, `${reacted} saved, ${chips} chips`);

// Scrolling to the top of the thread asks for what lies below the oldest kept text; the older ones appear above, and what is read stays put.
const probe = await A2.ev(`(() => {
  const box = document.querySelector('.conv-messages'); box.scrollTop = -box.scrollHeight;
  const all = [...box.querySelectorAll('.conv-bubble')], first = all[all.length - 12]; // a few below the very top: a streamed-back text sharing the second of the oldest kept one may sort just under it
  return { text: first.querySelector('.conv-text').textContent, top: first.getBoundingClientRect().top - box.getBoundingClientRect().top };
})()`);
const came = await A2.waitFor(`document.querySelectorAll('.conv-messages .conv-bubble').length > 500`, 60000);
await sleep(1000);
const shift = await A2.ev(`(() => {
  const box = document.querySelector('.conv-messages');
  const el = [...box.querySelectorAll('.conv-bubble')].find(x => x.querySelector('.conv-text').textContent === ${JSON.stringify(probe.text)});
  return el ? el.getBoundingClientRect().top - box.getBoundingClientRect().top - ${probe.top} : null;
})()`);
await drawAllMessages(A2, 600);
const after = await bubbles(A2);
const keptSet = new Set(b), olderPart = after.filter(t => !keptSet.has(t));
ok('SM.34 at the top of the thread the older texts stream back from the relay (all 600), above the 500 from before, which stay', came && after.length === 600 && new Set(after).size === after.length
  && b.every(t => after.includes(t)) && olderPart.length >= 90 && olderPart.every(t => index(t) <= 140) && olderPart.filter(t => after.indexOf(t) < 130).length >= olderPart.length - 5, `${after.length} texts; first ${after[0]}, last ${after.at(-1)}`);
ok('SM.35 they appear above: what is on the screen at the top of the thread stays where it was (no jump)', shift !== null && Math.abs(shift) <= 2, `${probe.text} moved by ${shift} px; ${olderPart.filter(t => after.indexOf(t) > after.indexOf(probe.text)).length} older texts below it`);

// Priority: texts that arrive during a second absence stream from the connect hole, which would go first; scrolling to the top asks
// for the older ones, which must go before it. The page starts hidden (no stream) so the order is not a race with the first paint.
await A2.ev(`localStorage.setItem('hold12', '1'); true`);
await sleep(1500); await A2.close();
await trimBusy(500); // the older ones streamed back above were saved again
await bulk(series('late', 300));
let A3 = await openA();
await A3.tab('Conversations');
await A3.ev(`[...document.querySelectorAll('.conv-card')].find(c => c.innerText.includes(${JSON.stringify(BUSY)}))?.click()`);
await A3.waitFor(`!!document.querySelector('.conv-thread .conv-composer')`, 10000);
await sleep(1500);
await drawAllMessages(A3, 500);
const oldestAt = await idb(A3, `Math.min(...rows.filter(r => r.channel === ${JSON.stringify(BUSY)} && !r.reaction).map(r => r.relayMs))`); // the older texts are asked for from here down
const shown = await bubbles(A3), held = { vis: await A3.ev(`document.visibilityState`), busy: shown.filter(t => t.startsWith('busy ')).length, late: shown.filter(t => t.startsWith('late ')).length, asked: await A3.ev(`window.__pages.length`) };
await A3.ev(`(() => { window.__vis = 'visible'; document.dispatchEvent(new Event('visibilitychange')); const box = document.querySelector('.conv-messages'); box.scrollTop = -box.scrollHeight; return true; })()`);
await A3.waitFor(`window.__pages.some(p => p.before !== null && p.before <= ${oldestAt})`, 15000); // the scroll was noticed
await waitSynced(A3, 90000);
const pages = (await A3.ev(`window.__pages`)).filter(p => p.packets > 0), older = pages.filter(p => p.before !== null && p.before <= oldestAt), newer = pages.filter(p => !older.includes(p)), end = list => Math.max(...list.map(p => p.to));
ok('SM.36 setup: the page starts hidden with the 500 kept texts and none of the late ones', held.vis === 'hidden' && held.busy === 500 && held.late === 0 && held.asked === 0, JSON.stringify(held));
ok('SM.37 after a hidden stretch, scrolling to the top streams the older texts before the newer connect hole finishes',
  older.length > 0 && newer.length > 0 && end(older) <= end(newer), pages.map(p => `${older.includes(p) ? 'older' : 'newer'} ${p.packets} at ${Math.round(p.from)}-${Math.round(p.to)}`).join(', '));
await sleep(1000);
await drawAllMessages(A3, 900);
b = await bubbles(A3);
ok('SM.38 in the end the thread has all 300 late and all 600 earlier texts, each once', b.length === 900 && new Set(b).size === b.length && b.filter(t => t.startsWith('late ')).length === 300, `${b.length}, ${new Set(b).size} distinct`);
await A3.ev(`localStorage.removeItem('hold12'); true`);
await A3.close();
A = await open(A_URL);

// ---- SM.40: what "Reinstall the app" does first, closing the storage, stops the app's own saves ----
// The app saves its history state on pagehide, which the reload after the wipe fires. First without closing: it does write.
const savesOnHide = async () => {
  await A.ev(`localStorage.removeItem('history_sync'); window.dispatchEvent(new Event('pagehide')); true`);
  return A.waitFor(`localStorage.getItem('history_sync') !== null`, 5000).then(r => r !== false, () => false);
};
const open40 = await savesOnHide();
await A.ev(`relayMessenger.storage.close(); true`);
const closed40 = await savesOnHide();
ok('SM.40 once Reinstall has closed the storage, a save on pagehide no longer reaches it', open40 && !closed40, JSON.stringify({ open40, closed40 }));

// ---- SM.39: Reinstall wipes the saved messages ----
// A marker message that exists only on this device (no server holds it) must be gone after the reinstall. The check does not ask for an
// empty store: the reinstalled app may hold new traffic by the time it is read.
await A.ev(`relayMessenger.messageStore.write([{ from: 4660, id: 99001, to: 4294967295, fromName: 'Old', text: 'only here', channel: 'Local12', isMessage: false, out: false, ts: Date.now() - 3600000, pending: false }], []).then(() => true)`);
const meta39 = await A.ev(`localStorage.getItem('mesh_messages_meta')`); // holds the deletion of LongFast made in SM.27
await A.ev(`relayMessenger.ui.reinstall(); true`);
await sleep(8000);
await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000);
await sleep(3000);
const dbs = await A.ev(`indexedDB.databases().then(d => d.map(x => x.name).join(','))`);
const left39 = await A.ev(`relayMessenger.messageStore.getPage(null, 100000).then(r => r.map(x => x.channel))`);
ok('SM.39 Reinstall the app leaves no saved messages of the old install (and the old mesh_messages_meta)', !left39.includes('Local12') && (await A.ev(`localStorage.getItem('mesh_messages_meta')`)) !== meta39, `${dbs} / rows now: ${[...new Set(left39)].join(',') || 'none'} (${left39.length})`);
done();
