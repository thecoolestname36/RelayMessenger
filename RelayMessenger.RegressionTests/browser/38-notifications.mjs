// NT: notifications through Relay Services (docs/relay-services-plan.md section 3 and "Use cases this must satisfy"), driven in the app
// with a stubbed Web Push (lib.mjs pushInit: headless Chromium cannot hold a real subscription; the subscription's endpoint is the fake push
// service, and the tool's pushlog shows which endpoint Services pushed to).
//   Use case 2, a pre-approved group: a trusted user (A, the admin) enables notifications on a private channel (that keeps its history), shares
//     the invite; B joins with one Allow tap, no admin involved, and each is alerted by the other's web text (a signed one), never for their own.
//     A radio's text on the channel alerts nobody (the server cannot tell who wrote it, and keeps no key to read it), and neither does a radio's DM
//     in a kept conversation, a reaction, or a delivery acknowledgment between two web apps.
//   Use case 1, a trusted user DMs someone: A turns history on for the DM, which turns notifications on for both by default; B has nothing to
//     enable, and B (not A) is alerted by A's message.
// The old relay had no Services, no bell, no popup and no push: nothing here can pass on it.
// A is localhost (admin, permission already granted once, as the use case says), B is 127.0.0.1 (a new anonymous identity, permission still to ask).
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { approveRequest, open, openGroup, sleep, ok, done, closeAll, identity, access, radio, radioKey, messageNode, nodeCards, openConversation, openHistory, closeHistory, historyState, pushInit, pushesFor, resetOrigin, waitSynced, openAdmin, A_URL, B_URL, RUN } from './lib.mjs';

const TAG = crypto.randomBytes(4).toString('hex');
const PRIV = `Nt${TAG.slice(0, 5)}`, KEY = crypto.randomBytes(32).toString('base64');
const AEP = `a${TAG}`, BEP = `b${TAG}`;
const quiet = { PositionPrecision: 13, BroadcastPosition: false, PositionRequests: false };
const ADMIN_KEY = fs.readFileSync(path.join(RUN, 'admin.key'), 'utf8').trim();
const adminIdentity = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: ADMIN_KEY }));
const stage = (channels, identityJs) => `try { if (localStorage.getItem('staged38') !== '${TAG}') { localStorage.setItem('staged38', '${TAG}'); ${identityJs}
  localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(channels))}); localStorage.setItem('mesh_participating', '1'); localStorage.removeItem('history_sync'); localStorage.removeItem('notify_asked'); localStorage.removeItem('__perm'); localStorage.removeItem('__sub'); } } catch {}`;
const initA = pushInit(AEP, { permission: 'granted' }) + stage([{ Name: 'LongFast', Psk: 'AQ==', ...quiet }, { Name: PRIV, Psk: KEY, ...quiet }], `localStorage.setItem('mesh_identity', ${adminIdentity});`);
const initB = pushInit(BEP, { permission: 'default' }) + stage([{ Name: 'LongFast', Psk: 'AQ==', ...quiet }], `localStorage.removeItem('mesh_identity');`);
const on = ['--channel', `${PRIV}:${KEY}`];

const q = (p, id, what = 'textContent') => p.ev(`document.querySelector('[data-testid=${id}]')?.${what}?.trim?.() ?? null`);
const shareLink = p => p.ev(`document.querySelector('[data-testid=share-link] .share-link-url')?.textContent.trim() ?? ''`);
const setText = (p, t) => p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(t)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
async function send(p, t) { await setText(p, t); await p.waitFor(`document.querySelector('.conv-send')?.disabled === false`, 5000); await p.ev(`document.querySelector('.conv-send').click(); true`); }
/** Waits until the fake push service has recorded at least `n` pushes for the endpoint (they leave Services a moment after the packet). */
async function pushes(name, n, ms = 20000) { const end = Date.now() + ms; let c = pushesFor(name); while (c < n && Date.now() < end) { await sleep(500); c = pushesFor(name); } return c; }
/** The notification row of the open settings page: its state, status line, switch, action button, reason. */
const row = p => p.ev(`(() => {
  const q = s => document.querySelector('[data-testid=' + s + ']');
  return { state: q('notify-icon')?.getAttribute('data-state') ?? null, status: q('notify-status')?.textContent.trim() ?? null,
    switchOn: q('notify-switch')?.checked ?? null, switchDisabled: q('notify-switch')?.disabled ?? null,
    action: q('notify-action')?.textContent.trim() ?? null,
    reason: q('notify-reason')?.textContent.trim() ?? null, error: q('notify-error')?.textContent.trim() ?? null, allow: !!q('notify-allow') };
})()`);
const bell = p => p.ev(`(document.querySelector('.conv-thread [data-testid=conv-bell]')?.className.match(/conv-bell bell-(\\w+)/) ?? [])[1] ?? null`);
const openSettings = async p => { await p.ev(`document.querySelector('[data-testid=channel-settings-button], [data-testid=direct-settings-button]')?.click()`); await p.waitFor(`!!document.querySelector('[data-testid=notify-section], [data-testid=notify-disabled]')`, 15000); await sleep(800); };
const bubble = t => `[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(t)})`;
/** Reacts 👍 to the bubble with text t, as 47-reactions does: a right-click selects it, then the quick reaction. */
async function react(p, t) {
  await p.ev(`(() => { const b = ${bubble(t)}; b.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2 })); return true; })()`);
  await sleep(600);
  await p.ev(`document.querySelector('[data-testid=conv-quick] [aria-label="React 👍"]').click(); true`);
  await sleep(800);
}

await closeAll();
const baseline = { a: pushesFor(AEP), b: pushesFor(BEP) };
let A = await open(A_URL, { seed: false, init: initA });
let B = await open(B_URL, { seed: false, init: initB });
const me = await identity(A), b = await identity(B);
ok('NT.0 setup: A is Admin and holds the private channel; B is a new anonymous identity; both stubbed push services start with no pushes',
  (await access(A)) === 'Admin' && (await access(B)) === 'Anonymous' && baseline.a === 0 && baseline.b === 0 && await A.ev(`Notification.permission`) === 'granted' && await B.ev(`Notification.permission`) === 'default', `${me.node} ${b.node}`);
await waitSynced(A, 60000); await waitSynced(B, 60000);

// ---- Use case 2: a trusted user enables a private channel, shares the invite ----
await openConversation(A, PRIV);
ok('NT.1 before notifications are on the thread header\'s bell is the crossed-out "off" one', (await bell(A)) === 'off', await bell(A));
await openSettings(A);
let r = await row(A);
ok('NT.2 on the private channel\'s page the trusted user is offered "Keep history and notify", with no trusted-only reason and no encryption notice (no key is uploaded: nothing is decrypted)',
  r.state === 'off' && r.action === 'Keep history and notify' && r.reason === null && !(await q(A, 'notify-key-notice')) && !(await q(A, 'notify-stop')), JSON.stringify(r));
await A.ev(`document.querySelector('[data-testid=notify-action]').click()`);
ok('NT.3 enabling turns the row on (switch on: mine) and keeps the channel\'s history on the relay',
  await A.waitFor(`document.querySelector('[data-testid=notify-icon]')?.getAttribute('data-state') === 'on'`, 20000)
  && /Stored/.test((await historyState(A)).status ?? ''), JSON.stringify([await row(A), (await historyState(A)).status]));
r = await row(A);
ok('NT.4 enabled, the row has its switch on and still no notice, and no "stop for everyone" (there is no stored key to stop)', r.switchOn === true && !(await q(A, 'notify-key-notice')) && !(await q(A, 'notify-stop')), JSON.stringify(r));
await A.tab('Connection'); await openGroup(A, 'Notifications'); await sleep(1500);
const note = await q(A, 'radio-notify-note', 'innerText');
ok('NT.4b Connection, Relay Services, Notifications has the row "Messages from radios": a radio\'s message does not notify, you see it when you open the app; and no list of notification leases',
  /Messages from radios/.test(note ?? '') && /does not notify/.test(note ?? '') && !(await q(A, 'notify-lease')), String(note));
await openConversation(A, PRIV);
await openSettings(A);
await closeHistory(A);
ok('NT.5 the header bell is filled (on)', await A.waitFor(`/bell-on/.test(document.querySelector('.conv-thread [data-testid=conv-bell]')?.className ?? '')`, 10000), await bell(A));
await sleep(2000);
ok('NT.6 A\'s device registered with the fake push service by itself (permission was granted already)', await A.ev(`window.__push.subscribes >= 1`) && await A.ev(`window.__push.requests === 0`), await A.ev(`JSON.stringify(window.__push)`));

await A.ev(`document.querySelector('.conv-thread .conv-share').click()`); await sleep(800);
const link = await shareLink(A);
ok('NT.7 the invite link says the sharer has notifications on (notify=1)', /#channel=.*&notify=1/.test(link ?? ''), link);
await A.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(500);

// B opens the link: the switch is preset, nothing is granted until Join; Join asks once.
await B.close();
const bLink = link.replace(new URL(A_URL).origin, new URL(B_URL).origin);
B = await open(bLink, { seed: false, init: initB });
await B.waitFor(`!!document.querySelector('[data-testid=invite-join]')`, 15000);
r = await row(B);
ok('NT.8 B\'s invite page shows the notification switch preset on, grants nothing: no popup, no browser permission asked, B still Anonymous',
  r.switchOn === true && !(await q(B, 'notification-ask')) && await B.ev(`window.__push.requests === 0`) && await B.ev(`Notification.permission`) === 'default', JSON.stringify(r));
await B.ev(`document.querySelector('[data-testid=invite-join]').click(); true`);
const asked = await B.waitFor(`!!document.querySelector('[data-testid=notification-ask]')`, 15000);
const popup = await q(B, 'notification-ask', 'innerText');
ok('NT.9 joining shows the ask once: "Allow" (not Ask the admin), the browser has not been asked yet, no key notice',
  asked && /Notify about /.test(popup) && /Allow/.test(popup) && !/Ask the admin/.test(popup) && !(await q(B, 'notification-ask-key-notice')) && await B.ev(`window.__push.requests === 0`), popup);
await B.ev(`document.querySelector('[data-testid=notification-ask-allow]').click(); true`);
ok('NT.10 one Allow tap: the browser permission was requested and the device registered', await B.waitFor(`window.__push.requests >= 1 && window.__push.subscribes >= 1`, 20000) && await B.ev(`Notification.permission`) === 'granted', await B.ev(`JSON.stringify(window.__push)`));
await sleep(1500);
await openAdmin(A);
const requests = await A.ev(`document.querySelectorAll('.conn-request').length`);
ok('NT.11 no admin was involved: B is still Anonymous and the admin has no request from B', (await access(B)) === 'Anonymous' && requests === 0, `requests ${requests}`);
await openConversation(B, PRIV);
await openSettings(B);
r = await row(B);
ok('NT.12 B\'s channel page shows its notifications on (own switch on), with no key notice', r.state === 'on' && r.switchOn === true && !(await q(B, 'notify-key-notice')), JSON.stringify(r));
await closeHistory(B);

// A radio talks on the channel: nobody is alerted (a radio's text carries no signature, so the server cannot know who wrote it).
// Then A writes: B is alerted, A (the sender) is not; then B writes: A is alerted, B is not.
const a0 = pushesFor(AEP), b0 = pushesFor(BEP);
radio('text', 'canon', 'NT38', `radio hello ${TAG}`, ...on);
await openConversation(A, PRIV);
const radioSeen = await A.waitFor(`document.body.innerText.includes('radio hello ${TAG}')`, 20000);
await sleep(6000);
ok('NT.13 a radio\'s text on the channel reached A\'s thread live but alerted nobody: no push for either member\'s device', radioSeen && pushesFor(AEP) === a0 && pushesFor(BEP) === b0, `A ${a0}→${pushesFor(AEP)}, B ${b0}→${pushesFor(BEP)}`);
const a1 = pushesFor(AEP), b1 = pushesFor(BEP);
await send(A, `from A ${TAG}`);
const bSent = await pushes(BEP, b1 + 1); await sleep(4000);
ok('NT.14 A\'s own message alerts B and not A (the sender)', bSent === b1 + 1 && pushesFor(AEP) === a1, `A ${a1}→${pushesFor(AEP)}, B ${b1}→${bSent}`);
await openConversation(B, PRIV);
const a1b = pushesFor(AEP), b1b = pushesFor(BEP);
await send(B, `from B ${TAG}`); // B's first message announces its NodeInfo
const aSent = await pushes(AEP, a1b + 1); await sleep(4000);
ok('NT.14b B\'s message alerts A and not B', aSent === a1b + 1 && pushesFor(BEP) === b1b, `A ${a1b}→${aSent}, B ${b1b}→${pushesFor(BEP)}`);
await B.waitFor(`!!(${bubble(`from A ${TAG}`)})`, 15000);
const a1c = pushesFor(AEP), b1c = pushesFor(BEP);
await react(B, `from A ${TAG}`);
await A.waitFor(`!!document.querySelector('[data-testid=conv-chip]')`, 15000);
await sleep(5000);
ok('NT.14c a reaction between the two web apps alerts nobody', pushesFor(AEP) === a1c && pushesFor(BEP) === b1c, `A ${a1c}→${pushesFor(AEP)}, B ${b1c}→${pushesFor(BEP)}`);

// ---- Use case 1: a trusted user DMs someone ----
await A.waitFor(`document.body.innerText.includes('from B ${TAG}')`, 20000);
await nodeCards(A);
await A.ev(`[...document.querySelectorAll('.node-card')].find(c => c.innerText.includes(${JSON.stringify(b.node)}))?.click()`); await sleep(1000);
const dmOpened = await A.clickText('button', 'Message'); await sleep(2500);
await openSettings(A);
r = await row(A);
ok('NT.15 on the new DM\'s page History is off and the notification row is the one-step "Keep history and notify" (B has no say yet)', dmOpened && r.state === 'off' && /Keep history and notify/.test(r.action ?? '') && !(await q(A, 'notify-key-notice')), JSON.stringify(r));
await A.ev(`document.querySelector('[data-testid=notify-action]').click()`);
ok('NT.16 turning history on for the DM turns notifications on (A\'s own switch on)', await A.waitFor(`document.querySelector('[data-testid=notify-icon]')?.getAttribute('data-state') === 'on'`, 20000) && /Held until delivered/.test((await historyState(A)).status ?? ''), JSON.stringify(await row(A)));
await closeHistory(A);
const b2 = pushesFor(BEP), a2 = pushesFor(AEP);
await send(A, `dm to B ${TAG}`);
const bDm = await pushes(BEP, b2 + 1); await sleep(4000);
ok('NT.17 A\'s DM alerts B (the recipient), not A; B\'s delivery acknowledgment back to A alerts nobody', bDm === b2 + 1 && pushesFor(AEP) === a2, `A ${a2}→${pushesFor(AEP)}, B ${b2}→${bDm}`);
await B.tab('Conversations');
const seen = await B.waitFor(`document.body.innerText.includes('dm to B ${TAG}')`, 20000);
await openConversation(B, 'Admin');
await approveRequest(B); // A's DM is a first message to B: a request until B approves it
const bellB = await bell(B);
await openSettings(B);
r = await row(B);
const hB = await historyState(B);
ok('NT.18 the recipient had nothing to enable: B\'s DM page shows the history stored and notifications on, switch on, and the header bell is on',
  seen && r.state === 'on' && r.switchOn === true && /Held until delivered/.test(hB.status ?? '') && bellB === 'on', JSON.stringify([r, hB.status, bellB]));
await closeHistory(B);


// ---- A read thread takes its notifications off the phone ----
// The worker files a DM's notification under the sender's thread (data.conversation `d:<node>`). A shows one for its DM with B and
// one for another chat, is on another tab, then comes back to the DM: only that one goes. Real notifications (headless Chromium shows
// them to the page's own registration once the permission is granted for real: the stub only answers Notification.permission).
const bThread = `d:${parseInt(b.node.slice(1), 16)}`;
await A.send('Browser.grantPermissions', { origin: new URL(A_URL).origin, permissions: ['notifications'] });
await A.send('Page.bringToFront');
await A.tab('Map');
const shown = () => A.ev(`(async () => (await (await navigator.serviceWorker.ready).getNotifications()).map(n => n.data?.conversation).sort().join(','))()`);
await A.ev(`(async () => { const r = await navigator.serviceWorker.ready;
  for (const c of [${JSON.stringify(bThread)}, 'c:Elsewhere']) await r.showNotification('t', { tag: c, data: { conversation: c } }); return true; })()`);
const before = await shown();
await A.tab('Conversations');
const closedOne = await A.waitFor(`(async () => (await (await navigator.serviceWorker.ready).getNotifications()).length === 1)()`, 10000);
const after = await shown();
ok('NT.19 back on the DM with B, its notification is closed and another chat\'s stays', before === [bThread, 'c:Elsewhere'].sort().join(',') && closedOne && after === 'c:Elsewhere', `before ${before}; after ${after}`);
await A.ev(`(async () => { for (const n of await (await navigator.serviceWorker.ready).getNotifications()) n.close(); return true; })()`);
// ---- A radio's DM never notifies ----
// A radio of its own (seen on the mesh only, so A's DM with it is Broadcast and shows what the radio sends): A keeps the DM with
// it, notifications on; the radio's DM is shown and stored, and alerts nobody (a radio's packet carries no app header).
radio('nodeinfo', 'canon', 'NT38R', `Nt radio ${TAG}`, '--short', 'NT8R'); await sleep(1500);
const nr = radioKey('NT38R');
await A.tab('Conversations');
await messageNode(A, nr.node);
await openSettings(A);
await A.ev(`document.querySelector('[data-testid=notify-action]')?.click(); true`);
const keptRadioDm = await A.waitFor(`document.querySelector('[data-testid=notify-icon]')?.getAttribute('data-state') === 'on'`, 20000);
await closeHistory(A);
const a3 = pushesFor(AEP);
radio('dm', 'canon', 'NT38R', me.node.slice(1), me.pub, `radio dm ${TAG}`);
const radioDmSeen = await A.waitFor(`document.body.innerText.includes('radio dm ${TAG}')`, 20000);
await sleep(6000);
ok('NT.17b a radio\'s DM in a kept conversation is stored and shown but alerts nobody', keptRadioDm && radioDmSeen && pushesFor(AEP) === a3, JSON.stringify({ keptRadioDm, radioDmSeen, a3, after: pushesFor(AEP) }));
await resetOrigin(A); await resetOrigin(B, { all: true });
await A.close(); await B.close();
done();
