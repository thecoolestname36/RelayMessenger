// NR: who may turn notifications on, and what the app says when it may not (docs/relay-services-plan.md section 3). Same stubbed Web Push as
// 38 (lib.mjs pushInit; the tool's pushlog shows what reached the fake push service). A is the admin, B a new anonymous identity.
//   - A skipped chat is never asked again: B joins a channel from an invite that says notify=1 while the channel is not enabled; the popup says
//     "Ask the admin"; Skip turns that chat's notifications off and is remembered, so a reload, reopening the thread and the chat becoming
//     enabled later show no popup, and the chat stays off until B turns it on in its settings.
//   - The rename message: a channel whose name and 1-byte hash another key already keeps cannot be kept or enabled; the page says to rename it.
//   - A joiner of a public-key channel gets "Ask the admin" and the reason (only approved users can get its notifications); approval turns
//     it on without another tap, and a web app's text then reaches B's device (a radio's never does). (Last: the approval makes B a trusted user.)
//   - The admin keeps a channel only from a member's certificate: with one (its own, as a member) it is kept; for a channel nobody asked
//     about, or without a certificate, the server refuses.
// The old relay had no Services, no notification rows, popup or push: none of this exists there.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { open, sleep, ok, done, closeAll, identity, access, radio, radioTry, openConversation, openHistory, closeHistory, historyState, openAdmin, pushInit, pushesFor, resetOrigin, channelConversation, channelSpec, waitSynced, A_URL, B_URL, RUN } from './lib.mjs';

const TAG = crypto.randomBytes(4).toString('hex');
const SK = `Sk${TAG.slice(0, 5)}`, SKKEY = crypto.randomBytes(32).toString('base64');
const RN = `Rn${TAG.slice(0, 5)}`, K1 = crypto.randomBytes(32), K2 = Buffer.from(K1); K2[0] ^= 0x55; K2[1] ^= 0x55; // same name and xor-hash, another key
const AEP = `a${TAG}`, BEP = `b${TAG}`;
const TRUSTED_ONLY = 'This channel uses a public key that anyone knows, so only approved users can get its notifications.';
const quiet = { PositionPrecision: 13, BroadcastPosition: false, PositionRequests: false };
const KEYFILE = path.join(RUN, 'admin.key');
const adminIdentity = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: fs.readFileSync(KEYFILE, 'utf8').trim() }));
const stage = (channels, identityJs) => `try { if (localStorage.getItem('staged40') !== '${TAG}') { localStorage.setItem('staged40', '${TAG}'); ${identityJs}
  localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(channels))}); localStorage.setItem('mesh_participating', '1'); localStorage.removeItem('history_sync'); localStorage.removeItem('notify_asked'); localStorage.removeItem('__perm'); localStorage.removeItem('__sub'); } } catch {}`;
const initA = pushInit(AEP, { permission: 'granted' }) + stage([{ Name: 'LongFast', Psk: 'AQ==', ...quiet }, { Name: SK, Psk: SKKEY, ...quiet }, { Name: RN, Psk: K2.toString('base64'), ...quiet }], `localStorage.setItem('mesh_identity', ${adminIdentity});`);
const initB = pushInit(BEP, { permission: 'default' }) + stage([{ Name: 'LongFast', Psk: 'AQ==', ...quiet }], `localStorage.removeItem('mesh_identity');`);

const setText = (p, t) => p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(t)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
async function send(p, t) { await setText(p, t); await p.waitFor(`document.querySelector('.conv-send')?.disabled === false`, 5000); await p.ev(`document.querySelector('.conv-send').click(); true`); }
const q = (p, id, what = 'textContent') => p.ev(`document.querySelector('[data-testid=${id}]')?.${what}?.trim?.() ?? null`);
const row = p => p.ev(`(() => {
  const q = s => document.querySelector('[data-testid=' + s + ']');
  return { state: q('notify-icon')?.getAttribute('data-state') ?? null, status: q('notify-status')?.textContent.trim() ?? null,
    switchOn: q('notify-switch')?.checked ?? null, switchDisabled: q('notify-switch')?.disabled ?? null,
    action: q('notify-action')?.textContent.trim() ?? null,
    reason: q('notify-reason')?.textContent.trim() ?? null, error: q('notify-error')?.textContent.trim() ?? null };
})()`);
const openSettings = async p => { await p.ev(`document.querySelector('[data-testid=channel-settings-button], [data-testid=direct-settings-button]')?.click()`); await p.waitFor(`!!document.querySelector('[data-testid=notify-section], [data-testid=notify-disabled]')`, 15000); await sleep(1000); };
const rowIs = (p, state, ms = 30000) => p.waitFor(`document.querySelector('[data-testid=notify-icon]')?.getAttribute('data-state') === ${JSON.stringify(state)}`, ms);
const shareLink = p => p.ev(`document.querySelector('[data-testid=share-link] .share-link-url')?.textContent.trim() ?? ''`);
const saved = (p, name) => p.ev(`JSON.parse(localStorage.getItem('mesh_channels') || '[]').find(c => c.Name === ${JSON.stringify(name)}) ?? null`);
const asked = p => p.ev(`JSON.parse(localStorage.getItem('notify_asked') || '[]')`);
async function pushes(name, n, ms = 20000) { const end = Date.now() + ms; let c = pushesFor(name); while (c < n && Date.now() < end) { await sleep(500); c = pushesFor(name); } return c; }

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
const skLink = plain.replace(new URL(A_URL).origin, new URL(B_URL).origin) + '&notify=1'; // an invite that says the sharer has notifications on, though nobody has enabled the chat
await B.close();
B = await open(skLink, { seed: false, init: initB });
await B.waitFor(`!!document.querySelector('[data-testid=invite-join]')`, 15000);
await B.ev(`document.querySelector('[data-testid=invite-join]').click(); true`);
const popup = await B.waitFor(`!!document.querySelector('[data-testid=notification-ask]')`, 15000);
const text = await q(B, 'notification-ask', 'innerText');
ok('NR.1 joining an invite that says notify=1 for a chat that is not enabled shows the ask once, as "Ask the admin" (B is not trusted); the browser has not been asked',
  popup && /Notify about /.test(text) && /Ask the admin/.test(text) && await B.ev(`window.__push.requests === 0`), text);
await B.ev(`document.querySelector('[data-testid=notification-ask-skip]').click(); true`);
await sleep(1500);
const cid = channelConversation(SK, SKKEY);
const cfg = await saved(B, SK);
ok('NR.2 Skip closes it, turns the chat\'s notifications off in the saved channel, remembers the ask per chat, and asks neither the browser nor the admin',
  !(await q(B, 'notification-ask')) && cfg?.Notify === false && (await asked(B)).includes(cid) && await B.ev(`window.__push.requests === 0`) && (await access(B)) === 'Anonymous', JSON.stringify([cfg, await asked(B)]));
await openAdmin(A);
ok('NR.2b the admin has no request from B for it', !(await A.text()).includes(`wants notifications for ${SK}`));

// Reload, reopen the thread and its settings: no popup. Then the chat becomes enabled: still none, and it stays off.
await B.send('Page.reload');
await B.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(4000);
await openConversation(B, SK);
await sleep(3000);
ok('NR.3 after a reload and reopening the thread there is no popup again', !(await q(B, 'notification-ask')) && (await asked(B)).includes(cid));
await openConversation(A, SK);
await openSettings(A);
await A.ev(`document.querySelector('[data-testid=notify-action]').click()`);
ok('NR.4 the trusted user enables the chat meanwhile', await rowIs(A, 'on'), JSON.stringify(await row(A)));
await closeHistory(A);
await openSettings(B);
const ready = await rowIs(B, 'muted');
let r = await row(B);
ok('NR.5 on B the chat is now enabled but stays off for B, as skipped: "Off for me" with its own switch off, still no popup', ready && r.status === 'Off for me' && r.switchOn === false && r.switchDisabled === false && !(await q(B, 'notification-ask')), JSON.stringify(r));
await B.ev(`document.querySelector('[data-testid=notify-switch]').click()`);
ok('NR.6 B turns it on in the chat\'s settings: on, saved on, registered with the browser, and still no popup',
  await rowIs(B, 'on') && (await saved(B, SK))?.Notify === true && !(await q(B, 'notification-ask')), JSON.stringify([await row(B), (await saved(B, SK))?.Notify]));
await closeHistory(B);

// ---- The rename message ----
const keptByOther = radioTry('weblease', '--keyfile', KEYFILE, channelSpec(RN, K1.toString('base64')));
ok('NR.7 setup: another key keeps a channel of the same name and 1-byte hash (the admin\'s lease through Services)', keptByOther.code === 0, keptByOther.out);
await openConversation(A, RN);
await openHistory(A);
await A.waitFor(`document.querySelector('[data-testid=history-keeper]')?.disabled === false`, 10000);
await A.ev(`document.querySelector('[data-testid=history-keeper]').click()`);
await A.waitFor(`!!document.querySelector('[data-testid=history-keeper-confirm]')`, 5000);
await A.clickText('[data-testid=history-keeper-confirm] button', 'Keep history');
await A.waitFor(`!!document.querySelector('[data-testid=history-error]')`, 15000);
const RENAME = new RegExp(`A channel named ${RN} is already keeping history on this server\\. Rename your channel`);
const hErr = (await historyState(A)).error ?? '';
ok('NR.8 keeping it is refused and the page says to rename the channel (everyone in it, radios included)', RENAME.test(hErr) && /needs the new name/.test(hErr), hErr);
await A.ev(`document.querySelector('[data-testid=notify-action]')?.click()`);
await A.waitFor(`!!document.querySelector('[data-testid=notify-error]')`, 15000);
const nErr = (await row(A)).error ?? '';
ok('NR.9 turning notifications on for it is refused with the same message', RENAME.test(nErr), nErr);
await closeHistory(A);

// ---- A joiner of a public-key channel ----
// LongFast uses the public default key, so only approved users can get its notifications. The admin keeps it (a lease through Services).
const keep = radioTry('weblease', '--keyfile', KEYFILE, channelSpec('LongFast', 'AQ=='));
await openConversation(B, 'LongFast');
await openSettings(B);
r = await row(B);
ok('NR.10 B (not trusted) on the public-key channel: "Ask the admin" and the reason that only approved users can get its notifications',
  keep.code === 0 && r.state === 'ask' && r.action === 'Ask the admin' && r.reason === TRUSTED_ONLY, JSON.stringify([r, keep.out]));
await B.ev(`document.querySelector('[data-testid=notify-action]').click()`);
ok('NR.11 asking requests the browser permission now, so approval needs no further tap', await B.waitFor(`window.__push.requests >= 1`, 10000) && await B.ev(`Notification.permission`) === 'granted', await B.ev(`JSON.stringify(window.__push)`));
ok('NR.11b the row then shows "Waiting for approval." (pending) instead of offering the ask again', await rowIs(B, 'pending', 20000), JSON.stringify(await row(B)));
await closeHistory(B);
await openAdmin(A);
const mine = `[...document.querySelectorAll('.conn-request')].find(r => r.innerText.includes('notifications') && r.innerText.includes(${JSON.stringify(b.node)}))`;
await A.waitFor(`!!(${mine})`, 20000);
const req = await A.ev(`${mine}?.innerText ?? ''`);
const offersKeep = await A.ev(`!!${mine}?.querySelector('[data-testid=request-keep]')`);
ok('NR.12 the admin\'s request names the module and the chat: "wants notifications for LongFast", with B\'s node and key, and offers to keep the channel (B\'s request carries B\'s member certificate)', /wants notifications for LongFast/.test(req) && req.includes(b.node) && offersKeep, JSON.stringify({ req, offersKeep }));
const bBefore = pushesFor(BEP);
await A.ev(`${mine}?.querySelector('.btn-primary')?.click()`);
await openConversation(B, 'LongFast');
await openSettings(B);
ok('NR.13 approval turns it on for B with no further tap (B is Approved, the row is on)', await rowIs(B, 'on', 40000) && (await access(B)) === 'Approved', JSON.stringify(await row(B)));
// A radio's text alerts nobody; the approved admin's own text, signed with the public channel key, reaches the approved B.
radio('text', 'canon', 'NR40', `public hello ${TAG}`);
await sleep(5000);
const bRadio = pushesFor(BEP);
await openConversation(A, 'LongFast');
await send(A, `public from A ${TAG}`);
const bAfter = await pushes(BEP, bBefore + 1);
ok('NR.14 on the public-key channel a radio\'s text alerts nobody, and the admin\'s web text reaches B\'s device (B is approved) through the fake push service', bRadio === bBefore && bAfter === bBefore + 1, `B ${bBefore}→${bRadio}→${bAfter}`);

// ---- The admin keeps only with a member's certificate ----
// Whoever holds a channel's key is a member and can make one, so "no keep without a request" is the admin's page (Keep only on a
// request that carries a certificate, or on the admin's own channels); what the server refuses is a keep that proves nobody.
const NQ = `Nq${TAG.slice(0, 5)}`;
const keyless = radioTry('webkeep', '--keyfile', KEYFILE, '--member', me.pub, channelSpec(NQ, ''));
const noCert = radioTry('webkeep', '--keyfile', KEYFILE, '--member', me.pub, '--noproof', channelSpec(RN, K2.toString('base64')));
ok('NR.15 the server refuses an admin\'s keep that no member certificate proves: a keyless channel (it has no members) and a channel without the certificate', keyless.code === 3 && noCert.code === 3, JSON.stringify([keyless.out, noCert.out]));
await resetOrigin(A); await resetOrigin(B, { all: true });
await A.close(); await B.close();
done();
