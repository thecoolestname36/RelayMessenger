# Relay history: opt-in storage, lazy loading and trusted users

> **Replaced in part by [conversation-modes-plan.md](conversation-modes-plan.md) §6, §7** (built 2026-12-23): leases, keeps and approved users are gone; an admin approves history per conversation, and only a store holds it.

> **Server side superseded by `docs/relay-services-plan.md` (2026-12-15):** storage, leases, approvals and admin moved from the relay to Relay Services (REST, `access.json`, `history.json`); `relay/req` is gone.

Status: **Phases 1 and 2 (2a, 2b, 2c) built** (uncommitted). Parked: history password, passkeys for admins. Replaces the 24-hour "catch up on connect" described in `architecture.md`.

> **Partly replaced by `docs/history-sync-plan.md` (built 2026-12-10):** the loading model (§2 "Loading" and "Missed activity", §5.6 map fetches) and the ops `history.summary`, `history.fetch` and `history.watch`, which no longer exist. The relay now answers `history.set` and `history.stream`. Storage, leases, admin, the identity check and radio safety below still stand; read mentions of fetch, summary, watch and "lazy loading" below as the old design.

## 1. Goals

- The relay stores only what someone asked it to keep.
- ~~History loads only when a user opens a conversation (or the map).~~ (Replaced: the relay streams what the device has not received, newest first.)
- Strangers cannot create storage, and cannot push real history out with junk.
- Unchanged ground rules:
  - **Radios never receive old packets.** History goes only to the web session that asked, never through the broker.
  - The relay never decrypts and never holds channel keys.
  - Stored packets live in memory only.

## 2. Decisions

| Topic | Decision |
|---|---|
| What is stored | Only channels an admin keeps, and conversations an approved user has leased |
| Retention | No time limit. One setting, `History:MaxPackets` (default 50,000, about 20 MB), shared fairly |
| When full | Untrusted packets go first; then the biggest conversation's biggest sender, oldest first |
| Lease expiry | None. A lease lasts until withdrawn by its owner or cleared by an admin |
| Stopping storage | When nothing keeps a conversation any more, its stored packets are deleted at once |
| Loading | ~~Lazy: opening a thread fetches that conversation, paged; the map fetches the primary channel~~ **Replaced by `docs/history-sync-plan.md`**: the relay streams the holes the device has not received, newest first; views fetch nothing |
| Missed activity | ~~On connect, a summary gives each conversation an activity dot (not an unread count)~~ **Replaced by `docs/history-sync-plan.md`**: no summary and no dots; the stream brings the missed packets and the thread's unread count shows them |
| Notice | Threads (and the map) show "Stored" when anything keeps that conversation |
| Identity check | Inside the MQTT connect (MQTT 5 enhanced authentication); the result comes back in CONNACK |
| Admins | Public keys in `appsettings.json`; proven by the identity check; Admin section in the Connection tab |
| Users | Admin approves an identity once; approved users lease channels and their own DMs |
| Channels | Admin can keep a channel for everyone, with no user approval |
| State file | `leases.json`: kept channels, approved identities, leases. No log file |
| Reinstall | "Erase and reinstall" withdraws this identity's leases first |
| Client kind | Identify the web client, not radios. Web means our auth method on the WebSocket with no username; everything else is a device |
| Radio rate limit | None: logged-in radios are relayed as they send. The web limit is unchanged |
| Parked | History password (fast follower), passkeys for admins |

## 3. Terms

- **Conversation**: one of two kinds.
  - A **channel**, identified by its name and 1-byte hash. Both are already on the wire, as `ServiceEnvelope.channel_id` and `MeshPacket.channel`.
  - A **DM conversation**: the unordered pair of node numbers on a `…/2/e/PKI/…` packet.
- **Kept channel**: a channel an admin keeps for everyone.
- **Lease**: an approved user's "keep history" on one conversation.
- **Stored**: a conversation that is kept, or has at least one lease.
- **Identity**: the X25519 key pair every web client already has (Settings → Security), with its node number.
- **Approved identity**: a public key the admin approved, recorded with its node number.
- **Admin**: an identity whose public key is listed in server config.
- **Web session**: a connection on the WebSocket endpoint that sends our `relay-x25519` auth method and no username. Every one of our web clients does, because every client has an identity key.
- **Device session**: a radio that logged in with the radio login, on port 1883 or forwarded over the WebSocket by the phone app. Device sessions never receive history and cannot send relay requests. Any other connection is refused (§7).
- **Trusted packet**: a packet delivered by one of:
  - a device session that logged in with the configured radio login;
  - a session that proved an approved or admin identity, when the packet's `from` is that identity's own node.

  Trust grants no extra abilities. It only decides what survives when storage is full: untrusted packets are removed first. Radio packets are trusted because they really were on the mesh. They make up most of a kept channel's real history, and must not be removed as readily as anonymous junk.

## 4. Who can do what

| Who | Channels | DMs | Other |
|---|---|---|---|
| Anonymous web user | Fetch stored channels they name; see "Stored"; ask the admin | Fetch stored DMs they name; ask the admin | Packets they publish are untrusted |
| Approved user | Lease any channel | Lease only DMs that include their own node | Their own packets are trusted; summary includes all stored DMs with their node |
| Admin | Keep / un-keep any channel | (as approved) | Approve, deny, revoke; clear leases; purge |
| Radio (device login) | — | — | Packets are trusted; never receives history, summaries or statuses; cannot send relay requests |

Without the parked password, anyone can still *read* a stored conversation by naming it. Those packets are ciphertext unless the channel uses the public default key. This plan controls what is stored. Who may read it comes with the password follow-up.

## 5. Relay

### 5.1 Storage (`ConversationStore`, replaces the single list in `ReplayBuffer`)

1. **What happens on each publish**, after the ACL, the rate limit and clearing `retain`:
   - The relay reads the topic and envelope fields: `channel_id`, `channel` hash, `from`, `to` and `id`. `EnvelopeReader` gains the extra fields; the payload is never decrypted.
   - If that conversation is not stored, nothing is saved. Live forwarding is unchanged.
   - Duplicates are dropped by `(from, id)`, as today.
   - The trust flag (one bit) is set at this moment, from the delivering session (§3).
2. **When `MaxPackets` is reached**, one packet is removed per new one:
   1. If any untrusted packets exist: the oldest untrusted packet, from the conversation holding the most untrusted packets.
   2. Otherwise: the biggest conversation, then its sender with the most packets, then that sender's oldest packet.

   In practice, a quiet conversation is never trimmed because a busy one is busy, and a flooding sender trims itself first.
3. **When a conversation stops being stored**, its bucket is deleted at once. That happens when its last lease is withdrawn or cleared and it isn't kept, or when an admin purges it.
4. **Removed:** `MaxAge`, `MaxPerNode`.
5. **A restart** empties all buckets, because packets are in memory only. Kept channels, approvals and leases survive in the state file.

### 5.2 State file: `leases.json`

- Readable JSON, rewritten safely (write a temp file, then rename) on every change, and loaded at start-up.
- It sits next to the app, in the content root, and is git-ignored. It holds no secrets: public keys, node numbers, channel names and hashes, labels and timestamps.

```json
{
  "kept": [ { "channel": "LongFast", "hash": 8, "by": "!0a0b0c0d", "at": "2026-12-03T18:00:00Z" } ],
  "approved": [ { "key": "base64…", "label": "Alice", "by": "!0a0b0c0d", "at": "…" } ],
  "leases": [
    { "channel": "Hiking", "hash": 61, "ownerKey": "base64…", "at": "…" },
    { "dm": [ "!a1b2c3d4", "!11223344" ], "ownerKey": "base64…", "at": "…" }
  ]
}
```

No node is stored next to a key: an approved identity's or a lease owner's node is always `crc32(key)` (`KeyText.NodeOf`), computed when shown.

### 5.3 Admins

- `RelayAdmin:AdminKeys` in `appsettings.json` is a list of base64 X25519 public keys. Public keys are not secret, so committed config is fine.
- A lost admin key is handled by editing this list and restarting.

### 5.4 Identity check: inside the MQTT connect

The check runs during CONNECT, using MQTT 5 enhanced authentication, before the relay sends CONNACK:
- server: `ValidatingConnectionEventArgs.ExchangeEnhancedAuthenticationAsync`;
- client: `WithEnhancedAuthentication` plus an `IMqttEnhancedAuthenticationHandler`.

The session is known before it can publish anything, so its first message already carries the right trust. Confirm this API is in the MQTTnet package version in use before building on it.

```
Browser                                      Relay
CONNECT  auth method "relay-x25519"
         data = publicKey              ──▶   (always challenges, approved or not)
                                       ◀──   AUTH  ephemeralKey ‖ nonce
AUTH  HMAC-SHA256(X25519(myPrivate, ephemeralKey),
          label ‖ nonce ‖ clientId)    ──▶   checks with X25519(ephemeralPrivate, publicKey)
                                       ◀──   CONNACK  user property relay-access = admin | approved | anonymous
```

1. **The relay challenges every key**, approved or not. A correct answer for an approved or admin key gives `approved` or `admin`. Everything else gives `anonymous`: an unknown key, a wrong answer, or another person's key that can't be proved. So nobody can use the relay to look up who is approved or who is an admin.
2. **The check never refuses a connection.** If the check goes wrong, the session is just `anonymous`.
   - **The node number is the key's, never a claim.** As Meshtastic firmware 2.8 numbers nodes, node = `crc32(public key)` (`MeshNodeNumber.FromPublicKey`). The web client takes its node number from its key, and the hello carries only the key; the relay derives the session's node from the key it verified. So nobody can prove their own key while claiming someone else's node (their DMs, their trusted packets), and restoring a saved private key restores the node number too. A key whose number is reserved (0 to 3, broadcast) is anonymous; the client never makes or accepts one.
3. **The session remembers the result until it disconnects.** The one-time key is discarded.
4. **If the client's identity changes** (regenerate, restore, new key), the client reconnects to prove the new one.
5. **Crypto:** BouncyCastle, as `MeshCrypto` already uses, so it works the same in the browser. The cost is one X25519 operation and one round trip per connect.

### 5.5 Relay requests (control messages, outside `msh/`)

- **Requests:**
  - Web sessions publish requests to `relay/req`. The relay handles them in the publish interceptor and **never forwards them**.
  - Requests from device sessions are refused.
  - Subscribing to anything under `relay/` is refused.
- **Answers** are put straight into the asking session with `TryEnqueueApplicationMessage`, as the replay dispatcher does today.
- **Format:** small JSON objects with an `op` and a request `id`; replies echo the `id`. This is relay control, not mesh data. The protobuf-only rule applies to `msh/`, which these never touch.
- **History packets** are delivered on their original `msh/` topic, flagged as replay with `relay-time`, exactly as catch-up delivers them today. The client's existing receive path handles them.

| Op | Who | Does |
|---|---|---|
| `history.summary { conversations, cursors }` | any | Per conversation: `stored`, `kept`, `mine`, `newer` (count after the cursor), `newestMs`. For an approved session it also includes every stored DM with its own node, so DMs from someone new still get a dot |
| `history.fetch { conversation, since?, before?, limit }` | any | Newest-first pages (limit ≤ 200), ending with `history.page { more, oldestMs }`. One fetch in flight per session |
| `history.watch { conversation \| null }` | any | Pushes `history.status` when that one conversation's stored state changes |
| `lease.add` / `lease.remove` / `lease.remove-all` | approved | DM leases must include the user's own node |
| `access.request { conversation }` | anonymous identity | Asks the admin; at most one pending per identity |
| `admin.list` | admin | Requests, kept channels, approved identities, leases, packets per conversation |
| `admin.approve` / `admin.deny` / `admin.revoke` | admin | Approve or deny a request (approving also creates the requested lease); revoking also clears that identity's leases |
| `admin.keep` / `admin.unkeep` | admin | Keep a channel, or stop keeping it |
| `admin.clear-lease` / `admin.purge` | admin | Clear one or all leases; purge one conversation or everything |

### 5.6 Abuse limits (fixed in code, not settings)

- **Relay requests** have their own per-connection rate limit.
- **Access requests:** kept in memory only (lost on restart; users ask again), one pending per identity (a new one replaces it), at most `History:MaxAccessRequests` waiting (optional setting, default 100; then `busy`), and the admin can clear them all. No per-IP limit: the relay must work with or without a proxy in front of it, so it never relies on a proxy's headers.
- **Leases:** a high safeguard of 500 per approved identity, there only to catch client bugs.
- ~~**Map fetches** stop after 2,000 packets.~~ **Replaced by `docs/history-sync-plan.md`**: there are no map fetches; a stream is limited by the per-connection guard (3 x what the relay stores for the set + 100 per request, then 0x97).
- **Publish rate limits:**
  - Device sessions get none. Logged-in radios are relayed exactly as they send. The `RateLimit:Device` rule is removed; LoRa airtime already limits a real radio to far less.
  - Web sessions keep their limit (1 per second, burst 3).

### 5.7 Removed

- **The catch-up on connect:**
  - the CONNECT properties `replay-seconds` and `replay-since-ms`;
  - `ReplayDispatcher.OnConnecting`;
  - the replay-complete topic, replaced by `history.page`.
- **What stays:** the dispatcher's queue and stall protection, reused for fetches.

## 6. Client

1. **Connect:**
   - The identity check is part of the connect itself (§5.4).
   - The Connection tab shows **Relay access: Anonymous / Approved / Admin**, read from CONNACK.
   - The Admin section's data (requests, leases, storage) loads only when that section is opened.
   - The client sends `history.summary` with all its channels, its known DM peers and its per-conversation cursors.
2. **Cursors:** one sync cursor per conversation, saved in localStorage. Today there is one cursor, in memory only.
3. **Conversation list:** shows an activity dot where the relay has stored packets newer than this device's cursor. The dot clears when the thread is opened. It means "activity", not "unread", because the relay can't tell text from position or telemetry packets.
4. **Opening a thread:**
   - sends `history.watch`, then a fetch since the cursor (newest page first);
   - shows **Load earlier** at the top when there's more;
   - shows the storage state as a cloud icon in the thread header's settings pill (channels: cloud, location pin, gear; DMs: cloud, gear). The pill opens the conversation's settings (the channel editor, or a DM settings page), whose History section has two independent controls (design and states in [history-switch-plan.md](history-switch-plan.md)):
     - **Load history**: a per-device switch, on unless turned off, with no approval and no relay call. Off means this device fetches nothing for that conversation; turning it back on sets a new starting point, so older history is never loaded. Anyone can load stored history.
     - **Keeper**: a bookmark button that asks the relay to store the conversation (the lease or access request below). Changes only when tapped, never automatic; yellow outline = not a keeper, green filled = keeper, dimmed while waiting for approval or offline.
     - The status line shows the stored state ("Stored · kept by the relay admin", "Stored", "Stored · by another user", "Not stored on the relay", "Waiting for relay admin approval", "Not approved by the relay admin"). The cloud icon follows the load switch: green filled = stored and loading, green hollow = stored and loading turned off, grey slashed = not stored or unknown.

   The warning (always shown in the History section, and in the keep confirm) reads: *(Now only the conversation's members can download its history from the server; messages stay encrypted, but the server sees who sent them and when.)* Default-key channels (e.g. LongFast) get the plainer wording: *anyone can read them*.
5. **Map:**
   - shows pins and markers only from the **primary channel**. `NodeService` records which channel each position and waypoint came from.
   - Opening the map fetches the primary channel (up to 2,000 packets).
   - The map shows the same cloud icon per channel in its Layers panel, and fetches only channels with loading on.
6. **Connection → History** (`Views/HistorySection.razor`, between "Set up a radio" and Admin; it was the Settings → History accordion, `HistorySettings`, until it moved):
   - The catch-up window setting is removed.
   - The group becomes a list of this identity's leases, with **Withdraw all**, and explains the load switch and the Keeper button.
7. **Settings → Security:** private key reveal, copy and paste (§8).
8. **Admin section** (Connection tab, admins only; non-admins see nothing):
   - **Requests**, with a key check (§9);
   - **Kept channels**: add from my channels or from channels the relay has seen; remove;
   - **Approved users**: revoke;
   - **Leases**: clear one or all;
   - **Storage**: packets used of `MaxPackets`, per conversation;
   - **Purge**.
9. **Erase and reinstall:**
   - reminds the user to copy their private key first;
   - sends `lease.remove-all` and waits up to 5 s;
   - if the relay can't be reached, says the leases stay until an admin clears them.

## 7. Radio safety

- **The relay identifies the web client, not radios.** Classification happens in `ValidatingConnection`, before CONNACK:

  | Connection | Result |
  |---|---|
  | WebSocket, our `relay-x25519` auth method, no username | Web: access is admin, approved or anonymous |
  | WebSocket, radio username and password | Device (phone-forwarded radio); any auth method is ignored, so it can never become admin or approved |
  | Raw TCP port 1883, radio username and password | Device |
  | Anything else: no username and no method, an unknown method, or a wrong login | **Refused** ("bad authentication method" or "bad username or password") |

  - Radios never send our auth method, so they connect only with the radio login.
  - Generic MQTT tools and scanners are refused outright. Debugging tools, the seeder script and integration tests use our method or the dev radio login.
  - This is not access control. Anyone can send our method with a random key and connect as anonymous web, which any browser already can.
- **Radio safety no longer depends on classification alone.** History is only sent in answer to an explicit `history.fetch` on `relay/req`, which Meshtastic firmware and apps never send, and nothing is sent on connect. Classification is a second layer.
- **The radio login.** With no login configured, no radio can connect at all, so a missing login can't let anyone in as a device. The start-up check outside Development can become a clear warning ("no radio login: radios cannot connect") instead of refusing to start. Trust for radio packets still rests on the login staying secret.
- **Device sessions are refused** for:
  - every `relay/` publish;
  - every `relay/` subscription;
  - any history delivery.
- **History packets** go only into the session that asked; they are never published through the broker. `retain` stays cleared on every publish.
- **New tests:**
  - `RadioSafety_DeviceCannotSendRelayRequests`
  - `RadioSafety_DeviceNeverReceivesStreamedHistory` (was `..FetchedHistory`): a device subscribed to `msh/#` sees nothing while a web session streams.
  - `RadioSafety_RelayRequestsAreNeverForwarded`
  - `Connect_WithoutMethodOrLogin_IsRefused`: a WebSocket connection with no username and no auth method is refused, as is one with an unknown method.
  - `RadioSafety_UsernameWithAuthMethodIsADevice`: a CONNECT with a username can never become a web session.
- Existing `RadioSafety_*` tests are adapted from catch-up to fetch.

## 8. Keys and the node database (Phase 2b)

Keeping a key is the user's responsibility, as in the Meshtastic apps. The client mirrors the Android app's node database.

**Node database** (saved in localStorage, survives reloads; capped at 2,000 node records, longest-unheard dropped first): names, hardware, role, last heard, positions, the key with the relay time it was first seen, a mismatching offered key (and its time), and a removal time. Removal times are kept apart from that cap (up to 20,000, oldest dropped first), because dropping one would let replayed history bring the removed node back.

**Key rule** (Android's "first key wins", with "first" measured by the relay's clock, `relay-time-ms`, which clients cannot forge and which live and stored packets share):

> A node's key is the earliest key the relay saw for it since you last removed that node. Any other key is a mismatch.
>
> Removing a node forgets everything the relay saw for it before now.

- Arrival order does not matter: an incoming key is compared by relay time with the saved key's time. An earlier different key becomes the key and the later one is the offered (mismatching) key; a later different key is the offered key.
- A mismatch shows Android's warning ("Public key mismatch": *The public key does not match the recorded key. You may remove the node and let it exchange keys again, but this may indicate a more serious security problem. Contact the user through another trusted channel, to determine if the key change was due to a factory reset or other intentional action.*) in node details, a ⚠ in the Nodes list and in the DM thread header. DMs keep using the recorded key.
- **Remove node** records a removal time; anything the relay saw for that node at or before it is ignored for the node database (key, name, position, last heard). The node returns only from newer packets ("until your node receives data from it again"). The removal time stays on the record.
- **Firmware 2.8 renumbering** (Android's same-key reconciliation, `ReceivedUserReducer`): a 2.8 radio's number is `crc32(public key)`, so an upgraded radio comes back under a new number with the same key. When a key is held at its own `crc32` number, other numbers announcing that key are old numbers of the same device: their records go and their other replayed packets are ignored, so the radio shows once. Arrival order does not matter (the old number's NodeInfo is ignored whether it comes before or after). As in Android this is in memory only, never a durable deletion (a key in a NodeInfo is an unauthenticated hint): history rebuilds it each session, an old number holding a different key is never touched, a different key nobody else holds takes the number back, and removing the new-number node lets the old one return. Two non-canonical numbers with the same key both stay (direction unknown). DMs in history from the old number still decrypt with the key it announced (`NodeService.GetSenderKey`); that key alone is saved (`RetiredKey`), so they decrypt after a reload even before the old NodeInfo replays (found by the regression run, `RelayMessenger.RegressionTests` RL.1). Whether the number is hidden stays in memory.
- **Clean node database** (Android): remove nodes last heard more than N days ago (at least 7) and/or only unknown nodes (no name). **Reset node database** = remove every node. Chat is never touched.
- **Request user info** (Android's "User Info" on node details): sends our NodeInfo to that node asking for a reply, so a removed node's current key arrives live straight away.
- With relay-time ordering a spoofed NodeInfo can never beat the real key once its earlier announcement has been seen (nobody can get a packet stamped earlier than now).

**Private key** (Settings → Security): hidden until revealed, with Copy, and editable (paste a key to use it, as the Meshtastic app allows). The public key is derived from it and the node number stays; the client reconnects (the relay sees the new key) and announces itself again. Warnings: anyone holding it can read your DMs and act as you on the relay; others who knew your old key will see a key mismatch. No backup file, no passphrase.

A radio's relay trust comes from the radio login, not its key: a reset radio needs no relay admin action.

## 9. Admin flow, as stories

**Setup.** The operator copies their public key from Settings → Security into `RelayAdmin:AdminKeys` and restarts the relay. On their next connect, the identity check marks them admin, and the Admin section appears at the bottom of the Connection tab.

**Keeping the primary channel.** Admin → Kept channels → Add → picks LongFast from their own channels. Everyone on LongFast now sees "Stored · kept by the relay admin", and history for LongFast builds from now on.

**A new user asks.** Alice opens her private "Hiking" channel and taps the Keeper bookmark. She isn't approved, so the app sends an access request, and her button shows "Waiting for relay admin approval". The admin sees a badge on the Connection tab:

> Alice · !a1b2c3d4 · key …X7Qp · wants history for **Hiking**
> ✓ Matches the key you already have for Alice
> [Approve Alice] [Keep Hiking for everyone] [Deny]

- **Approve Alice:**
  - Alice becomes approved, and her Hiking lease is created.
  - She sees "Stored" right away if she's online.
  - She can now lease other channels and her own DMs without asking again.
- **Keep Hiking for everyone:** Hiking becomes a kept channel. Alice is not approved. Her status line shows "kept by the relay admin".
- **Deny:** the request is removed, and Alice sees "Not approved by the relay admin".

If the admin has never exchanged DMs with Alice, the line reads "No key on record for Alice". The admin should confirm the last characters of her key with her (in person, or by a DM on the mesh) before approving.

**A user loses their phone.** Bob gets a new identity, and his request shows "⚠ Different key from the one you have for Bob". The admin checks with Bob, approves the new key, then Approved users → old Bob → Revoke, which also clears the old key's leases. If Bob had kept a copy of his private key and pasted it back in, nothing would be needed.

**Someone floods LongFast with junk.** Their packets are untrusted, so they're the first removed when storage is full. Real history stays. If needed, the admin can see it under Storage and purge LongFast.

## 10. Phases

**Phase 1: kept channels and lazy history.** Usable by everyone, managed by admins.

- **Relay:**
  - `ConversationStore`, with `MaxPackets` and trusted-first removal (trusted means a radio or an admin session in this phase);
  - the state file, with kept channels only;
  - admin keys and the identity check inside CONNECT;
  - `relay/` requests: `history.summary`, `history.fetch`, `history.watch`, `admin.keep`, `admin.unkeep`, `admin.purge`, `admin.list`;
  - removal of the catch-up on connect;
  - the flipped client classification (our auth method, or the radio login, or refused), and no rate limit for radios;
  - radio-safety tests.
- **Client:**
  - the identity check in the connect (enhanced authentication handler);
  - per-conversation cursors;
  - activity dots;
  - lazy thread loading with Load earlier;
  - the storage notice;
  - the map limited to the primary channel;
  - the Admin section (kept channels, storage, purge);
  - Connection → History reduced to the notice.

**Phase 2a: approved users and leases.**

- **Relay:** access requests (§5.6 limits); approve, deny, revoke, clear lease(s), clear requests; leases for channels and own DMs; DM storage; the summary includes every stored DM with an approved user's own node; trust for approved identities; approve/revoke disconnect that identity's sessions so they reconnect with the new access.
- **Client:** the load switch and Keeper button and their states (channel editor and DM settings page); Admin requests (with the key check), approved users, leases, clear requests; Connection → History lease list with Withdraw all; withdrawing leases before Erase and reinstall.

**Phase 2b: node database and keys** (§8): the saved node database with the relay-time key rule, mismatch warning, Remove node, Clean / Reset node database, Request user info; private key reveal / copy / paste.

**Phase 2c: hosting without a proxy** (§14): Kestrel's standard endpoint configuration replaces our `Listeners` settings, so TLS (PEM certificates, reload on renewal) is Kestrel's own. Nothing depends on a proxy or its headers.

**Later:** the history password (who may read); passkeys for admins.

## 11. Risks and open points

- **The channel hash is one byte.** A different channel with the same name and a matching hash (1 in 256) would also be stored. That's harmless, because its packets are encrypted with a key nobody here has.
- **Legitimate anonymous users' packets** go first under storage pressure. Nothing is removed until storage is full.
- **Identity keys live in localStorage.** Anything that can read the page's storage can take them. The page loads no third-party script (the map's styles, tiles and glyphs come from OpenFreeMap as data).
- **Pending access requests** are lost on a relay restart. The user asks again.
- **`leases.json` on the server** has to survive deploys (it isn't in the build output) and should be backed up with the server.
- **Activity dots** can't tell chat from position or telemetry traffic.

## 12. Phase 1 build contract (for the people and agents building it)

### Already done (shared, do not change without the lead)

- `RelayMessenger.Shared/RelayProtocol.cs`: `AuthMethod` (`relay-x25519`), `AccessProperty` (`relay-access`), `RequestTopic` (`relay/req`), `ResponseTopic` (`relay/resp`), `MaxFetchLimit` (2000), `ThreadPageSize` (100), `MaxSummaryConversations` (200), `MaxRequestBytes` (16 KiB). The old catch-up constants (`ReplayRequestProperty`, `ReplaySinceProperty`, `ReplayBeginTopic`, `ReplayCountProperty`, `ReplayCompleteTopic`) stay until wave 2 removes their last users; `ServerTimeProperty`, `RelayTimeProperty`, `ReplayFlagProperty` and the rate properties stay for good.
- `RelayMessenger.Shared/ConversationId.cs`: `ConversationId.Channel(name, hash)`, `ConversationId.Direct(a, b)`, text form `ch:{hash}:{name}` / `dm:{lo hex8}:{hi hex8}`, `TryParse`.
- `RelayMessenger.Shared/RelayMessages.cs`: `RelayOps`, `RelayErrors`, `RelayAccess`, `RelayRequest`, `RelayResponse`, `ConversationStatus`, `AdminOverview`, `KeptChannelInfo`, `ConversationUsage`, `RelayJson`.
- `RelayMessenger.Shared/RelayIdentityProof.cs`: `CreateHello`, `TryParseHello`, `CreateChallenge`, `Answer`, `Verify` (BouncyCastle only).
- `RelayMessenger.Shared/RelayAuthHandler.cs`: the client side of the check. `RelayAuthHandler.Apply(builder, privateKey, publicKey, clientId)` sets the client id, method, hello and handler on an `MqttClientOptionsBuilder`. The web client and the relay's tests both use it. (Shared now references BouncyCastle 2.5.1 and MQTTnet 5.2.0.1603.)

### Wire rules

- **CONNECT** (web client): MQTT 5, auth method `relay-x25519`, auth data = `RelayIdentityProof.CreateHello(publicKey)` (the key alone; the node is derived from it, see 5.4), no username. The relay always answers with one AUTH carrying `CreateChallenge().Challenge`; the client answers with one AUTH carrying `Answer(privateKey, challenge, clientId)`; the relay checks with `Verify`. CONNACK is always Success for this method and carries `relay-access` (`admin` | `approved` | `anonymous`) and `server-time-ms`. Phase 1 has no approved list, so the result is `admin` or `anonymous`.
- **Who may connect**: see §7. Wrong or missing radio login, unknown method, or neither method nor login: refused.
- **Requests**: JSON `RelayRequest` published by a web session to `relay/req` (QoS 0). The relay handles it in its publish interceptor and never forwards it (`ProcessPublish = false`). Device sessions publishing there are refused (dropped and logged). Answers: JSON `RelayResponse` on `relay/resp`, put straight into the asking session (`MqttSessionStatus.TryEnqueueApplicationMessage`), never published.
- **Fetch delivery**: the page's packets are delivered into the session first, oldest first, on their original `msh/` topics, with user properties `relay-time-ms` and `relay-replay` = 1, paced to the session queue like the old replay. Then the `history.fetch` answer. Session order guarantees the client has every packet when it reads the answer.
- **Trust** (set when a packet is stored): trusted when the delivering session is a device (it passed the radio login) or a web session with `relay-access` = `admin` or `approved` whose node (derived from its key, see 5.4) equals the packet's `from`. Everything else is untrusted.
- **Which conversations are stored in Phase 1**: channels in the kept list only. DMs are never stored in Phase 1 (their status is "not stored").

### Client semantics

- **Seen time** (persisted per conversation in localStorage): the newest relay time the user has seen in a thread. `history.summary` sends it; `Newer > 0` means an activity dot.
- **Loaded range** (in memory, per page load): the oldest and newest relay time loaded for each conversation. Opening a thread the first time fetches the newest page (`limit` 100, no `since`). Opening it again in the same page load fetches only `since` = newest loaded (the gap after a disconnect). "Load earlier" fetches `before` = oldest loaded. Chat is kept in memory only, as today.
- **Map**: opening the map fetches the primary channel (`limit` 2000) once per page load, and shows pins and markers from the primary channel only.

### Server pieces (wave 1: S1 and S2 in parallel; wave 2: S3)

**S1, storage** (new files only; does not wire anything):
- `RelayMessenger.Server/HistoryOptions.cs`: `HistoryOptions { const SectionName = "History"; int MaxPackets = 50_000; string StateFile = "leases.json"; }`.
- `RelayMessenger.Server/RelayStateStore.cs`: loads and saves `leases.json` (Phase 1: `kept` only, in the JSON shape of §5.2). Atomic save (temp file + rename). Missing file = empty. Corrupt file: log, rename it to `leases.json.bad`, start empty. Thread safe.
- `RelayMessenger.Server/ConversationStore.cs`: replaces `ReplayBuffer` (which stays in place until S3 removes it).
  - `bool Add(string topic, byte[] payload, bool trusted, DateTime? receivedUtc = null)`: reads the envelope (no decryption) into a `ConversationId`, `from` and `id`; stores only if that conversation is stored; drops duplicates by `(from, id)`; applies the §5.1 removal order when over `MaxPackets`.
  - `static bool TryReadEnvelope(string topic, ReadOnlySpan<byte> payload, out ConversationId conversation, out uint from, out uint id)`: channel = (`channel_id`, `(byte)packet.channel`); a `…/2/e/PKI/…` topic, or `channel_id` = `PKI`, with `to` not broadcast = `Direct(from, to)`.
  - `IReadOnlyList<StoredPacket> Fetch(ConversationId id, DateTime? sinceUtc, DateTime? beforeUtc, int limit, out bool more)`: the newest `limit` matching packets, returned oldest first; `more` when older matching packets remain.
  - `ConversationStatus Status(ConversationId id, DateTime? seenUtc)` (`Newer` capped at 999).
  - `bool Keep(ConversationId channel, string byNode)`, `bool Unkeep(ConversationId channel)` (deletes its packets), `int Purge(ConversationId? id)` (null = all), `AdminOverview Overview()`, `event Action<ConversationId>? StatusChanged`, `DateTime NowUtc` (TimeProvider, as `ReplayBuffer`).
  - `StoredPacket(string Topic, byte[] Payload, DateTime ReceivedUtc, uint From, uint Id, ConversationId Conversation, bool Trusted)`.
- Tests in `RelayMessenger.Server.UnitTests/ConversationStoreTests.cs` and `RelayStateStoreTests.cs`.

**S2, connections and identity** (owns `ClientKind.cs`, `RelayGuards.cs`, `RelayOptions.cs`, `PublishRateLimiter.cs`, `Program.cs`, `appsettings*.json`):
- `RelayAdminOptions { const SectionName = "RelayAdmin"; string[] AdminKeys = []; }` (base64 public keys).
- `RelayIdentity(byte[] PublicKey, uint Node, string Access)` kept in the session items; `RelayIdentities.Get(IDictionary? sessionItems)`.
- `static bool RelayIdentities.IsTrustedSource(IDictionary? sessionItems, uint from)`: the trust rule above.
- Classification and identity check in `ValidatingConnection` per §7 and the wire rules; CONNACK `relay-access`.
- No publish rate limit for devices (the `Device` rule goes); web limit unchanged.
- Start-up: a warning instead of the exception when no radio login is configured.
- A test helper other tests reuse: `RelayMessenger.Server.UnitTests/TestRelayClients.cs` that connects an MQTTnet client the way the web client does (identity check included) and one that connects as a radio.
- Updates existing server tests that connect "web" clients so they keep passing under the new rules.

**S3, requests and wiring** (wave 2): `relay/req` handling, fetch delivery (from `ReplayDispatcher`'s pacing), `history.summary`, `history.watch` + status pushes, admin ops, trust flag on store, `TopicAcl` (web may publish `relay/req`; nobody may subscribe to `relay/`), DI and `History` settings, removal of `ReplayBuffer`, the connect-time catch-up and the old constants, `.gitignore` for `leases.json`, radio-safety tests.

### Client pieces (wave 1: C1; wave 2: C2)

**C1, transport and history service**:
- `MqttService`: the identity check in the connect (MQTT 5 enhanced authentication with `relay-x25519`); reads `relay-access`; removes the catch-up (`replay-seconds`, cursor, `IsCatchingUp`, `ReplayStarted`, `ReplayCompleted`, `HistoryWindow`); exposes `string RelayAccess`, `Task SendRelayRequestAsync(RelayRequest, CancellationToken)` and `event Action<RelayResponse> RelayResponseReceived`.
- New `RelayHistoryService` (scoped): request/answer matching by id (timeout), summary on every connect, seen times in localStorage, loaded ranges, `OpenAsync` / `LoadEarlierAsync` / `CloseAsync` / `LoadMapAsync`, `GetStatus`, `HasActivity`, `IsAdmin`, admin calls, `OnChanged`, and `ConversationIdFor(ConversationKey)` (channel hash from `MeshCrypto.ChannelHash`).
- `MessageRouterService` and friends: no catch-up window (keep chat for the page load, capped as today); never answer a NODEINFO request carried by a replayed packet.
- Removes `ReplayPreference` and the hours setting (Connection → History becomes a short notice; C2 polishes it).

**C2, UI** (wave 2): thread lazy loading, Load earlier, the storage notice, activity dots, map (primary channel only, fetch on open, notice), Connection tab access line and Admin section (kept channels from my channels, storage usage, purge), Connection → History text.

### Phase 1 notes (as built)

- Relay times are whole, unique milliseconds (`ConversationStore.NextStamp`): clients compare and page with strict before/after on the millisecond values they see, so a sub-millisecond remainder made the newest packet always look "newer" than the seen time saved from it.
- Relay request/answer JSON uses source-generated metadata (`RelayJsonContext`), so it works in the trimmed Release build of the web client.
- A page is 100 *packets*, not 100 chat messages: node info, positions and telemetry on the channel take part of each page.
- Verified end to end against a local relay in headless Chromium (Debug and trimmed Release builds): the identity check over the real WebSocket, admin keep from the Connection tab, radio packets stored, activity dot, lazy thread page, Load earlier, seen time surviving a reload, map storage line.

## 13. Phase 2a build contract

### Already done (shared)

`RelayMessages.cs` now has: ops `lease.add`, `lease.remove`, `lease.remove-all`, `lease.list`, `access.request`, `admin.approve`, `admin.deny`, `admin.revoke`, `admin.clear-lease`, `admin.clear-requests`; request fields `Key` (base64 public key) and `Label`; response field `Leases`; `ConversationStatus` optional `Mine` and `Request` (`RelayRequestStates.Pending` / `Denied`); `AdminOverview` optional `Requests` (`AccessRequestInfo`), `Approved` (`ApprovedInfo`), `Leases` (`LeaseInfo`).

### Rules

- **Stored** = kept, or at least one lease. DMs are stored only through leases.
- **Who may lease**: a session whose identity was proven and is approved or admin, checked against the approved list at the time of the request (not only the cached CONNACK result). A DM lease must include the session's own node (its key's). Safeguard: 500 leases per identity.
- **Requests**: only a session whose identity was *proven* (the challenge answered) but is not approved. `RelayIdentity` needs to record "proven" separately from access. Pending and denied states are in memory; denied is remembered (until restart, or until a new request) so the requester sees it. Status answers to that identity carry `Request`.
- **Approve**: adds `{key, node, label, by, at}` to `approved` in `leases.json`, creates the requested lease, removes the request, and disconnects that key's open sessions (they reconnect with `approved`). **Revoke**: removes the approval and all its leases (purging conversations nothing else keeps) and disconnects its sessions. **Deny**: marks the request denied.
- **Leases in `leases.json`**: `{ "channel", "hash" }` or `{ "dm": ["!a", "!b"] }`, plus `"ownerKey"` (base64) and `"at"`. Lease owner = the key; its node is derived from it.
- **Status** answers and pushes are per asking identity (`Mine`, `Request`); pushes go to sessions watching that conversation when its stored state or that identity's lease/request changes.
- **Summary** for an approved or admin session also returns every stored DM conversation that includes its own node (so a first DM from someone new still gets a dot).
- **Admin list** fills `Requests`, `Approved` (with lease counts) and `Leases`.

### Pieces (run in parallel)

- **R (relay)**: `RelayStateStore` (approved, leases), `ConversationStore` (stored = kept or leased; per-identity status), `RelayIdentity`/`RelayGuards` (proven flag, approved lookup), `RelayRequestHandler` (the new ops), tests incl. radio safety still passing.
- **C (client, leases)**: `RelayHistoryService` (lease, request and admin calls; status with Mine/Request), thread toggle, Admin section additions with the key check, Connection → History lease list, Erase and reinstall withdrawal.
- **K (client, keys)**: Settings → Security private key, Settings → Node database (Clean / Reset), the history-key rule in `NodeService` / `MessageRouterService`.

## 14. Hosting without a proxy (Phase 2c)

- Use the built-in hosting platform, no TLS code of our own. Our `Listeners` settings (`ListenerOptions`, `ListenerBinding`) are removed in favour of Kestrel's standard `Kestrel:Endpoints` configuration: `Url` (`http://…` or `https://…`) and, for HTTPS, `Certificate: { Path, KeyPath }` (PEM, e.g. certbot's `fullchain.pem` / `privkey.pem`). Kestrel reloads renewed certificate files itself (`CertificatePathWatcher`).
- The web endpoint (HTTP + `/msh`) is any endpoint the operator configures. The radio endpoint is the named endpoint `Radio`; our code only adds "speak MQTT here" through Kestrel's named-endpoint hook (`KestrelConfigurationLoader.Endpoint("Radio", …)`). No `Radio` endpoint = no raw radio listener.
- Radio TLS: if an `https` URL plus a certificate on `Radio` gives MQTT over TLS with no code of our own, it is supported; otherwise radios use plain TCP (1883) and that is a documented limitation.
- The relay never relies on a proxy or its headers. Behind a proxy it works as today (web endpoint on `http://localhost:5000`).
- Start-up logs each endpoint (scheme, address, port, radio or web) and warns when a web endpoint is reachable from the network over plain HTTP.


### Phase 2 notes (as built)

- `admin.keep` resolves pending requests for that channel; `History:MaxAccessRequests` (optional, default 100) caps pending requests.
- A summary also reports stored DMs with the asker's own node; the client adds threads for peers it did not know (`RelayHistoryService.DirectConversationsFound` → `ConversationService.EnsureThread`), so a first DM received while away shows up with its dot and history.
- New or handled access requests are pushed to connected admin sessions (`admin.changed` with the pending count); the Admin screen reloads its list, so the badge updates live.
- The admin's key check only knows keys this device has heard; a requester's key arrives with their next NodeInfo (or Request user info from Nodes).
- Kestrel: radio MQTT over TLS works with built-ins only; the `Radio` endpoint callback calls `UseHttps(e.HttpsOptions)` before `UseMqtt()` (Kestrel would otherwise add TLS after the MQTT handler). Certificate files reload on change (`reloadOnChange`). The radio port used for classification is read at start-up.
- Verified end to end in headless Chromium against a local relay (Debug and trimmed Release): request → approve → lease; stored DM read back after a reload (thread created, dot, history); key mismatch → Remove node → history replay does not restore the node → new live key accepted without mismatch; private key paste switches to that key's node number (crc32 of the key) and reconnects; node database saved and reloaded in the Release build.

### Code review fixes (2026-12-03)

- **Node number = crc32(public key)** (firmware 2.8, mirrored from Meshtastic Android, which recognises these "canonical" numbers): the web client derives its node number from its key (`MeshIdentity.FromPrivateKey` computes the public key and the node number, and only the private key and names are saved). The hello is the public key alone and the relay derives the node, so a session can no longer claim another node. Pasting a saved key on a new device or after a reinstall restores the whole identity (key and node), so an approval still matches. `MeshNodeNumber` (Shared).
- **History in the client** (`RelayHistoryService`): a gap is marked loaded only once all its pages arrived (a failed page means the next open asks for the whole gap again); a gap longer than 20 pages keeps the newest part and "Load earlier" continues through the rest. Live packets in the open thread, once its history is loaded on this connection, move its seen time and loaded range (the conversation read from the envelope by `MeshEnvelope.TryRead`, the relay's own rule, now in Shared), so a read thread gets no activity dot and is not fetched again. Opens and closes run one at a time in order, and an open replaced while waiting is skipped. On disconnect, waiting requests fail at once as `not connected` (the thread shows "Couldn't load history … Tap to retry"; the reconnect reopens it and clears that). The map's history is asked on every show, connect and primary change, and fetched only when not loaded yet (a failed attempt, or a channel the relay did not store yet, is tried again).
- A rename no longer reconnects (the relay never sees names). Endpoint URLs are read with Kestrel's own parser (`BindingAddress.Parse`), so a URL without a port uses 80/443 as Kestrel does.
- `Newer` (the activity dot) never counts packets from the asking session's own node (proven identities; the node is the key's), so a thread whose last message is your own shows no dot.
- Sending: as in Meshtastic Android, tapping your message's status icon opens a status dialog; a message that was not sent has Resend (same bubble, new packet id, queued again).
- Node database (#9): removal times no longer count towards the 2,000-record cap (their own cap of 20,000), so a full database cannot forget a removal and let replayed history restore the node. Added Android's firmware 2.8 renumbering reconciliation (§8).
- crc32 node number review: no node is stored or passed beside its key any more. `MeshIdentity` is built from the private key only (`FromPrivateKey`), and the saved identity is the private key and names. The relay's approvals, leases and access requests hold only the key (`KeyText.NodeOf`). Stale "key ‖ node" and "claimed node" wording fixed, and the Regenerate warning now says you become a new node. Legacy loaders removed (map layer `map_layers_hidden` migration, partial location preferences).
