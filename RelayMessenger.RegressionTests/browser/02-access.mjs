// AC: a second user asks for access, the admin approves; the relay's state file holds keys only; Regenerate.
import fs from 'node:fs';
import path from 'node:path';
import { open, sleep, ok, done, closeAll, identity, access, nodeOfKey, openConversation, keepHistory, openAdmin, A_URL, B_URL, RUN } from './lib.mjs';

await closeAll();
const A = await open(A_URL);
const B = await open(B_URL);
const b = await identity(B);
ok('AC.1 B node = crc32(B key)', !!b.node && b.node === nodeOfKey(b.pub), b.node);
ok('AC.2 A is Admin, B is Anonymous', (await access(A)) === 'Admin' && (await access(B)) === 'Anonymous');
await openConversation(B, 'LongFast');
ok('AC.3 B asks the admin to keep LongFast', await keepHistory(B, 'Ask the admin'));
await openAdmin(A);
const req = (await A.ev(`document.querySelector('.conn-request')?.innerText`)) || '';
ok('AC.4 the request shows B\'s derived node and key fingerprint', req.includes(b.node) && req.includes(b.pub.replace(/=+$/, '').slice(-6)), req);
ok('AC.5 admin approves', await A.clickText('.conn-request button', 'Approve user')); await sleep(6000);
const state = JSON.parse(fs.readFileSync(path.join(RUN, 'leases.json'), 'utf8'));
const approved = state.approved?.find(x => x.key === b.pub) ?? {}, lease = state.leases?.find(x => x.ownerKey === b.pub) ?? {};
ok('AC.6 state file: the approval holds the key, no node', approved.key === b.pub && !('node' in approved), JSON.stringify(approved));
ok('AC.7 state file: the lease holds ownerKey, no owner node', lease.ownerKey === b.pub && !('owner' in lease), JSON.stringify(lease));
ok('AC.8 B reconnected as Approved', (await access(B)) === 'Approved');
await openAdmin(A);
const list = await A.text();
ok('AC.9 the admin list shows B under its derived node', list.includes(b.node), (list.match(/Approved users[\s\S]{0,160}/) || [''])[0]);
await openConversation(B, 'LongFast');
ok('AC.10 B keeps LongFast itself now', await B.ev(`document.querySelector('.conv-keep input')?.checked`));

await B.tab('Settings');
await B.clickText('button', 'Regenerate'); await sleep(500);
const warning = await B.all();
ok('AC.11 the Regenerate warning: a new node, approval lost', /becomes a new node/.test(warning) && /approval or admin access tied to your old key is lost/.test(warning));
await B.clickText('button', 'Yes, regenerate'); await sleep(9000);
const b2 = await identity(B);
ok('AC.12 regenerated: new key and node, node = crc32(key)', b2.pub !== b.pub && b2.node !== b.node && b2.node === nodeOfKey(b2.pub), `${b.node} -> ${b2.node}`);
ok('AC.13 regenerated B is Anonymous (the approval was for the old key)', (await access(B)) === 'Anonymous', await access(B));
done();
