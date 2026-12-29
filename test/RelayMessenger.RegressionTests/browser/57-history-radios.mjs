// HR2: a channel's history holds what radios write, also where everybody sends Direct and it was approved before any radio was heard.
// With a public key the app names both sides from the start. With a key of its own the server learns the name only once a radio was heard: then
// any member's app names that side by itself, and the approval covers it. Turned off, both sides are off and deleted. A is the admin, B a member.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { sleep, ok, done, closeAll, radio, say, openCard, openHistory, closeHistory, answerAsAdmin, radioTry, pendingRequests, openAdmin, directConversation, channelConversation, channelSpec, ownStamp, A_URL, B_URL, RUN } from './lib.mjs';
import { person, goOffline, goOnline, TAG } from './direct.mjs';

const J = JSON.stringify;
// The public channel has LongFast's key and, by its name, its hash too: only the name a packet carries tells the app where it belongs.
const hash = name => Buffer.from(name).reduce((x, b) => x ^ b, 0);
let clash; do clash = `HO${crypto.randomBytes(4).toString('hex')}`; while (hash(clash) !== hash('LongFast'));
const open = { Name: clash, Psk: 'AQ==', Mode: 1 }, own = { Name: `HS${TAG}`, Psk: crypto.randomBytes(32).toString('base64'), Mode: 1 };
const has = (p, t, ms = 30000) => p.waitFor(`[...document.querySelectorAll('.conv-text')].some(e => e.textContent === ${J(t)})`, ms);
const says = (c, t) => radio('text', 'canon', `HR${TAG}`, t, '--channel', `${c.Name}:${c.Psk}`);
const join = async (p, list = [open, own]) => {
  await p.ev(`(() => { const c = JSON.parse(localStorage.getItem('mesh_channels')); c.push(...${J(list)}); localStorage.setItem('mesh_channels', JSON.stringify(c)); return true; })()`);
  await p.send('Page.reload'); await p.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(4000);
};
/** The saved answers about the channel's history, each with the sides it holds for ("direct", "air"). */
const answers = c => JSON.parse(fs.readFileSync(path.join(RUN, 'state', 'approvals.json'), 'utf8')).decisions.filter(d => d.what === 'history')
  .map(d => ({ approved: d.approved, sides: d.conversations.map(id => id === directConversation(c.Name, c.Psk) ? 'direct' : id === channelConversation(c.Name, c.Psk) ? 'air' : '?').join('+') })).filter(d => /direct|air/.test(d.sides));
/** How many stored packets of one side the server hands the admin on another device, the tool, which keeps its stamp; or, with a `stamp`, whoever has that key and it. */
const paged = (c, side, keyfile = path.join(RUN, 'admin.key'), stamp = null) => Number(/(\d+) packets per start/.exec(radioTry('webstream', '--channel', `${c.Name}:${c.Psk}`, '--side', side, '--keyfile', keyfile, ...(stamp ? ['--stamp', stamp] : [])).out)?.[1] ?? -1);
const click = (p, id) => p.ev(`(() => { const b = document.querySelector('[data-testid=${id}]'); b?.click(); return !!b; })()`);
const line = p => p.ev(`document.querySelector('[data-testid=history-radios]')?.innerText.replace(/\\s+/g, ' ').trim() ?? null`);
/** The admin approves the channel's history on its settings page; what the page says of radios then. */
const approve = async c => {
  await openCard(A, c.Name); await openHistory(A);
  await click(A, 'history-ask'); await sleep(400); await click(A, 'history-ask-yes');
  const kept = await A.waitFor(`document.querySelector('[data-testid=history-approval]')?.dataset.state === 'approved'`, 15000);
  await sleep(1500); const said = await line(A); await closeHistory(A);
  return { kept, said };
};
/** B is away while a radio writes; whether B has the text after coming back. B's app must know of the approval first: what this checks is written after it joined. */
const missed = async (c, text) => {
  await openCard(B, c.Name); await B.waitFor(`!!document.querySelector('.conv-thread .channel-history-cloud.stored')`, 20000);
  await sleep(1500); await goOffline(B);
  says(c, text); await sleep(1500);
  const none = !(await has(B, text, 1500));
  await goOnline(B);
  const got = await has(B, text);
  if (got) return { none, got };
  const key = path.join(RUN, 'hr-away.key'), stamp = await ownStamp(B, c.Name, c.Psk); fs.writeFileSync(key, B.who.key); // what the server has for B: nothing means that B joined too late, else B's app missed it
  return { none, got, stamp, server: [paged(c, 'direct', key, stamp), paged(c, 'broadcast', key, stamp)] };
};

await closeAll();
let A = await person(A_URL, 'Hr Admin', 'HRA', { admin: true }); const B = await person(B_URL, 'Hr Away', 'HRB', { gate: true });
await join(A); await join(B);
for (const c of [open, own]) radio('nodeinfo', 'canon', `HR${TAG}`, `Hr Radio ${TAG}`, '--channel', `${c.Name}:${c.Psk}`);

const first = await approve(open);
ok('HR2.1 a channel with the public key, all Direct, no radio heard: the admin approves its history, and nothing is said to be left out', first.kept && first.said === null, J(first));
const m1 = await missed(open, `hr2 one ${TAG}`);
ok('HR2.2 what a radio writes while B is away comes from the history', m1.none && m1.got, J(m1));

const second = await approve(own);
ok('HR2.3 the same for a channel with a key of its own: the server is told its Direct side only, not its name', second.kept && second.said === null && J(answers(own)) === J([{ approved: true, sides: 'direct' }]), J([second, answers(own)]));

// The admin's app is closed: B's alone hears the radio, and nobody is asked.
await A.close();
await openCard(B, own.Name);
says(own, `hr2 two ${TAG}`);
const heard = await has(B, `hr2 two ${TAG}`);
let covered = [];
for (let i = 0; i < 30 && covered[0]?.sides !== 'direct+air'; i++) { await sleep(500); covered = answers(own); }
await sleep(1500); await openHistory(B); const row = await line(B); await closeHistory(B);
ok('HR2.4 a radio is heard there: a member\'s app names that side by itself, the one approval covers both, and the settings page has nothing to say or to tap', heard && row === null && J(covered) === J([{ approved: true, sides: 'direct+air' }]), J([heard, row, covered]));
const m2 = await missed(own, `hr2 three ${TAG}`);
ok('HR2.5 the next one comes from the history', m2.none && m2.got, J(m2));

// Off is off for all of it, and one answer turns it on again.
A = await person(A_URL, 'Hr Admin', 'HRA', { admin: true }); // a browser that has never had the channel
await join(A, [own]);
await openAdmin(A);
const nobodyAsked = (await pendingRequests(A)).filter(r => r.text.includes(own.Name)).length === 0;
// The tool pages as the admin, on a device of its own: from this first call on it gets what is written.
const joined = [paged(own, 'direct'), paged(own, 'broadcast')]; // -1: the tool got no answer
says(own, `hr2 four ${TAG}`); await openCard(B, own.Name); await say(B, `hr2 direct ${TAG}`); await sleep(1500);
const live = await has(B, `hr2 four ${TAG}`, 3000), on = [paged(own, 'direct'), paged(own, 'broadcast')]; // live but not stored: the history lost it, not the radio
await openCard(A, own.Name); await openHistory(A);
await A.waitFor(`!!document.querySelector('[data-testid=settings-take-back][data-what=history]')`, 10000);
await click(A, 'settings-take-back'); await A.waitFor(`!!document.querySelector('[data-testid=take-back-dialog]')`, 5000);
await A.ev(`document.querySelector('[data-testid=take-back-dialog] [data-testid=delete-confirm]').click(); true`);
const off = await A.waitFor(`document.querySelector('[data-testid=history-approval]')?.dataset.state === 'denied'`, 15000);
const left = [paged(own, 'direct'), paged(own, 'broadcast')], no = answers(own);
ok('HR2.6 the admin turns it off: one answer for the whole channel, and what web apps and radios wrote is gone', nobodyAsked && joined.every(n => n >= 0) && live && on[0] > 0 && on[1] > 0 && off && J(left) === J([0, 0]) && J(no) === J([{ approved: false, sides: 'direct+air' }]), J({ nobodyAsked, joined, live, on, off, left, no }));
await closeHistory(A);
const anew = await approve(own);
const m3 = await missed(own, `hr2 five ${TAG}`);
ok('HR2.7 approved again: radios are included, nothing more to tap', anew.kept && anew.said === null && m3.none && m3.got && J(answers(own)) === J([{ approved: true, sides: 'direct+air' }]), J([anew, m3, answers(own)]));
await A.close(); await B.close();
done();
