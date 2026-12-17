// DL: a DM started from a contact link is Direct from its first message and needs no approval on either side, and a fake radio and a third
// web client receive nothing at all while it runs (a channel text sent after is seen to arrive at both, so the counts could have moved).
// Then a first text from someone with no link is a request: a DM after Approve, gone after Deny.
import { sleep, ok, done, closeAll, radio, openConversation, openCard, messageNode, approveRequest, denyRequest, deliveryState, say, thread, contactLink, openContactLink } from './lib.mjs';
import { A_URL, B_URL } from './lib.mjs';
import { person, watch, TAG } from './direct.mjs';

await closeAll();
const A = await person(A_URL, 'Bob', 'BOB');
const C = await person(A_URL, 'Sam Field', 'SAMF', { context: true });
const w = await watch(radio, [C]);
const [a, c] = [A.who, C.who];
// Bob and Sam are known to each other as people on the channel (Sam will need Bob's card in his Nodes list); Alice is not here yet.
await openConversation(A, 'LongFast'); await openConversation(C, 'LongFast');
await say(A, `dl hello ${TAG} from Bob`); await sleep(2500); await say(C, `dl hello ${TAG} from Sam`); await sleep(2500);
const B = await person(B_URL, 'Alice', 'ALIC');
const b = B.who;

// ---- the link ----
const link = await contactLink(A);
ok('DL.1 "Share my contact" gives a link with the contact in its fragment', /^https?:\/\/[^/]+\/#dm=[\w-]+&t=[\w-]+$/.test(link ?? ''), String(link));
await w.mark();
const opened = await openContactLink(B, link);
const open1 = await thread(B);
ok('DL.2 Alice opens the link: the DM is open, Direct, and she has written nothing yet', opened && /Direct/.test(open1.placeholder ?? '') && open1.status.length === 0, JSON.stringify(open1));
const first = `dl first ${TAG}`, reply = `dl reply ${TAG}`;
await say(B, first);
const arrived = await openCard(A, 'Alice');
const t1 = await thread(A);
ok('DL.3 her first text reaches Bob without a request, with the status line "Direct" on her side', arrived && !t1.request && t1.texts.some(x => x.includes(first)) && (await thread(B)).status.every(s => s.mode === 'direct'), JSON.stringify([t1, await thread(B)]));
await say(A, reply);
ok('DL.4 and Bob\'s answer is Direct too, without anyone having approved anything', await B.waitFor(`document.body.innerText.includes(${JSON.stringify(reply)})`, 20000) && (await thread(A)).status.every(s => s.mode === 'direct') && (await deliveryState(A)).mode === 'direct');
const quiet = await w.since();
ok('DL.5 the fake radio and the third web client received nothing at all in that time', quiet.radio.length === 0 && quiet.web[0].length === 0, `radio ${JSON.stringify(quiet.radio)}, third ${JSON.stringify(quiet.web[0])}`);
await w.mark();
radio('text', 'canon', `dl-control-${TAG}`, `dl control ${TAG}`);
const seen = await w.since();
ok('DL.6 control: a channel text sent after is seen to arrive at both', seen.radio.length === 1 && seen.web[0].length === 1, `radio ${seen.radio.length}, third ${seen.web[0].length}`);

// ---- requests ----
await messageNode(C, a.node);
await say(C, `dl request ${TAG}`);
const asked = await openCard(A, 'Sam');
const rq = await thread(A);
ok('DL.7 Sam has no link: his first text is a request on Bob\'s side (Deny and Approve, no composer), unread', asked && rq.request && rq.texts.some(x => x.includes(`dl request ${TAG}`)) && rq.placeholder === null, JSON.stringify(rq));
const approved = await approveRequest(A);
const dm = await thread(A);
await say(A, `dl welcome ${TAG}`);
ok('DL.8 Approve makes it a DM: Bob writes back, and Sam gets it', approved && !dm.request && dm.placeholder !== null && await C.waitFor(`document.body.innerText.includes('dl welcome ${TAG}')`, 20000));
radio('nodeinfo', 'canon', `dl-ridge-${TAG}`, 'Ridge Runner', '--short', 'RDGE'); await sleep(1500);
const me = a;
radio('dm', 'canon', `dl-ridge-${TAG}`, me.node.slice(1), me.pub, `dl radio request ${TAG}`);
const radioAsked = await openCard(A, 'Ridge Runner');
const rr = await thread(A);
const denied = await denyRequest(A);
await A.tab('Conversations');
const gone = !(await A.ev(`[...document.querySelectorAll('.conv-card')].some(c => c.innerText.includes('Ridge Runner'))`));
ok('DL.9 a radio\'s first DM is a request too; Deny deletes it', radioAsked && rr.request && denied && gone, JSON.stringify([rr, gone]));
w.close();
for (const p of [A, B, C]) await p.close();
done();
