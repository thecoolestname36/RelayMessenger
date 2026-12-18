# Split the relay: MQTT relay + Relay Services (Access, History, Push)

Status: **built** (2026-12-15), released as v3.0 and live since 2026-12-16; the branches named below are gone from
GitHub. "Deploy" below describes moving the old server; the live ones were set up fresh. "Decided" items are the user's decisions; the rest is proposal. Reviewed twice against `35c6215` and the firmware
checkout; the fixes are folded in. §0 (channels with no key) was decided after the second review. Accepted limits are under
"Known risks".

**How this plan is built:** §0–§4 are the specification. "Fan-out" (after §4) splits it into work packages for parallel
workers (Sonnet), after a serial wave in which the lead freezes the shared contracts. A worker reads its own package, the
spec sections the package names, "Worker rules" and the project `AGENTS.md` files, nothing else.

## Context

`RelayMessenger.Server` is one process holding the MQTT broker plus history, leases, approvals, admin and the
`relay/req` / `relay/resp` side channel. The push POC (`RelayMessenger.Push`, verified working) proved the other shape: a
separate service that is just an MQTT subscriber with its own HTTP API. This refactor applies that shape to everything
beyond relaying. It grew from an earlier draft photographed in `~/Downloads/refactor` (outside the repo).

- **Relay** (`RelayMessenger.Server.Relay`): only the broker. A web client talks to it as a radio does (`msh/`; since v3.1 also `web/`, see below).
- **Services** (`RelayMessenger.Server.Services`): one ASP.NET host composing Access, History and Push modules (a project
  each), room for more. A module that reads the mesh is its own MQTT client with a read-only service account.
- **Isolation:** Services down leaves chat, map and DMs working. The client reaches Services over REST and SignalR.
- **Radio safety becomes structural:** no server code puts stored history into the broker; it leaves only as an HTTPS response.

```
Browser ── wss /msh (msh/ and web/, X25519 proof, rate limited) ──► Server.Relay
   └───── https REST + SignalR /hub ──► Server.Services (Access, History, Push) ── MQTT, read-only accounts ──► Server.Relay
Radios ── tcp 1883 / wss (device login) ──► Server.Relay
```

Decided by the user:
- **Fresh projects.** Copy only what is kept; `RelayMessenger.Server` keeps running as the reference until the client has
  cut over, then it, `RelayMessenger.Push` and their tests are deleted. Never ship a dual-history state.
- **Notifications depend on history:** a chat can notify only while its history is kept. A DM has one switch (keeping it
  enables notifications); a channel needs history plus a push lease (with its key, if it has one). Trusted users do the enabling, for both DM members.
  Push also gains **direct-message notifications**. The per-channel ApiKey is dropped.
- Still deferred: per-IP limits, subscriber caps, position alerts, iPhone. Services sits behind a Cloudflare tunnel, so
  request-rate filtering is the firewall's job.
- **One class library per module**, one host, one process.
- **Channel keys are uploaded on enable:** the trusted user's device sends the PSK to Services with the push lease, with a
  low-key notice that the channel is then no longer end-to-end encrypted (§3).
- **A first DM from a radio or untrusted user does not alert** until a trusted member has turned history on for that DM.
  Accepted gap. No node-wide "all my DMs" lease: it would let strangers cause storage and alerts.
- **DMs work as in Meshtastic:** no message requests or approval step; a DM is sent and arrives, whatever the sender runs.
- **Keys still come only from node announcements;** Services never supplies one of its own.
- **A trusted user's node number is bound to their key** (a second key with the same node is refused a token).
- **`AutoApproveAccessRequests` is removed:** every approval is made by an admin.
- **Channels with no encryption get no history and no notifications** (§0). History never stores a plaintext packet.
- **A channel is its name and key,** not its 1-byte hash (§2 History, "Channel identity"). **One key per name and hash:**
  keeping history on a `(name, hash)` that another key already keeps is refused, and the user is asked to rename the
  channel. No `keyId` tag on published packets, since radios cannot carry it.
- **One refactor**, not split into separately merged stages.
- **A trusted (approved) user is cross-service**, so access is its own module.
- **Next refactor (after this is merged): SQLite** for history and push data. Not built now; storage is shaped for it.

Names line up with a later `Client.Core` / `.Web` / `.Android` split. The uncommitted Copy-button change in
`ConversationsView.razor(.css)` is unrelated: leave it alone.

## Corrections to the earlier draft

1. **Relay restart detection.** `MessageRouterService.ClaimNamesAsync` uses `RelayEpochMs` to re-announce our names when
   history was lost. History now lives in Services, so the epoch must come from Services (`epochMs`), not disappear with the
   CONNACK property. Null (Services off or unreachable) = compare names only, as today.
2. **Trust needs the key, not only a flag.** `relay-src = web-proven` does not say which key, and node = crc32(key) is
   forgeable. The relay also stamps `relay-key` (the proven public key); History matches it against admin/approved keys.
   Anything addressed to one user (hub groups, `AccessChanged`) is grouped by **key**, not node.
3. **Services clock vs relay clock.** `epochMs` and `asOfMs` are compared with relay times. Each module takes its offset
   from the CONNACK `server-time-ms` and reports both in relay time.
4. **Page authorisation.** `history.stream` was checked against the session's set; `/history/page` is stateless, so it
   must check every conversation itself: a DM only if it includes the token's node.
5. **Only `read` service accounts.** No `Access` field and no `readwrite` until something needs to publish (a publishing
   account reaches radios).
6. **No request-rate limiter** on `page`/`sync` (same reasoning as the push limits; this drops today's per-connection
   stream guard). Keep input caps a firewall cannot apply: page `limit` ≤ 500, 200 conversations, body size, lease and
   access-request caps. The relay's publish limiter stays.
7. **Accepted gap:** packets sent while History is disconnected from the relay are not stored (best effort; log the gap as
   `RelaySubscriber` does).

## 0. Channels with no encryption

No encryption = an empty PSK or the single byte `0x00` (`AA==`). Anyone can read and write them. **They get no history and
no notifications.** On the wire a radio sends them like any channel: the `encrypted` field with the channel hash
(`xor(name)`), only the bytes are not encrypted (`CryptoEngine::encryptPacket` does nothing without a key).
- **What counts as keyless:** `AA==` always; an empty PSK only on a primary channel. On a radio, a *secondary* channel with an
  empty PSK borrows the primary's key (firmware `Channels::getKey`, in released 2.7 too), so it is encrypted and its hash is
  `xor(its name) ^ xor(primary key)`. The client has no primary/secondary roles, but `ChannelLink` imports a Meshtastic
  `ChannelSet` (entry 0 = primary) and today takes a later entry's empty PSK as keyless. Fix with this work: an entry after
  the first with an empty PSK takes the first entry's key, as the firmware does (`ChannelLink_EmptySecondaryPsk_UsesThePrimaryKey`).
- **Plaintext also comes from encrypted channels:** a gateway with MQTT `encryption_enabled=false` uploads the messages it
  decrypted, so one message can arrive as an encrypted copy from one gateway and a plaintext copy from another. On such a
  copy the firmware puts the gateway's **channel slot index (0–7)** in `MeshPacket.channel`, not the hash
  (`Router.cpp` "store the index instead of the hash", `MQTT.cpp` `p->channel = ch.index`), so the hash cannot tell a
  keyless channel from an encrypted one.
- **History:** stores no plaintext packet at all, so a plaintext copy can never take an encrypted message's `(from, id)`
  slot. Keeping a keyless channel is refused (`409`), and the client never offers it.
- **Push:** ignores plaintext packets; a keyless channel cannot be push-leased.
- **Client:** History and Notifications are shown disabled on a keyless channel, with "This channel has no encryption, so
  the server does not keep its history or send its notifications." No key is uploaded and no popup is shown; an invite's
  `notify=1` is ignored for it.
- **Live messages: do as a radio does (client fix, in this refactor).** Today web and radios do not reach each other on a
  keyless channel (read from the code and firmware, not yet seen with a radio):
  - *Send:* the client publishes `decoded`, which a radio with the default MQTT `encryption_enabled=true` ignores
    (`MQTT.cpp` "Ignore decoded msg on MQTT, encryption enabled"). **Send as a radio does:** the `encrypted` field holding
    the unencrypted `Data` bytes, channel = `xor(name)`. That reaches every radio, whatever its MQTT setting.
  - *Receive the `encrypted` form:* `MeshPacketCodec` skips keyless channels there, so a default radio's messages are
    dropped. **Read it as a radio does:** for a channel held without a key whose hash matches, parse the bytes as they are.
  - *Receive the `decoded` form* (gateways with `encryption_enabled=false`): it carries the gateway's slot index, not the
    hash, so today's `c.Hash == packet.Channel` misses it. **Match as a radio does** (`channels.getByName`): by the
    envelope's `channel_id`, and only against a channel held **without** a key, so plaintext never lands in an encrypted
    channel. Still never as a DM text.
  - Tests: `KeylessChannel_SendsTheEncryptedFormWithTheNameHash`, `KeylessChannel_ReadsARadiosEncryptedForm`,
    `KeylessChannel_ReadsDecodedByChannelName_NeverIntoAnEncryptedChannel`; a regression row with a fake radio sending
    and receiving on a keyless channel, both MQTT settings.
  - History and Push are unaffected: History stores no `decoded` packet and refuses to keep a keyless channel; an
    `encrypted`-form keyless packet in the `(name, xor(name))` bucket of an encrypted channel whose key XORs to 0 is just
    unreadable to it, like the second-group case in Known risks.

## 1. `RelayMessenger.Server.Relay` (+ `.UnitTests`)

**Copy:** `Program.cs` (trimmed), `Hosting/*`, `Broker/*`, `Settings/RelayOptions.cs`, the identity-proof part of
`Access/RelayIdentity.cs`, `appsettings*.json` and the schema (trimmed), `AGENTS.md` (rewritten). That keeps Kestrel
`Web`/`Radio`, `OriginCheck`, device login, `PublishRateLimiter`, retain cleared, web QoS 1 → 0, `ForwardedWebPackets`.

**Not copied:** `History/*`, `RelayStateStore`, `AccessRequests`, `RelayAdmin`/`History` config, `relay/req`, CONNACK
`relay-access` and `relay-epoch-ms`.

**Change:**
- `TopicAcl`: publish and subscribe `msh/` only. (v3.1: `web/` joins it for a web session with a proven key and for the service accounts, [direct-delivery-plan.md](direct-delivery-plan.md).)
- `RelayGuards`: identity check yields `RelayIdentity { PublicKey, Node, Proven }`; no access levels, no state store.
- New `RelayStamp` (publish interceptor, `msh/…/2/e/…`): strip client `relay-*` properties; set `relay-time-ms` from
  a new `RelayClock` (extracted from `ConversationStore.NextStamp` / `NowUtc`: strictly increasing, whole milliseconds); set `relay-src` = `radio` (device),
  `web-proven` (+ `relay-key`; proven node == envelope `from`, via `MeshEnvelope.TryRead`) or `web`. Service accounts cannot
  publish, so they never get a stamp.
  `relay-src` and `relay-key` reach every subscriber (public keys are public): MQTTnet cannot change a message per receiver,
  and a second injected copy would be a second dispatch toward radios.
- CONNACK keeps `server-time-ms` (from `RelayClock`) and `rate-*`.
- Service accounts: `RelayAuth:Services: [{ Username, Password }]`. Checked before the device login (constant time) →
  `ClientKind.Service`: every publish refused (`NotAuthorized`), subscribe `msh/` only, no rate limit.

**Tests:** broker, guard, hosting and schema tests ported without history setup. `RadioSafety_*` carried over:
`ARetainedPublish…`, `AConfirmedWebPacket…QoS0…`, `APacketSentAgain…`, the auth-method/username and subscribe-outside-`msh/`
ones, `NothingIsSentOnConnect`. New: `RelayTopicsArePublishRefused`, `ServiceAccount_CannotPublish`,
`ClientCannotForgeRelayProperties`, `RelaySrc_ProvenOnlyWhenFromMatches`.
`ServiceAccount_CannotPublish` runs on **both** listeners (1883 and `/msh`) and covers a Will message. The relay refuses to
start if a service account has the device login's username. Keep `MaxPendingMessagesPerClient` at the old server's 2000 (MQTTnet's default is 1000; service
accounts take all of `msh/#`, and a full queue drops silently); log `QueuedApplicationMessageOverwrittenAsync` for them.

## 2. `RelayMessenger.Server.Services` (+ module libraries and tests)

```
Server.Services            host: Program.cs composes modules (one process, one systemd unit)
Server.Services.Common     relay connection, identity token + auth handler, errors, origin policy, hub base, contracts
Server.Services.Access     trusted users, admin keys, access requests
Server.Services.History    conversations, keep/leases, paging, ingest
Server.Services.Push       subscriptions, Web Push, ingest
```

- **A module references `Common` and `Shared` only**, never another module or the host. Cross-module needs are interfaces
  in `Common`, implemented by one module and wired by the host.
- Code goes into `Common` only when two modules need it.
- Each module has its own `.UnitTests` project; a small host suite covers composition, auth and end to end.
- Each module has one registration entry point (services, hosted services, `AddApplicationPart` for its controllers) and
  its own config section. `History` and `Push` have `Enabled`; `Access` is always on.
- Config order as the relay's (`appsettings`, environment file, `Local`, env vars, command line).

A full controller-based ASP.NET Core Web API, not the POC's minimal API in one file (decided).

**API standards** (apply to Auth, History and Push alike)
- Layout per module project: `Controllers/`, `Services/` (behind interfaces, hold all rules), `Storage/`, `Options/`,
  `Hosted/`. `Program.cs` only composes. One type per file.
- `[ApiController]` controllers that only bind, authorise, call a service and map the result: `AuthController`,
  `AccessController`, `AccessAdminController`, `HistoryController`, `LeasesController`, `HistoryAdminController`,
  `PushController`, `PushLeasesController`, `PushAdminController`.
- Routes under `/api/v1/`: `RelayServices:Url` is the origin only (`https://host`), and `/auth/…`, `/access/…`, `/history/…`,
  `/push/…` below are `{Url}/api/v1/…`, the hub `{Url}/api/v1/hub`.
- Request and response records in `Shared`, with DataAnnotations; automatic 400s. Every error is RFC 9457
  `ProblemDetails`, with one exception handler. Status codes as the POC (400, 401, 403, 413, 429).
- Identity tokens through a custom `AuthenticationHandler`; policies `Proven`, `Approved` (checked against the store at
  request time), `Admin`. No hand-read headers in controllers. Push uses them too; only its PSK proof is checked by a service.
- Options pattern with `IValidateOptions` + `ValidateOnStart` (replaces `PushConfig.Load`); generating a missing
  VAPID key is its own startup step that runs before validation.
- Push sending through a typed `HttpClient` (`IHttpClientFactory`, no auto-redirect); `TimeProvider` injected.
- Built-in OpenAPI document (`Microsoft.AspNetCore.OpenApi`), Development only; `/health/live` and `/health/ready`
  (relay connections up).
- `appsettings.schema.json` with a schema test, as the relay and client have; its own `AGENTS.md`.
- Tests: services unit-tested with Moq; controllers, auth policies and error shapes through `WebApplicationFactory`.

**`Common/`**
- `RelayConnection`: from Push `RelaySubscriber` (reconnect 1→30 s, keep-alive 30 s, gap logging), with a service-account
  login, `ws(s)://…/msh` or `mqtt://host:1883`, a client id per module, user properties passed to the handler.
- `IdentityChallenge`: Push `Challenges`, moved. `IdentityToken`: a proven answer (`RelayIdentityProof.Verify`) gives a
  short-lived HMAC bearer token `{key, node, exp}` for REST and the hub (`access_token`). The HMAC secret is per process, so
  the client proves again on any 401.
- `ITrustedUsers` (is this key admin / approved; implemented by Access) behind the `Approved` and `Admin` policies. Token
  issue refuses a key whose node belongs to a different trusted key (node = crc32(key) can be brute-forced).
- **Node binding** (one rule, three more places): an admin cannot approve a key whose node collides with a trusted key (the
  list flags it); Push re-checks the binding when it sends, so an older colliding subscription gets nothing; and a DM whose
  `from` is a bound node alerts only if `relay-key` is the bound key or `relay-src` is `radio`.
- `IKeptConversations` (is it kept, and an event when the last keeper goes; implemented by History, used by Push). With
  `History:Enabled` false, Push offers and alerts nothing but keeps its leases and keys.
- `IAccessSubscriber` (approved, revoked; implemented by modules that react). `IAccessRequestLookup` (pending / denied for a
  key; History and Push put it in statuses).
- `Services:AllowedOrigins`: a CORS policy, **plus** an origin middleware like the relay's `OriginCheckMiddleware` (CORS alone
  refuses nothing and does not cover WebSocket upgrades; unknown origin = 403, including `/hub`). Preflight allows `Authorization`; `access_token` in the hub's query string is kept
  out of the host's logs (`Microsoft.AspNetCore` at `Warning`, as the relay and the POC have, so the hosting log's
  "Request starting" line with the URL is not written; no HTTP-logging middleware). The tunnel's edge logs cannot be
  controlled, so there the token's short life is the protection.
- `/hub` (SignalR): token-authorised; groups = key and `admins`, plus the conversation groups set by `Watch(conversations)`
  (replaces the connection's set; at most 200; DMs only if they include the token's node; sent again after a reconnect). Capped
  connections per key (an input cap a firewall cannot apply). The hub never carries packets.

**Storage rules (all modules, for the SQLite step)**
- Each module owns its data behind its own repository interfaces; no module reads another's store.
- Repository methods are async with `CancellationToken` now, although the first implementations are memory or JSON.
- Contracts are query-shaped (`GetPageAsync(conversations, after, before, limit)`, newest first; add-if-new on
  `(conversation, from, id)`), not live collections or snapshots. Eviction stays inside the repository.
- Rules (e.g. "last keeper gone → purge") live in services, so a new repository cannot change behaviour.
- Contract tests run against the interface, so the SQLite implementation reuses them.
- No SQLite, EF or new storage packages in this refactor.

**`Access`**
- Admin keys (was `RelayAdmin`), approved users (`access.json`), pending and denied requests (memory, as today).
  `AutoApproveAccessRequests` is not carried over, with its on-the-spot approval, its tests and the client's handling of it
  (`RelayHistoryService`).
- `GET /access/me` → `admin` | `approved` | `anonymous` (replaces CONNACK `relay-access`);
  `POST /access/requests` with a module and subject (the conversation), shown to the admin and not acted on.
  One pending request per identity, as today, so the admin sees one chat even if the user asked on several; approval is for the
  user, so the client still adds leases for every chat it remembers asking about.
- `/access/admin/*`: list, approve, deny, revoke, clear-requests.
- **Approval grants trust only.** After `AccessChanged`, the client itself adds the leases for every chat where the user
  tapped "Ask the admin" (it remembers them). It does this on `AccessChanged` **and** whenever `/access/me` first shows
  approved, since the app may have been closed at approval. Revoke notifies `IAccessSubscriber`s: History removes the key's leases and
  purges; Push removes its leases.
- Hub: `AccessChanged` (the key's group; replaces disconnecting sessions), `AdminChanged(count)` (`admins`).

**`History`**
- Copy `ConversationStore` and the kept/lease half of `RelayStateStore` (`history.json`); turn the history rules of
  `RelayRequestHandler` into a transport-free `HistoryService`. Drop `HistoryWiring`, `MqttSessionSink`,
  `HistoryStreamer`, the ack window.
- Ingest: subscribe `msh/#`, keep `…/2/e/…` (v3.1: also `web/1/text/#` and `web/1/mode/#`, v3.2 `web/1/ack/#` too, then `web/1/react/#` for reactions, the sealed Direct messages, stored only when `relay-src` is `web-proven` and `relay-key` is the topic's `from`); store with the received `relay-time-ms`; a packet without it is not
  stored (a second clock would break `HoleBook`'s unique relay times). A `decoded` (plaintext) packet is never stored (§0). History
  trusts a packet when `relay-src` is `radio`, or `web-proven` with a `relay-key` that `ITrustedUsers` accepts. It now
  outlives the relay, so after a relay restart with a clock step back it stores `max(relay-time-ms, newest + 1)`.
- **Channel identity** (as Meshtastic: the firmware uses the hash only to pick keys to try, and Android identifies a
  channel by name and expanded PSK). `keyId` = the first 16 hex characters of `SHA-256(name length (4 bytes, big-endian) ‖ name ‖ expanded PSK)`,
  the construction of Android's `ChannelIdentity.token`; the client computes it, and it goes in the channel's conversation
  id beside name and hash (`ch:{hash}:{keyId}:{name}`). Keepers, leases, status, hub groups, access requests and purge-on-unkeep are all per
  `(name, hash, keyId)`, so one group never turns another's history or notifications on or off.
  - **Packet storage stays one bucket per `(name, hash)`:** ingest sees no key, as on the MQTT topic. A page is served only
    while the asked `keyId` is kept, and the client shows only what its key decrypts.
  - **One key per bucket:** a keep (lease or admin keep) on `(name, hash, keyId)` is refused with `409` while another `keyId`
    keeps that `(name, hash)`. The client shows "A channel named {name} is already keeping history on this server. Rename
    your channel (everyone in it, radios included, needs the new name) to keep its history." First to keep wins; an admin
    can unkeep. Channel names are on the MQTT topic anyway, so the refusal reveals nothing new. With this, purge-on-unkeep
    and admin purge both act on the one bucket of the one kept key.
  - The id text is `ch:{hash}:{keyId}:{name}` (at most 56 characters; the new type has its own parser, with the same 64-character cap as `ConversationId.TryParse`): a name may contain `:`, so it
    is parsed with a four-part split and the name last.
  - `keyId` needs a new type beside `ConversationId`, which stays the packet-storage key (and the old server's). The client
    maps a live packet's `(name, hash)` to its own `keyId`.
  - The client drops a decrypted text with an empty payload, as the push POC does: AES-CTR has no check of its own, so a
    wrong key can rarely parse.
- REST (records in a new `Shared/ServicesMessages.cs`, beside `RelayMessages.cs` until wave 5; `/auth/challenge` and `/auth/token` are
  `Common`):
  - `POST /history/sync` (was `history.set`) → statuses and `epochMs`. The statuses include every kept DM with the token's node, for **any**
    proven identity: today only approved users get these, so a recipient with no thread would be notified and load nothing.
  - `POST /history/page` `{conversations[{id, fromMs}], after, before?, limit}` → `{topic, payload, relayTimeMs}` newest
    first, `more`, `asOfMs`. The next page is asked only after the last was handled (replaces the window). v3.1 adds `nextBeforeMs` to the answer (the oldest relay time History read, minus 1, while `more`): the device goes on from it, also after an empty page, and a `web/` packet is given only to a token whose key is in its topic.
  - `GET/POST/DELETE /history/leases[/{conversation}]`
  - `/history/admin/*`: list, keep, unkeep, purge, clear-lease
- Auth: `sync` and `page` need a `Proven` token (stricter than today; our client always has a key). A DM only if it includes
  the token's node. Lease writes need `Approved`.
- Hub: `StatusChanged(id)` to the conversation's group, no body (`Mine` and `Request` differ per key); the client fetches
  the status.
- `epochMs` means "nothing older exists", a repository value (all `HoleBook.Connect` needs); it does **not** promise there are
  no gaps after it. It is the `server-time-ms` of History's first CONNACK (before that, `sync` and `page` answer 503 and the
  client retries); SQLite must redefine it, since a disk store survives restarts.
- `asOfMs` = the time of the last packet or successful ping from the relay (History pings every few seconds), in relay time:
  a half-open connection goes unnoticed for some 40 s, and a client must never close a hole History could not fill.
  `RelayConnection` resets its backoff after a clean close, to keep the gap after a relay restart short.

**`Push`** (rebuild `RelayMessenger.Push/Program.cs` to the standards above)
- `PushController` (`vapid`, `subscribe`, `unsubscribe`, `check`), `ISubscriptionService`/`SubscriptionStore`, `Alerts`,
  `MeshChannelKey`, `EndpointPolicy`, `WebPush`, `Vapid`, hosted relay ingest and `PushSender`. Storage follows the rules
  above. Uses `RelayConnection` with a service account.
- **A chat is push-enabled only while History keeps it** (`IKeptConversations`: a lease or an admin keep). Checked at
  send time, so a missed event cannot keep it on.
- **DMs have no push lease.** A kept DM is push-enabled; the history lease is the whole approval, for both members.
- **Channels also need a push lease** (`push.json`), which carries the key: a trusted user adds it, after the client has made
  sure history is kept (adding the history lease only if nobody keeps it). Without history the push lease is refused. When
  the last keeper removes their lease, notifications end for everyone, including whoever enabled them. A proven, untrusted
  user files an access request naming the channel; approval grants trust only, and the client then adds both leases.
- **Leaving a channel releases only your history keep** (removed, renamed, re-keyed, erase). The key stays while anyone
  keeps the history, so whoever enabled notifications can leave without ending them for the others. Turning them off for
  everyone is an explicit action (`DELETE /push/leases`, or an admin). Erasing the app also unsubscribes the device.
- **At startup** Push drops the leases of channels no longer kept (unless History is disabled), in case an event was missed.
- **The PSK is sealed to a one-time server key.** No new key pair is stored: the client takes a fresh `/auth/challenge`,
  whose one-time X25519 public key comes with an id from which `IdentityChallenge` re-derives the private key (in-memory
  secret, one minute). The client makes its own one-time pair and sends `{conversation, challengeId, clientPublicKey,
  sealedPsk}`; AES-CCM with an HKDF key (its own label, the challenge nonce as salt) and a random nonce sent with it; conversation and
  uploader's key as associated data. Challenge ids are stateless, so the server cannot enforce one use per challenge; the
  client makes a fresh pair per upload (tested), and the random nonce keeps a reused pair from reusing a nonce (a nonce
  derived from the same inputs as the key would repeat with it). A restart or expired id means a new challenge. What it
  buys is small: the PSK stays out of body logs at the TLS terminator. Cloudflare also serves the client, so it could
  change the app's code.
- **Upload checks:** `xor(name) ^ xor(expanded PSK)` must equal the hash in the conversation id; an empty or `0x00` key is
  refused (§0).
- **A channel lease carries the sealed PSK** (`POST /push/leases`); there are no channel keys in the Services
  config. Push holds `(name, PSK)`, computes the `keyId` from it (it must match the id's) and asks History about
  `(name, hash, keyId)`. Keys are stored in `push.json`
  (owner-only file), never logged or returned, and forgotten with the last lease, or when the channel stops being
  kept (Push drops its leases on that event).
  - `GET/POST/DELETE /push/leases[/{conversation}]`, `/push/admin/*` (list, clear-lease). `Approved` policy for adding.
- **Receiving** on a push-enabled chat needs a proven identity; a channel with a key also needs the PSK proof, and a DM is
  for its two members. A **trusted-only channel** also needs `Approved` (at subscribe and send time): this is every channel whose expanded key
  is one of the default-derived keys (a 1-byte PSK of 1–255, or the same key written out in full); there is no per-channel setting, since channels are no longer in config.
- **Revoke** removes the key's leases; a chat left with no history lease (or a channel with no push lease) stops alerting
  everyone. (Decided, option A:) if a revoked user held the channel's only push lease while others still keep its history,
  alerts stop, the status (fetched after `StatusChanged`) reads "history kept, notifications off", and any trusted member
  can enable them again by uploading the key (an admin keep alone holds no key). Leaving a channel is different: it keeps your push lease (above).
- **Per-channel ApiKey is removed**: no key generation, `KeyId` pruning or key config. The **PSK proof stays** (challenge
  from `/auth/challenge`), matched against the stored keys for that channel name. The new proof also covers the subscriber's identity key, so a
  seen `subscribe` cannot be replayed under another key (a new method beside `PushProof`, which the POC uses until wave 5).
- `subscribe` `{endpoint, p256dh, auth, challengeId, channels[{name, proof}], allDirects, mutedDirects[peerNode]}` replaces the whole
  registration; `allDirects` is filtered at send time, so a DM enabled later needs
  no re-registration. A channel is stored only once its key is leased (the proof cannot be checked before that), so the app
  registers again when a check shows a channel newly enabled; one enabled while the app is closed alerts from its next load.
  Entries not push-enabled come back as not enabled. `check` answers the same per conversation.
  `allDirects`: every push-enabled DM including this node alerts, minus `mutedDirects[]`, so a DM a trusted sender leased
  alerts without the recipient choosing it.

**Alerts**
- *Channel* (as the POC): decrypt with the leased keys of push-enabled channels; plaintext packets are ignored (§0); text only;
  a broadcast alerts all subscribers but the sender, a directed text only its target.
- *Direct on `web/` (v3.1):* Push also subscribes `web/1/text/#` (not `mode` or `ack`) and alerts only the subscription whose key is the topic's `to`, under the same rules as a PKI DM.
- *Direct, PKI:* subscribe `msh/{region}/2/e/PKI/#`. The service cannot decrypt, so it uses the outer packet: `to` = a
  subscriber with `allDirects` and that DM not muted, and the `{from, to}` DM push-enabled. Alert **only when `relay-src` is `radio` or
  `web-proven`**, so an unproven web session cannot forge alerts.
  - No `priority` filter: it is not in the radio header, so ACKs relayed by radios arrive with it unset. Cost: spare
    alerts, never hidden ones. Firmware sends everything except traceroute, NodeInfo, routing and position over PKI, so
    telemetry, waypoints, key verification and remote admin to a web user also alert. Our web ACKs go to the radio sender,
    which is not a subscriber. Check against a capture from released firmware.
- *Direct, channel-encrypted* (a radio with no key for the recipient; the web client always uses PKI): it is filed in the
  **channel's** history, not the DM's, so it follows the channel's rules and alerts only its target. The payload names the
  sender, so the tap opens the DM thread, where the app shows it.
- AES-CCM (`use_aead`) channels are not supported by the client or Push, so they do not alert. Out of scope.
- Dedupe on `(from, id)` as today.
- Payload `{v, kind: "dm", from: "!xxxxxxxx"}`, so a tap opens that thread. Title "Direct message", body "New message";
  one notification per sender. This relaxes the POC's "no node id" rule for DMs (the payload is end-to-end encrypted to
  the browser).
- A first DM alerts a recipient whose device has notification permission; without it, no push is possible.

**Tests:** split across the module projects: `ConversationStoreTests`, `RelayStateStoreTests`, `LeaseAndApprovalTests`
(Access and History halves), the history end-to-end tests (rewritten over REST; `HistoryStreamerTests` dropped, paging tests instead) and all Push tests; `TestRelay` runs the new
relay in process. New: `ServicesNeverPublish` (extend the assembly scan in `RelayConnectionTests`),
`ServicesDown_RelayStillRelays`, `HistoryStoresRelayTime_NotItsOwn`, `TrustFollowsApproval`,
`Page_RefusesAnotherNodesDirect`, `Revoke_RemovesLeasesAndPurges`, `PushLease_RequiresTrust`,
`DmLease_CoversBothMembers`, `Revoke_DisablesPushForTheConversation`, `Dm_AlertsOnlyTheRecipient`, `UnkeptChat_NeverAlerts`, `Unkeep_DropsChannelKeys`,
`SecondKeyForATrustedNode_IsRefused`, `Dm_UnprovenWebSourceNeverAlerts`,
`PagedPacket_NeverTriggersAckPositionOrNodeInfoReply` (client; the MQTT replay tests that covered this are deleted),
`Hub_NeverCarriesPackets`,
`History_NeverStoresPlaintext`, `KeylessChannel_CannotBeKeptOrLeased`, `Push_IgnoresPlaintext`,
`Approval_RefusesACollidingNode`, `UnboundKey_GetsNoAlerts`, `ForgedSender_ForATrustedNode_NeverAlerts`,
`HistoryDisabled_KeepsChannelKeys`, `ChannelKey_IsNeverReturnedOrLogged`, `ChannelKey_UploadIsSealed_AndBoundToUploaderAndChannel`, `ChannelKey_UploadNeverReusesAPair`, `LastLeaseRemoved_ForgetsTheKey`, `UntrustedRecipient_IsToldOfADmKeptForThem`, `HeldDm_ShowsWaiting_AndAsksOnce`, `LeavingAChannel_KeepsOthersNotified`,
`Keep_RefusesANameAndHashKeptByAnotherKey`, `Keep_SameKeyAgain_IsAccepted`, and an assembly-reference test for the module rule.

## 3. Client

- `RelayServices:Url` replaces `PushService:Url` (push at `{Url}/api/v1/push`); empty = every services feature invisible, as
  `NotificationService.IsAvailable` does now. Update `appsettings.json`, schema, `AppSettingsSchemaTests`.
- `MqttService`: remove `SendRelayRequestAsync`, `relay/resp`, the replay/manual-ack path, `RelayAccess`, `RelayEpochMs`.
  Keep `RelayAuthHandler`, `rate-*`, `server-time-ms`, live `relay-time-ms`.
- New `RelayServicesClient` (behind an interface): token (re-proved on expiry or key change), `HttpClient` with timeouts,
  `HubConnection` (`Microsoft.AspNetCore.SignalR.Client`, auto reconnect); `IsAvailable`, `IsReachable`, `Access`, `EpochMs`.
  Access requests and approvals call `/access/…`; history calls `/history/…`.
- The history connect sequence and the name re-announce run again on hub reconnect and whenever `/history/sync` returns a
  new epoch, not only on MQTT connect: Services can restart while the MQTT session stays up. An unreachable Services is
  retried.
- `RelayHistoryService`: same public API over REST; access from `/access/me` + `AccessChanged`.
- `HistorySync`: `HoleBook` unchanged; set → `/history/sync`; stream → page loop, newest first; statuses from the hub;
  hidden cancels, visible resumes.
- `MessageRouterService`: pages go to `HandleRawAsync(…, replayed: true)` (same dedupe, never reply to replayed); epoch for
  name announcement from Services.
- Gate on `IsAvailable`: `ConnectionView` (sync, access, Admin), `HistorySection`, `HistoryControls`,
  `ChannelEditor`/`ChannelJoinDialog` release warnings, map and thread clouds, `Index` sync arrows, `NotificationRow`.
  Configured but unreachable = one "Relay Services offline" state.
- `PushClient`: base `{Url}/api/v1/push`, identity token, `/auth/challenge` for PSK proofs.
- **Encryption notice (decided):** enabling a channel sends its PSK to Services, and the user is told in a calm,
  unobtrusive way (small secondary text; no warning colour or icon, no extra confirmation step): "Notifications store this
  channel's key on the server, so the channel is no longer end-to-end encrypted."
  - In `NotificationRow`, before enabling and for as long as the channel is enabled, so members who joined later see it too.
  - In the `NotificationAsk` popup when the tap leads to the key being uploaded (Allow that adds the lease, or Ask the admin
    on a channel not yet enabled).
  - Not on DMs (no key is uploaded), public-key channels (anyone has the key) or unencrypted ones; the last two show their
    own reason.
- Remove `ChannelConfig.PushKey`, the key field and key states in `NotificationRow`. `Notify` stays.
- **History is off by default, DMs included.** A trusted user turns it on (before the first message or later). On a DM that
  alone makes notifications available to both members, on by default for each: the recipient has nothing to enable. Nothing
  adds a lease by itself on send.
- **Settings for one chat:** history is the parent control, and the notification row depends on it. On a DM and a channel alike,
  my notification switch turns notifications off (and on again) for me while history stays kept. Removing the last history
  lease ends them for everyone. Enabling a channel's notifications turns its history on; the row says so.
- **A DM that cannot be read yet** (the sender's key is unknown; radios included): the app already holds it. Instead of
  showing nothing, the thread has one line, "Waiting for their node info", and the app asks the sender for it, once per
  sender (`RequestUserInfoAsync`: a new live packet, not an answer to a stored one). It is answered when the sender is
  online on a shared channel. The recipient already takes part, since the sender needed their key.
- **`NotificationAsk` popup** (Allow / Skip), following `LocationSharingService.BeforeAdding/AskIfNeeded` and
  `Shared/LocationAsk.razor`, queued after the location ask:
  - after saving an imported channel whose switch is on (`notify=1`);
  - on opening a push-enabled DM while permission is still `default`.
  - **Trust flow inside it:** if the chat needs trust this user lacks (trusted-only channel, or a chat not yet enabled),
    the button is **Ask the admin**. That tap also requests the browser permission, so approval (`AccessChanged`) registers
    with no further tap. A trusted user's Allow on a chat not yet enabled adds the history lease (and, on a channel,
    the push lease).
  - **Asked once per chat.** Shown, then remembered (stored per conversation), whatever the answer. **Skip turns that
    chat's notifications off** (DM: muted, so a later permission from another chat does not switch it on; channel: switch
    saved off). Only the chat's settings page offers it again, and can turn it on or off at any time.
  - Permission already granted and nothing else needed = no popup, just register.
- Invite `&push=<key>` becomes `&notify=1` (`ChannelLink`, join dialog, share dialog), written when the sharer has
  notifications on. It only presets the switch on the invite page, shown before Join; it grants nothing, files no access
  request and never turns a switch off.
- **Settings pill** (`ConversationsView`, channel and DM): a notification bell beside the history cloud (and the position
  pin on channels), before the gear. Filled = on, outline = something needed, crossed out = off or blocked; its text joins
  the pill's `aria-label`. Hidden without `RelayServices:Url`.
- `NotificationRow` works like `HistoryControls`: enable/stop for this chat (trusted), **Ask the admin** (untrusted),
  pending / denied, then my own "Enable notifications" switch once the chat is enabled. On a DM the History switch is
  what enables them for both; this row is my own on/off switch, available whenever history is kept. `AccessChanged` adds the asked-for
  leases and re-registers. Admin lists show which module and chat a request is for.
- **Trusted-only channels say why:** the row (and the popup) shows, to trusted and untrusted users alike, "This channel uses
  a public key that anyone knows, so only approved users can get its notifications." (A channel with no key is not
  trusted-only: both switches are disabled with the §0 text.) `check`
  returns `trustedOnly` per channel so the client never guesses.
- The row is on the channel page and the **DM settings page**, next to History (Keeper). That page opens on a fresh DM, so
  push can be enabled **before the first message** (no lease or switch may depend on a stored message or a thread
  existing on the other side). DM mutes are stored per conversation. A **Notifications on this device**
  switch in Settings (auto-saved) turns everything off and clears the browser subscription; turning off single chats keeps
  the registration, so new DMs still arrive.
- `service-worker.js`: `dm` kind; click opens the sender's thread (`OpenLink` takes a direct conversation id).
- Tests: update `MqttService_RelayTests`, `MqttService_HistoryTests`, `HistorySyncTests`, `RelayHistoryServiceTests`,
  `PushClientTests`, `NotificationServiceTests`, name-announce tests (Moq on our interfaces).

## 4. Scripts, regression, docs

- `scripts/release-relay.sh`: new project path and DLL; no `History__StateFile`.
- `scripts/release-push.sh` → `release-services.sh`: unit `relaymessenger-services`, `STATE_DIR` with `access.json`,
  `history.json`, `push.json` and `subscriptions.json`, settings `RelayMessenger.Server.Services/appsettings.Production.json`.
- Regression: `start-relay.sh`/`start-stack.sh` also run Services (service account on the relay, admin key on Services,
  its own port per group in `run-all.sh`); `lib.mjs` redirects the Services port; `29-relay-restart` also restarts
  Services; new `37-services-down.mjs`; update `REGRESSION.md`. The harness speaks `relay/req` too (`WebSession.cs`,
  `WebCommands.cs` `weblease`, `Program.cs`, `25`, `30`, `33`, and the `REGRESSION.md` rows that describe them): port it to REST.
- Push has no regression today, and headless Chromium likely cannot get a real subscription: use a stubbed subscription and
  a fake push endpoint.
- Docs: `docs/architecture.md`, `README.MD`, root and area `AGENTS.md` (critical files, new `RadioSafety` list), mark the `relay/req` parts of the history-sync and push plans superseded.

## Fan-out (work packages)

New contracts are added **beside** the old ones (`PushMessages`, `RelayMessages`), which the old server, client and
regression harness keep using until wave 5. Every wave ends with the whole solution building with 0 warnings and every
test project green. ~~Save this plan as `docs/relay-services-plan.md`.~~ Done.

### Before fan-out (done)

- Revoke: option A (§2 Push, "Revoke"), and revoking still purges history only that user kept. Package D builds it.
- Worker mode below approved by the user.
- The Copy-button change is committed on `push-notifications` (`4ffc449`); `relay-services` is cut from it.

### Worker mode

- Each worker runs in its **own git worktree** (`isolation: "worktree"`) on a local branch `fanout/<package>` cut from the
  integration branch `relay-services` (cut from `push-notifications` at `4ffc449`; wave 0 lands on it first). One worktree each, because parallel
  `dotnet build`s in one tree race on the `obj/` folders of shared projects (`Shared`, `Common`).
- A worker commits only on its own `fanout/` branch. The lead merges each finished branch into `relay-services`, builds
  and runs the tests. Nothing is pushed; `push-notifications` changes only when the user asks.
- Model: Sonnet for packages; the lead (this session's model) does waves 0 and 2, every merge, and every change to a
  frozen contract.

### Worker rules (put in every brief)

1. **Write only your owned paths** (ownership lasts for your wave; a later wave may own the same file). Read anything except `bin/`, `obj/`, `.git/`, `TestResults/`, `wwwroot/_framework/`.
   `RelayMessenger.sln`, every `.csproj` you do not own, `RelayMessenger.Shared/` and `RelayMessenger.Server.Services.Common/`
   are frozen: if one needs a change, stop that part and report the exact change wanted.
2. **Contracts are frozen** (wave 0 list). Use the names, routes, records, user-property names and hub method names as
   written. Never add a public type to `Shared` or `Common`.
3. **Radio safety** (root `AGENTS.md`): nothing in Services publishes to MQTT; stored packets leave only as an HTTPS
   response; no code path may hand a stored packet to the broker.
4. **Port, do not invent:** where the package says "from X", copy X and adapt it; keep its tests' intent.
5. Tests named in your package are required, with those exact names; add others as needed. Mock our own interfaces with
   Moq, never `MqttClient`.
6. Build and test only your projects, with explicit paths:
   `dotnet build <your>.csproj --nologo -v normal` and `dotnet test <your>.UnitTests/<your>.UnitTests.csproj --nologo -v normal`.
   Done = 0 warnings, all green.
7. No packages beyond those the package names. No SQLite or EF.
8. **Report:** files changed, tests added, anything in the spec you could not follow or found wrong (with file and line),
   and every frozen-contract change you need. Do not guess past a contradiction: report it.

### Wave 0: contracts and scaffolding (lead, serial)

Creates every project so each later package owns whole folders, and freezes what two packages share. Ends with a green
build in which the new projects compile with stubs.

- **Projects** (added to `RelayMessenger.sln`, `net10.0`, `Nullable`, 0 warnings, `InternalsVisibleTo` for their test
  project): `RelayMessenger.Server.Relay`, `RelayMessenger.Server.Services` (host), `…Services.Common`, `…Services.Access`,
  `…Services.History`, `…Services.Push`, each with a `.UnitTests` project (xUnit, Moq, `Microsoft.AspNetCore.Mvc.Testing`).
  References as §2: modules → `Common` + `Shared`; host → all modules; relay → `Shared`. Package references settled here
  (MQTTnet and Meshtastic at today's versions, the `Tmds.DBus` pin, `Microsoft.AspNetCore.OpenApi`, SignalR client in the
  client).
- **`Shared`, complete with tests** (`RelayMessenger.Shared.UnitTests`):
  - `ServicesMessages.cs`: every request and response record of §2 (auth, access, history, push, admin), with
    DataAnnotations and the input caps of correction 6.
  - `ServicesRoutes` (every route string under `/api/v1/`), `ServicesHub` (hub path, method names `AccessChanged`,
    `AdminChanged`, `StatusChanged`, `Watch`, group names).
  - `RelayProperties`: the user-property names and values (`relay-src` = `radio` | `web-proven` | `web`, `relay-key`,
    `relay-time-ms`, `server-time-ms`).
  - `ChannelKeyId` and the channel conversation id `ch:{hash}:{keyId}:{name}` with its parser (§2 History, "Channel
    identity"); test vectors computed against Android's `ChannelIdentity.token`.
  - The sealed-PSK format (§2 Push, "The PSK is sealed…"): seal on the client side, open on the server side, in one type so
    both use the same bytes; the new PSK proof that covers the identity key.
- **`Common`, interfaces and constants only:** `ITrustedUsers`, `IKeptConversations` (with the last-keeper event),
  `IAccessSubscriber`, `IAccessRequestLookup`, `IRelayPacketHandler` and the `RelayPacket` record (topic, payload, user
  properties, received time), auth scheme and policy names (`Proven`, `Approved`, `Admin`), the claim names in a token
  (`key`, `node`), and the module registration shape (`IServiceModule` or one extension method per module, stubbed).
- **Client interfaces only:** `IRelayServicesClient` (§3: `IsAvailable`, `IsReachable`, `Access`, `EpochMs`, token, hub
  events) and the notification-ask service interface, so waves 3 and 4 run side by side.
- Then freeze. A later contract change is made by the lead on `relay-services`, and every open
  worker is told.

### Wave 1: five packages in parallel

**A. Relay** — spec §1. Owns `RelayMessenger.Server.Relay/`, `RelayMessenger.Server.Relay.UnitTests/`.
- From `RelayMessenger.Server`: `Program.cs` (trimmed), `Hosting/*`, `Broker/*`, `Settings/RelayOptions.cs`, the
  identity-proof part of `Access/RelayIdentity.cs`, `appsettings*.json` (not `Local`, not `Production`), the schema,
  `AGENTS.md` (rewritten for the relay). New: `RelayStamp`, `RelayClock` (from `ConversationStore.NextStamp`/`NowUtc`),
  service accounts, the start-up refusal of a service account with the device login's name, `MaxPendingMessagesPerClient`
  2000 with the overwrite log.
- Tests: port `TopicAclTests`, `RelayGuardsTests`, `HostingEndpointsTests`, `RelayHostTests`, `DiSmokeTests`,
  `AppSettingsSchemaTests` and the `RadioSafety_*` tests named in §1 without history; new `RelayTopicsArePublishRefused`,
  `ServiceAccount_CannotPublish` (both listeners, and a Will), `ClientCannotForgeRelayProperties`,
  `RelaySrc_ProvenOnlyWhenFromMatches`. Also a `TestRelay` helper (in-process relay with a service account) that the lead
  later copies into the Services tests.

**B. Common, host and Access** — spec §2 (module rules, API standards, Common, Access, storage rules). Owns
`RelayMessenger.Server.Services/`, `…Services.Common/` (implementations; the wave 0 interfaces stay frozen),
`…Services.Access/`, and their `.UnitTests`.
- Common: `RelayConnection` (from Push `RelaySubscriber`, with the backoff reset after a clean close), `IdentityChallenge`
  (from Push `Challenges`), `IdentityToken`, the authentication handler and policies, node binding at token issue,
  ProblemDetails and the exception handler, CORS plus the origin middleware (unknown origin = 403, `/hub` included), the hub
  (`Watch`, groups, connection cap per key), health endpoints, OpenAPI in Development.
- Host: `Program.cs` composes; config order as the relay's; options validated at start-up; `appsettings*.json`, schema
  and schema test; `AGENTS.md`. Modules are registered through the wave 0 shape; History and Push stay stubs here.
- Access: from `RelayStateStore` (approved half), `AccessRequests`, `RelayAdminOptions`; `AccessController`,
  `AccessAdminController`, `AuthController`; `access.json`; no auto-approve.
- Tests: `SecondKeyForATrustedNode_IsRefused`, `Approval_RefusesACollidingNode`, `TrustFollowsApproval` (Access half),
  `Hub_NeverCarriesPackets`, the Access half of `LeaseAndApprovalTests`, auth policy and error-shape tests through
  `WebApplicationFactory`, `RelayConnection` tests from Push `RelayConnectionTests`.

**C. History** — spec §0 (History), §2 History, storage rules. Owns `…Services.History/` and its `.UnitTests`.
- From `ConversationStore`, the kept/lease half of `RelayStateStore`, and the history rules of `RelayRequestHandler`
  (into a transport-free `HistoryService`). Ingest is an `IRelayPacketHandler`; its tests feed `RelayPacket`s, so the
  package needs no running relay. `HistoryController`, `LeasesController`, `HistoryAdminController`, `history.json`,
  `IKeptConversations` implementation, `IAccessSubscriber` (revoke removes leases and purges), `epochMs` and `asOfMs`
  (the ping), the one-key-per-bucket `409`.
- Tests: port `ConversationStoreTests`, `RelayStateStoreTests` (history half), the History half of `LeaseAndApprovalTests`;
  new paging tests replace `HistoryStreamerTests`; `HistoryStoresRelayTime_NotItsOwn`, `Page_RefusesAnotherNodesDirect`,
  `Revoke_RemovesLeasesAndPurges`, `DmLease_CoversBothMembers`, `History_NeverStoresPlaintext`,
  `KeylessChannel_CannotBeKeptOrLeased` (History half), `Keep_RefusesANameAndHashKeptByAnotherKey`,
  `Keep_SameKeyAgain_IsAccepted`, `UntrustedRecipient_IsToldOfADmKeptForThem`, repository contract tests.

**D. Push** — spec §0 (Push), §2 Push and Alerts, storage rules. Owns `…Services.Push/` and its `.UnitTests`.
- Rebuild `RelayMessenger.Push/Program.cs` into the module layout: `PushController`, `PushLeasesController`,
  `PushAdminController`, subscription service and store, `Alerts`, `MeshChannelKey`, `EndpointPolicy`, `WebPush`, `Vapid`
  (generated before validation), typed `HttpClient` sender, ingest as an `IRelayPacketHandler`, `push.json` (owner-only)
  and `subscriptions.json`. Uses `IKeptConversations`, `ITrustedUsers`, `IAccessSubscriber` through Moq in its tests.
  Opens sealed PSKs with the wave 0 type. The revoke rule as decided before fan-out.
- Tests: port `AlertTests`, `ApiTests` (over controllers), the PSK-proof part of `ChallengeTests` (B ports the
  challenge part), `ConfigTests`, `WebPushTests`; drop `AnonymousSubscriptionSpikeTests` unless still meaningful (report it).
  New: `PushLease_RequiresTrust`, `Revoke_DisablesPushForTheConversation`, `Dm_AlertsOnlyTheRecipient`,
  `UnkeptChat_NeverAlerts`, `Unkeep_DropsChannelKeys`, `Dm_UnprovenWebSourceNeverAlerts`, `Push_IgnoresPlaintext`,
  `KeylessChannel_CannotBeKeptOrLeased` (Push half), `UnboundKey_GetsNoAlerts`, `ForgedSender_ForATrustedNode_NeverAlerts`,
  `HistoryDisabled_KeepsChannelKeys`, `ChannelKey_IsNeverReturnedOrLogged`,
  `ChannelKey_UploadIsSealed_AndBoundToUploaderAndChannel`, `LastLeaseRemoved_ForgetsTheKey`,
  `LeavingAChannel_KeepsOthersNotified`.

**E. Client: channels as a radio does them** — spec §0 ("What counts as keyless", "Live messages"). Independent of the
services. Owns `RelayMessenger.Client/Services/Mesh/MeshPacketCodec.cs`, `RelayMessenger.Client/Services/ChannelLink.cs`,
`RelayMessenger.Client.UnitTests/MeshPacketCodecTests.cs`, `…/ChannelLinkTests.cs`.
- Tests: `KeylessChannel_SendsTheEncryptedFormWithTheNameHash`, `KeylessChannel_ReadsARadiosEncryptedForm`,
  `KeylessChannel_ReadsDecodedByChannelName_NeverIntoAnEncryptedChannel`,
  `ChannelLink_EmptySecondaryPsk_UsesThePrimaryKey`. Check every expectation against `~/git/meshtastic/firmware`
  (`MQTT.cpp`, `CryptoEngine.cpp`, `Channels.cpp`), cited in the test.

### Wave 2: integration (lead)

Merge A–E into `relay-services`. Wire History and Push into the host; copy A's `TestRelay` into a host test suite
(`RelayMessenger.Server.Services.UnitTests`) and write the end-to-end tests: `ServicesNeverPublish` (assembly scan over
every Services assembly), `ServicesDown_RelayStillRelays`, `TrustFollowsApproval` end to end, the module-reference test,
and `HistorySyncEndToEndTests` rewritten over REST. Fix what the merge shows; a fix inside a package's folder may go back to
that package's worker with the failing test.

### Wave 3: three packages in parallel

**F. Client services** — spec §3 (everything not UI). Owns `RelayMessenger.Client/Services/` except the files H owns
(`NotificationText.cs`, `HistorySyncText.cs`, `ChannelLink.cs`, `ChannelInvites.cs`); `RelayMessenger.Client/Options/`, `Program.cs`,
`appsettings.schema.json`, `wwwroot/appsettings*.json`; the matching test files.
- `RelayServicesClient` (the wave 0 interface), `MqttService` without `relay/req`, `RelayHistoryService` and `HistorySync`
  over REST and the hub, `MessageRouterService` (paged packets as replayed, epoch from Services, the once-per-sender
  NodeInfo request for unreadable DMs), `PushClient` (sealing with the wave 0 type), `NotificationService`, the
  reconnect and new-epoch re-run.
- Tests: update the files named in §3; new `PagedPacket_NeverTriggersAckPositionOrNodeInfoReply`,
  `ChannelKey_UploadNeverReusesAPair`, the router half of `HeldDm_ShowsWaiting_AndAsksOnce`.

**G. Regression harness and scripts** — spec §4. Owns `RelayMessenger.RegressionTests/` (C# harness, `scripts/`,
`REGRESSION.md`, `AGENTS.md`) except `browser/`, and `scripts/release-*.sh`.
- Stack scripts run relay plus Services (service account, admin key, per-group ports in `run-all.sh`); harness ports
  `relay/req` use to REST (`WebSession.cs`, `WebCommands.cs` `weblease`, `Program.cs`); a fake push endpoint and stubbed
  subscription; `release-relay.sh`, `release-services.sh` (replaces `release-push.sh`).
- Done = the stack starts and stops with the scripts, and the harness commands work against it from the command line.

**H. Notification and history UI** — spec §3 (UI bullets), §0 (client text). Owns `RelayMessenger.Client/Shared/`,
`Views/` (except `ConversationsView.razor(.css)`, wave 4), `Pages/`, `wwwroot/service-worker.js`, `wwwroot/js/`,
`Services/NotificationText.cs`, `Services/HistorySyncText.cs`, `Services/ChannelLink.cs` and `Services/ChannelInvites.cs`
(invite `notify=1`; E's wave 1 change is already merged), the UI test files.
- Against the wave 0 client interfaces: gating on `IsAvailable`/offline, `HistoryControls` and `NotificationRow` (history
  as parent, the encryption notice, trusted-only and keyless reasons, the rename message on `409`), `NotificationAsk` popup,
  invite `notify=1`, the device switch in Settings, the waiting line for unreadable DMs, admin lists by module and chat,
  service-worker `dm` kind and `OpenLink`.

### Wave 4: client together, browser regression (lead, then one worker)

- Lead merges F, G, H; adds the settings-pill bell in `ConversationsView`; builds; runs the client tests.
- **I. Browser regression** (worker, after the merge). Owns `RelayMessenger.RegressionTests/browser/` and the
  `REGRESSION.md` rows for it: port `25`, `30`, `33`; `29-relay-restart` restarts Services too; new
  `37-services-down.mjs`; rows for use cases 1 and 2, a public-key joiner (Ask the admin and the reason), a keyless channel
  (both switches disabled, its reason; and the fake-radio keyless send and receive under both MQTT settings), the rename
  message, a skipped chat never asked again. Each new test must fail on the old behaviour.
- Lead runs the full regression (`scripts/run-all.sh`, in the background, no edits meanwhile) and the hand checks under
  Verification.

### Wave 5: removal and docs (lead)

Delete `RelayMessenger.Server`, `RelayMessenger.Push`, `PushMessages`, `RelayMessages`, `PushProof` (old method), their
tests and solution entries. Docs: `docs/architecture.md`, `README.MD`, root and area `AGENTS.md` (critical files, the new
`RadioSafety` list, "Services holds channel PSKs" replacing "the server never sees keys or plaintext", and the Shared
"never mesh data" line, since `/history/page` carries packets); mark the `relay/req` parts of the history-sync and push
plans superseded. Final full build, every test project, full regression. Then report to the user; merging into
`push-notifications` and committing there wait for the user.

## Deploy (by the user; nothing is deployed as part of this work)

Relay, Services and client are switched together (no `relay/req`; Services cannot ingest before the new relay is up). On
the server:

1. Create the two `appsettings.Production.json` files in the new project folders (relay: add the service accounts; admin
   keys move to Services; keep the VAPID private key in the Services settings, set `Services:AllowedOrigins` (empty refuses all) and the service
   credentials on both sides; never reuse the device login, or Services becomes a radio that can publish).
2. Split `leases.json` once by hand into `access.json` (approved) and `history.json` (kept, leases) in the Services
   `STATE_DIR`, leaving out any approved entry with `"by": "auto"` and its leases. Carry over DM leases only: channel keeps
   and leases have no `keyId` and cannot be converted, so they are added again in the app. Old `subscriptions.json` is not carried over: devices register again at the next app load.
3. Disable the `relaymessenger-push` unit and add a tunnel hostname for Services, **without** client-certificate requests
   (the Cloudflare mTLS setting that broke wss on the relay would break SignalR).
4. Set `RelayServices:Url` in the client's production config.

## Verification

- `dotnet build RelayMessenger.sln --nologo -v normal`: 0 warnings.
- `dotnet test` on `Server.Relay.UnitTests`, `Server.Services.UnitTests` and each module's, `Client.UnitTests`, `Shared.UnitTests`.
- Full regression `RelayMessenger.RegressionTests/scripts/run-all.sh` (identity, relay and history all change).
- By hand on the local stack: relay alone with empty `RelayServices:Url` shows chat/map/DMs and no history or notification
  UI; with Services, keeper and admin work, history loads after reload, a push-enabled channel and DM alert their members and revoking the only leaseholder stops them; killing Services mid-load leaves
  chat working, shows offline, then recovers; a radio on 1883 never receives stored packets.

## Use cases this must satisfy (user)

1. **Trusted user DMs someone:** they turn history on for the DM, and notifications are then on for both by default; the
   recipient does not choose per DM. Their device must have granted permission once (browser rule), from any earlier chat
   or the popup.
2. **Pre-approved group:** a trusted user creates a channel (private PSK), enables notifications (which keeps history),
   shares the invite. Everyone joining
   gets notifications with one Allow tap, no admin involved.

Regression and unit tests cover both, plus: a joiner of a public-key channel gets Ask the
admin and the reason; an unencrypted channel offers neither history nor notifications and says why; a skipped chat
is never asked again and stays off until enabled in its settings.

## Known risks

Project rules: root `AGENTS.md` (above all, **never put old packets on the radio**) and the area `AGENTS.md` files. No
backward compatibility or migration code is wanted.

- **Stored ciphertext can be republished by a client.** Any proven key can page a channel's packets and publish them to
  `msh/` again, which reaches radios; `ForwardedWebPackets` only remembers web packets. No worse than today.
- **`node = crc32(public key)` is brute-forceable,** and binding protects only trusted users. For anyone else, the
  recipient in use case 1 included, a colliding key gets that node's DM ciphertext, DM alerts (who and when) and `Watch`
  groups.
- **`relay-src = radio` proves nothing:** RF `from` is unauthenticated and the device login is shared (public during demos),
  so either can forge alerts on enabled DMs.
- **Two groups with one name and hash:** only one can keep history (the other is asked to rename). A second group that never
  asks still has its ciphertext stored in the kept bucket, unreadable to the keepers, counting against the same capacity.
  Separating the packets needs the key at ingest, which would end end-to-end encryption for history.
- **A forged NodeInfo on any channel its writer can write to** (public-key and unencrypted ones) sets the key of a node the
  client has not heard yet, so the forger can pose as it in DMs. Existing behaviour.
- **A message heard only by a gateway with `encryption_enabled=false`** arrives as plaintext alone and is not stored or
  alerted, even on a kept channel (live delivery is unaffected).
- **Services holds user channel keys** and can read those channels.
- **A first DM from a radio or untrusted user** does not notify and is not stored.
- **A first DM from someone whose node announcement you never received, who has since gone offline,** cannot be read until
  they are back: it may notify and then show only the waiting line.
- **History is a separate process**, so it can miss packets (correction 7).
- **No request-rate limits** and no subscriber cap; private channels are open to anyone with the PSK.
- **Released firmware** may differ from `develop` (`c638328a6`) in what it PKI-encrypts.
