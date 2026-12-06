// TB: one active tab per browser (Web Locks). A second tab of the same origin waits; "Use here" takes over and the
// other tab stops; when the active tab closes, a waiting tab starts with what the active one saved (never a stale copy).
import os from 'node:os';
import { open, sleep, ok, done, closeAll, identity, A_URL } from './lib.mjs';

await closeAll();
const first = await open(A_URL);
ok('TB.1 the first tab runs the app', (await first.state()) === 'app');
const second = await open(A_URL, { app: false });
ok('TB.2 a second tab of the same origin shows "open in another tab"', (await second.state()) === 'elsewhere', await second.state());

ok('TB.3 "Use here" in the second tab', await second.clickText('button', 'Use here'));
ok('TB.4 the second tab now runs the app', await second.waitFor(`document.querySelector('.app-tab') !== null`, 30000));
ok('TB.5 the first tab stopped (reloaded into "open in another tab")', await first.waitFor(`document.querySelector('[data-testid=tab-elsewhere]') !== null && !document.querySelector('.app-tab')`, 30000), await first.state());

// A change made in the active tab is what a waiting tab starts with.
await sleep(4000);
await second.tab('Settings');
const name = 'Tab ' + Date.now().toString(36).slice(-4);
await second.ev(`(()=>{const i=[...document.querySelectorAll('label.pref-field')].find(l=>l.textContent.includes('Long name')).querySelector('input'); i.focus(); i.value=${JSON.stringify(name)}; i.dispatchEvent(new Event('input',{bubbles:true})); i.dispatchEvent(new Event('change',{bubbles:true})); i.blur();})()`);
await second.ev(`document.querySelector('[data-testid=user-names-save]').click()`); // saving the names is explicit now
await sleep(2000);
const saved = JSON.parse(await second.ev(`localStorage.getItem('mesh_identity')`));
ok('TB.6 the active tab saved the new name', saved.LongName === name, saved.LongName);
const active = await identity(second);
await second.close();
ok('TB.7 the waiting tab starts by itself when the active tab closes', await first.waitFor(`document.querySelector('.app-tab') !== null`, 30000));
await sleep(4000);
const now = await identity(first);
ok('TB.8 it starts with the saved identity and name, not a stale copy', now.node === active.node && now.stored.LongName === name && now.stored.PrivateKey === saved.PrivateKey, `${now.node} ${now.stored.LongName}`);
ok('TB.9 over HTTPS or localhost there is no HTTP warning', !(await first.ev(`!!document.querySelector('[data-testid=http-warning]')`)));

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
