// RL: after a reload (chat is not saved) everything comes back from relay history: DMs from an old number decrypt
// even when its thread is opened first, channel history replays, and renumbered numbers stay hidden.
import { open, ok, done, closeAll, nodeCards, openConversation, A_URL } from './lib.mjs';

await closeAll();
const A = await open(A_URL);
let t = await openConversation(A, '5eed0015');
ok('RL.1 DM thread with the old number opened first: both DMs decrypt from history', /dm before renumber/.test(t) && /dm after renumber/.test(t), (t.match(/dm (before|after) renumber/g) || []).join(',') || (t.match(/Waiting for[^\n]*/) || [''])[0]);
t = await openConversation(A, 'LongFast');
ok('RL.2 LongFast history replays the radio text', /hello from radio one/.test(t));
const cards = await nodeCards(A);
ok('RL.3 renumbered old numbers stay hidden after their NodeInfos replay', !/!5eed001[125]/.test(cards), cards.split('\n').filter(l => /5eed/.test(l)).join(' // '));
ok('RL.4 the number with another key is still there', cards.includes('!5eed0014'));
t = await openConversation(A, '5eed0015');
ok('RL.5 the DM thread still decrypts after the channel history replayed', /dm before renumber/.test(t) && /dm after renumber/.test(t));
done();
