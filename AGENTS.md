# AGENTS.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview
RelayMessenger is a .NET 10 Blazor WebAssembly (WASM) PWA acting as a dual-purpose gateway between a Meshtastic mesh network and web clients:
- **Server (`RelayMessenger.Server`)**: A thin relay. It hosts an embedded **MQTT Broker** (`MQTTnet.Server`) with:
  - a raw TCP listener on port `1883` (Meshtastic nodes);
  - an MQTT-over-WebSocket endpoint at `/msh` (web clients, via `wss://`).

  It does **not** publish, decode Meshtastic packets or keep node state. It only enforces the `msh/` topic ACL (`TopicAcl`) and forwards raw binary Protobuf.
- **Client (`RelayMessenger.Client`)**: Blazor WASM PWA acting as a virtual Meshtastic node.
  - `MqttService` handles the transport.
  - `MessageRouterService` handles send and receive, dedupe and dispatch.
  - `Services/History/HistorySync` (with the pure `HoleBook`) keeps the device's history holes and streams them from the relay, newest first (`docs/history-sync-plan.md`).
  - `Services/Mesh/MeshCrypto` + `MeshPacketCodec` handle managed Meshtastic crypto and `ServiceEnvelope`s.
  - `MeshIdentityService` and `ChannelService` persist to localStorage.
  - `NodeService` holds LWW positions and the user directory.
  - UI: a single page (`/`) with bottom tabs: Conversations, Nodes, Map, Settings, Connection (`Views/`).
- **Shared (`RelayMessenger.Shared`)**: `NodeStateModel` and the relay contract (`RelayProtocol`, `RelayMessages`: the JSON on `relay/req` / `relay/resp`, never mesh data). Mesh wire data is Meshtastic protobufs only, so there are no custom wire DTOs.
- **Tests**: xUnit projects.
  - `RelayMessenger.Client.UnitTests`: crypto, codec, router, node/MQTT services.
  - `RelayMessenger.Server.UnitTests`: ACL, DI smoke.
  - `RelayMessenger.Shared.UnitTests`.
- **Regression run** (`RelayMessenger.RegressionTests`): end to end in headless Chromium against a local relay with fake radios. Checklist in its `REGRESSION.md`, how to run in its `AGENTS.md` (`scripts/run-all.sh`). Run it before committing changes to identity, the relay, history, the node database or saved preferences.

## Project Plan & Key Files
- **Implementation Plan**: Read `docs/architecture.md` for the current architecture; `docs/archive/` holds historical phase plans (`plan.md`, `client-plan.md`, ...) that may describe removed server-side processing.
- **Critical Files**:
  - `RelayMessenger.Server/Program.cs`, `RelayMessenger.Server/Broker/TopicAcl.cs` (server folders: `Settings/`, `Hosting/`, `Broker/`, `Access/`, `History/`; see its AGENTS.md)
  - `RelayMessenger.Client/Services/Mesh/MeshCrypto.cs`, `RelayMessenger.Client/Services/Mesh/MeshPacketCodec.cs`
  - `RelayMessenger.Client/Services/History/HistorySync.cs`, `RelayMessenger.Server/History/HistoryStreamer.cs` (history sync; read `docs/history-sync-plan.md`)
  - `RelayMessenger.Client/Services/MessageRouterService.cs`, `MqttService.cs`, `NodeService.cs`, `MeshIdentityService.cs`, `ChannelService.cs`
  - `RelayMessenger.Client/Pages/Messages.razor`, `RelayMessenger.Client/Pages/Index.razor`

## Development Commands
Always pass `--nologo -v normal` to `dotnet` commands to keep output concise:
```bash
dotnet restore
dotnet build --nologo -v normal
dotnet test RelayMessenger.Server.UnitTests/RelayMessenger.Server.UnitTests.csproj --nologo -v normal
dotnet test RelayMessenger.Server.UnitTests/RelayMessenger.Server.UnitTests.csproj --filter "FullyQualifiedName~<TestName>" --nologo -v normal
```

## Technical Specifications & Guardrails
- **NEVER put old packets on the radio (fundamental)**: Meshtastic gateway nodes relay MQTT downlink onto RF, so delivering stored history to a gateway would transmit stale traffic over the air. History is stored only for channels an admin keeps (or conversations an approved user leased) and leaves the relay only in answer to a web session's `history.stream` on `relay/req`, straight into that one session (QoS 1, paced by its acknowledgments); it is never republished through the broker, never sent on connect, and radios cannot send relay requests or subscribe to `relay/`. Any change near `ConversationStore` / `RelayRequestHandler` / `HistoryWiring` / `HistoryStreamer` / `MqttSessionSink` must keep `ReplayEndToEndTests.RadioSafety_*` passing (`DeviceCannotSendRelayRequests`, `DeviceNeverReceivesStreamedHistory`, `RelayRequestsAreNeverForwarded`, `NothingIsSentOnConnect`, `StreamNeverReachesDevices`, `DeviceSetAndStreamAreDropped`, `APacketSentAgainAfterALostAcknowledgment_IsAcknowledgedButNotPassedOnAgain`, `AConfirmedWebPacket_ReachesTheRadioAsQoS0_SoNothingWaitsForTheRadio`).
- **Strict Protocol Compliance**: All communication over MQTT within the `/msh/#` namespace must be strictly protocol-compliant with Meshtastic. JSON is forbidden for mesh data; only binary Protobuf payloads are permitted to ensure full interoperability between clients, servers, and physical nodes.
- **Coordinate Normalization & Validation**: Divide raw Meshtastic `LatitudeI` and `LongitudeI` by `10,000,000` (`1e7`) for decimal degrees. **Always filter out `(0,0)` coordinates or missing telemetry** before updating node state in the client `NodeService`.
- **`PortNum`**: Meshtastic 2.0.8 generates `PortNum` as an enum. Switch on `Data.Portnum` directly in `MessageRouterService`; the old reflection approach was removed.
- **State Consistency**: The client updates `NodeService` state (LWW) before notifying the UI. The server holds no node state.
- **Concurrency & Ordering**: Use a Last-Write-Wins (LWW) mechanism in `NodeService`. Updates are only applied if the incoming record's timestamp is newer than the existing one to handle out-of-order messages or concurrent updates securely using `ConcurrentDictionary.AddOrUpdate`.
- **Client-Side Crypto**: managed code only (BouncyCastle via the Meshtastic NuGet). WebCrypto/SubtleCrypto was removed because it has no AES-CCM. The server never sees keys or plaintext.
  - Channel packets: AES-CTR with the expanded PSK. Nonce = `packetId u64 LE | from u32 LE | 0`. Channel hash = `XOR(name) ^ XOR(key)`.
  - DMs: PKI X25519 + AES-CCM via `Meshtastic.Crypto.PKIEncryption`.
  - Outbound packets set `Data.Bitfield |= 1` (OK_TO_MQTT) and are wrapped in a `ServiceEnvelope` on `msh/{region}/2/e/{channel|PKI}/{!nodeId}`.
- **MQTT Mocking Standard**: Mock the `IMqttService` abstraction via `Moq` in unit tests; avoid mocking the concrete `MqttClient`. Integration tests use the in-process MQTT broker.
- **Main Session Only (gemma4-coder only)**: When running as the gemma4-coder model, do **NOT** spawn background subagents (`Agent` / `Task` tools) for coding or debugging; keep all work in the main session. Other models (e.g. Claude) may fan out to subagents.
- **Context Hygiene**: NEVER read, search, or list `bin/`, `obj/`, `.git/`, `TestResults/`, or `wwwroot/_framework/`. Exclude build outputs when searching (`rg --glob '!{bin,obj}/**'`).
- **Git Safety**: Do not commit, push, or alter git history unless explicitly asked.
## Current Phase & Handoff Context (added during planning)

- Implementation is tracked in phase-based plan files: `docs/architecture.md` (current); archived phase plans, including `client-plan.md`, live under `docs/archive/`.
- Phase order: Phase 0 -> Phase 1 -> Phase 2 -> Client-Side MQTT Connection Refactor (`docs/archive/client-plan.md`) -> Client-Side Crypto refactor (server packet processing removed) -> Client send/receive (managed crypto, identity, PKI DMs, positions; see `docs/architecture.md`).
- Contract decisions: MQTT topic-based contract rooted at the Meshtastic `/msh/` namespace (`msh/{region}/2/e/{channel}/{!gateway}` `ServiceEnvelope`s for uplink and downlink; the client subscribes to `msh/{region}/2/e/#`); publishes go through `IMqttService.PublishAsync`.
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

- `RelayMessenger.Server/AGENTS.md` - server gateway area context.
- `RelayMessenger.Client/AGENTS.md` - client Blazor WASM area context.
- `RelayMessenger.Shared/AGENTS.md` - shared DTO/state area context.
- `RelayMessenger.RegressionTests/AGENTS.md` - end-to-end regression run (browser + fake radios); checklist in `REGRESSION.md`.

## Handoff Notes For Gemma
- Work directly in the main project directory; no worktrees; no background subagents (gemma4-coder); no commits unless asked.
- Always pass explicit `.csproj`/`.sln` paths to dotnet commands; use `--nologo -v normal`.
- Never read `bin/`, `obj/`, `.git/`, `TestResults/`, or `wwwroot/_framework/`.
