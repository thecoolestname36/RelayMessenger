# Server.Store - Agent Context

## Purpose
The store process (`docs/store-plan.md`, `docs/conversation-modes-plan.md` §7): holds every packet of the stored history, in memory. Relay Services holds none, so without a store there is no history (`NoServicesAssembly_HoldsStoredHistory`). Only Relay Services calls it, over the LAN.

## RADIO SAFETY (fundamental, root `AGENTS.md`)
This process holds old packets, so it must never be able to reach the relay: no MQTT client, no HTTP client, no reference to `Services.Common` or a module. `StoreTests.RadioSafety_TheStoreCannotConnectToTheRelay`, `TheStore_CallsNoOtherServer`.

## Layout
- `Program.cs`: config order as the relay's, the `Store:Key` check (constant-time, every route; empty key = open, with a warning). `Build(args, configure)` is what tests start.
- `HistoryEndpoints.cs`: `/history/*`, one call per `IHistoryRepository` method over `MemoryHistoryRepository`. No rules here: who may read and what is stored is History's.
- `MemoryHistoryRepository.cs`: packets per bucket, add-if-new on `(bucket, from, id)`, pages newest first, purge, forget, usage. Beside the packets it keeps the readers' cursors of messages (docs/dm-history-cursors-plan.md) and when each member joined a channel's side (`/history/joined`, at most `MaxJoined` = 10,000 per bucket; a purge keeps them, `Forget` drops them). Over `History:MaxPackets` packets, or 1 KB each of them in bytes, one goes for each new one: first what a session with no proven key sent, then the busiest sender's of the biggest bucket. A restart empties everything.
- The wire records, the routes and the client (`RemoteHistoryRepository`) are in `RelayMessenger.Server.Services.History.Storage/Remote`.
- To keep something else here: its own endpoints file and route prefix, its own settings section.
- Changing a wire record changes both processes: release the store with Relay Services then (this empties it).

## Tests (`RelayMessenger.Server.Store.UnitTests`)
`HistoryRepositoryContract` runs against the memory repository and against the remote one through the whole store (`TestStore`). `StoreTests` (key, bad calls, settings, radio safety), `RemoteOutageTests`. Outages as History sees them: `StoreOutageTests` in the History tests; a restart end to end: `EndToEndTests.WithAStore_*` in the Services tests.
