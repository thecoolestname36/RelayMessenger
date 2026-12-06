# Client-Side MQTT Connection Refactor Plan (WSS + Local Parsing)

## Overview
Transition the application from a server-proxy model to a direct client-to-broker connection over WebSockets (`wss://`). This allows users to independently subscribe to topics under the `/msh/` prefix, with all parsing occurring locally on the Blazor WASM client.

## Architectural Design Principles
*   **Infrastructure Agnostic**: The application code handles standard WebSocket protocols only; it remains agnostic to whether a tunnel (e.g., Cloudflare) or direct connection is used for transport.
*   **State Authority**: While clients connect directly to receiving raw data, the server (`RelayMessenger.Server`) remains the authority for maintaining `NodeStateStore`. The server continues to process packets to maintain global state consistency.
*   **Scoped Subscriptions**: Clients are restricted to subscribing only to topics under the `/msh/` prefix.
*   **Strict Protocol Compliance**: All communication over MQTT within the `/msh/#` namespace must be strictly protocol-compliant with Meshtastic. JSON is forbidden for mesh data; only binary Protobuf payloads are permitted to ensure full interoperability between clients, servers, and physical nodes.

## Phase 1: Broker Infrastructure & Security (Server-Side)
*   [x] **MQTT Server WebSocket Support**: Configure `MqttServer` in `RelayMessenger.Server/Program.cs` to accept connections on the Meshtastic plaintext port `1883` using the default endpoint (`WithDefaultEndpointPort(1883)`) and map MQTT over WebSocket at the `/msh` path (`app.MapMqtt("/msh")`); the client connects via `WithConnectionUri`.
*   [x] **Broker-Level ACLs**: Ensure that any credentials provided to web clients are restricted by the broker itself to only allow operations (`SUB/PUB`) on messages within the `/msh/#` patterns.
*   [x] **Bypass Smart Interceptors**: Ensure that packets under `/msh/` bypass heavy server-side processing intended for node state updates, allowing them to be delivered raw to the clients.
*   [x] **KeepAlive Tuning**: Configure Pings/Pongs in `MQTTnet.Server` to prune dead sessions quickly and manage WebSocket connection limits.

## Phase 2: Connectivity & Subscription Management (Client-Side)
*   [x] **Update IMqttService Interface**:
    *   Add `Task SubscribeAsync(string topic)` and `Task UnsubscribeAsync(string topic)`.
    *   Standardize a generic raw message event: `event Action<string, byte[]> RawMessageReceived` (Topic + Payload).
*   [x] **MqttService Overhaul**:
    *   Implement connection logic via `MqttClientOptionsBuilder.WithConnectionUri(new Uri(_brokerUrl))` (WebSocket transport).
    *   **Subscription Persistence Engine**: Build a repository to store active subscriptions. The client must automatically re-subscribe to these topics on every successful MQTT reconnection event.
    *   **Environment Awareness**: Use `IsDevelopmentEnvironment` to toggle between local WebSocket testing (e.g., `ws://localhost:1883/msh`) and production WSS URLs.

## Phase 3: Local Parsing & Message Dispatching
*   [x] **Message Router Service**: Implement a singleton router in the client that:
    *   Intercepts `RawMessageReceived` packets.
    *   Verifies the topic exists within the `/msh/` scope.
    *   Matches patterns to select binary Protobuf decoders for mesh data.
    *   Dispatches parsed results to existing services (like `NodeService`) or directly to UI components.
*   [x] **Shared Model Integrity**: Ensure all parsing logic uses types and structures defined in `RelayMessenger.Shared` to maintain consistency between server-side processing and client-side rendering.

## Phase 4: Diagnostic Tools & UI Performance
*   [x] **Topic Explorer Page**: Create a page allowing users to subscribe to specific `/msh/` sub-topics.
*   [x] **Multi-View Log Display**: Provide toggles for "Parsed Object", "JSON String", and "Raw Hex" views for deep packet inspection.

## Phase 5: Verification & Testing
*   [x] **Connection Persistence**: Verify that reconnecting automatically restores all active topic subscriptions.
*   [x] **Security Check**: Confirm clients cannot subscribe to out-of-scope system topics at the broker level.
*   [ ] **Parsing Accuracy**: Validate that raw Protobuf payloads from the broker are correctly converted into local `NodeUpdateDto` objects on the client side.

(End of file - total 53 lines)
