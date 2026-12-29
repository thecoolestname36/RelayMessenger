// A fake radio for channels with NO encryption, written for 39-keyless.mjs: the tool's own radio (Program.cs) refuses a channel
// without a key ("no unencrypted channels"), so this speaks MQTT 3.1.1 and the little protobuf it needs by hand, to the local test
// relay only (RADIO_HOST, loopback). Same login as the tool (RADIO_USER / RADIO_PASS, else RelayAuth:Device in the relay's
// appsettings.Development.json, read at run time and never printed).
//
// Two forms a keyless packet takes on the wire (docs/relay-services-plan.md section 0):
//   'encrypted' - a gateway with MQTT encryption_enabled=true: MeshPacket.encrypted holds the Data bytes as they are (a radio does no
//                 encryption without a key), MeshPacket.channel = the channel hash xor(name).
//   'decoded'   - a gateway with encryption_enabled=false: MeshPacket.decoded holds the Data, MeshPacket.channel is the gateway's
//                 channel SLOT INDEX (not the hash), and the envelope's channel_id names the channel.
import crypto from 'node:crypto';
import fs from 'node:fs';
import net from 'node:net';
import path from 'node:path';
import { REPO } from './lib.mjs';

// ---- protobuf (just enough) ----
const varint = n => { const out = []; n = BigInt(n); do { let b = Number(n & 0x7fn); n >>= 7n; if (n) b |= 0x80; out.push(b); } while (n); return Buffer.from(out); };
const tag = (field, wire) => varint((field << 3) | wire);
const vField = (f, n) => Buffer.concat([tag(f, 0), varint(n)]);
const lenField = (f, buf) => Buffer.concat([tag(f, 2), varint(buf.length), buf]);
const fix32 = (f, n) => { const b = Buffer.alloc(4); b.writeUInt32LE(n >>> 0); return Buffer.concat([tag(f, 5), b]); };
/** Reads a message into [{ field, wire, value }] (varint as BigInt, fixed32 as number, length-delimited as Buffer). */
function readFields(buf) {
  const out = []; let i = 0;
  const rv = () => { let n = 0n, s = 0n; for (;;) { const b = buf[i++]; n |= BigInt(b & 0x7f) << s; if (!(b & 0x80)) return n; s += 7n; } };
  while (i < buf.length) {
    const t = Number(rv()), field = t >> 3, wire = t & 7;
    if (wire === 0) out.push({ field, wire, value: rv() });
    else if (wire === 5) { out.push({ field, wire, value: buf.readUInt32LE(i) }); i += 4; }
    else if (wire === 1) { out.push({ field, wire, value: buf.subarray(i, i + 8) }); i += 8; }
    else if (wire === 2) { const n = Number(rv()); out.push({ field, wire, value: buf.subarray(i, i + n) }); i += n; }
    else throw new Error('bad wire type ' + wire);
  }
  return out;
}
const pick = (fields, f) => fields.find(x => x.field === f)?.value;

const data = text => Buffer.concat([vField(1, 1), lenField(2, Buffer.from(text, 'utf8')), vField(9, 1)]); // TEXT_MESSAGE_APP, OK_TO_MQTT

/** The hash a channel with no key has: xor of the name's bytes. */
export const nameHash = name => [...Buffer.from(name, 'utf8')].reduce((a, b) => a ^ b, 0);

/** Builds a ServiceEnvelope for a text on a keyless channel. */
export function envelope({ channel, from, text, form, slot = 1, id = 1 + Math.floor(Math.random() * 0x7ffffff0) }) {
  const body = data(text);
  const packet = Buffer.concat([
    fix32(1, from), fix32(2, 0xffffffff),
    vField(3, form === 'decoded' ? slot : nameHash(channel)),
    form === 'decoded' ? lenField(4, body) : lenField(5, body),
    fix32(6, id), fix32(7, Math.floor(Date.now() / 1000)), vField(9, 3), vField(15, 3),
  ]);
  return Buffer.concat([lenField(1, packet), lenField(2, Buffer.from(channel, 'utf8')), lenField(3, Buffer.from('!' + from.toString(16).padStart(8, '0')))]);
}

/** Reads a ServiceEnvelope: { channelId, gateway, from, to, channel, id, form: 'encrypted' | 'decoded', text }. */
export function parseEnvelope(buf) {
  const env = readFields(buf), packet = readFields(pick(env, 1) ?? Buffer.alloc(0));
  const enc = pick(packet, 5), dec = pick(packet, 4);
  let d = []; try { d = readFields(enc ?? dec ?? Buffer.alloc(0)); } catch { /* encrypted: not a protobuf */ }
  // Encrypted bytes can read as a protobuf by chance, with field 2 a number: only bytes are a text.
  const body = pick(d, 2);
  return {
    channelId: pick(env, 2)?.toString('utf8'), gateway: pick(env, 3)?.toString('utf8'),
    from: pick(packet, 1), to: pick(packet, 2), channel: Number(pick(packet, 3) ?? 0n), id: pick(packet, 6),
    raw: enc ?? dec ?? null, form: enc ? 'encrypted' : dec ? 'decoded' : 'none', portnum: Number(pick(d, 1) ?? 0n), text: Buffer.isBuffer(body) ? body.toString('utf8') : undefined,
  };
}

/**
 * What a radio on the default-key channel (LongFast, PSK AQ==) reads in an `encrypted` packet: AES-128-CTR with the nonce
 * packet id (u64 LE) | from (u32 LE) | 0. Returns { portnum, wantResponse, payload } of its Data, or null when it does not parse.
 */
export function openDefaultKey(heard) {
  if (heard.form !== 'encrypted' || !heard.raw) return null;
  try {
    const iv = Buffer.alloc(16); iv.writeBigUInt64LE(BigInt(heard.id)); iv.writeUInt32LE(Number(heard.from), 8);
    const d = crypto.createDecipheriv('aes-128-ctr', Buffer.from('d4f1bb3a20290759f0bcffabcf4e6901', 'hex'), iv);
    const fields = readFields(Buffer.concat([d.update(heard.raw), d.final()]));
    return { portnum: Number(pick(fields, 1) ?? 0n), wantResponse: pick(fields, 3) === 1n, payload: pick(fields, 2) ?? Buffer.alloc(0) };
  } catch { return null; }
}

// ---- a tiny MQTT 3.1.1 client ----
function login() {
  if (process.env.RADIO_USER && process.env.RADIO_PASS) return [process.env.RADIO_USER, process.env.RADIO_PASS];
  const file = path.join(REPO, 'src', 'RelayMessenger.Server.RelayBroker', 'appsettings.Development.json');
  const text = fs.readFileSync(file, 'utf8').split('\n').filter(l => !l.trim().startsWith('//')).join('\n');
  const d = JSON.parse(text).RelayAuth.Device;
  return [d.Username, d.Password];
}
const str = s => { const b = Buffer.from(s, 'utf8'); return Buffer.concat([Buffer.from([b.length >> 8, b.length & 255]), b]); };
const remaining = n => { const out = []; do { let b = n % 128; n = Math.floor(n / 128); if (n) b |= 128; out.push(b); } while (n); return Buffer.from(out); };
const packet = (first, body) => Buffer.concat([Buffer.from([first]), remaining(body.length), body]);

/** Connects as a radio; resolves to { publish(topic, buf), subscribe(filter), messages: [{topic, payload}], close() }. */
export async function connect() {
  const [host, port] = (process.env.RADIO_HOST ?? '127.0.0.1:1883').split(':');
  if (!['127.0.0.1', 'localhost'].includes(host)) throw new Error(`RADIO_HOST ${host} is not loopback: the fake radio only talks to a local test relay.`);
  const [user, pass] = login();
  const socket = net.connect(Number(port ?? 1883), host);
  const messages = []; let pending = Buffer.alloc(0), connacked;
  const acked = new Promise((resolve, reject) => { connacked = { resolve, reject }; });
  socket.on('error', e => connacked.reject(e));
  socket.on('data', chunk => {
    pending = Buffer.concat([pending, chunk]);
    for (;;) {
      if (pending.length < 2) return;
      let i = 1, len = 0, mul = 1, b;
      do { if (i >= pending.length) return; b = pending[i++]; len += (b & 127) * mul; mul *= 128; } while (b & 128);
      if (pending.length < i + len) return;
      const type = pending[0] >> 4, flags = pending[0] & 15, body = pending.subarray(i, i + len);
      pending = pending.subarray(i + len);
      if (type === 2) body[1] === 0 ? connacked.resolve() : connacked.reject(new Error('CONNACK refused: ' + body[1]));
      if (type === 3) {
        const tl = body.readUInt16BE(0), topic = body.subarray(2, 2 + tl).toString('utf8'); let at = 2 + tl;
        if ((flags >> 1) & 3) { const pid = body.readUInt16BE(at); at += 2; socket.write(packet(0x40, Buffer.from([pid >> 8, pid & 255]))); }
        messages.push({ topic, payload: Buffer.from(body.subarray(at)) });
      }
    }
  });
  const flagsByte = 0xc2; // user name, password, clean session
  socket.write(packet(0x10, Buffer.concat([str('MQTT'), Buffer.from([4, flagsByte, 0, 0]), str('regression-keyless-' + Math.random().toString(16).slice(2, 10)), str(user), str(pass)])));
  await acked;
  return {
    messages,
    publish: (topic, payload) => new Promise(r => socket.write(packet(0x30, Buffer.concat([str(topic), payload])), r)),
    subscribe: filter => new Promise(r => socket.write(packet(0x82, Buffer.concat([Buffer.from([0, 1]), str(filter), Buffer.from([0])])), r)),
    close: () => socket.destroy(),
  };
}

/** Publishes one keyless text as a gateway would: form 'encrypted' (encryption on) or 'decoded' (encryption off). */
export async function sendKeyless({ channel, from, text, form }) {
  const radio = await connect();
  await radio.publish(`msh/US/2/e/${channel}/!${from.toString(16).padStart(8, '0')}`, envelope({ channel, from, text, form }));
  await new Promise(r => setTimeout(r, 300));
  radio.close();
}

/** A radio that has subscribed to the channels' topics (as a gateway is): `heard()` returns the envelopes seen so far, parsed. */
export async function listen() {
  const radio = await connect();
  await radio.subscribe('msh/US/2/e/#');
  return { heard: () => radio.messages.map(m => ({ topic: m.topic, ...parseEnvelope(m.payload) })), close: () => radio.close() };
}
