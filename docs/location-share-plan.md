# Sharing your location in a DM

Status: built (on branch `location-share`, 2026-12-18); the real-radio check and the release are pending. Decided
2026-12-18 and reviewed the same day against the code and the Meshtastic sources (what the review changed, and where the build
differs, are at the end). The mock is a claude.ai artifact (Design canvas "Location and pins in DMs").
[location-share-build.md](location-share-build.md) splits the work into packages for one orchestrator and its workers.

## Goal

In a DM, a person can send their current location once. It moves their marker on the other person's map, as every position
the app sends does. In the chat it is a message like any text. A radio and the Meshtastic Android app get a position report
they can read, plus a short text that names the sender, so their chat shows it too.

Scope: location only. Dropping a pin (a waypoint) in a DM is set aside for a later iteration (see the end). No live sharing:
one position per share.

## On the wire

**Broadcast DM** (to a radio, or a web app reached through the mesh): two PKI packets to the peer, the position first.

1. A position report: `POSITION_APP` to the peer, at the chosen precision (below), with no `want_response` and no `want_ack`,
   as positions go.
   - Firmware never sends a position this way itself: its send path keeps `POSITION_APP` off PKC (`Router.cpp`,
     `perhapsEncode`). It reads one, though: PKI decryption has no port filter (`perhapsDecode`), and
     `PositionModule::handleReceivedProtobuf` records every position it is given (`nodeDB->updatePosition`).
   - Meshtastic-Android takes other nodes' positions from its radio's node database (`NodeManagerImpl.applyNodeInfo`; its own
     `handlePosition` only feeds geofencing), so its map follows the radio.
   - PKI, not a channel, because a channel packet is readable by everyone who holds that channel's key, and this is for one
     person.
   - This was read from the sources, not seen on a radio: it is checked on a real radio with the Android app before the
     release (Release).
2. A text: `TEXT_MESSAGE_APP`, `want_ack` like every DM text, whose payload mentions the sender: `@!<our node id> shared their
   location` (the id as `MeshPacketCodec.FormatNodeId` writes it: `!` and 8 lower-case hex digits). No emoji, no link, no
   coordinate. Meshtastic-Android (since v2.8.0, its #6098) and the Meshtastic web client show a mention as the node's current
   name (`@Ann shared their location`), and a tap on it opens that node's details, with its position and map. A client without
   mentions shows the text as it is. The text's acknowledgment is the share's delivery status.

**Direct DM** (web app to web app): one sealed `web/1/text`. Its `WebText` carries the same words and a new optional
`Position` (`WebPosition`: `LatitudeI`, `LongitudeI` in 1e-7 degrees, already rounded to the precision as
`MeshPacketCodec.PositionData` rounds; `PrecisionBits`; `Time` in Unix seconds). Left out of the JSON when absent, so a plain
text is unchanged. Nothing reaches a radio, and no server changes: Push alerts on it as on any Direct text and History keeps
it as one. An older web app shows the words alone.

## Sending

- **The fix** is one position asked of the browser for this share (`GeolocationInterop.GetCurrentPositionAsync`; the browser's
  own permission prompt appears the first time). It is asked inside the tap, before anything is awaited: iOS Safari and
  installed PWAs raise the prompt only inside a user gesture. When location sharing is on and its fix is at most a minute old
  (`LocationSharingService.MaxFixAge`), that fix is used. The app's location switch is not touched, and nothing goes out on a
  channel: "Turn on location?" (`LocationAsk`) is not used here, because it starts continuous sharing
  (`StartSharingAsync`), which broadcasts on a channel set to broadcast.
- **The queue.** The position has its own kind (`OutboundKind.PositionShare`, its slot the peer), so a waiting channel
  broadcast never replaces it and it never replaces one (`OutboundKind.Position` is replaceable). The text follows as any DM
  text. Like every first DM, a share makes the app take part (`EnsureParticipatingAsync`: our NodeInfo goes first when it has
  to). The queue paces them about a second apart.
- A position is given up silently, as every position is. The text can then arrive alone: the chat says a location was shared
  while the marker did not move. Rare, and accepted; the text's status is the share's.
- A share is sent only by the user's tap. Nothing in history causes one (Radio safety).

## Receiving

- **The position, Broadcast.** A PKI position is already decoded and recorded today (`HandlePositionAsync`,
  `TryRecordPosition`, with no channel): the node page shows it, the map does not, because the map draws only what was heard
  on its checked channels (`NodeService.GetNodesOnChannels`). It is now recorded as a position that came in a DM (Map), under
  the rule of the Direct one: only in a DM the user started or approved (a contact link they opened counts). From anyone else
  (no conversation, or a request that waits) it is dropped, on the node page as well, so nobody can put a pin on the map of
  someone who never answered them. What came while a request waited is not brought back by approving it.
- **The position, Direct.** The sealed `Position` is recorded the same way, only from the peer (never from our own device's
  copy), only from the key on record and not while a request waits, as Direct texts are. Its ranges are checked, (0, 0) is
  dropped, and its time is never later than now, as for a position from the mesh.
- **The message.** A text that is exactly `@!<id> shared their location`, with the id of its own sender, is shown as a share
  (Screens). Any other text is a text. That one rule is all the matching there is, in both modes: a Meshtastic user who sends
  those words gets the same message, and nothing else is recognised.
- **Mentions.** Our app shows `@!xxxxxxxx` in any text as `@` and the node's current name (the token stays when the node is
  unknown), and a tap opens the node page, as Android does (`Mention.kt`: `@`, `!`, 8 hex digits, no hex digit after). A
  name that arrives or changes shows in the bubbles on screen at once. Our own node is named from our identity (our own
  packets never enter the node directory). A token inside a web address belongs to the address: the link stays whole.
- **Our own devices.** Our share comes back as our own text (live, or history after a reload) and reads "You shared your
  location". Our own position packets are not read on the way back, as today. The device that shares records the shared
  point on its own node when it sends (a DM position of our own node), so a tap on our own share shows what the other person
  got: the small map, the coordinates, "You shared this in a DM" and Show on map. It is what we shared, rounded when
  approximate, not the browser's fix. On the main map our pin is the browser's fix while location is on; with location off
  it is the place we last shared in a DM, while that is our node's newest report, and its popup says so. A position we
  broadcast on a channel still makes no pin once location is off.
- **History.** History keeps the two PKI packets of a kept DM like any other. A paged share is shown and its position recorded
  (the newest report wins), and nothing is ever answered or sent again.

## Precision

- One "Precise location" switch, on each time share mode opens, the same for Direct and Broadcast (both reach only that one
  person). The user chose to send their location to this person, so precise is the default, also when no channel of theirs
  shares a position.
- Precise is 32 bits. Off sends it approximate: at our position channel's precision when that is an approximate one
  (`PositionPrecision.WireBits(ChannelService.BroadcastChannel)` above 0 and below `Precise`), else at Meshtastic's default
  approximate precision (`PositionPrecision.DefaultBits`, 13). A position channel that is itself precise must not make "off"
  precise.
- The message in the chat does not say which it was. The share card shows it before sending; the receiver sees it where every
  position shows it: the circle on the map and the node page.
- Our own marker on our own map stays the browser's fix while location sharing is on, as today; a share does not add one.

## Screens

**Where.** In a DM the user may write to: not in a channel, not in a request that waits, not while the peer's key is missing.
A channel's composer does not change.

**Composer.** The empty field reads "Type a message or send location", and Send is enabled while it is empty. Send with
nothing typed opens share mode; holding Send (right-click with a mouse) does the same and keeps what was typed. With text
typed, Send sends the text as today.

**Share mode: the field stays a field.** It keeps its place, its size and its border. Two buttons take the place of its
text: **Cancel** on the left, and Send, which widens to **Send location**. Its icon keeps its place at the right end and
turns from the send arrow into the app's position pin, following the switch: the pin with a crosshair cut out when precise
(`app.css` `.pos-precise`), the plain filled pin (`bi-geo-alt-fill`) when approximate. The user pressed Send on an empty
field and sees that the same field will now send their location instead of a text.

Above the field one row grows, and the whole composer becomes a sheet: a border across the full width with rounded top
corners (green tint). The row is the switch and what it will do: "Share your precise location in this conversation"
("Share your approximate location in this conversation" when off), the same in both modes. Nobody is named and the mode is
not explained: the thread's header shows both. It animates (about 0.3 s: the buttons, colours and the row's height; the field
itself does not move), with no motion when reduced motion is on. Cancel, or Escape, turns it back, with what was typed kept.
The keyboard stays as it was, open or closed (a change after first use): a press on Send, the switch or Cancel takes no focus,
the text field stays focusable in share mode, and Cancel, Escape or a sent share give the field the focus only when it was already
in the composer (the field, or a control reached by keyboard). Typing while share mode is open goes back to the text.

**A double tap on Send must not share.** Send turns into Send location under the same finger, so for 0.6 s after share mode
opens (`ShareComposer.ArmDelay`: longer than a double tap and than the morph) Send location takes no press. The button looks
the same meanwhile; a deliberate press comes later than that.

**Send location.** While the browser is asked, the button is busy ("Getting your location…") and cannot be pressed twice.
With a fix, the share is sent and the composer turns back. Without one (permission denied, location off on the device, no
GPS, a timeout, an insecure page, no browser support) the button turns red and the reason shows under the details, in
`LocationHelp`'s words; each press tries again, and Cancel always leads back to the composer. Nothing is sent without a fix.

**The message.** One line with the plain location pin (`bi-geo-alt`) on its left: "Robin shared their location" / "You shared
your location", and nothing under it (where a tap leads is the button's label and tooltip: "Open Robin's node"). The icon is
the same whatever the precision: the text and the
position are two packets that nothing ties together, so a message cannot know it for certain. It is a message like any text:
sender line, time, status line on ours ("Delivered to recipient", Resend), unread, notifications, reply and react.

**Resend.** A Direct share is one message, so sending it again sends its position again, with the time of the share: the same
bytes when the relay may have them, else sealed anew from the position kept for this visit (also when a share that went out
as Broadcast is sent again after the DM became Direct). A Broadcast resend is the text alone: the position was its own
packet, and it is not sent a second time. After a reload a share that can no longer be sent as the bytes it was goes as its
words alone.

**The same words elsewhere.** The conversation card's line reads "Robin shared their location" (as "Robin reacted 👍" does,
without the colon form), and a reply's quote and the "Replying to" bar show the message's words, not the raw `@!id`. Copy text
copies the shown words.

**A tap** on the message opens the sender's node page (ours: our node), as the mention opens node details on Android,
scrolled to its Position section: the small map and Show on map. Where the page names the channel a position came on, it says "Shared in your DM with Robin".

**Map.** A position that came in a DM is always on the map: it is not tied to a channel's checkbox. It is that node's marker
like any other, and the newest report wins, wherever it came from. The node page's Show on map works for it. Today
`NodesView.MapTargetOf` needs a position on one of our channels (`NodeService.GetPinChannel`), and a position recorded
without a channel is in no channel list (`_channelNodes`): the DM positions become a source of their own, saved with the node
database as the channel positions are.

One order decides which report of a node is shown, on the map, the node cards and the node page alike (`PositionOrder`): the
newest by the sender's time; on the same time the later receipt, then a DM before a channel, then the channel name. (Times
are whole seconds, so a share and a channel broadcast of the same fix tie.)

A pin does not outlive its conversation: deleting the DM, denying its request or deleting everything removes the position
shared in it (`NodeService.ForgetDmPosition`), saved at once. The node's channel positions stay.

## Also in this change: the date on a message

A thread shows each message's time and never its date (`ConversationsView.MessageTime`, `ToString("t")`), so a message from
yesterday reads like one from today (seen 2026-12-18: "Updated:)" from the day before, between two of today's). As the Meshtastic
Android app shows it (its sender line reads `12/13/26 21:38`):
- A message from today shows its time alone, as now.
- A message from any other day shows its short date and time, in the browser's locale and time zone (`ToString("g")`: in en-US
  `12/13/2026 9:38 PM`).
- Both places that show a message's time follow it: the sender line above someone's message and the time above ours.
- A new day also starts a new group, so the sender line shows again on the first message of a day. `ThreadGroups.Continues`
  already ends a group after ten minutes, so this matters only for messages a few minutes apart across midnight.
- A pure helper (the text for a message's time against now, and whether two messages fall on different days) carries it, with unit
  tests for midnight and the year boundary; the regression script checks a thread holding yesterday's and today's messages.

## Notifications

- Direct: one alert, as for any Direct text.
- Broadcast: Push cannot read a PKI packet and alerts on every one of a kept DM that a radio or a proven web session sent
  (`Alerts.DirectAsync`). So a web app that gets a share in a Broadcast DM gets two alerts for it. Accepted for now. (A radio
  has no push.)

## Radio safety

A share is sent only by the user, live. Nothing in history causes a send: a paged share is never answered or sent again, and a
paged position never triggers a reply (`PagedPacket_NeverTriggersAckPositionOrNodeInfoReply`). The position report has no
`want_response`.

## Code

[location-share-build.md](location-share-build.md) says who built which part. In short:

- `Shared`: `WebPosition`, `WebText.Position` (left out of the JSON when null), `WebMessage.ReadText` checks its ranges.
- Client, pure helpers (and `ShareComposer`, the composer's state): `LocationShare` (the share text for a node, whether a text is its sender's share, the approximate
  precision), `Mentions` (the `@!id` tokens of a text), `MessageTimeText` (the time of a message against now), and the day
  break in `ThreadGroups`.
- Client, state: `NodeService` keeps the positions that came in a DM as a source of their own; `LocationSharingService` gives
  one fix without switching sharing on; `OutboundQueue` gains `PositionShare`.
- Client, router: `MessageRouterService.SendLocationAsync`, and both receiving paths.
- Client, UI: `ConversationsView` (share mode, the message, the date), `MessageText` (mentions), `ConversationService` (the
  card's line), `MapView` and `NodesView` (the DM positions).
- Tests: unit tests per package, and a regression script (a share in a Broadcast DM reaches a fake radio as two PKI packets it
  can read, in order; a Direct one is one `web/1/text` and nothing on `msh/`; the message, the node page and the map in the
  other app; no fix; the date on a message; a double press on Send, the touch morph, a stranger's share, a deleted DM's pin
  and the mention rules).

## Release

The web app alone: no server changes, and an older web app shows a share's words.

Before it: one check on a real radio with the Meshtastic Android app, which only the user can do. Share a location to it from
the web app in a Broadcast DM. Expected: our marker moves on the radio's and the app's map to the shared place; the chat shows
"@<our name> shared their location"; a tap on the name opens our node. If the radio does not take a PKI position, the
Broadcast half is rethought before anything is released (the Direct half does not depend on it).

## Answered (2026-12-18)

1. The words: `@!id shared their location`.
2. Matching: only the rule above (the exact text, mentioning its own sender). A Meshtastic user's text in that form gets the
   message because it matches; nothing else is matched.
3. The fix: one position asked of the browser for the share; the location switch stays as it is. Send location turns red with
   the reason, each press retries, Cancel leaves.
4. Precision: precise by default; approximate uses the position channel's approximate precision, else `DefaultBits`.
5. Two alerts for a Broadcast share: accepted for now.
6. No `want_ack` on the position report: the text's acknowledgment is enough.
7. The message's icon: one plain pin, whatever the precision.
8. The map: a position shared in a DM is always shown.

## What the review of location sharing changed (2026-12-18)

Nine findings of a code review of the release, each seen in the app first, then fixed with tests:

1. A Direct share sent again went out as its words without the position. It now carries it (Screens, Resend).
2. A PKI position from anyone whose key we held became a pin drawn whatever was checked. It is now kept only in a DM the user
   takes part in (Receiving).
3. The second press of a double tap on Send shared a precise location unconfirmed. Send location now waits 0.6 s (Screens).
4. A DM's pin stayed after the DM was deleted or its request denied. It now goes with it (Map).
5. A mention kept its `@!id` on screen after the node's name arrived. The bubble now follows the name (Receiving, Mentions).
6. A mention of our own node never showed a name. It shows ours.
7. On touch the Send button jumped to its share-mode width: the gesture code set an inline transition on every touch end,
   which replaced the button's own. Only a dragged element gets it now.
8. With two reports of the same second, the node page and the map could show different ones. One order now decides (Map).
9. A web address containing a mention token was cut in two. The token is part of the address.

## What the first day of use changed (2026-12-18)

- A tap on our own share opened our node with "No position known". The sharing device now records what it shared on its own
  node, and with location off that place is our pin on the map, so our node has Show on map like any other (Receiving, Our
  own devices).
- The share message was two lines and tall. It is one line (Screens, The message).
- The node page opened at its top. From a share it opens at Position (Screens, A tap).
- Share mode moved the field up, named the other person twice, explained the mode in words nobody needed and cut "Send
  location" off on a narrow phone. The field now stays as it is with the two buttons inside it, the position pin is the
  button's icon, and all that is above the field is the switch with one sentence, on a full-width sheet (Screens, Share mode).

## What the review changed (2026-12-18)

- "What Meshtastic itself sends" was wrong for the position: firmware never sends one with PKI, it only reads one. The plan now
  says so, and the release has a real-radio check.
- The fix came from "Turn on location?", which starts continuous sharing and channel broadcasts. It is now one position asked
  for the share (answer 3).
- The message's icon was to follow the precision sent. Nothing ties the text to its position (two packets; history brings the
  text first; our own position does not come back), so it is one icon (answer 7).
- "Approximate" could come out precise when the position channel is precise. The rule now excludes that.
- The share's position was queued as an ordinary position, which a channel broadcast replaces while it waits. It has its own
  kind.
- The map draws only channel positions, so "the newest report wins" needed a decision on DM positions: always shown (answer 8),
  as a source of their own.
- Added: where share mode is offered; the busy state; Escape and focus; the same words on the conversation card, in quotes and
  in Copy; what Direct receiving checks; that only a web app recipient gets the two alerts.
- Checked and kept: mentions (Android since v2.8.0, and the Meshtastic web client); the PKI position is already decoded and
  recorded by our client; `ToString("g")` gives a locale's short date and time (the app loads culture data); no server reads
  `WebText`; History keeps the PKI position like any DM packet.

## Where the build differs or decided (2026-12-18)

1. Our own share's hint reads "Tap to open your node" (the plan named only "Tap to open Robin's node"; the text is from the design mock).
2. A renumbered node's DM position goes with its old number, as its channel positions do (not moved to the new number).
3. A Direct share that arrives while a request waits is shown in the request, its position is not recorded, and not later on approval either.
4. "Approximate" on a position channel with a default (one-byte) key sends that channel's capped precision (at most 15 bits), which the plan's rule counts as approximate; 13 when no channel shares the position.
5. A text in a channel that reads like a share is a text (its mention shows as a name); the share message is drawn in DMs only.
6. A mention of an unknown node keeps its `@!id` token and still opens that node's page (Android does nothing on such a tap).
7. Enter on an empty field does nothing; only Send opens share mode. A share is not a reply: the reply bar stays for the typed text.

## Set aside: a pin in a DM

A waypoint sent to the peer (PKI) or sealed (Direct), made as on the Map tab today (name and icon, description, Locked,
Expires off = never, on = 8 hours ahead), with "To: the DM" in place of the Channel menu; a message in the chat with the
same rules as a location; a tap opens the map on the pin. Its privacy (only on the two maps; edits and deletes go back to that
DM) is to be decided then.
