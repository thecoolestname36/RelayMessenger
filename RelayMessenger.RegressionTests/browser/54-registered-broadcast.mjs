// RB: Broadcast on a relay that has Relay Services registered (docs/conversation-modes-plan.md §4.4, §4.5, §6). Not approved, a text reaches
// web apps only and the radio nothing; the request carries the number the user picked; denied and asked again; approved, the next one is on
// the air and both members' apps give the channel that number, also where one has another channel with it; taken back, neither. An admin
// approves a channel in advance on the Connection page. With Relay Services stopped a Broadcast goes Direct instead, and Resend puts it on
// the air once they are back. A is the admin, B asks; a fake radio listens as a gateway does. The channels are on the default key, so the
// radio can read what reaches it.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { named, identity, sleep, ok, done, closeAll, say, openCard, setSending, openAdmin, pendingRequests, answerRequest, askApproval, approvalStatus, answerAsAdmin,
  closeHistory, channelSpec, channelsInit, broadcastChannel, directChannel, ADMIN_KEYFILE, REGISTERED, PROJECT, A_URL, B_URL } from './lib.mjs';
import { listen, openDefaultKey } from './keyless-radio.mjs';

const TAG = crypto.randomBytes(2).toString('hex');
const J = JSON.stringify;
const services = how => execFileSync(path.join(PROJECT, 'scripts', 'start-services.sh'), [how], { stdio: ['ignore', 'ignore', 'inherit'] });
const num = node => parseInt(node.slice(1), 16);
const has = (p, t, ms = 20000) => p.waitFor(`[...document.querySelectorAll('.conv-text')].some(e => e.textContent === ${J(t)})`, ms);
const count = (p, t) => p.ev(`[...document.querySelectorAll('.conv-text')].filter(e => e.textContent === ${J(t)}).length`);
const bubbleOf = t => `[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${J(t)})`;
const bubble = (p, t) => p.ev(`(() => { const b = ${bubbleOf(t)}; const s = b?.querySelector('[data-testid=conv-status]'), m = b?.querySelector('[data-testid=msg-mode]');
  return b ? { mode: (s ?? m)?.dataset.mode ?? null, status: s?.dataset.status ?? null, words: (s ?? m)?.innerText.trim() ?? '' } : null; })()`);
const becomes = (p, t, status) => p.waitFor(`${bubbleOf(t)}?.querySelector('[data-testid=conv-status]')?.dataset.status === ${J(status)}`, 30000);
/** A channel's settings page, read once `until` holds there (30 s at most), then Back. */
async function settings(p, channel, until = 'true') {
  await openCard(p, channel);
  await p.ev(`document.querySelector('[data-testid=channel-settings-button]')?.click(); true`);
  await p.waitFor(`!!document.querySelector('[data-testid=channel-number-value]')`, 10000);
  await p.waitFor(until, 30000);
  const s = await p.ev(`(() => { const q = x => document.querySelector('[data-testid=' + x + ']'), a = q('channel-send-approval');
    return { number: q('channel-number-value')?.textContent.trim() ?? null, approval: a?.dataset.state ?? null, words: a?.innerText.trim() ?? null, ask: q('channel-ask-admin')?.textContent.trim() ?? null }; })()`);
  await closeHistory(p);
  return s;
}
const numberIs = n => `document.querySelector('[data-testid=channel-number-value]')?.textContent.trim() === '${n}'`;
const stateIs = s => `document.querySelector('[data-testid=channel-send-approval]')?.dataset.state === '${s}'`;

const hikers = `rbh-${TAG}`, early = `rbp-${TAG}`, other = `rbo-${TAG}`, otherPsk = crypto.randomBytes(32).toString('base64');
const main = broadcastChannel('LongFast', 'AQ==', 0);
const shared = [main, directChannel(hikers, 'AQ=='), directChannel(early, 'AQ==')];
const stage = (channels, key) => channelsInit(channels) + (key ? `try { if (!localStorage.getItem('mesh_identity')) localStorage.setItem('mesh_identity', ${J(J({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: key }))}); } catch {}` : '');
async function user(url, long, short, channels, key = null) {
  const p = await named(url, long, short, { seed: false, context: true, init: stage(channels, key) });
  p.node = (await identity(p)).node;
  await p.tab('Conversations');
  return p;
}

await closeAll();
ok('RB.0 setup: this stack\'s relay has Relay Services registered', REGISTERED);
// The other channel has number 5 for the admin's app: approved, or it would have none on this stack.
const pre = askApproval('broadcast', channelSpec(other, otherPsk), { number: 5 });
const A = await user(A_URL, `Rb Admin ${TAG}`, 'RBA', [...shared, directChannel(other, otherPsk, { Number: 5 })], fs.readFileSync(ADMIN_KEYFILE, 'utf8').trim());
const B = await user(B_URL, `Rb Bea ${TAG}`, 'RBB', shared);
const air = await listen();
/** The texts the radio got from B on a channel. */
const onAir = channel => air.heard().filter(h => h.channelId === channel && h.from === num(B.node)).map(openDefaultKey).filter(d => d?.portnum === 1).map(d => d.payload.toString('utf8'));
const anyOnAir = channel => air.heard().filter(h => h.channelId === channel && h.from === num(B.node)).length;
/** B writes, the admin reads: what both see, and whether anything of B's reached the radio in that time. */
async function write(channel, text) {
  const mark = anyOnAir(channel);
  await openCard(A, channel);
  await openCard(B, channel);
  await say(B, text);
  const got = await has(A, text);
  await becomes(B, text, 'Delivered');
  await sleep(1500);
  return { got, mine: await bubble(B, text), theirs: await bubble(A, text), packets: anyOnAir(channel) - mark };
}
const direct = w => w.got && w.packets === 0 && w.mine?.mode === 'direct' && w.mine.words === 'Relayed' && w.theirs?.mode === 'direct';

// ---- not approved ----
const chose = await setSending(B, hikers, 'broadcast', { number: 5 });
let s = await settings(B, hikers, stateIs('Pending'));
ok('RB.1 B chooses Broadcast and number 5: the request waits, the channel has no number, and the page says that B sends Direct until it is approved',
  pre.code === 0 && chose && s.approval === 'Pending' && s.number === 'None' && /for number 5\. You send Direct until it is approved\./.test(s.words), J(s));
let w = await write(hikers, `rb one ${TAG}`);
ok('RB.2 not approved: B\'s text reaches the web members only and the radio nothing', direct(w), J(w));

await openAdmin(A);
let requests = await pendingRequests(A);
ok('RB.3 the admin\'s list has the request with the number B picked', requests.some(r => r.what === 'broadcast' && r.text.includes(`Broadcast for ${hikers}, number 5`)), J(requests));
const denied = await answerRequest(A, 'broadcast', hikers, 'deny');
s = await settings(B, hikers, stateIs('Denied'));
ok('RB.4 denied: B reads "Not approved by the admin" and can ask again', denied && s.approval === 'Denied' && /Not approved by the admin\. You send Direct here\./.test(s.words) && s.ask === 'Ask again', J(s));
w = await write(hikers, `rb two ${TAG}`);
ok('RB.5 and B goes on sending Direct', direct(w), J(w));

await openCard(B, hikers);
await B.ev(`document.querySelector('[data-testid=channel-settings-button]')?.click(); true`);
await B.waitFor(`!!document.querySelector('[data-testid=channel-ask-admin]')`, 10000);
await B.ev(`document.querySelector('[data-testid=channel-ask-admin]').click(); true`);
await B.waitFor(`!!document.querySelector('[data-testid=channel-number-5]')`, 5000);
await B.ev(`document.querySelector('[data-testid=channel-number-5]').click(); true`);
await sleep(300);
await B.ev(`document.querySelector('[data-testid=channel-send-confirm]').click(); true`);
const again = await B.waitFor(stateIs('Pending'), 15000);
await closeHistory(B);
await openAdmin(A);
const approved = await answerRequest(A, 'broadcast', hikers);
const sb = await settings(B, hikers, numberIs(5)), sa = await settings(A, hikers, numberIs(5)), so = await settings(A, other);
ok('RB.6 asked again and approved: the channel has number 5 in B\'s app', again && approved && sb.number === '5' && sb.approval === null, J(sb));
ok('RB.7 and the same in the other member\'s app, which has another channel with that number; that one keeps it', sa.number === '5' && so.number === '5', J([sa, so]));
w = await write(hikers, `rb three ${TAG}`);
ok('RB.8 approved: the next text reaches the radio, once, and the member once, both marked Broadcast',
  J(onAir(hikers)) === J([`rb three ${TAG}`]) && w.got && await count(A, `rb three ${TAG}`) === 1 && w.mine?.words === 'Delivered to relay' && w.theirs?.mode === 'broadcast', J([onAir(hikers), w]));

const withdrawn = answerAsAdmin('broadcast', channelSpec(hikers, 'AQ=='), 'withdraw');
const gb = await settings(B, hikers, numberIs('None')), ga = await settings(A, hikers, numberIs('None'));
ok('RB.9 taken back: the number is gone in both apps', withdrawn.code === 0 && gb.number === 'None' && ga.number === 'None', J([withdrawn, gb, ga]));
w = await write(hikers, `rb four ${TAG}`);
ok('RB.10 and the next text does not reach the radio; the member gets it Direct', direct(w), J(w));

// The no that is left stays in the admin's list until it is removed there.
await openAdmin(A);
const refusedRow = `[...document.querySelectorAll('[data-testid=refused-row]')].find(r => r.dataset.what === 'broadcast' && r.innerText.includes(${J(hikers)}))`;
const stood = await A.waitFor(`!!(${refusedRow})`, 15000);
await A.ev(`(${refusedRow})?.querySelector('[data-testid=forget-refused]')?.click(); true`);
const removed = await A.waitFor(`!(${refusedRow})`, 15000);
const state = approvalStatus('broadcast', channelSpec(hikers, 'AQ==')).out;
w = await write(hikers, `rb five ${TAG}`);
ok('RB.10b the admin removes the no: it leaves the list, the channel is as if nobody had asked, and still nothing reaches the radio',
  stood && removed && state === 'none' && direct(w), J([stood, removed, state, w]));

// ---- approved in advance, on the Connection page ----
await openAdmin(A);
const fill = (id, value) => A.ev(`(() => { const i = document.querySelector('[data-testid=${id}]'); i.value = ${J(value)}; i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
await A.ev(`document.querySelector('[data-testid=pre-approve]')?.click(); true`);
await A.waitFor(`!!document.querySelector('[data-testid=pre-name]')`, 5000);
await fill('pre-name', early);
await fill('pre-key', 'AQ==');
await A.ev(`document.querySelector('[data-testid=pre-number-3]').click(); true`);
await sleep(500);
await A.ev(`document.querySelector('[data-testid=pre-approve-yes]').click(); true`);
const row = `[...document.querySelectorAll('[data-testid=approved-row]')].find(r => r.dataset.what === 'broadcast' && r.innerText.includes(${J(early)}))`;
// The list shows the first three of a service until asked for the rest.
await A.waitFor(`!document.querySelector('[data-testid=pre-approve-dialog]')`, 15000);
await sleep(1500);
await A.ev(`[...document.querySelectorAll('[data-testid=approved-more][aria-expanded=false]')].forEach(b => b.click()); true`);
await A.waitFor(`!!(${row})`, 10000);
const listed = await A.ev(`(${row})?.innerText ?? ''`);
ok('RB.11 the admin approves a channel nobody asked for, with its number: it is in the approved list', /Number 3/.test(listed), listed);
s = await settings(B, early, numberIs(3));
const sends = await setSending(B, early, 'broadcast');
w = await write(early, `rb early ${TAG}`);
ok('RB.12 B has its number at once, chooses Broadcast, asks nobody and is on the air', s.number === '3' && s.approval === null && sends && w.got && J(onAir(early)) === J([`rb early ${TAG}`]), J([s, onAir(early), w]));

// ---- Relay Services stopped ----
services('--stop');
const lost = `rb lost ${TAG}`;
await openCard(A, early);
await openCard(B, early);
await say(B, lost);
const fell = await becomes(B, lost, 'FellBack'), gotLost = await has(A, lost);
await sleep(1500);
const m = await bubble(B, lost), t = await bubble(A, lost);
ok('RB.13 Relay Services stopped: "Broadcast failed, sent Direct"; the member has it Direct and the radio nothing',
  fell && gotLost && m?.words === 'Broadcast failed, sent Direct' && m.mode === 'direct' && t?.mode === 'direct' && !onAir(early).includes(lost), J([m, t, onAir(early)]));
const tapStatus = () => B.ev(`${bubbleOf(lost)}?.querySelector('[data-testid=conv-status]')?.click(); true`);
await tapStatus();
await B.waitFor(`!!document.querySelector('[data-testid=msg-status-details]')`, 5000);
const dialog = await B.ev(`(() => { const d = document.querySelector('[data-testid=msg-status-details]'), box = d?.closest('dialog');
  return { rows: [...d.querySelectorAll('div')].map(r => r.innerText.replace(/\\s+/g, ' ').trim()), text: box?.innerText ?? '', offer: box?.querySelector('[data-testid=msg-status-offer]')?.textContent.trim() ?? null }; })()`);
ok('RB.14 the details say what was meant, what happened on each way and why, and offer Resend',
  J(dialog.rows) === J(['Sent as Broadcast', 'Web apps Sent', 'Radios Not sent']) && dialog.text.includes('The server could not check the approval.') && dialog.offer === 'Resend', J(dialog));
await B.clickExact('.app-modal button', 'Close');

services('--wait');
await openCard(B, early);
await tapStatus();
await B.waitFor(`!!document.querySelector('[data-testid=msg-status-offer]')`, 10000);
await B.ev(`document.querySelector('[data-testid=msg-status-offer]')?.click(); true`);
await becomes(B, lost, 'Delivered');
await sleep(2000);
const r = await bubble(B, lost);
ok('RB.15 they are back: Resend puts it on the air, where the radio gets it', J(onAir(early).filter(x => x === lost)) === J([lost]) && r?.words === 'Delivered to relay' && r.mode === 'broadcast', J([onAir(early), r]));
ok('RB.16 and no member sees it twice', await count(A, lost) === 1 && await count(B, lost) === 1, `${await count(A, lost)} ${await count(B, lost)}`);

air.close();
await A.close(); await B.close();
done();
