// TB: one active tab per browser (Web Locks), and the newest tab wins. A second tab of the same origin takes the node by
// itself (no prompt) and the first reloads into "moved to another tab", where it stays (no stealing back); "Use here" takes
// the node back; when the active tab closes, a waiting tab starts with what the active one saved (never a stale copy).
import os from 'node:os';
import crypto from 'node:crypto';
import { open, sleep, ok, done, closeAll, identity, A_URL } from './lib.mjs';

const elsewhere = `document.querySelector('[data-testid=tab-elsewhere]') !== null && !document.querySelector('.app-tab')`;
const running = `document.querySelector('.app-tab') !== null && !document.querySelector('[data-testid=tab-elsewhere]')`;

await closeAll();
const first = await open(A_URL);
ok('TB.1 the first tab runs the app', (await first.state()) === 'app');
const second = await open(A_URL, { app: false });
ok('TB.2 a second tab of the same origin runs the app by itself (no prompt)', await second.waitFor(running, 30000), await second.state());
ok('TB.3 the first tab reloads into "moved to another tab", without the app', await first.waitFor(elsewhere, 30000)
  && /moved to another tab/.test(await first.ev(`document.querySelector('.tab-elsewhere-title')?.textContent ?? ''`)), await first.state());
await sleep(5000); // a steal-back would show within this time: the reloaded tab would take the node again, and so on
ok('TB.4 5 s later the first tab still waits and the second still runs (no steal-back loop)',
  await first.ev(elsewhere) && await second.ev(running), `${await first.state()} / ${await second.state()}`);

ok('TB.5 "Use here" in the first tab takes the node back', await first.clickText('button', 'Use here')
  && await first.waitFor(running, 30000));
ok('TB.5b the second tab then waits', await second.waitFor(elsewhere, 30000), await second.state());

// A change made in the active tab is what a waiting tab starts with.
await sleep(4000);
await first.tab('Settings');
const name = 'Tab ' + Date.now().toString(36).slice(-4);
await first.ev(`(()=>{const i=[...document.querySelectorAll('label.pref-field')].find(l=>l.textContent.includes('Long name')).querySelector('input'); i.focus(); i.value=${JSON.stringify(name)}; i.dispatchEvent(new Event('input',{bubbles:true})); i.dispatchEvent(new Event('change',{bubbles:true})); i.blur();})()`);
await first.ev(`document.querySelector('[data-testid=user-names-save]').click()`); // saving the names is explicit now
await sleep(2000);
const saved = JSON.parse(await first.ev(`localStorage.getItem('mesh_identity')`));
ok('TB.6 the active tab saved the new name', saved.LongName === name, saved.LongName);
const active = await identity(first);
await first.close();
ok('TB.7 the waiting tab starts by itself when the active tab closes', await second.waitFor(running, 30000));
await sleep(4000);
const now = await identity(second);
ok('TB.8 it starts with the saved identity and name, not a stale copy', now.node === active.node && now.stored.LongName === name && now.stored.PrivateKey === saved.PrivateKey, `${now.node} ${now.stored.LongName}`);
ok('TB.9 over HTTPS or localhost there is no HTTP warning', !(await second.ev(`!!document.querySelector('[data-testid=http-warning]')`)));

// A plain reload of the active tab starts active again (its old page let the lock go), and stays so.
await second.ev(`location.reload(); true`);
await sleep(1000);
ok('TB.12 F5 on the active tab: it starts as the active tab again', await second.waitFor(running, 60000), await second.state());
await sleep(3000);
ok('TB.12b and stays active', await second.ev(running), await second.state());

// A share link opened in a new tab while another tab is the node: the new tab runs and joins, asking nothing.
const bytes = (tag, b) => Buffer.concat([Buffer.from([tag, b.length]), b]);
const chan = 'Tab06';
const settings = Buffer.concat([bytes(0x12, crypto.randomBytes(16)), bytes(0x1a, Buffer.from(chan))]); // ChannelSettings: psk, name
const invite = `${new URL(A_URL).origin}/#channel=${bytes(0x0a, settings).toString('base64url')}`;    // ChannelSet.settings
const third = await open(invite, { app: false });
const title = `document.querySelector('.conv-thread .conv-header-title .conv-title')?.textContent.trim()`;
ok('TB.13 a tab opened with a channel invite while another tab is the node runs the app and joins, asking nothing: the channel\'s thread is open',
  await third.waitFor(`${running} && ${title} === '${chan}'`, 30000) && !(await third.ev(`!!document.querySelector('[data-testid=invite-dialog], [data-testid=invite-error]')`)),
  await third.ev(`${title} ?? '(no thread)'`));
ok('TB.13b the tab that was the node now waits', await second.waitFor(elsewhere, 30000), await second.state());
await third.ev(`localStorage.setItem('mesh_channels', JSON.stringify(JSON.parse(localStorage.getItem('mesh_channels')).filter(c => c.Name !== '${chan}'))); true`);

// Plain http on a network address (not localhost) has no Web Locks: the app runs, with a warning that stays.
const lan = process.env.INSECURE_URL ?? (() => {
  const ip = Object.values(os.networkInterfaces()).flat().find(i => i && i.family === 'IPv4' && !i.internal)?.address;
  return ip ? `http://${ip}:5001/` : null;
})();
if (lan) {
  await closeAll();
  const plain = await open(lan);
  ok('TB.10 plain http on a network address: the app runs with the HTTP warning', await plain.ev(`!!document.querySelector('[data-testid=http-warning]')`), lan);
  ok('TB.11 the warning names the one-tab limit and HTTPS', /use one tab only/.test(await plain.text()) && /HTTPS/.test(await plain.text()));
} else ok('TB.10 plain http on a network address', false, 'no non-loopback IPv4 address found: set INSECURE_URL');
done();
