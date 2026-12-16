# Shared Area - Agent Context

## Purpose
Minimal shared model: `NodeStateModel` (LWW node position record), plus what the client, the relay and Relay Services must agree on.

## Business Logic Notes
- The relay contract:
  - `RelayProtocol.cs`: the web send rate and its CONNACK property names (`rate-interval-ms`, `rate-burst`) and the auth method `relay-x25519`.
  - `MeshEnvelope` and `ConversationId`: which conversation an envelope belongs to, read from its plaintext headers.
  - `RelayAuthHandler` / `RelayIdentityProof` (the identity check: client, relay and Relay Services share one proof) and `MeshNodeNumber` (`crc32(key)`, the node a key stands for).
- Relay Services contract (docs/relay-services-plan.md; namespace `RelayMessenger.Shared.Services`, folder `Services/`): `ServicesMessages.cs` (REST records with DataAnnotations on constructor parameters), `ServicesRoutes`, `ServicesHub`, `RelayProperties` (`relay-src`, `relay-key`, `relay-time-ms`, `server-time-ms`), `ServicesConstants.cs` (access values, modules, `ServicesErrors` ProblemDetails codes, `ServicesLimits`, `PushKinds`), `ServicesJson` (source-generated), `ChannelKeyId` + `KeyedConversationId` (`ch:{hash}:{keyId}:{name}`; `Bucket` is the old `ConversationId` storage key), `SealedPsk` (PSK sealed to a challenge's one-time key) and `ChannelKeyProof` (PSK proof bound to the identity key). `MeshEnvelope.TryReadHeader` adds `to` and whether the packet is `encrypted`. `/history/page` carries stored mesh envelopes as opaque bytes.
- There are no custom wire DTOs for mesh data. Mesh traffic is Meshtastic protobufs (`Meshtastic.Protobufs.ServiceEnvelope` etc.), built and parsed in the client (`Services/Mesh/MeshPacketCodec`).
- The following were removed:
  - JSON DTOs (`SendMessageRequest`, `ClientMessageRequest`, `NodeUpdateDto`);
  - the custom `ServiceEnvelope`;
  - `Identity`/`EcdsaKey`/`AesGcmNonce`, `Routing`, `NodeStateStore`.
- Packages: BouncyCastle (identity proof, sealing, key ids) and MQTTnet (`RelayAuthHandler`). Meshtastic crypto is client-only.
