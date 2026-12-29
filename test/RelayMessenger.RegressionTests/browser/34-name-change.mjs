// NC: a changed name reaches the people you talk to. Saving it sends nothing on the mesh: the new name travels sealed with the next
// thing sent Direct (also in what a channel's stored history brings), and with "Announce node", which tells every channel, the way the
// user sends there. A and B share "Priv34", where both send Direct; B also broadcasts in "Air34", which A does not have. A fake radio
// listens as a gateway does. The admin approves Priv34's history first.
import crypto from 'node:crypto';
import { open, sleep, ok, done, closeAll, identity, openConversation, say, waitSynced, askApproval, channelSpec, channelsInit, directChannel, broadcastChannel, A_URL, B_URL } from './lib.mjs';
import { listen } from './keyless-radio.mjs';

const TAG = crypto.randomBytes(3).toString('hex');
const KEY = crypto.randomBytes(32).toString('base64');
const PRIV = directChannel('Priv34', KEY);
const AIR = broadcastChannel('Air34', crypto.randomBytes(32).toString('base64'), 0);
const approved = askApproval('history', channelSpec('Priv34', KEY));
// Two people nobody has heard of on the mesh: a name that was announced there wins over the one in a text. The origin is emptied once per run.
const FRESH = `try { if (localStorage.getItem('staged_34') !== '${TAG}') { localStorage.clear(); localStorage.setItem('staged_34', '${TAG}'); } } catch {}`;
const opts = channels => ({ seed: false, init: FRESH + channelsInit(channels, { always: true }) });

const write = async (p, t) => { await openConversation(p, 'Priv34'); await say(p, `${t} ${TAG}`); await sleep(1000); };
/** Types the new long name in Settings, User, and saves it. */
const rename = async (p, n) => {
  await p.ev(`document.querySelector('.app-bar [data-testid=header-node]').click(); true`); await sleep(1000);
  await p.ev(`(()=>{const i=[...document.querySelectorAll('.pref-field')].find(f=>f.textContent.includes('Long name')).querySelector('input'); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(i, ${JSON.stringify(n)}); i.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`); await sleep(400);
  await p.ev(`document.querySelector('[data-testid=user-names-save]').click(); true`); await sleep(2500);
};
/** The name above the message `t` in Priv34, as this tab shows it. */
const nameAbove = t => `(() => { let e=[...document.querySelectorAll('.conv-bubble')].find(b=>b.textContent.includes(${JSON.stringify(`${t} ${TAG}`)})); if(!e) return 'MESSAGE MISSING'; while(e && !e.matches('.conv-sender')) e=e.nextElementSibling; return e?.querySelector('.conv-sender-name').textContent.trim(); })()`;
const seen = async (p, t, want) => { await openConversation(p, 'Priv34'); await p.waitFor(`${nameAbove(t)} === ${JSON.stringify(want)}`, 10000); return p.ev(nameAbove(t)); };
/** Waits until the tab knows that Priv34's history is kept and is up to date: Services have then seen its member certificate. */
async function joined(p) {
  await p.tab('Conversations');
  const known = await p.waitFor(`!![...document.querySelectorAll('.conv-card')].find(c => c.querySelector('.conv-title')?.textContent.trim() === 'Priv34')?.querySelector('[data-testid=conv-mark-history]')`, 20000);
  const synced = await waitSynced(p, 30000);
  await sleep(3000);
  return known && synced;
}

await closeAll();
let A = await open(A_URL, opts([PRIV]));
const joinedA = await joined(A);
const B = await open(B_URL, opts([PRIV, AIR]));
await rename(B, 'Name One'); await write(B, 'text one');
let n = await seen(A, 'text one', 'Name One');
ok('NC.1 both online in a channel on Direct: the new name comes with the message', n === 'Name One', n);

await A.close(); await sleep(1500);
await rename(B, 'Name Two'); await write(B, 'text two');
A = await open(A_URL, opts([PRIV])); await waitSynced(A);
n = await seen(A, 'text two', 'Name Two');
ok('NC.2 away while the other was renamed: the new name comes with the message from the stored history', approved.code === 0 && joinedA && n === 'Name Two', `${approved.out}; ${joinedA}; ${n}`);

// Saving alone: nothing of B's goes on the air, and nothing tells A.
const gateway = (await identity(B)).node;
const radio = await listen();
const fromB = () => radio.heard().filter(h => h.gateway === gateway).map(h => h.topic);
await rename(B, 'Name Three');
await sleep(3000);
n = await seen(A, 'text two', 'Name Two');
ok('NC.3 saving a name sends nothing on the mesh, and the others still see the old one', fromB().length === 0 && n === 'Name Two', JSON.stringify({ heard: fromB(), n }));

await B.tab('Settings');
await B.ev(`document.querySelector('.app-bar [data-testid=header-node]').click(); true`);
await B.waitFor(`!!document.querySelector('[data-testid=user-announce]')`, 10000);
await B.ev(`document.querySelector('[data-testid=user-announce]').click(); true`);
const lines = `[...document.querySelectorAll('[data-testid=user-announced] li')].map(l => l.textContent.trim())`;
const said = await B.waitFor(`(() => { const l = ${lines}; return l.includes('Air34: sent on Broadcast') && l.includes('Priv34: sent Direct, to web apps'); })()`, 20000);
n = await seen(A, 'text two', 'Name Three');
ok('NC.4 "Announce node" tells both channels, each the way the user sends there, and the others see the new name without a message',
  said && fromB().some(t => t.includes('/Air34/')) && !fromB().some(t => t.includes('/Priv34/')) && n === 'Name Three', JSON.stringify({ said: await B.ev(lines), heard: fromB(), n }));
radio.close();

// Leave both as the scripts after this one expect them.
for (const p of [A, B]) await p.ev(`localStorage.removeItem('mesh_channels'); true`);
await closeAll(); done();
