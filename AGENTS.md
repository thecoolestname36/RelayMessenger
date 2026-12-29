# AGENTS.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview
RelayMessenger is a .NET 10 Blazor WebAssembly (WASM) PWA acting as a dual-purpose gateway between a Meshtastic mesh network and web clients.

**Layout:** the application's projects are in `src/`, the test projects (unit tests and the regression run) in `test/`, each in a folder with the project's name; `RelayMessenger.sln`, `docs/` and `scripts/` are at the top. "The relay" is `RelayMessenger.Server.RelayBroker`. Design records in `docs/` from before 2026-12-28 name it `RelayMessenger.Server.Relay`, and give paths without `src/` and `test/`.

**Two ways to send, and only one touches `msh/`:** a message between two people and a text in a channel go **Direct** (web app to web app, sealed, on `web/`) unless the user chooses **Broadcast** (Meshtastic on `msh/`, which radios transmit). The choice is each member's own, per conversation, and only about sending: what arrives is shown whichever way it came. A message with a radio is Broadcast by nature. What is built and why: `docs/conversation-modes-plan.md` (the calls for approvals: `docs/approvals-contract.md`).

**Each server adds to the one before it.** A relay alone: everybody talks freely. With Relay Services registered at the relay: an admin approves Broadcast, notifications and history. With the store: history.

- **Relay Broker (`RelayMessenger.Server.RelayBroker`)**, "the relay": the embedded **MQTT Broker** (`MQTTnet.Server`):
  - a raw TCP listener on port `1883` (Meshtastic nodes);
  - an MQTT-over-WebSocket endpoint at `/msh` (web clients, and radios behind the Meshtastic phone app, via `wss://`);
  - with Relay Services, an endpoint for them alone (`Kestrel:Endpoints:Services`, e.g. port `5002`): `/msh` for History and Push, `/approval` for Access.

  It does **not** publish, decrypt or store anything. It enforces the topic ACL (`TopicAcl`: `msh/` for the mesh; `web/` only for a web session with a proven key, never for a radio), stamps every mesh publish and `web/` message with its time and source (`RelayStamp`) and forwards the bytes untouched. It removes every property a client sent, except the `app-*` headers (`AppHeaders`) of a proven web session on the topics they belong on, which only a service account is handed.

  **With Relay Services in its settings (`RelayServices:PublicKey`, or the endpoint) it asks before it passes on what a web app sends on `msh/`** (on the WebSocket `/approval`, which Relay Services opens on its own endpoint and no MQTT runs on; the relay calls nobody; only for this does it read an envelope's headers). It asks every time and keeps no answer. No answer within 2 s is a no, also while Relay Services is down. Radios always pass, and `web/` is never asked about.
- **Relay Services (`RelayMessenger.Server.Services`)**: a second process, REST (`/api/v1`) and SignalR. The host composes the modules **Access** (admins' keys, requests and approvals in `approvals.json`; answers the relay's question), **History** (on only with a store: it hands the encrypted packets and sealed `web/` messages of approved conversations to the store and serves them to members, a channel member from when it joined, or from when the link it came with was made: a time the server signed and the app keeps, so there is no list of members; `docs/history-link-plan.md`, `docs/dm-history-cursors-plan.md`) and **Push** (Web Push for conversations approved for notifications, with or without a store), each its own project on top of `...Services.Common`. A module reads the relay over its own read-only MQTT connection and never publishes; Access has one to be asked on. All three log in with the one key of Relay Services (`relay.key`, X25519; the relay has the public half), on an endpoint that takes nobody else (README, "How Relay Services talks to the relay"). **No server holds a key that opens a message, and every module serves members only:** a conversation is named by public keys (a channel has two sides: Direct `dc:{channel id}`, Broadcast `ch:{hash}:{keyId}:{name}`; a message `dm:{keyLo}:{keyHi}`), and a caller is a member when it shows a member certificate (an Ed25519 signature by the channel's key over its own identity key) or is one of the message's two keys (`MembershipRule`, reached through `IMembership`). A radio's message, which carries no key, is filed by its node pair inside History (a known limit) and never notifies.
- **Store (`RelayMessenger.Server.Store`)**: a third process, a minimal API on the LAN that only Relay Services calls (`Store:Url`). It holds every stored packet, in memory (`docs/store-plan.md`); Relay Services keeps none. Without it there is no history. No MQTT.
- **Client (`RelayMessenger.Client`)**: Blazor WASM PWA acting as a virtual Meshtastic node.
  - `MqttService` handles the transport. `MeshGate` is asked last before a packet leaves on `msh/`, `BroadcastRule` by the router before it builds one.
  - `MessageRouterService` handles send and receive, dedupe and dispatch, split into partial files: `.Web.cs` (`web/`, messages and Direct channels), `.Broadcast.cs` (where the user may send on the air, and a refused Broadcast), `.Receipts.cs` (`docs/dm-confirmation-plan.md`), `.HeldDms.cs`, `.NodeInfo.cs`, `.Positions.cs`, `.Waypoints.cs` and `.Sending.cs`.
  - `Services/Direct/` holds the state of messages (mode, requests, contact links). `MqttService` and `OutboundQueue` have a second lane for `web/`.
  - `Services/Approvals/ApprovalsClient` asks for approvals and keeps what was answered. `Services/History/HistorySync` (with the pure `HoleBook`) pages missed history, newest first (`docs/history-sync-plan.md`), and posts the cursors of stored messages.
  - `Services/RelayServices/RelayServicesClient` is the REST and hub client; `NotificationService` handles Web Push per chat. An empty `RelayServices:Url` hides every services feature.
  - `Services/Mesh/MeshCrypto` + `MeshPacketCodec` handle managed Meshtastic crypto and `ServiceEnvelope`s; `ChannelSigner`, `DirectChannelKeys` and `ChannelKeyring` derive a channel's keys and member certificates from its name and PSK, and `Services/ConversationIds` names a conversation and proves membership.
  - `MeshIdentityService` and `ChannelService` persist to localStorage.
  - `NodeService` holds LWW positions and the user directory.
  - UI: a single page (`/`) with bottom tabs: Conversations, Nodes, Map, Settings, Connection (`Views/`).
- **Shared (`RelayMessenger.Shared`)**: `NodeStateModel`, the relay rules both sides need (`RelayProtocol`, the identity proof, `MeshEnvelope`, the relay's question `BroadcastCheck`) and the Relay Services contract (`Services/`: REST records, routes, hub names, conversation ids, channel signatures, the membership rule, the app headers). `WebTopic`, `WebMessage` and `DirectChannel` are the `web/` contract. `/history/page` carries stored packets as opaque bytes (mesh envelopes and sealed `web/` messages); mesh data itself is Meshtastic protobufs only.
- **Tests**: xUnit projects.
  - `RelayMessenger.Client.UnitTests`: crypto, signers, codec, router, approvals, views.
  - `RelayMessenger.Server.RelayBroker.UnitTests`: ACL, stamps, app headers, service accounts, the approval question, `RadioSafety_*`.
  - `RelayMessenger.Server.Services.UnitTests`: the composed host, end to end with a real relay and store. Each module and `Common` has its own `.UnitTests`.
  - `RelayMessenger.Server.Store.UnitTests`: the store and the repository contract.
  - `RelayMessenger.Shared.UnitTests`: ids, channel signatures, the membership rule, the contract guard.
- **Regression run** (`RelayMessenger.RegressionTests`): end to end in headless Chromium against a local stack with fake radios. Checklist in its `REGRESSION.md`, how to run in its `AGENTS.md` (`scripts/run-all.sh`). Run it before committing changes to identity, the relay, approvals, history, the node database or saved preferences.

## Project Plan & Key Files
- **Implementation Plan**: Read `docs/architecture.md` for the current architecture; `docs/README.md` lists the design records. `docs/archive/` holds historical phase plans that may describe removed processing.
- **Critical Files**:
  - `src/RelayMessenger.Server.RelayBroker/Program.cs`, `Broker/TopicAcl.cs`, `Broker/RelayGuards.cs`, `Broker/RelayStamp.cs`, `Broker/AppHeaderFilter.cs`, `Broker/BroadcastEnvelope.cs`, `Approval/SocketBroadcastApproval.cs` (see its AGENTS.md)
  - `src/RelayMessenger.Server.Services/Program.cs`; `...Services.Access/Services/ApprovalService.cs`, `ApprovalBook.cs`, `SavedAnswers.cs`; `...Services.History/Services/HistoryService.cs`, `HistoryStamps.cs`, `Hosted/HistoryIngest.cs`; `...Services.Push/Services/Alerts.cs`
  - `src/RelayMessenger.Client/Services/MeshGate.cs`, `BroadcastRule.cs`, `MessageRouterService.Broadcast.cs`
  - `src/RelayMessenger.Client/Services/Mesh/MeshCrypto.cs`, `MeshPacketCodec.cs`, `ChannelSigner.cs`, `DirectChannelKeys.cs`; `Services/ConversationIds.cs`; `docs/no-server-keys-plan.md`
  - `src/RelayMessenger.Shared/Services/WebTopic.cs`, `WebMessage.cs`, `DirectChannel.cs`, `MembershipRule.cs`, `KeyedConversationId.cs`, `ChannelSignature.cs`, `ChannelThumbprint.cs`, `HistoryStamp.cs`, `AppHeaders.cs`; `Shared/BroadcastCheck.cs`
  - `src/RelayMessenger.Client/Services/History/HistorySync.cs`, `Services/Approvals/ApprovalsClient.cs`, `Services/RelayServices/RelayServicesClient.cs`
  - `src/RelayMessenger.Client/Services/MessageRouterService.cs`, `MqttService.cs`, `NodeService.cs`, `MeshIdentityService.cs`, `ChannelService.cs`
  - `src/RelayMessenger.Client/Pages/Index.razor` (the one page) and its tabs in `src/RelayMessenger.Client/Views/`

## Development Commands
Always pass `--nologo -v normal` to `dotnet` commands to keep output concise:
```bash
dotnet restore
dotnet build --nologo -v normal
dotnet test test/RelayMessenger.Server.RelayBroker.UnitTests/RelayMessenger.Server.RelayBroker.UnitTests.csproj --nologo -v normal
dotnet test test/RelayMessenger.Server.RelayBroker.UnitTests/RelayMessenger.Server.RelayBroker.UnitTests.csproj --filter "FullyQualifiedName~<TestName>" --nologo -v normal
```

## Testing Against Real Firmware (`meshtasticd`)
For checks by hand, next to the automated regression run (which does not use it: its radios are the fakes in `test/RelayMessenger.RegressionTests/Program.cs`). Start the local stack first (`test/RelayMessenger.RegressionTests/scripts/start-stack.sh`, or `--registered` for a relay that asks for approvals: radio port 1883, relay 5000 (5002 for Relay Services), Services 5100, store 5200, app 5001) and stop it afterwards (`stop-stack.sh`).

The radio login is `RelayAuth:Device` in `src/RelayMessenger.Server.RelayBroker/appsettings.Development.json`. Read it into `RADIO_USER` and `RADIO_PASS` at run time; never write it into a script, a doc or output.

Meshtastic's firmware as a Linux program. With a simulated radio only the LoRa hardware is missing; the MQTT client, encryption, node database and acknowledgments are the real code. Use it when a question is about what a radio really does. Used here on Ubuntu 24.04 with 2.7.26 and 2.8.3.

**Install without root**, in a folder outside the repo: download the `.deb` from Meshtastic's PPA (`ppa.launchpadcontent.net/meshtastic/beta` or `/alpha`; path and SHA-256 are in `dists/noble/main/binary-amd64/Packages.gz`), check the hash, unpack with `dpkg-deb -x`. Unpack what `ldd` reports missing the same way (`apt-get download libyaml-cpp0.8 libsdbus-c++1 libgpiod2t64 ...`). The Python CLI that configures it: `pip3 install --target <py> meshtastic`.

```bash
# One node; a second one needs its own state folder, -h and -p. Set LD_LIBRARY_PATH for this command only.
LD_LIBRARY_PATH=<libs>/usr/lib/x86_64-linux-gnu <fw>/usr/bin/meshtasticd -s -d <state folder> -h 02:00:00:00:26:01 -p 4503 > node.log 2>&1 &
m() { PYTHONPATH=<py> python3 -m meshtastic --host 127.0.0.1:4503 "$@"; }
# A setting can restart the node: wait about 10 s after each line.
m --set lora.region US
m --set-owner Radio26 --set-owner-short R26
m --ch-index 0 --ch-set uplink_enabled true --ch-set downlink_enabled true
m --set mqtt.address 127.0.0.1:1883 --set mqtt.username "$RADIO_USER" --set mqtt.password "$RADIO_PASS" \
  --set mqtt.encryption_enabled true --set mqtt.enabled true
m --sendtext "hello"                                  # on the channel
m --dest '!<node id>' --ack --sendtext "hello you"    # a DM (without -s, see below)
m --info; m --nodes
```

- **Loopback only.** `mqtt.address` must be `127.0.0.1`: with no address set, the firmware uses Meshtastic's public server, so set it before or together with `mqtt.enabled`.
- **The log prints the MQTT password.** Filter it (`grep -vi passw`) before showing any of it. "MQTT connected", "Subscribe to" and "Received text msg" are the useful lines.
- **`-s` also switches the sealing of messages (PKI) off.** For anything about direct messages use a config file holding `Lora:` / `  Module: sim`, given with `-c <file>`, in place of `-s`.
- Nodes must know each other's key (NodeInfo) before a DM: a radio that lacks the recipient's key refuses to send.
- Take a node's id from `--info`: up to firmware 2.7 it comes from the hardware address (`!00002601` above), from 2.8 from the public key.
- With no other radio in range a text is sent to the relay three times, about 8 s apart, with the same id. That is the firmware's retry, not a relay fault.
- "Received an implicit ACK" from `--ack` is not the recipient's confirmation.
- Stop a node by its own process id. Its state folder keeps identity and settings; delete it for a new node.

## Release Order
The order matters; decide it for each release and state it when asking for the go-ahead. Every deployment needs the user's go-ahead.
- **The new web app needs something new from a server** (a topic, an endpoint, a stored kind): relay, then Relay Services, then the web app. The relay goes before Relay Services because an old relay refuses a subscription it does not know and closes that connection. A store that Relay Services needs something new from, or needs for the first time, goes before Relay Services.
- **The new web app works with the servers that are running**, and the relay is released too: the web app first, then the relay, then Relay Services. An open app looks for a new release when it comes back to the foreground or reconnects to the relay (`UpdateCheckService`, no timer), so the relay's restart then shows the update banner to pages that stay on screen. With the web app last, such a page learns of it only at its next reconnect or return to the foreground.
- A restart of Relay Services alone does not make apps reconnect to the relay, and a release of the servers alone shows no banner.
- The store is released only when it changed: its restart empties the stored history.
- With Relay Services in the relay's settings, what web apps broadcast is refused for as long as Relay Services cannot answer and until an admin has approved it. Radios go on.
- Every release is a `release/v*` tag on `main`: the server scripts check out the newest one, detached (`scripts/release-tag.sh`; the steps they share are in `scripts/release-server.sh`), and `release-client.sh` deploys to production only from exactly such a tag. Never move a tag or rewrite `main` once a server has fetched it; a fix is a new commit and a new tag. The tags up to `v0.3.1` have the older form without `release/`; the scripts no longer look at them.

## Technical Specifications & Guardrails
- **NEVER put old packets on the radio (fundamental)**: Meshtastic gateway nodes relay MQTT downlink onto RF, so delivering stored history to a gateway would transmit stale traffic over the air. The split makes this structural: the relay stores nothing, and Relay Services and the store, which hold history only for conversations an admin approved, have no code that publishes to MQTT (the relay refuses every publish of a service account). Stored packets leave only as the HTTPS response to a proven member's `POST /history/page`; the web client never republishes them and answers one only on `web/` (an `ack`, on a topic no radio can subscribe to), never on `msh/`. One thing a stored packet can cause there: a message whose sender's key is unknown makes the app ask that node for its NodeInfo, with a new packet of its own, once in 24 hours at most and only where the user sends on Broadcast. In the app, everything bound for `msh/` passes `MeshGate`, which takes only a packet of our own node, in a conversation the user sends in on Broadcast (and, where the relay asks, one that is approved): nothing received can go out again. Of our own packets each goes out once (`OutboundQueue`): the app never repeats one by itself, and only the user sends one again that the relay did not confirm (user, 2026-12-28; the relay keeps no memory of packets, so such a one may go on the air twice). The relay's question is a yes or no about a packet it already holds, on a connection without MQTT. Keep these passing:
  - `RelayMessenger.Server.RelayBroker.UnitTests`: `RadioSafetyTests` (`AWebTopic_NeverReachesARadio`, `ADirectChannel_NeverReachesARadio`, `UsernameWithAuthMethodIsADevice`, `AConfirmedWebPacket_ReachesTheRadioAsQoS0_SoNothingWaitsForTheRadio`, `ARadiosPacket_ReachesAnotherRadioAsQoS0_*`, `AResumedSession_HandsOverNothing*`, `NothingIsSentOnConnect`, `ARetainedPublish_IsNeverHandedToALaterSubscriber`, `SubscribingOutsideMsh_IsRefused`, `AWebClientCannotNameARadiosClientId_*`, `AWebClientIdIsNeverALogins_*`, `AClientIdHeldByAnotherLoginOrKey_*`, `AConnectionHoldingARadiosSession_*`), each with the prefix `RadioSafety_`; `ServiceAccount_CannotPublish*`, `RelayTopicsArePublishRefused`; `BroadcastApprovalTests` (`WhateverARadioSends_Passes_AndNobodyIsAsked`, `APacketThatIsSentAgain_IsAskedAboutAgain_AndGoesOutAgainOnlyWithAYes`); `TheRelay_CallsNoOtherServer`; `RelayHostTests` (`EachLogin_WorksOnlyAtItsOwnEndpoint`).
  - Services: `ServicesNeverPublish_NotInCode_AndNotWhileServingHistory`, `TheAssembly_NeverRefersToAPublish`, `Hub_NeverCarriesPackets`, `WithAStore_ServicesRestarts_*`, `NoServicesAssembly_HoldsStoredHistory`, `TheQuestion_IsAnsweredWithoutTheRelay` (Access), and `TogetherTests` (the real relay, Relay Services and store).
  - No key on a server and no key on the wire: `NoContract_CarriesAKey` (Shared.UnitTests: no record or route of `Shared/Services` names a PSK, a sealed key or a private key); `NoServerAssembly_OpensAMessage` (Common.UnitTests, and Services.UnitTests over every server assembly: `MessageCipherScan` reads each assembly's metadata for the signers, the seals, Meshtastic's PKI and AES engines; only Push's own Web Push encryption is allowed); `NothingSent_CarriesAPrivateKeyOrPsk` (Client.UnitTests); the relay's `AppHeaderTests` (an app header reaches a service account and no other session).
  - Store: `RadioSafety_TheStoreCannotConnectToTheRelay`, `TheStore_CallsNoOtherServer`.
  - Client: `ADirectChannel_PublishesNothingOnMsh`, `RadioSafety_ThatALinkWasShared_IsSaidOnWebOnly_WhicheverWayTheMemberSends`, `RadioSafety_TheGate_TakesNothingTheAppReceived_LiveOrFromHistory`, `APacketFromHistory_PublishesNothingOnMsh_WhateverItIs`, `PagedPacket_NeverTriggersAckPositionOrNodeInfoReply`, `PagedRoutingPacket_WithOrWithoutWantAck_PublishesNothingAtAll`.
- **Relay Services has an endpoint of its own**: the relay takes their key only there, and there nobody else, no browser and no radio; no tunnel or proxy leads to it. There is no password between the two servers: only the public key is in the relay's settings, and the private one never leaves Relay Services' state folder. All that comes in on `/approval` is a yes or a no with the number of an open question.

- **Strict Protocol Compliance**: All communication over MQTT within the `msh/#` namespace must be strictly protocol-compliant with Meshtastic. JSON is forbidden for mesh data; only binary Protobuf payloads are permitted there, to ensure full interoperability between clients, servers, and physical nodes. `web/` is not Meshtastic: it is our own sealed format between web apps (`docs/conversation-modes-plan.md` §5.3), JSON only inside the seal, and no radio ever sees it. Sizes, names, ids, replies, reactions and positions are Meshtastic's there too: a text is at most 200 bytes whichever way it goes.
- **Coordinate Normalization & Validation**: Divide raw Meshtastic `LatitudeI` and `LongitudeI` by `10,000,000` (`1e7`) for decimal degrees. **Always filter out `(0,0)` coordinates or missing telemetry** before updating node state in the client `NodeService`.
- **`PortNum`**: Meshtastic 2.0.8 generates `PortNum` as an enum. Switch on `Data.Portnum` directly in `MessageRouterService`; the old reflection approach was removed.
- **State Consistency**: The client updates `NodeService` state (LWW) before notifying the UI. The relay and Relay Services hold no node state.
- **Concurrency & Ordering**: Use a Last-Write-Wins (LWW) mechanism in `NodeService`. Updates are only applied if the incoming record's timestamp is newer than the existing one to handle out-of-order messages or concurrent updates securely using `ConcurrentDictionary.AddOrUpdate`.
- **Client-Side Crypto**: managed code only (BouncyCastle via the Meshtastic NuGet). WebCrypto/SubtleCrypto was removed because it has no AES-CCM. The relay never sees keys or plaintext, and **no server holds a message key**: not on disk, not in memory, and no endpoint accepts one. A server holds only its own keys (VAPID, token secrets, TLS), **public** keys of an identity or a channel, and signatures (docs/no-server-keys-plan.md). A channel's key pair for signing is derived from its PSK in the web app (HKDF, Ed25519); only the public half leaves it.
  - Channel packets: AES-CTR with the expanded PSK. Nonce = `packetId u64 LE | from u32 LE | 0`. Channel hash = `XOR(name) ^ XOR(key)`.
  - DMs: PKI X25519 + AES-CCM via `Meshtastic.Crypto.PKIEncryption`.
  - Messages on `web/`: X25519 between the two identity keys, HKDF-SHA256, AES-256-CCM. Direct channels: the same seal with a key derived from the channel's name and PSK, and the channel id (an Ed25519 public key derived likewise) in the topic (`DirectChannel`, `DirectChannelKeys`). Relay and Services see the keys, the kind, the time and the size, never the text.
  - Outbound mesh packets set `Data.Bitfield |= 1` (OK_TO_MQTT) and are wrapped in a `ServiceEnvelope` on `msh/{region}/2/e/{channel|PKI}/{!nodeId}`.
- **MQTT Mocking Standard**: Mock the `IMqttService` abstraction via `Moq` in unit tests; avoid mocking the concrete `MqttClient`. Integration tests use the in-process MQTT broker.
- **Main Session Only (gemma4-coder only)**: When running as the gemma4-coder model, do **NOT** spawn background subagents (`Agent` / `Task` tools) for coding or debugging; keep all work in the main session. Other models (e.g. Claude) may fan out to subagents.
- **Context Hygiene**: NEVER read, search, or list `bin/`, `obj/`, `.git/`, `TestResults/`, or `wwwroot/_framework/`. Exclude build outputs when searching (`rg --glob '!{bin,obj}/**'`).
- **Git Safety**: Do not commit, push, or alter git history unless explicitly asked.
## Current Phase & Handoff Context (added during planning)

- Implementation is tracked in phase-based plan files: `docs/architecture.md` (current); archived phase plans, including `client-plan.md`, live under `docs/archive/`.
- Phase order: Phase 0 -> Phase 1 -> Phase 2 -> Client-Side MQTT Connection Refactor (`docs/archive/client-plan.md`) -> Client-Side Crypto refactor (server packet processing removed) -> Client send/receive (managed crypto, identity, PKI DMs, positions; see `docs/architecture.md`).
- Contract decisions: MQTT topic-based contract rooted at the Meshtastic `/msh/` namespace (`msh/{region}/2/e/{channel}/{!gateway}` `ServiceEnvelope`s for uplink and downlink; the client subscribes to `msh/{region}/2/e/#`); mesh publishes go through `IMqttService.PublishAsync` (`msh/` only). `web/` topics are `web/1/{scope}/{kind}/{address}/{from}`: scope `dm` (address = the recipient's key) or `ch` (address = the channel id), `from` the sender's proven key, kinds from `WebTopic.KindsOf(scope)`; published with `IMqttService.PublishWebAsync` (`web/` only).
- Integration decision: in-process MQTT broker acceptable; server/client contract is the subject under test (not HTTP/MQTT itself).
- Canonical UI decision: drop `Components/`, keep `Pages/` + `Shared/`.

## Reference Code (local checkouts)
Read these before guessing protocol or app behaviour; the README lists them, with their GitHub remotes, for attribution.
- `~/git/meshtastic/firmware`: what radios actually do (position precision and replies, encryption, signing). A development branch can be ahead of released firmware.
- `~/git/meshtastic/protobufs`: wire format (`mqtt.proto` `ServiceEnvelope`, `mesh.proto`, `channel.proto`).
- `~/git/meshtastic/c-sharp`: the `Meshtastic` NuGet source (generated types, `PKIEncryption`).
- `~/git/meshtastic/mqtt`, `~/git/meshtastic/dotnet-MQTTNet`: Meshtastic's MQTT topic and broker conventions.
- `~/git/meshtastic/Meshtastic-Android`: reference for UI and behaviour (channels, position precision, conversations, icons).
- `~/git/meshtastic/web`: the Meshtastic web client.
- `~/git/dotnet/MQTTnet`: MQTTnet source (server, client, WebSocket transport).

## Area Agent Context Files

- `src/RelayMessenger.Server.RelayBroker/AGENTS.md` - the relay broker.
- `src/RelayMessenger.Server.Services/AGENTS.md` - the Services host, `Common` and Access; `src/RelayMessenger.Server.Services.History/AGENTS.md` and `src/RelayMessenger.Server.Services.Push/AGENTS.md` for those modules.
- `src/RelayMessenger.Server.Store/AGENTS.md` - the store process.
- `src/RelayMessenger.Client/AGENTS.md` - client Blazor WASM area context.
- `src/RelayMessenger.Shared/AGENTS.md` - shared DTO/state area context.
- `test/RelayMessenger.RegressionTests/AGENTS.md` - end-to-end regression run (browser + fake radios); checklist in `REGRESSION.md`.

## Handoff Notes For Gemma
- Work directly in the main project directory; no worktrees; no background subagents (gemma4-coder); no commits unless asked.
- Always pass explicit `.csproj`/`.sln` paths to dotnet commands; use `--nologo -v normal`.
- Never read `bin/`, `obj/`, `.git/`, `TestResults/`, or `wwwroot/_framework/`.
