# A DM's history leaves the server once both sides have it

> Since [conversation-modes-plan.md](conversation-modes-plan.md) (built 2026-12-23): a message's history is stored by an admin's approval, not by leases.

Status: **built** 2026-12-21 on a work branch, part of v0.2. Channels are not part of it (user, 2026-12-21).

| Part | For | What it is |
|---|---|---|
| 1. Goal | everyone | what is being built and why, in short |
| 2. Spec | everyone | the contract. A worker builds exactly this and decides nothing in it |
| 3. Run book | whoever runs it | phases and gates |
| 4. Lanes | one worker each | what a worker owns, does and proves |
| 5. Record | the user | what was decided, what is my choice, what is left open |

## 1. Goal

Today a kept DM's packets stay on the server until its last keeper leaves, the store is full, or the store restarts. After
this change they stay only until every web app that reads the DM has them.

- Each **reader** of a DM holds a **cursor**: a relay time that says "this key has everything of this DM up to here".
- The server deletes a DM's packets up to the **lowest cursor** of its readers.
- A radio cannot read history, so it is never a reader: a DM with a radio is cleared by the web app's cursor alone.
- Cursors live where the packets live (the store, or Relay Services' memory without one). Nothing is written to disk and
  nothing has to be kept in step between two processes.

Channels keep today's rules. No key, no text and nothing new about a message reaches a server: a cursor is a conversation
id and a time.

## 2. Spec

Frozen once the user has confirmed section 5 "My choices". Until then a worker still builds exactly this.

### 2.1 Words

- **Bucket**: where History files packets (`ConversationId`). A DM has two: its key-pair bucket (`dm:{keyLo}:{keyHi}`) and
  the node-pair bucket of its two node numbers (`ConversationId.NodeBucket`), which holds what a radio or an unproven
  session sent.
- **Reader** of a bucket: a public identity key (base64, as `HistoryCaller.Key`) that has a cursor on it.
- **Cursor**: a relay time (Unix ms) per reader per bucket. It never goes back.
- **Sender** of a packet: the public key of the proven web session that sent it (`StoredPacket.SenderKey`, the relay's
  `relay-key`), or none (a radio, an unproven session).
- A reader **waits for** a packet when the packet is above its cursor and the reader is not its sender. A web app never
  receives its own packets back (it subscribes with no-local), so its cursor never passes its own last packet; it saved
  that packet before sending it.
- **Newest**: the highest relay time the repository has ever stored, remembered apart from the packets.

### 2.2 The rule (inside the repository)

The rule is the repository's, so the memory repository and the store behave the same and one set of contract tests
covers both.

1. Cursors are kept per bucket, apart from the packets: a bucket with no packets left keeps its cursors. They have the
   packets' lifetime (a restart of whatever holds the packets empties both).
2. **Setting a cursor** (`bucket`, `key`, `upToMs`): the value used is `min(upToMs, newest)`; the key's cursor becomes
   `max(its cursor, that value)` (a new reader starts from 0, so a move to 0 only makes the key a reader). Then every
   packet of the bucket that no reader waits for is deleted, its sender's own included: a sole reader's own packets go at
   its next move, whatever its cursor. One call carries one key and a list of moves; the answer is how many packets went
   in all.
3. **Adding a packet with readers**: each named key that is not yet a reader of the packet's bucket becomes one with
   cursor 0, whether or not the packet was a duplicate. Nothing is deleted by an add.
4. Because a cursor is capped at newest and every later packet is stamped above newest
   (`HistoryIngest.NextStampAsync`), a later packet is waited for by every reader but its sender.
5. `GetNewestRelayTimeAsync` answers newest as defined above, so deleting the newest packet does not let a stamp be used
   twice after a restart of Relay Services.
6. A deleted packet's `(bucket, from, id)` is free again: a later copy is stored as new.
7. Purging a bucket drops its cursors with its packets; purging everything drops all cursors. Eviction at `MaxPackets`
   does not touch cursors.
8. Usage and pages are unchanged (usage lists buckets that hold packets).
9. The repository never decides who may set a cursor: History's service does.

### 2.3 Code contract (Phase 0, then frozen)

`RelayMessenger.Shared/Services`:

- `ServicesRoutes.HistoryCursors = Base + "/history/cursors"`: POST `HistoryCursorsRequest` (`Proven`) → 204, no body.
- `public sealed record HistoryCursor([Required, MaxLength(KeyedConversationId.MaxLength)] string Conversation, long UpToMs);`
- `public sealed record HistoryCursorsRequest([Required, MaxLength(ServicesLimits.MaxConversations)] HistoryCursor[] Cursors);`
- Both records are added to the `ServicesJson` context (the Release build is trimmed).

`RelayMessenger.Server.Services.History.Storage/IHistoryRepository` (lane S owns it and both of its implementations):

- `Task<bool> AddAsync(StoredPacket packet, IReadOnlyList<string>? readers = null, CancellationToken ct = default);`
- `public sealed record CursorMove(ConversationId Bucket, long UpToMs);`
- `Task<int> SetCursorsAsync(string key, IReadOnlyList<CursorMove> moves, CancellationToken ct = default);`
- `StoredPacket` gains `string? SenderKey = null`, and the store's `StorePacket` with it.
- The store gets one call per new method, as it has for the others (`StoreHistoryRoutes`, `StoreWire.cs`).

### 2.4 Relay Services (History)

`POST /history/cursors`, policy `Proven`, `IHistoryService.SetCursorsAsync(caller, request)`:

| Case | Answer |
|---|---|
| History off, or before its first CONNACK | 503 `not-ready` (as `page`) |
| No list, more than `MaxConversations` entries, an entry that does not parse, an entry that is not a DM, `UpToMs` below 0 | 400 `bad-request`, nothing applied |
| The caller is not a member of an entry (`IMembership`: not one of the DM's two keys) | 403 `forbidden`, nothing applied |
| The DM is not stored | that entry is skipped |
| The store does not answer | 503 `not-ready` |

For every remaining entry the service moves the caller's cursor on the DM's key-pair bucket and on its node-pair bucket,
all in one repository call. The answer is 204 with no body: the count of what was deleted stays on the server. No hub
nudge, and no key or id is logged.

`sync` makes the caller a reader: after the statuses are worked out, the caller's cursor is moved to 0 on both buckets
of every stored DM that names its key (one repository call; a store that does not answer is 503 `not-ready`, as for the
epoch). A device that shows up for the first time is therefore a reader before it can ask for a page, and a returning
reader's cursor is untouched.

Ingest (`HistoryIngest`): every packet from a proven web session carries its `relay-key` as its sender. A stored `web/`
message (`text`, `mode`, `ack`, `react`) is added with its topic's two keys as readers. Every other packet is added with
none. Reason: the relay refuses radios on `web/`, so a message there can only
be meant for a web app; the proof arrives with the message it protects, also right after a restart.

Unchanged: `status`, `page`, leases, keeps, the purge when the last keeper leaves, the admin overview, `TidyAsync`.

### 2.5 The web app

**What a device has.** `HoleBook.HaveUpTo(conversation)`, pure: null while nothing was heard; else the lowest `FromMs` of
the holes that name the conversation; with no such hole, `LastHeardMs`.

**Heard means handled.** Today `HistorySync` moves `LastHeardMs` when a live `msh/` packet arrives. It must move when the
router has finished handling a live packet, `msh/` or `web/`: the router's one inbound queue
(`MessageRouterService.PumpAsync`) reports each live delivery that carries a relay time after `ProcessAsync`, in arrival
order, and `HistorySync` feeds `HoleBook.Heard` from that instead of from `IMqttService.RawMessageReceived`. Both lanes
share one MQTT connection, so the order holds. A later `LastHeardMs` only makes the next connect hole longer.

**When cursors are sent.** Only from `HistorySync.SaveAsync`, in this order: read the book; flush the message archive
(`MessageArchive.FlushAsync`, through a delegate as `saveHeld` is); save the held DMs; save the book; then post the
cursors computed from the book as it was read. Never before the save, and never again in a page load once the archive
reported lost messages (`OnSavedMessagesLost`).

- Sent for every DM of the last sync answer with `Stored` true, each with `HaveUpTo` of its id; an entry is left out while
  its value is null, or not above what was last sent successfully. At most `MaxConversations` per call.
- After every successful sync the app forgets what it sent, so the next save sends every stored DM's cursor again (the
  store may have restarted).
- A failed post is not retried by itself: the next save sends it.
- A DM whose load switch is off here has no hole, so it reports `LastHeardMs`: this device asks for nothing older.
- Channels are never sent.
- Between two syncs a DM's cursor is sent again only after a packet of that DM was handled (`DmCursors`): other traffic moves
  `LastHeardMs` too, but says nothing new about the DM. So what this app sent to a radio stays on the server until that DM's
  next packet or the next sync.

The call goes through `IRelayServicesClient.SendAsync`, as sync, page and status do; a 204 is a success.

**Wording.** A DM's History section says what the server now does. Channels keep today's texts. The texts live in
`Services/HistoryNotice` (unit-tested) and `Shared/HistoryControls.razor`, which learn whether the conversation is a DM.

| Where | Today | For a DM |
|---|---|---|
| Status line, this key keeps it | "Stored" | "Held until delivered" |
| Status line, the other key keeps it | "Stored · by another user" | "Held until delivered · by the other person" |
| Keeper note, this key keeps it | "You keep this history on the server" | "The server holds messages for offline users" |
| Keeper note, not kept | "Ask the server to store this history" | "Ask the server to hold messages for offline users" |
| Info line (`KeepWarning`) | "Only this conversation's members can download its history from the server. Messages stay encrypted, but the server sees who sent them and when." | "The server holds a message only until every app in this conversation has saved it. Only the two of you can download it; it stays encrypted, but the server sees who sent it and when." |
| Stop-keeping confirm (`ReleasePrompt`) | "If no one else keeps it, the history is deleted." | "If the other person does not keep it either, messages still waiting on the server are deleted." |

"Every app in this conversation" also holds for a DM with a radio, where it means this app alone.

Connection → Relay Services → History (`WhoCanReadSummary`) gains one sentence: "A direct message is deleted from the
server once every app in it has saved it." Nothing else on screen changes.

### 2.6 Must never break

- Radio safety, the no-key guards and members-only, as root `AGENTS.md` lists them. The new endpoint deletes; it hands
  out nothing and publishes nothing. `NoContract_CarriesAKey` must pass with the new records, and
  `NothingSent_CarriesAPrivateKeyOrPsk` must see the new call.
- A reader's unread packets: nothing above a reader's cursor is ever deleted by a cursor.
- History stays best effort: a cursor call that fails changes nothing for chat.

### 2.7 Known limits (accepted)

- **One cursor per key.** A second device with the same pasted key misses what the first one's cursor cleared.
- **The device is the only copy.** After clearing, scrolling past the device's archive, a page load after lost saved
  messages, and a fresh browser with the same key get nothing for that DM.
- **Not shown up yet.** A web app that has no cursor on a DM and was not named by a `web/` message holds nothing back:
  what was sent to it on `msh/` (Direct off) before it first shows up leaves at the sender's next sync or cursor, as its
  sender is then the DM's only reader.
- **A store restart** empties packets and cursors together.
- **A reader that never returns** holds its DM's packets as today (until the keeper leaves or the store is full).
- Cursors of a bucket whose purge the store missed, and which holds no packets, stay until the store restarts. They are
  a few bytes and delete nothing: later packets are stamped above them.

## 3. Run book

Mechanics as `docs/no-server-keys-plan.md` §3.1, §3.3 and §3.4 (models, the worker brief, accepting a lane), with
work branches cut from the key-free build's commit. Local commits on those branches need the user's yes again; nothing is
pushed, and the result is left staged on the release branch. The work is small enough for one session to run the lanes in order
instead of fanning out.

```
Phase 0  contract (2.3, Shared only)     alone
Phase 1  S  C  G                          in parallel, or S then C then G
Phase 2  merge, H
Phase 3  D, full regression run, dead-path sweep, hand over
```

Baseline (2026-12-21, before this work): 0 warnings; unit tests 2,702 (Client 1,854, Relay 231, Push 121, Shared 145, History 140,
Store 66, Common 67, Services 43, Access 35); regression 831 passed, 0 failed.

Gates: Phase 0 leaves `Shared` and `Shared.UnitTests` green and everything that references `Shared` compiling. A lane is
accepted on its own build and tests, run by whoever accepts it. Phase 3 ends with every test project against the
baseline and the full regression run.

## 4. Lanes

| Lane | Phase | Owns |
|---|---|---|
| S server | 1 | `RelayMessenger.Server.Services.History/**`, `...History.Storage/**`, `...History.UnitTests/**`, `RelayMessenger.Server.Store/**`, `...Store.UnitTests/**` |
| C client | 1 | `RelayMessenger.Client/**`, `RelayMessenger.Client.UnitTests/**` |
| G regression | 1 | `RelayMessenger.RegressionTests/**` |
| H host | 2 | `RelayMessenger.Server.Services/**`, `RelayMessenger.Server.Services.UnitTests/**` |
| D docs | 3 | every `AGENTS.md`, `docs/**` but this page |

### Lane S: History, its storage and the store

Build 2.2 in `MemoryHistoryRepository`, the remote repository and the store's endpoints; 2.4 in `HistoryService`,
`HistoryController` and `HistoryIngest`.

Tests, each failing without its rule:
- Contract (`HistoryRepositoryContract`, both implementations): deletion up to the lowest cursor; one reader clears alone;
  a reader named by a packet holds deletion back until its own cursor moves; a cursor never goes back; a cursor is capped
  at newest and a later packet is never deleted by an old cursor; newest survives deletion; an emptied bucket keeps its
  cursors; purge drops them; eviction leaves them; a deleted packet may be stored again.
- Service and controller: each row of the table in 2.4; both buckets of a DM get the cursor; a channel id is refused; the
  `Proven` policy; the answer has no body. After a `sync`, what is stored for a DM that names the caller is held until
  the caller's own cursor moves, and a returning reader's cursor is where it was.
- Ingest: a `web/` message names both keys, an `msh/` packet names none.

### Lane C: the web app

Build 2.5 in `HoleBook`, `HistorySync`, `MessageRouterService` (the live-handled report), `RelayServicesClient` and the
wiring. Tests: `HaveUpTo` (nothing heard, lowest hole, no hole); a live packet counts only once handled, `web/` included;
cursors go out after the flush and the save, in that order; none after lost saved messages; every stored DM again after
a sync; never a channel; a failed post goes with the next save. Each DM text of 2.5 "Wording", and that a channel still
shows today's.
`FakeRelayServices` records the call so the guard sees it.

### Lane G: the regression run

A new script and checklist section (ids `DK`: `DC` is script 45's), observed through the admin's storage numbers:
- two web apps, both online: a DM text is gone from the server shortly after both have it;
- one offline: the texts stay while only the sender's cursor moved, arrive when the other returns, then go;
- a web app and a fake radio: the web app's cursor alone clears both buckets;
- a fresh browser with one side's key gets nothing of a cleared DM.

Existing checks that read a DM from the server a second time change with this rule; `DD.7` (a fresh browser with Bob's
key) is one. So do checks that read a DM's History texts (2.5 "Wording"). Find them by running, and change a check only
where what it proves changed.

### Lane H: the composed host (Phase 2)

End to end with a real relay: a DM between two web apps is cleared only when both have it; a DM with a radio is cleared
by the web app alone; with a store, Relay Services restarts and the cursors are still there. The radio-safety and no-key
guards still pass.

### Lane D: docs (Phase 3)

History, store, client and shared `AGENTS.md`, `docs/architecture.md`, `docs/relay-services-plan.md` (History),
`docs/store-plan.md`, `docs/history-sync-plan.md`, the root `AGENTS.md` where it describes History, and this page's
status.

## 5. Record

### Decided (user, 2026-12-21)

- History leaves the server once all parties have it. DMs only; channels are dropped for now.
- One cursor per key, not per device.
- A cursor moves when the device has saved the messages, not when the user has seen them.
- A DM with a radio needs only the web app's cursor.
- A web app the server has not seen holds nothing back until it shows up, and gets nothing from before.
- Cursors live with the packets, in the store when there is one. No disk state. A store restart resets both.
- A `web/` message makes both keys of its DM readers at once (proposed by me; "that makes sense").
- The cursor call answers nothing (204).
- A sender is never waited for on its own packets (2.1, 2.2): chosen by the user after the regression lane found that a
  web app never receives its own packets back, so a sender's cursor stayed below its own last message until it heard
  anything later. History records the sending key with each packet for it.
- The DM's History section is reworded as in 2.5 "Wording" (my table; the user changed the not-kept note to "... for
  offline users", and I matched the kept note to it).
- Choices 2 to 7 below: shown to the user one by one, no change asked.

### My choices (to confirm)

1. The names in 2.3.
2. 400 for a channel or a malformed entry, 403 for a non-member, a DM that is not stored is skipped.
3. A reader named by a `web/` message starts at cursor 0.
4. A cursor is capped at the newest relay time ever stored.
5. "Heard" moves from arrival to handled, for `msh/` and `web/` alike.
6. Cursors are posted only after the archive flush and the book save, and not again after lost saved messages.
7. A DM whose load switch is off on a device reports the head.
8. `sync` makes the caller a reader of every stored DM that names its key (changed 2026-12-21 from "the app saves at once
   on connect": the server version does not depend on the app's timing or on a second request).
9. The sentence added to Connection → Relay Services → History, and "every app in this conversation" in the info line.

### Checked in the code (2026-12-21)

- The store is `MemoryHistoryRepository` behind one endpoint per repository method; Relay Services uses the same class
  without a store.
- A bucket with no packets is removed from the repository's map, so cursors need their own.
- `GetNewestRelayTimeAsync` is computed from the stored packets today.
- An approved user adds a lease without an admin (`LeasesController`, policy `Approved`); a DM is stored only by leases.
- The web app has one MQTT connection for `msh/` and `web/` and one ordered inbound queue.
- `HistorySync` moves `LastHeardMs` on arrival of live `msh/` packets only; the archive writes 400 ms after a change, the
  book 2 s after one.
- An identity's private key can be pasted into a second device (`ImportPrivateKeyAsync`); the Services token carries the
  key and node number only.

### Built (2026-12-21)

- Unit tests 2,767 (was 2,702), 0 warnings: Client 1,868, Relay 231, Push 121, Shared 145, History 154, Store 100,
  Common 67, Services 46, Access 35. Each new server rule and three of the web app's fail their tests when removed.
- Full regression run: 840 passed, 2 failed. DK.10 assumed Bob's own keep of LongFast while an earlier script had the
  admin keep it (the check now accepts either channel note); LS.21b (location share, untouched here) missed its share
  once. Both passed on a fresh stack with 01-03, 49 and 51 (89 passed, 0 failed).
- Not checked: a Release build in a browser beyond what `31-release` covers; real radios.

### What changes for a user

- A kept DM no longer has a server copy of what both sides already have, and its History section says so (2.5
  "Wording").
- A second device with the same key, a wiped browser, or a very long thread scrolled past what the device kept no longer
  gets old DM messages back from the server.

### Release (after the user's go-ahead)

Part of the order of the no-server-keys release: relay, then the store (its restart empties history, as planned for that release), then Relay Services, then
the web app. This part changes the store, Relay Services and the web app; the relay is unchanged by it.

### Later, not in this plan

- Channels: a duration on the keep (default 30 days) was discussed and dropped for now.
- The same age limit as a backstop for a DM whose reader never returns.
- Whether a channel should need an admin even for an approved user.
