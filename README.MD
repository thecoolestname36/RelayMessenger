# RelayMessenger

![RelayMessenger on a phone: conversations, a channel, a message thread and the node map](docs/images/showcase.png)

RelayMessenger is a .NET 10 Blazor WebAssembly (WASM) PWA acting as a dual-purpose gateway between a Meshtastic mesh network and web clients.

![RelayMessenger system topology: Meshtastic radios and browsers meet at an MQTT relay; browsers act as Meshtastic nodes; a separate process, Relay Services, reads the relay with a read-only account and gives browsers history, access and notifications over HTTPS; an optional store on the LAN holds its stored packets](docs/images/system-topology.svg)

## Goal
- A browser-based Meshtastic client that talks to real nodes through an embedded MQTT broker:
  - Channel chat (PSK, AES-CTR) and PKI direct messages.
  - **Nothing is broadcast unless you ask.** Each channel, and each message between two people on the web app, is **Direct** until you choose **Broadcast** for it. Direct goes from web app to web app, sealed, and no radio gets it. Broadcast is Meshtastic on the mesh: radios and everyone on the server can see the traffic. The choice is about what you send; you read everything, whichever way it came. A message with a radio is Broadcast, as a radio has no other way.
  - "Share my contact" in Settings, User gives a link and QR code that starts a Direct message with no request; a first message from someone new is a request you approve or deny.
  - A message to a person says whether it arrived, to a radio and to a web app alike: "Delivered to recipient" once the other device has it, "Relayed, not confirmed by recipient" until then. It never says that anyone read it. When a radio cannot take it (it lacks your key or cannot read the message) it says "Not received" with the reason, and Resend sends it again. Channel messages have no such status.
  - Node map from POSITION packets, and pins that you send to one or more channels or messages.
  - Sharing the browser's location as a Meshtastic position, on a channel either way.
  - Sending your location once in a message (empty Send, or hold Send): a position report plus a message naming you to a radio, one sealed message to a web app; it lands on the other person's map whatever channels are checked.
- Optional services beside the chat: an admin's approval of Broadcast, push notifications and stored history.

## Architecture
- **Relay Broker (`RelayMessenger.Server.RelayBroker`)**, "the relay" below: an embedded MQTT broker (`MQTTnet.Server`):
  - A raw TCP listener on port `1883` for Meshtastic nodes.
  - MQTT-over-WebSocket at `/msh` (served as `wss://`) for web clients.
  - It enforces a topic ACL, stamps each packet with its time and source, and forwards the bytes untouched. It never decrypts, stores or publishes. `msh/` is the Meshtastic mesh; `web/` carries what goes between web apps (messages and Direct channels), for a web session with a proven key only: a radio can neither subscribe nor publish there.
  - With Relay Services in its settings (`RelayServices`), it asks them before it passes on what a web app sends on `msh/`. Radios always pass.
- **Relay Services (`RelayMessenger.Server.Services`)**: a separate, optional process with a REST API and a SignalR hub. It connects to the relay on a port of its own ([below](#how-relay-services-talks-to-the-relay)). Without it, chat, map and messages still work. Its modules:
  - **Access**: the admins, and what they approved: Broadcast, notifications and history, each for a channel or a conversation.
  - **History**: with a store, the encrypted packets and sealed messages of the conversations approved for it.
  - **Push**: Web Push notifications for the conversations approved for them, for a message a web app sent.
- **Client (`RelayMessenger.Client`)**: Blazor WASM PWA that acts as a virtual Meshtastic node:
  - `MqttService` handles the transport.
  - `MessageRouterService` handles routing, send and receive, with its `web/` half for messages and Direct channels. `MeshGate` lets nothing onto `msh/` that the user did not choose.
  - `RelayServicesClient` handles Relay Services: `ApprovalsClient` asks for approvals, `HistorySync` loads missed messages, `NotificationService` notifications.
  - `Services/Mesh/MeshCrypto` + `MeshPacketCodec` handle Meshtastic crypto and `ServiceEnvelope`s.
  - `MeshIdentityService` and `ChannelService` keep the identity and channels in localStorage.
  - `NodeService` holds node and user state.
  - The map (MapLibre GL with OpenFreeMap tiles) and Geolocation are reached via JS interop.
- **Store (`RelayMessenger.Server.Store`)**: a small process on the LAN that holds all stored history in memory. Without it there is no history. It has no connection to the relay.
- **Shared (`RelayMessenger.Shared`)**: what both sides agree on: the identity proof, send limits, the Relay Services contract and the `web/` format (`WebTopic`, `WebMessage`, `DirectChannel`).
- **UI**: a single page in the style of the Meshtastic Android app, with bottom tabs for Conversations (channels and messages in one list, newest first), Nodes, Map, Settings and Connection. Connection has a live packet stream for debugging: decrypted packets in full, and undecryptable ones with their ciphertext truncated.

See `docs/architecture.md` for the full flow and for how to configure physical nodes.

### How Relay Services talks to the relay
The relay has a port for Relay Services alone, beside the one for web clients and the one for radios. Relay Services opens three WebSockets to it, one for each
module. The relay never calls Relay Services.

```
                                    RELAY SERVER
 Web clients ── tunnel or proxy ──> port 5000   web clients, and radios behind the Meshtastic phone app
 Radios ──────────────────────────> port 1883   radios
                          firewall
 RELAY SERVICES ─────────────╪────> port 5002   Relay Services only
   History  <── a copy of each packet ───────────  /msh
   Push     <── a copy of each packet ───────────  /msh
   Access   <── "may this web app broadcast?" ───  /approval
            ─── yes / no ───────────────────────>
```

- **The firewall keeps the port to the Relay Services server**, and no tunnel or proxy leads to it, so nobody on the internet can reach it:
  `sudo ufw allow from <address of Relay Services> to any port 5002 proto tcp`.
- **There is no password.** Relay Services has an X25519 key pair. It makes the pair itself (`relay.key` in its state folder), and the relay has only the public half in its
  settings. At each login the relay sends a random challenge that only the holder of the private key can answer, as web clients prove their identity.
  Nothing that goes over the network can be used to log in again.
- **Each login works only on its own port.** The relay takes Relay Services' key on no other port, and neither a web client nor a radio on this one.
- **History and Push only listen**: the relay refuses everything they publish. **Access only answers**: no MQTT runs on its connection, so it gets no packet and can send
  none. Nothing stored can get back to a radio on any of the three.
- **The relay asks for each packet a web app sends on `msh/`** and passes it on only after a yes. No connection, or no answer within 2 seconds, is a no. Radios always
  pass, and `web/` is never asked about. Without Relay Services in its settings the relay asks nobody, and every web app may broadcast.
- Each lost connection is opened again by itself: the one of Access every 2 seconds at most, because no web app may broadcast without it, those of History
  and Push after 1 to 30 seconds. `/health/ready` on Relay Services says which one is down.

The traffic between the two servers is not encrypted unless you put TLS on the port (an `https://` URL with a `Certificate`, and `wss://` in `Services:RelayUrl`). Messages
are sealed either way.

## Key Technical Notes
- **Strict Protocol Compliance**: Everything under `msh/#` is standard Meshtastic binary Protobuf (`ServiceEnvelope` on `msh/{region}/2/e/{channel}/{!gateway}`). JSON is forbidden for mesh data. `web/` is not Meshtastic and no radio sees it; JSON appears only inside its sealed payload.
- **Crypto (client-side, managed)**: Implemented with BouncyCastle via the Meshtastic NuGet, because WebCrypto lacks AES-CCM. The relay never sees keys or plaintext, and no server holds a key that opens a message: Relay Services sees only public keys (a channel's, derived in the web app from its name and PSK, and each person's) and signatures, and serves a conversation to its members only ([docs/no-server-keys-plan.md](docs/no-server-keys-plan.md)).
  - Channels: AES-CTR with the expanded PSK (`AQ==` = default LongFast key).
  - DMs (Broadcast): X25519 + AES-CCM (PKI).
  - Direct (`web/1/{scope}/{kind}/{address}/{from}`): a message between two people (`dm`) is sealed between their two identity keys (X25519, HKDF-SHA256, AES-256-CCM), a channel's (`ch`) with a key made from its name and PSK. Sizes are Meshtastic's: a text is at most 200 bytes. The relay and Relay Services see who writes, to whom or in which channel, when and how large, never what. A channel with a public key or none can be read by anyone who knows its name. See [docs/conversation-modes-plan.md](docs/conversation-modes-plan.md) §5.
- **Identity**: an X25519 key pair and names, generated on first run, stored in localStorage, announced via NODEINFO once you first send something, and regenerable or restorable (paste a saved private key) in Settings. The node number is never chosen: it is `crc32(public key)`, as Meshtastic firmware 2.8 numbers nodes, so a new key is a new node.
- **Coordinates**: divide `LatitudeI` / `LongitudeI` by 10,000,000; drop missing or `(0,0)`.
- **State**: the client `NodeService` applies position updates Last-Write-Wins by timestamp. The relay holds no state.

## Traffic quick reference
The figure shows how the web client, the radios and Relay Services connect, and how stored history is kept away from the radios. Each column is a place, each pill one kind of traffic, drawn between the places it travels and pointing
at where it goes, in the colour of who sends it: the web client navy, Relay Services dark green, the relay light green, radios
orange. An orange dashed outline marks traffic from the web to the air: the one way a web client reaches a radio, with a new
packet it sends, relayed live like any MQTT downlink. A black dashed outline marks traffic from the air to the web: a radio's
packet reaching the web clients, whether the radio is online through the phone app or by itself. Red pills end in a cross: those paths do not exist.

The figure does not show Direct channels (`web/1/ch/{kind}/{channel}/{from}`, handed to every member's app), the relay's
approval question to Relay Services, or the store.

![Traffic between web clients, the relay, Relay Services and radios](docs/images/mqtt-flows.svg)

**Radio safety: old packets never reach a radio.** A gateway radio puts what it receives over MQTT on the air, so stored
history must never be delivered to one. The split guarantees it, without trusting the web client:
- **The relay has nothing old.** It stores no packets, sends nothing on connect or subscribe, clears the retain flag on every
  publish and keeps no sessions. Radios get only what is published live, as it happens. A web client cannot connect under a
  radio's client id, so it can never take over that radio's connection.
- **Relay Services and the store cannot publish.** Neither has code that publishes to MQTT, and the relay refuses every publish
  from a service account. Stored packets leave one way: in the HTTPS response to the browser that asked.
- **Radios cannot ask.** History is behind an HTTPS API and a key proof; MQTT has no request for it.
- **The web client never republishes.** Everything it publishes on `msh/` passes one gate, which takes only a packet of its own,
  in a conversation the user sends in on Broadcast. Stored packets are decoded and shown, never sent back, and never answered on
  `msh/` (no acknowledgments, position or NodeInfo replies to history). The one thing it may answer a stored message with is a
  confirmation on `web/`, which no radio can subscribe to.
- **Each packet goes out once.** When the relay does not confirm one, the message says "Unconfirmed", and only the user sends it
  again, with a long press. The relay keeps no memory of packets, so one that had arrived then goes on the air a second time.
- **A confirmation puts nothing old on the air.** When a radio answers a message, the web client may send it two things: an
  acknowledgment, if the radio asks for one, and its own NodeInfo, if the radio said that it lacks the key. Only a live answer
  gets either, never a stored or an old one.
- **Covered by tests.** `RadioSafety_*` in the relay's, the store's and the client's tests, `ServiceAccount_CannotPublish`,
  `ServicesNeverPublish_NotInCode_AndNotWhileServingHistory` and `PagedPacket_NeverTriggersAckPositionOrNodeInfoReply` (the list is
  in `AGENTS.md`). They must keep passing.

## Approvals
Where Relay Services is registered at the relay, an admin approves three things, each on its own, for a channel or for a
conversation between two people: **Broadcast** (sending on the mesh), **notifications** and **history**. An approval is the
whole channel's, or holds in both directions; nobody is approved as a person. Any member asks in the conversation's settings; an
admin's own request is approved at once, and an admin can approve a channel they are in before anybody asks. A no blocks until
an admin changes it.

- Until Broadcast is approved, a channel is read as usual and what you write there goes Direct. A radio's message to you can be
  read but not answered.
- While Relay Services does not answer, nothing a web app sends passes on the mesh. A channel text goes to the web apps and says
  "Broadcast failed, sent Direct". Radios go on.
- A relay without Relay Services asks nothing: everybody broadcasts as they choose.

## Message history
Chat is stored in two places.

- **On the server, only what an admin approved for history**, and only with a [store](#store-relaymessengerserverstore), which
  holds it in memory: a restart of the store empties it, a restart of Relay Services does not. Storage starts when it is approved:
  nothing older exists. Only members read it, a channel's from the time they joined, or from when the link was made that they
  opened ([docs/history-link-plan.md](docs/history-link-plan.md)). The server signs that time and the app keeps it, so the server has
  no list of who is in a channel, and a new device starts from then on. Taking the approval back deletes it at once,
  and either of two people can end the history of their conversation. A message between two people leaves the server once both
  sides have it. A radio's message is filed by node number; with a radio before firmware 2.8 nothing of the conversation is stored.
- **On each device, the newest 5,000 messages per conversation** (10,000 in all), in that browser's own storage. It is not shared:
  another user, or your own other browser, never sees it.

The app asks for the messages it is missing by itself (it proves that it has a channel's key by a signature, never by sending the
key). **History is on or off for a whole conversation and everybody in it.** On, the server stores what is written there, by radios too, and every
member's app loads it. Off, it stores nothing, and what it had is deleted at once. Nobody has a switch of their own.

- **Radios never get history** (see Radio safety above), so old traffic cannot be put on the air.
- **Privacy.** Messages stay encrypted where they are stored, but a conversation's members can download its stored history, and
  the server sees who sent what and when. A channel with a public key or none can be read by anyone who knows its name.

## Notifications
A chat can notify while the app is closed, through the browser's own push service (Web Push). Chrome, Edge and Firefox on
Android and desktop work; iPhones are not supported yet.

- **A chat notifies once an admin approved notifications for it.** History and a store are not needed.
- **Each person decides for their own device.** The browser's permission is asked once, and each chat can be switched off.
- **No key goes to the server.** A Direct text alerts by where it was published. For a text on the mesh the sending web app says
  what it is on the packet (a header the relay hands to Relay Services only) and signs a channel text with a key made from the
  channel's, so Relay Services can alert without reading it.
- **A message sent from a radio does not notify**: you see it when you open the app.
- **The notification holds no message text.** It says which channel, or that a direct message came, and "New message" when this
  device loads that chat's history, "New activity" when not.

The design of Relay Services is in [docs/relay-services-plan.md](docs/relay-services-plan.md) and
[docs/approvals-contract.md](docs/approvals-contract.md).

## Development Commands
The application's projects are in `src/`, the test projects in `test/`.

```bash
dotnet build RelayMessenger.sln --nologo -v normal
dotnet test RelayMessenger.sln --nologo -v normal
dotnet test test/RelayMessenger.Server.RelayBroker.UnitTests/RelayMessenger.Server.RelayBroker.UnitTests.csproj --filter "FullyQualifiedName~<TestName>" --nologo -v normal
```

To run it locally, start each in its own terminal, then open http://localhost:5001 (the store is needed for history only, and the Development settings register nothing at the relay, so nothing needs an approval):
```bash
dotnet run --project src/RelayMessenger.Server.RelayBroker
dotnet run --project src/RelayMessenger.Server.Store
ASPNETCORE_ENVIRONMENT=Development Store__Url=http://localhost:5200 dotnet run --project src/RelayMessenger.Server.Services
dotnet run --project src/RelayMessenger.Client
```

The browser regression run (`test/RelayMessenger.RegressionTests/scripts/run-all.sh`) drives the whole system in headless Chromium
with fake radios; see `test/RelayMessenger.RegressionTests/AGENTS.md`.

## Configuration (for operators)

All four parts are configured with `appsettings` JSON. Nothing is needed to try it locally (the Development files are
committed); a deployment adds its own values in a git-ignored `appsettings.Production.json` (the servers also read an
`appsettings.Local.json`, which is for a development machine: the release scripts leave it out), so secrets and hostnames stay out of the repository.

### Relay Broker (`RelayMessenger.Server.RelayBroker`)

Sources, later wins: `appsettings.json`, `appsettings.{Environment}.json`, `appsettings.Local.json` (next to the app),
environment variables (`RelayAuth__Web__AllowedOrigins__0`: `__` replaces `:`, a list index replaces the array position), then the
command line. The relay reads its settings at start-up (only the `Kestrel` section reloads on change, for certificate
renewal): restart it after changing anything else.

| Setting | Default | Meaning |
|---|---|---|
| `Kestrel:Endpoints:Web:Url` | `http://localhost:5000` | Where the web endpoint listens: HTTP plus the `/msh` WebSocket. Put TLS in front of it (a tunnel or proxy) or give it an `https://` URL with a `Certificate` |
| `Kestrel:Endpoints:Radio:Url` | `http://*:1883` | The raw MQTT listener for radios with their own Wi-Fi or Ethernet. Remove the endpoint for no raw listener (radios then use the phone app). An `https://` URL with a `Certificate` gives MQTT over TLS |
| `Kestrel:Endpoints:Services:Url` | none | The port for Relay Services alone, e.g. `http://192.168.1.11:5002`. It takes nobody else, and they can log in on no other. Let the firewall take it from their server only, and lead no tunnel or proxy to it |
| `RelayServices:PublicKey` | none | The public key of Relay Services. They write it to their log at every start, and `scripts/release-services.sh --key` prints it. With this or the port set, the relay asks them before it passes on what a web app sends on `msh/`, and refuses while they are not connected. Without both, nothing needs an approval |
| `RelayServices:AsksForApproval` | `true` | `false`: the relay never asks, and every web app may broadcast; Relay Services then serves history and notifications only |
| `RelayAuth:Device:Username` / `Password` | none | The radio login. Both must be set, or no radio can connect (the relay warns at start-up). This is a secret: keep it in `appsettings.Production.json` (git-ignored) or an environment variable |
| `RelayAuth:Web:AllowedOrigins` | `[]` | Browser origins allowed to open the `/msh` WebSocket (`https://relay-app.example.com`, or `*.example.com` for subdomains). **Empty allows every origin**: set it in production |
| `RateLimit:Enabled` | `true` | Publish limits for web sessions (both below); a client over the limit is disconnected. Radios are not limited |
| `RateLimit:Web:PermitsPerSecond` / `Burst` | `1` / `3` | Average publishes per second on `msh/`, and how many may go back to back |
| `RateLimit:WebDirect:PermitsPerSecond` / `Burst` | `1` / `3` | The same for `web/` (messages and Direct channels), counted apart, so a Direct text and a mesh packet never wait for each other |
| `Logging:LogLevel` | `Information` | Standard ASP.NET Core logging |

Editors with JSON Schema support (Visual Studio, VS Code, Rider) complete and check these settings from
[`src/RelayMessenger.Server.RelayBroker/appsettings.schema.json`](src/RelayMessenger.Server.RelayBroker/appsettings.schema.json): every section, type,
default and limit is described there. The committed files point at it with `$schema`; add the same line to your
`appsettings.Production.json` (`"$schema": "./appsettings.schema.json"` when it sits next to it).

Example `appsettings.Production.json` for a relay behind a tunnel on the same machine:

```json
{
  "Kestrel": { "Endpoints": { "Services": { "Url": "http://192.168.1.11:5002" } } },
  "RelayAuth": {
    "Device": { "Username": "radio", "Password": "a-long-random-password" },
    "Web": { "AllowedOrigins": [ "https://messenger.example.com" ] }
  },
  "RelayServices": { "PublicKey": "<the public key of Relay Services>" }
}
```

Direct HTTPS with Let's Encrypt certificate files, plain-HTTP LAN setups and radio TLS are covered in
`src/RelayMessenger.Server.RelayBroker/AGENTS.md` (Hosting).

### Relay Services (`RelayMessenger.Server.Services`)

Optional: leave it out, and leave the client's `RelayServices:Url` empty, for chat, map and messages only. To have an admin approve what web apps broadcast, give the relay its public key and a port for it (`RelayServices:PublicKey` and `Kestrel:Endpoints:Services`, above). The same
sources apply as for the relay. A value it cannot use (a malformed address, an empty region, a key that is none) stops it at
start-up with a message.

| Setting | Default | Meaning |
|---|---|---|
| `Kestrel:Endpoints:Web:Url` | `http://localhost:5100` | Where the REST API and the hub listen. Put TLS in front, on its own hostname, without asking browsers for client certificates |
| `Services:RelayUrl` | `ws://localhost:5002/msh` | The relay's port for Relay Services: `ws(s)://host:5002/msh`. The default fits a relay on the same machine |
| `Services:PrivateKey` | generated | The private key for the relay (base64 X25519). Leave it empty: it is then made at the first start and kept in `relay.key` in the state folder. A lost or new key means a new `RelayServices:PublicKey` at the relay, and ends the history of every channel link and what each member may read of a channel so far: they start from then on |
| `Services:Region` | `US` | The root-topic region. It must match the client's `MqttSettings:Region` |
| `Services:AllowedOrigins` | `[]` | Web app origins allowed. **Empty refuses every browser** |
| `Services:StateDirectory` | `.` | Where `relay.key` (the private key for the relay), `approvals.json` (what the admins answered) and `subscriptions.json` are saved. Back them up |
| `Access:AdminKeys` | `[]` | Admins: base64 X25519 **public** keys (see below) |
| `Access:MaxApprovalRequests` | `100` | Most approval requests waiting for an admin at once |
| `History:Enabled` | `true` | Turn history off: its routes answer 404 and nothing is stored |
| `Store:Url` | empty | The [store](#store-relaymessengerserverstore), e.g. `http://192.168.1.13:5200`. Empty: no history; everything else works |
| `Store:Key` | empty | The store's shared secret, the same value as in its settings |
| `History:PingIntervalSeconds` | `5` | How often History pings the relay (1 to 60), so that it knows on a quiet link that nothing was missed |
| `Push:Enabled` | `false` | Turn notifications on |
| `Push:VapidSubject` | none | Required with Push: a `mailto:` or `https:` contact the push services can reach |
| `Push:Vapid:PrivateKey` | generated | Made and saved in `appsettings.Local.json` on the first start. Keep it: a new key ends every subscription |
| `Push:ExtraEndpointOrigins` | `[]` | For the regression run's fake push service only. Leave it empty: it widens where the server may send requests |

The schema is [`src/RelayMessenger.Server.Services/appsettings.schema.json`](src/RelayMessenger.Server.Services/appsettings.schema.json).

Example `appsettings.Production.json`:

```json
{
  "Services": {
    "RelayUrl": "ws://192.168.1.11:5002/msh",
    "Region": "US",
    "AllowedOrigins": [ "https://messenger.example.com" ]
  },
  "Access": { "AdminKeys": [ "<your public key>" ] },
  "Store": { "Url": "http://192.168.1.13:5200", "Key": "a-long-random-value" },
  "Push": {
    "Enabled": true,
    "VapidSubject": "mailto:you@example.com"
  }
}
```

`scripts/release-relaybroker.sh`, `scripts/release-services.sh` and `scripts/release-store.sh` build and install each part as a systemd
service on its server and ask before switching to the new release; `--rollback` goes back. They release tags, never a
branch: the newest `release/v*` tag on GitHub's `main`, checked out detached (`scripts/release-tag.sh`), so tag a release and push the tag
before releasing it. A tag that moved after it was released is refused; to go back, use `--rollback`.

**Connecting it to the relay.** Relay Services logs in with a key pair, not with a password ([how](#how-relay-services-talks-to-the-relay)).
1. On the Relay Services server, run `scripts/release-services.sh --key`. It prints the public key, and makes the key pair first when there is none. It works before the first release.
2. In the relay's settings, put the public key in `RelayServices:PublicKey` and open a port with `Kestrel:Endpoints:Services:Url`. Restart the relay.
3. On the relay's server, let the firewall take that port from the Relay Services server only.
4. In Relay Services' settings, point `Services:RelayUrl` at that port and restart it. Its log then says "is connected on" for `admin` and "subscribed on" for
   `history` and `push`. If the key is not the one the relay has, both logs show the public key that was used.

The release scripts copy the settings into each release, so there "restart" means releasing again: `--no-pull` builds what is checked out.

To replace the key, delete `relay.key` in the state folder, then do steps 1 and 2 again and restart both. The private key never leaves that server.
It also signs from when each member may read a channel's stored history ([docs/history-link-plan.md](docs/history-link-plan.md)), so with a new one everybody
starts from then on, and links made before give no history any more.

**Becoming the admin.** The admin is an identity (key pair) in the web app; Relay Services is told its **public** key.
1. Open the app, Settings → Security, and copy the **public key** (never the private key: only the
   public one is needed, and a private key in the list never matches).
2. Put it in `Access:AdminKeys` (or `Access__AdminKeys__0`) and restart Relay Services.
3. Reconnect the app. On the **Connection** tab, Relay Services → **Approvals** then says "You are an admin" and lists what others ask for.

To use the same admin identity in another browser, paste the saved private key under Settings → Security there. Each
browser origin keeps its own identity. A lost admin key is replaced by editing the list and restarting.

### Store (`RelayMessenger.Server.Store`)

Needed for history only: a small process that holds every stored packet in its memory. Relay Services keeps none, so they can be
restarted without losing them. Messages sent while Relay Services is down are not stored, and a restart of the store empties it.
Only Relay Services talks to it: give it a LAN address, no tunnel, and open its port to the Relay Services machine only. The same
sources apply as for the relay. The design is in [docs/store-plan.md](docs/store-plan.md).

| Setting | Default | Meaning |
|---|---|---|
| `Kestrel:Endpoints:Store:Url` | `http://localhost:5200` | Where it listens: its LAN address, e.g. `http://192.168.1.13:5200` |
| `Store:Key` | empty | A shared secret Relay Services must send (`Store:Key` in its settings). Empty lets in whoever reaches the port |
| `History:MaxPackets` | `50000` | Most packets kept; when full, one is dropped for each new one. It also bounds the bytes, at 1 KB for each packet of the limit. Full of mesh packets, the process uses about 180 MB |

### Client (`RelayMessenger.Client`)

A static site (Blazor WebAssembly). Settings are `wwwroot/appsettings.json`, then `appsettings.{Environment}.json`: a
deployment puts its own in `appsettings.Production.json` (git-ignored). On a development machine an optional
`appsettings.Local.json` (git-ignored) comes last; in Production the app does not ask for it. The files are read by the browser,
so **they are public: never put secrets in them.** Serve `index.html`,
`appsettings*.json` and `service-worker.js` with `Cache-Control: no-cache` (`wwwroot/_headers` does this on Cloudflare
Pages) so a new release is picked up on the next visit.

To release, `scripts/release-client.sh` builds a clean Release into `publish/client`, removes the dev and local config,
checks the result (one release stamp, no leftover placeholders, a filled import map, a `wss://` relay address in
`appsettings.Production.json`, `_headers` present with its Content-Security-Policy filled in) and, after asking, uploads it to Cloudflare Pages with `npx wrangler`
(no global install). Deploying needs `CLOUDFLARE_API_TOKEN` (a token with only Account → Cloudflare Pages → Edit),
`CLOUDFLARE_ACCOUNT_ID` and `RELAYMESSENGER_PAGES_PROJECT` in your shell, never in the repo. `--build-only` stops before the upload,
`--branch <name>` deploys a preview, `--help` lists the rest. Production gets a `release/v*` tag on `main` only, as the servers do:
the checkout must be exactly that tag, with nothing uncommitted (`--allow-untagged` for a test build).

| Setting | Default | Meaning |
|---|---|---|
| `MqttSettings:BrokerUrl` | none | **Required.** The relay's WebSocket address, e.g. `wss://relay.example.com/msh` (`ws://` only for local development: an https page cannot use it) |
| `RelayServices:Url` | empty | Relay Services' address, e.g. `https://services.example.com`. Empty hides approvals, history and notifications |
| `MqttSettings:Region` | `US` | Meshtastic root-topic region; the app subscribes to `msh/{Region}/2/e/#` |
| `MqttSettings:DeviceServer` | empty | `host:port` shown in Connection → "Set up a radio" for radios with their own network. Empty hides that option |
| `MqttSettings:DeviceTls` | `false` | Tells radio owners to turn TLS on, when the relay's radio endpoint uses it. It does not change how the app connects |
| `Map:StyleUrl` / `Map:DarkStyleUrl` | OpenFreeMap `liberty` / `dark` | MapLibre style URLs for the light and dark themes; any style works, including a self-hosted one |
| `Map:DefaultLatitude` / `DefaultLongitude` | not set | Where the map first looks, until the user moves it. Set both or neither; not set, the map fits the nodes |
| `Map:DefaultZoom` | `10` | Zoom (0 to 22) of that view |
| `DefaultChannel:Name` / `Psk` | not set (`Default`, `AQ==`) | The one channel a browser starts with, in place of the built-in one (below) |
| `DefaultChannel:BroadcastPosition` | `false` | Our position is shared on that channel, the way the user sends there |
| `DefaultChannel:PositionRequests` | `false` | That channel answers position requests while the user sends on Broadcast there |
| `DefaultChannel:PositionPrecision` | `13` | Position precision in bits for it (10 to 19, or 32 for precise) |
| `LocationSharing:IntervalMinutes` | `5` | Default longest time between position broadcasts (1 to 1440) |
| `LocationSharing:SmartEnabled` | `true` | Also broadcast after moving far enough |
| `LocationSharing:SmartMinDistanceMeters` | `100` | Distance that counts as moved (10 to 10000) |
| `LocationSharing:SmartMinIntervalSeconds` | `30` | Shortest time between smart broadcasts (5 to 3600) |

The `LocationSharing` values are only defaults: they apply until a user changes them in Settings → Position, and the
user's saved values then win. Out-of-range values are clamped.

The schema for these settings is [`src/RelayMessenger.Client/appsettings.schema.json`](src/RelayMessenger.Client/appsettings.schema.json)
(types, defaults, limits and descriptions for editors). The committed files point at it with `$schema`; in your own
file add `"$schema": "../appsettings.schema.json"`.

Example `wwwroot/appsettings.Production.json`:

```json
{
  "MqttSettings": { "BrokerUrl": "wss://relay.example.com/msh", "Region": "EU_868" },
  "RelayServices": { "Url": "https://services.example.com" },
  "Map": { "StyleUrl": "https://tiles.example.com/styles/light" }
}
```

**Default channel.** `DefaultChannel` is the one channel (name and key) a browser has the first time it runs, in place of
the built-in `Default`, so your community opens on its own channel. It starts without a number and Direct, like every channel.
`Name` is at most 11 bytes with no `/`, `#` or `+`; `Psk` is base64 of 16 or 32 bytes (`AQ==` is Meshtastic's default
key; empty means no encryption). Our position can go out on only one channel, so the flag lives here: with
`"BroadcastPosition": true` this channel carries it, at `PositionPrecision` (capped for the key, as for any saved value);
`"PositionRequests": true` answers position requests, once the user sends on Broadcast there.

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
- [Unicast, multicast, broadcast](docs/conversation-modes-plan.md) and [approvals](docs/approvals-contract.md): the design of Direct and Broadcast.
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
