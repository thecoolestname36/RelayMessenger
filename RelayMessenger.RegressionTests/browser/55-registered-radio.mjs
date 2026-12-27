// RR: a radio writes to a web user on a relay that has Relay Services registered (docs/conversation-modes-plan.md §4.3): shown, the text
// field closed, and no acknowledgment reaches the radio until an admin approves the conversation; then both ways. Once with a radio whose
// node number comes from its key, once with one whose number does not (firmware up to 2.7): there the admin's list names the number.
// A is the admin, B the web user; the tool's radio prints what the app sends it.
import crypto from 'node:crypto';
import fs from 'node:fs';
import { named, identity, sleep, ok, done, closeAll, say, openCard, approveRequest, openAdmin, answerRequest, radio, radioKey, radioAsync, radioListen,
  channelsInit, broadcastChannel, ADMIN_KEYFILE, REGISTERED, A_URL, B_URL } from './lib.mjs';

const TAG = crypto.randomBytes(2).toString('hex');
const J = JSON.stringify;
const has = (p, t, ms = 20000) => p.waitFor(`[...document.querySelectorAll('.conv-text')].some(e => e.textContent === ${J(t)})`, ms);
const channels = [broadcastChannel('LongFast', 'AQ==', 0)];
async function user(url, long, short, key = null) {
  const init = channelsInit(channels) + (key ? `try { if (!localStorage.getItem('mesh_identity')) localStorage.setItem('mesh_identity', ${J(J({ LongName: long, ShortName: short, PrivateKey: key }))}); } catch {}` : '');
  const p = await named(url, long, short, { seed: false, context: true, init });
  Object.assign(p, await identity(p), { long });
  await p.tab('Conversations');
  return p;
}
/** The open thread of a message: the field, what says why it is closed, and the button that asks. */
const composer = p => p.ev(`(() => { const q = x => document.querySelector('[data-testid=' + x + ']'), f = document.querySelector('.conv-composer textarea');
  return { field: f ? (f.disabled ? 'closed' : 'open') : null, block: q('conv-blocked')?.dataset.block ?? null, words: q('conv-blocked')?.innerText.trim() ?? null,
    ask: q('conv-ask-admin')?.textContent.trim() ?? null, approval: q('conv-approval')?.dataset.state ?? null, note: q('conv-not-delivered')?.innerText.trim() ?? null,
    request: !!q('request-approve') }; })()`);
const skipAsk = p => p.ev(`document.querySelector('[data-testid=join-done], [data-testid=notification-ask-skip]')?.click(); true`);

await closeAll();
ok('RR.0 setup: this stack\'s relay has Relay Services registered', REGISTERED);
const A = await user(A_URL, `Rr Admin ${TAG}`, 'RRA', fs.readFileSync(ADMIN_KEYFILE, 'utf8').trim());
const B = await user(B_URL, `Rr Bea ${TAG}`, 'RRB');

/** @param from 'canon' (the number of the key, firmware 2.8) or a hex number of its own (older firmware). */
async function run(tag, from, seed, name) {
  const node = from === 'canon' ? radioKey(seed).node : `!${from}`;
  radio('nodeinfo', from, seed, name);
  await sleep(1000);
  /** The radio sends B a text that asks for an acknowledgment and listens: the tool's "ack ..." lines and "N acks". */
  const send = async (text, seconds) => (await radioAsync('dm', from, seed, B.node.slice(1), B.pub, text, '--await', String(seconds))).slice(1);
  const one = `${name} one`, two = `${name} two`, three = `${name} three`, reply = `${name} reply`;

  const first = await send(one, 4);
  await openCard(B, name);
  await skipAsk(B);
  const shown = await has(B, one);
  let c = await composer(B);
  ok(`${tag}.1 the radio's message is shown, as a request with nothing to type in`, shown && c.request && c.field === null, J(c));
  await approveRequest(B);
  await skipAsk(B);
  c = await composer(B);
  ok(`${tag}.2 approved as a request, the text field is still closed: the admin has to approve, and the thread offers to ask`,
    c.field === 'closed' && c.block === 'NotApproved' && c.ask === 'Ask the admin' && c.words === `Messages to ${name} go over the mesh. An admin has to approve that.`
      && c.note === `${name} shows what it wrote as not delivered until then.`, J(c));
  const second = await send(two, 4);
  ok(`${tag}.3 no acknowledgment reaches the radio, before the request is answered or after`, J(first) === J(['0 acks']) && J(second) === J(['0 acks']) && await has(B, two), J([first, second]));

  await B.ev(`document.querySelector('[data-testid=conv-ask-admin]')?.click(); true`);
  await B.waitFor(`document.querySelector('[data-testid=conv-approval]')?.dataset.state === 'Pending'`, 15000);
  c = await composer(B);
  ok(`${tag}.4 asked: it waits for the admin, the field stays closed`, c.approval === 'Pending' && c.field === 'closed' && c.ask === null, J(c));

  await openAdmin(A);
  await A.waitFor(`[...document.querySelectorAll('[data-testid=approval-request]')].some(r => r.innerText.includes(${J(B.long)}))`, 15000);
  const request = await A.ev(`(() => { const r = [...document.querySelectorAll('[data-testid=approval-request]')].find(r => r.innerText.includes(${J(B.long)}));
    return r ? { what: r.dataset.what, title: r.querySelector('.pref-title')?.textContent.trim(), node: r.querySelector('[data-testid=request-peer-node]')?.textContent.trim() ?? null } : null; })()`);
  ok(`${tag}.5 the admin's list asks for Broadcast for the two, ${from === 'canon' ? 'by their keys alone' : 'and names the radio\'s node number'}`,
    request?.what === 'broadcast' && request.title.startsWith('Broadcast for ') && (from === 'canon' ? request.node === null
      : request.node === `Also approves node number ${node}, which does not come from the key (a radio with older firmware).`), J(request));
  const approved = await answerRequest(A, 'broadcast', B.long);

  await openCard(B, name);
  await B.waitFor(`document.querySelector('.conv-composer textarea')?.disabled === false`, 20000);
  c = await composer(B);
  ok(`${tag}.6 approved: the field opens`, approved && c.field === 'open' && c.block === null, J(c));
  const third = await send(three, 6);
  ok(`${tag}.7 and the radio's next message is acknowledged`, third.length === 2 && third[0].startsWith('ack None of packet ') && third[1] === '1 acks' && await has(B, three), J(third));

  const answering = radioListen(from, seed, B.pub, 'ack', '--await', '10');
  await answering.ready;
  await say(B, reply);
  const confirmed = await B.waitFor(`[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${J(reply)})?.querySelector('[data-testid=conv-status]')?.dataset.status === 'Confirmed'`, 20000);
  const lines = await answering.done;
  ok(`${tag}.8 B's answer reaches the radio, which confirms it`, lines.some(l => l.startsWith('dm from ') && l.endsWith(`port TEXT_MESSAGE_APP text ${reply}`)) && confirmed, J(lines));
}

await run('RR', 'canon', `RR${TAG}`, `Rr Radio ${TAG}`);
await run('RR.old', `5e55${TAG}`, `RRo${TAG}`, `Rr Old ${TAG}`);

await A.close(); await B.close();
done();
