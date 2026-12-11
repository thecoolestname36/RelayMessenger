# Shared Area - Agent Context

## Purpose
Minimal shared model: `NodeStateModel` (LWW node position record), plus what the relay and the client must agree on.

## Business Logic Notes
- The relay contract (docs/history-sync-plan.md):
  - `RelayProtocol.cs`: topics (`relay/req`, `relay/resp`), the MQTT user-property names (`server-time-ms`, `relay-epoch-ms`, `relay-time-ms`, `relay-replay`, `relay-hole`, ...), the send rate, and the history numbers (`HistoryWindow`, `StreamStallTimeout`, `GuardFactor`, `GuardPerRequest`, `HoleOverlapMs`, `MaxSyncConversations`); `HoleTag` formats and parses the `relay-hole` value.
  - `RelayMessages.cs`: the JSON `RelayRequest` / `RelayResponse` (source-generated `RelayJson`), `RelayOps` (`history.set`, `history.stream`, `history.status`, `lease.*`, `access.request`, `admin.*`), `StreamMarker` / `StreamEnds`, `ConversationStatus` (`Conversation`, `Stored`, `Kept`, `Mine`, `Request`) and the admin records. Relay control data only, never mesh data.
  - `MeshEnvelope.TryRead` and `ConversationId`: which conversation an envelope belongs to, read from its plaintext headers; the relay and the client use the same rule.
  - `RelayAuthHandler` / `RelayIdentityProof` (the `relay-x25519` identity check: the client's handler and the relay's check share one proof) and `MeshNodeNumber` (`crc32(key)`, the node a key stands for).
  - A change here is a change to both sides; `RelayContractTests` round-trips the records.
- There are no custom wire DTOs for mesh data. Mesh traffic is Meshtastic protobufs (`Meshtastic.Protobufs.ServiceEnvelope` etc.), built and parsed in the client (`Services/Mesh/MeshPacketCodec`).
- The following were removed:
  - JSON DTOs (`SendMessageRequest`, `ClientMessageRequest`, `NodeUpdateDto`);
  - the custom `ServiceEnvelope`;
  - `Identity`/`EcdsaKey`/`AesGcmNonce`, `Routing`, `NodeStateStore`.
- This project has no package references. Meshtastic crypto is client-only.
