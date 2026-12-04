// PR: saved preferences load exactly as saved, and removed older formats are ignored, not migrated.
import { open, ok, done, closeAll, A_URL, sleep } from './lib.mjs';

await closeAll();
let A = await open(A_URL);
await A.ev(`localStorage.setItem('location_sharing', JSON.stringify({Enabled:false,IntervalMinutes:20,SmartEnabled:true,SmartMinDistanceMeters:250,SmartMinIntervalSeconds:60}))`);
await A.ev(`localStorage.setItem('map_layers_hidden', '["pkg:x"]')`); // a removed old format
await A.close(); A = await open(A_URL);
await A.tab('Settings');
const inputs = await A.ev(`[...document.querySelectorAll('input[type=number]:not([aria-label=Days])')].map(e=>e.value).join(',')`);
ok('PR.1 the saved location preference loads (20 min, 250 m, 60 s)', inputs === '20,250,60', inputs);
await A.tab('Map');
await A.clickText('.map-tool', 'Layers');
const map = await A.all();
ok('PR.2 the map and its layers panel work with the old key present', /Import KMZ \/ KML/.test(map));
const visibility = await A.ev(`localStorage.getItem('map_layers_visibility')`);
ok('PR.3 the old map_layers_hidden key is not migrated', visibility === null || !visibility.includes('pkg:x'), String(visibility));
// The node database tools (Clean / Reset) live in Settings, not in the Nodes search bar.
await A.tab('Nodes');
ok('PR.4 the Nodes search bar has no database menu', !(await A.ev(`!!document.querySelector('.nodes-search button')`)));
await A.tab('Settings');
const nodeDb = await A.all();
ok('PR.5 Settings has a Node database group with Clean and Reset', /Node database/.test(nodeDb) && /Clean node database/.test(nodeDb) && /Reset node database/.test(nodeDb));
// The version, the GitHub link and the credits are the foot of the Settings page, not of Connection.
const foot = await A.ev(`document.querySelector('.pref-view')?.innerText ?? ''`);
ok('PR.6 Settings ends with the version, GitHub and the credits', /Version\s/.test(foot) && /GitHub/.test(foot) && /Created by humans, GPUs, and Claude/.test(foot));
await A.tab('Connection');
ok('PR.7 the Connection tab no longer carries them', !/Created by humans/.test(await A.all()) && !(await A.ev(`!!document.querySelector('.about-version')`)));
// Settings opens as a tidy list: every accordion collapsed; the header's profile button expands User; tapping the active tab collapses again.
const openGroups = A => A.ev(`[...document.querySelectorAll('.pref-acc[open]')].map(d=>d.querySelector('.pref-title')?.textContent.trim()).join(',')`);
await A.tab('Map'); await A.tab('Settings');
ok('PR.8 the first visit to Settings: every accordion is collapsed', (await openGroups(A)) === '', await openGroups(A));
await A.ev(`document.querySelector('.app-bar-node').click()`); await sleep(1200);
ok('PR.9 the header profile button opens Settings with User expanded', (await openGroups(A)) === 'User', await openGroups(A));
await A.tab('Settings'); // the active tab again
ok('PR.10 tapping the active Settings tab collapses every accordion', (await openGroups(A)) === '', await openGroups(A));
// Copy buttons answer in place ("Copied" on the button), not with a status line at the bottom of the section.
await A.send('Browser.grantPermissions', { origin: new URL(A_URL).origin, permissions: ['clipboardReadWrite', 'clipboardSanitizedWrite'] });
await A.tab('Map'); await A.ev(`document.querySelector('.app-bar-node').click()`); await sleep(1200);
await A.ev(`document.querySelector('.copy-btn[aria-label="Copy node ID"]')?.click()`); await sleep(400);
const copied = await A.ev(`document.querySelector('.copy-btn.copied')?.textContent.trim() ?? ''`);
const clip = await A.ev(`navigator.clipboard.readText().catch(()=> '')`);
ok('PR.11 Copy node ID: the button itself shows "Copied", no status line below', copied === 'Copied' && /^![0-9a-f]{8}$/.test(clip)
  && !(await A.ev(`[...document.querySelectorAll('.pref-status')].some(s=>/Copied/.test(s.textContent))`)), copied + ' / ' + clip);
await sleep(2400);
ok('PR.12 it turns back into the copy icon after a moment', await A.ev(`!document.querySelector('.copy-btn.copied') && !!document.querySelector('.copy-btn[aria-label="Copy node ID"] .bi-clipboard')`));
done();
