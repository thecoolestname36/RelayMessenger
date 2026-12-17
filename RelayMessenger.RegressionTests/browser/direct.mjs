// Shared staging for the Direct message scripts (42-44, docs/direct-delivery-plan.md): people with names in browsers of their own, a fake radio
// that listens as a gateway does, and counts of what each of them received.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { named, identity, received, sleep, RX_INIT, RUN } from './lib.mjs';
import { listen } from './keyless-radio.mjs';

export const TAG = crypto.randomBytes(4).toString('hex');
const quiet = { PositionPrecision: 13, BroadcastPosition: false, PositionRequests: false };
const channels = JSON.stringify([{ Name: 'LongFast', Psk: 'AQ==', ...quiet }]);
/** The relay admin's key (the run's), so that History keeps what this person asks it to keep. */
export const ADMIN_KEY = () => fs.readFileSync(path.join(RUN, 'admin.key'), 'utf8').trim();

/**
 * The init script of a person's tab: empties the origin once per script run (an earlier script left its own state), then stages LongFast with no
 * position sharing and, for the admin, the run's key. A reopened tab keeps what the checks changed.
 */
const stage = admin => `try { if (localStorage.getItem('staged_direct') !== '${TAG}') { localStorage.clear(); localStorage.setItem('staged_direct', '${TAG}');
  localStorage.setItem('mesh_channels', ${JSON.stringify(channels)});
  ${admin ? `localStorage.setItem('mesh_identity', ${JSON.stringify(JSON.stringify({ LongName: admin[0], ShortName: admin[1], PrivateKey: ADMIN_KEY() }))});` : ''} } } catch {}`;

/**
 * Opens a person: `url` is the origin (A_URL, B_URL), every person gets a browser context of its own (own storage, so nothing of an earlier run or script is left in the profile's origin; `{ context: false }` uses the shared profile), `{ admin: true }` the
 * run's admin key. The tab records what its relay connection receives (`received`). Returns the page with `.who` ({ node, pub, key, long, short }).
 */
export async function person(url, long, short, { context = true, admin = false } = {}) {
  const p = await named(url, long, short, { seed: false, init: stage(admin ? [long, short] : null) + RX_INIT, context });
  const me = await identity(p);
  p.who = { node: me.node, pub: me.pub, key: me.stored.PrivateKey, long, short };
  await p.tab('Conversations');
  return p;
}

/** A person's private key, written to a file the fake radio can hold (`--keyfile`). */
export function keyFile(p, name) {
  const file = path.join(RUN, `${name}.key`);
  fs.writeFileSync(file, p.who.key);
  return file;
}

/** What a fake radio and some web clients received, to compare over a window: `mark()` then `since()`. */
export async function watch(radio, clients) {
  const l = await listen();
  const topics = () => l.heard().map(h => h.topic);
  const snapshot = async () => ({ radio: topics(), web: await Promise.all(clients.map(received)) });
  let before = await snapshot();
  return {
    close: () => l.close(),
    /** Starts a window now. */
    mark: async () => { before = await snapshot(); },
    /** What arrived since the mark: { radio: [topics], web: [[topics] per client] }. */
    since: async () => { await sleep(1500); const now = await snapshot(); return { radio: now.radio.slice(before.radio.length), web: now.web.map((t, i) => t.slice(before.web[i].length)) }; },
  };
}
export const isPki = t => /\/PKI\//.test(t);
export const isWeb = t => t.startsWith('web/');

/** The titles of the cards under "Direct messages". */
export const dmTitles = async p => { await p.ev(`document.querySelector('.conv-thread .conv-back')?.offsetParent && document.querySelector('.conv-thread .conv-back').click()`); await p.tab('Conversations');
  return p.ev(`[...document.querySelectorAll('#conv-sec-direct-messages .conv-card .conv-title')].map(t => t.textContent.trim())`); };

/**
 * Opens the DM with `other` (a person from `person()`). The card is found by the other's name, short name or the end of their node.
 */
export async function openDm(p, other) {
  await p.ev(`document.querySelector('.conv-thread .conv-back')?.offsetParent && document.querySelector('.conv-thread .conv-back').click()`);
  await p.tab('Conversations');
  const names = [other.who.long, other.who.short, other.who.node.slice(-4)];
  const found = await p.ev(`(() => { const names = ${JSON.stringify(names)};
    const c = [...document.querySelectorAll('#conv-sec-direct-messages .conv-card')].find(c => names.some(n => c.innerText.includes(n))); if (c) c.click(); return !!c; })()`);
  await p.waitFor(`!!document.querySelector('.conv-thread .conv-composer')`, 10000);
  await sleep(1000);
  return found;
}
