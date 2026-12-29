// PR: saved preferences load exactly as saved; a format the app does not read is ignored, not migrated (a map setting, and a
// channel list without the way its channels send). Then the layout of the Settings and Connection pages.
import { open, ok, done, closeAll, A_URL, sleep, openGroup } from './lib.mjs';

await closeAll();
let A = await open(A_URL);
await A.ev(`localStorage.setItem('location_sharing', JSON.stringify({Enabled:false,IntervalMinutes:20,SmartEnabled:true,SmartMinDistanceMeters:250,SmartMinIntervalSeconds:60}))`);
await A.ev(`localStorage.setItem('map_layers_hidden', '["pkg:x"]')`); // a removed old format
await A.ev(`localStorage.setItem('mesh_channels', JSON.stringify([{ Name: 'Old05', Psk: 'AQ==', PositionPrecision: 13 }]))`); // no Mode: unreadable
await A.close(); A = await open(A_URL);
await A.tab('Settings');
const inputs = await A.ev(`[...document.querySelectorAll('input[type=number]:not([aria-label=Days])')].map(e=>e.value).join(',')`);
ok('PR.1 the saved location preference loads (20 min, 250 m, 60 s)', inputs === '20,250,60', inputs);
await A.tab('Conversations');
const cards = await A.ev(`[...document.querySelectorAll('.conv-card[data-kind=channel]')].map(c => c.querySelector('.conv-title').textContent.trim() + ':' + c.querySelector('[data-testid=conv-card-mode]').textContent.trim()).join()`);
ok('PR.1b a saved channel list that says nothing about how its channels send is dropped: the app starts with "Default" on Direct', cards === 'Default:Direct', cards);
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
// Connection has the same layout, one section per server (Relay Broker, Relay Services): each server's state and Reconnect on a
// card of their own, the packet stream a card that is its switch, every other card a collapsed group.
await A.tab('Connection');
const connGroups = await A.ev(`[...document.querySelectorAll('.pref-acc')].map(d=>d.querySelector('.pref-title')?.textContent.trim()).join(',')`);
const sections = await A.ev(`[...document.querySelectorAll('.pref-view > .pref-section-title')].map(h=>h.textContent.trim()).join(',')`);
ok('PR.10b the first visit to Connection: Relay Broker and Relay Services, each opening with its Connection details group; every group is collapsed; no Debug section',
  (await openGroups(A)) === '' && sections === 'Relay Broker,Relay Services' && connGroups === 'Connection details,Set up a radio,Connection details,Approvals,History,Notifications'
  && await A.ev(`document.querySelector('.conn-status')?.checkVisibility() === false && !!document.querySelector('[data-testid=packet-stream-switch]')`), `${sections} | ${connGroups}`);
// The two Connection details rows: the server's own icon (Wi-Fi, diagram-3) in its state's colour, the state as summary, no address.
const connRow = g => A.ev(`(()=>{ const d = document.querySelector('details.pref-acc[data-group=${g}]'), i = d?.querySelector('summary .pref-icon i');
  return { icon: i?.className ?? '', bg: i ? getComputedStyle(i.parentElement).backgroundColor : '', summary: d?.querySelector('summary .pref-summary')?.textContent.trim() ?? '' } })()`);
const brokerRow = await connRow('ConnectionDetails'), servicesRow = await connRow('ServicesConnection');
ok('PR.10e the Connection details rows show the state: Wi-Fi (broker) and diagram-3 (Services) icons on a green circle, summary "Connected" without the address',
  /\bbi-wifi\b/.test(brokerRow.icon) && /conn-ic-ok/.test(brokerRow.icon) && /\bbi-diagram-3\b/.test(servicesRow.icon) && /conn-ic-ok/.test(servicesRow.icon)
  && brokerRow.bg === 'rgb(20, 57, 27)' && servicesRow.bg === 'rgb(20, 57, 27)' && brokerRow.summary === 'Connected' && servicesRow.summary === 'Connected', JSON.stringify([brokerRow, servicesRow]));
await openGroup(A, 'ConnectionDetails'); await openGroup(A, 'ServicesConnection'); await sleep(300);
const inside = await A.ev(`[...document.querySelectorAll('details.pref-acc[data-group=ConnectionDetails], details.pref-acc[data-group=ServicesConnection]')].map(d => {
  const first = d.querySelector('.pref-acc-body .pref-card > *'), s = first?.querySelector('.conn-status');
  return { shown: !!s?.offsetParent, icon: s?.querySelector('.conn-status-icon')?.className ?? '', text: s?.querySelector('.conn-status-text')?.textContent.trim(), reconnect: !!s?.querySelector('.conn-reconnect') } })`);
ok('PR.10f opened, each Connection details starts with its state (network icon, "Connected") and Reconnect',
  inside.length === 2 && inside.every(r => r.shown && /bi-hdd-network/.test(r.icon) && r.text === 'Connected' && r.reconnect), JSON.stringify(inside));
await A.tab('Connection'); // the active tab again: collapse them for PR.10c
await openGroup(A, 'ConnectionDetails'); await openGroup(A, 'RadioSetup'); await sleep(300);
await A.tab('Map'); await A.tab('Connection');
ok('PR.10c Connection keeps its open groups across tab switches', (await openGroups(A)) === 'Connection details,Set up a radio', await openGroups(A));
await A.tab('Connection'); // the active tab again
ok('PR.10d tapping the active Connection tab collapses every group', (await openGroups(A)) === '', await openGroups(A));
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
await A.ev(`localStorage.removeItem('mesh_channels'); true`); // the next script's tab is given its channels again
done();
