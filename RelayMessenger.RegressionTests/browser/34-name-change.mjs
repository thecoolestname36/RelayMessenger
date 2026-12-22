// NC: a changed name reaches the people you talk to. The announce goes out on the primary channel only, so someone who was away, or
// does not have that channel, gets it from the NodeInfo that precedes the first message on the channel they share.
import crypto from 'node:crypto';
import { open, sleep, ok, done, closeAll, openConversation, keepHistory, waitSynced, A_URL, B_URL } from './lib.mjs';
const KEY = crypto.randomBytes(32).toString('base64');
const MF = { Name: 'MediumFast', Psk: 'AQ==' }, PV = { Name: 'Priv34', Psk: KEY, LoadHistory: true }, OTHER = { Name: 'Other', Psk: 'AQ==' };
const setCh = (p, l) => p.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(l))}); true`);
const say = async (p, t) => { await openConversation(p, 'Priv34'); await p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(t)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`); await sleep(300); await p.ev(`document.querySelector('.conv-send').click(); true`); await sleep(2500); };
const rename = async (p, n) => {
  await p.ev(`document.querySelector('.app-bar [data-testid=header-node]').click(); true`); await sleep(1000);
  await p.ev(`(()=>{const i=[...document.querySelectorAll('.pref-field')].find(f=>f.textContent.includes('Long name')).querySelector('input'); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(i, ${JSON.stringify(n)}); i.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`); await sleep(400);
  await p.ev(`[...document.querySelectorAll('button')].find(b=>b.textContent.trim()==='Save').click(); true`); await sleep(2500);
};
const seen = async (p, t) => { await openConversation(p, 'Priv34'); await sleep(2500); return p.ev(`(() => { let e=[...document.querySelectorAll('.conv-bubble')].find(b=>b.textContent.includes(${JSON.stringify(t)})); if(!e) return 'MESSAGE MISSING'; while(e && !e.matches('.conv-sender')) e=e.nextElementSibling; return e?.querySelector('.conv-sender-name').textContent.trim(); })()`); };
await closeAll();
let A = await open(A_URL); await setCh(A, [MF, PV]); await A.close(); A = await open(A_URL); await sleep(3000);
await openConversation(A, 'Priv34'); await keepHistory(A, 'Keep history');
let B = await open(B_URL); await setCh(B, [MF, PV]); await B.close(); B = await open(B_URL); await sleep(3000);
await rename(B, 'Name One'); await say(B, 'text one');
let n = await seen(A, 'text one'); ok('NC.1 both online, the same primary channel: the new name shows', n === 'Name One', n);
await A.close(); await sleep(1500);
await rename(B, 'Name Two'); await say(B, 'text two');
A = await open(A_URL); await waitSynced(A);
n = await seen(A, 'text two'); ok('NC.2 away while the other was renamed: the new name comes with the stored message', n === 'Name Two', n);
await setCh(B, [OTHER, PV]); await B.close(); B = await open(B_URL); await sleep(3000);
await rename(B, 'Name Three'); await say(B, 'text three');
n = await seen(A, 'text three'); ok('NC.3 the other\'s primary is a channel we do not have: the new name comes with the next message', n === 'Name Three', n);
// Leave both as the scripts after this one expect them.
for (const p of [A, B]) await p.ev(`localStorage.removeItem('mesh_channels'); true`);
await closeAll(); done();
