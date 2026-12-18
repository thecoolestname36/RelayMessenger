# Sharing your location in a DM

Status: planned, not built. Decided 2026-12-18; the open questions were answered the same day. The mock is a claude.ai artifact (Design canvas "Location and pins in DMs").

## Goal

In a DM, a person can send their current location once. It behaves as every position the app already sends: it moves their
marker on the other person's map. In the chat it is a message like any text. A radio and the Meshtastic Android app get what
Meshtastic itself sends, plus a short text that names the sender, so their chat shows it too.

Scope: location only. Dropping a pin (a waypoint) in a DM is set aside for a later iteration (see the end). No live sharing:
one position per share.

## On the wire

**Broadcast DM** (to a radio, or a web app reached through the mesh): two PKI packets to the peer, the position first.

1. A position report: `POSITION_APP` to the peer, at the chosen precision (below), with no `want_response` and no `want_ack`,
   as positions go. A radio records it on our node as it does any position, so its map moves our marker. Nothing else changes
   for it. The text's acknowledgment is the share's delivery status.
2. A text: `TEXT_MESSAGE_APP`, `want_ack` like every DM text, whose payload mentions the sender: `@!<our node id> shared their
   location`. There is no emoji, no link and no coordinate in it. Meshtastic-Android shows a mention as
   the node's current name (`@Ann shared their location`, `Mention.kt`), and a tap on it opens that node's details, with its
   position and map. Another client shows the text as it is.

**Direct DM** (web app to web app): one sealed `web/1/text`. Its `WebText` carries the same words and a new optional
`Position`: latitude and longitude (`*_i`, 1e-7 degrees), the precision bits and the time. Left out when absent, so a plain text
is unchanged. Nothing reaches a radio, and no server changes: Push alerts on it as on any Direct text and History keeps it as one.
An older web app shows the words alone.

## Receiving

- The position: a Broadcast share's report is recorded on the sender's node as any position (LWW, `TryRecordPosition`). A Direct
  share's position is recorded only from the key on record and not while a request waits, as Direct texts are. Both are
  recorded as positions that came in a DM (see Map), so the map and the node page can use them.
- The message: a text that is exactly the share text and mentions its own sender is shown as a share (next section); any other
  text is a text. That one rule is all the matching there is: a Meshtastic user who sends the same words gets the same card, and
  nothing more is done to recognise anything else. Its precision, for the icon, is the one of the position that came with it:
  the sealed `Position` in a Direct DM, the sender's newest DM-sourced report in a Broadcast DM; with no position known for the
  sender, the text is shown as a text.
- Mentions: our app shows `@!xxxxxxxx` in any text as `@` and the node's current name, and a tap opens the node page, as
  Android does. So a Meshtastic user's mention reads the same here.
- History: a paged share is shown and its position recorded (LWW keeps the newer one), and nothing is ever answered or sent
  again (radio safety, below).

## Precision

- One "Precise location" switch, on each time share mode opens, the same for Direct and Broadcast (both reach only that one
  person).
- The user chose to send their location to this person, so precise is the default, also when no channel of theirs shares a
  position.
- Off sends it approximate: at the precision our position channel uses (`PositionPrecision.WireBits(ChannelService.BroadcastChannel)`),
  or, when no channel shares our position, at Meshtastic's default approximate precision (`PositionPrecision.DefaultBits`, 13).
- Our own marker on our own map stays the browser's fix, as today.

## Screens

**Composer.** The empty field reads "Type a message or send location". Send with nothing typed opens share mode; holding Send
(right-click with a mouse) does the same. With text typed, Send sends the text as today.

**Share mode: the composer turns into it.** The field shrinks to half the row and becomes **Cancel**; Send grows to the other
half and becomes **Send location** with the location icon. Above them, out of the same box (it turns green, with a border and
rounded corners), grow:
- the app's own position icon in a dark circle, following the switch: the pin with a crosshair cut out when precise
  (`app.css` `.pos-precise`), the plain filled pin (`bi-geo-alt-fill`) when approximate;
- "Share your location with Robin", and under it what Robin gets (Broadcast: "Your position, and a message that opens your
  node"; Direct: "One sealed message with your position; nothing reaches a radio");
- the switch row: `[switch] Precise location` ("Approximate location" when off), the switch next to its label.

It animates (about 0.3 s: sizes, colours and the details' height), with no motion when reduced motion is on. Cancel turns it
back, with what was typed kept. Send location sends it and turns it back.

**No location yet.** Send location uses the app's existing location flow (`LocationSharingService`, the `LocationAsk`
"Turn on location?" popup; today it asks for a channel, here it asks for the DM): when location is off, the popup asks first.
When the browser has no fix or refuses (permission denied, location off on the device, no GPS), Send location turns red and
says why; each press tries again, and Cancel always leads back to the composer. Nothing is sent without a fix.

**The message.** One line with the icon on its left: "Robin shared their location" / "You shared your location", and under it
"Tap to open Robin's node". The icon follows the precision that was sent (the same two icons). It is a message like any text:
sender line, time, status line on ours ("Delivered to recipient", Resend), unread, notifications, reply and react.

**A tap** opens the sender's node page (ours: our node), as the mention opens node details on Android: its small map and Show on
map. Where the page names the channel a position came on, it says "Shared in your DM with Robin" and the precision.

**Map.** A position that came in a DM is that node's marker like any other (the newest report wins, wherever it came from), and
the node page's Show on map works for it. Today `NodesView.MapTargetOf` needs a position on one of our channels
(`NodeService.GetPinChannel`), and a position recorded without a channel is in no channel list: both change.

## Also in this change: the date on a message

A thread shows each message's time and never its date (`ConversationsView.MessageTime`, `ToString("t")`), so a message from
yesterday reads like one from today (seen 2026-12-18: "Updated:)" from the day before, between two of today's). As the Meshtastic
Android app shows it (its sender line reads `12/13/26 21:38`):
- A message from today shows its time alone, as now.
- A message from any other day shows its short date and time, in the browser's locale and time zone (`ToString("g")`: in en-US
  `12/13/2026 9:38 PM`).
- Both places that show a message's time follow it: the sender line above someone's message and the time above ours.
- A new day also starts a new group, so the sender line (name, date and time) shows again on the first message of a day, even when
  the same person wrote on.
- A pure helper (the text for a message's time against now, and whether two messages fall on different days) carries it, with unit
  tests for midnight, the year boundary and a time zone; the regression script checks a thread holding yesterday's and today's
  messages.

## Notifications

- Direct: one alert, as for any Direct text.
- Broadcast: Push cannot read a PKI packet, so it alerts on both packets of a share, as it does on every DM packet from a radio
  (`Alerts.DirectAsync`). Two alerts for one share are accepted for now.

## Radio safety

A share is sent only by the user, live. Nothing in history causes a send: a paged share is never answered or sent again, and a
paged position never triggers a reply (`PagedPacket_NeverTriggersAckPositionOrNodeInfoReply`). The position report has no
`want_response`.

## Code (planned)

- `Shared`: `WebText` gains `Position` (a `WebPosition` record), left out of the JSON when null; `WebMessage.ReadText` checks its
  ranges.
- Client:
  - `MessageRouterService.SendLocationAsync(peer, precise)`: Broadcast, the PKI position (`MeshPacketCodec.PositionData`) then the
    text, both queued in order; Direct, `BuildWebText` with the position.
  - A pure `LocationShare` helper: the share text for a node, whether a text is a share from its sender, the precision for the icon.
  - `NodeService`: positions that came in a DM, used by the map and `GetPinChannel` (or a DM-aware successor).
  - `ConversationsView`: the composer's share mode, the share message, mentions in any text (`MessageText`).
  - `NodesView`: the "Shared in your DM" row and Show on map for such a position.
  - `LocationSharingService` / `LocationAsk`: the ask for a DM as well as for a channel; the failure reason for the red button.
  - The date on a message: `ConversationsView.MessageTime` through the new helper, and a day break in `ThreadGroups.Continues`.
- Tests: unit tests for both wire forms, the share text rule, mentions, the precision switch and the DM-sourced position on the
  map; a regression script (a share in a Broadcast DM reaches a fake radio as two PKI packets, a Direct one as one `web/1/text`
  and nothing on `msh/`; the message, the node page and Show on map in the other app).

## Release order

The web app alone: no server changes, and an older web app shows a Direct share's words.

## Answered (2026-12-18)

1. The words: `@!id shared their location`.
2. Matching: only the rule above (the exact text, mentioning its own sender). A Meshtastic user's text in that form gets the card
   because it matches; nothing else is matched.
3. No fix: the existing location popup flow; Send location turns red with the reason, each press retries, Cancel leaves.
4. Precision: precise by default; approximate uses the position channel's precision, else `DefaultBits`.
5. Two alerts for a Broadcast share: accepted for now.
6. No `want_ack` on the position report: the text's acknowledgment is enough.

## Set aside: a pin in a DM

A waypoint sent to the peer (PKI) or sealed (Direct), made as on the Map tab today (name and icon, description, Locked,
Expires off = never, on = 8 hours ahead), with "To: the DM" in place of the Channel menu; a message in the chat with the
same rules as a location; a tap opens the map on the pin. Its privacy (only on the two maps; edits and deletes go back to that
DM) is to be decided then.
