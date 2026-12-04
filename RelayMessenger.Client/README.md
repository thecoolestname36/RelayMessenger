# RelayMessenger Client

Blazor WebAssembly PWA client of RelayMessenger.

## Purpose
- Connect to Server MQTT broker over WebSocket (hosted on `RelayMessenger.Server`, path `/msh`).
- Receive real-time "pushed" node updates from the mesh gateway via MQTT topic subscriptions.
- Send outbound commands/messages back to the server for delivery into the Meshtastic mesh.

## Interop Service Pattern (JS interop)
- See `RelayMessenger.Client/AGENTS.md` -> JS Interop Service Pattern.
- Google Maps interop: `GoogleMapsInterop` + `GoogleMap` (Interops/Services) with `IJSObjectReference` via JS module; JS module `wwwroot/js/googleMaps.js`; JSInvokable callbacks.

## Architecture
- `MqttService`, `NodeService`, Map UI, Google Maps, interops.
- Connects to the Server's MQTT broker; treats the server as a gateway to the mesh network.

## Commands
- `dotnet build RelayMessenger.Client/RelayMessenger.Client.csproj --nologo -v normal`
- `dotnet test RelayMessenger.Client.UnitTests/RelayMessenger.Client.UnitTests.csproj --nologo -v normal`
