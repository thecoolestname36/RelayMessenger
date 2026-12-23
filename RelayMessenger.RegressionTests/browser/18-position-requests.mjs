// RQ: position requests. Browser A asks browser B (another origin, so another identity) for its position with "Request
// position" in B's node details; B answers when its channel has "Enable Position Requests" on and its location is on, once per
// 3 minutes, and stays silent otherwise. A fake radio then asks B on the same channel: the browser answers on that channel with
// request_id set (and answers a NodeInfo request addressed to it with its own NodeInfo, to the radio, on the channel it came in on).
// Requests are on the mesh, so both browsers send on Broadcast in their one private channel; A learns B there when B announces its
// node. Where B sends Direct it answers nothing, and where A does, A asks nothing and says why.
// The fix of B is set per boot (DevTools geolocation override); B's switches are staged in localStorage before the app starts.
import crypto from 'node:crypto';
import { open, ok, done, closeAll, sleep, identity, radioTry, radioKey, stubMapHost, setSending, broadcastChannel, A_URL, B_URL } from './lib.mjs';

const REQ = 'Req18';
const KEY = crypto.randomBytes(16).toString('base64');
const P1 = { latitude: 40.01230, longitude: -105.23450 }, P2 = { latitude: 40.02460, longitude: -105.21980 };
const fix = p => `${p.latitude.toFixed(5)}, ${p.longitude.toFixed(5)}`;
const LOC_ON = JSON.stringify({ Enabled: true, EverEnabled: true, IntervalMinutes: 5, SmartEnabled: true, SmartMinDistanceMeters: 100, SmartMinIntervalSeconds: 30, OptedOut: false });
const chan = (requests, more = {}) => JSON.stringify([broadcastChannel(REQ, KEY, 1, { PositionPrecision: 32, BroadcastPosition: false, PositionRequests: requests, ...more })]);

// Two nodes only A's database knows, with no recorded channel and with a channel that A no longer has.
const GHOST_NONE = 0x1badf00d, GHOST_GONE = 0x2badf00d;
const hex = n => '!' + n.toString(16).padStart(8, '0');
const ghosts = `try { if (!sessionStorage.getItem('staged18')) { sessionStorage.setItem('staged18', '1');
  const db = JSON.parse(localStorage.getItem('node_db') || 'null') || { version: 1, nodes: [], waypoints: [] }; const now = Date.now();
  db.nodes = db.nodes.filter(n => n.num !== ${GHOST_NONE} && n.num !== ${GHOST_GONE});
  db.nodes.push({ num: ${GHOST_NONE}, longName: 'NoChan18', shortName: 'NC18', userAtMs: now, heardMs: now });
  db.nodes.push({ num: ${GHOST_GONE}, longName: 'Gone18', shortName: 'GN18', userAtMs: now, heardMs: now, infoChannel: 'Removed18', infoChannelAtMs: now });
  localStorage.setItem('node_db', JSON.stringify(db)); } } catch {}`;

const staged = (requests, extra = '', more = {}) => `try { localStorage.setItem('mesh_channels', ${JSON.stringify(chan(requests, more))}); ${extra} } catch {}`;
const bootA = () => open(A_URL, { seed: false, init: staged(false, `localStorage.removeItem('location_sharing');`) + ghosts });
// B: its channel with requests on or off, location on at the given fix. Every boot is a new page load (a fresh 3-minute reply allowance).
const bootB = async (requests, point, more = {}) => {
  const p = await open(B_URL, { seed: false, init: staged(requests, `localStorage.setItem('location_sharing', ${JSON.stringify(LOC_ON)});`, more), geo: point });
  await p.waitFor(`/\\b(ok|wait)\\b/.test(document.querySelector('.app-bar .app-loc')?.className ?? '')`, 20000);
  return p;
};

const status = p => p.ev(`document.querySelector('[data-testid=node-request-position-status]')?.textContent.trim() ?? ''`);
const statusDanger = p => p.ev(`document.querySelector('[data-testid=node-request-position-status]')?.classList.contains('text-danger') === true`);
// Every status text the node details showed since this was installed (a reply can clear "Requested" within a quarter second).
const watchStatus = p => p.ev(`window.__seen = []; new MutationObserver(() => { const t = document.querySelector('[data-testid=node-request-position-status]')?.textContent.trim(); if (t && !window.__seen.includes(t)) window.__seen.push(t); }).observe(document.body, { subtree: true, childList: true, characterData: true }); true`);
const seen = p => p.ev(`window.__seen ?? []`);
const coords = p => p.ev(`(document.querySelector('.node-detail')?.innerText.match(/Coordinates\\s*([-\\d., ]+)/) ?? [])[1]?.trim() ?? ''`);
const openNode = async (p, num) => {
  await p.tab('Conversations'); await p.tab('Nodes');
  const found = await p.waitFor(`[...document.querySelectorAll('.node-card')].some(c => c.innerText.includes('${hex(num)}'))`, 20000);
  await p.ev(`[...document.querySelectorAll('.node-card')].find(c => c.innerText.includes('${hex(num)}'))?.click()`);
  await sleep(800);
  return found;
};
const press = async p => { await watchStatus(p); await p.ev(`document.querySelector('[data-testid=node-request-position]').click()`); };

await closeAll();
let A = await bootA();
// A reads B's and the fake radio's traffic; outside map requests (the node's small map) are stubbed so nothing leaves the machine.
await stubMapHost(A);
let B = await bootB(true, P1);
const b = await identity(B);
const bNum = parseInt(b.node.slice(1), 16);
const bName = await B.ev(`JSON.parse(localStorage.getItem('mesh_identity') || '{}').LongName`);

// Nothing announces by itself: B announces its node, which is how A learns it and the channel it was heard on.
await B.tab('Settings');
await B.ev(`document.querySelector('[data-testid=user-announce]').click(); true`);
await B.waitFor(`!!document.querySelector('[data-testid=user-announced] li[data-state=Sent]')`, 30000);

// 1. A asks B (requests on, location on): B answers, A's message clears and B's position shows.
const listed = await openNode(A, bNum);
ok('RQ.0 setup: A lists B and its node details show Request position (and no position yet)', listed && await A.ev(`!!document.querySelector('[data-testid=node-request-position]')`) && /No position known/.test(await A.text()), b.node);
await press(A);
ok('RQ.1 pressing Request position shows "Requested" at once', await A.waitFor(`window.__seen.includes('Requested')`, 3000), JSON.stringify(await seen(A)));
const answered = await A.waitFor(`!document.querySelector('[data-testid=node-request-position-status]') && /${fix(P1).replaceAll('.', '\\.')}/.test(document.querySelector('.node-detail')?.innerText ?? '')`, 30000);
ok('RQ.2 B answers (requests on, location on): A\'s message clears and B\'s position is shown', answered, `${await status(A)} | ${await coords(A)}`);
const card = await A.ev(`[...document.querySelectorAll('.node-card')].find(c => c.innerText.includes('${b.node}'))?.innerText.replace(/\\n/g, ' | ') ?? ''`);
ok('RQ.2b the node card says which channel the position came in on', new RegExp(`Position on\\s*\\|?\\s*${REQ}`).test(card), card);

// 2. B answers once per 3 minutes: an immediate second request gets nothing, and after 30 s A says so.
await press(A);
const silent = await A.waitFor(`document.querySelector('[data-testid=node-request-position-status]')?.textContent.trim() === 'No reply yet'`, 50000);
ok('RQ.3 a second request within 3 minutes is not answered: after 30 s A shows "No reply yet" (as an error)', silent && await statusDanger(A), await status(A));

// 3. B's requests off (and a new fix): the same request gets no answer at all, B's old position stays.
await B.close();
B = await bootB(false, P2);
ok('RQ.4a setup: B\'s channel has requests off and its location on', JSON.parse(await B.ev(`localStorage.getItem('mesh_channels')`))[0].PositionRequests === false && /\b(ok|wait)\b/.test(await B.ev(`document.querySelector('.app-bar .app-loc')?.className ?? ''`)));
const noRadio = radioTry('posreq', 'canon', 'RQ18', b.node, '--channel', `${REQ}:${KEY}`, '--await', '8');
ok('RQ.4b a radio\'s request on a channel with requests off gets no answer (silent, no error packet either)', noRadio.code === 3 && noRadio.out === 'no reply', `${noRadio.code} ${noRadio.out}`);
await press(A);
const silent2 = await A.waitFor(`document.querySelector('[data-testid=node-request-position-status]')?.textContent.trim() === 'No reply yet'`, 50000);
ok('RQ.4 with requests off B stays silent: A shows "No reply yet" and still holds the old position', silent2 && /No reply yet/.test(await status(A)) && (await coords(A)).includes(fix(P1)) && !(await coords(A)).includes(fix(P2)), `${await status(A)} | ${await coords(A)}`);

// 4. Requests back on: a new request is answered, which also clears the earlier "No reply yet".
await B.close();
B = await bootB(true, P2);
await press(A);
const again = await A.waitFor(`!document.querySelector('[data-testid=node-request-position-status]') && /${fix(P2).replaceAll('.', '\\.')}/.test(document.querySelector('.node-detail')?.innerText ?? '')`, 40000);
ok('RQ.5 requests on again: B answers, "No reply yet" is cleared and the new position replaces the old', again, `${await status(A)} | ${await coords(A)}`);

// 5. A node A has no channel for, or whose channel it no longer has: nothing is sent, A says why at once.
const none = await openNode(A, GHOST_NONE);
await press(A);
ok('RQ.6 a node with no recorded channel: "Not heard on a channel yet" at once', none && await A.waitFor(`window.__seen.includes('Not heard on a channel yet')`, 3000) && await statusDanger(A), JSON.stringify(await seen(A)));
const gone = await openNode(A, GHOST_GONE);
await press(A);
ok('RQ.7 a node last heard on a channel A has removed: "Last heard on Removed18, which you\'ve removed"', gone && await A.waitFor(`window.__seen.includes("Last heard on Removed18, which you've removed")`, 3000) && await statusDanger(A), JSON.stringify(await seen(A)));

// Where A sends Direct in that channel, nothing can be asked over the mesh: A says so at once.
await setSending(A, REQ, 'direct');
await openNode(A, bNum);
await press(A);
ok('RQ.7b a node last heard on a channel A sends Direct in: it says that asking needs Broadcast there', await A.waitFor(`window.__seen.includes('Last heard on ${REQ}, where you send Direct. Asking needs Broadcast there')`, 3000) && await statusDanger(A), JSON.stringify(await seen(A)));

// Where B sends Direct, it has chosen to put nothing on the air there: a radio's request gets no answer, requests switched on or not.
await B.close();
B = await bootB(true, P2, { Mode: 1 });
const direct = radioTry('posreq', 'canon', 'RQ18', b.node, '--channel', `${REQ}:${KEY}`, '--await', '8');
ok('RQ.7c B sends Direct in the channel: a radio\'s position request gets no answer', direct.code === 3 && direct.out === 'no reply', `${direct.code} ${direct.out}`);

// 6. A fake radio asks B on the channel (a fresh page load again, so B's 3-minute allowance is unused).
await B.close();
B = await bootB(true, P2);
const radioNode = radioKey('RQ18').node;
const pos = radioTry('posreq', 'canon', 'RQ18', b.node, '--channel', `${REQ}:${KEY}`, '--await', '20');
const m = pos.out.match(/^reply POSITION_APP from (!\w+) to (!\w+) request_id (\d+) sent (\d+) channel (\S+) lat (\S+) lon (\S+) bits (\d+)$/);
ok('RQ.8 a radio\'s position request is answered by the browser, to the radio, on the same channel, with request_id set to the request\'s id',
  !!m && m[1] === b.node && m[2] === radioNode && m[3] === m[4] && m[3] !== '0' && m[5] === REQ, `${pos.code} ${pos.out}`);
ok('RQ.8b the reply carries B\'s fix at the channel\'s precision (32 bits: precise)', !!m && m[8] === '32' && Math.abs(Number(m[6]) - P2.latitude) < 1e-5 && Math.abs(Number(m[7]) - P2.longitude) < 1e-5, pos.out);
const info = radioTry('inforeq', 'canon', 'RQ18', b.node, 'Radio RQ18', '--short', 'RQ18', '--channel', `${REQ}:${KEY}`, '--await', '20');
const mi = info.out.match(/^reply NODEINFO_APP from (!\w+) to (!\w+) request_id (\d+) sent (\d+) channel (\S+) name (.*)$/);
ok('RQ.9 a NodeInfo request to the browser is answered with its NodeInfo, addressed to the radio, on the channel it came in on, with request_id set',
  !!mi && mi[1] === b.node && mi[2] === radioNode && mi[3] === mi[4] && mi[3] !== '0' && mi[5] === REQ && mi[6] === bName, `${info.code} ${info.out} (name ${bName})`);

await A.ev(`localStorage.removeItem('mesh_channels'); true`);
await B.ev(`localStorage.removeItem('mesh_channels'); localStorage.removeItem('location_sharing'); true`);
await B.send('Browser.resetPermissions');
done();
