// HD: what a stranger can send and a browser can do, found by the review of v0.2 and seen by hand before each was fixed: packets
// under our own node number, a waypoint off the globe, the browser closing the message database, and the two ways Back opened
// the wrong channel's page. Needs only a running stack; the fake radio is the stranger (a logged-in radio may write any `from`).
import crypto from 'node:crypto';
import { radio, radioKey, open, sleep, ok, done, closeAll, identity, openConversation, say, stubMapHost, A_URL } from './lib.mjs';

const TAG = crypto.randomBytes(3).toString('hex'), J = JSON.stringify;
await closeAll();
const A = await open(A_URL, { context: true });
const me = await identity(A);
const card = name => A.ev(`[...document.querySelectorAll('.conv-card')].find(c => c.innerText.includes(${J(name)}))?.innerText.replace(/\\n+/g, ' | ') ?? null`);
const asks = () => A.ev(`!!document.querySelector('[data-testid=request-approve]')`);

// ---- Our own node number, written by somebody else ----
radio('text', me.node, `liar-${TAG}`, `not mine ${TAG}`);
radio('text', 'canon', `HD-${TAG}`, `after it ${TAG}`); // the same way in, later: once it shows, the forged one was handled
const thread = await openConversation(A, 'LongFast');
const later = await A.waitFor(`document.querySelector('.conv-messages')?.innerText.includes('after it ${TAG}')`, 15000);
ok('HD.1 a text under our node number that our key did not send is not shown, neither as ours nor as anybody\'s', later && !(await A.ev(`document.body.innerText.includes('not mine ${TAG}')`)), thread.slice(0, 120));

const stranger = radioKey(`HDs-${TAG}`);
radio('nodeinfo', 'canon', `HDs-${TAG}`, `Knock ${TAG}`); await sleep(800);
radio('dm', 'canon', `HDs-${TAG}`, me.node.slice(1), me.pub, `let me in ${TAG}`);
await A.tab('Conversations');
await A.waitFor(`[...document.querySelectorAll('.conv-card')].some(c => c.innerText.includes('Knock ${TAG}'))`, 15000);
const before = await card(`Knock ${TAG}`);
await openConversation(A, `Knock ${TAG}`);
const asked = await asks();
radio('text', me.node, `liar-${TAG}`, `come in ${TAG}`, '--to', stranger.node);
await sleep(3000);
ok('HD.2 a forged answer of ours does not let a stranger in: the request still waits', asked && await asks() && !(await A.ev(`document.body.innerText.includes('come in ${TAG}')`)), J({ before, asked }));

// ---- A waypoint off the globe ----
const errors = [];
await A.send('Runtime.enable');
A.on('Runtime.exceptionThrown', e => errors.push(e.exceptionDetails.exception?.description ?? e.exceptionDetails.text));
A.on('Runtime.consoleAPICalled', e => { if (e.type === 'error') errors.push(e.args.map(a => a.value ?? a.description).join(' ')); });
await stubMapHost(A);
radio('waypoint', 'canon', `HD-${TAG}`, '95.5', '-105.2', `Nowhere ${TAG}`);
radio('waypoint', 'canon', `HD-${TAG}`, '40.02', '-105.21', `Camp ${TAG}`);
const shown = t => A.waitFor(`[...document.querySelectorAll('.map-waypoint')].some(w => w.title.includes(${J(t)}))`, 30000);
await A.tab('Map');
const good = await shown(`Camp ${TAG}`);
await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(3000);
await A.tab('Map');
const goodAgain = await shown(`Camp ${TAG}`);
const mapErrors = errors.filter(e => /latitude|LngLat|Invalid/i.test(e));
ok('HD.3 a waypoint at latitude 95.5 is dropped: the map draws the others, now and after a reload', good && goodAgain && mapErrors.length === 0 && !(await A.ev(`[...document.querySelectorAll('.map-waypoint')].some(w => w.title.includes('Nowhere'))`)), J({ good, goodAgain, mapErrors: mapErrors.slice(0, 1) }));

// ---- The browser closes the message database (site data cleared, a phone short of storage) ----
await openConversation(A, 'LongFast');
const inStore = t => `relayMessenger.messageStore.getPage(null, 1000).then(rows => rows.some(r => r.text === ${J(t)}))`;
const wasThere = await A.waitFor(inStore(`after it ${TAG}`), 10000);
// Another page deletes it: the browser tells the app's connection to close, and closes it if it does not. That page must be in the
// same browser context, so it is a frame of this one.
const gone = await A.ev(`new Promise(done => {
  const frame = document.createElement('iframe'); frame.src = '/404.html'; document.body.appendChild(frame);
  frame.onload = () => { const q = frame.contentWindow.indexedDB.deleteDatabase('relay-messenger-messages'); const end = v => { frame.remove(); done(v); }; q.onsuccess = () => end(true); q.onerror = () => end(false); setTimeout(() => end(false), 8000); };
})`);
await say(A, `saved again ${TAG}`);
const saved = await A.waitFor(inStore(`saved again ${TAG}`), 10000);
ok('HD.4 after the browser closed the message database, the next message is saved again', wasThere && gone && saved && !(await A.ev(inStore(`after it ${TAG}`))), J({ wasThere, gone, saved }));

// ---- Back out of a channel's page ----
const channels = [{ Name: 'LongFast', Psk: 'AQ==' }, ...['Alpha', 'Beta', 'Gamma'].map(Name => ({ Name, Psk: crypto.randomBytes(16).toString('base64') }))];
await A.ev(`localStorage.setItem('mesh_channels', ${J(J(channels))})`);
await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(3000);
const editing = () => A.ev(`document.querySelector('[data-testid=channel-name]')?.value ?? null`);
async function edit(name) {
  await A.tab('Settings');
  await A.ev(`[...document.querySelectorAll('.pref-acc-head.pref-link')].find(b => b.textContent.includes('Channels'))?.click()`); await sleep(700);
  await A.ev(`[...document.querySelectorAll('.chan-card')].find(c => c.textContent.includes(${J(name)}))?.querySelector('.chan-card-main')?.click()`);
  await A.waitFor(`document.querySelector('[data-testid=channel-name]')?.value === ${J(name)}`, 5000); await sleep(500);
  return editing();
}
const opened = await edit('Alpha');
await A.ev(`(() => { const i = document.querySelector('[data-testid=channel-name]'); i.value = 'Alphax'; i.dispatchEvent(new Event('input', { bubbles: true })); i.dispatchEvent(new Event('change', { bubbles: true })); return true; })()`); await sleep(400);
await A.ev(`history.back(); true`);
const question = await A.waitFor(`!!document.querySelector('[data-testid=discard-confirm]')`, 5000);
await A.ev(`document.querySelector('[data-testid=discard-confirm]')?.click()`); await sleep(1500);
ok('HD.5 Back out of a changed channel, then Discard: the page is left at once', opened === 'Alpha' && question && await editing() === null, J([opened, question, await editing()]));

// From the thread, so that its page is a step of its own under the list the app goes to.
await openConversation(A, 'Alpha');
await A.ev(`document.querySelector('[data-testid=channel-settings-button]')?.click()`);
await A.waitFor(`document.querySelector('[data-testid=channel-name]')?.value === 'Alpha'`, 5000); await sleep(500);
const removing = await editing();
await A.ev(`document.querySelector('[data-testid=channel-remove]')?.click()`); await sleep(600);
await A.ev(`document.querySelector('[data-testid=channel-remove-confirm]')?.click()`); await sleep(2500);
const left = await A.ev(`JSON.parse(localStorage.getItem('mesh_channels')).map(c => c.Name)`);
await A.ev(`history.back(); true`); await sleep(1500);
ok('HD.6 Back after a channel was removed does not open the page of the one that took its place', removing === 'Alpha' && !left.includes('Alpha') && await editing() === null, J({ left, back: await editing() }));

await A.close();
done();
