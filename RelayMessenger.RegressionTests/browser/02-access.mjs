// AC: a second user asks for access, the admin approves; the relay's state file holds keys only; Regenerate.
import fs from 'node:fs';
import path from 'node:path';
import { open, sleep, ok, done, closeAll, identity, access, nodeOfKey, openConversation, keepHistory, openHistory, closeHistory, historyState, pillCloud, accentRgb, openAdmin, waitSynced, syncState, A_URL, B_URL, RUN } from './lib.mjs';

await closeAll();
const A = await open(A_URL);
const B = await open(B_URL);
const b = await identity(B);
ok('AC.1 B node = crc32(B key)', !!b.node && b.node === nodeOfKey(b.pub), b.node);
ok('AC.2 A is Admin, B is Anonymous', (await access(A)) === 'Admin' && (await access(B)) === 'Anonymous');
await openConversation(B, 'LongFast');
// The header's settings pill carries the cloud: slashed while nothing is stored; the old cloud button and storage bar are gone.
let pill = await pillCloud(B);
ok('AC.2b the thread header pill has a slashed grey cloud; no cloud button, no storage bar', /bi-cloud-slash/.test(pill?.icon) && !pill.stored && /not stored/.test(pill.label)
  && await B.ev(`!document.querySelector('[data-testid=history-button], .conv-storage, .conv-storage-error')`), JSON.stringify(pill));
await openHistory(B);
let h = await historyState(B);
ok('AC.2c the settings page History section says not stored and warns about the public default key, before anything is turned on: the load switch is grey and off, the keeper button yellow',
  /Not stored on the server/.test(h.status) && /uses the public default key/.test(h.warning) && h.loadChecked === false && h.loadDisabled === true && !h.loadMuted
    && h.keeperIcon.includes('bi-bookmark') && !h.keeperIcon.includes('fill') && h.keeperDisabled === false && h.keeperClass.includes('hc-keeper-notkeeper'), JSON.stringify(h));
await closeHistory(B);
ok('AC.3 B asks the admin to keep LongFast (settings page → yellow bookmark → Ask the admin)', await keepHistory(B, 'Ask the admin'));
await openHistory(B);
h = await historyState(B);
ok('AC.3b the keeper button now says it is waiting for approval: dimmed, disabled, outline bookmark', h.keeperClass.includes('hc-keeper-waiting') && h.keeperDisabled === true && /waiting for approval/i.test(h.keeperLabel) && /Waiting for approval/.test(h.note) && /Waiting for the admin's approval/.test(h.status), JSON.stringify(h));
await closeHistory(B);
await openAdmin(A);
const req = (await A.ev(`document.querySelector('.conn-request')?.innerText`)) || '';
ok('AC.4 the request shows B\'s derived node and key fingerprint', req.includes(b.node) && req.includes(b.pub.replace(/=+$/, '').slice(-6)), req);
ok('AC.5 admin approves', await A.clickText('.conn-request button', 'Approve user')); await sleep(6000);
const approved = JSON.parse(fs.readFileSync(path.join(RUN, 'state', 'access.json'), 'utf8')).approved?.find(x => x.key === b.pub) ?? {};
const lease = JSON.parse(fs.readFileSync(path.join(RUN, 'state', 'history.json'), 'utf8')).leases?.find(x => x.ownerKey === b.pub) ?? {};
ok('AC.6 Services state: access.json, the approval holds the key, no node', approved.key === b.pub && !('node' in approved), JSON.stringify(approved));
ok('AC.7 Services state: history.json, the lease holds ownerKey, no owner node', lease.ownerKey === b.pub && !('owner' in lease), JSON.stringify(lease));
ok('AC.8 B reconnected as Approved', (await access(B)) === 'Approved');
ok('AC.8b the approved reconnect syncs its history again: the Connection tab says "Up to date"', await waitSynced(B) && (await syncState(B)).state === 'uptodate', JSON.stringify(await syncState(B)));
await openAdmin(A);
const list = await A.text();
ok('AC.9 the admin list shows B under its derived node', list.includes(b.node), (list.match(/Approved users[\s\S]{0,160}/) || [''])[0]);
await openConversation(B, 'LongFast');
pill = await pillCloud(B);
ok('AC.10b the pill\'s cloud is filled and green: stored, and B loads it', /bi-cloud-check-fill/.test(pill?.icon) && pill.stored, JSON.stringify(pill));
await openHistory(B);
h = await historyState(B);
ok('AC.10 B keeps LongFast itself now: the keeper button is the filled green bookmark, the load switch is on and enabled',
  h.keeperIcon.includes('bi-bookmark-fill') && h.keeperClass.includes('hc-keeper-keeper') && h.keeperColor === await accentRgb(B) && h.loadChecked === true && h.loadDisabled === false && !h.loadMuted && /You keep this history/.test(h.note), JSON.stringify(h));
await closeHistory(B);

await B.tab('Settings');
await B.clickText('button', 'Regenerate'); await sleep(500);
const warning = await B.all();
ok('AC.11 the Regenerate warning: a new node, approval lost', /becomes a new node/.test(warning) && /approval or admin access tied to your old key is lost/.test(warning));
await B.clickText('button', 'Yes, regenerate'); await sleep(9000);
const b2 = await identity(B);
ok('AC.12 regenerated: new key and node, node = crc32(key)', b2.pub !== b.pub && b2.node !== b.node && b2.node === nodeOfKey(b2.pub), `${b.node} -> ${b2.node}`);
ok('AC.13 regenerated B is Anonymous (the approval was for the old key)', (await access(B)) === 'Anonymous', await access(B));
done();
