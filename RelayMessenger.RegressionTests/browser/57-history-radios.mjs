// HR2: a channel's history holds what radios write, also where everybody sends Direct and it was approved before any radio was heard.
// With a public key the app names both sides from the start. With a key of its own the server learns the name only once a radio was heard:
// until the admin adds that, the settings page says that messages from radios are not kept. A is the admin, B the one who is away.
import crypto from 'node:crypto';
import { sleep, ok, done, closeAll, radio, openCard, openHistory, closeHistory, answerAsAdmin, channelSpec, A_URL, B_URL } from './lib.mjs';
import { person, goOffline, goOnline, TAG } from './direct.mjs';

const J = JSON.stringify;
const open = { Name: `HO${TAG}`, Psk: 'AQ==', Mode: 1 }, own = { Name: `HS${TAG}`, Psk: crypto.randomBytes(32).toString('base64'), Mode: 1 };
const has = (p, t, ms = 30000) => p.waitFor(`[...document.querySelectorAll('.conv-text')].some(e => e.textContent === ${J(t)})`, ms);
const says = (c, t) => radio('text', 'canon', `HR${TAG}`, t, '--channel', `${c.Name}:${c.Psk}`);
const join = async (p, list = [open, own]) => {
  await p.ev(`(() => { const c = JSON.parse(localStorage.getItem('mesh_channels')); c.push(...${J(list)}); localStorage.setItem('mesh_channels', JSON.stringify(c)); return true; })()`);
  await p.send('Page.reload'); await p.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(4000);
};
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
/** B is away while a radio writes; whether B has the text after coming back. */
const missed = async (c, text) => {
  await openCard(B, c.Name); await sleep(1500); await goOffline(B);
  says(c, text); await sleep(1500);
  const none = !(await has(B, text, 1500));
  await goOnline(B);
  return { none, got: await has(B, text) };
};

await closeAll();
const A = await person(A_URL, 'Hr Admin', 'HRA', { admin: true }), B = await person(B_URL, 'Hr Away', 'HRB', { gate: true });
await join(A); await join(B);
for (const c of [open, own]) radio('nodeinfo', 'canon', `HR${TAG}`, `Hr Radio ${TAG}`, '--channel', `${c.Name}:${c.Psk}`);

const first = await approve(open);
ok('HR2.1 a channel with the public key, all Direct, no radio heard: the admin approves its history, and nothing is said to be left out', first.kept && first.said === null, J(first));
const m1 = await missed(open, `hr2 one ${TAG}`);
ok('HR2.2 what a radio writes while B is away comes from the history', m1.none && m1.got, J(m1));

const second = await approve(own);
ok('HR2.3 the same for a channel with a key of its own', second.kept && second.said === null, J(second));
says(own, `hr2 two ${TAG}`);
await openCard(A, own.Name);
const heard = await has(A, `hr2 two ${TAG}`);
await openHistory(A);
const told = await A.waitFor(`!!document.querySelector('[data-testid=history-radios]')`, 15000) && await line(A);
ok('HR2.4 a radio was heard there: the page says that messages from radios are not kept yet, and offers to keep them', heard && told === 'Messages from radios are not kept yet. Keep them too', J([heard, told]));
await click(A, 'history-radios-add');
const gone = await A.waitFor(`!document.querySelector('[data-testid=history-radios]')`, 15000);
await closeHistory(A);
const m2 = await missed(own, `hr2 three ${TAG}`);
ok('HR2.5 the admin keeps them too: the line goes, and the next one comes from the history', gone && m2.none && m2.got, J([gone, m2]));

// A yes to an earlier no, on the settings page: it covers what the channel is now, not what the no was about.
const early = { Name: `HT${TAG}`, Psk: crypto.randomBytes(32).toString('base64'), Mode: 1 };
await join(A, [early]); await join(B, [early]);
await approve(early);
answerAsAdmin('history', channelSpec(early.Name, early.Psk), 'withdraw');
radio('nodeinfo', 'canon', `HR${TAG}`, `Hr Radio ${TAG}`, '--channel', `${early.Name}:${early.Psk}`); says(early, `hr2 four ${TAG}`);
await openCard(A, early.Name); await openCard(B, early.Name);
const live = await has(A, `hr2 four ${TAG}`) && await has(B, `hr2 four ${TAG}`);
const anew = await approve(early);
const m3 = await missed(early, `hr2 five ${TAG}`);
ok('HR2.6 taken back and approved again after a radio was heard: radios are included, nothing more to tap', live && anew.kept && anew.said === null && m3.none && m3.got, J([live, anew, m3]));
await A.close(); await B.close();
done();
