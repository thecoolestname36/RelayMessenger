// PW: when our position is broadcast. The last broadcast per channel is remembered, so a reload or a return to the app sends only
// what the interval and smart position call for; a changed precision or broadcast channel goes out right after the save.
// Browser A shares its location; browser B, on the same channels, is who receives it.
import crypto from 'node:crypto';
import { open, sleep, ok, done, closeAll, identity, openConversation, A_URL, B_URL } from './lib.mjs';

const KEY = () => crypto.randomBytes(32).toString('base64');
const ONE = { Name: 'When36', Psk: KEY(), PositionPrecision: 13, BroadcastPosition: true, PositionRequests: true };
const TWO = { Name: 'Other36', Psk: KEY(), PositionPrecision: 15, BroadcastPosition: false, PositionRequests: false };
const channels = JSON.stringify(JSON.stringify([ONE, TWO]));
const geo = { latitude: 40.0050, longitude: -105.2500 };
const opts = { seed: false, geo, init: `try { if (!sessionStorage.getItem('pw36')) { sessionStorage.setItem('pw36', '1'); localStorage.setItem('mesh_channels', ${channels}); localStorage.removeItem('position_sent'); localStorage.setItem('location_sharing', JSON.stringify({ Enabled: true, EverEnabled: true, IntervalMinutes: 5, SmartEnabled: true, SmartMinDistanceMeters: 100, SmartMinIntervalSeconds: 5 })); } } catch {}` };

await closeAll();
const B = await open(B_URL, { seed: false, init: `try { if (!sessionStorage.getItem('pw36')) { sessionStorage.setItem('pw36', '1'); localStorage.setItem('mesh_channels', ${channels}); } } catch {}` });
await B.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await sleep(3000);
const A = await open(A_URL, opts);
const me = parseInt((await identity(A)).node.slice(1), 16);
// What the relay has confirmed, newest first (the app's own record), and what B got on a channel.
const sent = () => A.ev(`JSON.parse(localStorage.getItem('position_sent') || '[]').sort((a, b) => b.At.localeCompare(a.At)).map(s => ({ bits: s.Bits, at: s.At, lat: s.Latitude, key: s.Key }))`);
const got = name => B.ev(`(() => { const db = JSON.parse(localStorage.getItem('node_db') || 'null'), n = (db?.Nodes ?? db?.nodes ?? []).find(x => (x.Num ?? x.num) === ${me}); const p = (n?.Positions ?? n?.positions ?? []).find(x => (x.Channel ?? x.channel) === ${JSON.stringify(name)}); return p ? { bits: p.PrecisionBits ?? p.precisionBits, lat: p.Lat ?? p.lat } : null; })()`);
const until = async (f, ms) => { for (const end = Date.now() + ms; ;) { const v = await f(); if (v || Date.now() > end) return v; await sleep(500); } };
const move = (latitude) => A.send('Emulation.setGeolocationOverride', { latitude, longitude: geo.longitude, accuracy: 10 });
const ready = () => A.waitFor(`/\\bok\\b/.test(document.querySelector('.app-bar .app-loc')?.className ?? '')`, 30000);

ok('PW.1 sharing is on and nothing was sent on this channel yet: the position goes out', await until(async () => (await sent()).length === 1 && (await got(ONE.Name))?.bits === 13, 30000), JSON.stringify([await sent(), await got(ONE.Name)]));
let first = (await sent())[0];

await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); await ready(); await sleep(12000);
ok('PW.2 a reload within the interval, without having moved, sends nothing', (await sent()).length === 1 && (await sent())[0].at === first.at, JSON.stringify(await sent()));

const back = () => A.ev(`document.dispatchEvent(new Event('visibilitychange')); true`);
await back(); await sleep(6000);
ok('PW.3 returning to the app sends nothing either', (await sent())[0].at === first.at, JSON.stringify(await sent()));

await move(40.0070); // 222 m
ok('PW.4 having moved far enough does (smart position)', await until(async () => (await sent())[0].at !== first.at, 20000) && Math.abs((await sent())[0].lat - 40.0070) < 1e-6, JSON.stringify(await sent()));

// Saving another precision in the channel's editor.
const openEditor = async name => { await openConversation(A, name); await click('[data-testid=channel-settings-button]'); await sleep(800); };
const click = sel => A.ev(`(() => { const e = document.querySelector(${JSON.stringify(sel)}); e?.click(); return !!e; })()`);
await sleep(6000); // past the minimum gap, so that "at once" is what is measured
await openEditor(ONE.Name);
const there = await click('[data-testid=position-precise]'); await sleep(400);
let t0 = Date.now(); await click('[data-testid=channel-save]');
const precise = await until(async () => (await got(ONE.Name))?.bits === 32, 15000);
ok('PW.5 saving "Precise location" sends the precise position at once; the other user has it', there && precise && Math.abs((await got(ONE.Name)).lat - 40.0070) < 1e-6, `after ${((Date.now() - t0) / 1000).toFixed(1)} s, ${JSON.stringify(await got(ONE.Name))}`);

// Moving the broadcast to the other channel.
await sleep(6000);
await openEditor(TWO.Name);
await click('[data-testid=position-enabled]'); await sleep(400);
t0 = Date.now(); await click('[data-testid=channel-save]');
ok('PW.6 moving the broadcast to another channel sends there at once, at its own precision', await until(async () => (await got(TWO.Name))?.bits === 15, 15000), `after ${((Date.now() - t0) / 1000).toFixed(1)} s, ${JSON.stringify(await got(TWO.Name))}`);

// Closed right after a save: the next open makes up for it.
first = (await sent())[0];
await A.ev(`(() => { const c = JSON.parse(localStorage.getItem('mesh_channels')); c.find(x => x.Name === ${JSON.stringify(TWO.Name)}).PositionPrecision = 32; localStorage.setItem('mesh_channels', JSON.stringify(c)); return true; })()`);
await sleep(6000);
await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000);
ok('PW.7 closed before a saved precision went out: the next open sends it, within the interval', await until(async () => (await got(TWO.Name))?.bits === 32, 30000), JSON.stringify(await got(TWO.Name)));

for (const p of [A, B]) await p.ev(`['mesh_channels', 'location_sharing', 'position_sent'].forEach(k => localStorage.removeItem(k)); true`);
await A.send('Browser.resetPermissions'); await A.send('Emulation.clearGeolocationOverride');
await closeAll(); done();
