# Store

> **Replaced in part by [conversation-modes-plan.md](conversation-modes-plan.md) §7** (built 2026-12-23): the store is no longer optional for history. It alone holds stored packets; without it there is none.

Status: built 2026-12-15, part of v0.2.

## Goal

Relay Services can be restarted for updates without emptying stored history. The packets can live in a third, small process,
the **store** (`RelayMessenger.Server.Store`), which keeps them in memory and is rarely restarted. Its name is generic on
purpose: another module may keep something there later, under its own route prefix.

## Decisions

- The store keeps everything **in memory only**. Restarting it empties it.
- **Only Relay Services talks to it, over the LAN.** No tunnel, no public hostname, no browser, no radio. The web client, its
  settings and the REST contract did not change.
- **The restart gap is accepted.** While Relay Services is down nothing reads the mesh, so packets sent in those seconds are
  never stored, and a client that was offline then does not get them. The same goes for packets that arrive while the store
  does not answer: they are not retried.
- **It is optional.** Without `Store:Url`, History keeps packets in its own memory, as local development and the regression
  run do.
- **A shared secret, not mutual TLS**: what the store holds is still encrypted and already went over the mesh. The same
  `Store:Key` goes in both settings files. It may be empty: then whoever reaches the port is let in (the store warns at
  start-up), so close the port to all but Relay Services.

## Layout

| Process | Listens | Connects to |
|---|---|---|
| Relay | 5000 (web), 1883 (radios) | nobody |
| Relay Services | localhost:5100, behind a tunnel or proxy | the relay, the store |
| Store | its LAN address, port 5200 | nobody |

## Projects

- `RelayMessenger.Server.Services.History.Storage`: a library (references `Shared` only) with `IHistoryRepository`, its
  records and `MemoryHistoryRepository`, plus `Remote/`: the wire records, the routes and `RemoteHistoryRepository`.
- `RelayMessenger.Server.Store`: the host, a minimal API. `Program` is the process and the key check; `HistoryEndpoints` is
  one call per `IHistoryRepository` method over a `MemoryHistoryRepository`.
- The History module uses the remote repository when `Store:Url` is set, its own memory otherwise. Who may read, what is
  kept, leases and `asOfMs` stay in Relay Services.

## API

Plain HTTP, JSON, payloads as base64 (not mesh traffic, so the protobuf-only rule of `msh/` does not apply). With a key set,
every call needs `Authorization: Bearer <Store:Key>`, or it is 401. A malformed call is 400 and changes nothing.

| Call | Repository method |
|---|---|
| `POST /history/packets` | `AddAsync` (`{packet, readers}`; docs/dm-history-cursors-plan.md) |
| `POST /history/cursors` | `SetCursorsAsync` (`{key, moves[{bucket, upToMs}]}` → packets deleted) |
| `POST /history/page` | `GetPageAsync` |
| `POST /history/purge` | `PurgeAsync` (`bucket`, or `everything: true`) |
| `GET /history/usage` | `GetUsageAsync` |
| `GET /history/newest` | `GetNewestRelayTimeAsync` |
| `PUT /history/epoch` | `GetOrSetEpochAsync` |

## Epoch, restarts and outages

The epoch ("nothing older exists", relay time) belongs to whatever holds the packets. The first one offered stays; a packet
stored before any was offered sets it to its own time. History offers one on every relay connection and every sync.

- **Relay Services restarts**: the packets and the epoch are still there.
- **The store restarts**: it is empty, and the next sync or packet starts a new epoch, so clients learn that nothing older
  exists.
- **The store does not answer** (5 s timeout, then not asked again for 5 s): sync, page, usage and purge are 503
  `not-ready`; arriving packets are skipped, logged once per outage. Keeping and unkeeping still work.
- **Tidy**: after a start, and after a purge the store did not answer, `HistoryTidy` deletes every bucket nobody keeps.

## Size

Measured 2026-12-15: 60 MB empty, 180 MB holding the full 50,000 packets of 300 bytes; a page of 500 took 18 ms. Since Direct messages a stored `web/` Direct message can be up to 16 KB, so `History:MaxPackets` bounds the bytes too: at 1 KB for each packet of the limit (about 50 MB for the default) one goes for each new one, as when the count is reached.

## Radio safety

The store adds no path to a radio: it has no MQTT client and never connects to the relay. Packets leave it only in answers to
History, which sends them on only as its HTTPS response to a proven client.
`StoreTests.RadioSafety_TheStoreCannotConnectToTheRelay` and
`EndToEndTests.WithAStore_ServicesRestarts_AndServesWhatWasStoredBefore_ToNobodyOnTheRadio` hold that.

## Deploy

`scripts/release-store.sh` installs and releases it as `release-relay.sh` does the relay. Every restart empties the store, so
release it only when the store changed, not with every release of Relay Services. Install the store before Relay Services gets
its `Store:Url`.
