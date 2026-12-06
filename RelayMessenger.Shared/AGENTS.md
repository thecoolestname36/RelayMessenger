# Shared Area - Agent Context

## Purpose
Minimal shared model: `NodeStateModel` (LWW node position record).

## Business Logic Notes
- There are no custom wire DTOs. Mesh traffic is Meshtastic protobufs (`Meshtastic.Protobufs.ServiceEnvelope` etc.), built and parsed in the client (`Services/Mesh/MeshPacketCodec`).
- The following were removed:
  - JSON DTOs (`SendMessageRequest`, `ClientMessageRequest`, `NodeUpdateDto`);
  - the custom `ServiceEnvelope`;
  - `Identity`/`EcdsaKey`/`AesGcmNonce`, `Routing`, `NodeStateStore`.
- This project has no package references. Meshtastic crypto is client-only.
