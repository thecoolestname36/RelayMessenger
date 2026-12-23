# Server.Services.History - Agent Context

## Purpose
The History module of Relay Services (`docs/conversation-modes-plan.md` §5.5, §6, §7; `docs/relay-services-plan.md` section 2 "History"). It hands the **encrypted** mesh packets and the sealed `web/` messages of the conversations an admin approved for history to the **store**, and serves them over REST (`/api/v1/history/*`) to their members only (`IMembership`). It holds no packet itself and no key that opens one. It references `Common`, `Shared` and `RelayMessenger.Server.Services.History.Storage` only. Entry point: `HistoryModule.AddHistoryModule(services, configuration)`.

## RADIO SAFETY (fundamental, root `AGENTS.md`)
- Nothing in this project publishes to MQTT (`HistoryIngest` only receives). Stored packets leave only in the body of `POST /history/page`, an HTTPS response to a proven caller. Keep it that way: no `IMqttClient`, no `PublishAsync`, no replay through any other channel.
- Radios cannot reach this module: it is REST behind identity tokens.

## On and off
- On only with a store (`Store:Url`) and `History:Enabled` (default true). Otherwise: no relay connection, the routes are 404, nothing is stored; without a store it says so once in the log (`NoStoreNotice`). `HistoryApprovalRule` is registered always: it refuses every history approval with `not-ready` while History is off, and a taken-back approval still deletes what a configured store holds.
- History keeps no list of its own and no file: what is stored is what `IApprovals` says (`ApprovedHistory`, with its index `HistoryIndex`, asked every time).

## Layout
- `Options/`: `HistoryOptions` (`Enabled`, `PingIntervalSeconds` 5, `Relay` = the read-only service account), validator.
- Storage is the library `...History.Storage`: the contract `IHistoryRepository`, its records and `Remote/RemoteHistoryRepository` (the store's caller, wire records and routes). **No implementation that holds packets is in any Services assembly** (`NoServicesAssembly_HoldsStoredHistory`); the memory one is in the store's project. No answer = `StoreUnavailableException`: routes answer 503 `not-ready`, `HistoryIngest` skips the packet (history is best effort), and a deletion the store missed is made up when it answers again (`HistoryCleanup.TidyAsync`, `Hosted/HistoryTidy`).
- `Services/`: `HistoryService` (all rules, transport-free, returns `HistoryResult<T>`), `HistoryApprovalRule`, `HistoryCleanup`, `ApprovedHistory`, `HistoryIndex`, `HistoryRelayState` (the relay's clock and as-of), `HubNudges`.
- `Hosted/HistoryIngest`: the `IRelayPacketHandler` (subscribes `msh/#` and every service filter of `web/`, from `WebTopic.Scopes` / `KindsOf`).
- `Controllers/`: `HistoryController` (sync, status, page, cursors; `Proven`; cursors answer 204), `HistoryAdminController` (`Admin`: overview, purge).

## Rules
- **Who is served** goes by the whole id, **what is stored** by the bucket (`HistoryIndex.Contains` / `Owns`): on `msh/` only a channel's name and hash can be seen. One channel bucket has one approved id: a second is refused (409 `name-taken`).
- **Buckets** (ingest): a channel envelope on `msh/` goes to `(name, hash)`; a Direct channel message to its channel id; a message on `web/` to the key pair of its topic; both only when `relay-src` is `web-proven` and `relay-key` is the topic's `from`. A PKI envelope from a proven web session is filed by (`relay-key`, `app-to`), `app-to` being a key whose node is `to`, and **not stored** without one; a radio's, or an unproven session's, by the node pair. Two keys with one node number, or a number no node has, name nothing. Stored only when an approved conversation owns the bucket.
- A message conversation has two buckets, its key pair and the node pair of its two keys, and a page reads both. Known limit: the node-pair bucket is served to every approved message whose keys map to those numbers; nothing of a message with a radio before firmware 2.8 is stored, because its number is not its key's.
- Ingest stores only `.../2/e/...` envelopes with `Encrypted == true` (never `decoded`) and only with `relay-time-ms`, stored as `max(relay time, newest stored + 1, as-of + 1)`, so times stay unique and increasing. A channel with no key is stored as any: what goes on the air there is readable, and any proven key that names it may load it.
- **A new member gets a channel's history from when it joined, and nothing from before.** It joins each side for itself, at the first `sync`, `status` or `page` that shows its certificate while the history is approved (`IHistoryRepository.JoinAsync`; the store keeps the time). "Stored" is therefore not said before the relay's time is known. A message conversation is its two people's from the start.
- A `msh/` packet in a page carries the key its sender proved (`HistoryPacket.Sender`). `nextBeforeMs` = the oldest relay time given minus 1 while `more`, else null. One request is one read of the store.
- **A message's packets leave once its readers have them** (docs/dm-history-cursors-plan.md). A reader is a public identity key with a cursor (a relay time): `sync` makes the caller one of every approved message that names its key; a stored `web/` message makes both keys of its topic readers; a radio never is one. `POST /history/cursors` moves the caller's cursor (400 for a channel or a bad entry, 403 for a conversation it is not in, nothing applied; one that is not stored is skipped). A packet goes once every reader but its sender has passed it. A cursor never goes back and never passes the newest stored time.
- `epochMs` = the store's epoch ("nothing older exists"), asked on every sync. Before the first CONNACK `sync` and `page` are 503. `asOfMs` = relay time of the last packet or answered ping (never goes back, never ahead of the relay).
- **An approval that goes takes what was stored with it**, at once (`OnGoneAsync`; a bucket another approved message shares stays). An admin's purge keeps the joined times. Hub `StatusChanged` goes out when something was deleted, never per packet.
- No request-rate limiter (the firewall's job); input caps only: 200 conversations, page limit 500.
- Never store plaintext from a `web/` seal or log packet payloads.

## Tests (`RelayMessenger.Server.Services.History.UnitTests`)
`HistoryFixture` builds the service and the ingest handler against a real store in process, with `FakeApprovals` and a mock hub (no relay). `TestHost` is a small `TestServer` host with a header-based test scheme named `ServicesAuth.Scheme`, for the controllers. `StoreOutageTests` covers the store not answering. Moq only for our own interfaces. Build/test: `dotnet test RelayMessenger.Server.Services.History.UnitTests/RelayMessenger.Server.Services.History.UnitTests.csproj --nologo -v normal`.
Note: the namespaces `...History.Services` and `...History.Options` shadow `RelayMessenger.Server.Services` and `Microsoft.Extensions.Options.Options` inside this project; use `new OptionsWrapper<T>(...)` and `using` aliases, not `Options.Create`.
