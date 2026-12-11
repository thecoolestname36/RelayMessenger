// AN: a browser that has only looked stays silent on the mesh (no NodeInfo) until its user commits: the first message,
// saving the names or Announce. Until then the header node pill shows an exclamation mark and Settings → User says why.
// B starts from nothing here (no saved channels, identity or flags), so it also shows the app's own first-run channel.
import { open, sleep, ok, done, closeAll, identity, nodeCards, A_URL, B_URL } from './lib.mjs';

const pill = `document.querySelector('.app-bar [data-testid=header-node]')`;
const flag = p => p.ev(`localStorage.getItem('mesh_participating')`);
const warned = p => p.ev(`${pill}?.classList.contains('unannounced') === true`);
const typeInto = (p, label, value) => p.ev(`(()=>{const i=[...document.querySelectorAll('.pref-field')].find(f=>f.textContent.includes(${JSON.stringify(label)}))?.querySelector('input'); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(i, ${JSON.stringify(value)}); i.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);

// The listening browser (A) has LongFast, so B joins it there to be heard: a channel is matched by name and key.
const longFast = JSON.stringify(JSON.stringify([{ Name: 'LongFast', Psk: 'AQ==', PositionPrecision: 13, BroadcastPosition: false }]));
async function joinLongFast(p) {
  await p.ev(`localStorage.setItem('mesh_channels', ${longFast}); true`);
  await p.close();
  return open(B_URL, { seed: false });
}

async function freshB() {
  let B = await open(B_URL, { seed: false });
  await B.ev(`localStorage.clear(); true`);
  await B.close();
  return open(B_URL, { seed: false });
}

await closeAll();
const A = await open(A_URL); // the admin, listening
let B = await freshB();
const b = await identity(B);

const firstRun = await (async () => { await B.tab('Conversations'); return B.text(); })();
ok('AN.1 first run: one channel, Default', /\bDefault\b/.test(firstRun) && !/DefaultChannel/.test(firstRun), firstRun.slice(0, 80));
ok('AN.2 first run: Default does not carry our position', await B.ev(`JSON.parse(localStorage.getItem('mesh_channels') ?? '[]').some(c=>c.BroadcastPosition || c.PositionRequests)`) === false);
ok('AN.3 nothing sent yet: the flag is not saved', (await flag(B)) === null);
ok('AN.4 the header node pill carries the exclamation mark', await warned(B) && /not announced/i.test(await B.ev(`${pill}.title`)), await B.ev(`${pill}?.className`));
await sleep(3000);
ok('AN.5 the other browser has not heard of it', !(await nodeCards(A)).includes(b.node), b.node);

B = await joinLongFast(B);
await B.ev(`${pill}.click()`); await sleep(1200);
const t = await B.all();
ok('AN.6 tapping the pill opens Settings → User, with the explanation', /Settings/.test(await B.ev(`document.querySelector('.app-bar-title')?.textContent`)) && !!await B.ev(`document.querySelector('[data-testid=user-not-announced]')`) && /has not been announced/.test(t));
ok('AN.7 the Announce button is yellow', await B.ev(`document.querySelector('[data-testid=user-announce]')?.classList.contains('btn-warning') === true`));
ok('AN.8 Save (names) is off until something changes', await B.ev(`document.querySelector('[data-testid=user-names-save]')?.disabled === true`));
ok('AN.8b the explanation, Announce and Save share one bar: explanation on top, the two buttons on one row below it', await B.ev(`(() => { const bar = document.querySelector('[data-testid=user-actions]'); const q = id => bar?.querySelector('[data-testid=' + id + ']')?.getBoundingClientRect(); const n = q('user-not-announced'), a = q('user-announce'), s = q('user-names-save'); return !!(n && a && s) && n.bottom <= a.top && Math.abs(a.top - s.top) < 6; })()`));

// Typing alone saves nothing and sends nothing: Save is the commitment.
await typeInto(B, 'Short name', 'BEE'); await typeInto(B, 'Long name', 'Bee node'); await sleep(500);
ok('AN.9 typing a name sends nothing: still not announced', (await flag(B)) === null && await warned(B));
await B.ev(`document.querySelector('[data-testid=user-names-save]').click()`); await sleep(1500);
ok('AN.10 Save announces: the flag is saved', (await flag(B)) === '1', await flag(B));
ok('AN.11 the exclamation mark and the explanation are gone, Announce is green', !(await warned(B)) && !(await B.ev(`document.querySelector('[data-testid=user-not-announced]')`)) && await B.ev(`document.querySelector('[data-testid=user-announce]')?.classList.contains('btn-success') === true`));
const seen = await (async () => { for (let i = 0; i < 20; i++) { if ((await nodeCards(A)).includes(b.node)) return true; await sleep(1000); } return false; })();
ok('AN.12 the other browser now lists it', seen, (await nodeCards(A)).split('\n').filter(l => l.includes('BEE')).join(' // '));
const savedAnnounce = await B.ev(`localStorage.getItem('mesh_last_announce')`);
await B.close();
B = await open(B_URL, { seed: false });
ok('AN.13 a reload keeps it announced (flag and no warning)', (await flag(B)) === '1' && !(await warned(B)));
await sleep(3000); // past the start, where an announce would have saved a new time
ok('AN.13b the Save saved when it announced, and a reload within 5 minutes announces nothing more',
  /^\d+$/.test(savedAnnounce ?? '') && (await B.ev(`localStorage.getItem('mesh_last_announce')`)) === savedAnnounce, savedAnnounce);

// The other way in: the first message announces on its own.
await B.close();
B = await freshB();
const b2 = await identity(B);
B = await joinLongFast(B);
await B.tab('Conversations');
await B.ev(`[...document.querySelectorAll('.conv-card')].find(c=>c.innerText.includes('LongFast'))?.click()`); await sleep(1500);
await B.ev(`(()=>{const a=document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,'value').set.call(a, 'first words'); a.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);
ok('AN.14 a new browser (new identity) starts unannounced again', (await flag(B)) === null && await warned(B));
await B.ev(`document.querySelector('.conv-send')?.click()`); await sleep(3500);
ok('AN.15 the first message saves the flag and clears the warning', (await flag(B)) === '1' && !(await warned(B)), await flag(B));
const seen2 = await (async () => { for (let i = 0; i < 20; i++) { if ((await nodeCards(A)).includes(b2.node)) return true; await sleep(1000); } return false; })();
ok('AN.16 the other browser lists it (its NodeInfo went out ahead of the text)', seen2, b2.node);
done();
