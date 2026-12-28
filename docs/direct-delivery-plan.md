# Direct messages between web apps

> **Replaced in part by [conversation-modes-plan.md](conversation-modes-plan.md)** (built 2026-12-23): topics (§5.3), Groups (§5), how a message's mode is chosen and what is shown in either (§4.3), the `mode` notice, and sizes (200 bytes).

Status: built. Decided 2026-12-16.

This page describes the first build. Later work changed a few parts, each marked where it stands: the status line, the composer, the kind `ack`
and the service filters. What that work does is in [dm-confirmation-plan.md](dm-confirmation-plan.md).
The no-server-keys change changed how History, Push and the hub name and serve a DM (by the two public keys, to its two members only; no key is on a server): [no-server-keys-plan.md](no-server-keys-plan.md). Each part is marked where it stands.

## Goal

A direct message (DM) between two web apps reaches only those two people's web apps. Today the relay hands every DM to every
subscriber: all web clients and every gateway radio. Nobody else can read it, but everybody sees who wrote to whom and when,
and a radio that knows both nodes may transmit it over LoRa for nothing.

Channels are out of scope: a channel has no single recipient.

## Decisions

- **One switch per DM: Direct, on or off.** Off is Broadcast, today's behaviour: a Meshtastic packet on `msh/`.
- **Direct leaves Meshtastic.** It has its own topics, `web/`, and its own message format. Radios cannot subscribe there.
- **While a conversation is Direct, only `web/` counts.** A direct text that arrives on `msh/` is ignored: not shown, not
  acknowledged, and nothing in the app says so. Channels, positions and node info of that person are not part of the
  conversation and work as before.
- **Between two web apps the switch is on by itself.** A DM is Direct from the moment the other person is first seen on the
  web app. Nothing that arrives turns it off: no message and no other device.
- **Off belongs to the user, and stays.** Turning the switch off holds on that device, whatever arrives, until the user
  turns it on again. It can be done at any time, also before the first message.
- **With someone never seen on the web app the switch is off and locked.** There is nothing to choose with a radio.
- **A text that crosses modes is dropped.** One side sends Broadcast, the other is Direct: the text is not shown and
  nothing sends it again by itself.
- **The other side is told.** Turning Direct on, and ignoring a text, sends the other web app a sealed notice. It shows
  that app that this person uses the web app, and marks the ignored text there as not received. Its sender can send it
  again.
- **A link or QR code starts a DM as Direct.** It carries a person's key and name, so the first message is already
  Direct and nothing has to be heard first.
- **A first message from someone new is a request.** The user approves or denies it. One request per sender shows at a
  time. A DM started from a link needs no approval, on either side. There is no block list yet.
- **`web/` never reaches a radio, so what is there for radios does not apply to it**: the 200-byte text and the care
  with answers to stored packets.
- **The publish budget is a person's pace, on `web/` too**: one a second, burst 3, as on `msh/`.
- **No delivery receipts at first.** A Direct text is sent once the relay has it, as a Broadcast DM is today. Receipts
  are shelved (below). A later build adds them: [dm-confirmation-plan.md](dm-confirmation-plan.md).
- **A Direct message never falls back to Broadcast.** If the recipient is offline it arrives with history sync when the
  conversation is kept, and is lost when it is not (as any live-only message today).
- **The icon is on the status line of your own messages**: the cloud stays, and the mode's mark stands in it where the
  check is today. Received messages carry none, and the DM
  header shows no mode (its lock goes). The current mode is on the DM's settings page. (Later it moves off the status line, into the text
  field: see On your own messages and Composer below.)

## Topics

> Replaced: [conversation-modes-plan.md](conversation-modes-plan.md) §5.3 (`web/1/{scope}/{kind}/{address}/{from}`).

`web/1/{kind}/{to}/{from}`: `to` and `from` are whole X25519 public keys, 64 lower-case hex digits.

| Kind | Carries | History keeps it | Push alerts |
|---|---|---|---|
| `text` | a message | yes | yes |
| `mode` | "this conversation is Direct", with the ids of ignored texts (at most 50) | yes | no |
| `ack` | at first nothing; later "these texts of yours are here", with the ids (at most 50) ([dm-confirmation-plan.md](dm-confirmation-plan.md)) | later | no |

The topic is the address, so no MQTT property marks a message, and the relay needs no per-receiver filter. Whole keys, never
node numbers: a node number is a CRC-32 of the key, and a second key with the same number can be made.

## Relay

`TopicAcl` gains `web/`, for these sessions only:

| Session | Publish | Subscribe, exactly these filters |
|---|---|---|
| web, key proven | `web/1/{kind}/{other}/{own key}` | `web/1/+/{own key}/+` (to me), `web/1/+/+/{own key}` (from my other devices) |
| web, not proven | nothing | nothing |
| service account | nothing, as now | `web/1/text/#`, `web/1/mode/#`; later also `web/1/ack/#` |
| radio | nothing | nothing |

- A publish must match the form above exactly, with a known kind (`text`, `mode`, `ack`), `to` different from `from`, and at most 16 KB. Otherwise it
  is refused (`NotAuthorized`). A refused subscription closes the connection, as today.
- `RelayStamp` stamps these topics as it stamps envelopes: `relay-time-ms`, `relay-src: web-proven`, `relay-key`.
- **`web/` has its own publish budget**: one a second, burst 3 (`RateLimit:WebDirect`), the same numbers as `msh/`
  (`RateLimit:Web`) and counted apart from it, so a Direct text and a mesh packet never wait for each other, and either
  budget can change later without the other (groups). Over it:
  as today (dropped, `QuotaExceeded`, disconnected). The CONNACK names it
  (`web-rate-interval-ms`, `web-rate-burst`). `appsettings.schema.json` changes with the option.
- The QoS rule, "never retained" and the repeat check apply unchanged. (The repeat check is gone since 2026-12-28.)
- **A web session is never told "no matching subscribers".** MQTT answers a publish that nobody received with that reason,
  which would tell any sender whether the recipient's app is online. The relay changes it to plain success in the PUBACK
  (`InterceptingOutboundPacketAsync`). The app treats both as "sent" already.
- **CONNACK** of a web session: `web-dm` = `1` when its key is proven, else `0`. A failed proof does not refuse the
  connection, so without this the app could not know. The app subscribes to `web/` only after `1`: the relay would close an
  unproven session on that subscription.

The relay decrypts nothing and keeps no new state. Only a holder of the same proven key can take over a session, so a
resumed session never gives someone else these subscriptions (`IsHeldByAnotherAsync`).

## Who can reach a Direct topic

The topic's name is no secret: it is two public keys. The name is not the lock. The lock is that a session subscribes only
where its own proven key stands, and proving a key takes its private key.

Another client cannot:

- **subscribe to it**: a filter with someone else's key, a wildcard in a key's place, `#` and `$SYS/#` are refused and close
  the connection; `$share/…` is refused by MQTTnet itself;
- **find it**: MQTT has no request that lists topics or subscribers, and nothing is retained;
- **take over a member's session**: only the same proven key may, as today;
- **read or forge a message**, even if one were handed over by mistake: it is sealed between the two keys.

What a client could still learn:

| What | Stopped by |
|---|---|
| Whether someone's app is online, from "no matching subscribers" | the relay never sends that reason to a web session (above) |
| When someone's app is open, from a `mode` | the app sends one only in a conversation the user started or approved; a `mode` from any other key is dropped |

Nothing answers a stranger's `text`: it is a request, and no `mode` goes out while it waits. So a stranger does not learn
that the app received it.

The relay and Relay Services see both keys, the kind, the time and the size of every Direct message. The relay must: it
delivers by these keys. Services does as today.

**Considered, not taken: a topic name that only the two can compute** (from their shared secret). The relay could then not
check who subscribes, so the name would be the only lock, and it would stand in every subscription the relay handles.
History and Push could not tell whose message it is, and a first message would have nowhere to arrive.

## Message format

The payload, the same for every kind:

`version (1 byte, = 1) ‖ id (u32, little endian) ‖ nonce (13, random) ‖ ciphertext ‖ tag (16)`

- **Key**: X25519 between the two identity keys, then HKDF-SHA256 with the label `relaymessenger/web-dm/v1`.
- **Cipher**: AES-256-CCM. Associated data: the topic ‖ version ‖ id, so a message cannot be moved to another conversation,
  turned around or given another id.
- BouncyCastle only, the same pieces as the rest of the app's crypto. Both can open it, which is how the sender's other devices show it. As
  with DMs today there is no forward secrecy.
- **Opening it proves that one of the two made it, not which one**: both hold the same key. Which one is the topic's `from`,
  and the relay lets a session publish only under its own proven key. So the other person cannot send anything as you without
  the relay's help.
- **Inside**: JSON. The rule "protobuf only" is about mesh data on `msh/` and stays.

| Kind | Content |
|---|---|
| `text` | `text` (up to 2,000 bytes; `msh/` stays at 200), `sentMs`, `name` (the sender's long name), `invite` (optional, the token of a link), `replyId` (optional, the message it answers, as Meshtastic's `reply_id`; docs/reactions-plan.md), `position` (optional, a shared location: `latitudeI`, `longitudeI`, `precisionBits` 1-32, `time` Unix seconds; left out when absent; docs/location-share-plan.md) |
| `mode` | `ignored` (ids, may be empty, at most 50) |
| `ack` (later) | `ids` (at most 50) |

Unknown fields are ignored. A payload with an unknown version, and a kind the app does not handle (`ack` at first, the only one), is
dropped. 16 KB holds a 2,000-byte text however JSON
escapes it (six bytes for one at worst). The id is in the clear because History and Push
use it to recognise a repeat, as they do a packet id. It stays 32 bits, so messages keep their `(From, PacketId)` key in the
app and in the store.

The topic and the format live in `RelayMessenger.Shared` (`WebTopic`, `WebMessage`); Services uses only the topic and the id.

## Client

**A DM is Direct when the other person has been seen on the web app and the user has not turned it off.** Nothing else
decides it, also for a new DM.

**State.**

- With the node (`NodeService`): `WebSinceMs`, the relay time at which the other person was first seen on the web app: the
  earliest it knows. History brings older messages last; an earlier time changes nothing that is already shown. It does
  not expire. It belongs to the key on record: when that key changes, it is cleared.
- Per own node and DM peer, in localStorage behind one service: `Off` (the user turned Direct off) and `OnSinceMs` (when
  the user last turned it on). No entry: not off. Deleting the conversation deletes its entry. The entry also holds
  whether the DM is a request still waiting, and the token of a link opened for that person (both below).
- `SinceMs`, from when the DM is Direct, is the later of `WebSinceMs` and `OnSinceMs`.

Names: `Direct` already means "direct message" in the code (`StoredMessage.Direct`, `DirectPeers()`), so this is
`DeliveryMode`. "Request" already means an access request (`AccessRequest`), so the one below is a `MessageRequest`.

**The other person is "seen on the web app"** once this app has

- heard a packet from their node live with `relay-src: web-proven` and a `relay-key` equal to the key on record, or
- got a Direct message in the conversation with that key (from them, or to them from the user's other device), live or
  from history, or
- opened their link (below).

The app does not read `relay-src` today: `MqttService` passes it on and `NodeService` saves the time of the first one.

**Receiving.** `web/` has its own handler beside `MessageRouterService.HandleRawAsync`; nothing from it enters the mesh
decoder. A message that does not open is dropped.

| Arrives (live or from history) | Not seen on the web app: Broadcast | Direct | Off by the user: Broadcast |
|---|---|---|---|
| `text` on `web/` | show; now seen, so Direct | show | show |
| `mode` on `web/` | now seen, so Direct; marks (below) | marks (below) | marks (below) |
| direct text on `msh/`, newer than `SinceMs` | show, as today | ignore; from the peer: answer with `mode` | show |
| direct text on `msh/`, at or before `SinceMs` | show, as today | show (from before it was Direct) | show |

"Newer" is by relay time. The packet that first shows the other person on the web app is itself at `SinceMs`: when that is
a `msh/` text from their web app it is shown, and their next one would be ignored and reported. No row leads from Direct to
off, and none leads out of off: only the switch does.

"Ignore" also holds for the user's own Broadcast texts from another device.

A conversation the user turned off still shows the Direct messages it gets. It sends Broadcast and ignores nothing. An app
that is Direct drops what it sends and reports it.

A `mode` from a key the app has no approved conversation with is dropped.

**The user's other devices** are the same person: their private key, copied (Settings, Security) into the app in another
browser or on another phone. Not the other person in the DM. One browser runs one tab, so without a copied key there is no
other device and this paragraph does nothing.

- They get everything this key sends (`web/1/+/+/{own key}`), so each shows the whole conversation.
- The switch is not passed on: each device has its own.
- An id that another device already reported as ignored (`mode`) is not sent a second time. A `mode` from an own device
  marks nothing: it lists the other person's texts.

**What the app sends by itself.**

- **Answering an ignored text**: only once it decrypts with the peer's key, so a forged packet causes nothing. Its id goes
  out in a `mode` at once. Ids that come in while one is waiting go in the same `mode`, up to 50 each. A text from history
  is reported too, unless it is more than 7 days old. A radio never gets this answer.
- **Marking**: each text in `ignored` that this app sent to that peer as Broadcast is marked "Not received", saved with
  the message. Nothing is sent by itself. The user's Resend sends it in the conversation's mode, in the same bubble, with
  a new id (the store would drop the old one as a repeat), and the old id is deleted on this device (`MessageTombstones`),
  so history does not bring the dropped copy back.
- **Radio safety**: a packet from history may cause a publish on `web/`, never on `msh/`. `web/` has its own publish
  method, which takes no `msh/` topic.

**Considered, not taken: sending a dropped text again by itself.** Each copy would have to name the one it replaces, and
every device of both people would have to hide that one, whichever arrives first. A text that crosses modes is dropped
instead.

**The user turns the switch** on the DM's settings page.

- **On**, possible only when the other person has been seen on the web app: `Off` is cleared, `OnSinceMs` becomes the
  relay's current time (`RelayNowUtc`), and an empty `mode` goes out, so the other app knows at once.
- **Off**: `Off` is set. Nothing is sent, and nobody else's setting changes.

A DM that becomes Direct by itself sends nothing for it, with one exception: when a direct text from the other person on
`msh/` is what showed them on the web app, an empty `mode` goes out, so their next text is already Direct.

**Sending** a Direct text goes through the outbound queue as today: the same bytes on a retry (only the user sends it again since
2026-12-28), "sent" on the PUBACK. `web/`
publishes have their own lane there, paced by the `web/` budget, so they do not wait behind `msh/` packets. In that lane
a text goes before a `mode`: the app's own answers never hold up what the user wrote. It sends no
NodeInfo first, because nothing reaches the mesh. It fails, with a readable status and no fallback, without `web-dm` = `1` or
without the peer's key. Resend repeats the same bytes while the conversation's mode is still the message's; otherwise it makes
a new message in the current mode. A text over 200 bytes cannot go out as Broadcast: the status dialog says so.

**Connecting.**

- The two `web/` filters are made from the key this connection proved, at every connect. They are not kept with the other
  subscriptions (`MqttService` applies those again on every connect): after a change of key the old key's filter would
  close each new connection.
- With `web-dm` = `0` the app connects again, up to 3 times at its usual backoff, to have its key proven. After that it
  stays connected, `msh/` works, and the DM settings page says that Direct does not. Every later connect tries anyway.

**First contact.** The sender's key is in the topic, proven to the relay and proven again by opening the message. So a first
Direct message opens at once: nothing waits for a key, and no node info is asked for on a channel (which today shows the pair
to everyone). It arrives as a request (below). With no key on record, the app records this one when the user approves, and
uses the sealed `name` until a NodeInfo brings another. A key on record that differs from the topic's is shown as today's key
mismatch, and the message is dropped.

**Requests.** A direct text from someone this device has no conversation with is a request, Direct or Broadcast alike.

- **No request is needed** when the user wrote to that person first (from this or another of their devices), opened their
  link, or already has the conversation; nor when the text carries this device's link token (below). Every DM that exists
  at the update counts as approved.
- **A request is** a DM conversation marked as waiting, kept with the switch's state. It is listed with the other DMs, unread
  as any new message. One per sender: more texts from that sender go into the same request, which keeps the newest
  20. At most 50 requests wait; a newer one takes the oldest one's place.
- **While it waits nothing is answered**: no `mode`, and the table above does not apply. A Broadcast text still
  gets the mesh acknowledgment a radio expects, as today.
- **Approve**: it is a DM as any other. The key is recorded if none was, and a Direct text it holds counts from then:
  the person is seen on the web app from the earliest one. Everything it holds is shown, and an empty `mode` goes out when the DM is Direct and holds
  Broadcast texts. The table applies to what arrives from then on.
- **Deny**: the request and its texts are deleted, as deleting a conversation does. Nothing is sent. There is no block
  list: the next text from that sender is a new request.
- Per device, as the switch is.

**Link and QR code.** `https://<host>/#dm=<payload>&t=<token>`. The payload is a Meshtastic `SharedContact` (node number, public key,
long and short name; in the Meshtastic NuGet), base64url, as in the Meshtastic apps' contact links. It is in the fragment,
as a channel invite is, so it never reaches the web host.

- **Sharing**: Settings, User has "Share my contact": the QR code (`QrSvg`), the link, Copy and Share, as the channel share
  dialog.
- **Opening**: `Index.razor` takes it out of the address as it does a channel invite, and "Join link" reads a pasted one.
  The app checks that the node number is the key's, records the key and the names when it has none, sets `WebSinceMs` to
  now when it has none and opens the DM. Nothing is sent until the user writes; the first text is Direct. A link over
  2,048 characters is refused, as a channel link is.
- A contact link in a message opens in place, as a channel invite does (`MessageText`): a new tab would take the node.
- A key that differs from the one on record is refused, as a key mismatch. The user's own link does nothing.
- The person who shared the link learns of the other with that first Direct text (the table's first row).
- **The token lets that first text in without a request.** It is 16 random bytes, made with the first "Share my contact"
  and saved on the device with the identity. The app that opened the link puts it in its texts to that person (`invite`,
  inside the seal) until the first text comes back, and keeps it with the switch's state until then. A first
  text whose token is this device's is approved at once.
  Anyone who holds the link has the token. "New link" makes another one, and the old link then gives a request. Another
  device of the same person has its own token, so there the first text is a request.
- A link names a key, so whoever made it decides who the user writes to. A link with a key that is only on a radio gives
  a DM whose texts arrive nowhere, and nothing says so; the switch is there to turn Direct off.
- A Meshtastic contact link is not read at first.

## Relay Services

**History** also subscribes to `web/1/text/#` and `web/1/mode/#` (and, later, `web/1/ack/#`). A message is filed under the DM's conversation id
(now the key pair of the topic, `dm:{keyLo}:{keyHi}`; at first the two node numbers), so what is kept, leases and paging do not change. `StoredPacket`, the
store's wire record and `HistoryPacket` already hold the topic, so **the store does not change**, and the contract gains
one field (`nextBeforeMs`, below).

**A page gives a `web/` packet only to a token whose key is in its topic.** (Now every page is served to members only, by the DM's two keys, so a colliding key never passes; a DM's page reads its key-pair bucket and its node-pair bucket, which holds what radios sent.)

**Packets left out must not stop the device.** Today it goes on from the last packet a page gave, and stops at a page that
is empty with more to come, for every conversation of that sync (`HistorySync.ReadHoleAsync`). So the page's answer gains `nextBeforeMs`: where the next page starts, counted over
what History read (Now nothing is left out after the read any more, and it is the oldest relay time given, minus 1). The device goes on from there, also after an empty page, and moves the hole's top
there. History still reads the store once per request. It does not read on by itself: a token that may have none of a
conversation's `web/` packets would make each request walk all of it, and Services limits no requests.

`History:MaxPackets` (50,000) counts packets and bounds their bytes at 1 KB for each. A mesh packet is about 300 bytes, a
`web/` packet up to 16 KB.

**Push** also subscribes to `web/1/text/#` and alerts only the subscription whose key is `to`, under today's rules for a
DM: the DM is kept, the subscription takes direct messages and has not muted the sender, and a trusted node's number
alerts only from its bound key. Push knows neither the mode nor requests:

- an ignored `msh/` text can still raise an alert, and sent again it raises a second one;
- a request's text raises an alert as any DM text does. Opening it shows the request.

Services still never publishes.

## UI

Mocks of the first build (later work changed the status line and the composer): [messages](images/direct-delivery/mock-messages-1.png), [a dropped text](images/direct-delivery/mock-messages-2.png),
[the DM settings page](images/direct-delivery/mock-settings.png),
[a request and the contact link](images/direct-delivery/mock-requests-and-contact.png).

**On your own messages.** (This changed later: the status line has the icon of its status again, and how a DM went is in the dialog.
See [dm-confirmation-plan.md](dm-confirmation-plan.md).) The status line inside the bubble (`conv-status-btn`) says the status in words. In a DM, once the
relay has the message, its icon says how it went instead of repeating the status:

| Message in a DM | Icon | Words |
|---|---|---|
| Direct | filled cloud with two arrows (new) | "Relayed, not confirmed by recipient" (today's) |
| Broadcast | filled cloud with the broadcast mark (new) | "Relayed, not confirmed by recipient" (today's) |
| Broadcast, dropped by the other app | `bi-exclamation-circle-fill` (today's failed) | "Not received" |
| Waiting or sending, either mode | `bi-cloud-arrow-up` (today's) | "Sending..." (today's) |
| Failed, either mode | `bi-exclamation-circle-fill` (today's) | Direct: "Failed to deliver"; Broadcast: today's |

- `SendStatusText` gains the mode. The icon gets an accessible name and `title`, "Sent Direct" or "Sent as Broadcast", and
  the status dialog says the same in words.
- (Later the plain icons came back, `ModeIcon`.) **The two cloud icons are drawn for the app**, as one component (`ModeCloud`): the icon font has no cloud with these
  marks, and its arrows and broadcast glyphs are too thin to read inside a cloud at this size. Each is the font's
  filled cloud (the outline of `bi-cloud-check-fill`) with the mark cut out in bold, as the check is: two arrows for
  Direct, a dot between two pairs of arcs for Broadcast, as in `bi-broadcast`. A cloud means the relay has the message; what is in it says how it
  went. Failures keep today's icon, which has no cloud.
- **"Not received" can be sent again**, as a failed message can. The status dialog says why: "{name}'s app uses Direct and
  dropped this message." and, while the user's own switch is off, "Turn Direct on to reach their app."
- **A text sent again changes in place**: the failed icon first, then the cloud with the arrows once it went out as Direct.
- **Received messages show no icon**: they have no status line. Both kinds arrive in one conversation only while the user has
  Direct off, or in a request.
- Channels keep the cloud with the check and their words. Grouping (`ThreadGroups`) does not change.
- `data-testid="conv-status"` gains `data-mode`.

DMs only, with or without Relay Services. `ChatMessage` and `StoredMessage` gain the mode; a saved message without one is
Broadcast.

**Composer.** (This changed later: the placeholder is "Type a message" and the mode's icon stands in the settings pill.) The placeholder said at first how the next message goes: "Type a message (Direct)" or "Type a message (Broadcast)". The
length limit follows the mode.

**DM settings page** (`DirectSettings.razor`): a "Delivery" section above History, shown with or without Relay Services. One
row with one switch (the app's `pref-switch`), saved at once: nothing reaches the mesh by changing it.

- **The two icons of the status line stand on either side of the switch**: the Broadcast cloud on the off side,
  the Direct cloud on the on side. The one in use is green (`--accent`), the other grey (`--text-2`), as the app's
  history cloud and bell. So the page shows which icon the next message will get.
- **Under the row, the current mode with its icon (green) and what it means**:
  - on: Direct icon, "Direct: web app to web app. Radios are left out." The radio note shows whenever the switch is on: the
    app cannot tell whether a key is also on a radio.
  - off: Broadcast icon, "Broadcast: everyone on this server, radios included."
  - off and locked: Broadcast icon, "Broadcast: {name} has not been seen on the web app."
- The switch is `role="switch"` with the name "Direct delivery". The icons are decoration there; the words carry the
  meaning.

When Direct cannot work on this connection (the relay could not confirm this app's key), a line says so. The switch still
works, so the user can turn Direct off.

**Settings, User**: a "Share my contact" row opens the dialog with the QR code, the link, Copy, Share and "New link". Its
text: "Whoever opens this link or scans this code can write to you without a request. The first message is Direct."

**Requests.** The conversation list does not change: a request is a card under "Direct messages", unread as any new DM,
and its unread texts count in the Conversations badge as any DM's do. The user decides after opening it. The thread shows its texts; in the
composer's place a line says "{name} is not in your conversations yet." The thread header has two pills on the right,
"Deny" and "Approve" (green), at the bottom where the text field will be (until 2026-12-23 in place of the settings pill).

**DM header**: the lock ("Encrypted (PKI)") goes; the key mismatch warning that shares its place stays. The settings pill's
label gains the mode. The conversation list's cards do not change.

## Tests

- **Relay**: `RadioSafety_AWebTopic_NeverReachesARadio` (a radio subscribed to all it may have gets nothing; its `web/` subscription and
  publish are refused); a message reaches only the recipient, the sender's other devices and service accounts; an unproven
  session, another key and a key with the same node number can neither subscribe to nor publish for someone; every malformed
  topic, wildcard filter and oversized payload is refused; a repeat is acknowledged once and not passed on; a publish to a
  key that is offline is acknowledged as one to a key that is online; the CONNACK says `1` or `0`; `web/` publishes count
  against their own budget and `msh/` publishes against theirs. The existing `RadioSafety_*` tests stay as they are.
- **Shared**: seal and open both ways; a changed topic, id, version or byte does not open; a low-order key is refused.
- **Client**: every cell of the receiving table; a DM becomes Direct when the other person is first seen on the web app (a
  live `web-proven` packet with the key on record, or a Direct message), and not by a packet with another key; nothing that
  arrives turns Direct off: no Broadcast text, no old message, no other device, no reload; off by the user, set before any
  message or later, holds against a Direct text, a `mode`, a web app seen for the first time, another device and a reload,
  and ends only when the user turns it on; a conversation that is off shows a Direct text and marks a reported one;
  turning it off publishes nothing, turning it on sends one `mode`; a `msh/` text that shows the other person on the web
  app sends one empty `mode`; the switch is locked for someone never seen on the web app; a packet that does not decrypt
  causes no answer; a `mode` carries at most 50 ids; a text waiting in the `web/` lane goes out before a waiting `mode`;
  an `ack` that arrives causes nothing (later it marks the text delivered); a reported text is marked "Not received" and nothing is
  published for it; Resend sends it Direct in the same bubble, and the dropped copy from history does not come back; a
  `mode` from a key without a conversation causes nothing; a second device has its own switch and does not repeat
  a `mode`; a first text from someone new, Direct or Broadcast, makes one request, an unread card under "Direct messages"; more
  texts from them join it and it keeps 20; the 51st request takes the oldest one's place; a waiting request publishes
  nothing; Approve makes it a DM; Deny deletes it and the next text is a new
  request; no request when the user wrote first, opened the link or already has the conversation, or when the text
  carries this device's token; an old or wrong token gives a request; a text to someone whose link was opened carries the token until a
  text comes back; "New link" makes another token; approving a request with a Direct text makes the DM Direct; a request
  is still there after a reload; a packet
  from history publishes nothing on `msh/`; a Direct send without `web-dm` = `1` publishes
  nothing; with `web-dm` = `0` the app connects again, three times at most; after a change of key the old key's filter is
  not subscribed; a change of the key on record clears `WebSinceMs`; an empty page with `nextBeforeMs` is followed and the
  sync ends; first contact opens and asks for nothing; a contact link in a message opens in place; a link
  records key and names, makes the DM Direct and publishes nothing; a link whose key differs from the one on record, or
  whose node number is not the key's, is refused; each row of the status table shows its icon and words; a text sent
  again goes from the failed icon to the Direct cloud in place; a received message shows no icon; a channel message keeps the
  cloud.
- **Services**: both kinds are stored and paged through the unchanged store; a colliding key gets no `web/` packet; a page
  behind 500 packets the token may not have says where to go on, with one read of the store; Push alerts only the
  recipient's key, and not for a sender it muted or a trusted node's number under another key;
  `ServicesNeverPublish_*` still passes.
- **Regression run** (new rows in `REGRESSION.md`): two web clients, a fake radio and a third web client: the DM becomes
  Direct on both sides by itself once they have heard each other, and the radio's and third client's received counts do
  not move; a DM started from a link is Direct from its first message, needs no approval on either side, and those counts
  do not move at all; the third client's text to a user is a request there, a DM after Approve, and gone after Deny; the
  conversation syncs on a fresh device with the icons on the user's own messages; a fake radio's DM into it is not shown;
  after one user turns Direct off the radio's DM is shown there, that user's texts reach the radio, are not shown in the
  other web app and say "Not received", and the switch stays off; such a text arrives once after the switch is on again
  and Resend; turned off before the first message, it stays off when the other side writes Direct; a DM with a node only
  ever seen as a radio has the switch locked; the settings page shows the icon the next message gets, and the radio note
  only while the switch is on.

## Consequences

- **Existing DMs between web apps become Direct by themselves**, on each device, when it first hears the other person's web
  app. Nobody has to switch anything.
- **A person who writes from a radio is not seen** in a Direct conversation, and the web user is not told. The radio gets no
  acknowledgment and shows its message as not delivered. The web user turns Direct off for that DM, and it stays off.
- **One key on a radio and in the web app**: once that web app was seen, the person's DMs are Direct and their radio gets
  none of them, until the people who write to them turn Direct off. Accepted; the note under the switch says so.
- **Direct off on one side: the other app drops that side's texts.** It is still Direct, so it ignores each Broadcast
  text and reports it. The sender sees "Not received"; radios still get the text, and everyone saw the pair. To talk
  between the two web apps, both leave Direct on or both turn it off.
- **A dropped text is lost when its sender never gets the report**: it went offline first and the conversation is not
  kept. Its bubble stays at "Relayed, not confirmed by recipient" (later a Direct text that reached the other app is marked delivered).
- **A device that loads the conversation from history shows the Broadcast texts in it, also ones that were dropped at the
  time**: it reads newest first, so it does not know yet from when the DM was Direct. A dropped text that was sent again
  then shows twice, as it does on another device of the sender that showed the first copy. Not tracked (history is best
  effort).
- **Anyone whose key the relay proved can write Direct to any key it knows**, a stranger too: one text a second, as
  today, of 2,000 bytes where today it is 200. The app shows one request per sender and keeps 20 texts of it, but
  it still receives the rest and drops them: there is no block list, and the relay keeps none.
- **The switch is per device**, and deleting the conversation forgets it.
- **Someone who has the web app but has sent nothing yet is not "seen on the web app".** The DM becomes Direct with their
  first live packet: a message, a position or their node info.
- **A first text can go out as Broadcast**: one sent by an app that has not seen the other on the web app yet. An app that
  has not seen the sender either shows it and answers with a `mode`. An app that has drops it and reports it. Others saw
  that pair once. A DM started from a link has none of this.
- **A Direct text that arrives nowhere looks like one that arrived.** The sender sees that the relay has it, as with a
  Broadcast DM today, and nothing more: not when the recipient is offline with a DM that is not kept, has only a radio
  now, still runs the build before Direct messages, or has not approved the request.
- **A Broadcast text is acknowledged on the mesh as today**, whoever sent it, a stranger too.
- **A request can raise a push alert**, when its sender keeps the DM: Push alerts a first DM today and does not know
  requests. The sender can be muted only once the request is approved.
- **A denied sender can ask again**: their next text is a new request. Nobody is told of a denial.
- **A radio's first DM is a request too, and the radio cannot know.** It gets its acknowledgment as today, so it shows
  the message as delivered while the request waits, and after a denial.
- **A request waits on one device.** Approving on one device does not approve on another, until the user writes there or
  from there.
- **Direct to someone whose key is now only on a radio** arrives nowhere.
- **An app whose key the relay could not prove has no Direct messages** until it reconnects proven. The settings page says so.
- **Relay Services still sees who writes to whom**, as now. Other web clients and radios do not.

## Groups (next, not built yet)

> Replaced: a Direct channel, [conversation-modes-plan.md](conversation-modes-plan.md) §5.

A group is a Direct conversation with several people. **Recommended: every message goes to each member's own inbox, sealed
for that member, exactly as a Direct text.** There is no group topic and no group key.

- **A group is** a random id, a name and the list of its members' keys. Only members hold it; it travels sealed.
- **Sending**: one copy per member, on `web/1/gtext/{member}/{own key}`, all with the same id and the group's id inside
  the seal. A member's app shows it only when the sender, proven by the seal, is on its list for that group.
- **Inviting**, from the settings page of a DM or a group: the inviter sends the new list to every member and to the
  newcomer (kind `group`). Inviting someone into a DM makes a new group of three. The DM stays as it is, and the newcomer
  cannot read what was written before: it was never sealed for them.
- **Leaving and removing**: a `group` message; the others stop sending to that key. Nothing is re-keyed. Two changes made at
  once are merged: everyone invited, minus everyone who left or was removed.
- **A group is always Direct.** It has no Broadcast mode and no radio members.

Why this one:

- The relay hands each copy only to the key it is addressed to, as for a DM. Nobody can subscribe to a group, and there is
  nothing to look up.
- The relay, History and Push need the two new kinds and nothing else: every copy is a message between two keys.
- Every message proves its sender, and a removed member can read nothing new from the moment the others know.

What it costs:

- **One publish per member per message.** At this budget (one a second, burst 3) a text to nine people takes
  about six seconds. Groups need a larger `web/`
  budget, or a budget counted per message and not per copy. To decide when groups are planned, with the limit on members.
- **One stored copy per member** in History.
- **History and Push go by pairs.** A group message is kept between two members when their DM is kept, and its alert says
  who wrote, not in which group. A "keep" and a "mute" per group need the group's id outside the seal, where Services
  can read it. To decide when groups are planned.

**Not taken: one shared topic and key per group** (a web-only channel). One publish per message at any size, but the relay
could not check who subscribes, removing someone means a new key for everyone left, and any member can pass the key on. It
is the better trade only for groups much larger than ten.

This build already fits this: the kind is in the topic and the relay refuses kinds it does not know (so the relay is released
first again), sealed content ignores unknown fields, and a person's devices already get every kind their key sends.

## Delivery receipts (shelved at first, built later)

Built later as [dm-confirmation-plan.md](dm-confirmation-plan.md) says, together with confirmations from radios. What follows
is the sketch from the first build; where it differs, that page is right.

The recipient's app would confirm each Direct text, so its sender sees "Delivered" in place of "sent".

- **Kind `ack`**, content `ids`: sent at once for each `text`, up to 50 ids of one conversation in one message; for a
  text from history too, unless it is more than 7 days old; not for a request that waits. Not kept by History (later it is),
  so one sent while the sender is offline is lost.
- **Status**: Direct and confirmed "Delivered"; Direct and not confirmed "Sent, not received yet", which is then also
  what a text shows that arrived nowhere.
- **What it costs**: one publish for nearly every text received (most of what the app would send by itself), a status
  saved with each message, another device's confirmations to follow, and whoever the user writes with sees roughly when
  their app was open.

The relay accepts the kind already and the first apps drop it, so receipts could come as a release of the web app alone. (They came with
History keeping the kind, so that build released the relay and Relay Services first.)

## Order of work

Who builds which part, and the checks before it is done: [direct-delivery-build.md](direct-delivery-build.md).

1. Shared: `WebTopic`, `WebMessage` (format and crypto), the `web-dm` name; tests.
2. Relay: the ACL, the stamp, the size limit, the `web/` budget, the PUBACK reason, the CONNACK properties; tests.
3. History and Push: the new topics, the key checks, the page's `nextBeforeMs`; tests.
4. Client: the connection (filters, `web-dm`, the `web/` lane), state, receive, send, `mode`, marking, first
   contact, requests, the link and its token; tests.
5. Client UI: status line icons, status texts, composer, settings section, "Share my contact", the request thread; tests.
6. Regression rows, then the full regression run.
7. Docs: `architecture.md`, `login-flow.md`, the root and area `AGENTS.md` files (`msh/` only, "a DM key is learned only from
   NodeInfo", "the web client never republishes or answers [stored packets]": it answers on `web/`, never on `msh/`; the
   new `RadioSafety_*` test in the root list), `relay-services-plan.md` and `history-sync-plan.md` (the page's
   `nextBeforeMs`), and the main `README.MD`: what it says about direct messages, the traffic reference and its
   figure, radio safety, the relay's settings, and its phone picture.

## Release

New commits on `main` (the servers pull fast-forward only). Nothing is kept working for the build before: relay, Relay Services
and web app go out together, the relay first, because the old one closes Relay Services' connection on the `web/`
subscription.

**A web app still on the build before** (an open tab, a cached PWA) counts as seen on the web app. New apps write to it Direct and
drop its DMs, and it gets neither their texts nor their notices until it reloads. Accepted: nothing is kept working for
that build.

**The store is not released**, so it keeps its history.
