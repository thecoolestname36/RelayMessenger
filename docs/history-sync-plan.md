# History sync: holes streamed newest first

> **Replaced in part by [conversation-modes-plan.md](conversation-modes-plan.md) §6, §7** (built 2026-12-23): what is stored is what an admin approved; there are no keeps or leases.

> **Transport superseded by `docs/relay-services-plan.md` (2026-12-15):** `relay/req`, `relay/resp`, `history.set`, `history.stream`, the stream markers, the `relay-hole` / `relay-replay` / `relay-epoch-ms` properties, the 100-packet window and the streamed-packet guard no longer exist. The client sends its set with `POST /history/sync` and pages each hole with `POST /history/page`. The hole rules (what a hole is, joins, read markers, persistence, priority) still stand. Since Direct messages a page's answer also carries `nextBeforeMs`, and the device goes on from it (also after an empty page) and moves the hole's top there, because a page can leave packets out that the token may not read (`docs/direct-delivery-plan.md`, Relay Services).

Status: Built (waves 0–4, 2026-12-10); full regression passed 2026-12-10 (536 checks, after the code review fixes); UI responsiveness (G6) done 2026-12-10; open: deployment. The build was split into packages for parallel workers (§11).

It replaces two parts of `docs/history-plan.md`: lazy loading (§2 "Loading") and activity dots (§2 "Missed
activity").

Also replaced, in `docs/history-switch-plan.md`:
- "What loading off does" (the fetches, and the "new on the relay" dot);
- Implementation §2 (settings pages watching their conversation, refreshing the summary, the map);
- the "relay only tells sessions watching it" limit.

The switch itself and its starting point stay.

Unchanged: opt-in storage, leases, admin, and the identity check.

Reviewed against the code, the relay and MQTTnet 5.2 (2026-12-10); the fixes are worked in below.

## 0. Ground rules (binding on every part of this plan)

- **The relay never decrypts.** Keys live only on the client. The relay reads only what is in the clear: conversation
  (channel name and hash, or the DM node pair), sender, packet id, its own relay time, and size. Every decision that
  needs the content (is this a text, a NodeInfo, the newest position?) is made on the client after decrypting.
- **Radios never receive old packets.** Stored packets leave the relay only into the web session that asked, never
  through the broker. Radios cannot send relay requests.
- **Accuracy over speed.** No relay heuristics that could hide or drop a packet the client needs.
- **No hand-rolled transport.** Flow control is MQTT's own: QoS 0 for live, QoS 1 for history, paced by the client's
  acknowledgments. Abuse per IP is the firewall's job, not the relay's.

## 1. The idea

The device should end up holding every stored packet of the conversations it loads, each received once, newest first.

- **Live covers the present.** The client is subscribed to `msh/{region}/2/e/#` at QoS 0, so while connected it
  receives everything.
- **Holes cover the rest.** A hole is a time range the device has not received, saved until it is filled. The relay
  **streams** holes **newest first**, as QoS 1 messages, **to completion**.
  - Nothing is skipped.
  - Repeats are rare: up to a window when a stream is replaced, plus the 60 s overlap. The router's dedupe drops them.
- **The client's acknowledgments pace the stream.** The relay keeps at most a window of unacknowledged history packets
  per session. The client acknowledges each one **after its router has handled it**, so each PUBACK, from the phone
  itself, end to end through Cloudflare, lets the next one go.
  - Fast links and fast phones fill fast; slow ones slowly.
  - Nothing sits idle in a lull.
  - A live message never waits behind more than one window, on the network or in the client's router.
- **Ordering, not timing.** Older data waits behind newer data and behind anything the user does, never behind a timer
  or a rate cap.
- **Views fetch nothing going forward.** The thread, the conversation list, the node list and the map read what is on
  the device. The one on-demand stream left is scrolling past what the message archive keeps after a reload (§6).

### Why every packet, once

- **The relay can't separate chat from node traffic.** Two plain fields were checked:
  - `priority` is not carried over LoRa;
  - `want_ack` is off for broadcast texts.

  Details in §9.
- **Every unseen packet could matter.** Any of them might be some node's newest NodeInfo or position, or a text, and
  only the client can tell. So an accurate node list and accurate unread counts need every stored packet once.
- **Holding chat back saves the relay nothing.** Those same packets must be sent for the node list anyway. A per-sender
  walk that stops at each node's newest NodeInfo and position would still send 96–100% of them (§9).

### What the relay can rely on

- **One clock.** Every mesh packet gets a unique, strictly increasing relay time (`ConversationStore.NextStamp`),
  stamped *before* the broker forwards it.
- **Same time live and stored,** for the copy that was stored. Its live copy carries the same `relay-time-ms`, so a
  range of relay time means the same thing for every conversation, live or stored.
  - The same packet from another gateway is forwarded live with its own, later time.
  - A packet received more than once has the same `(from, id)`, so the router's dedupe drops the repeats.
- **Stored before forwarded.** The relay stores a packet before passing it to subscribers. Once "connected" waits for
  the SUBACK, every packet is either already in a hole's snapshot or arrives live.
- **Holes never grow.** A hole's top is fixed when it opens, and new packets always get newer relay times. So nothing
  new can ever land inside an open hole, which is what makes snapshot streaming exact (§5). The store keeps each
  conversation sorted by relay time even when two publishes race (§5).

## 2. What it fixes

| Today | With streamed holes |
|---|---|
| Opening a thread fetches; the map fetches up to 2,000 per channel; the Nodes tab gets nothing | Every connect streams what was missed, for threads, nodes and map together |
| The map never fills a reconnect gap (`_mapLoaded` survives reconnects); phones reconnect all the time | Every disconnect leaves a hole, streamed after reconnecting |
| A cold start refetches up to 2,000 packets per channel | A cold start streams only the time the app was closed |
| A thread waits behind the map's bulk fetch | Scrolling reorders the stream at the next packet |
| Pacing by polling the session queue, which Cloudflare's buffers make meaningless | End-to-end pacing by the client's PUBACKs |
| Fetches walk linked lists under the lock live publishes need | Reads use immutable snapshots, with no lock |
| Activity dots come from the relay's guess (`Newer`, skipping packets flagged `Background`), which counts almost every packet (§9) | Real unread counts: the texts are on the device, decrypted |
| Four sets of bookkeeping (`_loaded`, `_hasMore`, `_mapLoaded`, `_mapLoading`) plus seen times | A short list of holes |

## 3. The model

- **Relay time:** the relay's unique, increasing millisecond stamp. Every time below is relay time, never the device's
  clock.
- **Sync set:** every conversation this device knows.
  - Each channel and each DM thread, with `load` (its switch) and `fromMs` (when loading was last turned on; nothing
    older is ever loaded).
  - Conversations with `load` off stay in the set for their status, but receive no history.
  - For a proven approved or admin identity, the relay also includes every stored DM involving that node (as the
    summary does today), so a first DM from someone new still arrives.
- **`lastHeardMs`:** the newest relay time received while connected. (of a live packet the router has handled, `msh/`
  or `web/`; it is also what a DM's cursor reports when no hole names the DM, docs/dm-history-cursors-plan.md.)
  - On a quiet mesh no packets arrive, so it is also set to `asOfMs` when the connect hole starts.
  - On a new relay epoch whose clock went backwards, it is reset to the epoch rather than kept at the larger value.
- **Hole:** `{id, fromMs (exclusive), toMs (inclusive), conversations}`.
  - The conversation list is **fixed when the hole is created**: the loaded conversations at that moment, including
    DMs the relay added to the set (reported in the `history.set` answer).
  - A conversation that joins later gets its own hole, never a silent share of an older one.
  - The device keeps a short, saved list of holes, usually none or one.

There is no window of time, no per-conversation budget and no rate cap. How far back history goes is decided in one
place: what the relay stores (`History:MaxPackets` and its fair eviction).

## 4. The flows

### Connect (every connect: first load, reload, reconnect, wake)

1. **The CONNACK** carries `server-time-ms` (as today) and `relay-epoch-ms`, the time this relay process started (new).
2. **Subscribe, and wait for the SUBACK.** Only then does the client go on.
   - **Requirement:** today the first connect raises "connected" before `ConnectAsync` has subscribed
     (`MqttService.HandleConnectedAsync`).
   - **Fix:** "connected" means subscribed. Otherwise packets could fall between the hole's top and the subscription.
3. **`history.set`** with the sync set. The relay answers with each conversation's status and from then on pushes
   status changes for all of them.
4. **Open the connect hole:** from `lastHeardMs − 60 s` up to "now". The relay fixes "now" when it starts that hole,
   after the subscription, and reports it as `asOfMs`.
   - **The 60 s overlap** covers two packets stamped in one order and delivered in the other, and data the archive had
     not saved yet when the page closed.
   - **A changed relay epoch:** packets older than `relay-epoch-ms` are gone, because the store is kept in memory only.
     Every saved hole is clipped to start at the epoch. If the relay's clock went backwards (`relay-epoch-ms` earlier
     than `lastHeardMs`), the connect hole starts at the epoch instead.
   - **First run** (no saved state): one hole for everything, all loaded conversations.
5. **`history.stream`** with every hole, newest first (§4, priority). Live packets flow the whole time and move
   `lastHeardMs`.

### Joining (a conversation enters the set with `load` on)

- **A new hole for just that conversation:** from `fromMs` (or the beginning) up to now. A new channel or invite has no
  `fromMs`, so all of what the relay stores for it. A new `history.stream` puts it first, because its top is now.
- **Turning a switch back on** sets `fromMs` to now (as today), so its hole is empty. The older text and position never
  come back (HS.11–HS.13).
- **Read marker:** a conversation that joins (including every conversation on a first run) gets its read marker set to
  the join time. Its older history then arrives already read, and only time you were away counts as unread. Without
  this, a new channel's whole history would arrive unread, up to a "500" badge (`ConversationService.Summarize`).
  Confirmed.

### Leaving (switch off, channel removed, key changed)

- The conversation is sent as a set update and taken out of every hole. A hole left with no conversations is dropped.
- A key change makes a new conversation id, which joins fresh.

### Priority

The holes in a `history.stream` are listed in priority order:

1. **Scrolling past the archive** (§6), when the user is waiting on it.
2. **Every other hole, newest first** by its top. After a wake, the connect hole is the newest, so the time you were
   away streams first. A newly joined conversation's hole is topped at now, so it comes first without any special
   case.

To change the order, the client sends a new `history.stream`. The relay switches at the next packet.

The client stops streaming while the page is hidden (`history.stream` with no holes) and resumes when it is visible
again. Live traffic is never part of the stream; the router works it as it arrives, in its 12 ms slices.

### Progress

- Each streamed packet carries its relay time and its `relay-hole` tag (`{stream}:{hole}`). A hole's top moves only
  for packets tagged with it, so packets of a replaced stream can never move another hole's top.
- Within a hole the stream is strictly newest first, so the hole's top is
  the oldest relay time **the router has handled**, not merely received. (Since Direct messages it also moves to a page's `nextBeforeMs`: what History read and left out was not the device's to have.) That is the same moment the client sends its
  PUBACK. The client saves that.
- **Markers** on `relay/resp` carry the stream id and the client's hole id:
  - `{stream, hole, asOfMs}` when a hole starts;
  - `{stream, hole, done}` when it finishes; a finished hole is closed;
  - `{stream, ended: replaced | stalled | stopped | bad-request}` when a stream ends any other way.

  A marker from an older stream (up to a window of its packets can still be queued after a replacement) is ignored for
  bookkeeping, so it can never close the wrong hole. Its packets are still handled normally.
- **Disconnects:** a disconnect loses only unacknowledged packets (QoS 1 with a clean session isn't redelivered). The
  saved top is the oldest packet the router actually handled, so the next connect resumes exactly there.

## 5. The relay

### Protocol (no compatibility shims: not in production)

| Op | Request | Answer | Replaces |
|---|---|---|---|
| `history.set` | `conversations: [{id, load, fromMs}]` (at most 200; the whole set each time) | each conversation's status, including the DMs the relay added; afterwards a `history.status` push when a conversation's keep, lease, request or purge state changes (never per stored packet) | `history.summary`, `history.watch` |
| `history.stream` | `stream` (a client-chosen id), `holes: [{id, after, before?, conversations}]` in priority order (`before` omitted = now); `[]` stops | per hole: a start marker `{stream, hole, asOfMs}`, the packets as QoS 1, **newest first** (`after` < relay time ≤ top, each conversation from its own `fromMs`), then `{stream, hole, done}`; any other end: `{stream, ended: replaced \| stalled \| stopped \| bad-request}` | `history.fetch` |

- **One stream per session.** A new `history.stream` replaces the current one at the next packet.
- **Delivery:** straight into the session as QoS 1, with `relay-time-ms`, the replay flag and `relay-hole`
  (`{stream}:{hole}`), never through the broker.
- **Unchanged:** `lease.*`, `access.request` and `admin.*`.
- **Removed:** `history.summary`, `history.watch`, `history.fetch`, paging (`limit`, `more`), the `Newer` count and
  `seen` times, `StoredPacket.Background`, and `MeshEnvelope.IsBackground`.
- **Statuses** carry what the UI needs: stored, kept, mine, request. Nothing uses `oldestMs` or `newestMs`, since holes
  are filled to completion, so they are not added. A per-packet field would mean a push to every session on every
  stored packet.
- **New in CONNACK:** `relay-epoch-ms`.

### Flow control: MQTT's own

- **Window:** at most **100 unacknowledged** QoS 1 history packets per session.
  - `TryEnqueueApplicationMessage` returns the packet id each message gets. The relay matches MQTTnet's
    `ClientAcknowledgedPublishPacketAsync` events against those ids to count the window down. (MQTTnet's server sends
    QoS 1 without waiting, and doesn't enforce the client's Receive Maximum, so the relay holds the window itself.)
  - The client acknowledges after its router has handled the packet (§6), so the window bounds the client's backlog
    as well as the network.
  - It's the only number left. It is a latency promise, not a guess about hardware: a live message waits behind at most
    100 history packets, about 20 KB, about 0.4 s on a weak 50 KB/s phone link, unnoticeable otherwise.
- **Throughput** follows each link: 100 packets per round trip, about 1,000/s at 100 ms and 330/s at 300 ms. That's
  far faster than any mesh channel can produce traffic, so "fast enough", with nothing idle in a lull.
- **No rate cap, no burst, no global budget.** TCP shares the uplink between connections. MQTTnet's per-client send
  loops yield after every packet, so the thread pool spreads CPU over every core. Capacity grows with the hardware.
- **Stall timeout:** a stream with no acknowledgments for 2 minutes ends, releasing its snapshots.
- **Queue limit:** `MaxPendingMessagesPerClient` (2,000) drops the oldest message when full. The window stays far
  below it, so a surge never silently drops live packets.

### Store: snapshot reads, a lock for writers only

- **Per conversation:** a reference to an `ImmutableList<StoredPacket>` sorted by relay time. It is a balanced tree
  that never changes once built.
- **Writing** (a live packet, or an eviction), under the existing lock, which only writers take:
  - `Insert` at the position found by binary search on relay time, or `RemoveAt` found the same way. The result is a
    new tree that copies only the path to the change: about 16 nodes, about 1 KB, for 50,000 packets.
  - **Sorted insert, not append.** The relay time is taken before the store lock (`HistoryWiring`), so two parallel
    publishes can reach the store in swapped order. Appending would leave them out of order. An interrupted stream
    could then save its progress past a packet it never received, and the binary search could be off by that packet.
    Rare, but the sorted insert costs the same O(log n) as an append, so it is free.
  - The eviction bookkeeping (per-sender and untrusted lists, keyed by relay time) stays as today.
  - The new tree is published with `Volatile.Write`.
- **Reading** (a stream), no lock:
  - At the start of a hole, take each conversation's current tree with `Volatile.Read`. That snapshot never changes.
  - Binary-search the hole's top once, then walk backward. A hole spanning several conversations walks their snapshots
    together with a small heap, newest first.
- **What this gives:**
  - Live ingest never waits for history, and history never waits for live ingest.
  - Any number of streams read in parallel.
  - A packet evicted mid-stream may still be sent from the snapshot. That's harmless: it existed.
- **Memory:**
  - A snapshot is one reference, not a copy. Clients share tree nodes and the packets themselves; payloads are never
    copied.
  - The extra is only the old paths and evicted packets kept alive since the oldest running stream began. That's
    about 1 MB in a worst case (5 packets/s ingest during a 150 s stream), **whatever the number of clients**.
  - Plus about 2–3 MB of tree nodes for a full 50,000-packet store.
  - Per stream: a root reference, a position and a small heap.
- **Not used:** a copy-on-write array. It would allocate about 160 KB per live packet for a large conversation, on the
  large object heap.

### Abuse

- **Connections per IP: the firewall, not the relay.**
  - Web clients reach the relay through a Cloudflare tunnel (cloudflared forwards to `localhost:5000`), so there is no
    public web port and the relay sees no client addresses.
  - Cloudflare's rate limiting counts the WebSocket upgrade request, so it limits **connections** per IP.
  - The radio port (1883) isn't port-forwarded (`architecture.md`). If it ever is, per-IP limits for it go in the host
    firewall.
- **Pulls within one connection: not covered by the firewall.** Cloudflare doesn't count traffic inside an open
  WebSocket, so one session could send `history.stream` again and again and re-stream the whole store at link speed.
  The guard:
  - **What an honest client takes:** at most each stored packet of its set once per connection (holes don't overlap),
    plus up to a window (100) resent per stream switch, plus the 60 s overlap.
  - **The limit, per connection:** history packets streamed ≤ **3 × what the relay stores for every conversation loaded on
    this connection (the most it held, so one that leaves or is purged still counts) + 100 per `history.stream` request**.
    - The per-request window covers honest switching even on a small store (many scrolls or joins).
    - 3× gives a buggy-but-honest client two complete redos.
    - The bound comes from the store, not from hardware; the stored size grows as the store does.
  - **On exceeding:** disconnect with MQTT 5 reason **0x97 "Quota exceeded"**, and log a warning naming the client.
    - It's not a ban. The client reconnects through its normal backoff with a fresh count, and its holes resume from
      their saved tops, so an honest client with a bug loses nothing and the log makes the bug visible.
    - Only a client that keeps re-pulling pays the reconnect again and again, and those reconnects are what
      Cloudflare's per-IP connection limit counts.
  - **Spotty connections are unaffected:** the count is per connection, and each reconnect streams only its own small
    hole.
- **Protocol violations** (a malformed request, or a radio sending relay requests) are refused or dropped, as today.

### Radio safety

- Streams deliver exactly as fetches did: only into the asking web session.
- Extend `ReplayEndToEndTests.RadioSafety_*` with:
  - `RadioSafety_StreamNeverReachesDevices`;
  - a check that a device's `history.set` and `history.stream` are dropped, like every relay request from a radio.

## 6. The client

### New: `HistorySync`

It owns the holes, `lastHeardMs`, the set, the priority order and the current stream.

- **Inputs:**
  - `MqttService`: connected after SUBACK, the CONNACK times, live relay times, and stream packets and markers.
  - `HistoryChoiceService`: `load` and `fromMs`.
  - `ChannelService` and the DM threads: the set.
  - The page's visibility.
- **Outputs:** none of its own. Packets go through the router like any packet. Its state for the UI is `IsStreaming`,
  `LastError`, and whether a conversation still has a hole.
- **Testing:** the hole rules (open, clip, split by conversation, move the top, close, epoch, join, leave, priority
  order) are a pure core, unit tested on their own.

### Acknowledge after handling (required)

- **The problem:** the router has one queue for everything (`MessageRouterService`). MQTTnet's client acknowledges
  after the receive handler returns, and ours only queues the packet. So acknowledging on receipt would bound the
  network but not the client: on a slow phone the router could fall behind, and a live packet would queue behind every
  history packet waiting there.
- **The fix:** set `AutoAcknowledge = false` for history and call `AcknowledgeAsync` once the router has handled the
  packet.
  - The window then bounds the router's backlog too.
  - It also means the saved hole top only ever moves past packets that were really handled (§4, progress).
- **Checked in MQTTnet 5.2 and the relay:**
  - Packet ids are assigned when a message is queued.
  - The relay's web-client rate limiter sees only PUBLISH packets, so PUBACKs never count. Relay requests share the
    client's token bucket, so extra `history.stream` requests are delayed, never disconnected.

### Router: keep what a stream brings (required)

- **The in-memory cap.** The router keeps only 500 texts per conversation *in memory* too (`MaxMessages` is the
  archive's cap). An older text arriving after those 500 is dropped before anyone sees it or counts it. Newest first
  makes that the normal case for a busy conversation. Two options:
  - **Raise the in-memory cap** (confirmed). Memory is bounded anyway by what the relay stores (50,000 packets,
    about 1% texts on MediumFast). The archive on disk has its own, lower limits (below).
- **Inserts.** `InsertLocked` walks back from the end of one list shared by all conversations, and `TrimLocked` scans
  from the start. With older messages arriving last, both become quadratic. Keep a list per conversation and insert by
  binary search.

### DMs held for a key, with newest first

A DM to us is held until its sender's NodeInfo gives us their key (the trust rule: never a key carried in the packet).
Held DMs are released the moment that NodeInfo is handled (`RetryHeldForKeyAsync`). Today the holding list is capped
at 64, and overflow drops the oldest.

- **Why it matters now:** streaming newest first reverses the old order. A DM now usually arrives *before* its
  sender's (older) NodeInfo.
- **The risk:** a first run with many DMs from senders whose keys the device doesn't have could overflow 64 and lose
  DMs.
- **Change:** while a stream is running, held DMs are not dropped. The cap applies again once the stream's holes are
  done.
- **No added delay:** DMs still show the moment their key arrives. A DM from an unknown sender appears once that
  sender's NodeInfo streams in, usually within seconds, since the median NodeInfo interval is 2 h (§9). DMs from
  senders already in the saved node database show at once.
- **Later, if wanted:**
  - a placeholder ("waiting for their key") for a held DM;
  - streaming the held sender's packets first. The relay can filter by `from`, which is in the clear.

### Shrinks: `RelayHistoryService`

It keeps statuses (now from `history.set` and pushes), leases, access requests and admin.

It loses:
- `OpenAsync`, `WatchAsync`, `CloseAsync`, `LoadEarlierAsync`, `LoadMapAsync`;
- `_loaded`, `_hasMore`, `_mapLoaded`, `_mapLoading`, `_live`;
- the seen times (`history_seen`);
- `RefreshSummaryAsync` and `HasActivity`.

### Views

- **ConversationsView:**
  - Opening a thread fetches nothing.
  - Older messages that arrive are added above without moving what you are reading (scroll anchoring).
  - While the conversation still has a hole, the top of the thread says "Loading earlier messages…".
  - The activity dot is gone. The unread count already exists (`ConversationService`, saved read markers), and
    replayed texts now feed it. It grows as a stream brings texts in, and is exact once the hole is closed.
- **MapView:** `LoadMapHistoryAsync` and its "Couldn't load history. Retry" notice are gone.
- **NodesView:** unchanged; it gains the data for free.
- **One place for sync state:** the Connection icon (sync arrows in its place; was a ring) and a Connection tab row: "Up to date", "Loading
  history…", or "Couldn't load history. Retry".

### Decryption: reuse the cipher (required)

`MeshCrypto.TransformChannel` builds a new BouncyCastle cipher and redoes the AES key schedule for every packet. Keep
one CTR cipher per expanded channel key instead (`BufferedBlockCipher(SicBlockCipher(AesEngine))`). After the first
`Init` with the key, re-`Init` each packet with `ParametersWithIV(null, nonce)`, which keeps the key schedule. Keep it
safe for the server's multi-threaded tests with one cache per thread (`[ThreadStatic]`); in the browser that is one
per key.

Measured in headless Chromium (2026-12-10): a throwaway Release-build Blazor app (.NET 10.0.15, interpreted), 2,000
packets shaped like MediumFast, median of 5 runs.

| Method | 1× CPU | 4× throttled (about a phone) |
|---|---|---|
| Today: new cipher per packet | 24.4 µs/packet | 150 µs/packet |
| **Reused cipher** | **8.6 µs** | **43 µs** |
| WebCrypto, one interop call per packet | 164 µs | 992 µs |
| WebCrypto, one call per 500 | 11.4 µs | 47.6 µs |
| (protobuf parse of `Data` + contents, for scale) | 7.0 µs | 33.7 µs |
| (protobuf parse of `ServiceEnvelope`, for scale) | 5.8 µs | 25.4 µs |

So:
- **WebCrypto interop is dropped.** Batched, it only ties with the reused cipher, and it would make decryption
  asynchronous.
- **AOT is not needed.**
- **.NET's own `Aes`** is not available in the browser.
- **Cost:** with the reused cipher, 2,000 streamed packets cost about 0.2 s of CPU on the throttled run, spread over
  the router's slices.

### Archive and scrolling further back

- **Trimming:** the archive on disk keeps the newest 5,000 texts per conversation and 10,000 in all (500 per
  conversation when this was designed). Over the total, the largest conversation loses its oldest first. A stream can bring in more, so the
  older ones are trimmed from storage after they arrive. With the raised in-memory cap (§6, router), they were counted
  and shown first.
- **Within a session,** the router's in-memory list still holds them, so scrolling needs no stream.
- **After a reload,** scrolling past the oldest kept message streams that conversation below it, first in priority.
  - `StoredMessage` gains `RelayMs` for that lower bound.
  - **Our own messages have no relay time of their own.** The client subscribes with `NoLocal`, so it never sees them
    come back. They are stamped in relay time when sent (`RelayClockOffset`), so that stamp serves as their lower
    bound.

### Persistence

- One localStorage entry, `history_sync`: `{relay, node, epoch, lastHeardMs, holes: [...], joined: [...]}`. `joined` names
  the conversations whose older history was asked for, so one added while not connected gets its hole at the next connect.
- DMs held for a key are saved too (`mesh_held_dms`, still encrypted), always before the holes that have moved past them.
- If the archive loses messages (a failed write), the holes are saved as if everything were missing, and the next page load
  streams it again.
- It is written in the archive's flush, at the same moment and on the same page-hide hook.
- **`NodeService` saves on that page-hide hook too.** Today it saves only on its own 2 s timer, so a page closed during
  a stream could lose NodeInfos the saved holes claim arrived.
- Because hole tops move only past packets the router has handled, and all three are saved together, the saved state
  never claims more than the saved messages and nodes hold.
- A new identity (key regenerated), Erase and reinstall, or another relay host starts fresh: a first run.

## 7. User experience

- **Opening a thread:** instant. The messages are already on the device; there is no loading banner on open.
- **Waking the phone:** the sync arrows on the Connection icon spin briefly while the missed time streams in, newest first. Threads, unread counts,
  the node list and map pins update as packets arrive.
- **Unread counts are real numbers** for conversations with loading on.
- **The Nodes tab and the map are complete** for everything the relay stores for your loaded conversations, without
  being opened first.
- **First run, or a newly joined channel:** the newest arrives first; older history follows at the speed of your link.
- **Errors:** one place (the Connection tab), with Retry.

## 8. Edge cases

| Case | Behaviour |
|---|---|
| Reconnect after seconds | A hole of seconds plus the 60 s overlap: a few packets |
| Away for days | One hole for the whole absence, streamed newest first to completion |
| Relay restarted | New epoch: saved holes clipped to it (older packets are gone); the connect hole starts at the epoch if the clock went back |
| Relay evicted packets while the store was full | Gone; the hole simply finds fewer. One evicted mid-stream may still arrive from the snapshot |
| Stream interrupted (disconnect, page closed) | Unacknowledged packets are lost; the saved top is the oldest the router handled, so the next connect resumes exactly there |
| Stream replaced (scroll, join) | Up to a window of the old stream's packets still arrive and are handled (dedupe drops any repeats); its markers are ignored by stream id |
| Two publishes race into the store | Inserted at their sorted position, so streams stay strictly newest first |
| Client stops acknowledging | The stream stalls; after 2 minutes it ends and its snapshots are released |
| Many clients stream at once (an event, or after a deploy) | Each is paced by its own acknowledgments; TCP shares the uplink; no global state, and snapshot memory stays about 1 MB whatever the count |
| Set over 200 conversations | Channels first, then DM threads by most recent; the rest get no status and no history (as the summary cap today) |
| Two tabs | Only the tab holding the lock runs (`ActiveTabGate`) |
| Switch turned on while connected | Live was already arriving; the conversation joins with an empty hole (`fromMs` = now) |

## 9. Findings this rests on

### Priority isn't on the air

- **No priority over LoRa.** The LoRa header (`RadioInterface.h` `PacketHeader`) has no priority. A gateway uplinks
  packets it *heard* (`Router.cpp`, receive path `mqtt->onSend(*p_encrypted, ...)`) with priority unset.
- **Confirmed on the live relay:** only 5 of 237 stored MediumFast packets (2%) carry background priority, though 57 are
  NodeInfo. The relay's `Newer` count was 232 of 237, so today's activity dot lights for nearly any packet.
- **Our client sets no priority** (`MeshPacketCodec.NewPacket`). That no longer matters once `Background` is removed.

### `want_ack` doesn't mark texts

- It does survive the air (header flag `0x08`; the MQTT uplink keeps it), and Android defaults it on for app packets.
- **But on the wire,** all 3 stored broadcast texts had it off; only the 3 traceroutes had it on. Our client never sets
  it.
- So no clear field separates chat from node traffic.

### MQTTnet and flow control

- MQTTnet's server sends QoS 1 messages without waiting for PUBACK (`MqttConnectedClient.SendPacketsLoop`).
- It raises `ClientAcknowledgedPublishPacketAsync` for each acknowledgment.
- It reads but does not enforce the client's Receive Maximum: its CONNACK always says unlimited.
- `TryEnqueueApplicationMessage` returns the packet id.
- MQTTnet's client sends PUBACK after the receive handler returns, or on `AcknowledgeAsync` when `AutoAcknowledge` is
  off.
- Hence the relay holds the window itself (§5), and the client acknowledges after handling (§6).

### "Connected" fires early

`MqttService` raises "connected" before the first `ConnectAsync` subscription completes (§4, connect step 2).

### Measured: MediumFast (default key) on the live relay, 2026-12-10

Method:
- A read-only anonymous session pulled the stored history of `ch:31:MediumFast` with `history.fetch`.
- The *measuring tool* decrypted it with the public default key, as a client would; the relay decrypted nothing.
- The tool lives in the scratchpad and published nothing.
- The store held about **19 h** (since 2026-12-09 08:00 UTC, most likely a relay restart). The gateway is in a poor
  spot, so these are a floor, not typical volumes.
- The figures come from several pulls about an hour apart, while the store grew: 237 packets over 17.2 h (mix, NodeInfo
  coverage, background flags), then 257–258 over 18.7–19 h (`want_ack`, the per-sender walk).

| | Value |
|---|---|
| Packets | about 330 a day, from 41 senders |
| Size on the wire (MQTT 5 publish with relay properties, WebSocket frame) | about **204 B average**, about **65–70 KB a day** |
| Mix | Store and Forward 29%, telemetry 27%, NodeInfo 24%, position 18%, text about 1%, traceroute about 1% |
| Per sender | median 2 packets; 18 senders had just one |

NodeInfo is sparse:
- 22 of the 41 senders sent NodeInfo in 17 h.
- The median interval per node is 2 h, and the longest is 12 h.
- The newest 3 h hold NodeInfo for 27% of those senders; 6 h hold 45%; 12 h hold 82%; 17 h hold 95%.

A per-sender walk (newest first, stopping when a node's NodeInfo and position are both found) would send 247–258 of 258
packets (96–100%), because only 6 of 41 senders had both. So it saves nothing.

## 10. Sequences

### Wake after an hour (before)

```mermaid
sequenceDiagram
    participant UI as Views
    participant H as RelayHistoryService
    participant R as Relay
    Note over H: page alive, _mapLoaded = {LongFast}
    H->>R: reconnect, subscribe
    H->>R: history.summary
    R-->>H: statuses, Newer counts (dots)
    H->>R: re-open the open thread: watch, gap fetch
    R-->>H: that one thread's missed packets
    Note over UI,R: map: already "loaded", fetches nothing; Nodes: nothing; other threads: until opened
```

### Wake after an hour (after)

```mermaid
sequenceDiagram
    participant UI as Views
    participant S as HistorySync
    participant R as Relay
    participant RT as Router
    S->>R: reconnect, subscribe (QoS 0), wait for SUBACK
    S->>R: history.set
    R-->>S: statuses (pushes from now on)
    S->>R: history.stream [connect hole: after lastHeard − 60 s, older saved holes]
    R-->>S: start marker (asOfMs)
    loop newest first, at most 100 unacknowledged
        R-->>RT: packet (QoS 1)
        RT-->>R: PUBACK (lets the next one go)
        RT-->>UI: threads, unread counts, nodes, pins update
    end
    R-->>S: done marker
    Note over S: hole closed; the next saved hole continues in the same stream
```

### Scrolling past the archive while a stream runs (after)

```mermaid
sequenceDiagram
    participant T as Thread
    participant S as HistorySync
    participant R as Relay
    R-->>S: streaming a hole (LongFast...)
    T->>S: scrolled past the oldest kept message (Whiskey, after a reload)
    S->>R: history.stream [Whiskey below oldest kept, then the rest]
    Note over R: switches at the next packet
    R-->>T: older Whiskey messages
    R-->>S: done marker, then the remaining holes continue
```

## 11. Build: waves of atomic packages

The build is split so that most of it can be handed to **Sonnet workers** in parallel, with one **orchestrator**
(Opus, the main session) owning the contract, the merges and the gates.

### How it runs

- **One package = one worker.** A package owns a fixed list of files. It may read anything, but changes only what it
  owns. Two packages in the same wave never own the same file, so their patches never conflict.
- **Isolation:** each worker runs in its own git worktree (`isolation: "worktree"`), since parallel `dotnet build`s in
  one tree fight over `bin/` and `obj/`.
  - Worker worktrees are created from `origin/main` (the remote default branch), not from the branch being built
    (`fixes`) and not from local `main`. So each prompt's first step is `git merge --ff-only <the wave's base commit>`
    in the worker's own worktree (a throwaway branch); `origin/main` is an ancestor of `fixes`, so it always works.
  - Workers **do not commit**. They stage with `git add -A`, so new files show in `git diff --cached`.
  - The orchestrator takes each worker's `git diff`, reviews it, applies it to the main tree with `git apply`, and runs
    the wave gate.
  - Nothing is committed unless the user asks.
- **Contract first.** Wave 0 is done by the orchestrator alone. It puts every shared name, record and seam in place, so
  workers build against fixed signatures instead of guessing each other's.
- **Wave gate** (orchestrator, after merging a wave): `dotnet build RelayMessenger.sln --nologo -v normal` and all
  three unit test projects green. The full browser regression suite (about 40 minutes) is **not** part of a wave gate:
  it runs once, in wave 6. Each wave is committed on `fixes` after its gate; the next wave's prompts fast-forward to
  that commit. A failing package goes back to its worker (`SendMessage`, context kept) with the
  failure. The next wave starts only on a green gate.
- **The regression stack is single.** It uses fixed ports (5000, 1883, 5001, 9333), so only one stack can run at a time.
  Workers in wave 5 run their own script under a shared lock:
  `flock /tmp/claude-1000/relaymessenger-stack.lock -c 'scripts/start-stack.sh && node browser/NN-x.mjs; scripts/stop-stack.sh'`.
  The orchestrator runs `run-all.sh` once at the end.
- **The old protocol stays until wave 4.** Waves 1–3 add the new path next to the old one, so every gate builds and
  passes. Wave 4 deletes the old path in one package.

### Worker brief (prepended to every package prompt)

> You are implementing one package of `docs/history-sync-plan.md` in RelayMessenger. Read the plan's §0 (ground rules,
> binding), the sections your package cites, the root `AGENTS.md` and the AGENTS.md of each project you touch.
> - Change only the files your package owns; read anything. If a change outside them seems needed, stop and report it
>   instead.
> - Do not commit, push or alter git history. Never read `bin/`, `obj/`, `.git/`, `TestResults/` or
>   `wwwroot/_framework/`. Pass `--nologo -v normal` and explicit project paths to `dotnet`.
> - The relay never decrypts and never sends stored packets to radios. Keep `ReplayEndToEndTests.RadioSafety_*` passing.
> - Done means: your acceptance commands pass, and you report (1) the files changed, (2) the public API you added or
>   changed, (3) anything you could not do or had to assume.

### Wave 0: the contract (orchestrator)

**C0. Contract and seams.**
- **Owns:** `RelayMessenger.Shared/RelayProtocol.cs`, `RelayMessenger.Shared/RelayMessages.cs`,
  `RelayMessenger.Shared.UnitTests/RelayContractTests.cs`, the `IMqttService` interface, the `StoredMessage` record,
  and the mechanical updates every caller and test mock needs to keep compiling.
- **Adds:**
  - `RelayProtocol`:
    - `RelayEpochProperty = "relay-epoch-ms"`;
    - `HoleProperty = "relay-hole"`, value `"{stream}:{hole}"` on every streamed packet (§4, progress);
    - `HistoryWindow = 100`;
    - `StreamStallTimeout = 2 min`;
    - `GuardFactor = 3`;
    - `GuardPerRequest = 100`;
    - `HoleOverlapMs = 60_000`;
    - `MaxSyncConversations = 200`.
  - `RelayOps`: `SyncSet = "history.set"` and `Stream = "history.stream"`. `Status` stays.
  - Records:
    - `SyncConversation(Id, Load, FromMs?)`;
    - `HoleSpec(Id, After, Before?, Conversations[])`;
    - `StreamMarker(Stream, Hole?, AsOfMs?, Done, Ended?)`.
  - `StreamEnds`: `replaced`, `stalled`, `stopped`, `bad-request`.
  - `RelayRequest` gains `Sync` (the set; `Conversations` still belongs to the old summary until X1), `Stream` and
    `Holes`. `RelayResponse` gains `Marker`.
  - `HoleTag.Format` and `HoleTag.TryParse` for the `relay-hole` value.
  - Registrations in `RelayJsonContext`, and round-trip tests.
  - Client seam: `MeshDelivery(Topic, Payload, RelayTime?, Replayed, Hole = null, Handled = null)`
    (`Services/MeshDelivery.cs`).
    - `Handled` is a `Func<ValueTask>?`, null for live packets; callers use `MarkHandledAsync()`. Making it idempotent
      is K3's job.
    - `IMqttService.RawMessageReceived` becomes `Action<MeshDelivery>`.
    - `IMqttService` gains `RelayEpochMs`, already read from the CONNACK.
  - `StoredMessage` gains `RelayMs` (nullable).
- **Gate:** full build and all unit tests green, with behaviour unchanged.
- **Done 2026-12-09:** build clean; 38 + 163 + 862 unit tests green.

### Wave 1: foundations (six workers, in parallel)

| Id | Package | Owns | Plan | Acceptance (beyond the gate) |
|---|---|---|---|---|
| R1 | Snapshot store | `Server/History/ConversationStore.cs`, `Server.UnitTests/ConversationStoreTests.cs` | §5 store | Per conversation, an `ImmutableList<StoredPacket>` sorted by relay time; sorted insert; `Volatile` publish; writers-only lock; eviction unchanged. New `Snapshot(ConversationId)` and `StoredCount(ids)`. `Fetch` kept working on top of it until W4. Tests: swapped stamps stay sorted; a snapshot is unchanged by later adds and evictions; parallel writers and readers (no exceptions, every reader sees a sorted list). |
| K1 | Reused cipher | `Client/Services/Mesh/MeshCrypto.cs`, `Client.UnitTests/MeshCryptoTests.cs` | §6 decryption | One CTR cipher per expanded key, `[ThreadStatic]` cache, re-init with `ParametersWithIV(null, nonce)`. Tests: byte-identical to the per-packet cipher over random keys, nonces and lengths, including alternating keys and parallel threads. |
| K2 | Router | `Client/Services/MessageRouterService.cs`, `Client.UnitTests/MessageRouterServiceTests.cs` | §6 router, DMs held | A list per conversation with binary-search insert and trim; in-memory cap raised to the relay's default store size (archive stays 500); `SetStreaming(bool)`: held DMs are not dropped while streaming, cap again after; `MeshDelivery.Handled()` called exactly once after each delivery is handled, including duplicates, drops and exceptions; `RelayMs` filled on stored messages. Tests: 5,000 out-of-order inserts stay sorted, in under a second; more than 500 texts kept in memory; more than 64 held DMs all released when keys arrive; `Handled` called once per delivery. |
| K3 | MQTT service | `Client/Services/MqttService.cs`, `Client.UnitTests/MqttService_*Tests.cs` | §4 connect step 2, §6 acknowledge | "Connected" raised only after the SUBACK; `RelayEpochMs` read from the CONNACK; replayed messages received with `AutoAcknowledge = false`, and their `Handled` calls `AcknowledgeAsync`; `relay-hole` parsed into `MeshDelivery.Hole`. Tests: no "connected" before the subscribe completes (first connect and reconnect); a replayed message is acknowledged only after `Handled`; live messages unaffected. |
| K4 | Hole rules (pure) | new `Client/Services/History/HoleBook.cs`, new `Client.UnitTests/HoleBookTests.cs` | §3, §4 | No I/O, no MQTT. Connect hole with the 60 s overlap and `asOfMs`; epoch clipping and the backwards clock; first run; join (with the read-marker time returned for the caller); leave (drop empty holes); move a hole's top only for its own tagged packets; close on done; ignore other streams' markers; priority order (archive scroll first, then newest top first); serialize and deserialize. Tests for every rule in §4 and every row of §8 that the core decides. |
| K5 | Persistence | `Client/Services/NodeService.cs`, `Client/Services/MessageArchive.cs`, `Client.UnitTests/NodeDatabaseTests.cs`, `Client.UnitTests/SavedMessagesTests.cs` | §6 archive, persistence | `NodeService` saves on the archive's page-hide hook; `RelayMs` saved and loaded; archive trims to 500 newest per conversation even when the router holds more. Tests: page-hide triggers a node save; `RelayMs` round-trips. |

**Wave 1 done 2026-12-09.** Build clean; 38 + 170 + 968 unit tests green. Merge-time fixes by the orchestrator:
- `Program.cs`: `NodeService.FlushAsync` registered on the archive's page-hide hook (`AddPageHideFlush`).
- The router subscribes to the region before connecting, so "connected" (now after the SUBACK) covers the live
  subscription. `MqttService.SubscribeAsync` only records a topic while disconnected.
- `ChatMessage.RelayMs` (K2) flows into `StoredMessage.RelayMs` (K5) on save and back on load.
- One saved-messages test now expects all 510 in memory and the newest 500 on disk.

Open from wave 1: a partial regression run (stopped at 21-reconnect) failed **RC.4** ("coming back abandons an old
hanging attempt and connects": the app stayed in Connecting). Likely K3's "connected after the SUBACK" change. Fixed
in wave 2 (K3b), re-checked in wave 6.

Interfaces wave 2 builds on:
- `ConversationStore.Snapshot(id)` and `StoredCount(ids)`.
- `MessageRouterService.SetStreaming(bool)`; `MeshDelivery.Handled` called once per delivery.
- `MessageArchive.AddPageHideFlush(Func<Task>)`.
- `HoleBook` (`Services/History/HoleBook.cs`): `Connect`, `Heard`, `Join`, `Leave`, `BuildStream`, `Stop`,
  `OnMarker`, `OnPacketHandled`, `HasHole`, `ToJson` / `RestoreJson`. A handled packet at relay time t sets its hole's
  top to t − 1 (tops are inclusive, times unique). A first-run `Connect` returns the read-marker time and the
  conversations joined.

### Wave 2 (two workers, in parallel)

| Id | Package | Owns | Needs | Acceptance |
|---|---|---|---|---|
| R2 | Stream engine | new `Server/History/HistoryStreamer.cs`, new `Server.UnitTests/HistoryStreamerTests.cs` | R1 | One stream per session, behind an `ISessionSink` (enqueue returns the packet id; an acknowledgment callback). It walks the holes in the order given and merges snapshots newest first with a heap, each conversation from its own `fromMs`. Markers carry stream and hole ids, and every packet carries `relay-hole`. The engine also owns: the 100-packet window counted down by packet id; replacement at the next packet; the stall timeout; the per-connection guard, signalled to the caller. Tests use a fake sink and a fake clock: order across conversations; window never exceeded; replacement; stall; guard tripping and not tripping (many switches on a small store). |
| K6 | `HistorySync` service | new `Client/Services/History/HistorySync.cs`, new `Client.UnitTests/HistorySyncTests.cs`, `Client/Program.cs` (registration) | C0, K2, K3, K4, K5 | It wraps the `HoleBook`: `history.set` and `history.stream` on every connect; set updates on switch, channel and DM changes; pauses while the page is hidden; switches `SetStreaming` on the router; read marker on join (`ConversationService`); saves `history_sync` in the archive's flush. It exposes `IsStreaming`, `LastError`, `HasHole(conversation)` and `StreamBelow(conversation, relayMs)`. Tests with a mocked `IMqttService`: the connect sequence, reconnect resume, epoch change, a join while streaming, markers from an old stream ignored. |

**Wave 2 done 2026-12-10** (R2, K6), plus:
- **RC.4 was not wave 1.** This machine's (WSL) wall clock steps back about 2.5 s every ~32 s, so `MqttService`
  judged a hanging attempt's age (and a link's silence) wrong. Ages now take the longer of wall clock and
  `Environment.TickCount64` (K3b). `21-reconnect` and 01–04 pass.
- `IMqttService.ReplayHandled` (orchestrator): raised once per handled history delivery, just before its PUBACK;
  `HistorySync` moves the hole's top on it.
- `HistorySync` retries transient failures (timeout, not-connected, busy, stalled) after 5 s, 15 s, 30 s, then every
  60 s while connected; refusals wait for the next connect or Retry.
- **Stack lock tip:** a build under `flock` leaves `VBCSCompiler` and MSBuild nodes holding the lock's descriptor. Run
  `UseSharedCompilation=false MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 flock ...`.

### Wave 3 (three workers, in parallel)

| Id | Package | Owns | Needs | Acceptance |
|---|---|---|---|---|
| R3 | Relay ops and wiring | `Server/History/RelayRequestHandler.cs`, `Server/History/HistoryWiring.cs`, `Server.UnitTests/ReplayEndToEndTests.cs`, `Server.UnitTests/LeaseAndApprovalTests.cs` | R2 | `history.set` (statuses, DMs added for proven identities, at most 200), `history.status` pushes on keep, lease, request and purge changes only, `history.stream` through `HistoryStreamer`, `ClientAcknowledgedPublishPacketAsync` wired to the window, `relay-epoch-ms` in the CONNACK, the guard disconnecting with 0x97 and a warning. New tests `RadioSafety_StreamNeverReachesDevices` and "a device's set and stream are dropped"; all existing `RadioSafety_*` still pass. |
| V1 | Thread and list views | `Client/Views/ConversationsView.razor` (+ `.css`), `Client.UnitTests/HistoryUiTests.cs` | K6 | No fetch on open; scroll anchoring when older messages land above; "Loading earlier messages…" while `HasHole`; unread counts instead of activity dots; scrolling past the oldest kept message calls `StreamBelow`. |
| V2 | Map and Connection | `Client/Views/MapView.razor`, `Client/Views/ConnectionView.razor` (+ `.css`), `Client.UnitTests/MapPinsTests.cs` | K6 | `MapView` loses `LoadMapHistoryAsync` and its notice. The Connection tab gets a sync row: "Up to date", "Loading history…", or "Couldn't load history. Retry". |

**Wave 3 done 2026-12-10** (V1 + V2, R3). Review changes: `history.set` skips invalid entries
instead of refusing the set, and a stream hole ignores conversations not in the loaded set (an emptied hole is answered
empty), so one stale DM id cannot cut a device off; streaming below the archive only for a thread at the 500 cap.
Leftovers for X1/D1: `.app-sync*` CSS in `app.css`, `HistoryNotice.ErrorText`/`Describe` if unused, the client
AGENTS "Sync UI" and thread bullets, regression checks for `map-loading`, `map-history-error` and the banner.

### Wave 4 (two workers, in parallel)

| Id | Package | Owns | Acceptance |
|---|---|---|---|
| X1 | Remove the old path | `Client/Services/RelayHistoryService.cs`, `RelayHistoryServiceTests.cs`, `Shared/MeshEnvelope.cs`, `Shared/RelayMessages.cs`, `Shared/RelayProtocol.cs`, `ConversationStore.cs` (`Fetch`, `Background`), `RelayRequestHandler.cs` (old ops), and every caller left | Everything in §5 "Removed" and §6 "Shrinks" is gone. `rg` finds no `history.fetch`, `history.summary`, `history.watch`, `Newer`, `IsBackground` or `history_seen` outside `docs/`. The gate is green. Runs alone among code packages; D1 is docs only. |
| D1 | Docs | `docs/architecture.md`, `docs/history-plan.md`, `docs/history-switch-plan.md`, `Client/AGENTS.md`, `Server/AGENTS.md`, `Shared/AGENTS.md`, `RegressionTests/AGENTS.md` | As listed in the old step 8, below: what's replaced is marked, the current behaviour is described, and the server's pacing paragraph is rewritten. Written against the merged waves 0–3 and the X1 report. |

**Wave 4 done 2026-12-10** (X1; D1 is this docs pass). Key facts:
- `history.summary`, `history.fetch`, `history.watch`, paging, the `Newer` count and `NewestMs`, `StoredPacket.Background`,
  `MeshEnvelope.IsBackground` and the client's `OpenAsync`, `WatchAsync`, `LoadEarlierAsync`, `LoadMapAsync`,
  `HasActivity`, seen times (`history_seen`) and `DirectConversationsFound` are gone.
- `RelayRequest.Sync` is kept (the set); the old `Conversations` field went with the summary.
- The radio-safety test was renamed `RadioSafety_DeviceNeverReceivesFetchedHistory` →
  `RadioSafety_DeviceNeverReceivesStreamedHistory`; `RadioSafety_StreamNeverReachesDevices` and
  `RadioSafety_DeviceSetAndStreamAreDropped` are new.
- `RelayHistoryService` keeps access, leases, access requests, admin and the load switch. Statuses are absorbed by
  `HistorySync` from `history.set` answers, `history.status` pushes and the status that lease, keep and access answers
  carry; the settings pages read them there (no watch).
- Left over for the regression helpers (wave 5): checks for the old UI (`map-loading`, `map-history-error`, the banner,
  the activity dot, "Load earlier") no longer apply.

### Wave 5: regression (helpers first, then in parallel)

- **G0, the helpers** (one worker, first). Owns `browser/lib.mjs`. It replaces `openHistory`, `historyState`,
  `pillCloud`, `keepHistory` and the rest with helpers for the new UI, adds a `longTasks(p)` recorder
  (`PerformanceObserver('longtask')`) and a CPU-throttle helper, and reports the new helper API.
- **Then in parallel** (each owns its scripts and its own rows in `REGRESSION.md`; the orchestrator merges the rows):

| Id | Owns | Checks |
|---|---|---|
| G1 | `22-history-switch.mjs` | Rewrite: switches, `fromMs`, joins arriving read |
| G2 | `21-reconnect.mjs`, `04-reload.mjs` | Rewrite: a wake streams only the missed time, newest first; a page closed mid-stream resumes, with nodes and holes agreeing |
| G3 | `12-saved-messages.mjs` | Rewrite: more than 500 streamed texts in memory and counted; scrolling past the archive reorders the stream |
| G4 | `11-map.mjs`, `19-map-channels.mjs`, `08-map-chat.mjs` | Rewrite: no map fetch, MC.14 and the "Loading history" banner gone, pins arrive through the stream |
| G5 | new `25-history-sync.mjs` | New: a NodeInfo sent while the tab was closed reaches Nodes; a first DM from a stranger arrives; DMs older than their sender's NodeInfo are all shown; a live message arrives promptly during a large hole; the guard (many switches never trip it; a re-streaming client gets 0x97, reconnects and resumes) |
| G6 | new `26-responsiveness.mjs` | New: about 5,000 packets at 4× throttling, no long task over about 100 ms, tab switch and scroll within about 200 ms; plus a baseline against today's map fetch, measured **before wave 4** on a checkout of the old code |

G6's baseline needs the old code, so it runs in a worktree of the commit before the rework. That makes it independent
of every wave: it can be taken at any time, even during wave 1.

**Wave 5 done 2026-12-10** except G6. The scripts found, and these commits fixed:
- **A stranger's first DM never streamed** (HS.S2, HS.S3): the relay named added DMs but left them out of the loaded set.
- **A channel joined while its packets had been heard live stayed empty until a reload** (HS.15c, HS.15e): the router
  counted packets it could not decrypt as seen.
- **Texts lost below the archive** (SM.34, SM.38): the archive trimmed by the message's own time, the stream asked by
  relay time. Both use relay time now, and an interrupted "stream below" resumes.
- **A large stream never finished on a slow device** (HS.S4b): the conversation list filtered every message once per
  conversation on each refresh. It now reads the router's own lists (`MessagesIn`).
- **Threads draw their newest 500 messages** and 500 more each time the top is reached, since memory now holds up to
  50,000 per conversation.

**After wave 5: more saved messages.** The limit went from 500 to 5,000 per conversation, with 10,000 in all. Storage is
not the constraint (a few hundred bytes each); start-up is, since every saved message is read before connecting. Release
build, time until the list shows: empty 3.8 s, 500 texts 4.8 s, 5,000 6.3 s, 10,000 7.4–8.0 s at 6x CPU throttling (an
old phone); 2.3, 2.9, 4.0 and 4.9 s at 4x. Read in one piece, 25,000 froze the page for 5 s, so the store is read in
pages of 500. The archive notes which conversations it trimmed, and only those ask the relay below what they kept.

**G6 done 2026-12-10** (`26-responsiveness.mjs`, at 4x CPU throttling). It found two freezes that grew with the number of nodes,
on any busy mesh and not only while history streams:
- **Saving the node database** wrote every node as JSON, then again for the interop call, every 2 s: 600 ms for 150 nodes
  in a Debug build, 190 ms in Release, and up to 1.3 s with more channels. Now only changed nodes are written, in 10 ms
  slices, and localStorage is called directly.
- **The Nodes tab** drew every node on each refresh. It now draws 50, and 50 more each time its end comes into view.

Measured after, Release build, 5,000 packets and 150 nodes: streamed in 15-16 s; taps answered within 186 ms, scrolls 43 ms,
longest freeze 130-191 ms (mostly the Nodes tab's first drawing, over the 100 ms target). With 1,500 nodes and 8,000 packets:
195, 64 and 198 ms. The planned comparison with the old code's map fetch was not made.

**Code review 2026-12-10** (14 findings, all fixed). The ones that changed the design: conversations added while not
connected join at the next connect; leaving with the last open hole stops the relay; a stall is retried by itself; holes are
merged over 16 and a request never exceeds 16 KB; an open top that waited ends where live packets took over; held DMs are
saved; a storage failure streams again; the guard counts conversations that left.

### Wave 6: deployment and the full run (orchestrator)

- `run-all.sh` on the merged tree; failures go back to the owning G worker.
- Deployment (only with the user's go-ahead):
  - Cloudflare rate limiting on the WebSocket upgrade (connections per IP).
  - The radio port (1883) stays closed; if it is ever forwarded, host firewall limits for it.
  - The client is released through `scripts/release-client.sh`; the server builds on the server.

### Shape

```mermaid
flowchart LR
    C0[C0 contract] --> R1 & K1 & K2 & K3 & K4 & K5
    R1 --> R2 --> R3
    K2 & K3 & K4 & K5 --> K6
    K6 --> V1 & V2
    R3 & V1 & V2 & K1 --> X1
    X1 --> D1
    X1 --> G0 --> G1 & G2 & G3 & G4 & G5 & G6
    G1 & G2 & G3 & G4 & G5 & G6 --> W6[full run, deploy]
```

- **Width:** 6, 2, 3, 2, then 6 workers. The orchestrator stays on the critical path: C0, the merges, and each gate.
- **Why the orchestrator keeps C0, X1's review and the merges:** these are the places where a wrong guess spreads to
  every other package. Everything a worker does is local to the files it owns and checked by its own tests.
- **If a worker reports a needed change outside its files:** the orchestrator makes it (or adds it to C0's seams) and
  re-briefs, rather than letting two workers touch one file.

### Old step list (what the packages cover)

1. Relay: R1, R2, R3, X1 (server side).
2. Client foundations: C0 (seams), K1, K2, K3, K5.
3. `HistorySync`: K4, K6.
4. Views: V1, V2, X1 (`RelayHistoryService`).
5. Archive `RelayMs`: C0 (field), K2 (filled), K5 (saved).
6. Regression: G0–G6.
7. Deployment: wave 6.
8. Docs: D1. It covers:
   - `architecture.md`;
   - `history-plan.md`: §2 Loading and Missed activity, and §5.6 ("Map fetches stop after 2,000"), marked replaced;
   - `history-switch-plan.md`: "What loading off does", Implementation §2 and the "only sessions watching it" limit,
     marked replaced;
   - the AGENTS files (including the server's pacing paragraph);
   - REGRESSION (rows merged from G1–G6).

## 12. Decisions

| Decision | Status |
|---|---|
| Unread counts replace activity dots (loading on); with loading off, no dot | Confirmed 2026-12-10 |
| History streams on every connect, whatever tab is open; "connected" fires only after subscribing | Confirmed 2026-12-10 |
| Every stored packet of loaded conversations, once, newest first, holes filled to completion; no client-side window or budget | Confirmed 2026-12-10 |
| Older data waits by order, not by timers | Confirmed 2026-12-10 |
| One continuous stream per session; QoS 0 live, QoS 1 history; paced by a 100-packet acknowledgment window | Confirmed 2026-12-10 |
| No rate caps or global budgets on the relay | Confirmed 2026-12-10 |
| Snapshot reads (`ImmutableList` per conversation), lock for writers only | Confirmed 2026-12-10 |
| Connections per IP belong to the firewall (Cloudflare for the WebSocket, the host for 1883 if exposed) | Confirmed 2026-12-10 |
| Reused BouncyCastle cipher; no WebCrypto interop, no AOT | Confirmed 2026-12-10 |
| The client acknowledges history after the router handles it | From review, 2026-12-10 |
| Sorted insert in the store (out-of-order races are rare, but the fix is free) | From review, 2026-12-10 |
| Hole conversation lists fixed at creation; markers carry stream and hole ids | From review, 2026-12-10 |
| Raise the router's in-memory cap | Confirmed 2026-12-10 |
| Keep 5,000 messages per conversation and 10,000 in all on disk (was 500 per conversation); the limits come from start-up time on an old phone and regression 27 guards them | Confirmed 2026-12-10, measured |
| Read marker set when a conversation joins, so old history arrives read | Confirmed 2026-12-10 |
| Per-connection guard: 3 × the set's stored size + 100 per stream request; on exceeding, disconnect with 0x97 and log (a reconnect, not a ban) | Confirmed 2026-12-10 |
| Streamed packets tagged `relay-hole`, so progress never depends on marker and packet timing | Confirmed 2026-12-09 |
| Build in waves: orchestrator owns the contract, merges and gates; Sonnet workers own disjoint files in worktrees, no commits | Confirmed 2026-12-09 |

### Considered and rejected

| Idea | Why not |
|---|---|
| Coverage ledger with view-driven demands | More state than holes; views would still drive fetching |
| A time window (24 h) | Bounds the wrong thing; misses names; data is cheap (§9) |
| A packet budget per conversation | An arbitrary cut; holes make it unnecessary |
| "Background only" fetches | `priority` isn't carried over LoRa (§9) |
| `want_ack` as a "message" hint | Texts don't set it; and no heuristics that could hide packets |
| A per-sender NodeInfo/position walk | Sends 96–100% of packets anyway (§9) |
| Chat history only on scroll | Saves the relay nothing: the same packets are needed for nodes |
| Exponentially slower fills further back | Same bytes in the end; only delays accuracy, and relies on clients to cooperate |
| A sender roster op | More relay work for little gain |
| Fixed per-session and global budgets | Arbitrary numbers that depend on hardware |
| One round-robin lane | Leaves a powerful host's cores idle |
| An adaptive limit driven by the relay's health | More machinery than needed once reads take no lock |
| Pages with one request in flight, adaptive page sizes | A stream with an acknowledgment window does the same with MQTT's own mechanism and no round trip per page |
| Pacing by polling the session queue | Cloudflare's and the kernel's buffers make it meaningless |
| Served-range tracking, dropping clients on overlap | Would drop honest clients (re-added channels, lost answers); no longer needed |
| A per-session rate cap and burst | The window already paces every link; within-connection abuse is bounded by the store-relative guard instead, with no hardware-dependent number |
| Per-IP limits in the relay | The relay sees only Cloudflare's addresses; the firewall owns this |
| Linked-list fetches under the store lock | Slow deep seeks under the lock live publishes need |
| A copy-on-write array per conversation | About 160 KB per live packet on the large object heap |
| WebCrypto interop, AOT | Measured: no gain over the reused cipher (§6) |
