# Server.Services.History - Agent Context

## Purpose
The History module of Relay Services (`docs/relay-services-plan.md` section 2 "History", section 0 for keyless channels). It stores the **encrypted** mesh packets of conversations someone keeps and serves them over REST (`/api/v1/history/*`). It references `Common`, `Shared` and its storage library `RelayMessenger.Server.Services.History.Storage` only. Entry point: `HistoryModule.AddHistoryModule(services, configuration)`.

## RADIO SAFETY (fundamental, root `AGENTS.md`)
- Nothing in this project publishes to MQTT (it references no MQTT client; `HistoryIngest` only receives). Stored packets leave only in the body of `POST /history/page`, an HTTPS response to a proven caller. No code path hands a stored packet to the broker. Keep it that way: no `IMqttClient`, no `PublishAsync`, no replay through any other channel.
- Radios cannot reach this module: it is REST behind identity tokens, and the relay never forwards what a radio sends to it.

## Layout (one type per file)
- `HistoryModule.cs`: the one registration entry point. Section `History`. `IKeptConversations` and `IAccessSubscriber` are **always** registered (Push depends on them); with `History:Enabled` false there is no relay connection, `sync`/`page`/writes answer 503 `not-ready` and `IsEnabled` is false.
- `Options/`: `HistoryOptions` (`Enabled` true, `MaxPackets` 50000, `PingIntervalSeconds` 5, `Relay` = the read-only service account), `HistoryOptionsValidator` (ValidateOnStart).
- Storage: repositories behind interfaces, async with `CancellationToken`. The packets are in the library `RelayMessenger.Server.Services.History.Storage`, keeps and leases in `Storage/` here.
  - `IHistoryRepository` / `MemoryHistoryRepository`: packets per bucket (`ConversationId`: a channel's `(name, hash)` or the DM pair), add-if-new on `(bucket, from, id)`, `GetPageAsync(sources, before, limit)` newest first, purge, usage. Eviction at `MaxPackets` stays inside it (untrusted first, then the busiest sender of the biggest bucket). Memory only: a restart empties it and starts a new epoch (`GetOrSetEpochAsync`).
  - `RemoteHistoryRepository`: the same interface over the store process (`docs/store-plan.md`), used when `Store:Url` is set. No answer = `StoreUnavailableException`: `HistoryService` turns it into 503 `not-ready`, `HistoryIngest` skips the packet, and a purge it missed is made up by `TidyAsync` (`Hosted/HistoryTidy`, registered only with a store).
  - `IKeepStore` / `JsonKeepStore`: kept channels and leases in `history.json` (under `Services:StateDirectory`; lazy load, atomic rewrite, corrupt file moved to `.bad`). `KeepSnapshot` is the immutable view the rules and the ingest path read.
  - Contract tests: `HistoryRepositoryContract` in `RelayMessenger.Server.Store.UnitTests`, run against both.
- `Services/`: `HistoryService` (all rules, transport-free, returns `HistoryResult<T>`), `KeptConversations` (`IKeptConversations`, raises `Unkept`), `HistoryAccessSubscriber` (revoke), `HistoryRelayState` (the relay's clock and as-of, in relay time).
- `Hosted/HistoryIngest`: the `IRelayPacketHandler` (subscribes `msh/#`).
- `Controllers/`: `HistoryController` (sync, status, page; `Proven`), `LeasesController` (list/remove `Proven`, add `Approved`), `HistoryAdminController` (`Admin`). They bind, authorise, call the service and map the result (RFC 9457 `ProblemDetails` with the `code` extension). Policies and claims come from `Common` (`ServicesAuth`).

## Rules
- A channel is `(name, hash, keyId)` (`KeyedConversationId`). Keeps, leases, statuses, the 409 and purge-on-unkeep are per conversation; **packet storage is per bucket** (ingest sees no key). A page for a channel is served only while that exact key id is kept. One key per bucket: a keep or lease while another key id keeps the same `(name, hash)` is 409 `name-taken`; a keyless channel is 409 `keyless`.
- Stored = kept by an admin, or at least one lease. A DM is stored only through leases and the DM lease covers both members (a page needs only the token's node in the pair; a foreign DM is 403 for the whole request). `sync` lists every stored DM with the token's node, for any proven identity.
- Ingest stores only `.../2/e/...` envelopes read by `MeshEnvelope.TryReadHeader` with `Encrypted == true` (never a `decoded` packet, so a plaintext copy can never take an encrypted message's `(from, id)` slot) and only with `relay-time-ms` (stored as `max(relay time, newest stored + 1)`, so times stay unique and increasing after a relay restart with its clock stepped back). Trusted = `relay-src` `radio`, or `web-proven` with a `relay-key` that `ITrustedUsers` rates at least Approved.
- `epochMs` = the repository's epoch: `server-time-ms` of the first CONNACK offered to it ("nothing older exists"; says nothing about gaps), asked again on every sync because a store may have restarted. Before the first CONNACK `sync`/`page` are 503. `asOfMs` = relay time of the last packet or answered ping (never goes back; read before a page query, so a client never closes a hole too early).
- When the last keeper of a conversation goes (unkeep, lease removed, revoke, admin clear) its bucket is purged at once and `Unkept` is raised. Revoke removes the key's leases. Hub nudges (`IHubNotifier.StatusChangedAsync`) go out on keep, unkeep, lease, purge, never per packet. Request changes are nudged by Access (it owns requests).
- No request-rate limiter (the firewall's job); input caps only: 200 conversations, page limit 500, 500 leases per identity.
- Never store plaintext; never log packet payloads.

## Tests (`RelayMessenger.Server.Services.History.UnitTests`)
`HistoryFixture` builds the real stores, service and ingest handler with mocked trust, hub and request lookup (no relay). `TestHost` is a small `TestServer` host with a header-based test scheme named `ServicesAuth.Scheme` and the three frozen policy names, for the controllers. Moq only for our own interfaces. Build/test: `dotnet test RelayMessenger.Server.Services.History.UnitTests/RelayMessenger.Server.Services.History.UnitTests.csproj --nologo -v normal`.
Note: the namespaces `...History.Services` and `...History.Options` shadow `RelayMessenger.Server.Services` and `Microsoft.Extensions.Options.Options` inside this project; use `new OptionsWrapper<T>(...)` and `using` aliases, not `Options.Create`.
