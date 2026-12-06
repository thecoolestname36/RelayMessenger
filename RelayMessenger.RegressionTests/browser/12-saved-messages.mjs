// SM: chat is kept on the device (IndexedDB) and can be deleted, as in the Meshtastic app. B (its own origin and
// identity) has a channel the relay does not keep, so everything it shows after a reload comes from its own storage.
// A (the admin, LongFast kept on the relay) checks the merge with relay history and that deleted history stays gone.
import crypto from 'node:crypto';
import { open, ok, done, closeAll, sleep, identity, radio, openConversation, A_URL, B_URL } from './lib.mjs';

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
const idb = (p, expr) => p.ev(`relayMessenger.messageStore.getAll().then(rows => ${expr})`);

await closeAll();
let B = await open(B_URL);
const saved = await B.ev(`JSON.parse(localStorage.getItem('mesh_channels') || '[]')`);
const list = saved.length ? saved : [{ Name: 'LongFast', Psk: 'AQ==' }];
await B.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify([...list.filter(c => c.Name !== NAME), { Name: NAME, Psk: KEY }]))}); true`);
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
ok('SM.4 the thread holds both messages once, oldest first (nothing from the relay: it keeps no history of this channel)', afterReload.join('|') === 'saved one|saved mine', afterReload.join('|'));

// ---- SM.5-SM.6: our own messages still queued when the page closed come back "Not sent" ----
// The queue sends one message a second, so most of these are still waiting when the page closes.
for (const t of ['queued a', 'queued b', 'queued c', 'queued d', 'queued e', 'queued f', 'queued g', 'queued h']) { await send(B, t); await sleep(120); }
await sleep(300);
B = await reload(B, B_URL);
await openConversation(B, NAME);
const failed = await B.ev(`document.querySelectorAll('.conv-status-failed').length`);
ok('SM.5 a message that never left shows the red Not sent icon after the reload', failed >= 1, `${failed} not sent; ${(await bubbles(B)).join('|')}`);
await B.ev(`document.querySelector('.conv-status-failed')?.closest('button')?.click()`); await sleep(500);
const statusText = await B.ev(`document.querySelector('.app-modal')?.innerText ?? ''`);
ok('SM.6 its status dialog offers Resend, and Resend sends it', /Resend/.test(statusText) && await B.clickExact('.app-modal button', 'Resend'));
await sleep(3000);
const failedAfter = await B.ev(`document.querySelectorAll('.conv-status-failed').length`);
ok('SM.7 after Resend one fewer message is Not sent', failedAfter === failed - 1 || failedAfter === 0, `${failed} -> ${failedAfter}`);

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
await B.tab('Connection');
await B.ev(`document.querySelector('[data-testid=delete-all-messages]')?.click()`); await sleep(500);
ok('SM.18 Debug has "Delete all saved messages" and asks first', /Delete all saved messages\?/.test(await B.ev(`document.querySelector('.app-modal')?.innerText ?? ''`)));
await B.clickExact('.app-modal button', 'Delete all'); await sleep(1500);
await listTab(B);
c = await cards(B);
ok('SM.19 every thread is empty and the DM thread is gone', !/saved two|dm again/.test(c) && c.split('\n').every(l => /\|  \| badge:$/.test(l) || l === '') && !c.split('\n').some(l => l.startsWith('Radio1 |')), c);
const left = await idb(B, 'rows.length');
ok('SM.20 nothing is left in the browser storage', left === 0, String(left));
B = await reload(B, B_URL);
await listTab(B);
ok('SM.21 still empty after a reload', !/saved two|dm again/.test(await cards(B)), await cards(B));

// ---- SM.22-SM.23: the cap, newest 500 per conversation ----
await B.ev(`relayMessenger.messageStore.write(Array.from({ length: 520 }, (_, i) => ({ from: 4660, id: 100 + i, to: 4294967295, fromName: 'Old', text: 'cap ' + i, channel: ${JSON.stringify(NAME)}, direct: false, out: false, ts: Date.now() - 3600000 + i * 1000, pending: false })), []).then(() => true)`);
B = await reload(B, B_URL);
await openConversation(B, NAME);
b = await bubbles(B);
ok('SM.22 520 saved messages of one conversation show as the newest 500', b.length === 500 && b.includes('cap 519') && !b.includes('cap 19') && b.includes('cap 20'), `${b.length}`);
await sleep(1500);
const stored = await idb(B, `rows.filter(r => r.channel === ${JSON.stringify(NAME)}).length`);
ok('SM.23 the storage was cut to 500 too', stored === 500, String(stored));

// ---- SM.24-SM.28: A keeps LongFast on the relay: history merges with the saved copy, and deleted history stays away ----
let A = await open(A_URL);
await openConversation(A, 'LongFast');
const before = await bubbles(A);
ok('SM.24 setup: LongFast has history', before.length > 0, String(before.length));
A = await reload(A, A_URL);
await listTab(A);
const preview = (await cards(A)).split('\n').find(l => l.startsWith('LongFast |')) ?? '';
ok('SM.25 after a reload the LongFast card shows its last message before the relay answered', / \| .+ \| /.test(preview) && !/\|  \|/.test(preview), preview);
await openConversation(A, 'LongFast');
const merged = await bubbles(A);
ok('SM.26 relay history for the same thread adds no duplicates', merged.length === before.length && merged.join('|') === before.join('|'), `${before.length} -> ${merged.length}`);
await listTab(A);
await rightClick(A, byTitle('LongFast')); await sleep(300);
await A.ev(`document.querySelector('[data-testid=conv-delete]')?.click()`); await sleep(400);
await confirmDelete(A);
await openConversation(A, 'LongFast');
ok('SM.27 deleted LongFast history is not brought back when the thread opens (relay fetch)', (await bubbles(A)).length === 0, (await bubbles(A)).join('|'));
radio('text', 'canon', 'R1', 'after delete'); await sleep(1500);
A = await reload(A, A_URL);
await openConversation(A, 'LongFast');
b = await bubbles(A);
ok('SM.28 after a reload only what arrived after the deletion is there', b.join('|') === 'after delete', b.join('|'));

// ---- SM.29: Reinstall wipes the saved messages ----
await A.ev(`relayMessenger.ui.reinstall(); true`);
await sleep(8000);
await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000);
await sleep(3000);
const dbs = await A.ev(`indexedDB.databases().then(d => d.map(x => x.name).join(','))`);
const rows = await A.ev(`relayMessenger.messageStore.getAll().then(r => r.length)`);
ok('SM.29 Reinstall the app leaves no saved messages', rows === 0 && (await A.ev(`localStorage.getItem('mesh_messages_meta')`)) === null, `${dbs} / ${rows}`);
done();
