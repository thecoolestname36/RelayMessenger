// AN: what the app says about its user, and when. A new browser starts with "Default" on Direct: two web apps talk there and no radio
// hears them. Saving the names sends nothing. Our NodeInfo goes on the air just before the first thing we send on Broadcast in a
// channel, only there, and again only when the name has changed; it never repeats by itself. "Announce node" goes, in each channel,
// the way the user sends there. A radio listens on the radio port throughout.
// B starts from nothing here (no saved channels, identity or flags), so it also shows the app's own first-run channel.
import { open, sleep, ok, done, closeAll, identity, nodeCards, openCard, say, setSending, broadcastChannel, directChannel, received, RX_INIT, A_URL, B_URL } from './lib.mjs';
import { listen, openDefaultKey } from './keyless-radio.mjs';

const pill = `document.querySelector('.app-bar [data-testid=header-node]')`;
const flag = p => p.ev(`localStorage.getItem('mesh_participating')`);
const warned = p => p.ev(`${pill}?.classList.contains('unannounced') === true`);
const typeInto = (p, label, value) => p.ev(`(()=>{const i=[...document.querySelectorAll('.pref-field')].find(f=>f.textContent.includes(${JSON.stringify(label)}))?.querySelector('input'); Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(i, ${JSON.stringify(value)}); i.dispatchEvent(new Event('input',{bubbles:true})); return true;})()`);
const saveNames = async (p, short, long) => {
  await p.tab('Settings'); await typeInto(p, 'Short name', short); await typeInto(p, 'Long name', long); await sleep(500);
  await p.ev(`document.querySelector('[data-testid=user-names-save]').click(); true`); await sleep(1500);
};
// Both channels on the default key, so the radio can read what kind of packet it hears.
const LF = broadcastChannel('LongFast', 'AQ==', 0), DEFAULT = directChannel('Default', 'AQ==');

await closeAll();
let A = await open(A_URL, { init: RX_INIT }); // the admin, listening
await A.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify([LF, DEFAULT]))}); true`);
await A.close(); A = await open(A_URL, { init: RX_INIT });
let B = await open(B_URL, { seed: false });
await B.ev(`localStorage.clear(); true`);
await B.close();
B = await open(B_URL, { seed: false });
const b = await identity(B);
const bNum = parseInt(b.node.slice(1), 16);
const radio = await listen();
/** What the radio has heard from B, as "channel:portnum" (1 text, 4 NodeInfo; "asks" where it asks for an answer), since `from`. */
const heard = (from = 0) => radio.heard().filter(h => h.from === bNum).slice(from).map(h => { const d = openDefaultKey(h); return `${h.channelId}:${d?.portnum}${d?.wantResponse ? ':asks' : ''}`; });
const count = () => radio.heard().filter(h => h.from === bNum).length;
/** Waits for n packets of B after `from`, then a little longer, so that one too many would show. */
const onAir = async (from, n) => { for (let i = 0; i < 50 && count() < from + n; i++) await sleep(500); await sleep(3000); return heard(from); };

await B.tab('Conversations');
const first = await B.ev(`[...document.querySelectorAll('.conv-card')].map(c => c.querySelector('.conv-title').textContent.trim() + ':' + c.querySelector('[data-testid=conv-card-mode]').textContent.trim() + (c.querySelector('[data-testid=conv-tile-number]') ? ':numbered' : '')).join()`);
ok('AN.1 first run: one channel, Default, on Direct and without a number', first === 'Default:Direct', first);
ok('AN.2 first run: Default does not carry our position', await B.ev(`JSON.parse(localStorage.getItem('mesh_channels') ?? '[]').some(c=>c.BroadcastPosition || c.PositionRequests)`) === false);
ok('AN.3 nothing sent yet: the flag is not saved', (await flag(B)) === null);
ok('AN.4 the header node pill carries the exclamation mark', await warned(B) && /not announced/i.test(await B.ev(`${pill}.title`)), await B.ev(`${pill}?.className`));
await sleep(3000);
ok('AN.5 neither the other browser nor the radio has heard of it', !(await nodeCards(A)).includes(b.node) && count() === 0, `${b.node} ${heard()}`);

await B.ev(`${pill}.click()`); await sleep(1200);
const t = await B.all();
ok('AN.6 tapping the pill opens Settings → User, which says that radios do not know us until we broadcast or announce',
  /Settings/.test(await B.ev(`document.querySelector('.app-bar-title')?.textContent`)) && !!await B.ev(`document.querySelector('[data-testid=user-not-announced]')`)
  && /Radios don't know you yet/.test(t) && /the first thing you send on Broadcast in a channel, or when you announce your node/.test(t));
ok('AN.7 the Announce button is yellow', await B.ev(`document.querySelector('[data-testid=user-announce]')?.classList.contains('btn-warning') === true`));
ok('AN.8 Save (names) is off until something changes', await B.ev(`document.querySelector('[data-testid=user-names-save]')?.disabled === true`));
ok('AN.8b Save says that it sends nothing to the mesh', await B.ev(`/Save keeps your names\\. It sends nothing to the mesh\\./.test(document.querySelector('[data-testid=user-actions]')?.textContent ?? '')`));
await saveNames(B, 'BEE', 'Bee node');
await sleep(2000);
ok('AN.9 saving the names sends nothing: not announced, the radio hears nothing, the other browser does not list it',
  (await B.ev(`JSON.parse(localStorage.getItem('mesh_identity')).LongName`)) === 'Bee node' && (await flag(B)) === null && await warned(B) && count() === 0 && !(await nodeCards(A)).includes(b.node), `${await flag(B)} ${heard()}`);

// The first-run channel: two web apps talk in it, and no radio hears them.
const hasText = (p, text) => p.waitFor(`document.querySelector('.conv-messages')?.textContent.includes(${JSON.stringify(text)})`, 20000);
await openCard(A, 'Default');
await openCard(B, 'Default');
await say(B, 'bee on direct');
const toA = await hasText(A, 'bee on direct');
await say(A, 'admin on direct');
ok('AN.10 in "Default" two web apps talk Direct', toA && await hasText(B, 'admin on direct'));
ok('AN.11 no radio hears any of it, and it is no part in the mesh: still not announced', count() === 0 && (await flag(B)) === null && await warned(B), heard().join());

// The first Broadcast in a channel: the NodeInfo goes first, there and nowhere else.
await B.ev(`localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify([DEFAULT, LF]))}); true`);
await B.close();
B = await open(B_URL, { seed: false });
await sleep(2000);
ok('AN.12 having a channel on Broadcast sends nothing by itself', count() === 0 && (await flag(B)) === null, heard().join());
await openCard(B, 'LongFast');
await say(B, 'first words');
let got = await onAir(0, 2);
ok('AN.13 the first text on Broadcast in a channel goes out after our NodeInfo, in that channel only', JSON.stringify(got) === '["LongFast:4","LongFast:1"]', got.join());
ok('AN.14 that saves the flag and clears the warning', (await flag(B)) === '1' && !(await warned(B)), await flag(B));
const cards = await nodeCards(A);
ok('AN.15 the other browser lists it', cards.includes(b.node) && /Bee node/.test(cards), cards.split('\n').filter(l => l.includes('BEE')).join(' // '));
await openCard(B, 'LongFast');
let from = count();
await say(B, 'second words');
got = await onAir(from, 1);
ok('AN.16 the next text goes alone: the NodeInfo does not repeat', JSON.stringify(got) === '["LongFast:1"]', got.join());
from = count();
await saveNames(B, 'BEE', 'Bee again');
await sleep(2000);
const quiet = count() === from;
await openCard(B, 'LongFast');
await say(B, 'third words');
got = await onAir(from, 2);
ok('AN.17 a changed name is not sent by Save, but goes before the next text', quiet && JSON.stringify(got) === '["LongFast:4","LongFast:1"]', `${quiet} ${got}`);

from = count();
await B.close();
B = await open(B_URL, { seed: false });
await sleep(5000);
ok('AN.18 a reload keeps it announced (flag and no warning) and sends nothing by itself', (await flag(B)) === '1' && !(await warned(B)) && count() === from, `${await flag(B)} ${heard(from)}`);

// "Announce node": each channel the way the user sends there.
const announce = async () => {
  await B.tab('Settings');
  await B.ev(`document.querySelector('[data-testid=user-announce]').click(); true`);
  await sleep(1500); // the lines of the announce before give way to this one's
  await B.waitFor(`document.querySelectorAll('[data-testid=user-announced] li').length > 0 && !document.querySelector('[data-testid=user-announced] li[data-state=Waiting]')`, 30000);
  return B.ev(`[...document.querySelectorAll('[data-testid=user-announced] li')].map(l => l.textContent.trim()).join(' / ')`);
};
const onWeb = async () => (await received(A)).filter(x => x.startsWith('web/1/ch/nodeinfo/')).length;
await saveNames(B, 'BEE', 'Bee calls');
from = count();
let before = await onWeb();
let lines = await announce();
got = await onAir(from, 1);
ok('AN.19 "Announce node" says where it went: on Broadcast in LongFast, Direct in Default', lines === 'LongFast: sent on Broadcast / Default: sent Direct, to web apps', lines);
ok('AN.20 the radio hears one NodeInfo, on LongFast, asking for theirs', JSON.stringify(got) === '["LongFast:4:asks"]', got.join());
ok('AN.21 the web members of the Direct channel get the node info there', await onWeb() > before && /Bee calls/.test(await nodeCards(A)), `${before} -> ${await onWeb()}`);

await setSending(B, 'LongFast', 'direct');
from = count();
before = await onWeb();
lines = await announce();
got = await onAir(from, 0);
ok('AN.22 with both channels on Direct it goes to their web members only, and no radio hears it',
  lines === 'LongFast: sent Direct, to web apps / Default: sent Direct, to web apps' && got.length === 0 && await onWeb() >= before + 2, `${lines} | radio ${got} | web ${before} -> ${await onWeb()}`);

radio.close();
// The next scripts' tabs are given their channels again.
await A.ev(`localStorage.removeItem('mesh_channels'); true`);
await B.ev(`localStorage.removeItem('mesh_channels'); true`);
done();
