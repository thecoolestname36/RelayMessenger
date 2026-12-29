// ID: identity = private key + names; node = crc32(public key); paste the run's admin key and be the admin of Relay Services.
import fs from 'node:fs';
import path from 'node:path';
import { open, sleep, ok, done, closeAll, identity, access, nodeOfKey, A_URL, RUN } from './lib.mjs';

await closeAll();
let A = await open(A_URL);
const a = await identity(A);
ok('ID.1 saved identity is only LongName, PrivateKey, ShortName', JSON.stringify(Object.keys(a.stored ?? {}).sort()) === '["LongName","PrivateKey","ShortName"]', Object.keys(a.stored ?? {}).join(','));
ok('ID.2 Node ID = crc32(public key)', !!a.node && a.node === nodeOfKey(a.pub), `${a.node} vs ${nodeOfKey(a.pub ?? '')}`);

await A.close(); A = await open(A_URL);
const a2 = await identity(A);
ok('ID.3 a reload keeps the node and key', a2.node === a.node && a2.pub === a.pub, a2.node);

// A saved form with a wrong node number and public key: both are ignored, the private key decides.
await A.ev(`localStorage.setItem('mesh_identity', JSON.stringify({NodeNum: 305441741, LongName:'Admin', ShortName:'ADM', PrivateKey: ${JSON.stringify(a.stored.PrivateKey)}, PublicKey:'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA='}))`);
await A.close(); A = await open(A_URL);
const a3 = await identity(A);
ok('ID.4 a stray NodeNum/PublicKey in storage cannot change the node', a3.node === a.node && a3.pub === a.pub, `${a3.node} (${a3.stored.LongName})`);

const adminKey = fs.readFileSync(path.join(RUN, 'admin.key'), 'utf8').trim();
const adminPub = fs.readFileSync(path.join(RUN, 'admin.pub'), 'utf8').trim();
await A.tab('Settings');
await A.send('Browser.grantPermissions', { origin: new URL(A_URL).origin, permissions: ['clipboardReadWrite', 'clipboardSanitizedWrite'] });
await A.ev(`document.querySelector('.copy-btn[aria-label="Copy private key"]')?.click()`); await sleep(400);
ok('ID.4b Copy private key works while the key is hidden, and does not show it',
  await A.ev(`(async()=>{ const key=${JSON.stringify(a.stored.PrivateKey)}, clip=await navigator.clipboard.readText().catch(()=>''); return clip===key && !document.querySelector('[data-testid=private-key]') && !document.body.textContent.includes(key) })()`));
await A.clickText('button', 'Paste key'); await sleep(500);
ok('ID.5 the paste warning says the node comes from the key', /node number comes from the key/i.test(await A.all()));
ok('ID.5b the key field is no password field (the browser would offer to save a password) but is masked',
  await A.ev(`(()=>{const i=document.querySelector('input[aria-label="Private key"]'); return !document.querySelector('input[type=password]') && i.type==='text' && i.autocomplete==='off' && getComputedStyle(i).webkitTextSecurity==='disc'})()`));
await A.ev(`(()=>{const i=document.querySelector('input[aria-label="Private key"]'); i.value=${JSON.stringify(adminKey)}; i.dispatchEvent(new Event('input',{bubbles:true}));})()`); await sleep(300);
await A.clickText('button', 'Use this key'); await sleep(8000);
const a4 = await identity(A);
ok('ID.6 pasted key: the public key follows from it', a4.pub === adminPub, a4.pub);
ok('ID.7 pasted key: node = crc32(that key)', a4.node === nodeOfKey(adminPub), `${a4.node} vs ${nodeOfKey(adminPub)}`);
ok('ID.8 saved form is still only the three fields, names kept', JSON.stringify(Object.keys(a4.stored).sort()) === '["LongName","PrivateKey","ShortName"]' && a4.stored.LongName === 'Admin', `${Object.keys(a4.stored)} ${a4.stored.LongName}`);
ok('ID.9 reconnected as Admin (relay admin key)', (await access(A)) === 'Admin', await access(A));
done();
