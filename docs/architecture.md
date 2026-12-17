# Architecture Overview

## System Flow
1. **Meshtastic nodes** connect to the gateway with their built-in MQTT client on TCP port `1883` (plain by default, TLS if the operator configures it). They uplink and downlink standard Meshtastic `ServiceEnvelope` protobufs on `msh/{region}/2/e/{channel}/{!gatewayId}`; PKI direct messages use channel id `PKI`.
   Web apps also talk to each other without the mesh: a Direct message goes on `web/1/{kind}/{to}/{from}` (whole X25519 keys), sealed between the two keys, and no radio can subscribe there (see Direct messages below).
2. **RelayMessenger.Server.Relay** is only the broker (docs/relay-services-plan.md §1):
   - **Embedded MQTT broker** (`MQTTnet.Server`). Kestrel listens on:
     - the `Radio` endpoint (`Kestrel:Endpoints:Radio`, default `http://*:1883`, `UseMqtt()`) for nodes; optional, and `https` + `Certificate` gives MQTT over TLS.
     - the web endpoint (`Kestrel:Endpoints:Web`, default `http://localhost:5000`: HTTP + MQTT over WebSocket at `/msh`) for browsers, exposed as `wss://<host>/msh` behind a tunnel/proxy, or directly with `https://` + a PEM `Certificate` (Kestrel reloads renewed files).
   - **ACL** (`TopicAcl`, per session kind): `msh/` for everyone to subscribe and everyone but service accounts to publish; `web/` only for a web session with a proven key (it publishes `web/1/{kind}/{other}/{own key}` and subscribes to exactly `web/1/+/{own key}/+` and `web/1/+/+/{own key}`) and for service accounts (read-only: `web/1/text/#`, `web/1/mode/#`); a radio has none. Payloads pass through untouched. `web/` has its own publish budget (`RateLimit:WebDirect`, 1 a second, burst 3, counted apart from `msh/`). Who connects: a web session proves its X25519 key inside CONNECT (`relay-x25519`), a radio logs in with the device login, a **service account** (`RelayAuth:Services`) may only subscribe (every publish, Will included, is refused).
   - **Client ids** (`RelayGuards`): MQTT lets a CONNECT take over the session of the client id it names, and a radio's client id is its node id. So a web session's id must start with `web-` and a login's must not, and an id in use by another kind of client, another login or another proven key is refused. The same login or key may take its own id back (a reconnect).
   - **Stamps** (`RelayStamp`): every `msh/…/2/e/…` publish gets `relay-time-ms` (`RelayClock`, strictly increasing) and `relay-src` (`radio`, `web-proven` with `relay-key` when the proven node is the envelope's `from`, or `web`); a `web/` message gets `relay-time-ms`, `relay-src: web-proven` and `relay-key`; client-sent `relay-*` properties are stripped first. A web session is never told "no matching subscribers" (so a sender cannot tell whether the recipient's app is online), and its CONNACK says `web-dm` (`1` when its key is proven, else `0`) and the `web/` budget.
   - The relay does **not** publish, decode, decrypt or store anything.
3. **RelayMessenger.Server.Services** (Relay Services) is one ASP.NET host composing modules, each a class library referencing only `Services.Common` and `Shared` (docs/relay-services-plan.md §2). The client reaches it over REST (`/api/v1/…`) and SignalR (`/api/v1/hub`); a module that reads the mesh is its own MQTT client of the relay with a read-only service account. Services down leaves chat, map and DMs working.
   - **Access**: admin keys, approved users (`access.json`), access requests; identity tokens (`/auth/challenge`, `/auth/token`, an X25519 proof) and the `Proven` / `Approved` / `Admin` policies. A trusted user's node is bound to their key.
   - **History**: stores the encrypted envelopes and the sealed Direct messages of conversations someone keeps (a lease or an admin keep; channels are identified by name, hash and key id) in memory (its own, or the optional store process `RelayMessenger.Server.Store` over the LAN, so that they outlive a restart: docs/store-plan.md), keeps and leases in `history.json`, and serves them only as the HTTPS response to `POST /history/page`. It never stores a plaintext packet. A Direct message is stored only when `relay-src` is `web-proven` and `relay-key` is the topic's `from`, filed under the DM of the two keys' node numbers; a page gives it only to a token whose key is in its topic, and the page's answer carries `nextBeforeMs` so a device goes on past packets left out.
   - **Push** (also `web/1/text/#`: an alert goes only to the subscription whose key is the topic's `to`): Web Push for chats History keeps (a channel also needs a push lease carrying its key, sealed on upload); subscriptions in `subscriptions.json`, leases and channel keys in `push.json`. It holds the PSKs of the channels whose notifications were enabled, so it can read them.
   - **Radio safety is structural**: nothing in Services publishes to MQTT (tested by an assembly scan and end to end); stored history reaches a browser only over HTTPS, never through the broker.
4. **RelayMessenger.Client (Blazor WASM)** is a full Meshtastic MQTT participant (a "virtual node"):
   - **`MqttService`**: one MQTT-over-WSS connection.
     - `ConnectAsync` is idempotent, with automatic reconnect (2 s → 30 s backoff, each attempt at most 20 s). When the app comes back to the foreground or back online, `ResumeAsync` checks the link with a ping or retries at once; a client that failed is replaced by a new one.
     - Subscriptions are kept in memory and applied on every connect; "connected" is announced only after the SUBACK.
     - Raises `RawMessageReceived(MeshDelivery)` (topic, bytes, relay time, `relay-src`, `relay-key`); `PublishAsync(topic, bytes)` is restricted to `msh/`. History never arrives over MQTT.
     - Direct messages have a lane of their own: `WebMessageReceived(WebDelivery)`, `PublishWebAsync` (`web/` only, only from the key this connection proved), the CONNACK's `web-dm` and a second token bucket. The two `web/` filters are made from the proven key at every connect and subscribed before "connected"; with `web-dm` = `0` the app connects again three times at most, then keeps the connection (`msh/` works, Direct does not).
   - **`RelayServicesClient`** (`RelayServices:Url`; empty hides every services feature): identity token, REST with `ServicesResult`s, the hub (`AccessChanged`, `AdminChanged`, `StatusChanged`, `Watch`). `HistorySync` pages history newest first and hands each packet to the router as replayed; `NotificationService` registers Web Push and keeps each chat's notification state; `RelayHistoryService` keeps leases and access requests.
   - **`Services/Mesh/MeshCrypto`** does managed crypto with BouncyCastle via the Meshtastic NuGet, so it works in WASM:
     - **Channel**: AES-CTR (128/256) with the expanded PSK. The nonce is `packetId (u64 LE) | from (u32 LE) | 0`. PSK expansion: `AQ==` = firmware default key; one byte N = default key with last byte + N-1; empty/`0x00` = no encryption.
     - **Channel hash** (`MeshPacket.Channel`): `XOR(name) ^ XOR(key)`. LongFast + default key = 8.
     - **PKI DMs**: X25519 → SHA256 → AES-CCM (8-byte tag + 4-byte extra nonce), via `Meshtastic.Crypto.PKIEncryption`.
     - **Direct messages** (`Shared` `WebMessage`): `version ‖ id ‖ nonce ‖ ciphertext ‖ tag`, X25519 between the two identity keys, HKDF-SHA256 (label `relaymessenger/web-dm/v1`), AES-256-CCM with the topic ‖ version ‖ id as associated data. Both can open it, which is how the sender's other devices show it. The content is JSON (`text` of up to 2,000 bytes, or a `mode` listing ignored ids): the "protobuf only" rule is about `msh/`.
   - **`Services/Mesh/MeshPacketCodec`**: builds and parses `ServiceEnvelope`s.
     - Outbound: random packet id, `HopLimit = HopStart = 3`, `Data.Bitfield |= OK_TO_MQTT`.
     - Inbound: tries every configured channel whose hash matches; PKI uses the sender key from cached NODEINFO.
     - A channel with no key is sent and read as a radio does: the `encrypted` field holding the plain `Data` bytes with the
       name's hash; a `decoded` upload (a gateway with MQTT encryption off) is matched by its `channel_id` name, only against
       a channel held without a key. A plaintext text addressed to a node is never read: anyone who can publish under `msh/`
       can write one.
     - Also provides `TEXT_MESSAGE_APP` / `POSITION_APP` / `NODEINFO_APP` payload helpers.
   - **`MeshIdentityService`**: this browser's node identity, stored in localStorage `mesh_identity`. It holds the X25519 private key and the long/short name; the public key follows from the private key and the node number is `crc32(public key)` (`MeshNodeNumber`, as Meshtastic firmware 2.8). Generated on first run; regenerating or pasting a key makes this browser that key's node.
   - **`ChannelService`**: channel list (name + base64 PSK, default `Default` / `AQ==`, position off), stored in localStorage `mesh_channels`. The first channel is primary. Each channel has two position switches with one precision: "Broadcast Position" (at most one channel) and "Enable Position Requests" (any number; a broadcasting channel always answers requests).
   - **`MessageRouterService`**:
     - `StartAsync` (called from `MainLayout`) connects and subscribes `msh/{region}/2/e/#`. It sends NODEINFO only once the browser takes part (its first text, DM, position or waypoint, or an explicit "Announce node"), then announces on each start (a page load at least 5 minutes after the last saved announce, not a reconnect: a real node does not announce when its MQTT link comes back) and again every 3 hours while connected. All of these go out on the primary channel; the first text, position broadcast or waypoint on any other channel since our names changed or Relay Services' history started anew (it is in memory, so a restart empties it; not DMs or position replies) is also preceded by a NodeInfo there, so the people on it (and its stored history) have the current names. A browser that has sent nothing stays silent, and does not answer NodeInfo requests either.
     - Direct messages (`MessageRouterService.Web.cs`): `HandleWebAsync` takes a `web/` message into the same inbox, never through the mesh decoder. A DM is **Direct** when the other person has been seen on the web app and the user has not turned it off, else Broadcast (the Meshtastic packet above). While it is Direct only `web/` counts: a direct text on `msh/` is not shown or acknowledged, and a sealed `mode` notice tells the other app that its text was dropped, which marks it "Not received" there (Resend sends it in the current mode). A first message from someone with no conversation is a request the user approves or denies. A contact link or QR code (`#dm=<SharedContact>&t=<token>`) starts a DM as Direct and needs no approval. State is `Services/Direct/` (`DeliveryModeService`, localStorage `delivery_mode`; `WebSinceMs` in the node database). A packet from history may cause a publish on `web/`, never on `msh/`.
     - Inbound: decode, dedupe by `(from, id)` (the same packet arrives via several gateways), ignore our own packets, then dispatch:
       - Text → chat (`Messages`, `OnChatMessage`). Saved on the device and restored by `StartAsync` before it connects (see Conversations).
       - Position → `NodeService` (`/1e7`, drops missing/`(0,0)`), per channel. A live position request addressed to us (`want_response`, at most 5 minutes old, never relay history) is answered to the asker on the channel it arrived on, at that channel's precision, with `request_id`, only when that channel answers requests and location is on with a fix; otherwise silently (no `NO_RESPONSE`). One reply per 3 minutes, as firmware.
       - NodeInfo → user directory (names, public key, the channel it arrived on). A request addressed to us or broadcast is answered on its arrival channel, addressed to the asker (as firmware), once we take part: at most once per 5 minutes per asker and once per 30 minutes overall (announces do not count).
       - Routing → a `NO_RESPONSE` matching our pending position request ("No position returned").
     - Outbound: `SendTextAsync` (channel), `SendDirectTextAsync` (Broadcast: PKI, needs the recipient's key from NODEINFO, a Direct message or a contact link; Direct: sealed on `web/`), `SendPositionAsync` (only on the broadcast channel, at its precision; nothing if none broadcasts), `SendNodeInfoAsync`, `RequestPositionAsync` / `RequestUserInfoAsync` (on the node's recorded channel: where its latest NodeInfo arrived, else where we last heard it).
   - **`NodeService`**: node positions with Last-Write-Wins (per node and per channel), the user directory (`MeshUser`: names, public key, hardware) and each node's recorded channel; follows channel renames.
   - **Interop**:
     - `MeshMapInterop` + `js/meshMap.js` (MapLibre GL map, markers, "me" marker, layers).
     - `GeolocationInterop` + `js/geolocation.js` (browser Geolocation API; needs HTTPS or localhost).
     - `StorageInterop` (localStorage).
   - **UI**: a single page (`Pages/Index.razor`) modelled on the Meshtastic Android app: a top app bar, one view, and a bottom tab bar (`AppNavigationState`).
     - **Conversations**: channels + DM threads with unread counts, then a chat thread (`ConversationService`). Chat is kept on the device (IndexedDB, newest 5,000 per conversation and 10,000 in all, plain text; `MessageArchive`; up to 50,000 per conversation in memory while history loads) and can be deleted per message, conversation or all; a deleted message that Relay Services sends again later is dropped (`MessageTombstones`).
     - **Nodes**: known nodes (names, last heard, distance, key, position channel); details have "Message", "Request position" and a small map of the node.
     - **Map**: MapLibre GL (vendored in `wwwroot/lib/`, loaded on first map use) with OpenFreeMap tiles, light/dark by system theme; styles and an optional default view set in `appsettings` `Map`. No API key and no third-party script. The view is always mounted and only hidden. Shows every channel the user leaves checked (all by default), one pin per node at its newest report, and our own pin from the browser's current fix.
     - **Settings**:
       - user/identity;
       - channels editor;
       - location sharing (`LocationSharingService`): sends on change via Meshtastic-style smart position (interval, minimum distance, minimum interval), all configurable;
     - **Connection**: MQTT status, reconnect, device setup, and Debug:
       - a live packet stream, not stored. Decrypted packets are shown in full; undecryptable ones show only header fields and a truncated ciphertext preview.

## Interoperating with physical nodes
- Endpoints:
  - **Meshtastic devices**: through the Meshtastic phone app ("MQTT Client Proxy" on) to the relay's `wss://…/msh` address, TLS off (the address is already encrypted), the relay's radio login (`RelayAuth:Device`, kept only on the relay in a git-ignored `appsettings.Local.json` or environment variables, never in the repo or the web client), root topic `msh/US`. The root topic must match the client region.
  - **Hosting**: the relay and Relay Services run as Release builds on the server (`scripts/release-relay.sh`, `scripts/release-services.sh`; units `relaymessenger` / `relaymessenger-services`), as does the optional store (`scripts/release-store.sh`, `relaymessenger-store`), configured through Kestrel's `Kestrel:Endpoints` (no TLS code of our own; examples in `RelayMessenger.Server.Relay/AGENTS.md`). Services has its own tunnel hostname, without client-certificate requests (they would break SignalR as they broke wss). Default: cloudflared on the same machine tunnels `wss://<relay host>/msh` (proxied) to the web endpoint `http://localhost:5000`; the relay can instead serve `https://` itself with Let's Encrypt PEM files. Radios connect through the Meshtastic phone app ("MQTT Client Proxy") over that WebSocket with the device login, or directly to the `Radio` endpoint (`1883`, not port-forwarded; TLS optional via an `https` Radio URL). Cloudflare must not ask for client certificates (SSL/TLS → Client Certificates → Hosts) on the relay's host: browsers cannot answer that for a WebSocket and cancel the handshake (Chromium net error `ERR_SSL_CLIENT_AUTH_CERT_NEEDED`). The client is a Release build uploaded to Cloudflare Pages.
  - **Web client**: `wss://…/msh`, set only in appsettings `MqttSettings:BrokerUrl` (empty in the committed file, the deployment's git-ignored `wwwroot/appsettings.Local.json` supplies it); Development uses `ws://127.0.0.1:5000/msh`.
- Enable uplink **and** downlink on the channel.
- Channel name + PSK must match a channel configured in Settings → Channels.
- Broadcast DMs to the browser need the node to have received the browser's NODEINFO (public key), which is sent with the browser's first message or position, so nobody can DM a browser that has not taken part yet. DMs from the browser need the node's key (its NODEINFO, or a contact link or Direct message that brought it). A Direct conversation never reaches a radio: with a person only seen as a radio, Direct is off and locked.

## Data Consistency Model: Last-Write-Wins (LWW)
`NodeService` uses timestamp-based LWW via `ConcurrentDictionary.AddOrUpdate`:
- Every `NodeStateModel` carries a `Timestamp` (from `Position.time` when present).
- An update applies only if it is strictly newer than the stored record.

## Key Components
- **Shared**: `NodeStateModel`. Mesh data is Meshtastic protobufs only; there are no custom wire DTOs.
- **Shared**: also the Relay Services contract (`Shared/Services/`: REST records, routes, hub names, relay properties, `KeyedConversationId`, `SealedPsk`, `ChannelKeyProof`) and the Direct message contract (`WebTopic`, `WebMessage`). `/history/page` carries stored packets as bytes (mesh envelopes and sealed `web/` messages); mesh data itself is still Meshtastic protobufs only.
- **Relay**: transport, ACL and stamps, for `msh/` and `web/`. Radios have no publish rate limit; with no radio login configured the relay warns and no radio can connect.
- **Services**: Access, History and Push as above (docs/relay-services-plan.md). History's `epochMs` ("nothing older exists") and `asOfMs` (received up to) are in relay time.
- **Client**: owns all Meshtastic parsing, crypto, identity and state. `HistorySync` keeps the device's history **holes** (time ranges not yet received, saved in localStorage `history_sync`) and pages them from Services newest first on every connect, join and scroll past the saved archive; the packets go through the router like live ones, never acknowledged, and answered at most with a `mode` notice on `web/` (never on `msh/`). Views read the device and fetch nothing (`docs/history-sync-plan.md`, whose `relay/req` transport is superseded).

## Removed
- Server packet processing (`MeshtasticPacketProcessor`, `DownlinkService`, broadcasters, `GatewayOptions`, `IMqttGateway`).
- `NodeStateStore`.
- SubtleCrypto interop (WebCrypto has no AES-CCM, which PKI needs).
- `ClientCryptoService` (ECDH/AES-GCM; not Meshtastic).
- Shared JSON DTOs (`SendMessageRequest`, `ClientMessageRequest`, `NodeUpdateDto`, custom `ServiceEnvelope`, ...).
- `Log.razor`, `Messages.razor` and `TopicExplorer.razor` (replaced by the single-page views), plus `TopicEntry`.
- The single server process (`RelayMessenger.Server`) with history in the broker and the `relay/req` / `relay/resp` side channel, and the push POC (`RelayMessenger.Push`), replaced by the relay plus Relay Services; the per-channel push ApiKey and `PushProof`.

## Open Items
- End-to-end verification with a physical node (uplink → browser decrypt → map; browser → downlink → node) has not been done.
- PKI packets are not signed (XEdDSA) yet; current firmware accepts unsigned packets.
- Browser geolocation altitude is height above the WGS84 ellipsoid, while Meshtastic `Position.altitude` is MSL.
  - The browser's own shared altitude can be off by the geoid separation (about -20 to -35 m in the US).
  - Fixing it needs a geoid model (EGM96) or sending `altitude_hae` instead.
