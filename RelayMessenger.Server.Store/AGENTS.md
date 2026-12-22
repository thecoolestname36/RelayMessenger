# Server.Store - Agent Context

## Purpose
The optional store process (`docs/store-plan.md`): keeps in memory what Relay Services must not lose when it restarts. Today that is History's encrypted packets. Only Relay Services calls it, over the LAN.

## RADIO SAFETY (fundamental, root `AGENTS.md`)
This process holds old packets, so it must never be able to reach the relay: no MQTT client, no reference to `Services.Common` or a module. `StoreTests.RadioSafety_TheStoreCannotConnectToTheRelay`.

## Layout
- `Program.cs`: config order as the relay's, the `Store:Key` check (constant-time, every route; empty key = open, with a warning). `Build(args, configure)` is what tests start.
- `HistoryEndpoints.cs`: `/history/*`, one call per `IHistoryRepository` method over `MemoryHistoryRepository`. No rules here: who may read and what is kept is History's. The repository also holds the readers' cursors of DMs (`/history/cursors`; docs/dm-history-cursors-plan.md), so a restart of Relay Services keeps them and a restart of the store empties packets and cursors together.
- The wire records, the routes and the client (`RemoteHistoryRepository`) are in `RelayMessenger.Server.Services.History.Storage/Remote`.
- To keep something else here: its own endpoints file and route prefix, its own settings section.
- Changing a wire record changes both processes: release the store with Relay Services then (this empties it).

## Tests (`RelayMessenger.Server.Store.UnitTests`)
`HistoryRepositoryContract` runs against the memory repository and against the remote one through the whole store (`TestStore`). `StoreTests` (key, bad calls, settings, radio safety), `RemoteOutageTests`. Outages as History sees them: `StoreOutageTests` in the History tests; a restart end to end: `EndToEndTests.WithAStore_*` in the Services tests.
