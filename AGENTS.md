# AGENTS.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview
RelayMessenger is a .NET 10 Blazor WebAssembly (WASM) PWA acting as a dual-purpose gateway between a Meshtastic mesh network and web clients:
- **Relay (`RelayMessenger.Server.Relay`)**: the embedded **MQTT Broker** (`MQTTnet.Server`) and nothing else:
  - a raw TCP listener on port `1883` (Meshtastic nodes);
  - an MQTT-over-WebSocket endpoint at `/msh` (web clients, via `wss://`).

  It does **not** publish, decode Meshtastic packets or keep state. It enforces the topic ACL (`TopicAcl`: `msh/` for the mesh; `web/` for Direct messages between two web apps, only for a web session with a proven key, never for a radio), stamps every mesh publish and every `web/` message with its time and source (`RelayStamp`) and forwards the bytes untouched.
- **Relay Services (`RelayMessenger.Server.Services`)**: a second process, REST (`/api/v1`) and SignalR. The host composes the modules **Access** (trusted users, requests), **History** (encrypted packets and sealed Direct messages, notices and confirmations of kept conversations) and **Push** (Web Push), each its own project on top of `...Services.Common`. A module reads the mesh as a read-only MQTT service account and never publishes. With Services down, chat, map and DMs still work.
- **Store (`RelayMessenger.Server.Store`)**: optional third process, a minimal API on the LAN that only Relay Services calls (`Store:Url`). Keeps History's packets in memory so they outlive a restart of Relay Services (`docs/store-plan.md`). No MQTT.
- **Client (`RelayMessenger.Client`)**: Blazor WASM PWA acting as a virtual Meshtastic node.
  - `MqttService` handles the transport.
  - `MessageRouterService` handles send and receive, dedupe and dispatch; its `web/` half (`MessageRouterService.Web.cs`) handles Direct messages, and `MessageRouterService.Receipts.cs` marks the delivery confirmations of DMs, from radios and web apps (`docs/dm-confirmation-plan.md`).
  - `Services/Direct/` holds the Direct state and rules (`DeliveryModeService`, `DeliveryRules`, `MessageRequests`, contact links). `MqttService` and `OutboundQueue` have a second lane for `web/`.
  - `Services/History/HistorySync` (with the pure `HoleBook`) keeps the device's history holes and pages them from Relay Services, newest first (`docs/history-sync-plan.md`).
  - `Services/RelayServices/RelayServicesClient` is the REST and hub client; `NotificationService` handles Web Push per chat. An empty `RelayServices:Url` hides every services feature.
  - `Services/Mesh/MeshCrypto` + `MeshPacketCodec` handle managed Meshtastic crypto and `ServiceEnvelope`s.
  - `MeshIdentityService` and `ChannelService` persist to localStorage.
  - `NodeService` holds LWW positions and the user directory.
  - UI: a single page (`/`) with bottom tabs: Conversations, Nodes, Map, Settings, Connection (`Views/`).
- **Shared (`RelayMessenger.Shared`)**: `NodeStateModel`, the relay rules both sides need (`RelayProtocol`, the identity proof, `MeshEnvelope`) and the Relay Services contract (`Services/`: REST records, routes, hub names, ids, key sealing). `WebTopic` and `WebMessage` are the Direct message contract (topic and sealed format). `/history/page` carries stored packets as opaque bytes (mesh envelopes and sealed `web/` messages); mesh data itself is Meshtastic protobufs only, so there are no custom wire DTOs.
- **Tests**: xUnit projects.
  - `RelayMessenger.Client.UnitTests`: crypto, codec, router, node/MQTT services.
  - `RelayMessenger.Server.Relay.UnitTests`: ACL, stamps, service accounts, `RadioSafety_*`.
  - `RelayMessenger.Server.Services.UnitTests`: the composed host, end to end with a real relay. Each module and `Common` has its own `.UnitTests`.
  - `RelayMessenger.Server.Store.UnitTests`: the store, and the repository contract both storages keep.
  - `RelayMessenger.Shared.UnitTests`.
- **Regression run** (`RelayMessenger.RegressionTests`): end to end in headless Chromium against a local relay with fake radios. Checklist in its `REGRESSION.md`, how to run in its `AGENTS.md` (`scripts/run-all.sh`). Run it before committing changes to identity, the relay, history, the node database or saved preferences.

## Project Plan & Key Files
- **Implementation Plan**: Read `docs/architecture.md` for the current architecture; `docs/archive/` holds historical phase plans (`plan.md`, `client-plan.md`, ...) that may describe removed server-side processing.
- **Critical Files**:
  - `RelayMessenger.Server.Relay/Program.cs`, `Broker/TopicAcl.cs`, `Broker/RelayGuards.cs`, `Broker/RelayStamp.cs` (see its AGENTS.md)
  - `RelayMessenger.Server.Services/Program.cs`; `...Services.History/Services/HistoryService.cs`, `...Services.Push/Services/Alerts.cs`, `...Services.Access/Services/AccessService.cs`
  - `RelayMessenger.Client/Services/Mesh/MeshCrypto.cs`, `RelayMessenger.Client/Services/Mesh/MeshPacketCodec.cs`
  - `RelayMessenger.Shared/Services/WebTopic.cs`, `WebMessage.cs`; `RelayMessenger.Client/Services/MessageRouterService.Web.cs`, `.Receipts.cs`, `Services/Direct/`; `docs/direct-delivery-plan.md`, `docs/dm-confirmation-plan.md`
  - `RelayMessenger.Client/Services/History/HistorySync.cs`, `RelayMessenger.Client/Services/RelayServices/RelayServicesClient.cs` (history sync; read `docs/relay-services-plan.md`)
  - `RelayMessenger.Client/Services/MessageRouterService.cs`, `MqttService.cs`, `NodeService.cs`, `MeshIdentityService.cs`, `ChannelService.cs`
  - `RelayMessenger.Client/Pages/Messages.razor`, `RelayMessenger.Client/Pages/Index.razor`

## Development Commands
Always pass `--nologo -v normal` to `dotnet` commands to keep output concise:
```bash
dotnet restore
dotnet build --nologo -v normal
dotnet test RelayMessenger.Server.Relay.UnitTests/RelayMessenger.Server.Relay.UnitTests.csproj --nologo -v normal
dotnet test RelayMessenger.Server.Relay.UnitTests/RelayMessenger.Server.Relay.UnitTests.csproj --filter "FullyQualifiedName~<TestName>" --nologo -v normal
```

## Release Order
The order matters; decide it for each release and state it when asking for the go-ahead. Every deployment needs the user's go-ahead.
- **The new web app needs something new from a server** (a topic, an endpoint, a stored kind): relay, then Relay Services, then the web app. The relay goes before Relay Services because an old relay refuses a subscription it does not know and closes that connection.
- **The new web app works with the servers that are running**, and the relay is released too: the web app first, then the relay, then Relay Services. An open app looks for a new release when it comes back to the foreground or reconnects to the relay (`UpdateCheckService`, no timer), so the relay's restart then shows the update banner to pages that stay on screen. With the web app last, such a page learns of it only at its next reconnect or return to the foreground.
- A restart of Relay Services alone does not make apps reconnect to the relay, and a release of the servers alone shows no banner.
- The store is released only when it changed: its restart empties the stored history.
- Every release is a `v*` tag on `main`: the server scripts check out the newest one, detached (`scripts/release-tag.sh`), and `release-client.sh` deploys to production only from exactly such a tag. Never move a tag or rewrite `main` once a server has fetched it; a fix is a new commit and a new tag.

## Technical Specifications & Guardrails
- **NEVER put old packets on the radio (fundamental)**: Meshtastic gateway nodes relay MQTT downlink onto RF, so delivering stored history to a gateway would transmit stale traffic over the air. The split makes this structural: the relay stores nothing, and Relay Services, which stores history only for channels an admin keeps or conversations an approved user leased, has no code that publishes to MQTT (its relay accounts are refused every publish). Stored packets leave only as the HTTPS response to a proven client's `POST /history/page`; the web client never republishes them and answers one only on `web/` (a `mode` notice or an `ack`, on a topic no radio can subscribe to), never on `msh/`. Whatever it answers on `msh/` (acknowledgments, position and NodeInfo replies, its NodeInfo after `PKI_UNKNOWN_PUBKEY`) answers a live packet. Keep these passing:
  - `RelayMessenger.Server.Relay.UnitTests`: `RadioSafetyTests` (`AWebTopic_NeverReachesARadio`, `UsernameWithAuthMethodIsADevice`, `APacketSentAgainAfterALostAcknowledgment_IsAcknowledgedButNotPassedOnAgain`, `AConfirmedWebPacket_ReachesTheRadioAsQoS0_SoNothingWaitsForTheRadio`, `NothingIsSentOnConnect`, `ARetainedPublish_IsNeverHandedToALaterSubscriber`, `SubscribingOutsideMsh_IsRefused`, `AWebClientCannotNameARadiosClientId_*`, `AWebClientIdIsNeverALogins_*`, `AClientIdHeldByAnotherLoginOrKey_*`, `AConnectionHoldingARadiosSession_*`), `ServiceAccount_CannotPublish*`, `RelayTopicsArePublishRefused`.
  - Services: `ServicesNeverPublish_NotInCode_AndNotWhileServingHistory`, `TheAssembly_NeverRefersToAPublish`, `Hub_NeverCarriesPackets`, `WithAStore_ServicesRestarts_*`.
  - Store: `RadioSafety_TheStoreCannotConnectToTheRelay`.
  - Client: `PagedPacket_NeverTriggersAckPositionOrNodeInfoReply`, `PagedRoutingPacket_WithOrWithoutWantAck_PublishesNothingAtAll`.
- **Strict Protocol Compliance**: All communication over MQTT within the `msh/#` namespace must be strictly protocol-compliant with Meshtastic. JSON is forbidden for mesh data; only binary Protobuf payloads are permitted there, to ensure full interoperability between clients, servers, and physical nodes. `web/` is not Meshtastic: it is our own sealed format between two web apps (`docs/direct-delivery-plan.md`), JSON only inside the seal, and no radio ever sees it.
- **Coordinate Normalization & Validation**: Divide raw Meshtastic `LatitudeI` and `LongitudeI` by `10,000,000` (`1e7`) for decimal degrees. **Always filter out `(0,0)` coordinates or missing telemetry** before updating node state in the client `NodeService`.
- **`PortNum`**: Meshtastic 2.0.8 generates `PortNum` as an enum. Switch on `Data.Portnum` directly in `MessageRouterService`; the old reflection approach was removed.
- **State Consistency**: The client updates `NodeService` state (LWW) before notifying the UI. The relay and Relay Services hold no node state.
- **Concurrency & Ordering**: Use a Last-Write-Wins (LWW) mechanism in `NodeService`. Updates are only applied if the incoming record's timestamp is newer than the existing one to handle out-of-order messages or concurrent updates securely using `ConcurrentDictionary.AddOrUpdate`.
- **Client-Side Crypto**: managed code only (BouncyCastle via the Meshtastic NuGet). WebCrypto/SubtleCrypto was removed because it has no AES-CCM. The relay never sees keys or plaintext. Relay Services holds the PSKs of channels whose notifications someone enabled (uploaded sealed, stored in `push.json`), so it can read those channels; it never sees private keys or DM plaintext.
  - Channel packets: AES-CTR with the expanded PSK. Nonce = `packetId u64 LE | from u32 LE | 0`. Channel hash = `XOR(name) ^ XOR(key)`.
  - DMs: PKI X25519 + AES-CCM via `Meshtastic.Crypto.PKIEncryption`.
  - Direct messages (`web/`): X25519 between the two identity keys, HKDF-SHA256, AES-256-CCM (`WebMessage`, BouncyCastle). Relay and Services see both keys, the kind, the time and the size, never the text.
  - Outbound mesh packets set `Data.Bitfield |= 1` (OK_TO_MQTT) and are wrapped in a `ServiceEnvelope` on `msh/{region}/2/e/{channel|PKI}/{!nodeId}`.
- **MQTT Mocking Standard**: Mock the `IMqttService` abstraction via `Moq` in unit tests; avoid mocking the concrete `MqttClient`. Integration tests use the in-process MQTT broker.
- **Main Session Only (gemma4-coder only)**: When running as the gemma4-coder model, do **NOT** spawn background subagents (`Agent` / `Task` tools) for coding or debugging; keep all work in the main session. Other models (e.g. Claude) may fan out to subagents.
- **Context Hygiene**: NEVER read, search, or list `bin/`, `obj/`, `.git/`, `TestResults/`, or `wwwroot/_framework/`. Exclude build outputs when searching (`rg --glob '!{bin,obj}/**'`).
- **Git Safety**: Do not commit, push, or alter git history unless explicitly asked.
## Current Phase & Handoff Context (added during planning)

- Implementation is tracked in phase-based plan files: `docs/architecture.md` (current); archived phase plans, including `client-plan.md`, live under `docs/archive/`.
- Phase order: Phase 0 -> Phase 1 -> Phase 2 -> Client-Side MQTT Connection Refactor (`docs/archive/client-plan.md`) -> Client-Side Crypto refactor (server packet processing removed) -> Client send/receive (managed crypto, identity, PKI DMs, positions; see `docs/architecture.md`).
- Contract decisions: MQTT topic-based contract rooted at the Meshtastic `/msh/` namespace (`msh/{region}/2/e/{channel}/{!gateway}` `ServiceEnvelope`s for uplink and downlink; the client subscribes to `msh/{region}/2/e/#`); mesh publishes go through `IMqttService.PublishAsync` (`msh/` only); Direct messages use `web/1/{kind}/{to}/{from}` (kinds `text`, `mode`, `ack`, `react`) and `IMqttService.PublishWebAsync` (`web/` only).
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

- `RelayMessenger.Server.Relay/AGENTS.md` - the MQTT relay.
- `RelayMessenger.Server.Services/AGENTS.md` - the Services host, `Common` and Access; `RelayMessenger.Server.Services.History/AGENTS.md` and `RelayMessenger.Server.Services.Push/AGENTS.md` for those modules.
- `RelayMessenger.Server.Store/AGENTS.md` - the optional store process.
- `RelayMessenger.Client/AGENTS.md` - client Blazor WASM area context.
- `RelayMessenger.Shared/AGENTS.md` - shared DTO/state area context.
- `RelayMessenger.RegressionTests/AGENTS.md` - end-to-end regression run (browser + fake radios); checklist in `REGRESSION.md`.

## Handoff Notes For Gemma
- Work directly in the main project directory; no worktrees; no background subagents (gemma4-coder); no commits unless asked.
- Always pass explicit `.csproj`/`.sln` paths to dotnet commands; use `--nologo -v normal`.
- Never read `bin/`, `obj/`, `.git/`, `TestResults/`, or `wwwroot/_framework/`.
