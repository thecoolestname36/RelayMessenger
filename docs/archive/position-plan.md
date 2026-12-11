# Plan: position per channel, position requests, map channels and map start view

**Status: implemented (2026-12-07). Historical record.** `docs/architecture.md` and the client
`AGENTS.md` describe the result.

Goal: behave like Meshtastic radios and the Android app for position sharing and the map, with the differences listed
here on purpose.

**Mark column:** **D** = decided in discussion.

## 1. How Meshtastic does it (reference)

Checked against `~/git/meshtastic/firmware` (`develop`, `c638328a6`, which may be ahead of released firmware) and
`~/git/meshtastic/Meshtastic-Android`.

- Each channel has a `position_precision`: 0 = off, 10–19 = approximate, 32 = precise. Default-key and open channels
  are capped at 15.
- Automatic broadcasts go only to the **first** channel, by slot, with a non-zero precision.
- A position request addressed to a node is answered at the precision of the channel it **arrived on**. Off there, or
  no position to give: a "no response" routing error. At most one reply per 3 minutes.
- Position packets are never public-key (PKI) encrypted. A request or reply is addressed to one node but encrypted
  with the channel key, so anyone holding that key can read it.
- A reply is addressed to the asker and carries the request's packet id in `request_id`; Android matches replies by
  that id, not by channel.
- A radio records, per node, the channel that node's latest NodeInfo arrived on, and sends its requests (position and
  user info) there. A NodeInfo request is answered on the channel it arrived on, addressed to the asker; that is how a
  radio learns which channel reaches us.
- Android draws every node with a position on its map, whatever the channel.

## 2. Where we differ on purpose

| Topic | Meshtastic | This plan |
|---|---|---|
| Which channel broadcasts | First enabled slot | The user picks one channel |
| Map | All nodes | All channels by default, each can be unchecked |
| Waypoint channel | Android sends on the primary; no chooser found | Channel dropdown |
| Refused position request | Radio sends a "no response" error | We stay silent |
| Position from node details to main map | Small inline map | Same; "Show on map" is removed |

## 3. Changes

### A. Channel position settings

| ID | Change | Mark |
|---|---|---|
| A1 | Each channel has two switches, **"Broadcast Position"** and **"Enable Position Requests"**, and one precision used by both. Requests can be enabled on several channels; **at most one** channel broadcasts | D |
| A1b | A broadcasting channel also answers requests: turning "Broadcast Position" on turns "Enable Position Requests" on and keeps it on while broadcasting, as on a radio | D |
| A2 | No migration of saved data (pre-production): the switches default to off, so testers set position up again. A configured `DefaultChannel` that broadcasts counts as enabled | D |
| A3 | Channel editor: those two switches replace "Position enabled"; precision controls show when either is on | D |
| A4 | Turning on "Broadcast Position" for one channel turns it off on any other, which keeps its request setting | D |
| A4b | Settings → Position shows a short summary of the location channels, each marked as broadcasting or answering requests (the A6 pins). Tapping it opens today's picker (channels and "None"), retitled "Broadcast position channel" | D |
| A5 | Enabling requests never starts broadcasting. Turning broadcast off or removing the broadcast channel leaves none. Reordering keeps the choice | D |
| A6 | Pins in the channel list and thread header: filled = broadcasts, outline = answers requests only, no pin = off | D |
| A7 | The operator's `DefaultChannel` settings can set both switches and the precision for the starting channel (`BroadcastPosition`, `PositionRequests`, `PositionPrecision`; `SharesPosition` goes). App location still starts off | D |
| A8 | The editor's "Saving moves broadcasting here from X" text adds that X keeps answering requests | D |

A remembered precision value never turns either switch on.

### B. Location sharing

| ID | Change | Mark |
|---|---|---|
| B1 | With requests enabled somewhere but no broadcast channel, location keeps running, nothing is broadcast, and the status says "Answering requests only" | D |
| B2 | "No channel shares your position" shows only when **both** switches are off on **every** channel | D |
| B3 | Reword the banner, Settings and header texts so broadcasting and answering are separate things | D |

The app-wide location switch and the browser permission still gate everything: with either off, no position is sent.

### C. Answering position requests

| ID | Rule | Mark |
|---|---|---|
| C1 | Answer only live requests addressed to us. **Never** answer relay history | D |
| C1b | Also ignore requests older than 5 minutes, as for NodeInfo today | D |
| C2 | Detect a request before validating the position: a request may carry only a time, which we discard today | D |
| C3 | Requests enabled on the arrival channel, location on and a fix: reply automatically to the sender, on that channel, at its precision | D |
| C4 | Otherwise stay silent: we send **no** "no response" error | D |
| C5 | At most one position reply per 3 minutes; further requests are ignored silently | D |
| C8 | A request with no channel (public-key encrypted) is not answered. Requests on channels we have not added cannot be read at all | D |
| C9 | The reply is addressed to the asker, sets `request_id` to the request's packet id, has no `want_response`, and is encrypted with the channel key | D |
| C10 | NodeInfo requests are answered on the channel they arrived on, addressed to the asker, as firmware does (today we broadcast our NodeInfo on the primary). Radios then send position requests on that channel, so "Enable Position Requests" on a non-primary channel can be used | D |

A reply counts as taking part: the existing rule (announce before the first send) applies. Any fix from this page load
can answer (firmware: any fix since boot).

### D. Requesting a position

| ID | Change | Mark |
|---|---|---|
| D1 | "Request position" in the Position section of node details, as in Android. Always shown and always clickable on other nodes; not on your own | D |
| D2 | Include our position only if location is on and that channel has either switch on, rounded to that channel's precision; otherwise send only the time | D |
| D3 | Pressing it announces us first if needed, like "Request user info" | D |
| D4 | No greying out and no cooldown. Failures show as a small inline error (table below) | D |
| D5 | Send on the node's recorded channel (D6). No fallback to another channel | D |
| D6 | Recorded channel, as Meshtastic does it: the one the node's latest **NodeInfo** arrived on. Until we have its NodeInfo, the one we heard it on (our addition: firmware starts at slot 0). Kept across reloads and carried through a channel rename | D |
| D7 | "Request user info" also goes on the recorded channel (today: the primary), as in Android | D |
| D8 | A reply to our request is matched by sender and `request_id`, on any channel, as in Android. "No position returned" comes from a routing packet with the `NO_RESPONSE` error and that `request_id`, which the router must now decode | D |

| Situation | Inline message | When | Mark |
|---|---|---|---|
| Waiting | "Requested" | At once | D |
| No channel recorded | "Not heard on a channel yet" | At once | D |
| Recorded channel removed | "Last heard on *name*, which you've removed" | At once | D |
| Not connected to the relay | "Not connected" (nothing is queued) | At once | D |
| Node answers "no response" | "No position returned" | On the answer | D |
| Nothing comes back | "No reply yet" | After 30 s | D |

A reply updates the node and clears the message, even if it arrives after "No reply yet". Only one request per node
waits in the send queue, in its own slot: a queued broadcast or reply never replaces it.

Renames: `ChannelService` raises a rename event (old name, new name); `NodeService` (recorded channels, per-channel
positions) and the map's channel selection follow it.

### E. Main map

| ID | Change | Mark |
|---|---|---|
| E1 | New "Channels" section in the Layers panel: a checkbox per channel, in slot order, marking the broadcast channel | D |
| E2 | **All channels are checked by default**, with or without a broadcast channel. Changing the broadcast channel does not touch the selection | D |
| E3 | "Show all" button | D |
| E4 | New and joined channels start checked, even after you unchecked others. Removed ones drop out; renamed ones keep their setting. The choice is saved on this device | D |
| E5 | Unchecking everything leaves your own pin and imported layers | D |
| E6 | A node heard on several checked channels gets one pin, at its newest position report, precise or coarse | D |
| E7 | Your own pin is the browser's current fix at full precision (as firmware shows its own position to its phone), whatever is broadcast. It shows only while location is on in the app and allowed by the browser; turning it off removes the pin, including a previously sent position. Channel checkboxes do not affect it | D |
| E8 | Precision circles, neighbour links and heatmap follow the visible nodes. **Precision circles are on by default** | D |
| E9 | Node count and auto-fit follow the selection; once you have moved the map it stays put | D |
| E10 | Show the position's channel on node cards, node details and map popups | D |
| E12 | Pins of other nodes get a second line: clock icon and **age of the position** (`now`, `12m`, `3h`, `2d`), refreshed each minute. Popups show position age and last heard | D |
| E13 | Remove the "maps show primary-channel positions only" notes | D |

### H. Map history

| ID | Change | Mark |
|---|---|---|
| H1 | Load stored history for every checked channel, not only the primary, one channel at a time | D |
| H2 | A newly checked channel loads when checked; loaded ones are not asked again | D |
| H3 | The map banner says only how many channels are shown ("2 channels"). Each channel's Stored / Kept / Not stored status and warning sit beside its checkbox | D |

The relay stores only channels an admin keeps. Others show live traffic and what this device saved.

### W. Waypoints

| ID | Change | Mark |
|---|---|---|
| W1 | Channel dropdown in the waypoint editor for new waypoints: preselects the broadcast channel, otherwise the first channel | D |
| W2 | A waypoint shows when its channel is checked. The "Waypoints" toggle hides or shows all of them | D |
| W3 | Sending to an unchecked channel checks it | D |
| W4 | Edits and deletes go on the channel the waypoint was created on; the dropdown is locked | D |

Existing lock, expiry and ordering rules do not change.

### N. Small map in node details

| ID | Change | Mark |
|---|---|---|
| N1 | Remove the "Show on map" button; show a small map in the Position section | D |
| N2 | No known position: no map | D |
| N3 | Shows just that node, whatever the main map has checked | D |
| N4 | Not draggable; zoom buttons and a distance badge | D |
| N5 | If the map cannot load, the coordinates still show | D |
| N6 | Tapping it does nothing | D |

### I. Channel invite links

| ID | Change | Mark |
|---|---|---|
| I1 | Our links carry the channel's precision when either switch is on, and an explicit 0 when both are off | D |
| I2 | Joining sets "Enable Position Requests" and the precision from the link (broadcasting is never set, I5). A link with no setting, or 0, means off | D |
| I3 | Replacing a channel's key also takes the link's position settings. This can turn sharing off; if it was the broadcast channel, broadcasting becomes "None" | D |
| I4 | Default-key and open channels stay capped at 15, whatever the link says | D |
| I5 | Joining never makes a channel the broadcast channel; the user turns that on. (An operator's default channel can, see A7) | D |
| I6 | The share dialog says what the link carries, e.g. "Includes position sharing: ±360 m" | D |
| I7 | The join dialog warns before you confirm, e.g. "This channel will share your position (±360 m)", for each channel in the link, including when sharing will turn off | D |
| I8 | A link for a channel you already have, with the same key but a different position setting, counts as wanting to update it: show the join dialog with the I7 warning (today no dialog shows) | D |

With app location off, nothing is sent however a channel is set. With it **already on**, a joined channel can answer
requests at once, which is why I7 matters. Android applies a link's precision too, so someone opening our link there may
start sharing at that precision (I6 says so).

### M. Operator default map view

An operator can set where the map first looks. Today it starts at a whole-world view (latitude 20, longitude 0,
zoom 1.5) and then fits itself to the nodes.

| ID | Change | Mark |
|---|---|---|
| M1 | New frontend settings for a default centre and zoom, used for the map's focus until the user moves the map (M3) | D |
| M2 | Names, in the existing `Map` section: `DefaultLatitude`, `DefaultLongitude`, `DefaultZoom` | D |
| M3 | The default view applies on **every app load until the user moves the map**. That is remembered in this browser; later loads behave as today. "Reinstall the app" resets it | D |
| M4 | While the default view applies, the map does not auto-fit to nodes over it. Dragging, zooming or tapping "Me" counts as moving the map | D |
| M5 | Latitude and longitude must both be set; zoom is optional (default 10). Missing, out-of-range or unreadable values are ignored with a log warning, giving today's behaviour | D |
| M6 | The committed `appsettings.json` leaves them unset; a deployment sets them in its `appsettings.Local.json` | D |

```json
"Map": {
  "DefaultLatitude": 39.5,
  "DefaultLongitude": -98.35,
  "DefaultZoom": 4
}
```

## 4. Limitations and notes

- **Packet signing:** current firmware signs position and NodeInfo packets unless the radio's policy is "Compatible",
  and a "Strict" radio drops unsigned packets. We do not sign. Already an open item in `docs/architecture.md`; **not part
  of this plan**.
- **Send queue:** a request reply has its own queue slot, so it and a waiting broadcast never replace each other. At
  most one reply waits at a time: a request that comes in while one waits falls inside the 3-minute throttle and is
  ignored.
- **Readable requests:** requests and replies can be read by anyone with the channel key.
- **Older firmware** may treat a missing precision on a primary channel as full precision (noted in an Android code
  comment). I1 always states a value.
- **Load:** with all channels checked, the map fetches up to 2,000 stored packets per kept channel. Check how this feels
  on a phone.
- **Small map:** opening node details with a position now loads the map library (about 450 KB gzipped, once) and uses
  a second WebGL context.
- **Not in scope:** map node filters (favourites, last heard), sending telemetry, changing the default channel name.

## 5. Open questions

None. Every item is decided.

## 6. Implementation order

Each step ends with a clean build and passing unit tests.

| Step | Covers | Main files |
|---|---|---|
| 1 | A, B: data model and settings UI | `ChannelService`, `DefaultChannelOptions`, `LocationSharingService`, `ChannelEditor`, `PositionPrecisionEditor`, `PositionChannelPicker`, `PositionChannelText`, `ChannelList`, `LocationPrompt`, `PositionSettings` |
| 2 | I: invite links | `ChannelLink`, `ChannelInvites`, `ChannelJoinDialog`, share dialog in `ConversationsView` |
| 3 | C, D: answering and requesting | `MessageRouterService`, `MeshPacketCodec`, `OutboundQueue`, `NodeService`, `NodesView` |
| 4 | E, H: map channels and history | `MapView`, `NodeService`, `MapOverlays`, `RelayHistoryService`, `MeshMapInterop`, `meshMap.js` |
| 5 | W: waypoints | `WaypointEditor`, `MessageRouterService`, `MapOverlays` |
| 6 | N: small map | `NodesView`, `meshMap.js`, `AppNavigationState` (`ShowOnMap` goes) |
| 7 | M: operator default view | `MapOptions` (in `MeshMapInterop`), `MapView`, `meshMap.js`, `appsettings.json` |

No server change is expected.

## 7. Tests and docs

- **Unit:** channel rules; every reply and silent case; throttling; **history is never answered**; reply fields
  (C9); NodeInfo replies on the arrival channel (C10); reply and `NO_RESPONSE` matching by `request_id` (D8); link
  round trips; map selection, pin merging and the coarse-position rule; waypoint channel rules; default-view
  validation and the until-moved rule.
- **Radio safety:** `ReplayEndToEndTests.RadioSafety_*` must keep passing.
- **Regression:** update `07-location`, `08-map-chat`, `09-invite`, `11-map`, `13-position-channel` as needed; add
  request/reply checks between two browsers and a fake radio; add rows to `REGRESSION.md`; run the full suite before
  committing.
- **Docs:** client `AGENTS.md`, `docs/architecture.md`, `REGRESSION.md`, README images if the screens in them change.
