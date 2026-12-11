# RelayMessenger

![RelayMessenger on a phone: conversations, a channel, a direct message thread and the node map](docs/images/showcase.png)

RelayMessenger is a .NET 10 Blazor WebAssembly (WASM) PWA acting as a dual-purpose gateway between a Meshtastic mesh network and web clients.

![RelayMessenger system topology: Meshtastic radios reach the relay server over MQTT; browsers running RelayMessenger connect to the same relay over MQTT on a secure WebSocket and act as Meshtastic nodes](docs/images/system-topology.svg)

## Goal
- A browser-based Meshtastic client that talks to real nodes through an embedded MQTT broker:
  - Channel chat (PSK, AES-CTR) and PKI direct messages.
  - Node map from POSITION packets.
  - Sharing the browser's location as a Meshtastic position.
  - Notifications for new messages while the app is open but not in front: opt-in, switchable per channel, shown by the browser on this device only. It is not Web Push: nothing is sent from a server, so it stops when the phone pauses the page, and an iPhone shows them only for an app added to the Home Screen.

## Architecture
- **Server (`RelayMessenger.Server`)**: Thin relay with an embedded MQTT broker (`MQTTnet.Server`):
  - A raw TCP listener on port `1883` for Meshtastic nodes.
  - MQTT-over-WebSocket at `/msh` (served as `wss://`) for web clients.
  - It enforces a `msh/` topic ACL and forwards raw Protobuf. It never decodes, decrypts or publishes.
- **Client (`RelayMessenger.Client`)**: Blazor WASM PWA that acts as a virtual Meshtastic node:
  - `MqttService` handles the transport.
  - `MessageRouterService` handles routing, send and receive.
  - `Services/Mesh/MeshCrypto` + `MeshPacketCodec` handle Meshtastic crypto and `ServiceEnvelope`s.
  - `MeshIdentityService` and `ChannelService` keep the identity and channels in localStorage.
  - `NodeService` holds node and user state.
  - The map (MapLibre GL with OpenFreeMap tiles) and Geolocation are reached via JS interop.
- **Shared (`RelayMessenger.Shared`)**: `NodeStateModel`.
- **UI**: a single page in the style of the Meshtastic Android app, with bottom tabs for Conversations, Nodes, Map, Settings and Connection. Connection has a live packet stream for debugging: decrypted packets in full, and undecryptable ones with their ciphertext truncated.

See `docs/architecture.md` for the full flow and for how to configure physical nodes.

## Key Technical Notes
- **Strict Protocol Compliance**: Everything under `msh/#` is standard Meshtastic binary Protobuf (`ServiceEnvelope` on `msh/{region}/2/e/{channel}/{!gateway}`). JSON is forbidden for mesh data.
- **Crypto (client-side, managed)**: Implemented with BouncyCastle via the Meshtastic NuGet, because WebCrypto lacks AES-CCM. The server never sees keys or plaintext.
  - Channels: AES-CTR with the expanded PSK (`AQ==` = default LongFast key).
  - DMs: X25519 + AES-CCM (PKI).
- **Identity**: an X25519 key pair and names, generated on first run, stored in localStorage, announced via NODEINFO once you first send something, and regenerable or restorable (paste a saved private key) in Settings. The node number is never chosen: it is `crc32(public key)`, as Meshtastic firmware 2.8 numbers nodes, so a new key is a new node.
- **Coordinates**: divide `LatitudeI` / `LongitudeI` by 10,000,000; drop missing or `(0,0)`.
- **State**: the client `NodeService` applies position updates Last-Write-Wins by timestamp. The server holds no state.

## MQTT quick reference
What the web client and the radios send and receive, and how stored history is kept away from the radios. Each column
is a place, each pill one kind of traffic, drawn between the places it travels and pointing at where it goes, in the
colour of who sends it: the web client dark green, the relay black, radios Meshtastic's light green. A black dashed
outline marks traffic to or from the air: orange is the one way a web client's traffic reaches a radio (a new packet it
sends, relayed live like any MQTT downlink), light green a radio's packet reaching the web clients, whether the radio is
online through the phone app or by itself. Red pills end in a cross: those paths do not exist.

![MQTT traffic between web clients, the relay and radios: the web client connects, proves its key, subscribes to msh/{region}/2/e/# and publishes packets it builds, which the broker relays live and a gateway radio transmits; radios uplink what they hear, through the Meshtastic phone app's proxy or straight from an internet-connected radio over TCP, and the broker relays it live to the web clients; packets of kept conversations are copied into the history store; history is asked for with relay/req and comes back only into the asking web session; stored history is never sent to a radio, and radios cannot ask for it](docs/images/mqtt-flows.svg)

**Radio safety: old packets never reach a radio.** A gateway radio puts what it receives over MQTT on the air, so stored
history must never be delivered to one. The relay guarantees it in the transport, not by trusting the web client:
- **History never goes through the broker.** What a `history.stream` request asks for, the stored packets included, is put straight into
  the queue of the one web session that asked (`TryEnqueueApplicationMessage`). It is never published, so no subscriber,
  radio or browser, sees it. Radios get only what is published live, as it happens.
- **Radios cannot ask.** A `relay/req` from a device is dropped, and relay requests are never forwarded. Nobody may
  subscribe to `relay/`.
- **Nothing on connect or subscribe.** No catch-up, no retained messages (the retain flag is cleared on every publish), no
  persistent sessions.
- **The web client never republishes.** It publishes only packets it builds itself. Received and streamed packets are
  decoded and shown, never sent back, and streamed ones carry `relay-replay=1`, so they are never answered either (no
  position or NodeInfo replies to history).
- **Covered by tests.** `ReplayEndToEndTests.RadioSafety_*`: `DeviceCannotSendRelayRequests`,
  `DeviceNeverReceivesStreamedHistory`, `RelayRequestsAreNeverForwarded`, `NothingIsSentOnConnect`,
  `ARetainedPublish_IsNeverHandedToALaterSubscriber`, `UsernameWithAuthMethodIsADevice`. Any change near the history code
  must keep them passing.

## Message history
Chat is stored in two separate places, and neither is automatic for everyone.

- **On the relay, only what someone asked it to keep.** An admin can keep a channel for everyone. An approved user can keep
  a conversation with the Keeper button in its settings (a *lease*); other users ask the admin for approval. A conversation that nothing keeps
  is not stored, and stopping deletes its stored messages at once. Storage starts from the moment it is kept: nothing older
  exists to restore.
- **On each device, the newest 5,000 messages per conversation** (10,000 in all), in that browser's own storage. It is not shared: another
  user, or your own other browser, never sees it.

When someone with the channel's key opens a kept channel, the app asks the relay for the messages it is missing and shows
them, so a user who comes back to a kept channel gets its history restored whoever kept it. The thread's cloud icon shows when
the relay stores that conversation. "Load history" in the conversation's settings is a per-device switch (on unless turned off):
turned off, that device loads nothing for it, and turned back on, it loads only what is stored from then on.

- **Radios never get history.** Stored messages are sent only to the web session that asked for them, in answer to its own
  request. They are never published through the broker, sent on connect, or passed to gateways, so old traffic cannot be
  put on the air. Radios cannot send those requests.
- **Privacy.** Messages stay encrypted on the relay, but anyone who knows a conversation can download its stored history, so
  who sent what and when is visible to them. Threads show this warning (stronger for default-key channels such as LongFast).

The full design is in [docs/history-plan.md](docs/history-plan.md).

## Development Commands
```bash
dotnet build RelayMessenger.Server/RelayMessenger.Server.csproj --nologo -v normal
dotnet build RelayMessenger.Client/RelayMessenger.Client.csproj --nologo -v normal
dotnet test RelayMessenger.Server.UnitTests/RelayMessenger.Server.UnitTests.csproj --nologo -v normal
dotnet test RelayMessenger.Server.UnitTests/RelayMessenger.Server.UnitTests.csproj --filter "FullyQualifiedName~<TestName>" --nologo -v normal
dotnet test RelayMessenger.Client.UnitTests/RelayMessenger.Client.UnitTests.csproj --nologo -v normal
dotnet test RelayMessenger.Shared.UnitTests/RelayMessenger.Shared.UnitTests.csproj --nologo -v normal
```

## Configuration (for operators)

Both halves are configured with `appsettings` JSON. Nothing is needed to try it locally (the Development files are
committed); a deployment adds its own values in a git-ignored `appsettings.Local.json`, so secrets and hostnames stay out
of the repository.

### Server (`RelayMessenger.Server`)

Sources, later wins: `appsettings.json`, `appsettings.{Environment}.json`, `appsettings.Local.json` (next to the app),
environment variables (`RelayAdmin__AdminKeys__0`: `__` replaces `:`, a list index replaces the array position), then the
command line. The relay reads its settings at start-up (only the `Kestrel` section reloads on change, for certificate
renewal): restart it after changing anything else.

| Setting | Default | Meaning |
|---|---|---|
| `Kestrel:Endpoints:Web:Url` | `http://localhost:5000` | Where the web endpoint listens: HTTP plus the `/msh` WebSocket. Put TLS in front of it (a tunnel or proxy) or give it an `https://` URL with a `Certificate` |
| `Kestrel:Endpoints:Radio:Url` | `http://*:1883` | The raw MQTT listener for radios with their own Wi-Fi or Ethernet. Remove the endpoint for no raw listener (radios then use the phone app). An `https://` URL with a `Certificate` gives MQTT over TLS |
| `RelayAuth:Device:Username` / `Password` | none | The radio login. Both must be set, or no radio can connect (the relay warns at start-up). This is a secret: keep it in `appsettings.Local.json` or an environment variable |
| `RelayAuth:Web:AllowedOrigins` | `[]` | Browser origins allowed to open the `/msh` WebSocket (`https://relay-app.example.com`, or `*.example.com` for subdomains). **Empty allows every origin**: set it in production |
| `RelayAdmin:AdminKeys` | `[]` | Admins: base64 X25519 **public** keys (see below) |
| `RateLimit:Enabled` | `true` | Publish limit for web sessions; a client over the limit is disconnected. Radios are not limited |
| `RateLimit:Web:PermitsPerSecond` / `Burst` | `1` / `3` | Average publishes per second, and how many may go back to back |
| `History:MaxPackets` | `50000` | Most packets kept in memory for all kept conversations; when full, one is dropped for each new one |
| `History:MaxAccessRequests` | `100` | Most access requests waiting for an admin at once; a new identity then gets "busy" |
| `History:StateFile` | `leases.json` | Where kept channels, approved users and leases are saved (relative to the app). Back it up; do not commit it |
| `Logging:LogLevel` | `Information` | Standard ASP.NET Core logging |

Editors with JSON Schema support (Visual Studio, VS Code, Rider) complete and check these settings from
[`RelayMessenger.Server/appsettings.schema.json`](RelayMessenger.Server/appsettings.schema.json): every section, type,
default and limit is described there. The committed files point at it with `$schema`; add the same line to your
`appsettings.Local.json` (`"$schema": "./appsettings.schema.json"` when it sits next to it).

Example `appsettings.Local.json` for a relay behind a tunnel on the same machine:

```json
{
  "RelayAuth": {
    "Device": { "Username": "radio", "Password": "a-long-random-password" },
    "Web": { "AllowedOrigins": [ "https://messenger.example.com" ] }
  },
  "RelayAdmin": { "AdminKeys": [ "<your public key>" ] }
}
```

Direct HTTPS with Let's Encrypt certificate files, plain-HTTP LAN setups and radio TLS are covered in
`RelayMessenger.Server/AGENTS.md` (Hosting).

**Becoming the relay admin.** The admin is an identity (key pair) in the web app; the relay is told its **public** key.
1. Open the app, Settings → Security, and copy the **public key** (never the private key: the relay only needs the
   public one, and a private key in the list is accepted silently but never matches).
2. Put it in `RelayAdmin:AdminKeys` (or `RelayAdmin__AdminKeys__0`) and restart the relay.
3. Reconnect the app. Settings → User shows your node ID, and the **Admin** section appears at the bottom of the
   **Connection** tab.

To use the same admin identity in another browser, paste the saved private key under Settings → Security there. Each
browser origin keeps its own identity. Admins choose which channels the relay keeps history for and approve users who ask
for it. A lost admin key is replaced by editing the list and restarting.

### Client (`RelayMessenger.Client`)

A static site (Blazor WebAssembly). Settings are `wwwroot/appsettings.json`, then `appsettings.{Environment}.json`, then an
optional `appsettings.Local.json` served next to them (git-ignored; a deployment can write it, or a real `appsettings.json`,
at publish time). The file is read by the browser, so **it is public: never put secrets in it.** Serve `index.html`,
`appsettings*.json` and `service-worker.js` with `Cache-Control: no-cache` (`wwwroot/_headers` does this on Cloudflare
Pages) so a new release is picked up on the next visit.

To release, `scripts/release-client.sh` builds a clean Release into `publish/client`, removes the dev and local config,
checks the result (one release stamp, no leftover placeholders, a filled import map, a `wss://` relay address in
`appsettings.Production.json`, `_headers` present) and, after asking, uploads it to Cloudflare Pages with `npx wrangler`
(no global install). Deploying needs `CLOUDFLARE_API_TOKEN` (a token with only Account → Cloudflare Pages → Edit),
`CLOUDFLARE_ACCOUNT_ID` and `CF_PAGES_PROJECT` in your shell, never in the repo. `--build-only` stops before the upload,
`--branch <name>` deploys a preview, `--help` lists the rest.

| Setting | Default | Meaning |
|---|---|---|
| `MqttSettings:BrokerUrl` | none | **Required.** The relay's WebSocket address, e.g. `wss://relay.example.com/msh` (`ws://` only for local development: an https page cannot use it) |
| `MqttSettings:Region` | `US` | Meshtastic root-topic region; the app subscribes to `msh/{Region}/2/e/#` |
| `MqttSettings:DeviceServer` | empty | `host:port` shown in Connection → "Set up a radio" for radios with their own network. Empty hides that option |
| `MqttSettings:DeviceTls` | `false` | Tells radio owners to turn TLS on, when the relay's radio endpoint uses it. It does not change how the app connects |
| `Map:StyleUrl` / `Map:DarkStyleUrl` | OpenFreeMap `liberty` / `dark` | MapLibre style URLs for the light and dark themes; any style works, including a self-hosted one |
| `DefaultChannel:Name` / `Psk` | not set (`Default`, `AQ==`) | The one channel a browser starts with, in place of the built-in one (below) |
| `DefaultChannel:BroadcastPosition` | `false` | Our position is broadcast on that channel (which then also answers position requests) |
| `DefaultChannel:PositionRequests` | `false` | That channel answers position requests |
| `DefaultChannel:PositionPrecision` | `13` | Position precision in bits for it (10 to 19, or 32 for precise) |
| `LocationSharing:IntervalMinutes` | `5` | Default longest time between position broadcasts (1 to 1440) |
| `LocationSharing:SmartEnabled` | `true` | Also broadcast after moving far enough |
| `LocationSharing:SmartMinDistanceMeters` | `100` | Distance that counts as moved (10 to 10000) |
| `LocationSharing:SmartMinIntervalSeconds` | `30` | Shortest time between smart broadcasts (5 to 3600) |

The `LocationSharing` values are only defaults: they apply until a user changes them in Settings → Position, and the
user's saved values then win. Out-of-range values are clamped.

The schema for these settings is [`RelayMessenger.Client/appsettings.schema.json`](RelayMessenger.Client/appsettings.schema.json)
(types, defaults, limits and descriptions for editors). The committed files point at it with `$schema`; in
`wwwroot/appsettings.Local.json` add `"$schema": "../appsettings.schema.json"`.

Example `wwwroot/appsettings.Local.json`:

```json
{
  "MqttSettings": { "BrokerUrl": "wss://relay.example.com/msh", "Region": "EU_868" },
  "Map": { "StyleUrl": "https://tiles.example.com/styles/light" }
}
```

**Default channel.** `DefaultChannel` is the one channel (name and key) a browser has the first time it runs, in place of
LongFast, so your community opens on its own channel. Users add more in Settings (up to 8, as in the Meshtastic app).
`Name` is at most 11 characters with no `/`, `#` or `+`; `Psk` is base64 of 16 or 32 bytes (`AQ==` is Meshtastic's default
key; empty means no encryption). Our position can go out on only one channel, so the flag lives here: with
`"BroadcastPosition": true` this channel carries it (and answers position requests), at `PositionPrecision` (capped for the key, as for any saved value); `"PositionRequests": true` only answers requests.

```json
{
  "DefaultChannel": { "Name": "Boulder", "Psk": "<base64 16 or 32 bytes>", "BroadcastPosition": true, "PositionPrecision": 14 }
}
```

- It is only a starting point: a browser that already has saved channels keeps them, and what a user changes in
  Settings wins from then on. Changing it does not touch existing users.
- A `Name` longer than 11 characters is cut to 11 (Meshtastic's limit) and logged to the browser console. Any other
  invalid entry is logged and ignored: the app starts with the built-in `Default`.
- **The key is public**: the file is served to every browser. Use it for a community channel, never a private one.

The server's `AllowedOrigins` must include the origin that serves the client, or the relay refuses its WebSocket.

## AI Agent Context
- Read `AGENTS.md` before coding.
- TDD: red/green per step; integration tests probe contract (in-process broker acceptable).
- Context hygiene: never read `bin/`, `obj/`, `.git/`, `TestResults/`, or `wwwroot/_framework/`.

## Attribution and References
RelayMessenger builds on these projects. Their source was the reference for protocol and behaviour.

**Meshtastic** (https://github.com/meshtastic)
- [meshtastic/protobufs](https://github.com/meshtastic/protobufs): the mesh wire format (`ServiceEnvelope`, `MeshPacket`, `Data`, `User`, `Position`).
- [meshtastic/c-sharp](https://github.com/meshtastic/c-sharp): the `Meshtastic` NuGet (generated protobufs and PKI crypto helpers).
- [meshtastic/mqtt](https://github.com/meshtastic/mqtt) and [meshtastic/dotnet-MQTTnet](https://github.com/meshtastic/dotnet-MQTTnet): Meshtastic's MQTT topics and broker behaviour.
- [meshtastic/Meshtastic-Android](https://github.com/meshtastic/Meshtastic-Android): the reference for app behaviour and UI (channels, position precision, conversations, the Nodes icon).
- [meshtastic/web](https://github.com/meshtastic/web): the Meshtastic web client.

**Libraries and services**
- [MQTTnet](https://github.com/dotnet/MQTTnet): the relay's embedded broker and the client's MQTT connection.
- [BouncyCastle](https://github.com/bcgit/bc-csharp): managed AES-CCM / AES-CTR and X25519.
- [MapLibre GL JS](https://github.com/maplibre/maplibre-gl-js) (BSD-3-Clause, bundled in `wwwroot/lib`) with [OpenFreeMap](https://openfreemap.org) tiles; map data © [OpenStreetMap](https://www.openstreetmap.org/copyright) contributors.
- [QRCoder](https://github.com/codebude/QRCoder): channel invite QR codes.
- [Bootstrap](https://github.com/twbs/bootstrap) and [Bootstrap Icons](https://github.com/twbs/icons).
