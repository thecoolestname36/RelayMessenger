# RelayMessenger

![RelayMessenger on a phone: conversations, a channel, a direct message thread and the node map](docs/images/showcase.png)

RelayMessenger is a .NET 10 Blazor WebAssembly (WASM) PWA acting as a dual-purpose gateway between a Meshtastic mesh network and web clients.

![RelayMessenger system topology: Meshtastic radios reach the relay server over MQTT; browsers running RelayMessenger connect to the same relay over MQTT on a secure WebSocket and act as Meshtastic nodes](docs/images/system-topology.svg)

## Goal
- A browser-based Meshtastic client that talks to real nodes through an embedded MQTT broker:
  - Channel chat (PSK, AES-CTR) and PKI direct messages.
  - Node map from POSITION packets.
  - Sharing the browser's location as a Meshtastic position.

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
- **Identity**: an X25519 key pair and names, generated on first run, stored in localStorage, announced via NODEINFO, and regenerable or restorable (paste a saved private key) in Settings. The node number is never chosen: it is `crc32(public key)`, as Meshtastic firmware 2.8 numbers nodes, so a new key is a new node.
- **Coordinates**: divide `LatitudeI` / `LongitudeI` by 10,000,000; drop missing or `(0,0)`.
- **State**: the client `NodeService` applies position updates Last-Write-Wins by timestamp. The server holds no state.

## Development Commands
```bash
dotnet build RelayMessenger.Server/RelayMessenger.Server.csproj --nologo -v normal
dotnet build RelayMessenger.Client/RelayMessenger.Client.csproj --nologo -v normal
dotnet test RelayMessenger.Server.UnitTests/RelayMessenger.Server.UnitTests.csproj --nologo -v normal
dotnet test RelayMessenger.Server.UnitTests/RelayMessenger.Server.UnitTests.csproj --filter "FullyQualifiedName~<TestName>" --nologo -v normal
dotnet test RelayMessenger.Client.UnitTests/RelayMessenger.Client.UnitTests.csproj --nologo -v normal
dotnet test RelayMessenger.Shared.UnitTests/RelayMessenger.Shared.UnitTests.csproj --nologo -v normal
```

## AI Agent Context
- Read `AGENTS.md` before coding.
- TDD: red/green per step; integration tests probe contract (in-process broker acceptable).
- Context hygiene: never read `bin/`, `obj/`, `.git/`, `TestResults/`, or `wwwroot/_framework/`.

## Reference Examples
- MQTTnet: https://github.com/dotnet/MQTTnet
- Meshtastic: https://github.com/meshtastic
