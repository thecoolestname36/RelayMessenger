# No key on any server, and members only

> **Replaced in part by [conversation-modes-plan.md](conversation-modes-plan.md)** (built 2026-12-23): leases, keeps, approved users and the access request; a channel with no key now gets history and notifications.

Status: **built** 2026-12-21 (Phases 0 to 3, on the integration work branch), released as part of v0.2. Written 2026-12-20, made a run book and widened 2026-12-21, against the build before it. Breaking: old web apps, old
stored state and old conversation ids are not kept working (user, 2026-12-21).

This page is written to be run by an **orchestrator on Opus that fans the work out to workers on Sonnet**.

| Part | For | What it is |
|---|---|---|
| 1. Goal | everyone | what is being built and why, in short |
| 2. Spec | everyone | the contract. A worker builds exactly this and decides nothing in it |
| 3. Run book | the orchestrator | phases, gates, how to start and check workers |
| 4. Lanes | one worker each | what a worker owns, does and proves |
| 5. Record | the user | what was decided, measured and left open |

## 1. Goal

Two goals, one release.

1. **Keys live in the web app and nowhere else.** No server holds a key that can open a message: not on disk, not in
   memory. No endpoint accepts one. Notifications are the only reason a server holds a key today (Push keeps channel PSKs
   to tell a text from other packets), so the first half is a new way to notify: **the web app that sends a message says so
   on the packet**, and Push alerts on that statement without reading content.
2. **Only a member is served.** Today a server takes a conversation id as proof (a channel) or a node number (a DM), and a
   node number is a 32-bit hash that a second key can be made to share. After this, History, Access, the hub and Push act
   for a caller only when it is a **member**: it holds the channel's key, or it is one of the DM's two public keys.

**What may be on a server or on the wire:** a server's own keys (VAPID, token and challenge secrets, the identity proof's
one-time keys, TLS), **public** keys of an identity or a channel, and signatures. **Never** a private key of an identity or
a channel, and never a channel's PSK. "Key" below means a public key unless it says private.

A packet from a radio never notifies, and a radio's DM is still filed by node number: known limits, section 5.

## 2. Spec

A worker who finds this section wrong or incomplete **stops and reports**; only the orchestrator changes it.

### 2.1 Names: conversation ids

| Conversation | Id (text) | Longest |
|---|---|---|
| Channel | `ch:{hash}:{keyId}:{name}`. `hash` is Meshtastic's, `xor(name) ^ xor(expanded PSK)`. `keyId` is the channel's public signing key (2.3), 64 lower-case hex | 104 |
| Keyless channel | the same with `keyId` = 64 zeros, which is not a valid key | 104 |
| DM | `dm:{keyLo}:{keyHi}`: the two identity public keys, 64 lower-case hex each, the lower first by ordinal comparison | 132 |

- Two keys with the same node number name no DM (the mesh cannot address it).
- The old DM form by node numbers, `dm:{hex8}:{hex8}`, survives only inside History as the place to file a packet that
  carries no key (2.7). No client names it and no request accepts it.
- The channel name is the exact text of the topic's channel segment (`ServiceEnvelope.channel_id`), not trimmed.

### 2.2 Membership: the one rule

| Conversation | A caller is a member when |
|---|---|
| Channel | it shows a **member certificate** made for its own proven identity key |
| DM | its proven identity key is one of the two keys in the id |
| Keyless channel | never |

- **Member certificate:** an Ed25519 signature by the channel's signing key (2.3) over
  `UTF-8 "relaymessenger/channel-member/v1"` ‖ the member's identity public key (32) ‖ UTF-8 channel name. Standard base64,
  88 characters.
- **No challenge is involved.** The certificate names one identity, and every request already proves which identity is
  asking (the token), so nobody else can use it. The app makes it once per channel and keeps it in memory.
- **A DM needs no certificate and no new cryptography:** each side already proves its own key.
- **Checked in one place:** `MembershipRule` (2.5), which every module reaches through `IMembership`; none repeats it.

### 2.3 The channel's signing key

Every member can derive it; a server sees only the public half; neither half opens a message. All primitives are
BouncyCastle's and standard (HKDF, RFC 5869; Ed25519, RFC 8032); only the labels and the signed fields are ours.

| Item | Definition |
|---|---|
| Seed | `HKDF-SHA256(ikm = expanded PSK, salt = none, info = UTF-8 "relaymessenger/channel-sign/v1")`, 32 bytes |
| Key pair | Ed25519 from that seed (`Org.BouncyCastle.Math.EC.Rfc8032.Ed25519`) |
| Input | the expanded PSK only (16 or 32 bytes), not the channel name. A keyless channel has no key pair |
| Text signature | Ed25519 over `UTF-8 "relaymessenger/channel-text/v1"` ‖ sender's identity public key (32) ‖ packet id (u32 LE) ‖ UTF-8 channel name |
| Member certificate | 2.2 |
| Public channels | the 256 keys "Meshtastic default key with any last byte" give 256 public halves, a constant table. A channel on one is *trusted-only* |

### 2.4 The app headers

MQTT 5 user properties on the publish. The payload is untouched, so `msh/` stays pure Meshtastic. The relay hands them to
service accounts only (2.6). A radio speaks MQTT 3.1.1 and can neither send nor receive one.

| Header | On | Value | Longest |
|---|---|---|---|
| `app-kind` | every text a web app sends on `msh/`: channel text, PKI DM text, a reply, a location share's text, a resend of one | `text` | 16 |
| `app-chan` | channel texts only | the channel's key id (64 hex) | 64 |
| `app-sig` | channel texts only | the text signature, standard base64 | 88 |
| `app-to` | **every** PKI packet a web app sends: text, reply, reaction, acknowledgment, a shared position | the recipient's identity **public** key (64 hex) | 64 |
| `app-link` | a channel's `share` on `web/` (since 2026-12-25, [history-link-plan.md](history-link-plan.md)) | the link's **public** key (64 hex) | 64 |

- No header on a channel's reaction, position, NodeInfo, waypoint or acknowledgment, on anything of a keyless channel, or
  on anything else on `web/` (its topic already names both public keys and the kind).
- A resend carries the same headers: the packet id, the sender and the recipient do not change.

### 2.5 Code contract (made in Phase 0, then frozen)

`RelayMessenger.Shared` (no code here takes a PSK or a private half):

| Type | Members |
|---|---|
| `AppHeaders` | the four names, `KindText`, `Prefix = "app-"`, the longest lengths |
| `ChannelSignature` | `IsValidPublicKey(key)` (`Ed25519.ValidatePublicKeyFull`), `TextMessage(...)`, `MemberMessage(...)` (the bytes signed), `VerifyText(publicKey, senderKey, packetId, channelName, signature)`, `VerifyMember(publicKey, memberKey, channelName, signature)`. Never throws for bad input |
| `ChannelKeyId` | `Length = 64`, `Keyless` (64 zeros), `FromPublicKey(key)`, `IsValid(text)`, `TryGetPublicKey(text, out key)` (false for keyless). `Compute(name, psk)` is gone |
| `ConversationId` (the storage bucket) | gains the key-pair DM form `dm:{keyLo}:{keyHi}` beside the node-pair form: `DirectKeys(keyA, keyB)`, `HasKeys`, `IncludesKey(key)`, `NodeBucket` (the node pair of the two keys). `TryReadHeader` still yields the node pair for a PKI packet |
| `KeyedConversationId` | a channel (`Channel(name, hash, keyId)`, `IsKeyless`, `TryGetChannelKey(out key)`) or a DM by keys (`Direct(keyA, keyB)`, `IncludesKey(key)`, `PeerOf(key)`). `ForChannel(name, psk)` and `Direct(node, node)` are gone; the node-pair text does not parse. `MaxLength = 132` |
| `PublicChannelKeys` | `Contains(publicKey)`: the 256-entry table |
| `ConversationProof` | `(Id, Proof)`: a conversation id and, for a channel, the member certificate (null for a DM). The one shape every request uses |
| History records | `HistorySyncRequest`, `HistoryStatusRequest` and the hub's `Watch` take `ConversationProof[]`; `PageConversation` gains `Proof`; `LeaseBody` gains `Proof`; new `AdminKeepBody(Conversation, MemberKey, Proof)` |
| Access records | `AccessRequestBody` gains `Proof`; `PendingAccessRequest` gains `Proof` |
| Push records | `PushRegistration(Endpoint, P256dh, Auth, ConversationProof[] Channels, AllDirects, string[] MutedDirects)`: no `ChallengeId`, mutes are peer public keys (hex). `PushChannelState(Conversation, Enabled, TrustedOnly)`. `PushAdminOverview(Subscriptions)` |
| Limits | `ServicesLimits.MaxBodyBytes` 64 KB (200 conversations with proofs do not fit 32 KB) |
| Removed | `SealedPsk`, `ChannelKeyProof`, `PushChannelEntry`, `PushLeaseBody`, `PushLeaseStatus`, the routes `PushLeases`, `PushLease`, `PushAdminClearLease`, `ServicesErrors.NotKept`, `ServicesLimits.MaxPushLeasesPerIdentity`, their entries in `ServicesJson` and the route comments |
| Kept | `ServicesErrors.WrongKey` (now: a certificate that does not verify), `Keyless`, `NotReady`, `Busy`, `Forbidden` |

`RelayMessenger.Client/Services/Mesh/ChannelSigner.cs`, one file that uses only BouncyCastle and `Shared`, so a server
**test** project can link it (`<Compile Include="..\RelayMessenger.Client\Services\Mesh\ChannelSigner.cs" Link="..." />`):

| Member | Does |
|---|---|
| `Derive(expandedPsk)` | the key pair; null for an empty PSK |
| `SignText(key, senderKey, packetId, channelName)` | 64 bytes |
| `SignMember(key, memberKey, channelName)` | 64 bytes: the member certificate |
| `ConversationId(name, expandedPsk)` | the channel's `KeyedConversationId`, keyless for an empty PSK. Replaces every `ForChannel` |

The membership rule, in two places so it can be tested before anything else builds:

| Type | Where | Does |
|---|---|---|
| `MembershipRule.IsMember(callerKey, id, proof)` | `Shared` | the rule of 2.2, pure. Channel: the id's key is valid and `VerifyMember` passes. DM: the caller's key is in the id. Keyless or anything malformed: false |
| `IMembership`, `Membership` | `Common/Membership/` | what the modules ask: the rule with a bounded cache of certificates already verified (4,096 entries; a speed-up, never the source of truth). `AddMembership()` registers it once (`TryAdd`); each module's own registration calls it |
| `IKeptConversations` | `Common/History/` | `GetKeptDirectsAsync` takes the caller's public key, not a node number. The `Unkept` event goes: only Push's leases listened |

### 2.6 The relay

- **Publish interception** (where `RelayStamp.Apply` runs): after the `relay-*` strip, remove **every** client-sent
  property, on every topic. One exception: on an envelope topic (`RelayStamp.IsEnvelopeTopic`), from a web session whose
  identity is proven, keep at most one each of the app headers, each within its longest length: `app-kind` on any channel,
  `app-chan` and `app-sig` on a channel other than `PKI`, `app-to` on `PKI`. One that is too long, repeated or on the wrong
  kind of topic is removed; the publish itself is never refused for it.
- **Outbound hook** (`InterceptingOutboundPacketAsync`, already used in `RelayGuards.cs`): for a publish packet going to a
  session that is **not** a service account, drop every `app-*` property. MQTTnet builds one packet per receiver but they
  share one property list: **never edit that list**; assign a new, filtered list to this packet. One helper that returns
  the same list when there is nothing to drop, a new one otherwise.
- It verifies nothing, keeps no state, and stamps as today. A session of unknown kind counts as a web session (as now).

### 2.7 History

**Who may do what** (each "member" is `IMembership`):

| Request | Rule |
|---|---|
| `sync`, `status` | an entry that does not parse or whose caller is not a member is skipped. `sync` still adds every stored DM that names the caller's key |
| `page` | every entry must parse and the caller must be a member of each; otherwise the whole request is refused (`bad-request` 400, `forbidden` 403) |
| add a lease (`Approved`) | member; a keyless channel is `keyless` 409; a channel bucket another key keeps is `name-taken` 409 (as today) |
| remove a lease | the caller's own lease; no proof |
| admin keep (`AdminKeepBody`) | the certificate must verify for `MemberKey`: the admin's own key, or the key and certificate of a member's request the admin is answering. An admin cannot keep a channel nobody in it asked for |
| admin unkeep, purge, clear lease, overview | admin only, as today |

**How a packet is filed** (ingest; a bucket is a `ConversationId`):

| Packet | Bucket |
|---|---|
| A channel envelope | `(name, hash)`, as today |
| `web/` message from a proven session under its own key | the key pair of its topic (today: the node pair, filtered on reading) |
| PKI envelope, `relay-src` `web-proven`, with an `app-to` that is a valid key whose node is the packet's `to` | the key pair (`relay-key`, `app-to`) |
| PKI envelope, `web-proven`, without such an `app-to` | **not stored** |
| PKI envelope from a `radio`, or from an unproven web session | the node pair, as today. It carries no key |

- A packet is stored only when its bucket belongs to a stored conversation: a kept DM `dm:{A}:{B}` owns its key-pair bucket
  and the node-pair bucket of its two node numbers.
- **A DM's page** reads both of its buckets. Nothing is filtered after the read any more: `MayRead` and the rule that
  `nextBeforeMs` is worked out before a key check both go.
- **The known limit:** a node-pair bucket is served to every stored DM whose two keys map to those node numbers. It holds
  only what a radio (or an unproven session) sent: encrypted, and no more than a live listener sees.
- When a DM's last keeper goes, its key-pair bucket is purged at once; the node-pair bucket only when no other stored DM
  maps to it.
- One key per channel bucket stays (`name-taken`): ingest still sees no key on most channel packets.

### 2.8 Access and the hub

- **A request to the admin** (`AccessRequestBody`): the caller must be a member of `Subject` (the certificate for a
  channel, its own key for a DM), else `bad-request` 400. The certificate is kept with the pending request and returned to
  admins in `PendingAccessRequest`, so the admin's app can answer it with a keep.
- **The hub's `Watch`** takes `ConversationProof[]`; an entry the caller is not a member of is skipped. The hub accepts
  messages up to 64 KB.
- Node binding (`NodeBound`, a token refused to a key whose node number an approved key holds) stays as it is.

### 2.9 Push

One test first, for every packet: `relay-src` is `web-proven`, or nothing alerts.

**A channel packet** (any topic channel but `PKI`), in this order; a failure drops it without a sound:

1. `app-kind` is `text`; `app-chan` is 64 hex and a valid public key; `app-sig` is base64 of 64 bytes.
2. The envelope's header reads; `to` is everyone; `id` is not 0.
3. The conversation is `ch:{packet's channel hash}:{app-chan}:{topic's channel name}` (the hash and name are in
   `MeshEnvelopeHeader.Conversation`), and History keeps it.
4. `ChannelSignature.VerifyText` with `app-chan`, the bytes of `relay-key`, the packet id and the name.
5. If `PublicChannelKeys.Contains(app-chan)`: the sender (`relay-key`) must be `Approved`.
6. `(from, id)` was not seen in the last ten minutes (`SeenPackets`).
7. A `text` alert to every subscription of the conversation but the sender's own. At send time, as today: a trusted-only
   channel needs an approved subscriber, and a subscription whose key node binding has shut out gets nothing
   (`IsBoundToAsync`).

**A PKI packet**, in this order:

1. `app-kind` is `text`; `app-to` is a valid key whose node is the packet's `to`; `id` is not 0.
2. The conversation is `dm:{relay-key}:{app-to}`, and History keeps it.
3. `(from, id)` was not seen in the last ten minutes.
4. A `dm` alert to the subscriptions **whose key is `app-to`**, with `AllDirects`, that have not muted the sender's key
   (and are not shut out by node binding, as above).

**`web/1/text`:** the same four steps with the topic's two keys in place of `relay-key` and `app-to`.

**Subscribing** (`subscribe`): each channel is a `ConversationProof`. One bad entry **refuses the whole
request**: `bad-request` (400) for one that does not parse, `keyless` (409) for a keyless channel, `wrong-key` (400) for a
certificate that does not verify. An unkept channel is not an error: it is stored and filtered at send time, as today.
`TrustedOnly` is `PublicChannelKeys.Contains(key)`. `EnabledDirects` is the kept DMs that name the caller's key.

**Gone:** leases, stored keys, `push.json`, decryption, the "for everyone" switch, the admin's lease list, the challenge in
a registration, every alert for a radio, DMs addressed by node number, and the node-binding check on a DM's sender (the
conversation now names the sender's key). Push stores `subscriptions.json` only. With `Push:Enabled` false the module registers **nothing**. Push raises no
hub event any more (only a lease change did).

### 2.10 The web app

- **Ids:** a channel's id comes from `ChannelSigner.ConversationId`; a DM's from the app's own public key and the other
  person's (`Nodes.GetPublicKey`). Every `KeyedConversationId.ForChannel` and `Direct(node, node)` goes.
- **A DM whose other key the app does not know** has no id, so no history and no notifications until the key is learned
  (the app cannot decrypt such a DM anyway). Its History and Notifications sections say, calmly, "Waiting for this node's NODEINFO (public key).", as the thread
  already does.
  **The key inside an id never teaches the app a node's key**: only NodeInfo and the existing Direct rules do.
- **Sending:** `MeshPublish` carries its headers; `IMqttService.PublishAsync` takes them (one method, so no test can watch
  the wrong overload); `OutboundQueue` passes them on. `MessageRouterService` sets `app-to` on every PKI packet and
  `app-kind` (with `app-chan` and `app-sig` on a channel) on every text, and nowhere else.
- **Proofs:** the app makes one member certificate per channel and sends it wherever 2.7 to 2.9 ask: history sync, status,
  page and lease, the hub's `Watch`, a request to the admin, and the push registration.
- **Notifications:** a channel's row follows a DM's states: `Enable` keeps the history (the history lease, when nobody
  keeps it yet) and turns this device's switch on. Mutes are by the other person's public key. Gone: the key notice, "stop
  for everyone", `KeyNotice`, `ShowsKeyNotice`, `CanStopForEveryone`, `DisableForEveryoneAsync`, `AddChannelLeaseAsync`.
  Kept: the ask popup, an invite's `notify=1`, "Ask the admin", the keyless and trusted-only reasons.
- **The admin's part:** a request row offers approve, deny and, for a channel, keep; keep sends the requester's key and
  certificate. There is no keep without a request, unless the admin is in the channel.
- **Texts** (drafts the user accepted, 2026-12-21):
  - before keeping (`HistoryNotice.KeepWarning`): "Only this conversation's members can download its history from the
    server. Messages stay encrypted, but the server sees who sent them and when." The line for a public default key stays;
  - Connection → History, "Who can read stored history": "Only a conversation's members can download its stored history
    from the server. The messages stay encrypted, but the server sees who sent them and when. A channel that uses the
    public default key is readable by anyone."
- **Connection → Relay Services → Notifications** (`NotificationsSection.razor`): a third row after "Which chats",
  `data-testid="radio-notify-note"`, icon `bi mi-router`, title "Messages from radios", text "A message sent from a radio
  does not notify. You see it when you open the app." The admin part keeps the device count and loses "Notification leases".
- The service worker and the push payload do not change (a `dm` alert still names the sender's node).

### 2.11 Must never break

- **Radio safety.** Nothing here publishes; a header never reaches a radio (MQTT 3.1.1 carries none, and the strip covers
  every non-service session). Keep the `RadioSafety` sets of the relay, Services and the client passing unchanged
  (`AGENTS.md`, "NEVER put old packets on the radio").
- **`msh/` payloads stay Meshtastic protobuf**, byte for byte what they are today. A radio's messages, channel and DM, are
  still delivered, stored and paged.
- **Nothing private leaves the app:** no request and no header carries an identity's private key, a channel's private
  half or a PSK.
- **No code handles old state** (old ids, old files, old saved entries), in the app or on a server. The user clears it by
  hand (section 5, Release). Do not write a migration, a clean-up or a tolerance for it.
- **Tests are adapted, not deleted,** unless what they test is removed.

## 3. Run book (the orchestrator)

### 3.1 Before starting

- **Models:** the orchestrator runs on Opus. Every worker is started with the Agent tool, `model: "sonnet"`,
  `isolation: "worktree"`, in the background, one per lane.
- **Git, the user said yes (2026-12-21):** worktrees branch from a commit, so the work is committed on local
  the work branches. They are never pushed. At the end the result is squashed onto the release branch as **staged, uncommitted**
  changes; the one release commit, any push and any release wait for the user. (`AGENTS.md` asks for no worktrees only from
  gemma4-coder.)
- **Read first:** `AGENTS.md`, every area `AGENTS.md`, `docs/architecture.md`, `docs/relay-services-plan.md` §2,
  `RelayMessenger.RegressionTests/AGENTS.md`.
- **Commands:** always an explicit `.csproj` or `.sln` and `--nologo -v normal`. Never read `bin/`, `obj/`, `.git/`,
  `TestResults/`, `wwwroot/_framework/`.
- **Worktrees build and test as the main checkout does** (checked 2026-12-21): the only git-ignored files outside build
  output are the client's `appsettings.Local.json` and `appsettings.Production.json`, and no unit test needs them.
- **Progress:** at every gate tell the user the phase, percent done and time left (weights: Phase 0 20, Phase 1 50,
  Phase 2 15, Phase 3 15).

### 3.2 Phases

```
Phase 0  contract                orchestrator alone
Phase 1  R  P  S  A  C  G        six lanes in parallel, one worker each (C in three steps)
Phase 2  integrate, H            orchestrator merges, then one worker
Phase 3  D, verify, hand over
```

**Phase 0: the contract** (orchestrator, no workers). This is the keystone: every lane builds on it.

1. `git switch -c <integration work branch>` from the release branch; commit this page and the `docs/README.md` line.
2. **The strip is proven** (2026-12-21, section 5, "The strip, proven"), so there is nothing to prove first. Lane R's
   `AnAppHeader_ReachesAServiceAccount_AndNoOtherSession` proves it again on the real code.
3. Make section 2.5 real: the `Shared` types (with the removals, and `ServicesJson`, `ServicesRoutes`, `ServicesConstants`
   kept in step), `ChannelSigner.cs`, and in `Common` the `Membership/` folder, `IKeptConversations` and the hub's `Watch`
   (2.8). **Leave the `Common` library building**: History, Push and Access are built on it, so their lanes cannot start otherwise. Its test
   project is lane A's.
4. Tests, in `RelayMessenger.Shared.UnitTests` (linking `ChannelSigner.cs`):
   - pinned vectors for the seed, the public key, a text signature and a member certificate (one 16-byte and one 32-byte
     PSK, and the default key `AQ==`); sign then verify; a signature for another sender, packet, member or name fails;
   - a keyless PSK gives no key and the keyless id; 64 zeros and a low-order key are not valid;
   - `ThePublicTable_IsTheDefaultKeysPublicHalves` derives all 256 and compares;
   - ids: a channel and a DM round-trip; `ADmOfTwoKeys_IsTheSame_InEitherOrder`; `ADmByNodeNumbers_DoesNotParse`;
     `AnOldSixteenHexKeyId_DoesNotParse`; `TheLongestConversationId_FitsMaxLength`;
   - membership: a member with its certificate; another identity with that same certificate; a certificate for another
     channel name; a keyless channel; each party of a DM; a third key whose node number equals a party's; the cache never
     turns a refusal into a pass;
   - `NoContract_CarriesAKey`: no record or route of `Shared/Services` names a PSK, a sealed key or a private key.
   Remove the tests of what was removed.
5. Write the three pinned public keys into section 5 of this page, for lane G.
6. **Gate:** `Shared`, `Shared.UnitTests` and `Common` build with 0 warnings and the tests pass.
   The rest of the solution does **not** build now; that is expected, each lane repairs its own projects. Commit.

**Phase 1: six lanes in parallel.** Start R, P, S, A, C and G from the Phase 0 commit, each with the brief of 3.3 and its
lane of section 4. A lane is done when 3.4 holds. Merge each finished lane into the integration work branch; lanes own disjoint
paths, so a conflict means a lane left its paths: send it back.

**Phase 2: integrate**

1. With all six merged: `dotnet build RelayMessenger.sln --nologo -v normal`. Fix what is left over at the seams yourself
   (expected: only `RelayMessenger.Server.Services.UnitTests` and the host).
2. Start lane H (the composed host and the guards).
3. **Gate:** the solution builds with 0 warnings and 0 errors; every `*.UnitTests` project passes, run one by one.

**Phase 3: prove and hand over**

1. Start lane D (docs) on the merged code.
2. Run the regression suite as its `AGENTS.md` says (`scripts/run-all.sh`, about 18 minutes; one stack at a time, in the
   main checkout only, switched to the integration branch: its `run/` folder is git-ignored and no worktree has it). Send a
   failing script back to lane G or the lane whose code is wrong; a test written against an old build is not a product
   failure, re-run it.
3. Look at the result: screenshots at phone and desktop width of Connection → Notifications (the new row), the admin's
   request row, a channel's settings (history and notification sections, on and off), a DM's, and a DM whose other key is
   not known.
4. **Check the goals themselves.**
   - The guards pass: `NoContract_CarriesAKey`, `NoServerAssembly_OpensAMessage`, `NothingSent_CarriesAPrivateKeyOrPsk`.
   - After the regression run no state file under `run/` (`run/state/` and each `run/g*/state/` of the parallel stacks)
     contains any PSK the run used (search for each, base64 and hex), and none is a `push.json`.
   - In `EndToEndTests` a web session never saw an `app-*` header; an identity that only knows a channel's id pages
     nothing; a third key with a party's node number pages nothing of a web-to-web DM.
5. **Sweep for dead paths** (section 4, "Dead after this refactor"). Outside `docs/archive/` and this page, a search of
   the repository for each of these finds nothing: `SealedPsk`, `ChannelKeyProof`, `MeshChannelKey`, `PushLease`,
   `push.json`, `ForChannel(`, `ChannelKeyId.Compute`, `KeyNotice`, `CanStopForEveryone`, `ForEveryone` (case-sensitive),
   `ServicesErrors.NotKept`, `MaxPushLeasesPerIdentity`, `IsDefaultDerived`, `DefaultKeyMatch`, `Notification leases`,
   `notify-stop`, `notify-key-notice`, `notify-lease`, `MayRead`, `GetForDirectsAsync`, `StoredDirects(uint`,
   `Direct(me.NodeNum`, `PushChannelEntry`, `Anyone who knows`. A guard, a test or a checklist row that asserts one of them
   is absent is fine. Then, for every type and member a lane removed, search for what only it called and remove that too;
   a public member nobody calls does not show up as a warning.
6. Review the whole diff as a pull request (correctness first, then dead code), fix, and repeat the gates.
7. `git switch <release branch> && git merge --squash <integration work branch>`. Leave it staged. Report to the user: what was built,
   every test count, anything skipped or failing, and the release steps of section 5. **Do not commit, push, tag or release.**
8. Only after the user has committed the release, and with their yes: remove the lanes' worktrees (`git worktree remove`) and
   delete the local work branches. Leave any other worktree alone (`.claude/worktrees/android-app-plan` is not
   part of this).

### 3.3 The brief every worker gets

Paste this, then the worker's lane from section 4.

> You are one worker on RelayMessenger (the no-server-keys release). Read `AGENTS.md`, the `AGENTS.md` of every project you touch, and
> `docs/no-server-keys-plan.md` sections 1, 2 and your lane.
> - Build exactly section 2. It is frozen: if it is wrong, unclear or missing something you need, stop and report; do not
>   decide it yourself and do not change `RelayMessenger.Shared`, `ChannelSigner.cs`, `Common/Membership/` or the hub's
>   `Watch`.
> - Change only the paths your lane owns. Anything you need elsewhere goes in your report.
> - The solution does not build as a whole yet. Build and test only your own projects, each by its `.csproj`, with
>   `--nologo -v normal`. Never start the regression stack (its ports are shared).
> - Adapt existing tests; delete one only when what it tests is removed. Every new rule gets a test that fails without it.
> - A conversation id written out in a test is no longer valid in its old form (a 16-hex key id, a DM by node numbers):
>   make it a real new one.
> - When you remove something, remove what only it used (helpers, constants, texts, options, test support). Leave no
>   unused code, no commented-out code and no "kept for compatibility" path. Write nothing that handles old state.
> - Leave every `AGENTS.md` and `docs/` file alone: lane D writes them from the merged code.
> - Never read `bin/`, `obj/`, `.git/`, `TestResults/`, `wwwroot/_framework/`. Commit to your own branch only; never push.
> - Done means: 0 warnings, 0 errors, all your test projects pass. Report: the files you changed, the tests you added, the
>   exact commands you ran with their pass and fail counts, and anything you did not do, in plain words.

### 3.4 Accepting a lane

Do not take a worker's word. In its worktree: run its build and test commands yourself; `git diff --stat` against the
Phase 0 commit shows only its own paths; search its paths for what must be gone (its lane lists the names); read the new
code against section 2. Send it back with the exact failure, or merge.

## 4. Lanes

| Lane | Phase | Owns | Projects it builds |
|---|---|---|---|
| R relay | 1 | `RelayMessenger.Server.Relay/**`, `RelayMessenger.Server.Relay.UnitTests/**` | those two |
| P push | 1 | `RelayMessenger.Server.Services.Push/**`, `RelayMessenger.Server.Services.Push.UnitTests/**` | those two |
| S history and store | 1 | `RelayMessenger.Server.Services.History/**`, `...History.Storage/**`, `...History.UnitTests/**`, `RelayMessenger.Server.Store/**`, `...Store.UnitTests/**` | those, each alone |
| A access and hub | 1 | `RelayMessenger.Server.Services.Access/**`, `...Access.UnitTests/**`, `RelayMessenger.Server.Services.Common/**` but `Membership/` and `Watch`, `...Common.UnitTests/**` | those, each alone |
| C client | 1 | `RelayMessenger.Client/**` but `ChannelSigner.cs`; `RelayMessenger.Client.UnitTests/**` | those two |
| G regression | 1 | `RelayMessenger.RegressionTests/**` | the tool only; scripts are run in Phase 3 |
| H host and guards | 2 | `RelayMessenger.Server.Services/**`, `RelayMessenger.Server.Services.UnitTests/**`, the guard test in `Common.UnitTests` | the whole solution |
| D docs | 3 | every `AGENTS.md`, `docs/**` but this page, `README.MD`, `scripts/release-*.sh`, comments and schema text that name `push.json` | none |

### Lane R: the relay

- **Do:** section 2.6. Correct the comment in `RelayStamp.cs` that says a message cannot be changed per receiver.
  The strip's proven shape (section 5), to be made the real one, with its helper and the accept list beside it:
  ```csharp
  server.InterceptingOutboundPacketAsync += args =>
  {
      if (args.Packet is MqttPublishPacket { UserProperties: { Count: > 0 } props } publish
          && !serviceClients.ContainsKey(args.ClientId)
          && props.Exists(p => p.Name.StartsWith("app-", StringComparison.Ordinal)))
          publish.UserProperties = props.FindAll(p => !p.Name.StartsWith("app-", StringComparison.Ordinal)); // a new list
      return Task.CompletedTask;
  };
  ```
  `ClientCannotForgeRelayProperties` and the other `RelayStampTests` are adapted to the new rule (a client's own
  properties no longer pass). If you add a helper to `TestRelay.cs`, say so in your report: lane H has a copy of that file.
- **Tests** (`RelayGuardsTests` or a new file, with `TestRelay`):
  `AnAppHeader_ReachesAServiceAccount_AndNoOtherSession` (a web receiver, a device receiver and a service account on one
  publish), `TheSharedPropertyList_IsNotEdited` (two receivers, the service account after the web one still gets the
  headers), `AnUnknownClientProperty_IsRemoved_OnEveryTopic`, `AnAppHeader_FromADeviceSession_IsRemoved`,
  `AnAppHeader_FromAnUnprovenWebSession_IsRemoved`, `AnAppHeader_OnAWebTopic_IsRemoved`,
  `AppTo_IsKeptOnPkiOnly_AndTheChannelHeadersOffIt`, `ALongOrRepeatedAppHeader_IsRemoved_AndThePublishPasses`,
  `RelayStamps_AreUnchanged`.
- **Must still pass, untouched:** all of `RadioSafetyTests`, `ServiceAccountTests`, `RelayTopicsTests`.

### Lane P: Push

- **Do:** section 2.9, with `IMembership` for every registration entry.
- **Delete:** `PushLeaseService`, `IPushLeaseService`, `PushLeasesController`, `PushAccessSubscriber`, `MeshChannelKey`,
  `IPushLeaseRepository`, `JsonPushLeaseRepository`, `MemoryPushLeaseRepository`, `PushLease`, `ChannelKeyEntry`,
  `PushModule.LeaseFile` and `AddPushLeases`, `Alerts.Read` and every decryption, `SubscriptionService.DefaultKeyMatch`,
  `PushFailure.NotKept`, the `IHubNotifier` dependency, the challenge in a registration, `GetForDirectsAsync(node)` (a
  subscription is found by its key), and in the DM paths the `radio` source and the `GetBoundKeyAsync` check on the
  sender. `IsBoundToAsync` on a subscription stays. `PushStartup` keeps only the VAPID log line. `PushAdminController`
  keeps the device count.
- **Also dead, check and remove:** the path that turned a channel-encrypted text to one node into a `dm` alert;
  `Alerts.ParsePacket` if only decryption used it; `StoredChannel.Name` if nothing reads it once the id carries the name.
- **Gone from these paths when done** (search): `Psk`, `SealedPsk`, `ChannelKeyProof`, `MeshChannelKey`, `Lease`,
  `push.json`, `Transform(`, `IsDefaultDerived`, `ChallengeId`, any reference to a cipher.
- **Tests** (link `ChannelSigner.cs` into the test project to make signed packets and certificates):
  `ASignedChannelText_AlertsEverySubscriberButTheSender`, `AChannelPacketWithoutHeaders_NeverAlerts`,
  `ARadiosChannelPacket_NeverAlerts_EvenWithHeaders`, `AnUnprovenWebPacket_NeverAlerts`,
  `ASignatureForAnotherSender_Packet_OrChannel_IsRefused` (three cases), `AnInvalidChannelKey_IsRefused`,
  `AnUnkeptChannel_NeverAlerts`, `APublicKeyChannel_NeedsAnApprovedSender`, `TheSamePacketAgain_AlertsOnce`,
  `APkiText_AlertsTheKeyInAppTo_AndNoOtherKeyWithThatNodeNumber`, `APkiPacketWithoutKindText_NeverAlerts`,
  `APkiText_WhoseAppToIsNotThePacketsNode_NeverAlerts`, `ARadiosPkiPacket_NeverAlerts`, `AMutedSendersKey_NeverAlerts`,
  `ADirectText_AlertsTheTopicsKeyOnly`, `Register_NeedsACertificatePerChannel`,
  `Register_WithAKeylessOrBadEntry_IsRefusedWhole`,
  `EnabledDirects_AreTheKeptDmsOfTheCallersKey`, `ASubscriptionFile_HoldsNoKeyButPublicOnes`. Remove `PushLeaseTests`,
  `ProofTests` and the decrypting half of `AlertTests`; keep and adapt `DirectMessageAlertTests`, `ApiTests`,
  `ConfigTests`, `RepositoryContractTests`, `WebPushTests`, `ModuleTests`.

### Lane S: History, its storage and the store

- **Do:** section 2.7. `HistoryService` asks `IMembership` and holds no rule of its own about who may read. `KeepSnapshot`
  knows a DM by its keys: `StoredDirects(key)`, the buckets a stored conversation owns, the purge rule.
  `KeptConversations` follows the changed `IKeptConversations` and raises nothing. `HistoryIngest`
  files by the table. `JsonKeepStore` reads and writes the new ids.
- **Storage and the store:** the bucket is still a `ConversationId` as text; check that `History.Storage` and the store
  carry the key-pair form end to end (`StoreWire`, the repository contract, usage, purge) and change only what does not.
- **Delete:** `MayRead` and the `nextBeforeMs`-before-the-key-check rule, every `Includes(caller.Node)` check, the
  `web/` filing by node pair, `StoredDirects(uint)`. `HistoryCaller.Node` goes if nothing but a log uses it.
- **Tests:** `AChannelEntry_WithoutACertificate_IsSkipped_InSyncAndStatus`, `APage_ForAChannelWithoutACertificate_IsRefused`,
  `APage_ForADmTheCallerIsNotIn_IsRefused`, `AThirdKeyWithAPartysNodeNumber_PagesNothingOfAWebDm`,
  `AWebPkiPacket_IsFiledUnderItsKeyPair`, `AWebPkiPacket_WithoutAppTo_IsNotStored`, `ARadiosPkiPacket_IsFiledUnderTheNodePair`,
  `ADirectMessage_IsFiledUnderItsTopicsKeys`, `ADmsPage_ReadsItsKeyBucketAndItsNodeBucket`,
  `Sync_AddsEveryStoredDmOfTheCallersKey_AndNoOtherKeysWithThatNode`, `ALease_NeedsAMember`,
  `AnAdminKeep_NeedsAMembersCertificate`, `TheLastKeeperGoing_PurgesTheKeyBucket_AndTheNodeBucketOnlyWhenUnshared`,
  `OneKeyPerChannelBucket_StillHolds`. Every `KeyedConversationId.ForChannel` in the tests becomes
  `ChannelSigner.ConversationId` (link the file). The repository contract in `Store.UnitTests` gains a key-pair bucket.
- **Must still pass:** `RadioSafety_TheStoreCannotConnectToTheRelay`, `WithAStore_ServicesRestarts_*` (lane H runs those).

### Lane A: Access and the hub

- **Do:** section 2.8. `AccessService.RequestAsync` asks `IMembership` and keeps the certificate with the request;
  the overview returns it. The hub's `Watch` was changed in Phase 0: you test it, and make the hub's receive limit and
  `BodyLimitMiddleware` follow `ServicesLimits.MaxBodyBytes`. `Membership`'s cache gets its tests here
  (`TheCache_NeverTurnsARefusalIntoAPass`, `TheCache_IsBounded`). Correct the comments in `Common` that still speak
  of channel proofs, sealed PSK uploads (`IIdentityChallenges`) or `push.json` (`ServicesOptions`).
- **Tests:** `ARequest_ForAChannelTheCallerIsNotIn_IsRefused`, `ARequest_ForADmTheCallerIsNotIn_IsRefused`,
  `ARequestsCertificate_IsReturnedToAdmins`, `Watch_SkipsAConversationTheCallerIsNotAMemberOf`,
  `Watch_TakesTwoHundredConversationsWithProofs`, `ABodyOfSixtyKilobytes_Passes_AndOneOver_IsRefused`. Adapt `TrustTests`,
  `LeaseAndApprovalTests`, `HubTests`, `ErrorShapeTests`.
- **Not yours:** the code of `Common/Membership/` and of `Watch` (frozen), the guard test in
  `Common.UnitTests/RelayConnectionTests.cs` (lane H).

### Lane C: the web app

Three steps in one worktree, each ending with a client that builds and passes.

- **C1, the services** (first, it makes the client build again): everything that names a conversation or talks to Relay
  Services. The Ids and Proofs points of section 2.10, mutes by public key, the push registration with certificates and
  no challenge, the admin's keep with the requester's key and certificate. Files: `PushClient.cs`,
  `NotificationService.cs`, `NotificationAskService.cs`, `Services/Notifications/*`, `RelayHistoryService.cs`,
  `History/HistorySync.cs`, `Services/RelayServices/*`, the id helpers in `NotificationText.cs`. Keep one
  `ChannelSigner.Derive` result and one certificate per channel in memory; do not derive on every send. `HistorySync` is
  the most delicate code in the app: change how it names conversations and what it sends, not how it tracks holes. Its
  paging no longer has to step over packets it may not have.
- **C2, the screens:** the Notifications, admin, Texts and Connection points. Files: `NotificationText.cs`,
  `HistoryNotice.cs`, `Shared/NotificationRow.razor`, `Shared/NotificationAsk.razor`, `Shared/HistoryControls.razor`,
  `Views/HistorySection.razor`, `Views/ConnectionView.razor`, `Views/NotificationsSection.razor`,
  `Views/ConversationsView.razor` (`ServicesId`), `Views/Settings/ChannelEditor.razor` and
  `Views/Settings/DirectSettings.razor` (the state of a DM whose other key is not known).
- **C3, sending:** the Sending point. Files: `Services/Mesh/MeshPacketCodec.cs`, `MqttService.cs`, `OutboundQueue.cs`,
  `MessageRouterService*.cs`. Every Moq setup of `PublishAsync` in the tests changes with the method.
- **Gone when done** (search the client): `SealedPsk`, `ChannelKeyProof`, `ForChannel`, `Direct(me.NodeNum`,
  `Lease` in the notification code, `KeyNotice`, `CanStopForEveryone`, `ForEveryone` (`DisableForEveryoneAsync`,
  `RemoveChannelLeaseForEveryoneAsync`, `NotificationRow`'s `StopAsync` and `notify-stop`), `notify-key-notice`, the
  `notify-lease` list and `_push.Leases`, "Anyone who knows", and any text, style or state only those used.
- **Tests:**
  - sending: `AChannelText_CarriesKindKeyAndSignature` (and it verifies with `ChannelSignature.VerifyText`),
    `AChannelReply_CarriesThem`, `APkiText_CarriesKindAndTheRecipientsPublicKey`,
    `EveryPkiPacket_CarriesAppTo` (reaction, acknowledgment, shared position), `AChannelsOtherPackets_CarryNoHeader`,
    `AResentText_CarriesTheSameHeaders`, `AKeylessChannelsText_CarriesNoHeader`, `ADirectMessageOnWeb_CarriesNoHeader`,
    `TheQueue_PassesHeadersToThePublish`;
  - nothing private: `NothingSent_CarriesAPrivateKeyOrPsk` (every publish, header and request body the tests capture is
    searched for the identity's private key and each channel's PSK and private half, raw, base64 and hex);
  - ids and proofs: `ADmsId_IsItsTwoPublicKeys`, `ADmWithoutTheOtherKey_HasNoId_NoHistory_NoNotifications`,
    `AKeyInAnId_NeverBecomesANodesKey`, `Sync_Status_Page_Lease_AndWatch_CarryTheCertificate`,
    `Register_SendsACertificatePerChannel_AndNoChallenge`, `AnAdminsKeep_SendsTheRequestersKeyAndCertificate`;
  - screens: `AChannelsRow_FollowsADmsStates`, `TheRadioNote_ShowsInTheNotificationsSection`.
  Adapt `NotificationServiceTests`, `PushClientTests`, `NotificationTextTests`, `NotificationAskServiceTests`,
  `ChannelNotifyTests`, `PushInviteTests`, `HistorySyncTests`, `RelayHistoryServiceTests`, `RelayServicesClientTests`,
  `HistoryUiTests`.
- **Must still pass, untouched:** `PagedPacket_NeverTriggersAckPositionOrNodeInfoReply`,
  `PagedRoutingPacket_WithOrWithoutWantAck_PublishesNothingAtAll`, the codec's byte-level tests.

### Lane G: the regression run

- **Do:** the tool (`Program.cs`, `WebCommands.cs`, `ServicesClient.cs`): ids through a linked `ChannelSigner.cs`;
  `weblease`, `webstream` and `pushsub` send certificates and name a DM by its two public keys; add `convid <name>:<psk>`
  that prints a channel's conversation id. `browser/lib.mjs`: `channelConversation` (the new id in Node:
  `crypto.hkdfSync('sha256', psk, '', info, 32)`, then an Ed25519 key from that seed; check it against the three pinned
  public keys of section 5) and `dmConversation` (by keys). `start-stack.sh`, `41-services-edges.mjs` and `lib.mjs`: no
  `push.json`.
- **Rows to change** in the scripts and in `REGRESSION.md`:
  - `38-notifications`: a web text still pushes; NT.13 (a radio's channel text) expects **no** push; a radio's DM pushes
    nothing; NT.12 loses the key notice; a row for `radio-notify-note`; a reaction and a delivery acknowledgment between
    two web apps push nothing.
  - `40-notification-trust`: NR.7 to NR.9 lose the push-lease half; NR.10 stays (trusted-only); the admin keeps a channel
    from a member's request, and has no keep without one.
  - `41-services-edges`: SE.2 to SE.3 lose the `push.json` half.
  - `31-release`: a channel text sent from the Release build still pushes (Ed25519 and HKDF survive the trimming of
    BouncyCastle).
  - History scripts (`22`, `25`, `30`): they still pass with the new ids; add: an identity that only knows a channel's id
    downloads nothing; a third identity downloads nothing of a DM between two others; a radio's DM is still stored and
    paged; a DM whose other key is not known shows the calm "not yet" state.
  - `37-services-down` and `39-keyless` read the notification row: check their selectors still exist.
- **You cannot run the scripts** (no stack in Phase 1). Build the tool, run `convid` against the pinned keys, and report
  the scripts as written, not run. The orchestrator runs them in Phase 3 and sends failures back.

### Lane H: the composed host and the guards (Phase 2)

- **Do:** repair `ServicesStack`, `HostTests` and `EndToEndTests` for the new ids and
  the removed leases. `TestRelay.cs` here is a copy of the relay tests' file: bring over what lane R added to it.
- **Add, end to end with the real relay** (`EndToEndTests`): `AWebAppsSignedText_AlertsThroughRelayAndPush`,
  `TheSameText_ReachesAnotherWebSession_WithoutAppHeaders`, `ARadiosText_AlertsNobody`,
  `AWebDm_IsStoredUnderItsKeys_AndPagedByItsTwoPartiesOnly`, `ARadiosDm_IsStoredAndPaged`,
  `AnIdentityWithOnlyAChannelsId_PagesNothing`. `WithAStore_ServicesRestarts_*` still pass, and the state folder holds no
  `push.json` after a full run.
- **Add the guard** beside `TheAssembly_NeverRefersToAPublish` (`Common.UnitTests/RelayConnectionTests.cs`), by metadata:
  `NoServerAssembly_OpensAMessage`. No assembly of the relay, Services (host, Common, Access, History, Push) or the store
  refers to `ChannelSigner`, `WebMessage.Open`, `WebMessage.Seal`, `PKIEncryption`, or an AES-CTR or AES-CCM engine. Push's
  own Web Push encryption and the identity proof's X25519 are not message ciphers: name what is allowed, do not loosen the rest.
- **Must still pass:** `ServicesNeverPublish_NotInCode_AndNotWhileServingHistory`, `TheAssembly_NeverRefersToAPublish`,
  `Hub_NeverCarriesPackets`.

### Lane D: docs (Phase 3)

Describe what is built, from the merged code, not from this plan.

- Root `AGENTS.md`: the Client-Side Crypto point ("Relay Services holds the PSKs..." goes; no server holds a message key),
  the relay's description (it accepts and strips the app headers; the payload is still untouched), how a conversation is
  named and who is a member, the new guards in the radio-safety list. Every area `AGENTS.md`.
- `docs/architecture.md`; `docs/relay-services-plan.md` §2 (Push's lease, sealed PSK and channel alert, History's
  "knowing the id" and DMs by node number are replaced: point to this page); `docs/README.md` (this page is built).
- `README.MD`, `scripts/release-services.sh`, `appsettings.schema.json`: no `push.json`.
- Set this page's status to built, with the date, and leave the record.

### Dead after this refactor

Everything here exists only for what is removed. Each has an owner; Phase 3's sweep checks that none is left.

| What | Where | Removed by |
|---|---|---|
| Sealed key upload and key proof: `SealedPsk`, `ChannelKeyProof`, `PushChannelEntry`, `PushLeaseBody`, `PushLeaseStatus`, the three lease routes, `ServicesErrors.NotKept`, `MaxPushLeasesPerIdentity`, their `ServicesJson` entries | `Shared` | Phase 0 |
| Ids made from a PSK or from node numbers: `ChannelKeyId.Compute`, `KeyedConversationId.ForChannel`, `Direct(node, node)` | `Shared` | Phase 0 |
| The challenge in a push registration | `Shared`, Push, web app | Phase 0, P, C |
| Tests of the above: the `SealedPsk` and proof vectors | `Shared.UnitTests` | Phase 0 |
| A client's own MQTT properties passing through the relay; the stale comment in `RelayStamp` | relay | R |
| Leases, stored keys, `push.json`, `MeshChannelKey`, decryption, the default-key match, the lease controllers and repositories, the Access subscriber, the startup prune, the hub notice on a lease change | Push | P |
| Alerts for a radio; the channel-encrypted DM path; DM alerts by node number; the node-binding check on a DM's sender | Push | P |
| What Push registers while disabled | Push | P |
| `PushLeaseTests`, `ProofTests`, the decrypting half of `AlertTests`, the lease half of `RepositoryContractTests`, `ApiTests` and `ModuleTests` | Push tests | P |
| "Knowing the id is the proof", DMs by node number, `MayRead` and paging past packets the caller may not have, `StoredDirects(node)` | History | S |
| A request or a watch by anyone who knows an id | Access, the hub | A |
| The key upload and "for everyone": `AddChannelLeaseAsync`, `RemoveChannelLeaseForEveryoneAsync`, `DisableForEveryoneAsync`, `ShowsKeyNotice`, `CanStopForEveryone`, `KeyNotice`, the row's stop link and key notice, the popup's key notice | web app | C |
| The admin's "Notification leases" list, `_push.Leases`, the clear-lease call, a keep without a request | web app, `ConnectionView` | C |
| DM ids and mutes by node number; the notice "Anyone who knows this conversation can download..." | web app | C |
| Their tests | client tests | C |
| The lease half of NR.7 to NR.9, the `push.json` half of SE.2 to SE.3, the key notice in NT.12, a push expected for a radio (NT.13), `push.json` in `start-stack.sh` and `lib.mjs`, the key proof in the tool | regression run | G |
| `IKeptConversations.Unkept` and what raises it; kept DMs looked up by node number; comments on channel proofs, sealed uploads and `push.json` | `Common`, History | Phase 0, S, A |
| The lease parts of `ServicesStack`, `HostTests`, `EndToEndTests` | host tests | H |
| "Relay Services holds the PSKs", push leases, the sealed PSK, `push.json` in the state files | `AGENTS.md` files, `docs/architecture.md`, `docs/relay-services-plan.md` §2, `README.MD`, `scripts/release-services.sh`, `appsettings.schema.json` | D |
| Saved entries under old conversation ids | each web app's saved data | the user, by hand (Release) |
| The file `push.json` on the servers and in backups; old server builds | the servers | the user, by hand and with `KEEP=1` (Release) |

## 5. Record

### Baseline before the work

2026-12-21, the release branch at the build before it, with only this page added. The solution builds with 0 warnings and 0
errors, and every unit test project passes. The regression run was not run for the baseline.

| Test project | Passed |
|---|---|
| `RelayMessenger.Client.UnitTests` | 1834 |
| `RelayMessenger.Server.Relay.UnitTests` | 219 |
| `RelayMessenger.Server.Services.Push.UnitTests` | 159 |
| `RelayMessenger.Shared.UnitTests` | 155 |
| `RelayMessenger.Server.Services.History.UnitTests` | 130 |
| `RelayMessenger.Server.Store.UnitTests` | 64 |
| `RelayMessenger.Server.Services.Common.UnitTests` | 59 |
| `RelayMessenger.Server.Services.UnitTests` | 35 |
| `RelayMessenger.Server.Services.Access.UnitTests` | 32 |
| Total | 2687 |

A count that drops must be explained by a removed feature (leases, sealed keys, key proofs, decryption), never by a
test that was dropped to make a lane pass.

Cleaned up the same day, all untracked: the old folders `RelayMessenger.Server/`, `RelayMessenger.Server.UnitTests/`,
`RelayMessenger.Push/` and `RelayMessenger.Push.UnitTests/`, an old client build under `publish/`, and the regression
run's old state and `leases.json` files.

### The strip, proven

2026-12-21, on the release branch, with the relay's own test harness (`TestRelay`) and a throw-away hook, removed again afterwards.
A proven web session published three packets, each with `app-kind` and `app-chan`. Four sessions were subscribed: a
service account, a web session, a radio login on MQTT 5 and a second web session. Run with the web session subscribed
first, and with the service account first.

| Hook | Result |
|---|---|
| Assigns a new, filtered list to the receiver's packet (the hook in lane R) | **pass, both orders**: the service account got both headers on every packet; no other session got one; every session still got the relay's own stamps |
| No strip | fail: the headers reach every session, as any client property does today |
| Edits the shared list in place | fail, both orders: the service account loses the headers too. The list really is shared |

With the hook in, all 221 relay tests passed (the 219 of the baseline and the two orders of this one).

### Pinned keys (filled in Phase 0)

2026-12-21, `ChannelSignatureTests` in `RelayMessenger.Shared.UnitTests`. Computed first with Node's crypto (HKDF, Ed25519),
then with BouncyCastle through `ChannelSigner.cs`: the same bytes (seed, public key, text signature, certificate).

| PSK (expanded, hex) | Channel public key (64 hex) |
|---|---|
| `AQ==` (the default key, `d4f1bb3a20290759f0bcffabcf4e6901`) | `8c81ab4e150da34105620efb3c1c8e44c8808f4bc85d289e07dd2fdc79d1d9f3` |
| 16 bytes, `000102030405060708090a0b0c0d0e0f` | `59a489fd5a96185b1690d2ffa411ac2f05993aaeb26f80740278045980838fe4` |
| 32 bytes, `0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20` | `a0b007c09545b8683426c13d3883b0c3dcc50d739d71ebf8c84586756aa1bdb8` |

LongFast on the default key is `ch:8:8c81ab4e150da34105620efb3c1c8e44c8808f4bc85d289e07dd2fdc79d1d9f3:LongFast`.

### Phase 0: choices made in the code (orchestrator, 2026-12-21, not the user's)

Where section 2.5 left a detail open, Phase 0 decided it as follows. Workers build on these.

- **`ConversationId`** (the bucket): the key-pair form has `KeyLo`, `KeyHi` (64 lower-case hex) and `NodeA = NodeB = 0`;
  `NodeBucket` is null for any other form. `DirectKeys` and `TryParse` also refuse a key whose node number is not
  `MeshNodeNumber.IsUsable` (the mesh cannot address it either). `Includes(uint node)` is gone from `ConversationId` and
  `KeyedConversationId`: nothing is decided by node number any more. `MaxLength` is 132 for both.
- **`ChannelKeyId.TryGetPublicKey`** is false for keyless, malformed text, and a key that is not a valid Ed25519 point;
  `IsValid` checks the text only (64 lower-case hex, keyless included). `KeyedConversationId.TryParse` checks the text only:
  validity is `TryGetChannelKey`, and `MembershipRule`.
- **`ChannelSignature`** adds `TryDecode(base64, out signature)` (exactly 64 bytes) and the constants `PublicKeyLength`,
  `Length` (64), `Base64Length` (88). The checks never throw; the two message builders throw for a key that is not 32 bytes.
- **`AppHeaders`** adds `IsAppOwned(name)` and `MaxLengthOf(name)` (null for any other name). `PublicChannelKeys` has
  `Contains(string keyId)`, `Contains(span)` and `KeyIds` (indexed by the default key's last byte).
- **`ChannelSigner.Derive`** returns a `ChannelSigningKey` (same file): `PublicKey`, `KeyId`, and an **internal** `PrivateKey`
  (the seed) that only the signer and tests read.
- **`IMembership.IsMember(ReadOnlySpan<byte> callerKey, KeyedConversationId, string? proof)`**; the token's key is base64
  (`GetIdentityKey()`), so decode it first. `Membership` caches passes only, FIFO, 4,096 (`CacheCapacity`, `CachedCount`,
  internal). `AddServicesCommon` calls `AddMembership()` too (the hub asks it). The class is `Membership` in namespace
  `...Common.Membership`: from another namespace under `...Common` the name finds the namespace; use an alias.
- **`IKeptConversations.GetKeptDirectsAsync(byte[] key)`**: the 32-byte public key.
- **Records:** `ConversationProof(Id, Proof = null)`; `PageConversation(Id, FromMs = null, Proof = null)`;
  `LeaseBody(Conversation, Proof = null)`; `AccessRequestBody(..., Label = null, Proof = null)`;
  `PendingAccessRequest(..., NodeCollides, Proof = null)`; `AdminKeepBody(Conversation, MemberKey, Proof)`, all three
  required, `MemberKey` base64 as every identity key in the contract. `HistoryPageResponse.NextBeforeMs` stays: the
  oldest relay time given, minus 1, while `More`. `ServicesJsonContext` knows `ConversationProof[]` (the hub's argument).
- **Tests:** the membership cache's tests are lane A's (`TheCache_*`); Phase 0 tests the rule in `Shared.UnitTests`.
- **Seen, not changed:** a member certificate and a text signature name the channel's key and name, not its hash (a server
  cannot check the hash without the PSK). A member of `(key, name)` can name another hash with it. That names a bucket of
  another channel's encrypted packets only from the moment it is kept, which a live listener sees anyway, and the
  one-key-per-bucket rule (`name-taken`) stops it when that channel is kept already. As before this release.

### Phases 1 to 3: what the run found and decided (orchestrator, 2026-12-21, not the user's)

- **Worktrees:** the Agent tool cut each worker's worktree from `main`'s tip, not from the Phase 0 commit; each worker's
  first step moved it (`git switch -C <work branch of the lane> <commit>`).
- **Sent back before merge:** lane R counted repeated app headers in O(n²) (one pass now, and a test with 10,000);
  lane P alerted on a `web/1/text` with id 0 (now dropped, as step 1 says); lane H's cipher scan was copied into two test
  projects (one file, linked) and missed a listed type defined inside an assembly (it reads type definitions too).
- **Found by the regression run, fixed:** the web app showed a kept public-key channel as on for a user who is not
  approved; it now applies the trusted-only rule itself (`PublicChannelKeys`, Push's own table), so the server's channel
  states were no longer read and went. NR.15 asked the server to refuse a keep that a member's certificate proves: whoever
  holds the PSK is a member, so "no keep without a request" is the admin's page (Keep only on a request carrying a
  certificate, or on the admin's own channels) and the server refuses a keep that no certificate proves. NT.17b, NT.19,
  SE.2, SE.5 and HS.24 were script order or reach (HS.24 opens a DM without a key as a tapped notification does: the
  node's details offer no "Message" without a key).
- **Lane C's admin keep** was built twice (inline in the Connection view and, unused, in `RelayHistoryService`); the view
  now posts what `RelayHistoryService.KeepBodyFor` / `OwnKeepBody` build, and the rest of that admin block went.
- **Cleanup asked by the user (2026-12-21):** every member, type, CSS rule and file nothing used went (also those dead
  before it), unused usings and private members (IDE0005, IDE0051, IDE0052) went; a member only tests read became
  `internal` with a "Tests:" summary where a test needs it. Packaged map layers start off; the client setting
  `Map:DefaultLayers` names those a deployment turns on (user, 2026-12-21).

### What changes for a user

| | Today | After |
|---|---|---|
| A web app's channel text | alert, the server decrypts it | alert, no key on a server |
| A web app's DM text | alert | alert, addressed by public key |
| A web app's DM reaction, acknowledgment, shared position | a spare alert | none |
| A radio's DM or channel text | alert | **none** |
| Who can download a channel's stored history | anyone who knows its id | only its members |
| Who can download a DM's stored history | a key whose node number is in the DM | only its two keys (a radio's packets: see below) |
| An admin who is not in a channel | can download it and keep it | can approve or deny a member's request, cannot download |
| A DM before the other person's key is known | history and notifications by node number | neither, until the key is known |

**Known limits**, accepted (user, 2026-12-21):

- A radio's channel message and a radio's DM do not notify. They still arrive live or with history sync and show as
  unread. The app says so in Connection → Notifications.
- A radio's DM packet carries node numbers only, so History files it by node number and serves it to any stored DM whose
  two keys map to those numbers. Radios keep working; web to web is exact.
- Broadcast traffic is visible, as it happens, to every web app on the relay in its region: who sends to whom and when.
  Direct traffic is not. A server's operator sees the stored metadata either way.

### Why the server cannot decide alone

- A channel packet shows nothing in the clear that marks a text: the kind (`portnum`) is inside the ciphertext, and
  `want_ack` is not a marker (the reply bot sends texts without it, traceroute sets it).
- AES-CTR has no weaker key: whatever tells a text from a position also reads the text.
- The device cannot sort it out after a push. A push that shows no notification is penalised: Chrome shows "This site has
  been updated in the background"
  ([Pushpad](https://pushpad.xyz/blog/chrome-push-notifications-this-site-has-been-updated-in-the-background)), Safari
  drops the subscription after three
  ([WebKit](https://webkit.googlesource.com/WebKit/+/108ccb442e40e9705d212e74c1f213e3b5a0ea05)).

### What the code does today

Checked 2026-12-21.

- **Keys.** Message keys are in Push only (`MeshChannelKey`, `PushLeaseService`, `push.json`, `Alerts.Read`,
  `SubscriptionService`). Everything else is a server's own key or a public key. The web app uploads a key in one place,
  `PushClient.cs` (`SealedPsk.Seal`); one contract record carries one, `PushLeaseBody`.
- **Channels in History.** `sync`, `status` and `page` are open to any proven identity that names a kept channel's id; a
  lease to an approved one; a keep to an admin. Ids are listed to admins and travel in access requests.
- **DMs.** History, the hub and Push name and address a DM by its two node numbers. A node number is the CRC-32 of the
  public key. A token is refused to a key whose node number an approved key holds (`AuthController`), so the weakness is
  on the unapproved side of a kept DM. `web/` messages are already served by key (`MayRead`).

### Measured

2026-12-21, BouncyCastle 2.5.1, a throwaway Blazor WASM app published in Release (interpreted and trimmed, as the client
is), headless Chromium on the development machine, three runs. A phone will be slower.

| Step | In the browser | On a server (.NET, warm) |
|---|---|---|
| Derive a channel's key pair (once a channel) | 30 ms the first time, 2 to 4 ms after | 0.1 ms |
| Sign a text or a certificate | 3 to 4 ms the first time, 1 ms after warm-up | not done there |
| Verify | 1 ms | 0.2 ms |
| For scale: the X25519 agreement a PKI DM already costs | 1.1 ms | |

### Abuse

| Abuse | What stops it |
|---|---|
| A non-member notifies a private channel | it cannot sign: no PSK, no signing key |
| Anyone notifies a public channel | approved senders only |
| A member notifies without a real text | nothing; it costs a publish, as a one-letter text does. The relay's publish budget paces it, the key is in the log, and a member can mute the node |
| A header copied to another packet or sender | the signature names the sender's key and the packet id; the relay stamps who sent it |
| The same packet again | the repeat check |
| Another web app reads the headers | the relay strips them |
| A radio login sends headers, or forges a DM's `from` | a radio's packet never alerts (today a forged DM can) |
| Someone who learned a channel's id downloads or keeps it | they have no certificate |
| A second key with a party's node number reads or is alerted for a web-to-web DM | the DM is its two public keys; the caller's proven key is neither |
| A certificate taken from someone else | it names one identity, and the token proves which identity is asking |
| A sender names a wrong recipient key in `app-to` | it only misfiles the sender's own packet: the key's node must be the packet's `to` |
| A weak PSK guessed from the public half | no worse than today: the old key id and any packet allow the same test |

### Release (after the user's go-ahead, not part of the run)

The new web app needs new things from every server: relay, then the store, then Relay Services, then the web app.

1. **Relay**: accept list and strip. Old apps send no headers, so nothing changes for them. It goes first for a second
   reason: until it strips, a header would reach every web app in the region.
2. **The store**: it files by the new buckets. Its restart empties the stored history, which is wanted here.
3. **Relay Services**: from its start no server holds a key. Until step 4 nothing alerts and an old app's requests are
   refused.
4. **The web app**, straight after. Every conversation has a new id, so each is kept again once and each device registers
   again.

**By hand** (user, 2026-12-21: there are no users yet, nothing is migrated and no code cleans up):

| Where | What | When |
|---|---|---|
| Relay Services | empty `Services:StateDirectory`: keeps, leases, subscriptions and `push.json`, all under old conversation ids | with step 3 |
| Backups and snapshots of the servers | delete old copies of `push.json`: they hold channel keys | with step 3 |
| Old builds on the three servers | none to delete by hand when each release is run with `KEEP=1` | steps 1 to 3 |
| The server setup script outside this repository | take `push.json` out if it names it | with step 3 |
| Every web app (each browser and installed app) | a fresh install: clear the site's data, so each starts with a new identity key and no saved state, and add the channels again | after step 4, before first use |

An app that still holds old saved state is not supported; what it does was not checked.

**Old code needs no `git reset` and no clean-up by hand.** Checked 2026-12-21 in `scripts/`:

- **Servers.** Each has a clone that checks out the new tag, detached (`release-tag.sh`), so a source file deleted in
  this release leaves the clone by itself. Each release is then published into a new, empty folder, so the running code never
  mixes with an older build. Build leftovers in the clone (`bin/`, `obj/`) are not shipped.
- **No fallback** (user, 2026-12-21). The scripts keep the last five builds for `--rollback`; an earlier build still has the
  key-holding code. Run each server release of this change with `KEEP=1`: the script then deletes every older build as soon as the
  new one is live, so there is nothing to roll back to. This release only: the scripts' default of five does not change.
- **This machine.** Switching or merging branches removes deleted tracked files. What git does not track stays and is
  harmless: `bin/` and `obj/` (rebuilt as needed), `publish/` (`release-client.sh` empties `publish/client` before each
  build), and the regression run's `run/` folders (a stack empties its own `state/` when it starts).

The release branch is deleted after it merges to `main` and before the tag is made, so the name is not ambiguous.

### Decided (user)

- 2026-12-20: no server keeps a key that can open a message, on disk or in memory. The admin management of channel keys
  goes with the keys. The old key file is deleted by hand, not by code. Invite links stay as they are, `?channel=` included.
- 2026-12-21: the whole application may change for this; nothing old has to keep working. Old state on the servers and in
  the web apps is cleaned up by hand; no code handles it. No fallback: everything no longer needed is removed.
- 2026-12-21: public keys may be on a server and on the wire; a private key and a channel's PSK may not. The VAPID key stays.
- 2026-12-21: the statement rides on the packet as headers that the relay strips for everyone but a service account. One
  path, no extra endpoint to protect, the relay's publish budget stays the one throttle.
- 2026-12-21: membership of a channel is shown by signatures made in the web app. The cost is negligible and the work
  moves from the server to the client.
- 2026-12-21: a radio's message never notifies, in a channel or a DM. A known gap, stated in the app in one place,
  Connection → Notifications.
- 2026-12-21: a channel notifies only while History keeps it. On a public channel only an approved user's text notifies.
  One bad entry refuses a whole registration.
- 2026-12-21: History, Access, the hub and Push serve members only, and this is built in this release, not later: it must be built
  right, doubling the work is fine, and with only testers the timing is the best there will be.
- 2026-12-21: a DM gets history and notifications only once the other person's key is known. A radio's DM stays filed by
  node number: radios must keep working, web to web comes first. An admin approves or denies; keeping on their own
  initiative goes.
- 2026-12-21: a web app's PKI packet without `app-to` is not stored: the ecosystem is under our control, every client is
  a fresh install with a new key, and nothing is kept compatible.
- 2026-12-21: this is its own release, on its own branch.
- 2026-12-21: yes to local commits on the work branches for the run (never pushed; the release commit stays the user's). The
  drafted texts are accepted: the "Messages from radios" row, the history notices, and the line for a DM whose other key
  is not known.

### Later, not in this plan

- **Real previews.** The sender could attach the text sealed with the channel or DM key, for the service worker to open.
  Asked for in this release and left out (2026-12-21): it is a feature of its own. The service worker cannot read the keys (they are
  in localStorage), so the app would keep preview-only keys in IndexedDB; the browser has AES-GCM, not the AES-CCM used
  elsewhere, so it needs a second sealed format; every lane changes again; the regression run cannot see a push's content
  today; and showing text on a lock screen needs a setting. Nothing in this release stands in its way.
- **Channels on `web/`.** The channel's public key could be an address (`web/1/{kind}/{channel key}/{from}`).
- **A radio's messages.** Two starting points, neither chosen: a connected member's web app reports a radio's channel
  text; a radio's DM alerts from its clear header as today (not exact).

### Open

Nothing. Every choice above is decided, the strip is proven, and the three drafted texts are accepted.
