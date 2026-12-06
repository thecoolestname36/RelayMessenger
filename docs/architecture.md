# Architecture Overview

## System Flow
1. **Meshtastic nodes** connect to the gateway with their built-in MQTT client on TCP port `1883` (plain by default, TLS if the operator configures it). They uplink and downlink standard Meshtastic `ServiceEnvelope` protobufs on `msh/{region}/2/e/{channel}/{!gatewayId}`; PKI direct messages use channel id `PKI`.
2. **RelayMessenger.Server** is a thin relay:
   - **Embedded MQTT broker** (`MQTTnet.Server`). Kestrel listens on:
     - the `Radio` endpoint (`Kestrel:Endpoints:Radio`, default `http://*:1883`, `UseMqtt()`) for nodes; optional, and `https` + `Certificate` gives MQTT over TLS.
     - the web endpoint (`Kestrel:Endpoints:Web`, default `http://localhost:5000`: HTTP + MQTT over WebSocket at `/msh`) for browsers, exposed as `wss://<host>/msh` behind a tunnel/proxy, or directly with `https://` + a PEM `Certificate` (Kestrel reloads renewed files).
   - **ACL** (`TopicAcl.IsAllowedTopic`): publishes and subscriptions are allowed only on `msh/` topics. `msh/` payloads pass through untouched.
   - The server does **not** publish, decode, decrypt or store anything. It never sees keys or plaintext.
3. **RelayMessenger.Client (Blazor WASM)** is a full Meshtastic MQTT participant (a "virtual node"):
   - **`MqttService`**: one MQTT-over-WSS connection.
     - `ConnectAsync` is idempotent, with automatic reconnect (2 s → 30 s backoff).
     - Persisted subscriptions are re-subscribed on reconnect.
     - Raises `RawMessageReceived(topic, bytes)`; `PublishAsync(topic, bytes)` is restricted to `msh/`.
   - **`Services/Mesh/MeshCrypto`** does managed crypto with BouncyCastle via the Meshtastic NuGet, so it works in WASM:
     - **Channel**: AES-CTR (128/256) with the expanded PSK. The nonce is `packetId (u64 LE) | from (u32 LE) | 0`. PSK expansion: `AQ==` = firmware default key; one byte N = default key with last byte + N-1; empty/`0x00` = no encryption.
     - **Channel hash** (`MeshPacket.Channel`): `XOR(name) ^ XOR(key)`. LongFast + default key = 8.
     - **PKI DMs**: X25519 → SHA256 → AES-CCM (8-byte tag + 4-byte extra nonce), via `Meshtastic.Crypto.PKIEncryption`.
   - **`Services/Mesh/MeshPacketCodec`**: builds and parses `ServiceEnvelope`s.
     - Outbound: random packet id, `HopLimit = HopStart = 3`, `Data.Bitfield |= OK_TO_MQTT`.
     - Inbound: tries every configured channel whose hash matches; PKI uses the sender key from cached NODEINFO.
     - Also provides `TEXT_MESSAGE_APP` / `POSITION_APP` / `NODEINFO_APP` payload helpers.
   - **`MeshIdentityService`**: this browser's node identity, stored in localStorage `mesh_identity`. It holds the X25519 private key and the long/short name; the public key follows from the private key and the node number is `crc32(public key)` (`MeshNodeNumber`, as Meshtastic firmware 2.8). Generated on first run; regenerating or pasting a key makes this browser that key's node.
   - **`ChannelService`**: channel list (name + base64 PSK, default `Default` / `AQ==`, position off), stored in localStorage `mesh_channels`. The first channel is primary.
   - **`MessageRouterService`**:
     - `StartAsync` (called from `MainLayout`) connects and subscribes `msh/{region}/2/e/#`. It sends NODEINFO only once the browser takes part (its first text, DM, position or waypoint, or an explicit "Announce node"), then announces on each start and after reconnects, throttled. A browser that has sent nothing stays silent, and does not answer NodeInfo requests either.
     - Inbound: decode, dedupe by `(from, id)` (the same packet arrives via several gateways), ignore our own packets, then dispatch:
       - Text → chat (`Messages`, `OnChatMessage`). Saved on the device and restored by `StartAsync` before it connects (see Conversations).
       - Position → `NodeService` (`/1e7`, drops missing/`(0,0)`).
       - NodeInfo → user directory (names, public key). Replies to `want_response`.
     - Outbound: `SendTextAsync` (channel), `SendDirectTextAsync` (PKI; needs the recipient's NODEINFO key), `SendPositionAsync` (only on the position channel, at its precision; nothing if none shares it), `SendNodeInfoAsync`.
   - **`NodeService`**: node positions with Last-Write-Wins, plus the user directory (`MeshUser`: names, public key, hardware).
   - **Interop**:
     - `MeshMapInterop` + `js/meshMap.js` (MapLibre GL map, markers, "me" marker, layers).
     - `GeolocationInterop` + `js/geolocation.js` (browser Geolocation API; needs HTTPS or localhost).
     - `StorageInterop` (localStorage).
   - **UI**: a single page (`Pages/Index.razor`) modelled on the Meshtastic Android app: a top app bar, one view, and a bottom tab bar (`AppNavigationState`).
     - **Conversations**: channels + DM threads with unread counts, then a chat thread (`ConversationService`). Chat is kept on the device (IndexedDB, newest 500 per conversation, plain text; `MessageArchive`) and can be deleted per message, conversation or all; deleted history fetched from the relay later is dropped (`MessageTombstones`).
     - **Nodes**: known nodes (names, last heard, distance, key), with "Message" and "Show on map" actions.
     - **Map**: MapLibre GL (vendored in `wwwroot/lib/`, loaded on first map use) with OpenFreeMap tiles, light/dark by system theme; styles set in `appsettings` `Map`. No API key and no third-party script. The view is always mounted and only hidden.
     - **Settings**:
       - user/identity;
       - channels editor;
       - location sharing (`LocationSharingService`): sends on change via Meshtastic-style smart position (interval, minimum distance, minimum interval), all configurable;
     - **Connection**: MQTT status, reconnect, device setup, and Debug:
       - a live packet stream, not stored. Decrypted packets are shown in full; undecryptable ones show only header fields and a truncated ciphertext preview.

## Interoperating with physical nodes
- Endpoints:
  - **Meshtastic devices**: through the Meshtastic phone app ("MQTT Client Proxy" on) to the relay's `wss://…/msh` address, TLS off (the address is already encrypted), the relay's radio login (`RelayAuth:Device`, kept only on the relay in a git-ignored `appsettings.Local.json` or environment variables, never in the repo or the web client), root topic `msh/US`. The root topic must match the client region.
  - **Hosting**: the relay runs as a Release build on its server, configured only through Kestrel's `Kestrel:Endpoints` (no TLS code of our own; examples in `RelayMessenger.Server/AGENTS.md`). Default: cloudflared on the same machine tunnels `wss://<relay host>/msh` (proxied) to the web endpoint `http://localhost:5000`; the relay can instead serve `https://` itself with Let's Encrypt PEM files. Radios connect through the Meshtastic phone app ("MQTT Client Proxy") over that WebSocket with the device login, or directly to the `Radio` endpoint (`1883`, not port-forwarded; TLS optional via an `https` Radio URL). Cloudflare must not ask for client certificates (SSL/TLS → Client Certificates → Hosts) on the relay's host: browsers cannot answer that for a WebSocket and cancel the handshake (Chromium net error `ERR_SSL_CLIENT_AUTH_CERT_NEEDED`). The client is a Release build uploaded to Cloudflare Pages.
  - **Web client**: `wss://…/msh`, set only in appsettings `MqttSettings:BrokerUrl` (empty in the committed file, the deployment's git-ignored `wwwroot/appsettings.Local.json` supplies it); Development uses `ws://127.0.0.1:5000/msh`.
- Enable uplink **and** downlink on the channel.
- Channel name + PSK must match a channel configured in Settings → Channels.
- DMs to the browser need the node to have received the browser's NODEINFO (public key), which is sent with the browser's first message or position, so nobody can DM a browser that has not taken part yet. DMs from the browser need the node's NODEINFO.

## Data Consistency Model: Last-Write-Wins (LWW)
`NodeService` uses timestamp-based LWW via `ConcurrentDictionary.AddOrUpdate`:
- Every `NodeStateModel` carries a `Timestamp` (from `Position.time` when present).
- An update applies only if it is strictly newer than the stored record.

## Key Components
- **Shared**: `NodeStateModel`. Mesh data is Meshtastic protobufs only; there are no custom wire DTOs.
- **Server**: transport + ACL, plus opt-in history: encrypted envelopes of channels an admin keeps are held in memory (kept list in `leases.json`) and handed, oldest first and paced, only to the web session that sends a `history.fetch` on `relay/req` (never on connect, never to devices: it must never reach the radio). A web client connects with our `relay-x25519` identity check inside CONNECT (admin or anonymous); radios must pass the radio login; anything else is refused. Radios have no publish rate limit; with no radio login configured the relay warns and no radio can connect. It never decrypts or decodes envelopes.
- **Client**: owns all Meshtastic parsing, crypto, identity and state.

## Removed
- Server packet processing (`MeshtasticPacketProcessor`, `DownlinkService`, broadcasters, `GatewayOptions`, `IMqttGateway`).
- `NodeStateStore`.
- SubtleCrypto interop (WebCrypto has no AES-CCM, which PKI needs).
- `ClientCryptoService` (ECDH/AES-GCM; not Meshtastic).
- Shared JSON DTOs (`SendMessageRequest`, `ClientMessageRequest`, `NodeUpdateDto`, custom `ServiceEnvelope`, ...).
- `Log.razor`, `Messages.razor` and `TopicExplorer.razor` (replaced by the single-page views), plus `TopicEntry`.

## Open Items
- End-to-end verification with a physical node (uplink → browser decrypt → map; browser → downlink → node) has not been done.
- PKI packets are not signed (XEdDSA) yet; current firmware accepts unsigned packets.
- Browser geolocation altitude is height above the WGS84 ellipsoid, while Meshtastic `Position.altitude` is MSL.
  - The browser's own shared altitude can be off by the geoid separation (about -20 to -35 m in the US).
  - Fixing it needs a geoid model (EGM96) or sending `altitude_hae` instead.
