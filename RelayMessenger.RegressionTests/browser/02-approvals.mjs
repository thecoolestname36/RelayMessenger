// AP: a second user (B, anonymous) asks for history and for notifications in LongFast; the admin's list shows who asks; one is
// approved, the other denied, asked for again, approved and taken back. An approval is the channel's, not the person's: B has a new
// identity after Regenerate and history is still approved. The server's file holds conversation ids, the answers and who gave them.
// Leaves the run as later scripts build on it: A is the admin, LongFast's history is approved (its notifications are not: taken
// back), and B has an identity of its own that has been in LongFast while its history was approved, so it has joined it.
import fs from 'node:fs';
import path from 'node:path';
import { open, sleep, ok, done, closeAll, identity, access, nodeOfKey, openCard, askHistory, openHistory, closeHistory, historyState, pillCloud, openAdmin, pendingRequests, answerRequest, waitSynced, pushInit, channelConversation, directConversation, REGISTERED, A_URL, B_URL, RUN } from './lib.mjs';

await closeAll();
const A = await open(A_URL);
const B = await open(B_URL, { init: pushInit('ap02') }); // a browser that allows notifications when asked
const b = await identity(B);
ok('AP.1 B node = crc32(B key)', !!b.node && b.node === nodeOfKey(b.pub), b.node);
ok('AP.2 A is Admin, B is Anonymous', (await access(A)) === 'Admin' && (await access(B)) === 'Anonymous');

// What the settings page of the open channel shows about approvals.
const notify = () => B.ev(`(() => { const q = s => document.querySelector('[data-testid=' + s + ']');
  return { state: q('notify-icon')?.dataset.state ?? null, status: q('notify-status')?.textContent.trim() ?? null, ask: q('notify-action')?.textContent.trim() ?? null,
    switch: q('notify-switch')?.checked ?? null }; })()`);
const notifyIs = state => B.waitFor(`document.querySelector('[data-testid=notify-icon]')?.dataset.state === '${state}'`, 20000);

await openCard(B, 'LongFast');
let pill = await pillCloud(B);
ok('AP.3 the thread header pill has a slashed grey cloud: nothing is stored', /bi-cloud-slash/.test(pill?.icon) && !pill.stored && /History: not stored/.test(pill.label), JSON.stringify(pill));
await openHistory(B);
let h = await historyState(B), n = await notify();
const section = await B.ev(`document.querySelector('[data-testid=approval-section]')?.innerText ?? ''`);
ok('AP.4 the settings page says what needs the admin: History "Not stored on the server." with "Ask the admin" and the public key warning, Notifications "Not asked for yet." with "Ask the admin"',
  /Needs the admin's approval/i.test(section) && /Not stored on the server/.test(h.status) && h.approval === 'none' && h.ask === 'Ask the admin' && h.loadChecked === null
    && /uses the public default key/.test(h.warning) && n.state === 'ask' && n.status === 'Not asked for yet.' && n.ask === 'Ask the admin', JSON.stringify([h, n]));
const broadcastRow = await B.ev(`!!document.querySelector('[data-testid=channel-ask-admin]')`);
ok('AP.4b there is nothing to ask for Broadcast: a relay alone needs no approval, and on the registered stack LongFast is approved in advance', !broadcastRow, `registered ${REGISTERED}`);
await closeHistory(B);

ok('AP.5 B asks for history (the row, then its confirm step): waiting for the admin', (await askHistory(B)) === 'pending');
await openHistory(B);
await B.ev(`document.querySelector('[data-testid=notify-action]')?.click(); true`);
const asked = await notifyIs('pending');
h = await historyState(B); n = await notify();
ok('AP.6 and for notifications: each row says it waits, history\'s request can be cancelled',
  asked && h.canCancel && h.ask === null && /Waiting for the admin's approval/.test(h.status) && n.status === 'Waiting for approval.' && n.ask === null, JSON.stringify([h, n]));
await closeHistory(B);
await openAdmin(B);
const mine = await B.ev(`[...document.querySelectorAll('[data-testid=my-request]')].map(r => r.dataset.what + ': ' + r.innerText.replace(/\\s*\\n\\s*/g, ' | '))`);
ok('AP.7 Connection → Approvals lists both under "You asked for", waiting',
  mine.length === 2 && mine.some(t => /^history: History for LongFast \| Waiting for the admin/.test(t)) && mine.some(t => /^notifications: Notifications for LongFast \| Waiting for the admin/.test(t)), JSON.stringify(mine));

await openAdmin(A);
const requests = await pendingRequests(A);
const fingerprint = b.pub.replace(/=+$/, '').slice(-6);
const of = what => requests.find(r => r.what === what)?.text ?? '';
ok('AP.8 the admin\'s list shows both requests with B\'s name, node and key fingerprint, and warns that the default key lets anyone join',
  requests.length === 2 && ['history', 'notifications'].every(w => of(w).includes('for LongFast') && of(w).includes(b.stored.LongName) && of(w).includes(b.node) && of(w).includes('key …' + fingerprint) && /Default key: anyone can join/.test(of(w))),
  JSON.stringify(requests));
const head = await A.ev(`document.querySelector('details.pref-acc[data-group=Approvals] summary')?.innerText.replace(/\\s*\\n\\s*/g, ' | ') ?? ''`);
ok('AP.8b the Approvals header counts them', /Admin · 2 requests waiting/.test(head), head);
const approvedIt = await answerRequest(A, 'history', 'LongFast'), deniedIt = await answerRequest(A, 'notifications', 'LongFast', 'deny');
const rows = () => A.ev(`(() => { const all = s => [...document.querySelectorAll('[data-testid=' + s + ']')].map(r => r.dataset.what + ': ' + r.innerText.replace(/\\s*\\n\\s*/g, ' | '));
  return { approved: all('approved-row'), refused: all('refused-row'), open: document.querySelectorAll('[data-testid=approval-request]').length }; })()`);
let list = await rows();
ok('AP.9 the admin approves history and denies notifications: one under Approved, one under Not approved, none waiting',
  approvedIt && deniedIt && list.open === 0 && list.approved.some(t => /^history: LongFast \|.*By you/.test(t)) && list.refused.some(t => /^notifications: Notifications for LongFast \| By you/.test(t)), JSON.stringify(list));

const file = () => fs.readFileSync(path.join(RUN, 'state', 'approvals.json'), 'utf8');
const answers = () => JSON.parse(file()).decisions;
const sides = [directConversation('LongFast', 'AQ=='), channelConversation('LongFast', 'AQ==')].sort().join(' ');
const answer = what => answers().find(d => d.what === what && [...d.conversations].sort().join(' ') === sides);
const adminNode = (await identity(A)).node;
ok('AP.10 approvals.json holds both answers for the two sides of LongFast, the no too, each by the admin\'s node',
  answer('history')?.approved === true && answer('notifications')?.approved === false && answer('history').by === adminNode && answer('notifications').by === adminNode, file());
const saved = file();
ok('AP.11 it holds ids and answers only: no other field, no key of a channel, nothing of who asked',
  answers().every(d => Object.keys(d).every(k => ['what', 'conversations', 'approved', 'by', 'at', 'number', 'peerNodes'].includes(k)))
    && ['AQ==', b.node, b.pub, b.stored.PrivateKey, Buffer.from(b.pub, 'base64').toString('hex'), b.stored.LongName].every(x => !saved.includes(x)), saved);

await openCard(B, 'LongFast');
const stored = `!!document.querySelector('.conv-thread .channel-history-cloud.stored')`;
const green = await B.waitFor(stored, 20000);
pill = await pillCloud(B);
ok('AP.12 B\'s cloud turns filled and green: stored, and B loads it', green && /bi-cloud-check-fill/.test(pill?.icon) && /History: stored, loading/.test(pill.label), JSON.stringify(pill));
await openHistory(B);
h = await historyState(B); n = await notify();
ok('AP.13 the rows: history "Kept on the server for its members." with the load switch on, notifications "Not approved by the admin." with "Ask again"',
  h.approval === 'approved' && /Kept on the server for its members/.test(h.status) && h.loadChecked === true && h.loadDisabled === false && !h.canEnd
    && n.state === 'denied' && n.status === 'Not approved by the admin.' && n.ask === 'Ask again', JSON.stringify([h, n]));
await B.ev(`document.querySelector('[data-testid=notify-action]')?.click(); true`);
ok('AP.14 whoever was told no can ask again', await notifyIs('pending'), JSON.stringify(await notify()));
await openAdmin(A);
const again = await answerRequest(A, 'notifications', 'LongFast');
const on = await notifyIs('on');
n = await notify();
ok('AP.15 approved this time: B has a switch of its own, on', again && on && n.switch === true && n.status === 'On' && answer('notifications')?.approved === true, JSON.stringify(n));

await openAdmin(A);
await A.ev(`document.querySelector('[data-testid=approved-row][data-what=notifications] [data-testid=take-back]')?.click(); true`);
await A.waitFor(`!!document.querySelector('[data-testid=delete-confirm]')`, 5000);
const question = await A.ev(`document.querySelector('.app-modal')?.innerText ?? ''`);
await A.ev(`document.querySelector('[data-testid=delete-confirm]')?.click(); true`);
await A.waitFor(`!document.querySelector('[data-testid=approved-row][data-what=notifications]')`, 10000);
list = await rows();
ok('AP.16 the admin takes it back after a question: gone from Approved, written down as a no',
  /Take back notifications for LongFast\?/.test(question) && !list.approved.some(t => t.startsWith('notifications:')) && list.refused.some(t => t.startsWith('notifications:')) && answer('notifications')?.approved === false, `${question} ${JSON.stringify(list)}`);
const gone = await notifyIs('denied');
n = await notify(); h = await historyState(B);
ok('AP.17 B\'s switch is gone and the row says no; history, approved on its own, is untouched', gone && n.switch === null && h.approval === 'approved', JSON.stringify([n, h.approval]));
await closeHistory(B);

await B.tab('Settings');
await B.clickText('button', 'Regenerate'); await sleep(500);
const warning = await B.all();
ok('AP.18 the Regenerate warning: a new node, approval lost', /becomes a new node/.test(warning) && /approval or admin access tied to your old key is lost/.test(warning));
await B.clickText('button', 'Yes, regenerate'); await sleep(9000);
const b2 = await identity(B);
ok('AP.19 regenerated: new key and node, node = crc32(key)', b2.pub !== b.pub && b2.node !== b.node && b2.node === nodeOfKey(b2.pub), `${b.node} -> ${b2.node}`);
ok('AP.20 regenerated B is Anonymous', (await access(B)) === 'Anonymous', await access(B));
await openCard(B, 'LongFast');
const still = await B.waitFor(stored, 30000);
ok('AP.21 the channel\'s approval is not the old identity\'s: the new one is served its history at once, and has joined it', still && await waitSynced(B), JSON.stringify(await pillCloud(B)));
// The next scripts' tabs are given their channels again, without what this one switched on here.
await B.ev(`['mesh_channels', 'notify_asked', '__perm', '__sub'].forEach(k => localStorage.removeItem(k)); true`);
done();
