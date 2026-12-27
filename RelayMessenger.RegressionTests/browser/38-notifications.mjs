// NT: notifications through Relay Services (docs/conversation-modes-plan.md §6 and §8), driven in the app with a stubbed Web Push (lib.mjs
// pushInit: headless Chromium cannot hold a real subscription; the subscription's endpoint is the fake push service, and the tool's pushlog
// shows which endpoint Services pushed to). Notifications have an approval of their own, apart from history:
//   A channel: the admin (A) approves it on the channel's page; A shares it, B joins by the link, which asks nothing but the notification
//   question, and each is alerted by the other's web text, once, whether it was sent on Broadcast or Direct, never for their own. A radio's
//   text and a reaction alert nobody. The service worker words a push "New activity" while history is not approved, "New message" once it is.
//   A message: the admin approves notifications for a DM; the recipient is alerted, a delivery acknowledgment alerts nobody, and a radio's DM
//   never does.
// A is localhost (admin, permission already granted), B is 127.0.0.1 (a new anonymous identity, permission still to ask).
import crypto from 'node:crypto';
import fs from 'node:fs';
import { approveRequest, open, openGroup, sleep, ok, done, closeAll, identity, access, radio, radioKey, messageNode, nodeCards, openConversation, closeHistory, historyState, pushInit, pushesFor, resetOrigin, waitSynced, openAdmin, pendingRequests, askHistory, askApproval, dmConversation, directConversation, broadcastChannel, ADMIN_KEYFILE, CDP, A_URL, B_URL } from './lib.mjs';

const TAG = crypto.randomBytes(4).toString('hex');
const PRIV = `Nt${TAG.slice(0, 5)}`, KEY = crypto.randomBytes(32).toString('base64');
const AEP = `a${TAG}`, BEP = `b${TAG}`;
const quiet = { BroadcastPosition: false, PositionRequests: false };
const longFast = broadcastChannel('LongFast', 'AQ==', 0, quiet);
const adminIdentity = JSON.stringify(JSON.stringify({ LongName: 'Admin', ShortName: 'ADM', PrivateKey: fs.readFileSync(ADMIN_KEYFILE, 'utf8').trim() }));
const stage = (channels, identityJs) => `try { if (localStorage.getItem('staged38') !== '${TAG}') { localStorage.setItem('staged38', '${TAG}'); ${identityJs}
  localStorage.setItem('mesh_channels', ${JSON.stringify(JSON.stringify(channels))}); localStorage.setItem('mesh_participating', '1'); localStorage.removeItem('history_sync'); localStorage.removeItem('notify_asked'); localStorage.removeItem('__perm'); localStorage.removeItem('__sub'); } } catch {}`;
const initA = pushInit(AEP, { permission: 'granted' }) + stage([longFast, broadcastChannel(PRIV, KEY, 1, quiet)], `localStorage.setItem('mesh_identity', ${adminIdentity});`);
const initB = pushInit(BEP, { permission: 'default' }) + stage([longFast], `localStorage.removeItem('mesh_identity');`);
const on = ['--channel', `${PRIV}:${KEY}`];

const q = (p, id, what = 'textContent') => p.ev(`document.querySelector('[data-testid=${id}]')?.${what}?.trim?.() ?? null`);
const shareLink = p => p.ev(`document.querySelector('[data-testid=share-link] .share-link-url')?.textContent.trim() ?? ''`);
const setText = (p, t) => p.ev(`(() => { const i = document.querySelector('.conv-composer textarea'); Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set.call(i, ${JSON.stringify(t)}); i.dispatchEvent(new Event('input', { bubbles: true })); return true; })()`);
async function send(p, t) { await setText(p, t); await p.waitFor(`document.querySelector('.conv-send')?.disabled === false`, 5000); await p.ev(`document.querySelector('.conv-send').click(); true`); }
/** Waits until the fake push service has recorded at least `n` pushes for the endpoint (they leave Services a moment after the packet). */
async function pushes(name, n, ms = 20000) { const end = Date.now() + ms; let c = pushesFor(name); while (c < n && Date.now() < end) { await sleep(500); c = pushesFor(name); } return c; }
/** The notification row of the open settings page: its state, status line, switch and action button. */
const row = p => p.ev(`(() => {
  const q = s => document.querySelector('[data-testid=' + s + ']');
  return { state: q('notify-icon')?.getAttribute('data-state') ?? null, status: q('notify-status')?.textContent.trim() ?? null,
    switchOn: q('notify-switch')?.checked ?? null, action: q('notify-action')?.textContent.trim() ?? null, error: q('notify-error')?.textContent.trim() ?? null };
})()`);
const bell = p => p.ev(`(document.querySelector('.conv-thread [data-testid=conv-bell]')?.className.match(/conv-bell bell-(\\w+)/) ?? [])[1] ?? null`);
const openSettings = async p => { await p.ev(`document.querySelector('[data-testid=channel-settings-button], [data-testid=direct-settings-button]')?.click()`); await p.waitFor(`!!document.querySelector('[data-testid=notify-section], [data-testid=notify-radio]')`, 15000); await sleep(800); };
const bubble = t => `[...document.querySelectorAll('.conv-bubble')].find(b => b.querySelector('.conv-text')?.textContent === ${JSON.stringify(t)})`;
/** Reacts 👍 to the bubble with text t, as 47-reactions does: a right-click selects it, then the quick reaction. */
async function react(p, t) {
  await p.ev(`(() => { const b = ${bubble(t)}; b.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2 })); return true; })()`);
  await sleep(600);
  await p.ev(`document.querySelector('[data-testid=conv-quick] [aria-label="React 👍"]').click(); true`);
  await sleep(800);
}
/** The marks on the conversation card titled `title`: { bell, history }. */
const marks = (p, title) => p.ev(`(() => { const c = [...document.querySelectorAll('.conv-card')].find(c => c.querySelector('.conv-title')?.textContent.trim() === ${JSON.stringify(title)});
  return c ? { bell: !!c.querySelector('[data-testid=conv-mark-bell]'), history: !!c.querySelector('[data-testid=conv-mark-history]') } : null; })()`);
/** Opens the thread of the message card titled `title` (a channel's card holds others' names in its preview). */
async function openMessage(p, title) {
  await p.ev(`document.querySelector('.conv-thread .conv-back')?.offsetParent && document.querySelector('.conv-thread .conv-back').click(); true`);
  await p.tab('Conversations');
  const card = `[...document.querySelectorAll('.conv-card[data-kind=message]')].find(c => c.querySelector('.conv-title')?.textContent.trim() === ${JSON.stringify(title)})`;
  await p.waitFor(`!!${card}`, 20000);
  await p.ev(`${card}?.click(); true`);
  await p.waitFor(`!!document.querySelector('.conv-thread .conv-composer')`, 10000);
  await sleep(1000);
}
/**
 * What this origin's service worker shows for a push with `payload` while no window is being read: the push event is raised in the worker
 * itself (a real one cannot be had: the subscription is a stub), with its notification call recorded in place of being shown.
 */
async function shows(p, origin, payload) {
  await p.ev(`navigator.serviceWorker.ready.then(r => { r.active.postMessage('wake'); return true; })`);
  let target;
  for (let i = 0; i < 40 && !target; i++) { target = (await (await fetch(`${CDP}/json`)).json()).find(t => t.type === 'service_worker' && t.url.startsWith(origin)); if (!target) await sleep(250); }
  if (!target) return null;
  const ws = new WebSocket(target.webSocketDebuggerUrl);
  await new Promise(r => ws.onopen = r);
  const expression = `(async () => {
    const got = []; let work;
    Object.defineProperty(self.registration, 'showNotification', { configurable: true, value: async (title, o) => { got.push({ title, body: o.body }); } });
    Object.defineProperty(self.clients, 'matchAll', { configurable: true, value: async () => [] });
    try {
      const e = new PushEvent('push', { data: ${JSON.stringify(JSON.stringify(payload))} });
      Object.defineProperty(e, 'waitUntil', { value: w => { work = w; } });
      self.dispatchEvent(e);
      await work;
    } finally { delete self.registration.showNotification; delete self.clients.matchAll; }
    return got[0] ?? null;
  })()`;
  const answer = await new Promise(r => { ws.onmessage = e => { const m = JSON.parse(e.data); if (m.id === 1) r(m.result); }; ws.send(JSON.stringify({ id: 1, method: 'Runtime.evaluate', params: { expression, returnByValue: true, awaitPromise: true } })); });
  ws.close();
  return answer?.result?.value ?? null;
}
/** Waits until the worker words that push with `body` (the app saves what the worker reads a moment after an approval). */
async function showsBody(p, origin, payload, body, ms = 30000) {
  const end = Date.now() + ms; let got = await shows(p, origin, payload);
  while (got?.body !== body && Date.now() < end) { await sleep(1000); got = await shows(p, origin, payload); }
  return got;
}

await closeAll();
const baseline = { a: pushesFor(AEP), b: pushesFor(BEP) };
let A = await open(A_URL, { seed: false, init: initA });
let B = await open(B_URL, { seed: false, init: initB });
const me = await identity(A), b = await identity(B);
ok('NT.0 setup: A is Admin and holds the private channel; B is a new anonymous identity; both stubbed push services start with no pushes',
  (await access(A)) === 'Admin' && (await access(B)) === 'Anonymous' && baseline.a === 0 && baseline.b === 0 && await A.ev(`Notification.permission`) === 'granted' && await B.ev(`Notification.permission`) === 'default', `${me.node} ${b.node}`);
await waitSynced(A, 60000); await waitSynced(B, 60000);

// ---- A channel: its own approval, the link, one alert a text ----
await openConversation(A, PRIV);
ok('NT.1 before notifications are approved the thread header\'s bell is the "ask" one', (await bell(A)) === 'ask', await bell(A));
await openSettings(A);
let r = await row(A);
ok('NT.2 on the channel\'s page the admin is offered "Approve" (an admin\'s own request is approved at once); nothing was asked for yet', r.state === 'ask' && r.action === 'Approve' && r.status === 'Not asked for yet.', JSON.stringify(r));
await A.ev(`document.querySelector('[data-testid=notify-action]').click()`);
ok('NT.3 approving turns the row on with the admin\'s own switch on', await A.waitFor(`document.querySelector('[data-testid=notify-icon]')?.getAttribute('data-state') === 'on'`, 20000) && (await row(A)).switchOn === true, JSON.stringify(await row(A)));
const historyStatus = (await historyState(A)).status;
ok('NT.4 it approves notifications only: the channel\'s history is still not stored', historyStatus === 'Not stored on the server.', String(historyStatus));
await A.tab('Connection'); await openGroup(A, 'Notifications'); await sleep(1500);
const note = await q(A, 'radio-notify-note', 'innerText');
ok('NT.4b Connection, Relay Services, Notifications has the row "Messages from radios": a radio\'s message does not notify, you see it when you open the app',
  /Messages from radios/.test(note ?? '') && /does not notify/.test(note ?? ''), String(note));
await openConversation(A, PRIV);
const filled = await A.waitFor(`/bell-on/.test(document.querySelector('.conv-thread [data-testid=conv-bell]')?.className ?? '')`, 10000);
const card = await marks(A, PRIV);
ok('NT.5 the header bell is on, and the channel\'s card has the bell mark and no history mark', filled && card?.bell === true && card.history === false, JSON.stringify([await bell(A), card]));
await sleep(2000);
ok('NT.6 A\'s device registered with the fake push service with no popup (permission was granted already)', await A.ev(`window.__push.subscribes >= 1`) && !(await q(A, 'notification-ask')), await A.ev(`JSON.stringify(window.__push)`));

await A.ev(`document.querySelector('.conv-thread .conv-share').click()`); await sleep(800);
const link = await shareLink(A);
ok('NT.7 the channel\'s link carries its number and says the sharer has notifications on', /#channel=[^&]+&number=1&notify=1$/.test(link ?? ''), link);
await A.clickExact('[data-testid=share-dialog] button', 'Close'); await sleep(500);

// B opens the link: it joins and offers only notifications; nothing is granted until their switch is on.
await B.close();
const bLink = link.replace(new URL(A_URL).origin, new URL(B_URL).origin);
B = await open(bLink, { seed: false, init: initB });
const asked = await B.waitFor(`!!document.querySelector('[data-testid=join-notify]')`, 15000);
const popup = await q(B, 'join-options', 'innerText');
ok('NT.8 the link joins without a question and only offers notifications: nothing is granted, no browser permission asked, no subscription, B still Anonymous',
  asked && !(await q(B, 'invite-dialog')) && await B.ev(`window.__push.requests === 0 && window.__push.subscribes === 0`) && await B.ev(`Notification.permission`) === 'default', popup);
ok('NT.9 the popup has a switch for notifications (the channel is approved, so it names no admin)', /You joined/.test(popup) && /Notifications/.test(popup) && !/admin/.test(popup), popup);
const flip = async () => { await B.ev(`document.querySelector('[data-testid=join-notify]').click(); true`); await sleep(1200); return B.ev(`({ on: document.querySelector('[data-testid=join-notify]').checked, note: document.querySelector('[data-testid=join-notify-note]').innerText, requests: window.__push.requests })`); };
await B.ev(`localStorage.setItem('__perm', 'denied'); true`);
const refused = [await flip(), await flip()], mine = await B.ev(`JSON.parse(localStorage.getItem('mesh_channels')).find(c => c.Name === ${JSON.stringify(PRIV)})?.Notify`);
ok('NT.9b refused, the switch is off again with the reason and nothing is saved; each time it is turned on the browser is asked again', refused.every((r, i) => r.on === false && r.requests === i + 1 && /Blocked for this site/.test(r.note)) && mine === false, JSON.stringify([refused, mine]));
await B.ev(`localStorage.setItem('__perm', 'default'); true`);
const taken = await flip();
ok('NT.9c allowed at the next try: on', taken.on === true && /^On:/.test(taken.note), JSON.stringify(taken));
await B.ev(`document.querySelector('[data-testid=join-done]').click(); true`);
ok('NT.10 that one tap: the browser permission was requested and the device registered', await B.waitFor(`window.__push.requests >= 1 && window.__push.subscribes >= 1`, 20000) && await B.ev(`Notification.permission`) === 'granted', await B.ev(`JSON.stringify(window.__push)`));
await sleep(1500);
await openAdmin(A);
const requests = (await pendingRequests(A)).filter(x => x.text.includes(b.node));
ok('NT.11 no admin was involved: B is still Anonymous and the admin has no request from B', (await access(B)) === 'Anonymous' && requests.length === 0, JSON.stringify(requests));
await openConversation(B, PRIV);
await openSettings(B);
r = await row(B);
ok('NT.12 B\'s channel page shows notifications on with its own switch on', r.state === 'on' && r.switchOn === true, JSON.stringify(r));
await closeHistory(B);

// A radio talks on the channel: nobody is alerted. Then A writes on Broadcast (the channel's mode on A's side) and B writes Direct.
const a0 = pushesFor(AEP), b0 = pushesFor(BEP);
radio('text', 'canon', 'NT38', `radio hello ${TAG}`, ...on);
await openConversation(A, PRIV);
const radioSeen = await A.waitFor(`document.body.innerText.includes('radio hello ${TAG}')`, 20000);
await sleep(6000);
ok('NT.13 a radio\'s text on the channel reached A\'s thread live but alerted nobody', radioSeen && pushesFor(AEP) === a0 && pushesFor(BEP) === b0, `A ${a0}→${pushesFor(AEP)}, B ${b0}→${pushesFor(BEP)}`);
const a1 = pushesFor(AEP), b1 = pushesFor(BEP);
await send(A, `from A ${TAG}`);
const bSent = await pushes(BEP, b1 + 1); await sleep(4000);
const aMode = await A.ev(`[...document.querySelectorAll('[data-testid=conv-status]')].at(0)?.dataset.mode ?? null`);
ok('NT.14 A\'s Broadcast text alerts B once, and not A (the sender)', aMode === 'broadcast' && bSent === b1 + 1 && pushesFor(BEP) === b1 + 1 && pushesFor(AEP) === a1, `${aMode}, A ${a1}→${pushesFor(AEP)}, B ${b1}→${pushesFor(BEP)}`);
await openConversation(B, PRIV);
const a1b = pushesFor(AEP), b1b = pushesFor(BEP);
await send(B, `from B ${TAG}`);
const aSent = await pushes(AEP, a1b + 1); await sleep(4000);
const bMode = await B.ev(`[...document.querySelectorAll('[data-testid=conv-status]')].at(0)?.dataset.mode ?? null`);
ok('NT.14b B\'s Direct text alerts A once, and not B', bMode === 'direct' && aSent === a1b + 1 && pushesFor(AEP) === a1b + 1 && pushesFor(BEP) === b1b, `${bMode}, A ${a1b}→${pushesFor(AEP)}, B ${b1b}→${pushesFor(BEP)}`);
await B.waitFor(`!!(${bubble(`from A ${TAG}`)})`, 15000);
const a1c = pushesFor(AEP), b1c = pushesFor(BEP);
await react(B, `from A ${TAG}`);
await A.waitFor(`!!document.querySelector('[data-testid=conv-chip]')`, 15000);
await sleep(5000);
ok('NT.14c a reaction between the two web apps alerts nobody', pushesFor(AEP) === a1c && pushesFor(BEP) === b1c, `A ${a1c}→${pushesFor(AEP)}, B ${b1c}→${pushesFor(BEP)}`);

// ---- The words follow the device: "New activity" without history, "New message" with it ----
const channelPush = { v: 1, kind: 'text', channel: directConversation(PRIV, KEY).slice(3) };
let shown = await showsBody(B, B_URL, channelPush, 'New activity');
ok('NT.14d while the channel has no history, B\'s notification for it names the channel and says "New activity"', shown?.title === PRIV && shown.body === 'New activity', JSON.stringify(shown));
await openConversation(A, PRIV);
const approved = await askHistory(A);
shown = await showsBody(B, B_URL, channelPush, 'New message');
ok('NT.14e once the admin approved the channel\'s history too, it says "New message"', approved === 'approved' && shown?.title === PRIV && shown.body === 'New message', JSON.stringify([approved, shown]));

// ---- A message ----
await A.waitFor(`document.body.innerText.includes('from B ${TAG}')`, 20000);
await nodeCards(A);
await A.ev(`[...document.querySelectorAll('.node-card')].find(c => c.innerText.includes(${JSON.stringify(b.node)}))?.click()`); await sleep(1000);
const dmOpened = await A.clickText('button', 'Message'); await sleep(2500);
await openSettings(A);
r = await row(A);
ok('NT.15 on the new DM\'s page neither notifications nor history is approved: the row offers "Approve"', dmOpened && r.state === 'ask' && r.action === 'Approve' && (await historyState(A)).status === 'Not stored on the server.', JSON.stringify(r));
await A.ev(`document.querySelector('[data-testid=notify-action]').click()`);
ok('NT.16 approving turns the row on, and the DM\'s history is still not stored', await A.waitFor(`document.querySelector('[data-testid=notify-icon]')?.getAttribute('data-state') === 'on'`, 20000) && (await historyState(A)).status === 'Not stored on the server.', JSON.stringify(await row(A)));
await closeHistory(A);
const b2 = pushesFor(BEP), a2 = pushesFor(AEP);
await send(A, `dm to B ${TAG}`);
const bDm = await pushes(BEP, b2 + 1); await sleep(4000);
ok('NT.17 A\'s DM alerts B (the recipient) once, not A; nothing B\'s app sends back alerts A', bDm === b2 + 1 && pushesFor(BEP) === b2 + 1 && pushesFor(AEP) === a2, `A ${a2}→${pushesFor(AEP)}, B ${b2}→${pushesFor(BEP)}`);
await B.tab('Conversations');
const seen = await B.waitFor(`document.body.innerText.includes('dm to B ${TAG}')`, 20000);
await openMessage(B, 'Admin');
await approveRequest(B); // A's DM is a first message to B: a request until B approves it
const bellB = await bell(B);
await openSettings(B);
r = await row(B);
ok('NT.18 the recipient had nothing to ask: B\'s DM page shows notifications on, switch on, and the header bell is on', seen && r.state === 'on' && r.switchOn === true && bellB === 'on', JSON.stringify([r, bellB]));
await closeHistory(B);
const dmPush = { v: 1, kind: 'dm', from: me.node };
shown = await showsBody(B, B_URL, dmPush, 'New activity');
ok('NT.18b a DM without history notifies as "Message", "New activity"', shown?.title === 'Message' && shown.body === 'New activity', JSON.stringify(shown));
await openMessage(A, b.stored.LongName);
const dmHistory = await askHistory(A);
shown = await showsBody(B, B_URL, dmPush, 'New message');
ok('NT.18c once the admin approved the DM\'s history, it says "New message"', dmHistory === 'approved' && shown?.body === 'New message', JSON.stringify([dmHistory, shown]));

// ---- A read thread takes its notifications off the phone ----
// The worker files a DM's notification under the sender's thread (data.conversation `d:<node>`). A shows one for its DM with B and
// one for another chat, is on another tab, then comes back to the DM: only that one goes. Real notifications (headless Chromium shows
// them to the page's own registration once the permission is granted for real: the stub only answers Notification.permission).
const bThread = `d:${parseInt(b.node.slice(1), 16)}`;
await A.send('Browser.grantPermissions', { origin: new URL(A_URL).origin, permissions: ['notifications'] });
await A.send('Page.bringToFront');
await A.tab('Map');
const listed = () => A.ev(`(async () => (await (await navigator.serviceWorker.ready).getNotifications()).map(n => n.data?.conversation).sort().join(','))()`);
await A.ev(`(async () => { const r = await navigator.serviceWorker.ready;
  for (const c of [${JSON.stringify(bThread)}, 'c:Elsewhere']) await r.showNotification('t', { tag: c, data: { conversation: c } }); return true; })()`);
const before = await listed();
await A.tab('Conversations');
const closedOne = await A.waitFor(`(async () => (await (await navigator.serviceWorker.ready).getNotifications()).length === 1)()`, 10000);
const after = await listed();
ok('NT.19 back on the DM with B, its notification is closed and another chat\'s stays', before === [bThread, 'c:Elsewhere'].sort().join(',') && closedOne && after === 'c:Elsewhere', `before ${before}; after ${after}`);
await A.ev(`(async () => { for (const n of await (await navigator.serviceWorker.ready).getNotifications()) n.close(); return true; })()`);
// ---- A radio's DM never notifies ----
// A radio of its own (seen on the mesh only, so A's DM with it is Broadcast and shows what the radio sends). The settings page has no
// notification switch for it; the conversation is approved all the same, and the radio's DM still alerts nobody.
radio('nodeinfo', 'canon', 'NT38R', `Nt radio ${TAG}`, '--short', 'NT8R'); await sleep(1500);
const nr = radioKey('NT38R');
await A.tab('Conversations');
await messageNode(A, nr.node);
await openSettings(A);
const radioLine = await q(A, 'notify-radio');
await closeHistory(A);
const allowed = askApproval('notifications', dmConversation(me.pub, nr.pub));
const a3 = pushesFor(AEP);
radio('dm', 'canon', 'NT38R', me.node.slice(1), me.pub, `radio dm ${TAG}`);
const radioDmSeen = await A.waitFor(`document.body.innerText.includes('radio dm ${TAG}')`, 20000);
await sleep(6000);
ok('NT.17b a radio\'s DM notifies nobody, though the conversation is approved for notifications; its page says that a radio\'s message does not notify',
  radioLine === 'A message sent from a radio does not notify.' && allowed.code === 0 && radioDmSeen && pushesFor(AEP) === a3, JSON.stringify({ radioLine, allowed: allowed.out, radioDmSeen, a3, after: pushesFor(AEP) }));
await resetOrigin(A); await resetOrigin(B, { all: true });
await A.close(); await B.close();
done();
