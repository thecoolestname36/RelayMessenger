// NR: who may turn notifications on, and what the app says when it may not (docs/conversation-modes-plan.md §6 and §8). Same stubbed Web Push
// as 38 (lib.mjs pushInit; the tool's pushlog shows what reached the fake push service). A is the admin, B a new anonymous identity.
//   - A skipped chat is never asked again: B joins a channel from a link that says notify=1 while notifications are not approved; the popup
//     says "Ask the admin"; Skip turns that chat's notifications off and is remembered, so a reload, reopening the thread and the approval
//     arriving later show no popup, and the chat stays off until B turns it on in its settings.
//   - Each service has its own approval: a channel whose name and 1-byte hash another key already keeps history for cannot keep its own (the
//     page says to make a new channel), and notifications for it are approved all the same.
//   - Notifications need no trusted sender: on the public-key channel B asks, the admin approves, B's row turns on without another tap, and
//     each web app's text alerts the other; a radio's never does.
//   - The admin approves a channel nobody asked for only with its member certificate; a channel with no key has none and is named with an
//     empty key.
import crypto from 'node:crypto';
import fs from 'node:fs';
import { open, sleep, ok, done, closeAll, identity, access, radio, openConversation, openHistory, closeHistory, historyState, openAdmin, pendingRequests, answerRequest, answerAsAdmin, askApproval, pushInit, pushesFor, resetOrigin, directConversation, channelSpec, broadcastChannel, waitSynced, ADMIN_KEYFILE, A_URL, B_URL } from './lib.mjs';

const TAG = crypto.randomBytes(4).toString('hex');
const SK = `Sk${TAG.slice(0, 5)}`, SKKEY = crypto.randomBytes(32).toString('base64');
const RN = `Rn${TAG.slice(0, 5)}`, K1 = crypto.randomBytes(32), K2 = Buffer.from(K1); K2[0] ^= 0x55; K2[1] ^= 0x55; // same name and xor-hash, another key
const AEP = `a${TAG}`, BEP = `b${TAG}`;
const TAKEN = 'A channel with this name and another key already has history on this server. For history here, make a new channel with another name and share its link.';
const PUBLIC = 'Default key: anyone can join, and anyone\'s text would alert everybody who turned them on.';
const quiet = { BroadcastPosition: false, PositionRequests: false };
const longFast = broadcastChannel('LongFast', 'AQ==', 0, quiet);
const adminIdentity = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: fs.readFileSync(ADMIN_KEYFILE, 'utf8').trim() }));
const stage = (channels, identityJs) => `try { if (localStorage.getItem('staged40') !== '${TAG}') { localStorage.setItem('staged40', '${TAG}'); ${identityJs}
  localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(channels))}); localStorage.setItem('mesh_participating', '1'); localStorage.removeItem('history_sync'); localStorage.removeItem('notify_asked'); localStorage.removeItem('__perm'); localStorage.removeItem('__sub'); } } catch {}`;
const initA = pushInit(AEP, { permission: 'granted' }) + stage([longFast, broadcastChannel(SK, SKKEY, 1, quiet), broadcastChannel(RN, K2.toString('base64'), 2, quiet)], `localStorage.setItem('mesh_identity', ${adminIdentity});`);
const initB = pushInit(BEP, { permission: 'default' }) + stage([longFast], `localStorage.removeItem('mesh_identity');`);

const setText = (p, t) => p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(t)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
async function send(p, t) { await setText(p, t); await p.waitFor(`document.querySelector('.conv-send')?.disabled === false`, 5000); await p.ev(`document.querySelector('.conv-send').click(); true`); }
const q = (p, id, what = 'textContent') => p.ev(`document.querySelector('[data-testid=${id}]')?.${what}?.trim?.() ?? null`);
const row = p => p.ev(`(() => {
  const q = s => document.querySelector('[data-testid=' + s + ']');
  return { state: q('notify-icon')?.getAttribute('data-state') ?? null, status: q('notify-status')?.textContent.trim() ?? null,
    switchOn: q('notify-switch')?.checked ?? null, switchDisabled: q('notify-switch')?.disabled ?? null,
    action: q('notify-action')?.textContent.trim() ?? null, error: q('notify-error')?.textContent.trim() ?? null };
})()`);
const openSettings = async p => { await p.ev(`document.querySelector('[data-testid=channel-settings-button]')?.click()`); await p.waitFor(`!!document.querySelector('[data-testid=notify-section]')`, 15000); await sleep(1000); };
const rowIs = (p, state, ms = 30000) => p.waitFor(`document.querySelector('[data-testid=notify-icon]')?.getAttribute('data-state') === ${JSON.stringify(state)}`, ms);
const shareLink = p => p.ev(`document.querySelector('[data-testid=share-link] .share-link-url')?.textContent.trim() ?? ''`);
const saved = (p, name) => p.ev(`JSON.parse(localStorage.getItem('mesh_channels') || '[]').find(c => c.Name === ${JSON.stringify(name)}) ?? null`);
const asked = p => p.ev(`JSON.parse(localStorage.getItem('notify_asked') || '[]')`);
async function pushes(name, n, ms = 20000) { const end = Date.now() + ms; let c = pushesFor(name); while (c < n && Date.now() < end) { await sleep(500); c = pushesFor(name); } return c; }
const hasText = (p, t) => p.waitFor(`[...document.querySelectorAll('.conv-text')].some(e => e.textContent === ${JSON.stringify(t)})`, 20000);

await closeAll();
let A = await open(A_URL, { seed: false, init: initA });
let B = await open(B_URL, { seed: false, init: initB });
const me = await identity(A), b = await identity(B);
ok('NR.0 setup: A is Admin, B a new anonymous identity (permission not asked yet)', (await access(A)) === 'Admin' && (await access(B)) === 'Anonymous' && await B.ev(`Notification.permission`) === 'default', `${me.node} ${b.node}`);
await waitSynced(A, 60000); await waitSynced(B, 60000);

// ---- A skipped chat is never asked again ----
await openConversation(A, SK);
await A.ev(`document.querySelector('.conv-thread .conv-share').click()`); await sleep(800);
const plain = await shareLink(A);
await A.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(500);
const skLink = plain.replace(new URL(A_URL).origin, new URL(B_URL).origin) + '&notify=1'; // a link that says the sharer has notifications on, though nobody has approved them
await B.close();
B = await open(skLink, { seed: false, init: initB });
const popup = await B.waitFor(`!!document.querySelector('[data-testid=notification-ask]')`, 15000);
const text = await q(B, 'notification-ask', 'innerText');
ok('NR.1 joining a link that says notify=1 for a channel without the approval only asks, once, as "Ask the admin" (B is not an admin); the browser has not been asked',
  popup && /Notify about /.test(text) && /Ask the admin/.test(text) && await B.ev(`window.__push.requests === 0`), text);
await B.ev(`document.querySelector('[data-testid=notification-ask-skip]').click(); true`);
await sleep(1500);
const cid = directConversation(SK, SKKEY);
const cfg = await saved(B, SK);
ok('NR.2 Skip closes it, turns the chat\'s notifications off in the saved channel, remembers the ask per chat, and asks neither the browser nor the admin',
  !(await q(B, 'notification-ask')) && cfg?.Notify === false && (await asked(B)).includes(cid) && await B.ev(`window.__push.requests === 0`) && (await access(B)) === 'Anonymous', JSON.stringify([cfg, await asked(B)]));
await openAdmin(A);
const skAsked = (await pendingRequests(A)).filter(r => r.text.includes(SK));
ok('NR.2b the admin has no request from B for it', skAsked.length === 0, JSON.stringify(skAsked));

// Reload, reopen the thread: no popup. Then the chat is approved: still none, and it stays off.
await B.send('Page.reload');
await B.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(4000);
await openConversation(B, SK);
await sleep(3000);
ok('NR.3 after a reload and reopening the thread there is no popup again', !(await q(B, 'notification-ask')) && (await asked(B)).includes(cid));
await openConversation(A, SK);
await openSettings(A);
await A.ev(`document.querySelector('[data-testid=notify-action]').click()`);
ok('NR.4 the admin approves the chat\'s notifications meanwhile', await rowIs(A, 'on'), JSON.stringify(await row(A)));
await closeHistory(A);
await openSettings(B);
const ready = await rowIs(B, 'muted');
let r = await row(B);
ok('NR.5 on B the chat is now approved but stays off for B, as skipped: "Off for me" with its own switch off, still no popup', ready && r.status === 'Off for me' && r.switchOn === false && r.switchDisabled === false && !(await q(B, 'notification-ask')), JSON.stringify(r));
await B.ev(`document.querySelector('[data-testid=notify-switch]').click()`);
const unasked = await rowIs(B, 'allow');
r = await row(B);
ok('NR.6 B turns it on in the chat\'s settings: the switch is on and saved on, the row says that this browser was never asked and offers it, and still no popup',
  unasked && r.status === 'Not allowed in this browser yet' && r.switchOn === true && !!(await q(B, 'notify-allow')) && (await saved(B, SK))?.Notify === true && !(await q(B, 'notification-ask')),
  JSON.stringify([r, await q(B, 'notify-allow'), (await saved(B, SK))?.Notify]));
await closeHistory(B);

// ---- History refuses a second key on one name; notifications are asked for on their own ----
const keptByOther = askApproval('history', channelSpec(RN, K1.toString('base64')));
ok('NR.7 setup: another key has history approved for a channel of the same name and 1-byte hash (the admin, through Services)', keptByOther.code === 0 && keptByOther.out === 'approved', keptByOther.out);
await openConversation(A, RN);
await openHistory(A);
await A.waitFor(`document.querySelector('[data-testid=history-ask]')?.disabled === false`, 10000);
await A.ev(`document.querySelector('[data-testid=history-ask]').click(); true`);
await A.waitFor(`!!document.querySelector('[data-testid=history-ask-yes]')`, 5000);
await A.ev(`document.querySelector('[data-testid=history-ask-yes]').click(); true`);
await A.waitFor(`!!document.querySelector('[data-testid=history-error]')`, 15000);
const hist = await historyState(A);
ok('NR.8 approving its history is refused and the page says to make a new channel with another name; it stays not stored', hist.error === TAKEN && hist.status === 'Not stored on the server.', JSON.stringify(hist));
await A.ev(`document.querySelector('[data-testid=notify-action]')?.click(); true`);
ok('NR.9 notifications for the same channel are approved all the same: each service has an approval of its own', await rowIs(A, 'on') && (await row(A)).error === null, JSON.stringify(await row(A)));
await closeHistory(A);

// ---- The public-key channel: no trusted sender ----
// Approved and taken back, whatever an earlier script left: a no that is saved, which may be asked for again.
askApproval('notifications', channelSpec('LongFast', 'AQ=='));
answerAsAdmin('notifications', channelSpec('LongFast', 'AQ=='), 'withdraw');
await openConversation(B, 'LongFast');
await openSettings(B);
r = await row(B);
ok('NR.10 B on the public-key channel, where the approval was taken back: "Not approved by the admin." and "Ask again"', r.state === 'denied' && r.action === 'Ask again', JSON.stringify(r));
await B.ev(`document.querySelector('[data-testid=notify-action]').click()`);
ok('NR.11 asking requests the browser permission now, so approval needs no further tap', await B.waitFor(`window.__push.requests >= 1`, 10000) && await B.ev(`Notification.permission`) === 'granted', await B.ev(`JSON.stringify(window.__push)`));
ok('NR.11b the row then shows "Waiting for approval." (pending) instead of offering the ask again', await rowIs(B, 'pending', 20000) && (await row(B)).action === null, JSON.stringify(await row(B)));
await closeHistory(B);
await openAdmin(A);
await A.waitFor(`[...document.querySelectorAll('[data-testid=approval-request]')].some(r => r.dataset.what === 'notifications' && r.innerText.includes(${JSON.stringify(b.node)}))`, 20000);
const request = (await pendingRequests(A)).find(x => x.what === 'notifications' && x.text.includes(b.node));
const warning = await A.ev(`[...document.querySelectorAll('[data-testid=approval-request]')].find(r => r.innerText.includes(${JSON.stringify(b.node)}))?.querySelector('[data-testid=request-public-key]')?.textContent.trim() ?? null`);
ok('NR.12 the admin\'s request names the service and the channel, "Notifications for LongFast", with B\'s node, and warns that the key is the default one', request?.text.includes('Notifications for LongFast') === true && warning === PUBLIC, JSON.stringify([request, warning]));
const bBefore = pushesFor(BEP);
const approved = await answerRequest(A, 'notifications', b.node);
await openConversation(B, 'LongFast');
await openSettings(B);
ok('NR.13 approval turns it on for B with no further tap, and B is still Anonymous', approved && await rowIs(B, 'on', 40000) && (await access(B)) === 'Anonymous', JSON.stringify(await row(B)));
await closeHistory(B);
// A turns it on for itself, so that B's text has somebody to alert.
await openConversation(A, 'LongFast');
await openSettings(A);
await rowIs(A, 'muted');
await A.ev(`document.querySelector('[data-testid=notify-switch]')?.click(); true`);
const both = await rowIs(A, 'on');
await sleep(2500);
await closeHistory(A);
const aBefore = pushesFor(AEP);
radio('text', 'canon', 'NR40', `public hello ${TAG}`);
await sleep(5000);
const bRadio = pushesFor(BEP), aRadio = pushesFor(AEP);
await openConversation(A, 'LongFast');
await send(A, `public from A ${TAG}`);
const bAfter = await pushes(BEP, bBefore + 1);
ok('NR.14 on the public-key channel a radio\'s text alerts nobody, and the admin\'s web text reaches B\'s device once', bRadio === bBefore && aRadio === aBefore && bAfter === bBefore + 1, `B ${bBefore}→${bRadio}→${bAfter}, A ${aBefore}→${aRadio}`);
await openConversation(B, 'LongFast');
await hasText(B, `public from A ${TAG}`);
const aBase = pushesFor(AEP);
await send(B, `public from B ${TAG}`);
const aAfter = await pushes(AEP, aBase + 1);
await sleep(4000);
ok('NR.14b B, whom nobody trusted or approved as a sender, alerts A with a text, once', both && aAfter === aBase + 1 && pushesFor(AEP) === aBase + 1, `A ${aBase}→${pushesFor(AEP)}`);

// ---- The admin approves a channel unasked only with its member certificate ----
const NQ = `Nq${TAG.slice(0, 5)}`;
const noCert = askApproval('notifications', directConversation(`Nc${TAG.slice(0, 5)}`, crypto.randomBytes(32).toString('base64')));
const keyless = askApproval('notifications', channelSpec(NQ, ''));
ok('NR.15 the server refuses an admin\'s approval of a channel that no member certificate proves, and takes the one for a channel with no key, which has its name alone',
  noCert.code === 3 && noCert.out.startsWith('refused:') && keyless.code === 0 && keyless.out === 'approved', JSON.stringify([noCert.out, keyless.out]));
await resetOrigin(A); await resetOrigin(B, { all: true });
await A.close(); await B.close();
done();
