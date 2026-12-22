# RelayMessenger

![RelayMessenger on a phone: conversations, a channel, a direct message thread and the node map](docs/images/showcase.png)

RelayMessenger is a .NET 10 Blazor WebAssembly (WASM) PWA acting as a dual-purpose gateway between a Meshtastic mesh network and web clients.

![RelayMessenger system topology: Meshtastic radios and browsers meet at an MQTT relay; browsers act as Meshtastic nodes; a separate process, Relay Services, reads the relay with a read-only account and gives browsers history, access and notifications over HTTPS; an optional store on the LAN holds its stored packets](docs/images/system-topology.svg)

## Goal
- A browser-based Meshtastic client that talks to real nodes through an embedded MQTT broker:
  - Channel chat (PSK, AES-CTR) and PKI direct messages.
  - Direct messages between two web apps: a DM switches to Direct by itself once the other person is on the web app, travels on its own `web/` topics, sealed between the two keys, and reaches only those two apps, never a radio. A switch per DM turns it off (back to a Meshtastic message, radios included). "Share my contact" in Settings, User gives a link and QR code that starts a Direct DM with no approval; a first message from someone new is a request you approve or deny.
  - A DM says whether it arrived, to a radio and to a web app alike: "Delivered to recipient" once the other device has it, "Relayed, not confirmed by recipient" until then. It never says that anyone read it. When the other device cannot take it (a radio that lacks your key or cannot read the message, a web app that is on Direct while the message went as Broadcast) it says "Not received" with the reason, and Resend sends it again. Channel messages have no such status.
  - Node map from POSITION packets.
  - Sharing the browser's location as a Meshtastic position.
  - Sending your location once in a DM (empty Send, or hold Send): a position report plus a message naming you to a radio, one sealed message to a web app; it lands on the other person's map whatever channels are checked.
- Optional services beside the chat: message history that someone chose to keep, and push notifications.

## Architecture
- **Relay (`RelayMessenger.Server.Relay`)**: an embedded MQTT broker (`MQTTnet.Server`) and nothing else:
  - A raw TCP listener on port `1883` for Meshtastic nodes.
  - MQTT-over-WebSocket at `/msh` (served as `wss://`) for web clients.
  - It enforces a topic ACL, stamps each packet with its time and source, and forwards the bytes untouched. It never decodes, decrypts, stores or publishes. `msh/` is the Meshtastic mesh; `web/` carries Direct messages between two web apps, for a web session with a proven key only: a radio can neither subscribe nor publish there.
- **Relay Services (`RelayMessenger.Server.Services`)**: a separate, optional process with a REST API and a SignalR hub. It reads the relay with a read-only account. Without it, chat, map and direct messages still work. Its modules:
  - **Access**: who the admins and approved users are, and requests for approval.
  - **History**: the encrypted packets, and the sealed Direct messages, of conversations someone keeps.
  - **Push**: Web Push notifications for those conversations, for a message a web app sent.
- **Client (`RelayMessenger.Client`)**: Blazor WASM PWA that acts as a virtual Meshtastic node:
  - `MqttService` handles the transport.
  - `MessageRouterService` handles routing, send and receive, with its `web/` half for Direct messages; `Services/Direct/` holds their state and rules.
  - `RelayServicesClient` handles Relay Services: `HistorySync` loads missed messages, `NotificationService` notifications.
  - `Services/Mesh/MeshCrypto` + `MeshPacketCodec` handle Meshtastic crypto and `ServiceEnvelope`s.
  - `MeshIdentityService` and `ChannelService` keep the identity and channels in localStorage.
  - `NodeService` holds node and user state.
  - The map (MapLibre GL with OpenFreeMap tiles) and Geolocation are reached via JS interop.
- **Store (`RelayMessenger.Server.Store`)**: an optional small process on the LAN that holds the stored packets in memory, so that Relay Services can restart without losing them. It has no connection to the relay.
- **Shared (`RelayMessenger.Shared`)**: what both sides agree on: the identity proof, send limits, the Relay Services contract and the Direct message format (`WebTopic`, `WebMessage`).
- **UI**: a single page in the style of the Meshtastic Android app, with bottom tabs for Conversations, Nodes, Map, Settings and Connection. Connection has a live packet stream for debugging: decrypted packets in full, and undecryptable ones with their ciphertext truncated.

See `docs/architecture.md` for the full flow and for how to configure physical nodes.

## Key Technical Notes
- **Strict Protocol Compliance**: Everything under `msh/#` is standard Meshtastic binary Protobuf (`ServiceEnvelope` on `msh/{region}/2/e/{channel}/{!gateway}`). JSON is forbidden for mesh data. `web/` is not Meshtastic and no radio sees it; JSON appears only inside its sealed payload.
- **Crypto (client-side, managed)**: Implemented with BouncyCastle via the Meshtastic NuGet, because WebCrypto lacks AES-CCM. The relay never sees keys or plaintext, and no server holds a key that opens a message: Relay Services sees only public keys (a channel's public signing key, derived from its PSK in the web app, and each person's) and signatures, and serves a conversation to its members only ([docs/no-server-keys-plan.md](docs/no-server-keys-plan.md)).
  - Channels: AES-CTR with the expanded PSK (`AQ==` = default LongFast key).
  - DMs: X25519 + AES-CCM (PKI).
  - Direct messages (`web/1/{kind}/{to}/{from}`, whole public keys): X25519 between the two identity keys, HKDF-SHA256, AES-256-CCM, in a payload of up to 16 KB with a text of up to 2,000 bytes (Meshtastic's 200 stays on `msh/`). The relay and Relay Services see which two keys write, when and how large (the relay must, to deliver), never what; other web clients and radios see nothing, because the relay hands a message only to the two keys. The format, the topic rules and the reasons are in [docs/direct-delivery-plan.md](docs/direct-delivery-plan.md).
- **Identity**: an X25519 key pair and names, generated on first run, stored in localStorage, announced via NODEINFO once you first send something, and regenerable or restorable (paste a saved private key) in Settings. The node number is never chosen: it is `crc32(public key)`, as Meshtastic firmware 2.8 numbers nodes, so a new key is a new node.
- **Coordinates**: divide `LatitudeI` / `LongitudeI` by 10,000,000; drop missing or `(0,0)`.
- **State**: the client `NodeService` applies position updates Last-Write-Wins by timestamp. The relay holds no state.

## Traffic quick reference
What the web client, the radios and Relay Services send and receive, and how stored history is kept away from the radios. The
figure has one section per feature: connecting, the mesh (`msh/`), Direct messages between two web apps (`web/`), and history and
notifications (HTTPS). Each column is a place, each pill one kind of traffic, drawn between the places it travels and pointing
at where it goes, in the colour of who sends it: the web client navy, Relay Services dark green, the relay light green, radios
orange. An orange dashed outline marks traffic from the web to the air: the one way a web client reaches a radio, with a new
packet it sends, relayed live like any MQTT downlink. A black dashed outline marks traffic from the air to the web: a radio's
packet reaching the web clients, whether the radio is online through the phone app or by itself. Red pills end in a cross: those paths do not exist.

On `web/` there are four kinds of message, all sealed the same way: a `text`, a `mode` (a text was dropped because the app is on Direct),
an `ack` (these texts arrived) and a `react` (an emoji on a message). A DM to a radio asks for an acknowledgment; the radio's answer comes back as any other live packet.

![Traffic between web clients, the relay, Relay Services and radios: the web client connects to the relay, proves its key, subscribes to msh/{region}/2/e/# and publishes packets it builds, which the broker relays live and a gateway radio transmits; radios uplink what they hear and the broker relays it live to the web clients; Relay Services subscribes with a read-only account and stores the packets of kept conversations; two web clients send each other Direct messages and their confirmations on web/ topics, which the broker hands only to the recipient and to the sender's other devices, and which no radio can subscribe to or publish on; the web client asks Relay Services for history over HTTPS and gets it in the response; a SignalR connection tells it when a chat's status changed and never carries packets; Relay Services sends notifications through the browser's push service; Relay Services can never publish, and nothing stored reaches a radio](docs/images/mqtt-flows.svg)

**Radio safety: old packets never reach a radio.** A gateway radio puts what it receives over MQTT on the air, so stored
history must never be delivered to one. The split guarantees it, without trusting the web client:
- **The relay has nothing old.** It stores no packets, sends nothing on connect or subscribe, clears the retain flag on every
  publish and keeps no sessions. Radios get only what is published live, as it happens. A web client cannot connect under a
  radio's client id, so it can never take over that radio's connection.
- **Relay Services cannot publish.** It has no code that publishes to MQTT, and the relay refuses every publish from its
  accounts. Stored packets leave it one way: in the HTTPS response to the browser that asked.
- **Radios cannot ask.** History is behind an HTTPS API and a key proof; MQTT has no request for it.
- **The web client never republishes.** It publishes only packets it builds itself. Stored packets are decoded and shown,
  never sent back, and never answered on `msh/` (no acknowledgments, position or NodeInfo replies to history). The one thing it
  may answer a stored Direct message with is a notice or a confirmation on `web/`, a topic no radio can subscribe to: the relay's ACL gives a
  radio no access to it.
- **A confirmation puts nothing old on the air.** When a radio answers a DM, the web client may send it two things: an acknowledgment, if
  the radio asks for one, and its own NodeInfo, if the radio said that it lacks the key. Only a live answer gets either, never a stored
  or an old one.
- **Covered by tests.** `RadioSafety_*` (among them `RadioSafety_AWebTopic_NeverReachesARadio`: a radio's `web/` subscription and publish are refused and it gets none) and `ServiceAccount_CannotPublish` in `RelayMessenger.Server.Relay.UnitTests`,
  `ServicesNeverPublish_NotInCode_AndNotWhileServingHistory` in `RelayMessenger.Server.Services.UnitTests`, and
  `PagedPacket_NeverTriggersAckPositionOrNodeInfoReply` in the client's tests. They must keep passing.

## Message history
Chat is stored in two separate places, and neither is automatic for everyone.

- **In Relay Services, only what someone asked it to keep.** An admin can keep a channel for everyone. An approved user can keep
  a conversation with the Keeper button in its settings (a *lease*); other users ask the admin for approval. A conversation that nothing keeps
  is not stored, and stopping deletes its stored messages at once. Storage starts from the moment it is kept: nothing older
  exists to restore. Packets are held in memory, so a restart of Relay Services empties the history (unless the optional
  [store](#store-relaymessengerserverstore) holds them); what is kept, and for
  whom, is saved. A channel without a key is never stored. A Direct message is kept, sealed, with the DM it belongs to, and only
  a device with one of its two keys gets it (a radio's DM is filed by node number and is served to a DM that maps to those nodes). Its confirmations are kept with it (a sender who was away learns that it arrived when
  its history syncs), and each counts as a packet in `History:MaxPackets`.
- **On each device, the newest 5,000 messages per conversation** (10,000 in all), in that browser's own storage. It is not shared: another
  user, or your own other browser, never sees it.

When a member of a kept channel opens it (the app proves it has the channel's key by a signature, never by sending the key), the app asks Relay Services for the messages it is missing and shows
them, so a user who comes back to a kept channel gets its history restored whoever kept it. The thread's cloud icon shows when
that conversation is stored. "Load history" in the conversation's settings is a per-device switch (on unless turned off):
turned off, that device loads nothing for it, and turned back on, it loads only what is stored from then on.

- **Radios never get history** (see Radio safety above), so old traffic cannot be put on the air.
- **Privacy.** Messages stay encrypted where they are stored, but a conversation's members can download its stored history, so
  the server sees who sent what and when. Threads show this warning (stronger for default-key channels such as LongFast, which anyone can read).

## Notifications
A chat can notify while the app is closed, through the browser's own push service (Web Push). Chrome, Edge and Firefox on
Android and desktop work; iPhones are not supported yet.

- **A chat notifies only while its history is kept.** For a direct message that is all it takes: both people can be notified. A Direct message alerts only the recipient's key.
  For a channel, an approved user also turns notifications on, and everyone in the channel can then use them.
- **Each person decides for their own device.** The browser's permission is asked once, and each chat can be switched off.
- **No key goes to the server.** The web app that sends a message says so on the packet (a header the relay hands to Relay Services only), and for a channel text signs it with a key made from the channel's key, so Relay Services can alert without reading the message. The channel stays end-to-end encrypted.
- **A message sent from a radio does not notify**: you see it when you open the app (the app says so in Connection → Notifications).
- **The notification holds no message text.** It says which channel, or that a direct message came.
- Channels without a key get no notifications, and channels with a well-known key (such as LongFast) only for approved users.

The design of Relay Services is in [docs/relay-services-plan.md](docs/relay-services-plan.md).

## Development Commands
```bash
dotnet build RelayMessenger.sln --nologo -v normal
dotnet test RelayMessenger.sln --nologo -v normal
dotnet test RelayMessenger.Server.Relay.UnitTests/RelayMessenger.Server.Relay.UnitTests.csproj --filter "FullyQualifiedName~<TestName>" --nologo -v normal
```

To run it locally, start each in its own terminal, then open http://localhost:5001:
```bash
dotnet run --project RelayMessenger.Server.Relay
ASPNETCORE_ENVIRONMENT=Development dotnet run --project RelayMessenger.Server.Services
dotnet run --project RelayMessenger.Client
```

The browser regression run (`RelayMessenger.RegressionTests/scripts/run-all.sh`) drives the whole system in headless Chromium
with fake radios; see `RelayMessenger.RegressionTests/AGENTS.md`.

## Configuration (for operators)

All four parts are configured with `appsettings` JSON. Nothing is needed to try it locally (the Development files are
committed); a deployment adds its own values in a git-ignored `appsettings.Local.json`, so secrets and hostnames stay out
of the repository.

### Relay (`RelayMessenger.Server.Relay`)

Sources, later wins: `appsettings.json`, `appsettings.{Environment}.json`, `appsettings.Local.json` (next to the app),
environment variables (`RelayAuth__Web__AllowedOrigins__0`: `__` replaces `:`, a list index replaces the array position), then the
command line. The relay reads its settings at start-up (only the `Kestrel` section reloads on change, for certificate
renewal): restart it after changing anything else.

| Setting | Default | Meaning |
|---|---|---|
| `Kestrel:Endpoints:Web:Url` | `http://localhost:5000` | Where the web endpoint listens: HTTP plus the `/msh` WebSocket. Put TLS in front of it (a tunnel or proxy) or give it an `https://` URL with a `Certificate` |
| `Kestrel:Endpoints:Radio:Url` | `http://*:1883` | The raw MQTT listener for radios with their own Wi-Fi or Ethernet. Remove the endpoint for no raw listener (radios then use the phone app). An `https://` URL with a `Certificate` gives MQTT over TLS |
| `RelayAuth:Device:Username` / `Password` | none | The radio login. Both must be set, or no radio can connect (the relay warns at start-up). This is a secret: keep it in `appsettings.Local.json` or an environment variable |
| `RelayAuth:Web:AllowedOrigins` | `[]` | Browser origins allowed to open the `/msh` WebSocket (`https://relay-app.example.com`, or `*.example.com` for subdomains). **Empty allows every origin**: set it in production |
| `RelayAuth:Services` | `[]` | Read-only accounts (`Username`, `Password`) for Relay Services: one each for History and Push. They can subscribe but never publish. Secrets; never reuse the radio login |
| `RateLimit:Enabled` | `true` | Publish limits for web sessions (both below); a client over the limit is disconnected. Radios are not limited |
| `RateLimit:Web:PermitsPerSecond` / `Burst` | `1` / `3` | Average publishes per second on `msh/`, and how many may go back to back |
| `RateLimit:WebDirect:PermitsPerSecond` / `Burst` | `1` / `3` | The same for Direct messages on `web/`, counted apart, so a Direct text and a mesh packet never wait for each other |
| `Logging:LogLevel` | `Information` | Standard ASP.NET Core logging |

Editors with JSON Schema support (Visual Studio, VS Code, Rider) complete and check these settings from
[`RelayMessenger.Server.Relay/appsettings.schema.json`](RelayMessenger.Server.Relay/appsettings.schema.json): every section, type,
default and limit is described there. The committed files point at it with `$schema`; add the same line to your
`appsettings.Local.json` (`"$schema": "./appsettings.schema.json"` when it sits next to it).

Example `appsettings.Local.json` for a relay behind a tunnel on the same machine:

```json
{
  "RelayAuth": {
    "Device": { "Username": "radio", "Password": "a-long-random-password" },
    "Web": { "AllowedOrigins": [ "https://messenger.example.com" ] },
    "Services": [
      { "Username": "history", "Password": "another-long-random-password" },
      { "Username": "push", "Password": "a-third-long-random-password" }
    ]
  }
}
```

Direct HTTPS with Let's Encrypt certificate files, plain-HTTP LAN setups and radio TLS are covered in
`RelayMessenger.Server.Relay/AGENTS.md` (Hosting).

### Relay Services (`RelayMessenger.Server.Services`)

Optional: leave it out, and leave the client's `RelayServices:Url` empty, for chat, map and direct messages only. The same
sources apply as for the relay. A value it cannot use (a malformed address, an empty region, a missing relay account) stops it at
start-up with a message.

| Setting | Default | Meaning |
|---|---|---|
| `Kestrel:Endpoints:Web:Url` | `http://localhost:5100` | Where the REST API and the hub listen. Put TLS in front, on its own hostname, without asking browsers for client certificates |
| `Services:RelayUrl` | `ws://localhost:5000/msh` | The relay: `ws(s)://host/msh` or `mqtt(s)://host:1883`. The default fits a relay on the same machine |
| `Services:Region` | `US` | The root-topic region. It must match the client's `MqttSettings:Region` |
| `Services:AllowedOrigins` | `[]` | Web app origins allowed. **Empty refuses every browser** |
| `Services:StateDirectory` | `.` | Where `access.json`, `history.json` and `subscriptions.json` are saved. Back them up |
| `Access:AdminKeys` | `[]` | Admins: base64 X25519 **public** keys (see below) |
| `Access:MaxAccessRequests` | `100` | Most access requests waiting for an admin at once |
| `History:Enabled` | `true` | Turn history (and with it notifications) off: its routes answer 404 and the apps hide it |
| `History:MaxPackets` | `50000` | Most packets kept in memory for all kept conversations; when full, one is dropped for each new one. It also bounds the bytes, at 1 KB for each packet of the limit (50 MB by default): a mesh packet is about 300 bytes, a Direct message up to 16 KB, so many large ones push others out sooner. With a store, its own setting counts |
| `Store:Url` | empty | The optional [store](#store-relaymessengerserverstore), e.g. `http://192.168.1.13:5200`. Empty keeps packets in this process, and a restart empties them |
| `Store:Key` | empty | The store's shared secret, the same value as in its settings |
| `History:PingIntervalSeconds` | `5` | How often History pings the relay (1 to 60), so that it knows on a quiet link that nothing was missed |
| `History:Relay:Username` / `Password` | none | Its account from the relay's `RelayAuth:Services` |
| `Push:Enabled` | `false` | Turn notifications on |
| `Push:VapidSubject` | none | Required with Push: a `mailto:` or `https:` contact the push services can reach |
| `Push:Vapid:PrivateKey` | generated | Made and saved in `appsettings.Local.json` on the first start. Keep it: a new key ends every subscription |
| `Push:Relay:Username` / `Password` | none | Its account from the relay's `RelayAuth:Services` |
| `Push:ExtraEndpointOrigins` | `[]` | For the regression run's fake push service only. Leave it empty: it widens where the server may send requests |

The schema is [`RelayMessenger.Server.Services/appsettings.schema.json`](RelayMessenger.Server.Services/appsettings.schema.json).

Example `appsettings.Local.json`:

```json
{
  "Services": {
    "RelayUrl": "ws://localhost:5000/msh",
    "Region": "US",
    "AllowedOrigins": [ "https://messenger.example.com" ]
  },
  "Access": { "AdminKeys": [ "<your public key>" ] },
  "History": { "Relay": { "Username": "history", "Password": "another-long-random-password" } },
  "Push": {
    "Enabled": true,
    "VapidSubject": "mailto:you@example.com",
    "Relay": { "Username": "push", "Password": "a-third-long-random-password" }
  }
}
```

`scripts/release-relay.sh`, `scripts/release-services.sh` and `scripts/release-store.sh` build and install each part as a systemd
service on its server and ask before switching to the new release; `--rollback` goes back. They release tags, never a
branch: the newest `release/v*` tag on GitHub's `main`, checked out detached (`scripts/release-tag.sh`), so tag a release and push the tag
before releasing it. A tag that moved after it was released is refused; to go back, use `--rollback`.

**Becoming the admin.** The admin is an identity (key pair) in the web app; Relay Services is told its **public** key.
1. Open the app, Settings → Security, and copy the **public key** (never the private key: only the
   public one is needed, and a private key in the list never matches).
2. Put it in `Access:AdminKeys` (or `Access__AdminKeys__0`) and restart Relay Services.
3. Reconnect the app. Settings → User shows your node ID, and the **Admin** section appears at the bottom of the
   **Connection** tab.

To use the same admin identity in another browser, paste the saved private key under Settings → Security there. Each
browser origin keeps its own identity. Admins choose which channels keep history for everyone and approve users who ask
for it. A lost admin key is replaced by editing the list and restarting.

### Store (`RelayMessenger.Server.Store`)

Optional: a small process that holds the stored packets in its memory, so that Relay Services can be restarted without losing
them. Messages sent while Relay Services is down are still not stored, and a restart of the store empties it. Only Relay
Services talks to it: give it a LAN address, no tunnel, and open its port to the Relay Services machine only. The same sources
apply as for the relay. The design is in [docs/store-plan.md](docs/store-plan.md).

| Setting | Default | Meaning |
|---|---|---|
| `Kestrel:Endpoints:Store:Url` | `http://localhost:5200` | Where it listens: its LAN address, e.g. `http://192.168.1.13:5200` |
| `Store:Key` | empty | A shared secret Relay Services must send (`Store:Key` in its settings). Empty lets in whoever reaches the port |
| `History:MaxPackets` | `50000` | Most packets kept; when full, one is dropped for each new one. It also bounds the bytes, at 1 KB for each packet of the limit. Full of mesh packets, the process uses about 180 MB |

### Client (`RelayMessenger.Client`)

A static site (Blazor WebAssembly). Settings are `wwwroot/appsettings.json`, then `appsettings.{Environment}.json`, then an
optional `appsettings.Local.json` served next to them (git-ignored; a deployment can write it, or a real `appsettings.json`,
at publish time). The file is read by the browser, so **it is public: never put secrets in it.** Serve `index.html`,
`appsettings*.json` and `service-worker.js` with `Cache-Control: no-cache` (`wwwroot/_headers` does this on Cloudflare
Pages) so a new release is picked up on the next visit.

To release, `scripts/release-client.sh` builds a clean Release into `publish/client`, removes the dev and local config,
checks the result (one release stamp, no leftover placeholders, a filled import map, a `wss://` relay address in
`appsettings.Production.json`, `_headers` present with its Content-Security-Policy filled in) and, after asking, uploads it to Cloudflare Pages with `npx wrangler`
(no global install). Deploying needs `CLOUDFLARE_API_TOKEN` (a token with only Account → Cloudflare Pages → Edit),
`CLOUDFLARE_ACCOUNT_ID` and `CF_PAGES_PROJECT` in your shell, never in the repo. `--build-only` stops before the upload,
`--branch <name>` deploys a preview, `--help` lists the rest. Production gets a `release/v*` tag on `main` only, as the servers do:
the checkout must be exactly that tag, with nothing uncommitted (`--allow-untagged` for a test build).

| Setting | Default | Meaning |
|---|---|---|
| `MqttSettings:BrokerUrl` | none | **Required.** The relay's WebSocket address, e.g. `wss://relay.example.com/msh` (`ws://` only for local development: an https page cannot use it) |
| `RelayServices:Url` | empty | Relay Services' address, e.g. `https://services.example.com`. Empty hides history, access and notifications |
| `MqttSettings:Region` | `US` | Meshtastic root-topic region; the app subscribes to `msh/{Region}/2/e/#` |
| `MqttSettings:DeviceServer` | empty | `host:port` shown in Connection → "Set up a radio" for radios with their own network. Empty hides that option |
| `MqttSettings:DeviceTls` | `false` | Tells radio owners to turn TLS on, when the relay's radio endpoint uses it. It does not change how the app connects |
| `Map:StyleUrl` / `Map:DarkStyleUrl` | OpenFreeMap `liberty` / `dark` | MapLibre style URLs for the light and dark themes; any style works, including a self-hosted one |
| `Map:DefaultLatitude` / `DefaultLongitude` | not set | Where the map first looks, until the user moves it. Set both or neither; not set, the map fits the nodes |
| `Map:DefaultZoom` | `10` | Zoom (0 to 22) of that view |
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
  "RelayServices": { "Url": "https://services.example.com" },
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

The relay's `RelayAuth:Web:AllowedOrigins` and Relay Services' `Services:AllowedOrigins` must include the origin that serves the
client, or its connections are refused.

## More documentation
- [Login flow](docs/login-flow.md): how the web app, radios and Relay Services sign in, with sequence diagrams.
- [Architecture](docs/architecture.md): the parts and what each one does.
- [Direct messages between web apps](docs/direct-delivery-plan.md): the design record of the `web/` topics, the sealed format, the switch, requests and contact links.
- [Everything else](docs/README.md): the design records.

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
- [QRCoder](https://github.com/codebude/QRCoder): channel invite and contact QR codes.
- [Bootstrap](https://github.com/twbs/bootstrap) and [Bootstrap Icons](https://github.com/twbs/icons).
