# RelayMessenger Client

Blazor WebAssembly PWA client of RelayMessenger.

## Purpose
- Connect to Server MQTT broker over WebSocket (hosted on `RelayMessenger.Server.Relay`, path `/msh`) and to Relay Services (`RelayMessenger.Server.Services`) for history, access and notifications.
- Receive real-time "pushed" node updates from the mesh gateway via MQTT topic subscriptions.
- Send outbound commands/messages back to the server for delivery into the Meshtastic mesh.

## Interop Service Pattern (JS interop)
- See `RelayMessenger.Client/AGENTS.md` -> JS Interop Service Pattern.
- Map interop: `MeshMapInterop` (Interops) with `IJSObjectReference` via JS module `wwwroot/js/meshMap.js` (MapLibre GL, vendored in `wwwroot/lib/`; OpenFreeMap tiles); JSInvokable callbacks.

## Architecture
- `MqttService`, `NodeService`, Map UI (MapLibre GL), interops.
- Connects to the Server's MQTT broker; treats the server as a gateway to the mesh network.

## Commands
- `dotnet build RelayMessenger.Client/RelayMessenger.Client.csproj --nologo -v normal`
- `dotnet test RelayMessenger.Client.UnitTests/RelayMessenger.Client.UnitTests.csproj --nologo -v normal`
