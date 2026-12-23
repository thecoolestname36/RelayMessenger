// RA: fake radios on the radio port: channel text, firmware 2.8 renumbering (both orders), an old number with
// another key, and DMs from an old number before and after it is renumbered. LongFast's history is approved first (and A has
// joined it), so 04-reload.mjs can have the history stream bring this traffic back (newest first, so a DM can arrive before its
// sender's NodeInfo).
import { open, sleep, ok, done, closeAll, identity, radio, radioKey, nodeCards, openConversation, openHistory, closeHistory, historyState, pillCloud, askHistory, askApproval, channelSpec, A_URL } from './lib.mjs';

await closeAll();
const A = await open(A_URL);
const me = await identity(A);
// The admin's own request is approved at once; 02 leaves it approved, and asking again changes nothing.
const approval = askApproval('history', channelSpec('LongFast', 'AQ=='));
await openConversation(A, 'LongFast');
const joined = await A.waitFor(`!!document.querySelector('.conv-thread [data-testid=channel-settings-button] .channel-history-cloud.stored')`, 20000);
await openHistory(A);
const h = await historyState(A);
ok('RA.1 LongFast\'s history is approved and A has joined it: stored from now on', /^approved/.test(approval.out) && joined && h.approval === 'approved' && /Kept on the server for its members/.test(h.status), `${approval.out} ${JSON.stringify(h)} ${JSON.stringify(await pillCloud(A))}`);
await closeHistory(A);

radio('nodeinfo', 'canon', 'R1', 'Radio1');
radio('text', 'canon', 'R1', 'hello from radio one'); await sleep(1500);
ok('RA.2 radio channel text arrives', /hello from radio one/.test(await openConversation(A, 'LongFast')));

// Renumbering, old number first: the old number shows until the 2.8 number announces the same key.
const r5 = radioKey('R5');
radio('nodeinfo', '5eed0011', 'R5', 'Renum5'); await sleep(1500);
ok('RA.3 an old (pre-2.8) number shows as a node', (await nodeCards(A)).includes('!5eed0011'));
radio('nodeinfo', 'canon', 'R5', 'Renum5'); await sleep(1500);
let cards = await nodeCards(A);
ok('RA.4 its crc32 number with the same key replaces it', cards.includes(r5.node) && !cards.includes('!5eed0011'), cards.split('\n').filter(l => l.includes('Renum5')).join(' // '));

// Canonical first, then the old number's NodeInfo (history replays in any order).
const r6 = radioKey('R6');
radio('nodeinfo', 'canon', 'R6', 'Renum6'); await sleep(800);
radio('nodeinfo', '5eed0012', 'R6', 'Renum6'); await sleep(1500);
cards = await nodeCards(A);
ok('RA.5 the old number arriving after its crc32 number is ignored', cards.includes(r6.node) && !cards.includes('!5eed0012'), cards.split('\n').filter(l => l.includes('Renum6')).join(' // '));

// An old number that holds a different key is not touched by another key's renumbering.
radio('nodeinfo', '5eed0014', 'R8', 'Keep8'); await sleep(800);
radio('nodeinfo', 'canon', 'R9', 'Nine'); await sleep(800);
radio('nodeinfo', '5eed0014', 'R9', 'Nine'); await sleep(1500);
cards = await nodeCards(A);
ok('RA.6 a number holding another key keeps its key and name', cards.split('\n').some(l => l.includes('!5eed0014') && l.includes('Keep8')), cards.split('\n').filter(l => l.includes('5eed0014')).join(' // '));

// DMs from an old number: before and after the radio is renumbered. The admin has the DM's history approved so 04 can reload it.
const r10 = radioKey('R10');
radio('nodeinfo', '5eed0015', 'R10', 'DmOld'); await sleep(1500);
await nodeCards(A);
await A.ev(`[...document.querySelectorAll('.node-card')].find(c=>c.innerText.includes('5eed0015'))?.click()`); await sleep(1000);
ok('RA.7 open a DM with the old number', await A.clickText('button', 'Message')); await sleep(2500);
const dmHistory = await askHistory(A);
ok('RA.8 the admin\'s own request for that conversation\'s history (its settings page) is approved at once', dmHistory === 'approved', String(dmHistory));
radio('dm', '5eed0015', 'R10', me.node.slice(1), me.pub, 'dm before renumber'); await sleep(2000);
ok('RA.9 a live DM from the old number decrypts', /dm before renumber/.test(await A.text()));
radio('nodeinfo', 'canon', 'R10', 'DmOld'); await sleep(1500);
radio('dm', '5eed0015', 'R10', me.node.slice(1), me.pub, 'dm after renumber'); await sleep(2000);
const t = await openConversation(A, '5eed0015');
ok('RA.10 a DM from the old number after renumbering still decrypts', /dm after renumber/.test(t) && /dm before renumber/.test(t), (t.match(/dm (before|after) renumber/g) || []).join(','));
cards = await nodeCards(A);
ok('RA.11 the renumbered DM radio shows once, under its crc32 number', !cards.includes('!5eed0015') && cards.includes(r10.node));
done();
